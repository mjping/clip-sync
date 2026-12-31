package com.clipsync.app.data

import android.content.ContentValues
import android.content.Context
import android.database.sqlite.SQLiteDatabase
import android.database.sqlite.SQLiteOpenHelper
import com.clipsync.app.crypto.SyncCrypto
import com.clipsync.app.protocol.ProtocolJson
import java.io.File

enum class HistoryFtsMode {
    NONE,
    UNICODE61,
    TRIGRAM
}

/**
 * 单条删除剪贴板历史的返回结果（附带关联图片路径与是否仍被其他记录引用）。
 */
data class HistoryDeleteResult(
    val deleted: Boolean,
    val imageFilePath: String?,
    val imageStillReferenced: Boolean
)

/**
 * 清空未置顶剪贴板历史的返回结果（附带被移除的 eventId 列表与保留的置顶条数）。
 */
data class HistoryClearResult(
    val deletedEventIds: List<String>,
    val keptPinnedCount: Int
)

/**
 * 按 eventId 批量删除未置顶历史的返回结果（附带实际删除的 eventId 列表与不再被引用的本地缓存图片路径）。
 */
data class HistoryBatchDeleteResult(
    val deletedEventIds: List<String>,
    val orphanedImagePaths: List<String>
)

/**
 * 过期清理剪贴板历史的返回结果（附带已删除条数与不再被引用的孤立图片路径）。
 */
data class HistoryPruneResult(
    val deletedCount: Int,
    val orphanedImagePaths: List<String>
)

data class HistoryBody(
    val fullText: String?,
    val htmlContent: String?,
    val rtfContent: String?
)

data class HistoryPage(
    val items: List<SyncHistoryItem>,
    val hasMore: Boolean,
    val totalCount: Int
)

data class PlannedHistoryQuery(
    val sql: String,
    val args: Array<String>,
    val usesFtsTrigram: Boolean
)

/**
 * Pure-Kotlin SQL planner for clipboard history queries (unit-testable on JVM without Android SQLite).
 */
object HistoryQueryPlanner {
    const val MAX_PREVIEW_CHARS = 200
    private val TRIGRAM_TOKENIZER_REGEX = Regex("""tokenize\s*=\s*['"]?trigram\b""", RegexOption.IGNORE_CASE)

    /**
     * 根据 sqlite_master 中保存的建表 SQL 识别 FTS5 虚表实际生效的分词器模式，避免系统升级后误判。
     */
    fun detectFtsModeFromCreateSql(createSql: String?): HistoryFtsMode {
        val sql = createSql?.trim().orEmpty()
        if (sql.isEmpty()) return HistoryFtsMode.NONE
        if (TRIGRAM_TOKENIZER_REGEX.containsMatchIn(sql)) return HistoryFtsMode.TRIGRAM
        if (sql.contains("fts5", ignoreCase = true)) return HistoryFtsMode.UNICODE61
        return HistoryFtsMode.NONE
    }

    fun truncatePreview(text: String?): String {
        if (text.isNullOrEmpty()) return ""
        val single = text.replace("\r\n", " ").replace('\n', ' ').replace('\r', ' ').trim()
        return if (single.length <= MAX_PREVIEW_CHARS) single else single.substring(0, MAX_PREVIEW_CHARS) + "…"
    }

    fun escapeFtsPhrase(token: String): String =
        "\"" + token.replace("\"", "\"\"") + "\""

    fun escapeLike(token: String): String =
        token.replace("\\", "\\\\").replace("%", "\\%").replace("_", "\\_")

    fun buildQuery(
        query: String?,
        kindFilter: String,
        limit: Int,
        offset: Int,
        ftsMode: HistoryFtsMode
    ): PlannedHistoryQuery {
        val clampedLimit = limit.coerceIn(1, 500)
        val clampedOffset = offset.coerceAtLeast(0)
        val tokens = query.orEmpty().trim().split(" ").filter { it.isNotBlank() }

        val ftsTokens = ArrayList<String>()
        val filterTokens = ArrayList<String>()
        for (tok in tokens) {
            if (ftsMode == HistoryFtsMode.TRIGRAM && tok.codePointCount(0, tok.length) >= 3) {
                ftsTokens.add(tok)
            } else {
                filterTokens.add(tok)
            }
        }

        val useFts = ftsMode == HistoryFtsMode.TRIGRAM && ftsTokens.isNotEmpty()
        val needBodyJoin = filterTokens.isNotEmpty()

        val sql = StringBuilder()
        sql.append(
            """
            SELECT h.event_id, h.time_ms, h.is_incoming, h.kind, h.mime,
                   h.sender_name, h.preview_text, h.image_file_path, h.byte_size,
                   h.transport_label, h.status_label, h.is_error, h.is_pending_backfill,
                   h.has_html, h.has_rtf, h.is_pinned, h.pinned_at_ms
            FROM clipboard_history h
            """.trimIndent()
        )
        if (useFts) sql.append(" INNER JOIN clipboard_history_fts f ON f.rowid = h.id")
        if (needBodyJoin) sql.append(" LEFT JOIN clipboard_history_body b ON b.history_id = h.id")

        val where = ArrayList<String>()
        val args = ArrayList<String>()

        if (kindFilter == "text" || kindFilter == "image") {
            where.add("h.kind = ?")
            args.add(kindFilter)
        }

        if (useFts) {
            val ftsMatch = ftsTokens.joinToString(" AND ") { "content_text : ${escapeFtsPhrase(it)}" }
            where.add("clipboard_history_fts MATCH ?")
            args.add(ftsMatch)
        }

        for (tok in filterTokens) {
            val likeArg = "%${escapeLike(tok)}%"
            where.add("(h.preview_text LIKE ? ESCAPE '\\' OR b.full_text LIKE ? ESCAPE '\\')")
            repeat(2) { args.add(likeArg) }
        }

        if (where.isNotEmpty()) {
            sql.append(" WHERE ").append(where.joinToString(" AND "))
        }
        sql.append(" ORDER BY h.is_pinned DESC, h.pinned_at_ms DESC, h.time_ms DESC, h.id DESC LIMIT ? OFFSET ?")
        args.add((clampedLimit + 1).toString())
        args.add(clampedOffset.toString())

        return PlannedHistoryQuery(sql.toString(), args.toTypedArray(), useFts)
    }
}

/**
 * Native Android SQLite history store (WAL mode, split body table, adaptive FTS5 trigram index).
 */
class HistoryDatabaseHelper(
    context: Context,
    dbName: String = "clipsync_history.db"
) : SQLiteOpenHelper(context, dbName, null, 1) {

    @Volatile
    var ftsMode: HistoryFtsMode = HistoryFtsMode.NONE
        private set

    private val writeGate = Any()

    init {
        val db = writableDatabase
        ensureContentShaColumn(db)
        ftsMode = ensureFtsTable(db)
        normalizeStalePending(db)
        AppLogger.info("HistoryDb", "SQLite history database ready (fts=$ftsMode).")
    }

    override fun onConfigure(db: SQLiteDatabase) {
        super.onConfigure(db)
        db.enableWriteAheadLogging()
        db.setForeignKeyConstraintsEnabled(true)
    }

    override fun onCreate(db: SQLiteDatabase) {
        db.execSQL(
            """
            CREATE TABLE IF NOT EXISTS clipboard_history (
                id                  INTEGER PRIMARY KEY AUTOINCREMENT,
                event_id            TEXT NOT NULL UNIQUE,
                time_ms             INTEGER NOT NULL,
                is_incoming         INTEGER NOT NULL,
                kind                TEXT NOT NULL,
                mime                TEXT NOT NULL,
                sender_name         TEXT NOT NULL,
                preview_text        TEXT NOT NULL,
                image_file_path     TEXT,
                byte_size           INTEGER NOT NULL,
                transport_label     TEXT NOT NULL,
                status_label        TEXT NOT NULL,
                is_error            INTEGER NOT NULL DEFAULT 0,
                is_pending_backfill INTEGER NOT NULL DEFAULT 0,
                has_html            INTEGER NOT NULL DEFAULT 0,
                has_rtf             INTEGER NOT NULL DEFAULT 0,
                is_pinned           INTEGER NOT NULL DEFAULT 0,
                pinned_at_ms        INTEGER NOT NULL DEFAULT 0,
                content_sha         TEXT
            )
            """.trimIndent()
        )
        db.execSQL(
            """
            CREATE INDEX IF NOT EXISTS idx_history_order
                ON clipboard_history(is_pinned DESC, pinned_at_ms DESC, time_ms DESC, id DESC)
            """.trimIndent()
        )
        db.execSQL(
            """
            CREATE INDEX IF NOT EXISTS idx_history_kind_order
                ON clipboard_history(kind, is_pinned DESC, pinned_at_ms DESC, time_ms DESC, id DESC)
            """.trimIndent()
        )
        db.execSQL(
            """
            CREATE TABLE IF NOT EXISTS clipboard_history_body (
                history_id   INTEGER PRIMARY KEY REFERENCES clipboard_history(id) ON DELETE CASCADE,
                full_text    TEXT,
                html_content TEXT,
                rtf_content  TEXT
            )
            """.trimIndent()
        )
    }

    override fun onUpgrade(db: SQLiteDatabase, oldVersion: Int, newVersion: Int) {
        onCreate(db)
    }

    private fun readActualFtsMode(db: SQLiteDatabase): HistoryFtsMode {
        val sql = runCatching {
            db.rawQuery(
                "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = 'clipboard_history_fts' LIMIT 1",
                null
            ).use { c ->
                if (c.moveToFirst() && !c.isNull(0)) c.getString(0) else null
            }
        }.getOrNull()
        return HistoryQueryPlanner.detectFtsModeFromCreateSql(sql)
    }

    private fun supportsFts5Trigram(db: SQLiteDatabase): Boolean {
        val probeName = "clipsync_fts_trigram_probe"
        return runCatching {
            db.execSQL("DROP TABLE IF EXISTS temp.$probeName")
            db.execSQL("CREATE VIRTUAL TABLE temp.$probeName USING fts5(x, tokenize='trigram')")
            db.execSQL("DROP TABLE IF EXISTS temp.$probeName")
            true
        }.getOrElse {
            runCatching { db.execSQL("DROP TABLE IF EXISTS temp.$probeName") }
            false
        }
    }

    private fun backfillFtsInsideTx(db: SQLiteDatabase) {
        db.execSQL(
            """
            INSERT INTO clipboard_history_fts(rowid, content_text, sender_name)
            SELECT h.id, COALESCE(b.full_text, h.preview_text), ''
            FROM clipboard_history h
            LEFT JOIN clipboard_history_body b ON b.history_id = h.id
            """.trimIndent()
        )
    }

    private fun ensureFtsTable(db: SQLiteDatabase): HistoryFtsMode {
        val existingMode = readActualFtsMode(db)
        if (existingMode == HistoryFtsMode.TRIGRAM) {
            return HistoryFtsMode.TRIGRAM
        }

        if (existingMode == HistoryFtsMode.UNICODE61) {
            if (supportsFts5Trigram(db)) {
                runCatching {
                    synchronized(writeGate) {
                        db.beginTransactionNonExclusive()
                        try {
                            db.execSQL("DROP TABLE IF EXISTS clipboard_history_fts")
                            db.execSQL(
                                """
                                CREATE VIRTUAL TABLE clipboard_history_fts USING fts5(
                                    content_text,
                                    sender_name,
                                    tokenize='trigram'
                                )
                                """.trimIndent()
                            )
                            backfillFtsInsideTx(db)
                            db.setTransactionSuccessful()
                        } finally {
                            db.endTransaction()
                        }
                    }
                    AppLogger.info("HistoryDb", "Upgraded clipboard_history_fts from unicode61 to trigram.")
                }.onFailure { err ->
                    AppLogger.warn("HistoryDb", "Failed to upgrade FTS5 table to trigram; keeping existing mode: ${err.message}")
                }
            }
            return readActualFtsMode(db)
        }

        val createdTrigram = runCatching {
            db.execSQL(
                """
                CREATE VIRTUAL TABLE IF NOT EXISTS clipboard_history_fts USING fts5(
                    content_text,
                    sender_name,
                    tokenize='trigram'
                )
                """.trimIndent()
            )
        }.isSuccess
        if (!createdTrigram) {
            runCatching {
                db.execSQL(
                    """
                    CREATE VIRTUAL TABLE IF NOT EXISTS clipboard_history_fts USING fts5(
                        content_text,
                        sender_name,
                        tokenize='unicode61'
                    )
                    """.trimIndent()
                )
            }
        }

        val actualMode = readActualFtsMode(db)
        if (actualMode != HistoryFtsMode.NONE) {
            runCatching {
                synchronized(writeGate) {
                    db.beginTransactionNonExclusive()
                    try {
                        val hasHistory = db.rawQuery("SELECT 1 FROM clipboard_history LIMIT 1", null).use { it.moveToFirst() }
                        val hasFts = db.rawQuery("SELECT 1 FROM clipboard_history_fts LIMIT 1", null).use { it.moveToFirst() }
                        if (hasHistory && !hasFts) {
                            backfillFtsInsideTx(db)
                        }
                        db.setTransactionSuccessful()
                    } finally {
                        db.endTransaction()
                    }
                }
            }
        }
        return actualMode
    }

    private fun normalizeStalePending(db: SQLiteDatabase) {
        synchronized(writeGate) {
            db.execSQL(
                """
                UPDATE clipboard_history
                SET status_label = '未同步', is_error = 1, is_pending_backfill = 0
                WHERE is_pending_backfill = 1 OR status_label IN ('发送中', '发送中...')
                """.trimIndent()
            )
        }
    }

    private fun ensureContentShaColumn(db: SQLiteDatabase) {
        var hasColumn = false
        db.rawQuery("PRAGMA table_info(clipboard_history)", null).use { c ->
            while (c.moveToNext()) {
                if (c.getString(1).equals("content_sha", ignoreCase = true)) {
                    hasColumn = true
                    break
                }
            }
        }
        if (!hasColumn) {
            db.execSQL("ALTER TABLE clipboard_history ADD COLUMN content_sha TEXT")
        }
        db.execSQL("CREATE INDEX IF NOT EXISTS idx_history_content_sha ON clipboard_history(content_sha)")
    }

    private fun computeContentSha(item: SyncHistoryItem): String? {
        val explicit = item.contentSha?.trim()?.lowercase()
        if (!explicit.isNullOrBlank()) return explicit
        if (item.kind.equals("text", ignoreCase = true)) {
            val text = item.fullText ?: item.previewText
            if (text.isNotEmpty()) return SyncCrypto.sha256Hex(text)
        }
        return null
    }

    fun insert(item: SyncHistoryItem): List<String> {
        synchronized(writeGate) {
            val db = writableDatabase
            db.beginTransactionNonExclusive()
            try {
                val (_, candidateRemovedImages) = insertInsideTx(db, item, deduplicateUnpinned = true)
                val orphanedImages = collectUnreferencedImagePathsInsideTx(db, candidateRemovedImages)
                db.setTransactionSuccessful()
                return orphanedImages
            } finally {
                db.endTransaction()
            }
        }
    }

    fun touchToTop(eventId: String, nowMs: Long): Boolean {
        if (eventId.isBlank()) return false
        synchronized(writeGate) {
            val db = writableDatabase
            val cv = ContentValues().apply { put("time_ms", nowMs) }
            val updated = db.update("clipboard_history", cv, "event_id = ? AND is_pinned = 0", arrayOf(eventId))
            return updated > 0
        }
    }

    private fun collectUnreferencedImagePathsInsideTx(
        db: SQLiteDatabase,
        candidatePaths: Collection<String>
    ): List<String> {
        if (candidatePaths.isEmpty()) return emptyList()
        val orphaned = ArrayList<String>()
        for (path in candidatePaths) {
            if (path.isBlank()) continue
            val stillReferenced = db.rawQuery(
                "SELECT 1 FROM clipboard_history WHERE image_file_path = ? LIMIT 1",
                arrayOf(path)
            ).use { c -> c.moveToFirst() }
            if (!stillReferenced) {
                orphaned.add(path)
            }
        }
        return orphaned
    }

    private fun removeDuplicateUnpinnedInsideTx(
        db: SQLiteDatabase,
        kind: String,
        contentSha: String?,
        truncatedPreview: String,
        matchText: String?,
        incomingEventId: String
    ): List<String> {
        val ids = LinkedHashSet<Long>()
        val removedImagePaths = LinkedHashSet<String>()
        if (!contentSha.isNullOrBlank()) {
            db.rawQuery(
                "SELECT id, image_file_path FROM clipboard_history WHERE is_pinned = 0 AND kind = ? AND content_sha = ? AND event_id != ?",
                arrayOf(kind, contentSha, incomingEventId)
            ).use { c ->
                while (c.moveToNext()) {
                    ids.add(c.getLong(0))
                    if (!c.isNull(1)) {
                        val imgPath = c.getString(1)
                        if (!imgPath.isNullOrBlank()) removedImagePaths.add(imgPath)
                    }
                }
            }
        }

        if (kind.equals("text", ignoreCase = true) && !matchText.isNullOrEmpty()) {
            db.rawQuery(
                """
                SELECT h.id, COALESCE(b.full_text, h.preview_text)
                FROM clipboard_history h
                LEFT JOIN clipboard_history_body b ON b.history_id = h.id
                WHERE h.is_pinned = 0 AND h.content_sha IS NULL AND h.kind = 'text'
                  AND h.preview_text = ? AND h.event_id != ?
                """.trimIndent(),
                arrayOf(truncatedPreview, incomingEventId)
            ).use { c ->
                while (c.moveToNext()) {
                    val existing = if (c.isNull(1)) "" else c.getString(1)
                    if (existing == matchText) ids.add(c.getLong(0))
                }
            }
        }

        for (id in ids) {
            if (ftsMode != HistoryFtsMode.NONE) {
                db.execSQL("DELETE FROM clipboard_history_fts WHERE rowid = ?", arrayOf(id.toString()))
            }
            db.delete("clipboard_history", "id = ?", arrayOf(id.toString()))
        }
        return removedImagePaths.toList()
    }

    private fun insertInsideTx(
        db: SQLiteDatabase,
        item: SyncHistoryItem,
        deduplicateUnpinned: Boolean = false
    ): Pair<Long, List<String>> {
        val cleanHtml = item.htmlContent?.takeIf { it.isNotBlank() }
        val cleanRtf = item.rtfContent?.takeIf { it.isNotBlank() }
        val preview = HistoryQueryPlanner.truncatePreview(item.previewText)
        val resolvedSha = computeContentSha(item)

        val removedImages = if (deduplicateUnpinned && !item.isPinned) {
            removeDuplicateUnpinnedInsideTx(
                db = db,
                kind = item.kind,
                contentSha = resolvedSha,
                truncatedPreview = preview,
                matchText = item.fullText ?: item.previewText,
                incomingEventId = item.eventId
            )
        } else {
            emptyList()
        }

        val cv = ContentValues().apply {
            put("event_id", item.eventId)
            put("time_ms", item.timeMillis)
            put("is_incoming", if (item.isIncoming) 1 else 0)
            put("kind", item.kind)
            put("mime", item.mime)
            put("sender_name", item.senderName)
            put("preview_text", preview)
            if (item.imageFilePath != null) put("image_file_path", item.imageFilePath) else putNull("image_file_path")
            put("byte_size", item.byteSize)
            put("transport_label", item.transportLabel)
            put("status_label", item.statusLabel)
            put("is_error", if (item.isError) 1 else 0)
            put("is_pending_backfill", if (item.isPendingBackfill) 1 else 0)
            put("has_html", if (cleanHtml != null || item.hasHtmlFlag) 1 else 0)
            put("has_rtf", if (cleanRtf != null || item.hasRtfFlag) 1 else 0)
            put("is_pinned", if (item.isPinned) 1 else 0)
            put("pinned_at_ms", item.pinnedAtMillis)
            if (resolvedSha != null) put("content_sha", resolvedSha) else putNull("content_sha")
        }

        val rowId = db.insertWithOnConflict("clipboard_history", null, cv, SQLiteDatabase.CONFLICT_IGNORE)
        if (rowId <= 0L) return -1L to removedImages

        if (item.fullText != null || cleanHtml != null || cleanRtf != null) {
            val bodyCv = ContentValues().apply {
                put("history_id", rowId)
                if (item.fullText != null) put("full_text", item.fullText) else putNull("full_text")
                if (cleanHtml != null) put("html_content", cleanHtml) else putNull("html_content")
                if (cleanRtf != null) put("rtf_content", cleanRtf) else putNull("rtf_content")
            }
            db.insertWithOnConflict("clipboard_history_body", null, bodyCv, SQLiteDatabase.CONFLICT_REPLACE)
        }

        if (ftsMode != HistoryFtsMode.NONE) {
            val ftsCv = ContentValues().apply {
                put("rowid", rowId)
                put("content_text", item.fullText ?: preview)
                put("sender_name", "")
            }
            db.insert("clipboard_history_fts", null, ftsCv)
        }

        return rowId to removedImages
    }

    fun updateStatus(
        eventId: String,
        transportLabel: String,
        statusLabel: String,
        isError: Boolean,
        isPendingBackfill: Boolean
    ) {
        synchronized(writeGate) {
            val db = writableDatabase
            db.beginTransactionNonExclusive()
            try {
                if (isPendingBackfill) {
                    db.execSQL(
                        "UPDATE clipboard_history SET status_label = '未同步', is_error = 1, is_pending_backfill = 0 WHERE is_pending_backfill = 1 AND event_id != ?",
                        arrayOf(eventId)
                    )
                }
                db.execSQL(
                    "UPDATE clipboard_history SET transport_label = ?, status_label = ?, is_error = ?, is_pending_backfill = ? WHERE event_id = ?",
                    arrayOf(transportLabel, statusLabel, if (isError) 1 else 0, if (isPendingBackfill) 1 else 0, eventId)
                )
                db.setTransactionSuccessful()
            } finally {
                db.endTransaction()
            }
        }
    }

    fun supersedePendingBackfill(exceptEventId: String?) {
        synchronized(writeGate) {
            val db = writableDatabase
            if (exceptEventId == null) {
                db.execSQL(
                    "UPDATE clipboard_history SET status_label = '未同步', is_error = 1, is_pending_backfill = 0 WHERE is_pending_backfill = 1"
                )
            } else {
                db.execSQL(
                    "UPDATE clipboard_history SET status_label = '未同步', is_error = 1, is_pending_backfill = 0 WHERE is_pending_backfill = 1 AND event_id != ?",
                    arrayOf(exceptEventId)
                )
            }
        }
    }

    fun resolvePendingBackfill(
        eventId: String,
        transportLabel: String?,
        statusLabel: String,
        isError: Boolean,
        keepPendingBackfill: Boolean
    ) {
        synchronized(writeGate) {
            val db = writableDatabase
            if (transportLabel != null) {
                db.execSQL(
                    "UPDATE clipboard_history SET transport_label = ?, status_label = ?, is_error = ?, is_pending_backfill = ? WHERE event_id = ? AND is_pending_backfill = 1",
                    arrayOf(transportLabel, statusLabel, if (isError) 1 else 0, if (keepPendingBackfill) 1 else 0, eventId)
                )
            } else {
                db.execSQL(
                    "UPDATE clipboard_history SET status_label = ?, is_error = ?, is_pending_backfill = ? WHERE event_id = ? AND is_pending_backfill = 1",
                    arrayOf(statusLabel, if (isError) 1 else 0, if (keepPendingBackfill) 1 else 0, eventId)
                )
            }
        }
    }

    fun togglePin(eventId: String, nowMs: Long): Boolean {
        synchronized(writeGate) {
            val db = writableDatabase
            var curPinned: Boolean? = null
            db.rawQuery(
                "SELECT is_pinned FROM clipboard_history WHERE event_id = ? LIMIT 1",
                arrayOf(eventId)
            ).use { c ->
                if (c.moveToFirst()) {
                    curPinned = c.getInt(0) != 0
                }
            }
            val wasPinned = curPinned ?: return false
            val nowPinned = !wasPinned
            db.execSQL(
                "UPDATE clipboard_history SET is_pinned = ?, pinned_at_ms = ? WHERE event_id = ?",
                arrayOf(if (nowPinned) 1 else 0, if (nowPinned) nowMs else 0L, eventId)
            )
            return nowPinned
        }
    }

    /**
     * 按 eventId 原子删除单条剪贴板历史（主表、正文表、FTS 索引），并返回关联图片是否仍被其他记录引用。
     */
    fun deleteByEventId(eventId: String): HistoryDeleteResult {
        if (eventId.isBlank()) return HistoryDeleteResult(false, null, false)
        synchronized(writeGate) {
            val db = writableDatabase
            db.beginTransactionNonExclusive()
            try {
                var rowId = -1L
                var imagePath: String? = null
                db.rawQuery(
                    "SELECT id, image_file_path FROM clipboard_history WHERE event_id = ? LIMIT 1",
                    arrayOf(eventId)
                ).use { c ->
                    if (c.moveToFirst()) {
                        rowId = c.getLong(0)
                        imagePath = if (c.isNull(1)) null else c.getString(1)
                    }
                }
                if (rowId < 0L) {
                    return HistoryDeleteResult(false, null, false)
                }

                if (ftsMode != HistoryFtsMode.NONE) {
                    db.execSQL("DELETE FROM clipboard_history_fts WHERE rowid = ?", arrayOf(rowId.toString()))
                }
                db.delete("clipboard_history_body", "history_id = ?", arrayOf(rowId.toString()))
                db.delete("clipboard_history", "id = ?", arrayOf(rowId.toString()))

                var stillReferenced = false
                if (!imagePath.isNullOrBlank()) {
                    db.rawQuery(
                        "SELECT 1 FROM clipboard_history WHERE image_file_path = ? LIMIT 1",
                        arrayOf(imagePath)
                    ).use { c ->
                        stillReferenced = c.moveToFirst()
                    }
                }

                db.setTransactionSuccessful()
                return HistoryDeleteResult(true, imagePath, stillReferenced)
            } finally {
                db.endTransaction()
            }
        }
    }

    fun getBody(eventId: String): HistoryBody? {
        val db = readableDatabase
        db.rawQuery(
            """
            SELECT b.full_text, b.html_content, b.rtf_content, h.preview_text
            FROM clipboard_history h
            LEFT JOIN clipboard_history_body b ON b.history_id = h.id
            WHERE h.event_id = ?
            LIMIT 1
            """.trimIndent(),
            arrayOf(eventId)
        ).use { c ->
            if (!c.moveToFirst()) return null
            val fullText = if (c.isNull(0)) (if (c.isNull(3)) null else c.getString(3)) else c.getString(0)
            val html = if (c.isNull(1)) null else c.getString(1)
            val rtf = if (c.isNull(2)) null else c.getString(2)
            return HistoryBody(fullText, html, rtf)
        }
    }

    fun getTotalCount(): Int {
        val db = readableDatabase
        db.rawQuery("SELECT COUNT(*) FROM clipboard_history", null).use { c ->
            return if (c.moveToFirst()) c.getInt(0) else 0
        }
    }

    /**
     * 查询当前未置顶剪贴板历史条数。
     */
    fun getUnpinnedCount(): Int {
        val db = readableDatabase
        db.rawQuery("SELECT COUNT(*) FROM clipboard_history WHERE is_pinned = 0", null).use { c ->
            return if (c.moveToFirst()) c.getInt(0) else 0
        }
    }

    fun getAllActiveImagePaths(): Set<String> {
        val out = HashSet<String>()
        val db = readableDatabase
        db.rawQuery(
            "SELECT image_file_path FROM clipboard_history WHERE image_file_path IS NOT NULL AND image_file_path != ''",
            null
        ).use { c ->
            while (c.moveToNext()) out.add(c.getString(0))
        }
        return out
    }

    fun pruneExpired(retentionHours: Int, nowMs: Long): HistoryPruneResult {
        if (retentionHours <= 0) return HistoryPruneResult(0, emptyList())
        val cutoffMs = nowMs - retentionHours.toLong() * 3_600_000L
        synchronized(writeGate) {
            val db = writableDatabase
            db.beginTransactionNonExclusive()
            try {
                val candidateImages = LinkedHashSet<String>()
                db.rawQuery(
                    "SELECT image_file_path FROM clipboard_history WHERE is_pinned = 0 AND time_ms < ? AND image_file_path IS NOT NULL AND image_file_path != ''",
                    arrayOf(cutoffMs.toString())
                ).use { c ->
                    while (c.moveToNext()) {
                        val path = c.getString(0)
                        if (!path.isNullOrBlank()) candidateImages.add(path)
                    }
                }
                if (ftsMode != HistoryFtsMode.NONE) {
                    db.execSQL(
                        "DELETE FROM clipboard_history_fts WHERE rowid IN (SELECT id FROM clipboard_history WHERE is_pinned = 0 AND time_ms < ?)",
                        arrayOf(cutoffMs.toString())
                    )
                }
                val deleted = db.delete("clipboard_history", "is_pinned = 0 AND time_ms < ?", arrayOf(cutoffMs.toString()))
                val orphaned = collectUnreferencedImagePathsInsideTx(db, candidateImages)
                db.setTransactionSuccessful()
                return HistoryPruneResult(deleted, orphaned)
            } finally {
                db.endTransaction()
            }
        }
    }

    fun clearUnpinned(): Int = clearUnpinnedWithIds().keptPinnedCount

    /**
     * 原子清空全部未置顶剪贴板历史并返回被移除的 eventId 列表与保留置顶条数。
     */
    fun clearUnpinnedWithIds(): HistoryClearResult {
        synchronized(writeGate) {
            val db = writableDatabase
            db.beginTransactionNonExclusive()
            try {
                val deletedIds = ArrayList<String>()
                db.rawQuery(
                    "SELECT event_id FROM clipboard_history WHERE is_pinned = 0 ORDER BY time_ms DESC, id DESC",
                    null
                ).use { c ->
                    while (c.moveToNext()) {
                        val eid = if (c.isNull(0)) null else c.getString(0)
                        if (!eid.isNullOrBlank()) deletedIds.add(eid)
                    }
                }
                if (deletedIds.isNotEmpty()) {
                    if (ftsMode != HistoryFtsMode.NONE) {
                        db.execSQL(
                            "DELETE FROM clipboard_history_fts WHERE rowid IN (SELECT id FROM clipboard_history WHERE is_pinned = 0)"
                        )
                    }
                    db.execSQL(
                        "DELETE FROM clipboard_history_body WHERE history_id IN (SELECT id FROM clipboard_history WHERE is_pinned = 0)"
                    )
                    db.delete("clipboard_history", "is_pinned = 0", null)
                }
                val kept = db.rawQuery("SELECT COUNT(*) FROM clipboard_history", null).use { c ->
                    if (c.moveToFirst()) c.getInt(0) else 0
                }
                db.setTransactionSuccessful()
                return HistoryClearResult(deletedIds, kept)
            } finally {
                db.endTransaction()
            }
        }
    }

    /**
     * 按 eventId 集合批量原子删除命中的未置顶剪贴板历史（严格保留本机已置顶项与无关记录），返回实际删除项与孤立图片路径。
     */
    fun deleteUnpinnedByEventIds(eventIds: Collection<String>): HistoryBatchDeleteResult {
        if (eventIds.isEmpty()) return HistoryBatchDeleteResult(emptyList(), emptyList())
        val normalized = eventIds.asSequence()
            .map { it.trim() }
            .filter { it.isNotEmpty() }
            .distinct()
            .toList()
        if (normalized.isEmpty()) return HistoryBatchDeleteResult(emptyList(), emptyList())

        synchronized(writeGate) {
            val db = writableDatabase
            db.beginTransactionNonExclusive()
            try {
                val matchedRowIds = ArrayList<Long>()
                val matchedEventIds = ArrayList<String>()
                val candidateImages = LinkedHashSet<String>()

                val sqlChunkSize = 400
                for (chunk in normalized.chunked(sqlChunkSize)) {
                    val placeholders = chunk.joinToString(",") { "?" }
                    db.rawQuery(
                        "SELECT id, event_id, image_file_path FROM clipboard_history WHERE is_pinned = 0 AND event_id IN ($placeholders)",
                        chunk.toTypedArray()
                    ).use { c ->
                        while (c.moveToNext()) {
                            matchedRowIds.add(c.getLong(0))
                            matchedEventIds.add(c.getString(1))
                            val img = if (c.isNull(2)) null else c.getString(2)
                            if (!img.isNullOrBlank()) candidateImages.add(img)
                        }
                    }
                }

                if (matchedRowIds.isEmpty()) {
                    return HistoryBatchDeleteResult(emptyList(), emptyList())
                }

                for (rowChunk in matchedRowIds.chunked(sqlChunkSize)) {
                    val placeholders = rowChunk.joinToString(",") { "?" }
                    val args = rowChunk.map { it.toString() }.toTypedArray()
                    if (ftsMode != HistoryFtsMode.NONE) {
                        db.execSQL("DELETE FROM clipboard_history_fts WHERE rowid IN ($placeholders)", args)
                    }
                    db.execSQL("DELETE FROM clipboard_history_body WHERE history_id IN ($placeholders)", args)
                    db.execSQL("DELETE FROM clipboard_history WHERE id IN ($placeholders)", args)
                }

                val orphaned = collectUnreferencedImagePathsInsideTx(db, candidateImages)
                db.setTransactionSuccessful()
                return HistoryBatchDeleteResult(matchedEventIds, orphaned)
            } finally {
                db.endTransaction()
            }
        }
    }

    fun queryPage(
        query: String?,
        kindFilter: String = "all",
        limit: Int = 100,
        offset: Int = 0
    ): HistoryPage {
        val db = readableDatabase
        val totalCount = getTotalCount()
        val planned = HistoryQueryPlanner.buildQuery(query, kindFilter, limit, offset, ftsMode)
        val clampedLimit = limit.coerceIn(1, 500)

        val rows = ArrayList<SyncHistoryItem>(clampedLimit + 1)
        db.rawQuery(planned.sql, planned.args).use { c ->
            while (c.moveToNext()) {
                rows.add(
                    SyncHistoryItem(
                        eventId = c.getString(0),
                        timeMillis = c.getLong(1),
                        isIncoming = c.getInt(2) != 0,
                        kind = c.getString(3),
                        mime = c.getString(4),
                        senderName = c.getString(5),
                        previewText = c.getString(6),
                        fullText = null, // Lazily fetched from clipboard_history_body on click
                        imageFilePath = if (c.isNull(7)) null else c.getString(7),
                        byteSize = c.getInt(8),
                        transportLabel = c.getString(9),
                        statusLabel = c.getString(10),
                        isError = c.getInt(11) != 0,
                        isPendingBackfill = c.getInt(12) != 0,
                        htmlContent = null,
                        rtfContent = null,
                        isPinned = c.getInt(15) != 0,
                        pinnedAtMillis = c.getLong(16),
                        hasHtmlFlag = c.getInt(13) != 0,
                        hasRtfFlag = c.getInt(14) != 0
                    )
                )
            }
        }

        val hasMore = rows.size > clampedLimit
        if (hasMore) rows.removeAt(rows.lastIndex)
        return HistoryPage(rows, hasMore, totalCount)
    }

    fun migrateFromLegacyJsonIfNeeded(legacyFile: File, retentionHours: Int, nowMs: Long): Int {
        if (!legacyFile.exists()) return 0
        synchronized(writeGate) {
            if (getTotalCount() > 0) return 0
            val legacy = runCatching {
                val raw = legacyFile.readText()
                if (raw.isBlank()) emptyList()
                else ProtocolJson.json.decodeFromString<List<SyncHistoryItem>>(raw)
            }.getOrDefault(emptyList())

            if (legacy.isEmpty()) return 0
            val cutoffMs = if (retentionHours > 0) nowMs - retentionHours.toLong() * 3_600_000L else Long.MIN_VALUE

            var imported = 0
            val db = writableDatabase
            db.beginTransactionNonExclusive()
            try {
                for (i in legacy.indices.reversed()) {
                    val item = legacy[i]
                    if (!item.isPinned && retentionHours > 0 && item.timeMillis < cutoffMs) continue
                    val normalized = if (item.isPendingBackfill || item.statusLabel == "发送中" || item.statusLabel == "发送中...") {
                        item.copy(statusLabel = "未同步", isError = true, isPendingBackfill = false)
                    } else {
                        item
                    }
                    if (insertInsideTx(db, normalized).first > 0L) imported++
                }
                db.setTransactionSuccessful()
            } finally {
                db.endTransaction()
            }

            runCatching {
                val bak = File(legacyFile.parentFile, "${legacyFile.name}.migrated.bak")
                if (!legacyFile.renameTo(bak)) {
                    legacyFile.copyTo(bak, overwrite = true)
                    legacyFile.delete()
                }
            }
            AppLogger.info("HistoryDb", "Migrated $imported items from legacy JSON to SQLite.")
            return imported
        }
    }
}
