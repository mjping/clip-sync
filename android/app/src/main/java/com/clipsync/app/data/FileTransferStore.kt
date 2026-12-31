package com.clipsync.app.data

import android.content.ContentValues
import android.content.Context
import android.content.Intent
import android.net.Uri
import android.os.Environment
import android.os.ParcelFileDescriptor
import android.provider.DocumentsContract
import android.provider.MediaStore
import android.provider.OpenableColumns
import androidx.core.content.FileProvider
import com.clipsync.app.crypto.ClipboardPayload
import com.clipsync.app.protocol.ProtocolConstants
import com.clipsync.app.protocol.ProtocolJson
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.serialization.Serializable
import kotlinx.serialization.encodeToString
import java.io.BufferedOutputStream
import java.io.File
import java.io.FileOutputStream
import java.io.InputStream
import java.io.OutputStream
import java.util.Locale
import java.util.UUID

/**
 * 单条文件传输记录（支持持久化至本地 JSON 文件并在应用重启后恢复）。
 *
 * @property eventId 传输唯一事件 ID
 * @property timeMillis 传输开始时间戳（毫秒）
 * @property isIncoming 是否为接收文件（`false` 表示本机发送）
 * @property fileName 文件展示名
 * @property mime 文件 MIME 类型
 * @property senderName 对端设备名称或发送目标展示文案
 * @property localUri 本地文件访问 URI（MediaStore / FileProvider / SAF）
 * @property byteSize 文件总字节数
 * @property transportLabel 传输通道标签（如局域网、中转、离线）
 * @property statusLabel 当前状态文案
 * @property isError 是否传输失败
 * @property isInProgress 是否仍在传输中（仅运行态为 `true`，重启加载时自动归一化为中断）
 * @property isCancelled 是否已取消
 * @property transferredBytes 已传输字节数
 * @property progressPercent 当前进度百分比（0~100）
 * @property speedLabel 实时速率展示文本
 */
@Serializable
data class FileTransferItem(
    val eventId: String,
    val timeMillis: Long,
    val isIncoming: Boolean,
    val fileName: String,
    val mime: String,
    val senderName: String,
    val localUri: String,
    val byteSize: Long,
    val transportLabel: String,
    val statusLabel: String,
    val isError: Boolean = false,
    val isInProgress: Boolean = false,
    val isCancelled: Boolean = false,
    val transferredBytes: Long = if (isInProgress) 0L else byteSize,
    val progressPercent: Int = if (isInProgress) 0 else 100,
    val speedLabel: String = ""
) {
    val canOpenFile: Boolean
        get() = !isInProgress && !isError && !isCancelled && localUri.isNotBlank()
}

data class LocalFileSource(
    val fileName: String,
    val mime: String,
    val byteSize: Long,
    val localUri: String,
    val uri: Uri,
    val preopenedPfd: ParcelFileDescriptor? = null
) {
    fun closeQuietly() {
        runCatching { preopenedPfd?.close() }
    }
}

interface IncomingFileSink {
    val outputStream: OutputStream
    fun commit(): Pair<String, String>
    fun abort()
}

/**
 * 单条文件传输记录删除结果。
 *
 * @property removedRecord 是否成功从传输记录列表中移除
 * @property deletedLocalFile 是否已删除对应的本地文件
 * @property localFileDeleteFailed 勾选删除本地文件但实际删除失败
 */
data class RemoveFileTransferResult(
    val removedRecord: Boolean,
    val deletedLocalFile: Boolean = false,
    val localFileDeleteFailed: Boolean = false
)

/**
 * 批量清空已完成文件传输记录的结果。
 *
 * @property removedRecordCount 移除的已完成传输记录条数
 * @property deletedLocalFileCount 成功删除的本机已收到文件个数
 * @property failedLocalFileCount 尝试删除但失败的本机已收到文件个数
 */
data class ClearFileTransfersResult(
    val removedRecordCount: Int,
    val deletedLocalFileCount: Int = 0,
    val failedLocalFileCount: Int = 0
)

class FileTransferStore internal constructor(
    private val context: Context?,
    private val fallbackDir: File,
    private val recordsFile: File? = null,
    private val maxItems: Int = DEFAULT_MAX_ITEMS
) {
    constructor(context: Context) : this(
        context = context.applicationContext,
        fallbackDir = File(context.applicationContext.filesDir, "received_files"),
        recordsFile = File(context.applicationContext.filesDir, RECORDS_FILE_NAME),
        maxItems = DEFAULT_MAX_ITEMS
    )

    private val _items = MutableStateFlow<List<FileTransferItem>>(emptyList())
    val items: StateFlow<List<FileTransferItem>> = _items.asStateFlow()

    private val gate = Any()

    init {
        fallbackDir.mkdirs()
        cleanupOrphanPartFiles()
        val rawLoaded = loadPersistedItems()
        val normalized = normalizeLoadedItems(rawLoaded)
        _items.value = normalized
        if (rawLoaded != normalized) {
            persistSnapshot(normalized)
        }
    }

    private fun requireContext(): Context =
        checkNotNull(context) { "Android Context is required for file storage operations" }

    fun add(item: FileTransferItem) {
        synchronized(gate) {
            val list = _items.value.filterNot { it.eventId == item.eventId }.toMutableList()
            list.add(0, item)
            val dropped = trimExcessItems(list)
            _items.value = list
            persistSnapshot(list)
            releaseDroppedUriPermissions(dropped, list)
        }
    }

    fun updateStatus(eventId: String, transportLabel: String, statusLabel: String, isError: Boolean = false) {
        synchronized(gate) {
            var changed = false
            val updated = _items.value.map {
                if (it.eventId == eventId) {
                    changed = true
                    it.copy(
                        transportLabel = transportLabel,
                        statusLabel = statusLabel,
                        isError = isError,
                        isInProgress = false,
                        speedLabel = ""
                    )
                } else it
            }
            if (changed) {
                _items.value = updated
                persistSnapshot(updated)
            }
        }
    }

    fun updateProgress(
        eventId: String,
        transferredBytes: Long,
        speedBytesPerSec: Double,
        transportLabel: String? = null,
        statusLabel: String? = null
    ) {
        synchronized(gate) {
            _items.value = _items.value.map {
                if (it.eventId == eventId) {
                    val clamped = transferredBytes.coerceIn(0L, it.byteSize.coerceAtLeast(1L))
                    val pct = if (it.byteSize > 0L) ((clamped * 100.0) / it.byteSize).toInt().coerceIn(0, 100) else 0
                    val speed = if (speedBytesPerSec > 0.0) "${formatSize(speedBytesPerSec.toLong())}/s" else ""
                    it.copy(
                        transferredBytes = clamped,
                        progressPercent = pct,
                        speedLabel = speed,
                        transportLabel = transportLabel ?: it.transportLabel,
                        statusLabel = statusLabel ?: it.statusLabel,
                        isInProgress = true,
                        isError = false,
                        isCancelled = false
                    )
                } else it
            }
        }
    }

    fun markCompleted(
        eventId: String,
        finalFileName: String,
        localUri: String,
        transportLabel: String,
        statusLabel: String
    ) {
        synchronized(gate) {
            var changed = false
            val updated = _items.value.map {
                if (it.eventId == eventId) {
                    changed = true
                    it.copy(
                        fileName = finalFileName,
                        localUri = localUri,
                        transferredBytes = it.byteSize,
                        progressPercent = 100,
                        speedLabel = "",
                        isInProgress = false,
                        isError = false,
                        isCancelled = false,
                        transportLabel = transportLabel,
                        statusLabel = statusLabel
                    )
                } else it
            }
            if (changed) {
                _items.value = updated
                persistSnapshot(updated)
            }
        }
    }

    fun markFailed(eventId: String, transportLabel: String, statusLabel: String) {
        synchronized(gate) {
            var changed = false
            val updated = _items.value.map {
                if (it.eventId == eventId) {
                    changed = true
                    it.copy(
                        speedLabel = "",
                        isInProgress = false,
                        isError = true,
                        transportLabel = transportLabel,
                        statusLabel = statusLabel
                    )
                } else it
            }
            if (changed) {
                _items.value = updated
                persistSnapshot(updated)
            }
        }
    }

    fun markCancelled(eventId: String, statusLabel: String, transportLabel: String? = null) {
        synchronized(gate) {
            var changed = false
            val updated = _items.value.map {
                if (it.eventId == eventId) {
                    changed = true
                    it.copy(
                        speedLabel = "",
                        isInProgress = false,
                        isCancelled = true,
                        isError = false,
                        transportLabel = transportLabel ?: it.transportLabel,
                        statusLabel = statusLabel
                    )
                } else it
            }
            if (changed) {
                _items.value = updated
                persistSnapshot(updated)
            }
        }
    }

    /** 判断该传输记录关联的本地文件是否仍存在且支持应用直接删除（仅允许删除收到的文件副本，保护发送的原文件）。 */
    fun canDeleteLocalFile(item: FileTransferItem): Boolean {
        if (!item.isIncoming || item.isInProgress || item.isError || item.isCancelled || item.localUri.isBlank()) {
            return false
        }
        val uriStr = item.localUri.trim()
        if (uriStr.startsWith("file:", ignoreCase = true)) {
            val file = parseLocalFileUri(uriStr) ?: return false
            return file.exists() && file.isFile
        }
        val ctx = context ?: return false
        val uri = runCatching { Uri.parse(uriStr) }.getOrNull() ?: return false
        if (!"content".equals(uri.scheme, ignoreCase = true)) return false
        return contentUriExists(ctx, uri)
    }

    fun removeByEventId(eventId: String): Boolean =
        deleteRecord(eventId, deleteLocalFile = false).removedRecord

    /**
     * 按 eventId 删除单条已结束的文件传输记录，并按需删除未被其他记录引用的本地文件。
     */
    fun deleteRecord(eventId: String, deleteLocalFile: Boolean = false): RemoveFileTransferResult {
        if (eventId.isBlank()) return RemoveFileTransferResult(removedRecord = false)
        val target: FileTransferItem
        val stillReferencedByOther: Boolean
        synchronized(gate) {
            val current = _items.value
            val found = current.firstOrNull { it.eventId == eventId }
                ?: return RemoveFileTransferResult(removedRecord = false)
            if (found.isInProgress) return RemoveFileTransferResult(removedRecord = false)
            val kept = current.filterNot { it.eventId == eventId }
            _items.value = kept
            persistSnapshot(kept)
            releaseDroppedUriPermissions(listOf(found), kept)
            target = found
            stillReferencedByOther = found.localUri.isNotBlank() && kept.any { it.localUri == found.localUri }
        }

        if (!deleteLocalFile || !target.isIncoming || target.localUri.isBlank() || stillReferencedByOther) {
            return RemoveFileTransferResult(removedRecord = true)
        }

        val deleted = deleteLocalFileQuietly(target)
        return RemoveFileTransferResult(
            removedRecord = true,
            deletedLocalFile = deleted,
            localFileDeleteFailed = !deleted
        )
    }

    private fun deleteLocalFileQuietly(item: FileTransferItem): Boolean {
        val uriStr = item.localUri.trim()
        if (uriStr.startsWith("file:", ignoreCase = true)) {
            val file = parseLocalFileUri(uriStr) ?: return false
            return runCatching { !file.exists() || file.delete() }.getOrDefault(false)
        }
        val ctx = context ?: return false
        val uri = runCatching { Uri.parse(uriStr) }.getOrNull() ?: return false
        if (!"content".equals(uri.scheme, ignoreCase = true)) return false

        val deletedByResolver = runCatching {
            ctx.contentResolver.delete(uri, null, null) > 0
        }.getOrDefault(false)
        if (deletedByResolver) return true

        val deletedByDoc = runCatching {
            if (DocumentsContract.isDocumentUri(ctx, uri)) {
                DocumentsContract.deleteDocument(ctx.contentResolver, uri)
            } else {
                false
            }
        }.getOrDefault(false)
        if (deletedByDoc) return true

        return !contentUriExists(ctx, uri)
    }

    private fun parseLocalFileUri(uriStr: String): File? = runCatching {
        File(java.net.URI(uriStr))
    }.getOrNull()

    private fun contentUriExists(ctx: Context, uri: Uri): Boolean {
        val opened = runCatching {
            ctx.contentResolver.openAssetFileDescriptor(uri, "r")?.use { true } ?: false
        }.getOrDefault(false)
        if (opened) return true
        return runCatching {
            ctx.contentResolver.query(uri, arrayOf(OpenableColumns.DISPLAY_NAME), null, null, null)?.use {
                it.moveToFirst()
            } ?: false
        }.getOrDefault(false)
    }

    /**
     * 统计已完成记录中可安全删除的本机已收到文件数量（自动去重、跳过发送原文件及仍被进行中任务引用的 URI）。
     */
    fun countDeletableFinishedReceivedFiles(): Int {
        val finished: List<FileTransferItem>
        val inProgressUris: Set<String>
        synchronized(gate) {
            val (inProg, fin) = _items.value.partition { it.isInProgress }
            finished = fin
            inProgressUris = inProg.mapNotNullTo(HashSet()) { it.localUri.trim().takeIf(String::isNotEmpty) }
        }
        val seenUris = HashSet<String>()
        var count = 0
        for (item in finished) {
            val uri = item.localUri.trim()
            if (uri.isEmpty() || uri in inProgressUris || !seenUris.add(uri)) continue
            if (canDeleteLocalFile(item)) count++
        }
        return count
    }

    /**
     * 清空全部已完成的文件传输记录（保留进行中的传输），并按需删除本机已收到的文件副本（保护发出的原文件）。
     */
    fun clearFinishedWithResult(deleteLocalFiles: Boolean = false): ClearFileTransfersResult {
        val dropped: List<FileTransferItem>
        val keptUris: Set<String>
        synchronized(gate) {
            val current = _items.value
            val (kept, fin) = current.partition { it.isInProgress }
            if (fin.isEmpty()) return ClearFileTransfersResult(removedRecordCount = 0)
            _items.value = kept
            persistSnapshot(kept)
            releaseDroppedUriPermissions(fin, kept)
            dropped = fin
            keptUris = kept.mapNotNullTo(HashSet()) { it.localUri.trim().takeIf(String::isNotEmpty) }
        }

        if (!deleteLocalFiles) {
            return ClearFileTransfersResult(removedRecordCount = dropped.size)
        }

        val seenUris = HashSet<String>()
        var deletedCount = 0
        var failedCount = 0
        for (item in dropped) {
            if (!item.isIncoming || item.isError || item.isCancelled) continue
            val uri = item.localUri.trim()
            if (uri.isEmpty() || uri in keptUris || !seenUris.add(uri)) continue
            if (!canDeleteLocalFile(item)) continue
            if (deleteLocalFileQuietly(item)) {
                deletedCount++
            } else {
                failedCount++
            }
        }
        return ClearFileTransfersResult(
            removedRecordCount = dropped.size,
            deletedLocalFileCount = deletedCount,
            failedLocalFileCount = failedCount
        )
    }

    fun clearFinished() {
        clearFinishedWithResult(deleteLocalFiles = false)
    }

    fun clear() {
        clearFinished()
    }

    private fun trimExcessItems(list: MutableList<FileTransferItem>): List<FileTransferItem> {
        if (list.size <= maxItems) return emptyList()
        val dropped = ArrayList<FileTransferItem>()
        while (list.size > maxItems) {
            val idx = list.indexOfLast { !it.isInProgress }.takeIf { it >= 0 } ?: list.lastIndex
            dropped.add(list.removeAt(idx))
        }
        return dropped
    }

    private fun loadPersistedItems(): List<FileTransferItem> {
        val file = recordsFile ?: return emptyList()
        if (!file.exists()) return emptyList()
        return runCatching {
            val raw = file.readText(Charsets.UTF_8)
            if (raw.isBlank()) emptyList()
            else ProtocolJson.json.decodeFromString<List<FileTransferItem>>(raw)
        }.onFailure { err ->
            AppLogger.warn("FileTransferStore", "Failed to load persisted file transfer records: ${err.message}")
        }.getOrDefault(emptyList())
    }

    private fun normalizeLoadedItems(raw: List<FileTransferItem>): List<FileTransferItem> {
        if (raw.isEmpty()) return emptyList()
        val seen = HashSet<String>(raw.size)
        val normalized = ArrayList<FileTransferItem>(minOf(raw.size, maxItems))
        for (item in raw) {
            if (item.eventId.isBlank() || !seen.add(item.eventId)) continue
            val fixed = if (item.isInProgress) {
                val safeTransport = if (item.transportLabel.isBlank() || item.transportLabel == "准备中") {
                    "中断"
                } else {
                    item.transportLabel
                }
                item.copy(
                    isInProgress = false,
                    isError = true,
                    isCancelled = false,
                    speedLabel = "",
                    transportLabel = safeTransport,
                    statusLabel = if (item.isIncoming) "接收中断" else "发送中断"
                )
            } else {
                item
            }
            normalized.add(fixed)
            if (normalized.size >= maxItems) break
        }
        return normalized
    }

    private fun persistSnapshot(items: List<FileTransferItem>) {
        val file = recordsFile ?: return
        runCatching {
            file.parentFile?.mkdirs()
            val tmp = File(file.parentFile, "${file.name}.tmp")
            val payload = ProtocolJson.json.encodeToString(items).toByteArray(Charsets.UTF_8)
            FileOutputStream(tmp).use { fos ->
                fos.write(payload)
                fos.flush()
                runCatching { fos.fd.sync() }
            }
            if (!tmp.renameTo(file)) {
                tmp.copyTo(file, overwrite = true)
                tmp.delete()
            }
        }.onFailure { err ->
            AppLogger.warn("FileTransferStore", "Failed to persist file transfer records: ${err.message}")
        }
    }

    private fun cleanupOrphanPartFiles() {
        runCatching {
            fallbackDir.listFiles()?.forEach { file ->
                if (file.isFile && file.name.endsWith(".clipsync.part")) {
                    runCatching { file.delete() }
                }
            }
        }
    }

    private fun releaseDroppedUriPermissions(
        dropped: List<FileTransferItem>,
        kept: List<FileTransferItem>
    ) {
        val ctx = context ?: return
        if (dropped.isEmpty()) return
        val keptUris = kept.asSequence().map { it.localUri }.filter { it.isNotBlank() }.toHashSet()
        val candidateUris = dropped.asSequence()
            .filter { !it.isIncoming && it.localUri.isNotBlank() && it.localUri !in keptUris }
            .map { it.localUri }
            .toSet()
        if (candidateUris.isEmpty()) return

        runCatching {
            val resolver = ctx.contentResolver
            for (perm in resolver.persistedUriPermissions) {
                if (perm.isReadPermission && perm.uri.toString() in candidateUris) {
                    runCatching {
                        resolver.releasePersistableUriPermission(perm.uri, Intent.FLAG_GRANT_READ_URI_PERMISSION)
                    }
                }
            }
        }
    }

    fun openIncomingFileSink(rawFileName: String?, mime: String, transferId: String): IncomingFileSink {
        val ctx = requireContext()
        val safeName = ClipboardPayload.sanitizeFileName(rawFileName)
        val resolvedMime = mime.ifBlank { guessMimeFromName(safeName) }

        val mediaSink = runCatching {
            val resolver = ctx.contentResolver
            val values = ContentValues().apply {
                put(MediaStore.Downloads.DISPLAY_NAME, safeName)
                put(MediaStore.Downloads.MIME_TYPE, resolvedMime)
                put(MediaStore.Downloads.RELATIVE_PATH, "${Environment.DIRECTORY_DOWNLOADS}/ClipSync")
                put(MediaStore.Downloads.IS_PENDING, 1)
            }
            val uri = resolver.insert(MediaStore.Downloads.EXTERNAL_CONTENT_URI, values)
                ?: error("MediaStore insert returned null")
            val rawOut = try {
                resolver.openOutputStream(uri) ?: error("Unable to open MediaStore output stream")
            } catch (t: Throwable) {
                runCatching { resolver.delete(uri, null, null) }
                throw t
            }
            val bufferedOut = BufferedOutputStream(rawOut, 256 * 1024)

            object : IncomingFileSink {
                @Volatile
                private var closed = false

                override val outputStream: OutputStream = bufferedOut

                override fun commit(): Pair<String, String> {
                    if (!closed) {
                        closed = true
                        bufferedOut.flush()
                        bufferedOut.close()
                    }
                    val done = ContentValues().apply { put(MediaStore.Downloads.IS_PENDING, 0) }
                    resolver.update(uri, done, null, null)
                    val actualName = queryDisplayName(uri) ?: safeName
                    return Pair(actualName, uri.toString())
                }

                override fun abort() {
                    if (!closed) {
                        closed = true
                        runCatching { bufferedOut.close() }
                    }
                    runCatching { resolver.delete(uri, null, null) }
                }
            }
        }.getOrNull()

        if (mediaSink != null) return mediaSink

        // Fallback: streaming write to a .clipsync.part temp file in app-private storage, atomic rename on commit
        fallbackDir.mkdirs()
        val safeId = ClipboardPayload.sanitizeFileName(transferId)
        val partFile = File(fallbackDir, ".$safeId-${UUID.randomUUID().toString().take(8)}.clipsync.part")
        val bufferedOut = BufferedOutputStream(FileOutputStream(partFile), 256 * 1024)

        return object : IncomingFileSink {
            @Volatile
            private var closed = false

            override val outputStream: OutputStream = bufferedOut

            override fun commit(): Pair<String, String> {
                if (!closed) {
                    closed = true
                    bufferedOut.flush()
                    bufferedOut.close()
                }
                val dot = safeName.lastIndexOf('.')
                val stem = if (dot > 0) safeName.substring(0, dot) else safeName
                val ext = if (dot > 0) safeName.substring(dot) else ""
                var target = File(fallbackDir, safeName)
                var idx = 1
                while (target.exists()) {
                    target = File(fallbackDir, "$stem ($idx)$ext")
                    idx++
                }
                if (!partFile.renameTo(target)) {
                    partFile.copyTo(target, overwrite = false)
                    partFile.delete()
                }
                val providerUri = FileProvider.getUriForFile(ctx, "${ctx.packageName}.fileprovider", target)
                return Pair(target.name, providerUri.toString())
            }

            override fun abort() {
                if (!closed) {
                    closed = true
                    runCatching { bufferedOut.close() }
                }
                runCatching { if (partFile.exists()) partFile.delete() }
            }
        }
    }

    fun saveIncomingFile(rawFileName: String?, mime: String, bytes: ByteArray): Pair<String, String> {
        val sink = openIncomingFileSink(rawFileName, mime, UUID.randomUUID().toString().take(12))
        return try {
            sink.outputStream.write(bytes)
            sink.commit()
        } catch (t: Throwable) {
            sink.abort()
            throw t
        }
    }

    fun inspectFileUri(uri: Uri, preopenFd: Boolean = false): Result<LocalFileSource> {
        return runCatching {
            val resolver = requireContext().contentResolver
            val (queriedName, queriedSize) = queryDisplayNameAndSize(uri)
            val name = ClipboardPayload.sanitizeFileName(
                queriedName ?: uri.lastPathSegment?.substringAfterLast('/') ?: "file.bin"
            )
            val mime = resolver.getType(uri)?.takeIf { it.isNotBlank() } ?: guessMimeFromName(name)

            val pfd = if (preopenFd) resolver.openFileDescriptor(uri, "r") else null
            try {
                var size = queriedSize
                if (size <= 0L && pfd != null && pfd.statSize > 0L) {
                    size = pfd.statSize
                }
                if (size <= 0L) {
                    size = runCatching {
                        resolver.openAssetFileDescriptor(uri, "r")?.use { it.length } ?: -1L
                    }.getOrDefault(-1L)
                }
                if (size <= 0L) {
                    // Last-resort constant-memory streaming byte count for providers that omit SIZE
                    size = countStreamBytes(uri)
                }
                if (size <= 0L) {
                    error("无法发送空文件：$name")
                }

                LocalFileSource(
                    fileName = name,
                    mime = mime,
                    byteSize = size,
                    localUri = uri.toString(),
                    uri = uri,
                    preopenedPfd = pfd
                )
            } catch (t: Throwable) {
                runCatching { pfd?.close() }
                throw t
            }
        }
    }

    fun openInputStream(source: LocalFileSource): InputStream {
        if (source.preopenedPfd != null) {
            return ParcelFileDescriptor.AutoCloseInputStream(source.preopenedPfd)
        }
        return requireContext().contentResolver.openInputStream(source.uri)
            ?: error("无法读取所选文件：${source.fileName}")
    }

    private fun countStreamBytes(uri: Uri): Long {
        var total = 0L
        requireContext().contentResolver.openInputStream(uri)?.use { input ->
            val buf = ByteArray(64 * 1024)
            while (true) {
                val n = input.read(buf)
                if (n <= 0) break
                total += n
            }
        } ?: error("无法打开所选文件")
        return total
    }

    private fun queryDisplayName(uri: Uri): String? = queryDisplayNameAndSize(uri).first

    private fun queryDisplayNameAndSize(uri: Uri): Pair<String?, Long> {
        return runCatching {
            requireContext().contentResolver.query(
                uri,
                arrayOf(OpenableColumns.DISPLAY_NAME, OpenableColumns.SIZE),
                null,
                null,
                null
            )?.use { c ->
                if (!c.moveToFirst()) return@use Pair(null, -1L)
                val nameIdx = c.getColumnIndex(OpenableColumns.DISPLAY_NAME)
                val sizeIdx = c.getColumnIndex(OpenableColumns.SIZE)
                val name = if (nameIdx >= 0 && !c.isNull(nameIdx)) c.getString(nameIdx)?.takeIf { it.isNotBlank() } else null
                val size = if (sizeIdx >= 0 && !c.isNull(sizeIdx)) c.getLong(sizeIdx) else -1L
                Pair(name, size)
            } ?: Pair(null, -1L)
        }.getOrDefault(Pair(null, -1L))
    }

    companion object {
        const val DEFAULT_MAX_ITEMS = 100
        const val RECORDS_FILE_NAME = "file_transfers.json"

        fun formatSize(bytes: Long): String = when {
            bytes < 1024L -> "$bytes B"
            bytes < 1024L * 1024L -> String.format(Locale.US, "%.1f KB", bytes / 1024.0)
            bytes < 1024L * 1024L * 1024L -> String.format(Locale.US, "%.2f MB", bytes / (1024.0 * 1024.0))
            else -> String.format(Locale.US, "%.2f GB", bytes / (1024.0 * 1024.0 * 1024.0))
        }

        fun extensionBadge(fileName: String): String {
            val ext = fileName.substringAfterLast('.', "").uppercase(Locale.ROOT)
            if (ext.isBlank() || ext == fileName.uppercase(Locale.ROOT)) return "FILE"
            return if (ext.length > 5) ext.substring(0, 5) else ext
        }

        fun guessMimeFromName(fileName: String): String = when (fileName.substringAfterLast('.', "").lowercase(Locale.ROOT)) {
            "txt", "log", "md", "csv" -> "text/plain"
            "json" -> "application/json"
            "xml" -> "application/xml"
            "pdf" -> "application/pdf"
            "png" -> ProtocolConstants.MIME_IMAGE_PNG
            "jpg", "jpeg" -> ProtocolConstants.MIME_IMAGE_JPEG
            "webp" -> ProtocolConstants.MIME_IMAGE_WEBP
            "gif" -> "image/gif"
            "zip" -> "application/zip"
            "7z" -> "application/x-7z-compressed"
            "rar" -> "application/vnd.rar"
            "apk" -> "application/vnd.android.package-archive"
            "mp4" -> "video/mp4"
            "mkv" -> "video/x-matroska"
            "mov" -> "video/quicktime"
            "mp3" -> "audio/mpeg"
            "wav" -> "audio/wav"
            "flac" -> "audio/flac"
            "doc", "docx" -> "application/vnd.openxmlformats-officedocument.wordprocessingml.document"
            "xls", "xlsx" -> "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"
            "ppt", "pptx" -> "application/vnd.openxmlformats-officedocument.presentationml.presentation"
            else -> ProtocolConstants.MIME_OCTET_STREAM
        }
    }
}
