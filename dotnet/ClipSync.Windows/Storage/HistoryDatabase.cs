using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace ClipSync.Windows.Storage;

/// <summary>
/// 写入或置顶历史记录的返回结果（含被去重替换的旧记录事件 ID 列表，供 UI 同步移除旧项）。
/// </summary>
public sealed record HistoryInsertResult(long RowId, List<string> ReplacedEventIds);

/// <summary>
/// 单条删除历史记录的返回结果（附带关联图片路径与是否仍被其他记录引用）。
/// </summary>
public sealed record HistoryDeleteResult(bool Deleted, string? ImageFilePath, bool ImageStillReferenced);

/// <summary>
/// 清空未置顶剪贴板历史的返回结果（附带被移除的 eventId 列表与保留的置顶条数）。
/// </summary>
public sealed record HistoryClearResult(List<string> DeletedEventIds, int KeptPinnedCount);

/// <summary>
/// 按 eventId 批量删除未置顶历史的返回结果（附带实际删除的 eventId 列表与不再被引用的本地缓存图片路径）。
/// </summary>
public sealed record HistoryBatchDeleteResult(List<string> DeletedEventIds, List<string> OrphanedImagePaths);

public sealed record HistoryRowRecord(
    long Id,
    string EventId,
    long TimeMs,
    bool IsIncoming,
    string Kind,
    string Mime,
    string SenderName,
    string PreviewText,
    string? ImageFilePath,
    int ByteSize,
    string TransportLabel,
    string StatusLabel,
    bool IsError,
    bool IsPendingBackfill,
    bool HasHtml,
    bool HasRtf,
    bool IsPinned,
    long PinnedAtMs);

public sealed record HistoryBodyRecord(
    string? FullText,
    string? HtmlContent,
    string? RtfContent);

public sealed record HistoryPageResult(
    List<HistoryRowRecord> Items,
    bool HasMore,
    int TotalCount);

public enum HistoryFtsMode
{
    None,
    Unicode61,
    Trigram
}

/// <summary>
/// Thread-safe SQLite clipboard history store (WAL mode):
/// - Lightweight main table (clipboard_history) with <= 200 char preview for fast paging
/// - Split heavy payload table (clipboard_history_body) loaded lazily by event_id on copy/paste
/// - FTS5 trigram full-text index (clipboard_history_fts) for millisecond substring search on 10k-100k+ rows
/// - Bounded LIMIT scan fallback for 1-2 char short queries
/// </summary>
public sealed class HistoryDatabase : IDisposable
{
    public const int MaxPreviewChars = 200;

    private static readonly JsonSerializerOptions LegacyJsonOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly string _dbPath;
    private readonly string _connectionString;
    private readonly Lock _writeGate = new();
    private bool _disposed;

    public HistoryFtsMode FtsMode { get; private set; } = HistoryFtsMode.None;

    public HistoryDatabase(string dbPath)
    {
        _dbPath = dbPath;
        var dir = Path.GetDirectoryName(dbPath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Default,
            Pooling = true
        };
        _connectionString = builder.ToString();

        InitializeSchema();
    }

    private SqliteConnection OpenConnection()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 3000;";
        pragma.ExecuteNonQuery();
        return conn;
    }

    private void InitializeSchema()
    {
        lock (_writeGate)
        {
            using var conn = OpenConnection();
            using (var wal = conn.CreateCommand())
            {
                wal.CommandText = "PRAGMA journal_mode = WAL; PRAGMA synchronous = NORMAL;";
                wal.ExecuteNonQuery();
            }

            using (var ddl = conn.CreateCommand())
            {
                ddl.CommandText = """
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
                    );

                    CREATE INDEX IF NOT EXISTS idx_history_order
                        ON clipboard_history(is_pinned DESC, pinned_at_ms DESC, time_ms DESC, id DESC);

                    CREATE INDEX IF NOT EXISTS idx_history_kind_order
                        ON clipboard_history(kind, is_pinned DESC, pinned_at_ms DESC, time_ms DESC, id DESC);

                    CREATE TABLE IF NOT EXISTS clipboard_history_body (
                        history_id   INTEGER PRIMARY KEY REFERENCES clipboard_history(id) ON DELETE CASCADE,
                        full_text    TEXT,
                        html_content TEXT,
                        rtf_content  TEXT
                    );
                    """;
                ddl.ExecuteNonQuery();
            }

            EnsureContentShaColumn(conn);

            FtsMode = EnsureFtsTable(conn);

            // Normalize any stale in-flight or pending-backfill items from a previous process crash/restart
            using var norm = conn.CreateCommand();
            norm.CommandText = """
                UPDATE clipboard_history
                SET status_label = '未同步', is_error = 1, is_pending_backfill = 0
                WHERE is_pending_backfill = 1 OR status_label IN ('发送中', '发送中...');
                """;
            norm.ExecuteNonQuery();
        }
    }

    private static HistoryFtsMode EnsureFtsTable(SqliteConnection conn)
    {
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE VIRTUAL TABLE IF NOT EXISTS clipboard_history_fts USING fts5(
                    content_text,
                    sender_name,
                    tokenize='trigram'
                );
                """;
            cmd.ExecuteNonQuery();
            return HistoryFtsMode.Trigram;
        }
        catch
        {
            // Fallback for older SQLite builds without trigram tokenizer
        }

        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE VIRTUAL TABLE IF NOT EXISTS clipboard_history_fts USING fts5(
                    content_text,
                    sender_name,
                    tokenize='unicode61'
                );
                """;
            cmd.ExecuteNonQuery();
            return HistoryFtsMode.Unicode61;
        }
        catch
        {
            return HistoryFtsMode.None;
        }
    }

    private static void EnsureContentShaColumn(SqliteConnection conn)
    {
        var hasColumn = false;
        using (var info = conn.CreateCommand())
        {
            info.CommandText = "PRAGMA table_info(clipboard_history);";
            using var reader = info.ExecuteReader();
            while (reader.Read())
            {
                if (string.Equals(reader.GetString(1), "content_sha", StringComparison.OrdinalIgnoreCase))
                {
                    hasColumn = true;
                    break;
                }
            }
        }

        if (!hasColumn)
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE clipboard_history ADD COLUMN content_sha TEXT;";
            alter.ExecuteNonQuery();
        }

        using var idx = conn.CreateCommand();
        idx.CommandText = "CREATE INDEX IF NOT EXISTS idx_history_content_sha ON clipboard_history(content_sha);";
        idx.ExecuteNonQuery();
    }

    public static string? ComputeContentSha(string kind, string? fullText, string? previewText, string? explicitSha = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitSha))
            return explicitSha.Trim().ToLowerInvariant();
        if (string.Equals(kind, "text", StringComparison.OrdinalIgnoreCase))
        {
            var text = fullText ?? previewText;
            if (!string.IsNullOrEmpty(text))
                return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
        }
        return null;
    }

    public static string TruncatePreview(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var single = text.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ').Trim();
        return single.Length <= MaxPreviewChars ? single : single[..MaxPreviewChars] + "…";
    }

    public long Insert(
        string eventId,
        long timeMs,
        bool isIncoming,
        string kind,
        string mime,
        string senderName,
        string previewText,
        string? fullText,
        string? htmlContent,
        string? rtfContent,
        string? imageFilePath,
        int byteSize,
        string transportLabel,
        string statusLabel,
        bool isError = false,
        bool isPendingBackfill = false,
        bool isPinned = false,
        long pinnedAtMs = 0,
        string? contentSha = null,
        bool deduplicateUnpinned = true)
    {
        return InsertOrPromote(
            eventId,
            timeMs,
            isIncoming,
            kind,
            mime,
            senderName,
            previewText,
            fullText,
            htmlContent,
            rtfContent,
            imageFilePath,
            byteSize,
            transportLabel,
            statusLabel,
            isError,
            isPendingBackfill,
            isPinned,
            pinnedAtMs,
            contentSha,
            deduplicateUnpinned).RowId;
    }

    public HistoryInsertResult InsertOrPromote(
        string eventId,
        long timeMs,
        bool isIncoming,
        string kind,
        string mime,
        string senderName,
        string previewText,
        string? fullText,
        string? htmlContent,
        string? rtfContent,
        string? imageFilePath,
        int byteSize,
        string transportLabel,
        string statusLabel,
        bool isError = false,
        bool isPendingBackfill = false,
        bool isPinned = false,
        long pinnedAtMs = 0,
        string? contentSha = null,
        bool deduplicateUnpinned = true)
    {
        lock (_writeGate)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            var truncatedPreview = TruncatePreview(previewText);
            var resolvedSha = ComputeContentSha(kind, fullText, previewText, contentSha);
            var replacedEventIds = new List<string>();

            if (deduplicateUnpinned && !isPinned)
            {
                replacedEventIds = RemoveDuplicateUnpinnedLocked(
                    conn, tx, kind, resolvedSha, truncatedPreview, fullText ?? previewText, eventId);
            }

            var id = InsertCore(
                conn,
                tx,
                eventId,
                timeMs,
                isIncoming,
                kind,
                mime,
                senderName,
                truncatedPreview,
                fullText,
                string.IsNullOrWhiteSpace(htmlContent) ? null : htmlContent,
                string.IsNullOrWhiteSpace(rtfContent) ? null : rtfContent,
                imageFilePath,
                byteSize,
                transportLabel,
                statusLabel,
                isError,
                isPendingBackfill,
                isPinned,
                pinnedAtMs,
                resolvedSha);
            tx.Commit();
            return new HistoryInsertResult(id, replacedEventIds);
        }
    }

    public bool TouchToTop(string eventId, long nowUnixMs)
    {
        if (string.IsNullOrWhiteSpace(eventId)) return false;
        lock (_writeGate)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE clipboard_history
                SET time_ms = @nowMs
                WHERE event_id = @eventId AND is_pinned = 0;
                """;
            cmd.Parameters.AddWithValue("@nowMs", nowUnixMs);
            cmd.Parameters.AddWithValue("@eventId", eventId);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    private List<string> RemoveDuplicateUnpinnedLocked(
        SqliteConnection conn,
        SqliteTransaction tx,
        string kind,
        string? contentSha,
        string truncatedPreview,
        string? matchText,
        string incomingEventId)
    {
        var matches = new List<(long Id, string EventId)>();
        var seenIds = new HashSet<long>();

        if (!string.IsNullOrWhiteSpace(contentSha))
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                SELECT id, event_id FROM clipboard_history
                WHERE is_pinned = 0 AND kind = @kind AND content_sha = @sha AND event_id != @incomingEventId;
                """;
            cmd.Parameters.AddWithValue("@kind", kind);
            cmd.Parameters.AddWithValue("@sha", contentSha);
            cmd.Parameters.AddWithValue("@incomingEventId", incomingEventId);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var id = reader.GetInt64(0);
                if (seenIds.Add(id))
                    matches.Add((id, reader.GetString(1)));
            }
        }

        // Also collapse pre-migration legacy unpinned text rows whose content_sha is NULL
        if (string.Equals(kind, "text", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(matchText))
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                SELECT h.id, h.event_id, COALESCE(b.full_text, h.preview_text)
                FROM clipboard_history h
                LEFT JOIN clipboard_history_body b ON b.history_id = h.id
                WHERE h.is_pinned = 0 AND h.content_sha IS NULL AND h.kind = 'text'
                  AND h.preview_text = @preview AND h.event_id != @incomingEventId;
                """;
            cmd.Parameters.AddWithValue("@preview", truncatedPreview);
            cmd.Parameters.AddWithValue("@incomingEventId", incomingEventId);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var id = reader.GetInt64(0);
                var existingText = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
                if (string.Equals(existingText, matchText, StringComparison.Ordinal) && seenIds.Add(id))
                    matches.Add((id, reader.GetString(1)));
            }
        }

        var replacedEventIds = new List<string>(matches.Count);
        foreach (var (id, evtId) in matches)
        {
            if (FtsMode != HistoryFtsMode.None)
            {
                using var ftsDel = conn.CreateCommand();
                ftsDel.Transaction = tx;
                ftsDel.CommandText = "DELETE FROM clipboard_history_fts WHERE rowid = @id;";
                ftsDel.Parameters.AddWithValue("@id", id);
                ftsDel.ExecuteNonQuery();
            }

            using var del = conn.CreateCommand();
            del.Transaction = tx;
            del.CommandText = "DELETE FROM clipboard_history WHERE id = @id;";
            del.Parameters.AddWithValue("@id", id);
            del.ExecuteNonQuery();
            replacedEventIds.Add(evtId);
        }

        return replacedEventIds;
    }

    private long InsertCore(
        SqliteConnection conn,
        SqliteTransaction tx,
        string eventId,
        long timeMs,
        bool isIncoming,
        string kind,
        string mime,
        string senderName,
        string previewText,
        string? fullText,
        string? htmlContent,
        string? rtfContent,
        string? imageFilePath,
        int byteSize,
        string transportLabel,
        string statusLabel,
        bool isError,
        bool isPendingBackfill,
        bool isPinned,
        long pinnedAtMs,
        string? contentSha = null)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT OR IGNORE INTO clipboard_history (
                event_id, time_ms, is_incoming, kind, mime, sender_name, preview_text,
                image_file_path, byte_size, transport_label, status_label,
                is_error, is_pending_backfill, has_html, has_rtf, is_pinned, pinned_at_ms, content_sha
            ) VALUES (
                @eventId, @timeMs, @isIncoming, @kind, @mime, @senderName, @previewText,
                @imageFilePath, @byteSize, @transportLabel, @statusLabel,
                @isError, @isPendingBackfill, @hasHtml, @hasRtf, @isPinned, @pinnedAtMs, @contentSha
            );
            """;
        cmd.Parameters.AddWithValue("@eventId", eventId);
        cmd.Parameters.AddWithValue("@timeMs", timeMs);
        cmd.Parameters.AddWithValue("@isIncoming", isIncoming ? 1 : 0);
        cmd.Parameters.AddWithValue("@kind", kind);
        cmd.Parameters.AddWithValue("@mime", mime);
        cmd.Parameters.AddWithValue("@senderName", senderName);
        cmd.Parameters.AddWithValue("@previewText", previewText);
        cmd.Parameters.AddWithValue("@imageFilePath", (object?)imageFilePath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@byteSize", byteSize);
        cmd.Parameters.AddWithValue("@transportLabel", transportLabel);
        cmd.Parameters.AddWithValue("@statusLabel", statusLabel);
        cmd.Parameters.AddWithValue("@isError", isError ? 1 : 0);
        cmd.Parameters.AddWithValue("@isPendingBackfill", isPendingBackfill ? 1 : 0);
        cmd.Parameters.AddWithValue("@hasHtml", !string.IsNullOrWhiteSpace(htmlContent) ? 1 : 0);
        cmd.Parameters.AddWithValue("@hasRtf", !string.IsNullOrWhiteSpace(rtfContent) ? 1 : 0);
        cmd.Parameters.AddWithValue("@isPinned", isPinned ? 1 : 0);
        cmd.Parameters.AddWithValue("@pinnedAtMs", pinnedAtMs);
        cmd.Parameters.AddWithValue("@contentSha", (object?)contentSha ?? DBNull.Value);

        var rows = cmd.ExecuteNonQuery();
        if (rows == 0)
            return -1;

        long historyId;
        using (var idCmd = conn.CreateCommand())
        {
            idCmd.Transaction = tx;
            idCmd.CommandText = "SELECT last_insert_rowid();";
            historyId = (long)(idCmd.ExecuteScalar() ?? -1L);
        }

        if (fullText is not null || htmlContent is not null || rtfContent is not null)
        {
            using var bodyCmd = conn.CreateCommand();
            bodyCmd.Transaction = tx;
            bodyCmd.CommandText = """
                INSERT OR REPLACE INTO clipboard_history_body (history_id, full_text, html_content, rtf_content)
                VALUES (@historyId, @fullText, @htmlContent, @rtfContent);
                """;
            bodyCmd.Parameters.AddWithValue("@historyId", historyId);
            bodyCmd.Parameters.AddWithValue("@fullText", (object?)fullText ?? DBNull.Value);
            bodyCmd.Parameters.AddWithValue("@htmlContent", (object?)htmlContent ?? DBNull.Value);
            bodyCmd.Parameters.AddWithValue("@rtfContent", (object?)rtfContent ?? DBNull.Value);
            bodyCmd.ExecuteNonQuery();
        }

        if (FtsMode != HistoryFtsMode.None)
        {
            using var ftsCmd = conn.CreateCommand();
            ftsCmd.Transaction = tx;
            ftsCmd.CommandText = """
                INSERT INTO clipboard_history_fts(rowid, content_text, sender_name)
                VALUES (@rowid, @contentText, @senderName);
                """;
            ftsCmd.Parameters.AddWithValue("@rowid", historyId);
            ftsCmd.Parameters.AddWithValue("@contentText", fullText ?? previewText);
            ftsCmd.Parameters.AddWithValue("@senderName", string.Empty);
            ftsCmd.ExecuteNonQuery();
        }

        return historyId;
    }

    public void UpdateStatus(
        string eventId,
        string transportLabel,
        string statusLabel,
        bool isError,
        bool isPendingBackfill)
    {
        lock (_writeGate)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE clipboard_history
                SET transport_label = @transportLabel,
                    status_label = @statusLabel,
                    is_error = @isError,
                    is_pending_backfill = @isPendingBackfill
                WHERE event_id = @eventId;
                """;
            cmd.Parameters.AddWithValue("@transportLabel", transportLabel);
            cmd.Parameters.AddWithValue("@statusLabel", statusLabel);
            cmd.Parameters.AddWithValue("@isError", isError ? 1 : 0);
            cmd.Parameters.AddWithValue("@isPendingBackfill", isPendingBackfill ? 1 : 0);
            cmd.Parameters.AddWithValue("@eventId", eventId);
            cmd.ExecuteNonQuery();
        }
    }

    public void UpdatePin(string eventId, bool isPinned, long pinnedAtMs)
    {
        lock (_writeGate)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE clipboard_history
                SET is_pinned = @isPinned,
                    pinned_at_ms = @pinnedAtMs
                WHERE event_id = @eventId;
                """;
            cmd.Parameters.AddWithValue("@isPinned", isPinned ? 1 : 0);
            cmd.Parameters.AddWithValue("@pinnedAtMs", pinnedAtMs);
            cmd.Parameters.AddWithValue("@eventId", eventId);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// 按 eventId 原子删除单条剪贴板历史（主表、正文外键级联、FTS 索引），并检查图片路径是否仍被其他记录引用。
    /// </summary>
    public HistoryDeleteResult DeleteByEventId(string eventId)
    {
        if (string.IsNullOrWhiteSpace(eventId))
            return new HistoryDeleteResult(false, null, false);

        lock (_writeGate)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();

            long rowId = -1;
            string? imagePath = null;
            using (var lookup = conn.CreateCommand())
            {
                lookup.Transaction = tx;
                lookup.CommandText = "SELECT id, image_file_path FROM clipboard_history WHERE event_id = @eventId LIMIT 1;";
                lookup.Parameters.AddWithValue("@eventId", eventId);
                using var reader = lookup.ExecuteReader();
                if (reader.Read())
                {
                    rowId = reader.GetInt64(0);
                    imagePath = reader.IsDBNull(1) ? null : reader.GetString(1);
                }
            }

            if (rowId < 0)
                return new HistoryDeleteResult(false, null, false);

            if (FtsMode != HistoryFtsMode.None)
            {
                using var ftsDel = conn.CreateCommand();
                ftsDel.Transaction = tx;
                ftsDel.CommandText = "DELETE FROM clipboard_history_fts WHERE rowid = @id;";
                ftsDel.Parameters.AddWithValue("@id", rowId);
                ftsDel.ExecuteNonQuery();
            }

            using (var del = conn.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM clipboard_history WHERE id = @id;";
                del.Parameters.AddWithValue("@id", rowId);
                del.ExecuteNonQuery();
            }

            var stillReferenced = false;
            if (!string.IsNullOrWhiteSpace(imagePath))
            {
                using var refCmd = conn.CreateCommand();
                refCmd.Transaction = tx;
                refCmd.CommandText = "SELECT 1 FROM clipboard_history WHERE image_file_path = @path LIMIT 1;";
                refCmd.Parameters.AddWithValue("@path", imagePath);
                stillReferenced = refCmd.ExecuteScalar() is not null;
            }

            tx.Commit();
            return new HistoryDeleteResult(true, imagePath, stillReferenced);
        }
    }

    public HistoryBodyRecord? GetBody(string eventId)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT b.full_text, b.html_content, b.rtf_content, h.preview_text
            FROM clipboard_history h
            LEFT JOIN clipboard_history_body b ON b.history_id = h.id
            WHERE h.event_id = @eventId
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("@eventId", eventId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;

        var fullText = reader.IsDBNull(0) ? (reader.IsDBNull(3) ? null : reader.GetString(3)) : reader.GetString(0);
        var html = reader.IsDBNull(1) ? null : reader.GetString(1);
        var rtf = reader.IsDBNull(2) ? null : reader.GetString(2);
        return new HistoryBodyRecord(fullText, html, rtf);
    }

    public int GetTotalCount()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM clipboard_history;";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    /// <summary>
    /// 查询当前未置顶剪贴板记录条数。
    /// </summary>
    public int GetUnpinnedCount()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM clipboard_history WHERE is_pinned = 0;";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    public HashSet<string> GetAllActiveImagePaths()
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT image_file_path FROM clipboard_history WHERE image_file_path IS NOT NULL AND image_file_path != '';";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            paths.Add(reader.GetString(0));
        return paths;
    }

    public int PruneExpired(int retentionHours, long? nowUnixMs = null)
    {
        if (retentionHours <= 0) return 0;
        var cutoffMs = (nowUnixMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) - retentionHours * 3_600_000L;

        lock (_writeGate)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();

            if (FtsMode != HistoryFtsMode.None)
            {
                using var ftsDel = conn.CreateCommand();
                ftsDel.Transaction = tx;
                ftsDel.CommandText = """
                    DELETE FROM clipboard_history_fts
                    WHERE rowid IN (SELECT id FROM clipboard_history WHERE is_pinned = 0 AND time_ms < @cutoffMs);
                    """;
                ftsDel.Parameters.AddWithValue("@cutoffMs", cutoffMs);
                ftsDel.ExecuteNonQuery();
            }

            using var del = conn.CreateCommand();
            del.Transaction = tx;
            del.CommandText = "DELETE FROM clipboard_history WHERE is_pinned = 0 AND time_ms < @cutoffMs;";
            del.Parameters.AddWithValue("@cutoffMs", cutoffMs);
            var deleted = del.ExecuteNonQuery();

            tx.Commit();
            return deleted;
        }
    }

    /// <summary>
    /// Clears all non-pinned history rows while preserving pinned texts.
    /// Returns the number of retained pinned rows.
    /// </summary>
    public int ClearUnpinned() => ClearUnpinnedWithIds().KeptPinnedCount;

    /// <summary>
    /// 原子清空全部未置顶剪贴板历史并返回被清空的 eventId 列表与保留置顶条数。
    /// </summary>
    public HistoryClearResult ClearUnpinnedWithIds()
    {
        lock (_writeGate)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();

            var deletedIds = new List<string>();
            using (var sel = conn.CreateCommand())
            {
                sel.Transaction = tx;
                sel.CommandText = "SELECT event_id FROM clipboard_history WHERE is_pinned = 0 ORDER BY time_ms DESC, id DESC;";
                using var reader = sel.ExecuteReader();
                while (reader.Read())
                {
                    if (!reader.IsDBNull(0))
                    {
                        var eid = reader.GetString(0);
                        if (!string.IsNullOrWhiteSpace(eid))
                            deletedIds.Add(eid);
                    }
                }
            }

            if (deletedIds.Count > 0)
            {
                if (FtsMode != HistoryFtsMode.None)
                {
                    using var ftsDel = conn.CreateCommand();
                    ftsDel.Transaction = tx;
                    ftsDel.CommandText = """
                        DELETE FROM clipboard_history_fts
                        WHERE rowid IN (SELECT id FROM clipboard_history WHERE is_pinned = 0);
                        """;
                    ftsDel.ExecuteNonQuery();
                }

                using var del = conn.CreateCommand();
                del.Transaction = tx;
                del.CommandText = "DELETE FROM clipboard_history WHERE is_pinned = 0;";
                del.ExecuteNonQuery();
            }

            int keptPinned;
            using (var cnt = conn.CreateCommand())
            {
                cnt.Transaction = tx;
                cnt.CommandText = "SELECT COUNT(*) FROM clipboard_history;";
                keptPinned = Convert.ToInt32(cnt.ExecuteScalar());
            }

            tx.Commit();
            return new HistoryClearResult(deletedIds, keptPinned);
        }
    }

    /// <summary>
    /// 按 eventId 集合批量原子删除命中的未置顶历史记录（严格保留本机已置顶项与无关记录），返回实际删除项与孤立图片路径。
    /// </summary>
    public HistoryBatchDeleteResult DeleteUnpinnedByEventIds(IReadOnlyCollection<string> eventIds)
    {
        if (eventIds is null || eventIds.Count == 0)
            return new HistoryBatchDeleteResult([], []);

        var normalized = eventIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (normalized.Count == 0)
            return new HistoryBatchDeleteResult([], []);

        lock (_writeGate)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();

            var matchedRowIds = new List<long>();
            var matchedEventIds = new List<string>();
            var candidateImages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            const int sqlChunkSize = 400;
            for (var offset = 0; offset < normalized.Count; offset += sqlChunkSize)
            {
                var count = Math.Min(sqlChunkSize, normalized.Count - offset);
                var placeholders = string.Join(",", Enumerable.Range(0, count).Select(i => $"@p{i}"));

                using var lookup = conn.CreateCommand();
                lookup.Transaction = tx;
                lookup.CommandText = $"SELECT id, event_id, image_file_path FROM clipboard_history WHERE is_pinned = 0 AND event_id IN ({placeholders});";
                for (var i = 0; i < count; i++)
                    lookup.Parameters.AddWithValue($"@p{i}", normalized[offset + i]);

                using var reader = lookup.ExecuteReader();
                while (reader.Read())
                {
                    matchedRowIds.Add(reader.GetInt64(0));
                    matchedEventIds.Add(reader.GetString(1));
                    if (!reader.IsDBNull(2))
                    {
                        var img = reader.GetString(2);
                        if (!string.IsNullOrWhiteSpace(img))
                            candidateImages.Add(img);
                    }
                }
            }

            if (matchedRowIds.Count == 0)
                return new HistoryBatchDeleteResult([], []);

            for (var offset = 0; offset < matchedRowIds.Count; offset += sqlChunkSize)
            {
                var count = Math.Min(sqlChunkSize, matchedRowIds.Count - offset);
                var placeholders = string.Join(",", Enumerable.Range(0, count).Select(i => $"@r{i}"));

                if (FtsMode != HistoryFtsMode.None)
                {
                    using var ftsDel = conn.CreateCommand();
                    ftsDel.Transaction = tx;
                    ftsDel.CommandText = $"DELETE FROM clipboard_history_fts WHERE rowid IN ({placeholders});";
                    for (var i = 0; i < count; i++)
                        ftsDel.Parameters.AddWithValue($"@r{i}", matchedRowIds[offset + i]);
                    ftsDel.ExecuteNonQuery();
                }

                using var del = conn.CreateCommand();
                del.Transaction = tx;
                del.CommandText = $"DELETE FROM clipboard_history WHERE id IN ({placeholders});";
                for (var i = 0; i < count; i++)
                    del.Parameters.AddWithValue($"@r{i}", matchedRowIds[offset + i]);
                del.ExecuteNonQuery();
            }

            var orphanedImages = new List<string>();
            foreach (var img in candidateImages)
            {
                using var refCmd = conn.CreateCommand();
                refCmd.Transaction = tx;
                refCmd.CommandText = "SELECT 1 FROM clipboard_history WHERE image_file_path = @path LIMIT 1;";
                refCmd.Parameters.AddWithValue("@path", img);
                if (refCmd.ExecuteScalar() is null)
                    orphanedImages.Add(img);
            }

            tx.Commit();
            return new HistoryBatchDeleteResult(matchedEventIds, orphanedImages);
        }
    }

    public HistoryPageResult QueryPage(
        string? query,
        string kindFilter = "all",
        int limit = 100,
        int offset = 0,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var clampedLimit = Math.Clamp(limit, 1, 500);
        var clampedOffset = Math.Max(0, offset);

        using var conn = OpenConnection();

        var totalCount = 0;
        using (var cntCmd = conn.CreateCommand())
        {
            cntCmd.CommandText = "SELECT COUNT(*) FROM clipboard_history;";
            using var cntReg = ct.Register(() =>
            {
                try { cntCmd.Cancel(); } catch { }
            });
            try
            {
                totalCount = Convert.ToInt32(cntCmd.ExecuteScalar());
            }
            catch (SqliteException) when (ct.IsCancellationRequested)
            {
                ct.ThrowIfCancellationRequested();
            }
        }

        ct.ThrowIfCancellationRequested();

        var tokens = string.IsNullOrWhiteSpace(query)
            ? []
            : query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var ftsTokens = new List<string>();
        var filterTokens = new List<string>();

        foreach (var tok in tokens)
        {
            if (FtsMode == HistoryFtsMode.Trigram && tok.Length >= 3)
                ftsTokens.Add(tok);
            else
                filterTokens.Add(tok);
        }

        var useFts = FtsMode == HistoryFtsMode.Trigram && ftsTokens.Count > 0;
        var needBodyJoin = filterTokens.Count > 0;

        var sql = new StringBuilder();
        sql.Append("""
            SELECT h.id, h.event_id, h.time_ms, h.is_incoming, h.kind, h.mime,
                   h.sender_name, h.preview_text, h.image_file_path, h.byte_size,
                   h.transport_label, h.status_label, h.is_error, h.is_pending_backfill,
                   h.has_html, h.has_rtf, h.is_pinned, h.pinned_at_ms
            FROM clipboard_history h
            """);

        if (useFts)
            sql.Append(" INNER JOIN clipboard_history_fts f ON f.rowid = h.id");
        if (needBodyJoin)
            sql.Append(" LEFT JOIN clipboard_history_body b ON b.history_id = h.id");

        var where = new List<string>();
        using var cmd = conn.CreateCommand();

        if (kindFilter is "text" or "image")
        {
            where.Add("h.kind = @kindFilter");
            cmd.Parameters.AddWithValue("@kindFilter", kindFilter);
        }

        if (useFts)
        {
            var ftsMatch = string.Join(" AND ", ftsTokens.Select(t => $"content_text : {EscapeFtsPhrase(t)}"));
            where.Add("clipboard_history_fts MATCH @ftsMatch");
            cmd.Parameters.AddWithValue("@ftsMatch", ftsMatch);
        }

        for (var i = 0; i < filterTokens.Count; i++)
        {
            var tok = filterTokens[i];
            var paramName = $"@tok{i}";
            cmd.Parameters.AddWithValue(paramName, $"%{EscapeLike(tok)}%");
            where.Add($"(h.preview_text LIKE {paramName} ESCAPE '\\' OR b.full_text LIKE {paramName} ESCAPE '\\')");
        }

        if (where.Count > 0)
            sql.Append(" WHERE ").Append(string.Join(" AND ", where));

        sql.Append(" ORDER BY h.is_pinned DESC, h.pinned_at_ms DESC, h.time_ms DESC, h.id DESC LIMIT @limitPlusOne OFFSET @offset;");
        cmd.CommandText = sql.ToString();
        cmd.Parameters.AddWithValue("@limitPlusOne", clampedLimit + 1);
        cmd.Parameters.AddWithValue("@offset", clampedOffset);

        var rows = new List<HistoryRowRecord>(clampedLimit + 1);
        using var cmdReg = ct.Register(() =>
        {
            try { cmd.Cancel(); } catch { }
        });
        try
        {
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                rows.Add(new HistoryRowRecord(
                    Id: reader.GetInt64(0),
                    EventId: reader.GetString(1),
                    TimeMs: reader.GetInt64(2),
                    IsIncoming: reader.GetInt32(3) != 0,
                    Kind: reader.GetString(4),
                    Mime: reader.GetString(5),
                    SenderName: reader.GetString(6),
                    PreviewText: reader.GetString(7),
                    ImageFilePath: reader.IsDBNull(8) ? null : reader.GetString(8),
                    ByteSize: reader.GetInt32(9),
                    TransportLabel: reader.GetString(10),
                    StatusLabel: reader.GetString(11),
                    IsError: reader.GetInt32(12) != 0,
                    IsPendingBackfill: reader.GetInt32(13) != 0,
                    HasHtml: reader.GetInt32(14) != 0,
                    HasRtf: reader.GetInt32(15) != 0,
                    IsPinned: reader.GetInt32(16) != 0,
                    PinnedAtMs: reader.GetInt64(17)));
            }
        }
        catch (SqliteException) when (ct.IsCancellationRequested)
        {
            ct.ThrowIfCancellationRequested();
        }

        var hasMore = rows.Count > clampedLimit;
        if (hasMore)
            rows.RemoveAt(rows.Count - 1);

        return new HistoryPageResult(rows, hasMore, totalCount);
    }

    private sealed record LegacyHistoryJsonRecord(
        string EventId,
        long UnixTimeMs,
        bool IsIncoming,
        string Kind,
        string Mime,
        string SenderName,
        string PreviewText,
        string? FullText,
        string? ImageFilePath,
        int ByteSize,
        string TransportLabel,
        string StatusLabel,
        bool IsError,
        bool IsPendingBackfill,
        string? HtmlContent = null,
        string? RtfContent = null,
        bool IsPinned = false,
        long PinnedAtUnixMs = 0);

    /// <summary>
    /// One-time lossless migration from legacy history.json into SQLite when the DB is still empty.
    /// Renames migrated JSON to history.json.migrated.bak.
    /// </summary>
    public int MigrateFromLegacyJsonIfNeeded(string legacyJsonPath, int retentionHours, long? nowUnixMs = null)
    {
        if (!File.Exists(legacyJsonPath))
            return 0;

        lock (_writeGate)
        {
            if (GetTotalCount() > 0)
                return 0;

            List<LegacyHistoryJsonRecord>? records;
            try
            {
                var raw = File.ReadAllText(legacyJsonPath);
                if (string.IsNullOrWhiteSpace(raw)) return 0;
                records = JsonSerializer.Deserialize<List<LegacyHistoryJsonRecord>>(raw, LegacyJsonOpts);
            }
            catch
            {
                return 0;
            }

            if (records is null || records.Count == 0)
                return 0;

            var cutoffMs = retentionHours > 0
                ? (nowUnixMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) - retentionHours * 3_600_000L
                : long.MinValue;

            var imported = 0;
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();

            // Insert oldest-first so AUTOINCREMENT id aligns cleanly with chronological order
            for (var i = records.Count - 1; i >= 0; i--)
            {
                var r = records[i];
                if (!r.IsPinned && retentionHours > 0 && r.UnixTimeMs < cutoffMs)
                    continue;

                var statusLabel = r.StatusLabel;
                var isError = r.IsError;
                if (r.IsPendingBackfill || statusLabel is "发送中" or "发送中...")
                {
                    statusLabel = "未同步";
                    isError = true;
                }

                var id = InsertCore(
                    conn,
                    tx,
                    r.EventId,
                    r.UnixTimeMs,
                    r.IsIncoming,
                    r.Kind,
                    r.Mime,
                    r.SenderName,
                    TruncatePreview(r.PreviewText),
                    r.FullText,
                    string.IsNullOrWhiteSpace(r.HtmlContent) ? null : r.HtmlContent,
                    string.IsNullOrWhiteSpace(r.RtfContent) ? null : r.RtfContent,
                    r.ImageFilePath,
                    r.ByteSize,
                    r.TransportLabel,
                    statusLabel,
                    isError,
                    isPendingBackfill: false,
                    r.IsPinned,
                    r.PinnedAtUnixMs);

                if (id > 0) imported++;
            }

            tx.Commit();

            try
            {
                var bakPath = legacyJsonPath + ".migrated.bak";
                File.Move(legacyJsonPath, bakPath, overwrite: true);
            }
            catch
            {
                // Keep non-fatal if backup rename fails.
            }

            return imported;
        }
    }

    public static string EscapeFtsPhrase(string token) =>
        "\"" + token.Replace("\"", "\"\"") + "\"";

    public static string EscapeLike(string token) =>
        token.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        SqliteConnection.ClearAllPools();
    }
}
