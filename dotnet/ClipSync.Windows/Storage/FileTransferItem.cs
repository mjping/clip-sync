using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using ClipSync.Protocol.Crypto;
using ClipSync.Protocol.Wire;

namespace ClipSync.Windows.Storage;

public sealed class FileTransferItem : INotifyPropertyChanged
{
    private string _fileName;
    private string _transportLabel;
    private string _statusLabel;
    private bool _isError;
    private bool _isInProgress;
    private bool _isPaused;
    private bool _canResume;
    private bool _isCancelled;
    private bool _isUnread;
    private string _localFilePath;
    private long _transferredBytes;
    private double _progressPercent;
    private string _speedLabel = string.Empty;

    public string EventId { get; }
    public DateTime LocalTime { get; }
    public bool IsIncoming { get; }
    public string Mime { get; }
    public string SenderName { get; }
    public long ByteSize { get; }
    /// <summary>定向发送的目标设备 ID（用于重启或暂停后恢复发往同一设备）。</summary>
    public string? TargetDeviceId { get; set; }
    /// <summary>定向发送的目标设备展示名称。</summary>
    public string? TargetDeviceName { get; set; }
    /// <summary>接收端对应的断点续传标识键（用于匹配 `.part` 与删除记录时清理残留）。</summary>
    public string? ResumeKey { get; set; }
    /// <summary>接收文件的发送方设备 ID（用于接收端点击「继续」时向发送方发起续传请求）。</summary>
    public string? SenderDeviceId { get; set; }

    public string DirectionBadge => IsIncoming ? "收" : "发";
    public string TimeLabel =>
        LocalTime.Date == DateTime.Today ? LocalTime.ToString("HH:mm:ss") : LocalTime.ToString("MM-dd HH:mm");
    public string SizeLabel => FileSaveHelper.FormatSize(ByteSize);

    /// <summary>
    /// 传输进入终态（完成、失败、取消）时触发，用于将记录落盘而不受高频进度刷新影响。
    /// </summary>
    public event Action<FileTransferItem>? TerminalStateChanged;

    public string FileName
    {
        get => _fileName;
        set
        {
            if (_fileName != value)
            {
                _fileName = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ExtensionBadge));
            }
        }
    }

    public string ExtensionBadge
    {
        get
        {
            var ext = Path.GetExtension(FileName).TrimStart('.').ToUpperInvariant();
            if (string.IsNullOrWhiteSpace(ext)) return "FILE";
            return ext.Length > 5 ? ext[..5] : ext;
        }
    }

    public string LocalFilePath
    {
        get => _localFilePath;
        set
        {
            if (_localFilePath != value)
            {
                _localFilePath = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(CanOpenFile));
            }
        }
    }

    public string TransportLabel
    {
        get => _transportLabel;
        set { if (_transportLabel != value) { _transportLabel = value; OnPropertyChanged(); } }
    }

    public string StatusLabel
    {
        get => _statusLabel;
        set { if (_statusLabel != value) { _statusLabel = value; OnPropertyChanged(); } }
    }

    public bool IsError
    {
        get => _isError;
        set
        {
            if (_isError != value)
            {
                _isError = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(CanOpenFile));
                OnPropertyChanged(nameof(ShowProgressBar));
                OnPropertyChanged(nameof(ProgressSummaryText));
            }
        }
    }

    public bool IsInProgress
    {
        get => _isInProgress;
        set
        {
            if (_isInProgress != value)
            {
                _isInProgress = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(CanOpenFile));
                OnPropertyChanged(nameof(ShowProgressBar));
                OnPropertyChanged(nameof(ShowPauseButton));
                OnPropertyChanged(nameof(ShowResumeButton));
                OnPropertyChanged(nameof(ShowCancelButton));
                OnPropertyChanged(nameof(ShowDeleteButton));
                OnPropertyChanged(nameof(ProgressSummaryText));
            }
        }
    }

    /// <summary>当前传输是否处于已暂停状态（保留进度与临时分片，可点击继续）。</summary>
    public bool IsPaused
    {
        get => _isPaused;
        set
        {
            if (_isPaused != value)
            {
                _isPaused = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(CanOpenFile));
                OnPropertyChanged(nameof(ShowProgressBar));
                OnPropertyChanged(nameof(ShowResumeButton));
                OnPropertyChanged(nameof(ShowCancelButton));
                OnPropertyChanged(nameof(ShowDeleteButton));
                OnPropertyChanged(nameof(ProgressSummaryText));
            }
        }
    }

    /// <summary>是否允许用户点击「继续」从断点恢复传输。</summary>
    public bool CanResume
    {
        get => _canResume;
        set
        {
            if (_canResume != value)
            {
                _canResume = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ShowProgressBar));
                OnPropertyChanged(nameof(ShowResumeButton));
                OnPropertyChanged(nameof(ProgressSummaryText));
            }
        }
    }

    public bool IsCancelled
    {
        get => _isCancelled;
        set
        {
            if (_isCancelled != value)
            {
                _isCancelled = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(CanOpenFile));
            }
        }
    }

    /// <summary>
    /// 当前会话新收到且尚未被用户查看/打开的文件高亮标记（不写入持久化文件）。
    /// </summary>
    public bool IsUnread
    {
        get => _isUnread;
        set
        {
            if (_isUnread != value)
            {
                _isUnread = value;
                OnPropertyChanged();
            }
        }
    }

    public long TransferredBytes
    {
        get => _transferredBytes;
        set
        {
            if (_transferredBytes != value)
            {
                _transferredBytes = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ProgressSummaryText));
            }
        }
    }

    public double ProgressPercent
    {
        get => _progressPercent;
        set
        {
            if (Math.Abs(_progressPercent - value) > 0.01)
            {
                _progressPercent = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ProgressSummaryText));
            }
        }
    }

    public string SpeedLabel
    {
        get => _speedLabel;
        set
        {
            if (_speedLabel != value)
            {
                _speedLabel = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ProgressSummaryText));
            }
        }
    }

    public bool CanOpenFile =>
        !IsInProgress && !IsPaused && !IsError && !IsCancelled && !string.IsNullOrWhiteSpace(LocalFilePath);

    public bool ShowProgressBar => IsInProgress || IsPaused || (IsError && CanResume);
    public bool ShowPauseButton => IsInProgress;
    public bool ShowResumeButton => !IsInProgress && CanResume;
    public bool ShowCancelButton => IsInProgress || IsPaused;
    public bool ShowDeleteButton => !IsInProgress && !IsPaused;

    public string ProgressSummaryText
    {
        get
        {
            if (!ShowProgressBar) return SizeLabel;
            var pct = Math.Clamp(ProgressPercent, 0, 100);
            var baseText = $"{FileSaveHelper.FormatSize(TransferredBytes)} / {SizeLabel}";
            return IsInProgress && !string.IsNullOrWhiteSpace(SpeedLabel)
                ? $"{baseText} · {SpeedLabel} ({pct:F0}%)"
                : $"{baseText} ({pct:F0}%)";
        }
    }

    public FileTransferItem(
        string eventId,
        DateTime localTime,
        bool isIncoming,
        string fileName,
        string mime,
        string senderName,
        string localFilePath,
        long byteSize,
        string transportLabel,
        string statusLabel,
        bool isError = false,
        bool isInProgress = false,
        bool isCancelled = false,
        long? transferredBytes = null,
        double? progressPercent = null,
        bool isPaused = false,
        bool canResume = false,
        string? targetDeviceId = null,
        string? targetDeviceName = null,
        string? resumeKey = null,
        string? senderDeviceId = null)
    {
        EventId = eventId;
        LocalTime = localTime;
        IsIncoming = isIncoming;
        _fileName = fileName;
        Mime = mime;
        SenderName = senderName;
        _localFilePath = localFilePath;
        ByteSize = byteSize;
        _transportLabel = transportLabel;
        _statusLabel = statusLabel;
        _isError = isError;
        _isInProgress = isInProgress;
        _isPaused = isPaused;
        _canResume = canResume;
        _isCancelled = isCancelled;
        TargetDeviceId = targetDeviceId;
        TargetDeviceName = targetDeviceName;
        ResumeKey = resumeKey;
        SenderDeviceId = senderDeviceId;
        _transferredBytes = transferredBytes ?? (isInProgress || isPaused ? 0 : byteSize);
        _progressPercent = progressPercent ?? (isInProgress || isPaused ? 0 : 100);
    }

    public void UpdateProgress(long transferredBytes, double speedBytesPerSec, string? transportLabel = null, string? statusLabel = null)
    {
        RunOnUi(() =>
        {
            TransferredBytes = Math.Clamp(transferredBytes, 0, ByteSize);
            ProgressPercent = ByteSize > 0 ? Math.Clamp(TransferredBytes * 100.0 / ByteSize, 0, 100) : 0;
            SpeedLabel = speedBytesPerSec > 0 ? $"{FileSaveHelper.FormatSize((long)speedBytesPerSec)}/s" : string.Empty;
            if (transportLabel is not null) TransportLabel = transportLabel;
            if (statusLabel is not null) StatusLabel = statusLabel;
        });
    }

    public void MarkResuming(string transportLabel, string statusLabel, long? transferredBytes = null)
    {
        RunOnUi(() =>
        {
            if (transferredBytes.HasValue)
            {
                TransferredBytes = Math.Clamp(transferredBytes.Value, 0, ByteSize);
                ProgressPercent = ByteSize > 0 ? Math.Clamp(TransferredBytes * 100.0 / ByteSize, 0, 100) : 0;
            }
            SpeedLabel = string.Empty;
            IsPaused = false;
            IsError = false;
            IsCancelled = false;
            CanResume = false;
            IsInProgress = true;
            TransportLabel = transportLabel;
            StatusLabel = statusLabel;
        });
    }

    public void MarkPaused(string statusLabel, string? transportLabel = null, bool canResume = true, long? transferredBytes = null)
    {
        RunOnUi(() =>
        {
            if (transferredBytes.HasValue)
            {
                TransferredBytes = Math.Clamp(transferredBytes.Value, 0, ByteSize);
                ProgressPercent = ByteSize > 0 ? Math.Clamp(TransferredBytes * 100.0 / ByteSize, 0, 100) : 0;
            }
            SpeedLabel = string.Empty;
            IsInProgress = false;
            IsError = false;
            IsCancelled = false;
            IsPaused = true;
            CanResume = canResume;
            if (transportLabel is not null) TransportLabel = transportLabel;
            StatusLabel = statusLabel;
            TerminalStateChanged?.Invoke(this);
        });
    }

    public void MarkCompleted(string finalFileName, string localFilePath, string transportLabel, string statusLabel)
    {
        RunOnUi(() =>
        {
            FileName = finalFileName;
            LocalFilePath = localFilePath;
            TransferredBytes = ByteSize;
            ProgressPercent = 100;
            SpeedLabel = string.Empty;
            IsInProgress = false;
            IsPaused = false;
            IsError = false;
            IsCancelled = false;
            CanResume = false;
            ResumeKey = null;
            TransportLabel = transportLabel;
            StatusLabel = statusLabel;
            TerminalStateChanged?.Invoke(this);
        });
    }

    public void MarkFailed(string transportLabel, string statusLabel, bool canResume = false)
    {
        RunOnUi(() =>
        {
            SpeedLabel = string.Empty;
            IsInProgress = false;
            IsPaused = false;
            IsError = true;
            CanResume = canResume;
            TransportLabel = transportLabel;
            StatusLabel = statusLabel;
            TerminalStateChanged?.Invoke(this);
        });
    }

    public void MarkCancelled(string statusLabel, string? transportLabel = null)
    {
        RunOnUi(() =>
        {
            SpeedLabel = string.Empty;
            IsInProgress = false;
            IsPaused = false;
            IsCancelled = true;
            IsError = false;
            CanResume = false;
            ResumeKey = null;
            if (transportLabel is not null) TransportLabel = transportLabel;
            StatusLabel = statusLabel;
            TerminalStateChanged?.Invoke(this);
        });
    }

    private static void RunOnUi(Action action)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
            action();
        else
            dispatcher.InvokeAsync(action);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// 接收端断点续传旁路元数据（与 `.clipsync.part` 同目录落盘，用于校验文件匹配与已落盘分片数）。
/// </summary>
public sealed record IncomingResumeMetadata(
    string ResumeKey,
    string SenderId,
    string SenderName,
    string FileName,
    string Mime,
    long TotalBytes,
    int ChunkSize,
    long TotalChunks,
    string FileFingerprint,
    long ReceivedChunks,
    string? UiEventId,
    long UpdatedAtMs);

/// <summary>
/// 打开的可续传接收临时文件句柄与已确认分片进度。
/// </summary>
public sealed record ResumableIncomingFile(
    string TempPath,
    string? MetaPath,
    string? ResumeKey,
    FileStream Stream,
    long ResumeChunks,
    string? ExistingUiEventId);

public static class FileSaveHelper
{
    private const string PartsSubDirName = ".clipsync-parts";
    private static readonly JsonSerializerOptions ResumeJsonOpts = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true
    };

    public static string SaveIncomingFile(string targetDir, string? rawFileName, byte[] data)
    {
        var candidate = ReserveUniqueTargetPath(targetDir, rawFileName);
        File.WriteAllBytes(candidate, data);
        return candidate;
    }

    public static (string TempPath, FileStream Stream) OpenIncomingTempFile(string targetDir, string transferId)
    {
        var dir = ResolveDownloadDir(targetDir);
        Directory.CreateDirectory(dir);
        var safeId = ClipboardPayload.SanitizeFileName(transferId);
        var tempPath = Path.Combine(dir, $".{safeId}-{Guid.NewGuid():N}.clipsync.part");
        var stream = new FileStream(
            tempPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 256 * 1024,
            useAsync: true);
        return (tempPath, stream);
    }

    /// <summary>
    /// 按断点键打开或复用下载目录 `.clipsync-parts` 下的 `.part` 临时文件（自动按完整分片边界截断对齐）。
    /// </summary>
    public static ResumableIncomingFile OpenResumableIncomingTempFile(
        string targetDir,
        string transferId,
        string? resumeKey,
        FileStreamMeta meta)
    {
        if (string.IsNullOrWhiteSpace(resumeKey) || string.IsNullOrWhiteSpace(meta.FileFingerprint))
        {
            var (legacyPath, legacyStream) = OpenIncomingTempFile(targetDir, transferId);
            return new ResumableIncomingFile(legacyPath, null, null, legacyStream, 0, null);
        }

        var partsDir = GetPartsDir(targetDir);
        Directory.CreateDirectory(partsDir);
        TryMarkDirectoryHidden(partsDir);

        var safeKey = ClipboardPayload.SanitizeFileName(resumeKey);
        var partPath = Path.Combine(partsDir, $".{safeKey}.clipsync.part");
        var metaPath = Path.Combine(partsDir, $".{safeKey}.clipsync.resume.json");

        long resumeChunks = 0;
        string? existingUiEventId = null;
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var saved = TryReadResumeMetadata(metaPath);

        if (saved is not null &&
            File.Exists(partPath) &&
            nowMs - saved.UpdatedAtMs <= ProtocolConstants.FileResumePartTtlMs &&
            string.Equals(saved.ResumeKey, resumeKey, StringComparison.Ordinal) &&
            string.Equals(saved.SenderId, meta.SenderId, StringComparison.Ordinal) &&
            string.Equals(saved.FileName, meta.FileName, StringComparison.Ordinal) &&
            saved.TotalBytes == meta.TotalBytes &&
            saved.ChunkSize == meta.ChunkSize &&
            saved.TotalChunks == meta.TotalChunks &&
            string.Equals(saved.FileFingerprint, meta.FileFingerprint, StringComparison.OrdinalIgnoreCase))
        {
            var actualLen = new FileInfo(partPath).Length;
            var chunksOnDisk = actualLen / meta.ChunkSize;
            var maxResumable = Math.Max(0L, meta.TotalChunks - 1L);
            resumeChunks = Math.Clamp(Math.Min(saved.ReceivedChunks, chunksOnDisk), 0L, maxResumable);
            existingUiEventId = saved.UiEventId;
        }

        var stream = new FileStream(
            partPath,
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.None,
            bufferSize: 256 * 1024,
            useAsync: true);

        var alignedOffset = resumeChunks * meta.ChunkSize;
        if (stream.Length != alignedOffset)
            stream.SetLength(alignedOffset);
        stream.Seek(alignedOffset, SeekOrigin.Begin);

        return new ResumableIncomingFile(partPath, metaPath, resumeKey, stream, resumeChunks, existingUiEventId);
    }

    public static void SaveResumeMetadata(string? metaPath, IncomingResumeMetadata meta)
    {
        if (string.IsNullOrWhiteSpace(metaPath)) return;
        try
        {
            var dir = Path.GetDirectoryName(metaPath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);
            var tmp = metaPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(meta, ResumeJsonOpts));
            File.Move(tmp, metaPath, overwrite: true);
        }
        catch
        {
            // Ignore transient metadata persistence failure.
        }
    }

    public static IncomingResumeMetadata? TryReadResumeMetadataByKey(string? targetDir, string? resumeKey)
    {
        if (string.IsNullOrWhiteSpace(resumeKey)) return null;
        var partsDir = GetPartsDir(targetDir ?? string.Empty);
        var safeKey = ClipboardPayload.SanitizeFileName(resumeKey);
        var metaPath = Path.Combine(partsDir, $".{safeKey}.clipsync.resume.json");
        var partPath = Path.Combine(partsDir, $".{safeKey}.clipsync.part");
        if (!File.Exists(partPath)) return null;
        var meta = TryReadResumeMetadata(metaPath);
        if (meta is null) return null;
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        return nowMs - meta.UpdatedAtMs <= ProtocolConstants.FileResumePartTtlMs ? meta : null;
    }

    public static bool HasValidResumePart(string? targetDir, string? resumeKey) =>
        TryReadResumeMetadataByKey(targetDir, resumeKey) is { ReceivedChunks: > 0 };

    public static void DeleteResumeArtifacts(string? targetDir, string? resumeKey)
    {
        if (string.IsNullOrWhiteSpace(resumeKey)) return;
        var partsDir = GetPartsDir(targetDir ?? string.Empty);
        var safeKey = ClipboardPayload.SanitizeFileName(resumeKey);
        DeleteTempFileQuietly(Path.Combine(partsDir, $".{safeKey}.clipsync.part"));
        DeleteTempFileQuietly(Path.Combine(partsDir, $".{safeKey}.clipsync.resume.json"));
    }

    public static string CommitIncomingTempFile(string tempPath, string targetDir, string? rawFileName, string? metaPath = null)
    {
        var dir = ResolveDownloadDir(targetDir);
        Directory.CreateDirectory(dir);
        var safeName = ClipboardPayload.SanitizeFileName(rawFileName);
        var baseName = Path.GetFileNameWithoutExtension(safeName);
        var ext = Path.GetExtension(safeName);
        if (string.IsNullOrWhiteSpace(baseName)) baseName = "file";

        for (var index = 0; index < 10_000; index++)
        {
            var candidate = index == 0
                ? Path.Combine(dir, safeName)
                : Path.Combine(dir, $"{baseName} ({index}){ext}");

            if (File.Exists(candidate))
                continue;

            try
            {
                File.Move(tempPath, candidate);
                DeleteTempFileQuietly(metaPath);
                return candidate;
            }
            catch (IOException) when (File.Exists(candidate))
            {
                // Race with another incoming file of the same name; retry with next suffix.
            }
        }

        var fallback = Path.Combine(dir, $"{baseName} ({Guid.NewGuid().ToString("N")[..6]}){ext}");
        File.Move(tempPath, fallback, overwrite: false);
        DeleteTempFileQuietly(metaPath);
        return fallback;
    }

    public static void DeleteTempFileQuietly(string? tempPath)
    {
        if (string.IsNullOrWhiteSpace(tempPath)) return;
        try
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }
        catch
        {
            // Ignore cleanup failure on already-removed or locked files.
        }
    }

    /// <summary>
    /// 启动时清理根目录遗留旧格式 `.clipsync.part` 及 `.clipsync-parts` 中超过 24 小时或损坏的过期断点文件。
    /// </summary>
    public static void CleanupOrphanTempFiles(string? targetDir)
    {
        try
        {
            var dir = ResolveDownloadDir(targetDir ?? string.Empty);
            if (!Directory.Exists(dir)) return;
            foreach (var path in Directory.EnumerateFiles(dir, "*.clipsync.part"))
            {
                DeleteTempFileQuietly(path);
            }

            var partsDir = Path.Combine(dir, PartsSubDirName);
            if (!Directory.Exists(partsDir)) return;

            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var validPartFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var metaPath in Directory.EnumerateFiles(partsDir, "*.clipsync.resume.json"))
            {
                var meta = TryReadResumeMetadata(metaPath);
                var expectedPart = metaPath.Replace(".clipsync.resume.json", ".clipsync.part", StringComparison.OrdinalIgnoreCase);
                if (meta is null ||
                    meta.ReceivedChunks <= 0 ||
                    nowMs - meta.UpdatedAtMs > ProtocolConstants.FileResumePartTtlMs ||
                    !File.Exists(expectedPart))
                {
                    DeleteTempFileQuietly(metaPath);
                    DeleteTempFileQuietly(expectedPart);
                }
                else
                {
                    validPartFiles.Add(expectedPart);
                }
            }

            foreach (var partPath in Directory.EnumerateFiles(partsDir, "*.clipsync.part"))
            {
                if (!validPartFiles.Contains(partPath))
                {
                    DeleteTempFileQuietly(partPath);
                }
            }

            foreach (var tmpPath in Directory.EnumerateFiles(partsDir, "*.tmp"))
            {
                DeleteTempFileQuietly(tmpPath);
            }
        }
        catch
        {
            // Ignore cleanup failures.
        }
    }

    private static string GetPartsDir(string targetDir) =>
        Path.Combine(ResolveDownloadDir(targetDir), PartsSubDirName);

    private static IncomingResumeMetadata? TryReadResumeMetadata(string metaPath)
    {
        try
        {
            if (!File.Exists(metaPath)) return null;
            var json = File.ReadAllText(metaPath);
            if (string.IsNullOrWhiteSpace(json)) return null;
            return JsonSerializer.Deserialize<IncomingResumeMetadata>(json, ResumeJsonOpts);
        }
        catch
        {
            return null;
        }
    }

    private static void TryMarkDirectoryHidden(string dir)
    {
        try
        {
            var attrs = File.GetAttributes(dir);
            if ((attrs & FileAttributes.Hidden) == 0)
                File.SetAttributes(dir, attrs | FileAttributes.Hidden);
        }
        catch { }
    }

    private static string ResolveDownloadDir(string targetDir) =>
        string.IsNullOrWhiteSpace(targetDir) ? AppSettingsStore.DefaultFileDownloadDir : targetDir;

    private static string ReserveUniqueTargetPath(string targetDir, string? rawFileName)
    {
        var dir = ResolveDownloadDir(targetDir);
        Directory.CreateDirectory(dir);

        var safeName = ClipboardPayload.SanitizeFileName(rawFileName);
        var baseName = Path.GetFileNameWithoutExtension(safeName);
        var ext = Path.GetExtension(safeName);
        if (string.IsNullOrWhiteSpace(baseName)) baseName = "file";

        var candidate = Path.Combine(dir, safeName);
        var index = 1;
        while (File.Exists(candidate))
        {
            candidate = Path.Combine(dir, $"{baseName} ({index}){ext}");
            index++;
        }

        return candidate;
    }

    public static string GuessMimeFromFileName(string fileName) =>
        Path.GetExtension(fileName).ToLowerInvariant() switch
        {
            ".txt" or ".log" or ".md" or ".csv" => "text/plain",
            ".json" => "application/json",
            ".xml" => "application/xml",
            ".pdf" => "application/pdf",
            ".png" => ProtocolConstants.MimeImagePng,
            ".jpg" or ".jpeg" => ProtocolConstants.MimeImageJpeg,
            ".webp" => ProtocolConstants.MimeImageWebp,
            ".gif" => "image/gif",
            ".zip" => "application/zip",
            ".7z" => "application/x-7z-compressed",
            ".rar" => "application/vnd.rar",
            ".tar" => "application/x-tar",
            ".gz" => "application/gzip",
            ".apk" => "application/vnd.android.package-archive",
            ".mp4" => "video/mp4",
            ".mkv" => "video/x-matroska",
            ".mov" => "video/quicktime",
            ".mp3" => "audio/mpeg",
            ".wav" => "audio/wav",
            ".flac" => "audio/flac",
            ".doc" or ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            ".xls" or ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            ".ppt" or ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
            _ => ProtocolConstants.MimeOctetStream
        };

    public static string FormatSize(long bytes)
    {
        if (bytes < 1024L) return $"{bytes} B";
        if (bytes < 1024L * 1024L) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024L * 1024L) return $"{bytes / (1024.0 * 1024.0):F2} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
    }
}
