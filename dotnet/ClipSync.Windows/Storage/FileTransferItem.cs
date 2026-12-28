using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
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
        !IsInProgress && !IsError && !IsCancelled && !string.IsNullOrWhiteSpace(LocalFilePath);

    public string ProgressSummaryText
    {
        get
        {
            if (!IsInProgress) return SizeLabel;
            var pct = Math.Clamp(ProgressPercent, 0, 100);
            var baseText = $"{FileSaveHelper.FormatSize(TransferredBytes)} / {SizeLabel}";
            return string.IsNullOrWhiteSpace(SpeedLabel)
                ? $"{baseText} ({pct:F0}%)"
                : $"{baseText} · {SpeedLabel} ({pct:F0}%)";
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
        double? progressPercent = null)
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
        _isCancelled = isCancelled;
        _transferredBytes = transferredBytes ?? (isInProgress ? 0 : byteSize);
        _progressPercent = progressPercent ?? (isInProgress ? 0 : 100);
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
            IsError = false;
            IsCancelled = false;
            TransportLabel = transportLabel;
            StatusLabel = statusLabel;
            TerminalStateChanged?.Invoke(this);
        });
    }

    public void MarkFailed(string transportLabel, string statusLabel)
    {
        RunOnUi(() =>
        {
            SpeedLabel = string.Empty;
            IsInProgress = false;
            IsError = true;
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
            IsCancelled = true;
            IsError = false;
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

public static class FileSaveHelper
{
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

    public static string CommitIncomingTempFile(string tempPath, string targetDir, string? rawFileName)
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
                return candidate;
            }
            catch (IOException) when (File.Exists(candidate))
            {
                // Race with another incoming file of the same name; retry with next suffix.
            }
        }

        var fallback = Path.Combine(dir, $"{baseName} ({Guid.NewGuid().ToString("N")[..6]}){ext}");
        File.Move(tempPath, fallback, overwrite: false);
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
    /// 启动时清理接收目录中因进程异常退出遗留的 `.clipsync.part` 孤儿临时文件。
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
        }
        catch
        {
            // Ignore cleanup failures.
        }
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
