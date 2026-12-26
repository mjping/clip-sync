using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ClipSync.Protocol.Wire;

namespace ClipSync.Windows.Storage;

/// <summary>
/// Lightweight UI view-model for a single clipboard history card.
/// Full text / HTML / RTF bodies live in SQLite (clipboard_history_body) and are fetched lazily on copy/paste.
/// </summary>
public sealed class SyncHistoryItem : INotifyPropertyChanged
{
    private string _transportLabel;
    private string _statusLabel;
    private bool _isError;
    private bool _isPendingBackfill;
    private bool _isPinned;
    private long _pinnedAtUnixMs;
    private ImageSource? _thumbnailImage;
    private bool _thumbnailLoaded;

    public string EventId { get; }
    public DateTime LocalTime { get; }
    public bool IsIncoming { get; }
    public string Kind { get; }
    public string Mime { get; }
    public string SenderName { get; }
    public string PreviewText { get; }
    public bool HasHtml { get; }
    public bool HasRtf { get; }
    public string? ImageFilePath { get; }
    public int ByteSize { get; }

    public string DirectionBadge => IsIncoming ? "收" : "发";
    public bool HasRichContent => HasHtml || HasRtf;
    public bool CanPin => true;
    public string KindBadge =>
        Kind == ProtocolConstants.KindImage ? "图片" :
        HasRtf ? "富文本" :
        HasHtml ? "HTML" :
        "文本";
    public string TimeLabel =>
        LocalTime.Date == DateTime.Today ? LocalTime.ToString("HH:mm:ss") : LocalTime.ToString("MM-dd HH:mm");
    public string ImageSizeLabel => FileSaveHelper.FormatSize(ByteSize);
    public bool HasImagePreview =>
        Kind == ProtocolConstants.KindImage &&
        !string.IsNullOrWhiteSpace(ImageFilePath) &&
        File.Exists(ImageFilePath);

    public ImageSource? ThumbnailImage
    {
        get
        {
            if (!_thumbnailLoaded)
            {
                _thumbnailLoaded = true;
                _thumbnailImage = LoadThumbnailSafe(ImageFilePath);
            }
            return _thumbnailImage;
        }
    }

    private static ImageSource? LoadThumbnailSafe(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return null;

        try
        {
            var bytes = File.ReadAllBytes(path);
            using var ms = new MemoryStream(bytes, writable: false);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            if (bytes.Length > 64 * 1024)
                bmp.DecodePixelHeight = 220;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    public string TransportLabel
    {
        get => _transportLabel;
        set
        {
            if (_transportLabel != value)
            {
                _transportLabel = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(DisplayBadgeText));
            }
        }
    }

    public string StatusLabel
    {
        get => _statusLabel;
        set
        {
            if (_statusLabel != value)
            {
                _statusLabel = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(DisplayBadgeText));
            }
        }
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
                OnPropertyChanged(nameof(DisplayBadgeText));
            }
        }
    }

    public bool IsPendingBackfill
    {
        get => _isPendingBackfill;
        set
        {
            if (_isPendingBackfill != value)
            {
                _isPendingBackfill = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(DisplayBadgeText));
            }
        }
    }

    public bool IsPinned
    {
        get => _isPinned;
        set
        {
            if (_isPinned != value)
            {
                _isPinned = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(PinTooltip));
            }
        }
    }

    public long PinnedAtUnixMs
    {
        get => _pinnedAtUnixMs;
        set => _pinnedAtUnixMs = value;
    }

    public string PinTooltip => _isPinned ? "取消置顶" : "置顶";

    public string DisplayBadgeText =>
        _isPendingBackfill ? "待补发" :
        _isError ? (_statusLabel == "失败" ? "失败" : "未同步") :
        _statusLabel is "发送中" or "发送中..." ? "发送中" :
        string.IsNullOrWhiteSpace(_transportLabel) ? "已同步" : _transportLabel;

    public SyncHistoryItem(
        string eventId,
        DateTime localTime,
        bool isIncoming,
        string kind,
        string mime,
        string senderName,
        string previewText,
        string? imageFilePath,
        int byteSize,
        string transportLabel,
        string statusLabel,
        bool isError = false,
        bool isPendingBackfill = false,
        bool hasHtml = false,
        bool hasRtf = false,
        bool isPinned = false,
        long pinnedAtUnixMs = 0)
    {
        EventId = eventId;
        LocalTime = localTime;
        IsIncoming = isIncoming;
        Kind = kind;
        Mime = mime;
        SenderName = senderName;
        PreviewText = previewText;
        HasHtml = hasHtml;
        HasRtf = hasRtf;
        ImageFilePath = imageFilePath;
        ByteSize = byteSize;
        _transportLabel = transportLabel;
        _statusLabel = statusLabel;
        _isError = isError;
        _isPendingBackfill = isPendingBackfill;
        _isPinned = isPinned;
        _pinnedAtUnixMs = pinnedAtUnixMs;
    }

    public static SyncHistoryItem FromRow(HistoryRowRecord row) => new(
        eventId: row.EventId,
        localTime: DateTimeOffset.FromUnixTimeMilliseconds(row.TimeMs).LocalDateTime,
        isIncoming: row.IsIncoming,
        kind: row.Kind,
        mime: row.Mime,
        senderName: row.SenderName,
        previewText: row.PreviewText,
        imageFilePath: row.ImageFilePath,
        byteSize: row.ByteSize,
        transportLabel: row.TransportLabel,
        statusLabel: row.StatusLabel,
        isError: row.IsError,
        isPendingBackfill: row.IsPendingBackfill,
        hasHtml: row.HasHtml,
        hasRtf: row.HasRtf,
        isPinned: row.IsPinned,
        pinnedAtUnixMs: row.PinnedAtMs);

    public static int CompareDisplayOrder(SyncHistoryItem a, SyncHistoryItem b)
    {
        if (a.IsPinned != b.IsPinned)
            return a.IsPinned ? -1 : 1;
        if (a.IsPinned)
        {
            var pinCmp = b.PinnedAtUnixMs.CompareTo(a.PinnedAtUnixMs);
            if (pinCmp != 0) return pinCmp;
        }
        return b.LocalTime.CompareTo(a.LocalTime);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public static class ImageCacheHelper
{
    public static string SaveImage(string eventId, string mime, byte[] bytes)
    {
        Directory.CreateDirectory(AppSettingsStore.ImageCacheDir);
        var ext = mime switch
        {
            ProtocolConstants.MimeImageJpeg => ".jpg",
            ProtocolConstants.MimeImageWebp => ".webp",
            _ => ".png"
        };

        var safeId = string.Concat(eventId.Where(c => char.IsLetterOrDigit(c) || c == '-' || c == '_'));
        var path = Path.Combine(AppSettingsStore.ImageCacheDir, $"{safeId}{ext}");
        File.WriteAllBytes(path, bytes);
        return path;
    }

    public static void PruneExpiredImages(int retentionHours, IReadOnlySet<string> activeImagePaths)
    {
        if (retentionHours <= 0 || !Directory.Exists(AppSettingsStore.ImageCacheDir))
            return;

        try
        {
            var cutoffUtc = DateTime.UtcNow.AddHours(-retentionHours);
            foreach (var f in new DirectoryInfo(AppSettingsStore.ImageCacheDir).GetFiles())
            {
                if (!activeImagePaths.Contains(f.FullName) && f.LastWriteTimeUtc < cutoffUtc)
                {
                    try { f.Delete(); } catch { }
                }
            }
        }
        catch
        {
            // Ignore pruning errors.
        }
    }

    public static void DeleteUnused(IReadOnlySet<string> activeImagePaths)
    {
        if (!Directory.Exists(AppSettingsStore.ImageCacheDir))
            return;

        try
        {
            foreach (var f in new DirectoryInfo(AppSettingsStore.ImageCacheDir).GetFiles())
            {
                if (!activeImagePaths.Contains(f.FullName))
                {
                    try { f.Delete(); } catch { }
                }
            }
        }
        catch
        {
            // Ignore cleanup errors.
        }
    }

    public static void ClearAll()
    {
        if (!Directory.Exists(AppSettingsStore.ImageCacheDir))
            return;

        try
        {
            foreach (var f in new DirectoryInfo(AppSettingsStore.ImageCacheDir).GetFiles())
            {
                try { f.Delete(); } catch { }
            }
        }
        catch
        {
            // Ignore cache clear errors.
        }
    }
}
