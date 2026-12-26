using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ClipSync.Protocol.Wire;

namespace ClipSync.Windows.Storage;

public sealed class SyncHistoryItem : INotifyPropertyChanged
{
    private string _transportLabel;
    private string _statusLabel;
    private bool _isError;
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
    public string? ImageFilePath { get; }
    public int ByteSize { get; }

    public string DirectionBadge => IsIncoming ? "收" : "发";
    public string KindBadge => Kind == ProtocolConstants.KindImage ? "图片" : "文本";
    public string TimeLabel => LocalTime.ToString("HH:mm:ss");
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

    public bool IsPendingBackfill { get; set; }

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
        bool isError = false)
    {
        EventId = eventId;
        LocalTime = localTime;
        IsIncoming = isIncoming;
        Kind = kind;
        Mime = mime;
        SenderName = senderName;
        PreviewText = previewText;
        FullText = fullText;
        ImageFilePath = imageFilePath;
        ByteSize = byteSize;
        _transportLabel = transportLabel;
        _statusLabel = statusLabel;
        _isError = isError;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public static class ImageCacheHelper
{
    private const int MaxCachedImages = 50;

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
        PruneOldImages();
        return path;
    }

    private static void PruneOldImages()
    {
        try
        {
            var files = new DirectoryInfo(AppSettingsStore.ImageCacheDir)
                .GetFiles()
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Skip(MaxCachedImages);

            foreach (var f in files)
            {
                try { f.Delete(); } catch { }
            }
        }
        catch
        {
            // Ignore pruning errors.
        }
    }
}
