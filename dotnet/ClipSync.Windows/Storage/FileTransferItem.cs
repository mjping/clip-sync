using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using ClipSync.Protocol.Crypto;
using ClipSync.Protocol.Wire;

namespace ClipSync.Windows.Storage;

public sealed class FileTransferItem : INotifyPropertyChanged
{
    private string _transportLabel;
    private string _statusLabel;
    private bool _isError;
    private string _localFilePath;

    public string EventId { get; }
    public DateTime LocalTime { get; }
    public bool IsIncoming { get; }
    public string FileName { get; }
    public string Mime { get; }
    public string SenderName { get; }
    public long ByteSize { get; }

    public string DirectionBadge => IsIncoming ? "收" : "发";
    public string TimeLabel => LocalTime.ToString("HH:mm:ss");
    public string SizeLabel => FileSaveHelper.FormatSize(ByteSize);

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
        set { if (_localFilePath != value) { _localFilePath = value; OnPropertyChanged(); } }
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
        set { if (_isError != value) { _isError = value; OnPropertyChanged(); } }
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
        bool isError = false)
    {
        EventId = eventId;
        LocalTime = localTime;
        IsIncoming = isIncoming;
        FileName = fileName;
        Mime = mime;
        SenderName = senderName;
        _localFilePath = localFilePath;
        ByteSize = byteSize;
        _transportLabel = transportLabel;
        _statusLabel = statusLabel;
        _isError = isError;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public static class FileSaveHelper
{
    public static string SaveIncomingFile(string targetDir, string? rawFileName, byte[] data)
    {
        var dir = string.IsNullOrWhiteSpace(targetDir) ? AppSettingsStore.DefaultFileDownloadDir : targetDir;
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

        File.WriteAllBytes(candidate, data);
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
            ".apk" => "application/vnd.android.package-archive",
            ".mp4" => "video/mp4",
            ".mp3" => "audio/mpeg",
            ".wav" => "audio/wav",
            ".doc" or ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            ".xls" or ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            ".ppt" or ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
            _ => ProtocolConstants.MimeOctetStream
        };

    public static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        return $"{bytes / (1024.0 * 1024.0):F2} MB";
    }
}
