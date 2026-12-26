using System.Globalization;
using System.Text;

namespace ClipSync.Protocol.Diagnostics;

/// <summary>
/// Lightweight, privacy-safe daily file logger with automatic daily cleanup of previous days' logs
/// and a single-day size cap to prevent unbounded disk growth during error loops.
/// </summary>
public sealed class DailyFileLogger : IDisposable
{
    public const long DefaultMaxDailyBytes = 10L * 1024L * 1024L;
    private const int TailKeepBytes = 2 * 1024 * 1024;

    private readonly string _logDir;
    private readonly string _filePrefix;
    private readonly long _maxDailyBytes;
    private readonly Func<DateTime> _nowProvider;
    private readonly Lock _gate = new();
    private readonly Timer? _cleanupTimer;

    private DateOnly _lastCleanupDate;
    private bool _disposed;

    public string LogDirectory => _logDir;

    public DailyFileLogger(
        string logDirectory,
        string filePrefix = "clipsync",
        long maxDailyBytes = DefaultMaxDailyBytes,
        bool enablePeriodicCleanup = true,
        Func<DateTime>? nowProvider = null)
    {
        _logDir = logDirectory;
        _filePrefix = filePrefix;
        _maxDailyBytes = Math.Max(64 * 1024, maxDailyBytes);
        _nowProvider = nowProvider ?? (() => DateTime.Now);

        TryEnsureDirAndCleanup(_nowProvider());

        if (enablePeriodicCleanup)
        {
            _cleanupTimer = new Timer(
                _ => CleanupOldLogs(),
                state: null,
                dueTime: TimeSpan.FromHours(1),
                period: TimeSpan.FromHours(1));
        }
    }

    public string GetLogFilePath(DateOnly date) =>
        Path.Combine(_logDir, $"{_filePrefix}-{date:yyyy-MM-dd}.log");

    public string GetTodayLogFilePath() =>
        GetLogFilePath(DateOnly.FromDateTime(_nowProvider()));

    public void Info(string tag, string message) => Write("INFO", tag, message, null);
    public void Warn(string tag, string message, Exception? ex = null) => Write("WARN", tag, message, ex);
    public void Error(string tag, string message, Exception? ex = null) => Write("ERROR", tag, message, ex);

    public void Write(string level, string tag, string message, Exception? ex = null)
    {
        if (_disposed) return;

        var now = _nowProvider();
        var today = DateOnly.FromDateTime(now);
        var line = FormatLine(now, level, tag, message, ex);

        lock (_gate)
        {
            if (_disposed) return;
            try
            {
                Directory.CreateDirectory(_logDir);
                if (today != _lastCleanupDate)
                {
                    CleanupOldLogsLocked(today);
                }

                var path = GetLogFilePath(today);
                AppendLineWithCapLocked(path, line);
            }
            catch
            {
                // Logging must never crash the application.
            }
        }
    }

    public int CleanupOldLogs()
    {
        var today = DateOnly.FromDateTime(_nowProvider());
        lock (_gate)
        {
            if (_disposed) return 0;
            return CleanupOldLogsLocked(today);
        }
    }

    private void TryEnsureDirAndCleanup(DateTime now)
    {
        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(_logDir);
                CleanupOldLogsLocked(DateOnly.FromDateTime(now));
            }
            catch
            {
                // Ignore unwritable log directory at startup.
            }
        }
    }

    private int CleanupOldLogsLocked(DateOnly today)
    {
        _lastCleanupDate = today;
        var deleted = 0;
        try
        {
            if (!Directory.Exists(_logDir)) return 0;

            var prefixWithDash = _filePrefix + "-";
            foreach (var filePath in Directory.EnumerateFiles(_logDir, "*.log"))
            {
                var fileName = Path.GetFileName(filePath);
                if (TryParseLogDate(fileName, prefixWithDash, out var fileDate))
                {
                    if (fileDate < today && TryDeleteFile(filePath))
                        deleted++;
                }
                else
                {
                    var lastWriteDate = DateOnly.FromDateTime(File.GetLastWriteTime(filePath));
                    if (lastWriteDate < today && TryDeleteFile(filePath))
                        deleted++;
                }
            }
        }
        catch
        {
            // Ignore cleanup errors.
        }
        return deleted;
    }

    private void AppendLineWithCapLocked(string path, string line)
    {
        var bytes = Encoding.UTF8.GetBytes(line);

        if (File.Exists(path))
        {
            var currentLen = new FileInfo(path).Length;
            if (currentLen + bytes.Length > _maxDailyBytes)
            {
                TrimLogFileLocked(path);
            }
        }

        using var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        fs.Write(bytes, 0, bytes.Length);
        fs.Flush();
    }

    private void TrimLogFileLocked(string path)
    {
        try
        {
            var keep = (int)Math.Min(TailKeepBytes, _maxDailyBytes / 2);
            byte[] tail;
            using (var readFs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                var start = Math.Max(0, readFs.Length - keep);
                readFs.Seek(start, SeekOrigin.Begin);
                var len = (int)(readFs.Length - start);
                tail = new byte[len];
                var totalRead = 0;
                while (totalRead < len)
                {
                    var n = readFs.Read(tail, totalRead, len - totalRead);
                    if (n <= 0) break;
                    totalRead += n;
                }
                if (totalRead != len)
                    Array.Resize(ref tail, totalRead);
            }

            // Align to the next newline so we don't leave a split UTF-8 character or broken line.
            var firstNewline = Array.IndexOf(tail, (byte)'\n');
            var offset = firstNewline >= 0 && firstNewline + 1 < tail.Length ? firstNewline + 1 : 0;

            var marker = Encoding.UTF8.GetBytes($"[{_nowProvider():yyyy-MM-dd HH:mm:ss.fff}] [WARN] [Logger] Daily log exceeded {_maxDailyBytes / (1024 * 1024)} MB cap; trimmed older entries.{Environment.NewLine}");
            using var writeFs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
            writeFs.Write(marker, 0, marker.Length);
            writeFs.Write(tail, offset, tail.Length - offset);
            writeFs.Flush();
        }
        catch
        {
            // Fallback: truncate cleanly if tail copy fails.
            try { File.WriteAllText(path, string.Empty, Encoding.UTF8); } catch { }
        }
    }

    private static bool TryParseLogDate(string fileName, string prefixWithDash, out DateOnly date)
    {
        date = default;
        if (!fileName.StartsWith(prefixWithDash, StringComparison.OrdinalIgnoreCase) ||
            !fileName.EndsWith(".log", StringComparison.OrdinalIgnoreCase))
            return false;

        var datePart = fileName[prefixWithDash.Length..^4];
        return DateOnly.TryParseExact(datePart, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
    }

    private static bool TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string FormatLine(DateTime now, string level, string tag, string message, Exception? ex)
    {
        var sb = new StringBuilder(160);
        sb.Append('[').Append(now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)).Append("] ");
        sb.Append('[').Append(level).Append("] ");
        sb.Append('[').Append(tag).Append("] ");
        sb.Append(message);
        if (ex is not null)
        {
            sb.Append(" | ").Append(ex.GetType().Name).Append(": ").Append(ex.Message);
            if (!string.IsNullOrWhiteSpace(ex.StackTrace))
            {
                sb.AppendLine();
                sb.Append(ex.StackTrace);
            }
        }
        sb.AppendLine();
        return sb.ToString();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _cleanupTimer?.Dispose();
    }
}
