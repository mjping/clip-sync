using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ClipSync.Protocol.Wire;

namespace ClipSync.Windows.Storage;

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
    public string? FullText { get; }
    public string? HtmlContent { get; }
    public string? RtfContent { get; }
    public string? ImageFilePath { get; }
    public int ByteSize { get; }

    public string DirectionBadge => IsIncoming ? "收" : "发";
    public bool HasHtml => !string.IsNullOrWhiteSpace(HtmlContent);
    public bool HasRtf => !string.IsNullOrWhiteSpace(RtfContent);
    public bool HasRichContent => HasHtml || HasRtf;
    public bool CanPin => Kind == ProtocolConstants.KindText;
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

    public string PinTooltip => _isPinned ? "取消置顶" : "置顶该文本";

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
        string? fullText,
        string? imageFilePath,
        int byteSize,
        string transportLabel,
        string statusLabel,
        bool isError = false,
        string? htmlContent = null,
        string? rtfContent = null,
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
        FullText = fullText;
        HtmlContent = string.IsNullOrWhiteSpace(htmlContent) ? null : htmlContent;
        RtfContent = string.IsNullOrWhiteSpace(rtfContent) ? null : rtfContent;
        ImageFilePath = imageFilePath;
        ByteSize = byteSize;
        _transportLabel = transportLabel;
        _statusLabel = statusLabel;
        _isError = isError;
        _isPinned = isPinned;
        _pinnedAtUnixMs = pinnedAtUnixMs;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public static class HistoryPersistenceHelper
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true
    };

    private sealed record PersistedHistoryRecord(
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

    public static List<SyncHistoryItem> Load(int retentionHours, out bool normalizedOrPruned)
    {
        normalizedOrPruned = false;
        if (!File.Exists(AppSettingsStore.HistoryPath))
            return [];

        try
        {
            var json = File.ReadAllText(AppSettingsStore.HistoryPath);
            if (string.IsNullOrWhiteSpace(json))
                return [];

            var records = JsonSerializer.Deserialize<List<PersistedHistoryRecord>>(json, JsonOpts) ?? [];
            var cutoff = retentionHours > 0 ? DateTime.Now.AddHours(-retentionHours) : DateTime.MinValue;
            var result = new List<SyncHistoryItem>(records.Count);

            foreach (var r in records)
            {
                var localTime = DateTimeOffset.FromUnixTimeMilliseconds(r.UnixTimeMs).LocalDateTime;
                if (!r.IsPinned && retentionHours > 0 && localTime < cutoff)
                {
                    normalizedOrPruned = true;
                    continue;
                }

                var statusLabel = r.StatusLabel;
                var isError = r.IsError;
                if (r.IsPendingBackfill || statusLabel is "发送中..." or "发送中")
                {
                    statusLabel = "未同步";
                    isError = true;
                    normalizedOrPruned = true;
                }

                result.Add(new SyncHistoryItem(
                    r.EventId,
                    localTime,
                    r.IsIncoming,
                    r.Kind,
                    r.Mime,
                    r.SenderName,
                    r.PreviewText,
                    r.FullText,
                    r.ImageFilePath,
                    r.ByteSize,
                    r.TransportLabel,
                    statusLabel,
                    isError,
                    r.HtmlContent,
                    r.RtfContent,
                    r.IsPinned,
                    r.PinnedAtUnixMs));
            }

            result.Sort(CompareDisplayOrder);
            return result;
        }
        catch
        {
            return [];
        }
    }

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

    public static void Save(IEnumerable<SyncHistoryItem> items)
    {
        try
        {
            Directory.CreateDirectory(AppSettingsStore.AppDataDir);
            var records = items.Select(i => new PersistedHistoryRecord(
                i.EventId,
                new DateTimeOffset(i.LocalTime).ToUnixTimeMilliseconds(),
                i.IsIncoming,
                i.Kind,
                i.Mime,
                i.SenderName,
                i.PreviewText,
                i.FullText,
                i.ImageFilePath,
                i.ByteSize,
                i.TransportLabel,
                i.StatusLabel,
                i.IsError,
                i.IsPendingBackfill,
                i.HtmlContent,
                i.RtfContent,
                i.IsPinned,
                i.PinnedAtUnixMs)).ToList();

            var tmp = AppSettingsStore.HistoryPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(records, JsonOpts));
            File.Move(tmp, AppSettingsStore.HistoryPath, overwrite: true);
        }
        catch
        {
            // Ignore persistence IO errors.
        }
    }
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
