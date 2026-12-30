using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ClipSync.Protocol.Crypto;
using ClipSync.Protocol.Sync;
using ClipSync.Protocol.Wire;
using ClipSync.Windows.Storage;

namespace ClipSync.Windows.Clipboard;

public sealed record LocalClipboardCaptured(
    string Kind,
    string Mime,
    byte[] Data,
    string Sha256Hex,
    string? TextPreview,
    string? HtmlContent = null,
    string? RtfContent = null);

public sealed class Win32ClipboardMonitor : IDisposable
{
    private const int WmClipboardUpdate = 0x031D;
    private const string OriginEventFormatName = "ClipSync.OriginEventId";
    private static readonly TimeSpan RapidDuplicateWindow = TimeSpan.FromMilliseconds(1500);

    private readonly Dispatcher _dispatcher;
    private readonly LoopGuard _loopGuard;
    private readonly DispatcherTimer _debounceTimer;
    private HwndSource? _hwndSource;
    private uint _lastSelfWriteSeq;
    private uint _lastCapturedSeq;
    private string? _lastCapturedContentSha;
    private DateTimeOffset _lastCapturedAtUtc = DateTimeOffset.MinValue;
    private bool _disposed;

    public event Action<LocalClipboardCaptured>? ClipboardCaptured;
    public event Action<string>? ClipboardWarning;

    public Win32ClipboardMonitor(Dispatcher dispatcher, LoopGuard loopGuard)
    {
        _dispatcher = dispatcher;
        _loopGuard = loopGuard;
        _debounceTimer = new DispatcherTimer(DispatcherPriority.Normal, dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(80)
        };
        _debounceTimer.Tick += OnDebounceTick;
    }

    public void Start()
    {
        _dispatcher.Invoke(() =>
        {
            if (_hwndSource is not null) return;

            var parameters = new HwndSourceParameters("ClipSyncClipboardListener")
            {
                Width = 0,
                Height = 0,
                WindowStyle = 0
            };
            _hwndSource = new HwndSource(parameters);
            _hwndSource.AddHook(WndProc);
            AddClipboardFormatListener(_hwndSource.Handle);
        });
    }

    public Task<bool> ApplyRemotePayloadAsync(ClipboardPayload payload)
    {
        return _dispatcher.InvokeAsync(() =>
        {
            RichTextBundle? richText = null;
            BitmapImage? decodedBmp = null;
            byte[]? pngBytes = null;
            var suppressionHashes = new List<string>(3);
            if (!string.IsNullOrEmpty(payload.Sha256Hex))
                suppressionHashes.Add(payload.Sha256Hex);

            try
            {
                if (payload.Kind == ProtocolConstants.KindText)
                {
                    richText = payload.GetRichText();
                    if (!string.IsNullOrEmpty(richText.Text))
                    {
                        var plainSha = SyncCrypto.Sha256Hex(richText.Text);
                        if (!suppressionHashes.Contains(plainSha, StringComparer.OrdinalIgnoreCase))
                            suppressionHashes.Add(plainSha);
                    }
                }
                else if (payload.Kind == ProtocolConstants.KindImage)
                {
                    decodedBmp = DecodeBitmap(payload.Data);
                    pngBytes = payload.Mime == ProtocolConstants.MimeImagePng
                        ? payload.Data
                        : EncodePng(decodedBmp);
                    if (payload.Mime != ProtocolConstants.MimeImagePng)
                    {
                        var transcodedPngSha = SyncCrypto.Sha256Hex(pngBytes);
                        if (!suppressionHashes.Contains(transcodedPngSha, StringComparer.OrdinalIgnoreCase))
                            suppressionHashes.Add(transcodedPngSha);
                    }
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("Clipboard", $"Failed to prepare remote {payload.Kind} payload (event={payload.EventId}): {ex.Message}", ex);
                ClipboardWarning?.Invoke("写入 Windows 剪贴板失败（内容格式异常）");
                return false;
            }

            for (var attempt = 0; attempt < 6; attempt++)
            {
                try
                {
                    var dataObj = new System.Windows.DataObject();
                    dataObj.SetData(OriginEventFormatName, payload.EventId);

                    if (payload.Kind == ProtocolConstants.KindText && richText is not null)
                    {
                        dataObj.SetText(richText.Text, System.Windows.TextDataFormat.UnicodeText);
                        if (!string.IsNullOrWhiteSpace(richText.Html))
                            dataObj.SetText(HtmlClipboardCodec.BuildCfHtml(richText.Html), System.Windows.TextDataFormat.Html);
                        if (!string.IsNullOrWhiteSpace(richText.Rtf))
                            dataObj.SetText(richText.Rtf, System.Windows.TextDataFormat.Rtf);
                    }
                    else if (payload.Kind == ProtocolConstants.KindImage && decodedBmp is not null && pngBytes is not null)
                    {
                        dataObj.SetImage(decodedBmp);
                        dataObj.SetData("PNG", new MemoryStream(pngBytes, writable: false));
                    }

                    // 在实际写入前及成功后刷新 LoopGuard 计时，避免大图编解码或 COM 重试耗尽防回环时间窗
                    RecordLoopGuardHashes(payload.EventId, suppressionHashes);
                    System.Windows.Clipboard.SetDataObject(dataObj, copy: true);
                    _lastSelfWriteSeq = GetClipboardSequenceNumber();
                    RecordLoopGuardHashes(payload.EventId, suppressionHashes);
                    return true;
                }
                catch (COMException)
                {
                    if (attempt < 5)
                    {
                        Thread.Sleep(40 * (attempt + 1));
                        continue;
                    }
                    break;
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("Clipboard", $"Unexpected error writing remote {payload.Kind} payload (event={payload.EventId}): {ex.Message}", ex);
                    ClipboardWarning?.Invoke("写入 Windows 剪贴板失败（剪贴板不可用）");
                    return false;
                }
            }

            AppLogger.Warn("Clipboard", $"Failed to write remote {payload.Kind} payload (event={payload.EventId}) after 6 attempts; clipboard busy.");
            ClipboardWarning?.Invoke("写入 Windows 剪贴板失败（剪贴板被其他程序占用）");
            return false;
        }).Task;
    }

    private void RecordLoopGuardHashes(string eventId, IReadOnlyList<string> hashes)
    {
        if (hashes.Count == 0)
        {
            _loopGuard.RecordRemoteApply(eventId, string.Empty);
            return;
        }
        foreach (var hash in hashes)
            _loopGuard.RecordRemoteApply(eventId, hash);
    }

    public Task<bool> CopyLocalHistoryAsync(
        string kind,
        string mime,
        string? text,
        string? html,
        string? rtf,
        string? imagePath)
    {
        return _dispatcher.InvokeAsync(() =>
        {
            var fakeId = "re-" + EventIdGenerator.Next();
            BitmapImage? decodedBmp = null;
            byte[]? pngBytes = null;

            if (kind == ProtocolConstants.KindImage)
            {
                if (string.IsNullOrEmpty(imagePath) || !File.Exists(imagePath))
                    return false;
                try
                {
                    var bytes = File.ReadAllBytes(imagePath);
                    decodedBmp = DecodeBitmap(bytes);
                    pngBytes = mime == ProtocolConstants.MimeImagePng ? bytes : EncodePng(decodedBmp);
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("Clipboard", $"Failed to prepare local history image: {ex.Message}", ex);
                    return false;
                }
            }
            else if (kind != ProtocolConstants.KindText || text is null)
            {
                return false;
            }

            for (var attempt = 0; attempt < 6; attempt++)
            {
                try
                {
                    // Only tag OriginEventId + clipboard sequence number (do NOT add SHA to LoopGuard)
                    // so a manual Ctrl+C of the same content immediately afterwards is never suppressed.
                    var dataObj = new System.Windows.DataObject();
                    dataObj.SetData(OriginEventFormatName, fakeId);

                    if (kind == ProtocolConstants.KindText && text is not null)
                    {
                        dataObj.SetText(text, System.Windows.TextDataFormat.UnicodeText);
                        if (!string.IsNullOrWhiteSpace(html))
                            dataObj.SetText(HtmlClipboardCodec.BuildCfHtml(html), System.Windows.TextDataFormat.Html);
                        if (!string.IsNullOrWhiteSpace(rtf))
                            dataObj.SetText(rtf, System.Windows.TextDataFormat.Rtf);
                    }
                    else if (decodedBmp is not null && pngBytes is not null)
                    {
                        dataObj.SetImage(decodedBmp);
                        dataObj.SetData("PNG", new MemoryStream(pngBytes, writable: false));
                    }

                    _loopGuard.RecordRemoteApply(fakeId, string.Empty);
                    System.Windows.Clipboard.SetDataObject(dataObj, copy: true);
                    _lastSelfWriteSeq = GetClipboardSequenceNumber();
                    _loopGuard.RecordRemoteApply(fakeId, string.Empty);
                    return true;
                }
                catch (COMException)
                {
                    if (attempt < 5)
                    {
                        Thread.Sleep(35 * (attempt + 1));
                        continue;
                    }
                    break;
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("Clipboard", $"Failed to copy local history item: {ex.Message}", ex);
                    return false;
                }
            }

            AppLogger.Warn("Clipboard", $"Failed to copy local history {kind} item after 6 attempts; clipboard busy.");
            ClipboardWarning?.Invoke("写入 Windows 剪贴板失败（剪贴板被其他程序占用）");
            return false;
        }).Task;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmClipboardUpdate)
        {
            _debounceTimer.Stop();
            _debounceTimer.Start();
        }
        return IntPtr.Zero;
    }

    private void OnDebounceTick(object? sender, EventArgs e)
    {
        _debounceTimer.Stop();
        TryReadCurrentClipboard();
    }

    private void TryReadCurrentClipboard()
    {
        var seq = GetClipboardSequenceNumber();
        if (seq != 0 && (seq == _lastSelfWriteSeq || seq == _lastCapturedSeq))
            return;

        for (var attempt = 0; attempt < 6; attempt++)
        {
            try
            {
                if (System.Windows.Clipboard.ContainsData(OriginEventFormatName))
                {
                    var originId = System.Windows.Clipboard.GetData(OriginEventFormatName) as string;
                    if (_loopGuard.ShouldSuppress(originId, null))
                    {
                        _lastCapturedSeq = seq;
                        return;
                    }
                }

                // Prefer text / HTML / RTF when present (avoids Excel cells duplicating as images)
                var hasText = System.Windows.Clipboard.ContainsText(System.Windows.TextDataFormat.UnicodeText) ||
                              System.Windows.Clipboard.ContainsText();
                var hasHtml = System.Windows.Clipboard.ContainsText(System.Windows.TextDataFormat.Html);
                var hasRtf = System.Windows.Clipboard.ContainsText(System.Windows.TextDataFormat.Rtf);

                if (hasText || hasHtml || hasRtf)
                {
                    var text = hasText
                        ? System.Windows.Clipboard.GetText(System.Windows.TextDataFormat.UnicodeText)
                        : string.Empty;

                    string? html = null;
                    if (hasHtml)
                    {
                        try
                        {
                            var rawHtml = System.Windows.Clipboard.GetText(System.Windows.TextDataFormat.Html);
                            html = HtmlClipboardCodec.ExtractHtmlFragment(rawHtml);
                        }
                        catch
                        {
                            // Ignore malformed HTML format on clipboard.
                        }
                    }

                    string? rtf = null;
                    if (hasRtf)
                    {
                        try
                        {
                            var rawRtf = System.Windows.Clipboard.GetText(System.Windows.TextDataFormat.Rtf);
                            if (!string.IsNullOrWhiteSpace(rawRtf))
                                rtf = rawRtf;
                        }
                        catch
                        {
                            // Ignore malformed RTF format on clipboard.
                        }
                    }

                    if (string.IsNullOrEmpty(text) && !string.IsNullOrEmpty(html))
                        text = HtmlClipboardCodec.StripHtmlToPlainText(html);

                    if (string.IsNullOrEmpty(text) && string.IsNullOrEmpty(html) && string.IsNullOrEmpty(rtf))
                        return;

                    var plainBytes = Encoding.UTF8.GetBytes(text);
                    if (plainBytes.Length > ProtocolConstants.MaxTextBytes)
                    {
                        ClipboardWarning?.Invoke($"文本大小超过 {ProtocolConstants.MaxTextBytes / 1024 / 1024}MB 上限，已跳过同步");
                        return;
                    }

                    var (textMime, payloadBytes, finalHtml, finalRtf) = ClipboardPayload.EncodeTextContent(text, html, rtf);
                    var sha = SyncCrypto.Sha256Hex(payloadBytes);
                    var contentSha = SyncCrypto.Sha256Hex(text);
                    if (_loopGuard.ShouldSuppress(null, sha) || _loopGuard.ShouldSuppress(null, contentSha))
                    {
                        _lastCapturedSeq = seq;
                        return;
                    }

                    var nowUtc = DateTimeOffset.UtcNow;
                    if (string.Equals(_lastCapturedContentSha, contentSha, StringComparison.OrdinalIgnoreCase) &&
                        nowUtc - _lastCapturedAtUtc < RapidDuplicateWindow)
                    {
                        _lastCapturedSeq = seq;
                        return;
                    }

                    _lastCapturedSeq = seq;
                    _lastCapturedContentSha = contentSha;
                    _lastCapturedAtUtc = nowUtc;

                    ClipboardCaptured?.Invoke(new LocalClipboardCaptured(
                        ProtocolConstants.KindText,
                        textMime,
                        payloadBytes,
                        sha,
                        text,
                        finalHtml,
                        finalRtf));
                    return;
                }

                // Image capture: check raw PNG format first, then standard BitmapSource
                byte[]? imgBytes = null;
                var mime = ProtocolConstants.MimeImagePng;

                if (System.Windows.Clipboard.ContainsData("PNG"))
                {
                    if (System.Windows.Clipboard.GetData("PNG") is MemoryStream pngStream)
                    {
                        imgBytes = pngStream.ToArray();
                        mime = ProtocolConstants.MimeImagePng;
                    }
                }

                if ((imgBytes is null || imgBytes.Length == 0) && System.Windows.Clipboard.ContainsImage())
                {
                    var bmp = System.Windows.Clipboard.GetImage();
                    if (bmp is not null)
                    {
                        imgBytes = EncodePng(bmp);
                        mime = ProtocolConstants.MimeImagePng;
                        if (imgBytes.Length > ProtocolConstants.MaxImageBytes)
                        {
                            imgBytes = EncodeJpeg(bmp, 90);
                            mime = ProtocolConstants.MimeImageJpeg;
                        }
                    }
                }

                if (imgBytes is null || imgBytes.Length == 0)
                    return;

                if (imgBytes.Length > ProtocolConstants.MaxImageBytes)
                {
                    ClipboardWarning?.Invoke($"图片大小 ({imgBytes.Length / 1024.0 / 1024.0:F1}MB) 超过 10MB 上限，已跳过同步");
                    return;
                }

                var imgSha = SyncCrypto.Sha256Hex(imgBytes);
                if (_loopGuard.ShouldSuppress(null, imgSha))
                {
                    _lastCapturedSeq = seq;
                    return;
                }

                var imgNowUtc = DateTimeOffset.UtcNow;
                if (string.Equals(_lastCapturedContentSha, imgSha, StringComparison.OrdinalIgnoreCase) &&
                    imgNowUtc - _lastCapturedAtUtc < RapidDuplicateWindow)
                {
                    _lastCapturedSeq = seq;
                    return;
                }

                _lastCapturedSeq = seq;
                _lastCapturedContentSha = imgSha;
                _lastCapturedAtUtc = imgNowUtc;

                ClipboardCaptured?.Invoke(new LocalClipboardCaptured(
                    ProtocolConstants.KindImage,
                    mime,
                    imgBytes,
                    imgSha,
                    $"[图片 {imgBytes.Length / 1024.0:F0} KB]"));
                return;
            }
            catch (COMException)
            {
                if (attempt < 5)
                {
                    Thread.Sleep(40 * (attempt + 1));
                    continue;
                }
                AppLogger.Warn("Clipboard", "Failed to read local clipboard after 6 attempts; clipboard busy.");
                return;
            }
            catch (Exception ex)
            {
                AppLogger.Warn("Clipboard", $"Unexpected error reading local clipboard: {ex.Message}", ex);
                return;
            }
        }
    }

    private static BitmapImage DecodeBitmap(byte[] bytes)
    {
        using var ms = new MemoryStream(bytes, writable: false);
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = ms;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    private static byte[] EncodePng(BitmapSource source)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }

    private static byte[] EncodeJpeg(BitmapSource source, int quality)
    {
        var encoder = new JpegBitmapEncoder { QualityLevel = quality };
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _dispatcher.Invoke(() =>
        {
            _debounceTimer.Stop();
            if (_hwndSource is not null)
            {
                RemoveClipboardFormatListener(_hwndSource.Handle);
                _hwndSource.RemoveHook(WndProc);
                _hwndSource.Dispose();
                _hwndSource = null;
            }
        });
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();
}
