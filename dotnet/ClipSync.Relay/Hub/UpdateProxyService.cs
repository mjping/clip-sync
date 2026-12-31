using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ClipSync.Relay.Hub;

/// <summary>
/// 中转站内嵌的客户端更新缓存代理：按严格白名单代理并缓存 GitHub Releases 更新产物，
/// 支持二进制大文件流式边下边传（降低首包等待、避免客户端读超时）、客户端断连后继续落盘缓存，
/// 以及在拉取 <c>latest.json</c> 后自动后台预热最新 Android 安装包。
/// </summary>
public sealed partial class UpdateProxyService : IDisposable
{
    private static readonly HashSet<string> AllowedStaticFiles = new(StringComparer.Ordinal)
    {
        "latest.json",
        "releases.win.json",
        "RELEASES",
        "SHA256SUMS.txt",
        "ClipSync-Android.apk",
        "ClipSync-Relay-linux-x64.tar.gz",
        "ClipSyncApp-win-Setup.exe",
        "ClipSyncApp-win-Portable.zip"
    };

    private static readonly HashSet<string> MetadataFiles = new(StringComparer.Ordinal)
    {
        "latest.json",
        "releases.win.json",
        "RELEASES",
        "SHA256SUMS.txt"
    };

    private const int MaxCachedNupkgFiles = 12;
    private const int StreamBufferSize = 64 * 1024;
    private const int MinManifestTtlSeconds = 5;
    private static readonly TimeSpan UpstreamBinaryDownloadTimeout = TimeSpan.FromMinutes(5);

    private readonly RelayOptions _options;
    private readonly ILogger<UpdateProxyService> _logger;
    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private readonly string _cacheDir;
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _fileLocks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, InFlightDownload> _inFlightDownloads = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _expectedSha256 = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _metadataRefreshEpochs = new(StringComparer.Ordinal);

    public UpdateProxyService(RelayOptions options, ILogger<UpdateProxyService> logger, HttpClient? httpClient = null)
    {
        _options = options;
        _logger = logger;
        _cacheDir = string.IsNullOrWhiteSpace(options.UpdateCacheDir)
            ? Path.Combine(AppContext.BaseDirectory, "update-cache")
            : options.UpdateCacheDir.Trim();

        if (httpClient is not null)
        {
            _http = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            var handler = new HttpClientHandler { AllowAutoRedirect = true };
            _http = new HttpClient(handler)
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("ClipSync-Relay-UpdateProxy/2.2");
            _ownsHttpClient = true;
        }
    }

    public static bool IsAllowedFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return false;
        if (fileName.Contains('/') || fileName.Contains('\\') || fileName.Contains("..")) return false;
        return AllowedStaticFiles.Contains(fileName) || NupkgFileRegex().IsMatch(fileName);
    }

    public static string GetContentType(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".json" => "application/json; charset=utf-8",
        ".txt" => "text/plain; charset=utf-8",
        ".apk" => "application/vnd.android.package-archive",
        ".exe" => "application/vnd.microsoft.portable-executable",
        ".zip" => "application/zip",
        ".gz" => "application/gzip",
        ".nupkg" => "application/octet-stream",
        _ => "application/octet-stream"
    };

    /// <summary>
    /// 处理 <c>/updates/{fileName}</c> 的 GET/HEAD 请求：
    /// 命中有效缓存时直接走磁盘零拷贝；未命中且为二进制产物时启动或复用单飞流式下载，边下边传。
    /// </summary>
    public async Task<IResult> HandleRequestAsync(HttpContext http, string fileName, CancellationToken ct)
    {
        if (!_options.EnableUpdateProxy || !IsAllowedFileName(fileName))
            return Results.StatusCode(StatusCodes.Status404NotFound);

        Directory.CreateDirectory(_cacheDir);
        var targetPath = Path.Combine(_cacheDir, fileName);
        var isImmutable = NupkgFileRegex().IsMatch(fileName);
        var ttlSeconds = Math.Max(MinManifestTtlSeconds, _options.UpdateManifestTtlSeconds);

        // Metadata files (latest.json, releases.win.json, etc.) are tiny and trigger prewarm
        if (MetadataFiles.Contains(fileName))
        {
            var bypassCache = ShouldBypassMetadataCache(http.Request);
            var (filePath, statusCode) = await GetOrFetchAsync(fileName, ct, bypassCache).ConfigureAwait(false);
            if (filePath is null)
                return Results.StatusCode(statusCode);
            http.Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
            http.Response.Headers.Pragma = "no-cache";
            return Results.File(filePath, GetContentType(fileName), enableRangeProcessing: true);
        }

        // Fast path: binary cache hit and fresh (and matches latest.json expected SHA-256 if known)
        if (IsCacheFresh(fileName, targetPath, isImmutable, ttlSeconds))
            return Results.File(targetPath, GetContentType(fileName), enableRangeProcessing: true);

        var isHead = HttpMethods.IsHead(http.Request.Method);
        return await StreamBinaryThroughOrServeCacheAsync(http, fileName, targetPath, isImmutable, isHead, ct).ConfigureAwait(false);
    }

    public async Task<(string? FilePath, int StatusCode)> GetOrFetchAsync(
        string fileName,
        CancellationToken ct,
        bool bypassCache = false)
    {
        if (!_options.EnableUpdateProxy || !IsAllowedFileName(fileName))
            return (null, StatusCodes.Status404NotFound);

        Directory.CreateDirectory(_cacheDir);
        var targetPath = Path.Combine(_cacheDir, fileName);
        var etagPath = targetPath + ".etag";
        var isMetadata = MetadataFiles.Contains(fileName);
        var isImmutable = NupkgFileRegex().IsMatch(fileName);
        var ttlSeconds = Math.Max(MinManifestTtlSeconds, _options.UpdateManifestTtlSeconds);
        var forceRevalidate = bypassCache && isMetadata;

        // Fast path: immutable nupkg or fresh metadata/binary cache
        if (!forceRevalidate && IsCacheFresh(fileName, targetPath, isImmutable, ttlSeconds))
            return (targetPath, StatusCodes.Status200OK);

        var epochBeforeWait = forceRevalidate ? _metadataRefreshEpochs.GetValueOrDefault(fileName) : 0L;
        var gate = _fileLocks.GetOrAdd(fileName, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!forceRevalidate && IsCacheFresh(fileName, targetPath, isImmutable, ttlSeconds))
                return (targetPath, StatusCodes.Status200OK);
            // Coalesce concurrent no-cache requests when another caller already revalidated while we waited
            if (forceRevalidate && File.Exists(targetPath) && _metadataRefreshEpochs.GetValueOrDefault(fileName) != epochBeforeWait)
                return (targetPath, StatusCodes.Status200OK);

            var upstreamUrl = BuildUpstreamUrl(fileName);
            using var req = new HttpRequestMessage(HttpMethod.Get, upstreamUrl);
            if (File.Exists(targetPath) && File.Exists(etagPath))
            {
                var savedEtag = (await File.ReadAllTextAsync(etagPath, ct).ConfigureAwait(false)).Trim();
                if (EntityTagHeaderValue.TryParse(savedEtag, out var parsedEtag))
                    req.Headers.IfNoneMatch.Add(parsedEtag);
            }

            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdownCts.Token);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(45));
                using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
                if (resp.StatusCode == HttpStatusCode.NotModified && File.Exists(targetPath))
                {
                    File.SetLastWriteTimeUtc(targetPath, DateTime.UtcNow);
                    if (isMetadata)
                        _metadataRefreshEpochs.AddOrUpdate(fileName, 1, (_, v) => v + 1);
                    if (string.Equals(fileName, "latest.json", StringComparison.Ordinal))
                        TryPrewarmFromLatestManifest(targetPath);
                    return (targetPath, StatusCodes.Status200OK);
                }

                if (resp.StatusCode == HttpStatusCode.NotFound)
                    return (null, StatusCodes.Status404NotFound);

                if (!resp.IsSuccessStatusCode)
                {
                    _logger.LogWarning("Update proxy upstream returned {Status} for {File}", (int)resp.StatusCode, fileName);
                    return File.Exists(targetPath)
                        ? (targetPath, StatusCodes.Status200OK)
                        : (null, StatusCodes.Status502BadGateway);
                }

                var previousMetadataSha = isMetadata && File.Exists(targetPath)
                    ? TryComputeFileSha256(targetPath)
                    : null;

                var tmpPath = targetPath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
                try
                {
                    await using (var src = await resp.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false))
                    await using (var dst = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, StreamBufferSize, useAsync: true))
                    {
                        await src.CopyToAsync(dst, timeoutCts.Token).ConfigureAwait(false);
                    }

                    var updatedMetadataSha = isMetadata ? TryComputeFileSha256(tmpPath) : null;

                    File.Move(tmpPath, targetPath, overwrite: true);
                    File.SetLastWriteTimeUtc(targetPath, DateTime.UtcNow);

                    var etag = resp.Headers.ETag?.ToString();
                    if (!string.IsNullOrWhiteSpace(etag))
                        await File.WriteAllTextAsync(etagPath, etag, ct).ConfigureAwait(false);
                    else if (File.Exists(etagPath))
                        File.Delete(etagPath);

                    if (isMetadata)
                        _metadataRefreshEpochs.AddOrUpdate(fileName, 1, (_, v) => v + 1);

                    if (isMetadata &&
                        !string.IsNullOrWhiteSpace(previousMetadataSha) &&
                        !string.Equals(previousMetadataSha, updatedMetadataSha, StringComparison.Ordinal))
                    {
                        InvalidateSiblingMetadataCaches(fileName);
                    }

                    if (isImmutable)
                        PruneOldNupkgCaches();

                    _logger.LogInformation("Cached update artifact {File} ({Bytes} bytes)", fileName, new FileInfo(targetPath).Length);

                    if (string.Equals(fileName, "latest.json", StringComparison.Ordinal))
                        TryPrewarmFromLatestManifest(targetPath);

                    return (targetPath, StatusCodes.Status200OK);
                }
                catch
                {
                    TryDeleteFile(tmpPath);
                    throw;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Update proxy failed fetching {File} from upstream", fileName);
                if (File.Exists(targetPath))
                    return (targetPath, StatusCodes.Status200OK);
                return (null, StatusCodes.Status502BadGateway);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<IResult> StreamBinaryThroughOrServeCacheAsync(
        HttpContext http,
        string fileName,
        string targetPath,
        bool isImmutable,
        bool isHead,
        CancellationToken ct)
    {
        while (true)
        {
            var download = GetOrStartInFlightDownload(fileName, targetPath, isImmutable);
            var headers = await download.HeadersReady.Task.WaitAsync(ct).ConfigureAwait(false);

            if (headers.UseExistingCache)
            {
                if (File.Exists(targetPath))
                    return Results.File(targetPath, GetContentType(fileName), enableRangeProcessing: true);
                return Results.StatusCode(StatusCodes.Status502BadGateway);
            }

            if (headers.StatusCode != StatusCodes.Status200OK)
                return Results.StatusCode(headers.StatusCode);

            if (isHead)
            {
                http.Response.StatusCode = StatusCodes.Status200OK;
                http.Response.ContentType = GetContentType(fileName);
                if (headers.ContentLength is { } headLen and > 0)
                    http.Response.ContentLength = headLen;
                return Results.Empty;
            }

            if (!download.TryAttachReader())
            {
                // In-flight download is draining/committing temp file into final cache path; await commit then serve from disk
                var committed = await download.Finalized.Task.WaitAsync(ct).ConfigureAwait(false);
                if (committed && File.Exists(targetPath))
                    return Results.File(targetPath, GetContentType(fileName), enableRangeProcessing: true);
                return Results.StatusCode(StatusCodes.Status502BadGateway);
            }

            try
            {
                http.Response.StatusCode = StatusCodes.Status200OK;
                http.Response.ContentType = GetContentType(fileName);
                if (headers.ContentLength is { } contentLen and > 0)
                    http.Response.ContentLength = contentLen;
                await http.Response.StartAsync(ct).ConfigureAwait(false);

                await using var reader = new FileStream(
                    download.TempPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    StreamBufferSize,
                    useAsync: true);

                var buffer = new byte[StreamBufferSize];
                long offset = 0;

                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    var available = download.WrittenBytes;
                    if (offset < available)
                    {
                        var toRead = (int)Math.Min(buffer.Length, available - offset);
                        var n = await reader.ReadAsync(buffer.AsMemory(0, toRead), ct).ConfigureAwait(false);
                        if (n > 0)
                        {
                            await http.Response.Body.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                            offset += n;
                            continue;
                        }
                    }

                    if (download.WriteError is not null)
                    {
                        _logger.LogWarning(download.WriteError, "Aborted client stream for {File} due to upstream failure", fileName);
                        http.Abort();
                        return Results.Empty;
                    }

                    if (download.WriteCompleted && offset >= download.WrittenBytes)
                    {
                        await http.Response.Body.FlushAsync(ct).ConfigureAwait(false);
                        return Results.Empty;
                    }

                    await download.WaitForProgressAsync(offset, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Client disconnected early; background InFlightDownload keeps running to finish disk cache.
                return Results.Empty;
            }
            finally
            {
                download.ReleaseReader();
            }
        }
    }

    private InFlightDownload GetOrStartInFlightDownload(string fileName, string targetPath, bool isImmutable)
    {
        return _inFlightDownloads.GetOrAdd(fileName, key =>
        {
            var tmpPath = targetPath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            var dl = new InFlightDownload(key, targetPath, tmpPath);
            _ = RunBackgroundDownloadAsync(dl, isImmutable);
            return dl;
        });
    }

    private async Task RunBackgroundDownloadAsync(InFlightDownload dl, bool isImmutable)
    {
        var etagPath = dl.TargetPath + ".etag";
        var shaPath = dl.TargetPath + ".sha256";
        var upstreamUrl = BuildUpstreamUrl(dl.FileName);
        var downloadSucceeded = false;
        var expectedSha = _expectedSha256.TryGetValue(dl.FileName, out var exp) ? exp : null;
        var cachedMatchesExpected = string.IsNullOrWhiteSpace(expectedSha) || CachedFileMatchesSha(dl.TargetPath, expectedSha);

        try
        {
            using var downloadCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token);
            downloadCts.CancelAfter(UpstreamBinaryDownloadTimeout);
            var ct = downloadCts.Token;

            using var req = new HttpRequestMessage(HttpMethod.Get, upstreamUrl);
            if (cachedMatchesExpected && File.Exists(dl.TargetPath) && File.Exists(etagPath))
            {
                var savedEtag = (await File.ReadAllTextAsync(etagPath, ct).ConfigureAwait(false)).Trim();
                if (EntityTagHeaderValue.TryParse(savedEtag, out var parsedEtag))
                    req.Headers.IfNoneMatch.Add(parsedEtag);
            }

            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.NotModified && File.Exists(dl.TargetPath))
            {
                File.SetLastWriteTimeUtc(dl.TargetPath, DateTime.UtcNow);
                dl.MarkUseExistingCache();
                return;
            }

            if (resp.StatusCode == HttpStatusCode.NotFound)
            {
                dl.MarkHeaderFailure(StatusCodes.Status404NotFound);
                return;
            }

            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogWarning("Update proxy upstream returned {Status} for {File}", (int)resp.StatusCode, dl.FileName);
                if (File.Exists(dl.TargetPath) && cachedMatchesExpected)
                    dl.MarkUseExistingCache();
                else
                    dl.MarkHeaderFailure(StatusCodes.Status502BadGateway);
                return;
            }

            var contentLength = resp.Content.Headers.ContentLength;
            var etag = resp.Headers.ETag?.ToString();
            string computedSha;

            using (var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                await using (var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                await using (var dst = new FileStream(
                    dl.TempPath,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.Read | FileShare.Delete,
                    StreamBufferSize,
                    useAsync: true))
                {
                    // Expose temp file + HTTP headers immediately so waiting clients stream from byte 0
                    dl.MarkHeadersReady(StatusCodes.Status200OK, contentLength);

                    var buffer = new byte[StreamBufferSize];
                    while (true)
                    {
                        var read = await src.ReadAsync(buffer, ct).ConfigureAwait(false);
                        if (read <= 0) break;
                        await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                        await dst.FlushAsync(ct).ConfigureAwait(false);
                        hasher.AppendData(buffer, 0, read);
                        dl.AdvanceWritten(read);
                    }
                }

                computedSha = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
            }

            dl.MarkWriteCompleted();

            // Wait briefly for concurrent streaming readers to close handles on TempPath (important on Windows)
            await dl.WaitForReadersToDrainAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);

            await CommitTempToCacheAsync(dl, etag, etagPath, computedSha, shaPath, isImmutable, ct).ConfigureAwait(false);
            downloadSucceeded = true;
            _logger.LogInformation("Streamed and cached update artifact {File} ({Bytes} bytes)", dl.FileName, dl.WrittenBytes);
        }
        catch (Exception ex)
        {
            if (!_shutdownCts.IsCancellationRequested)
                _logger.LogWarning(ex, "Update proxy streaming download failed for {File}", dl.FileName);

            if (!dl.HeadersReady.Task.IsCompleted)
            {
                if (File.Exists(dl.TargetPath) && cachedMatchesExpected)
                    dl.MarkUseExistingCache();
                else
                    dl.MarkHeaderFailure(StatusCodes.Status502BadGateway);
            }
            else
            {
                dl.MarkWriteFailed(ex);
            }
        }
        finally
        {
            if (!downloadSucceeded)
                dl.ScheduleTempCleanup();

            _inFlightDownloads.TryRemove(new KeyValuePair<string, InFlightDownload>(dl.FileName, dl));
            dl.MarkFinalized(downloadSucceeded);
        }
    }

    private async Task CommitTempToCacheAsync(
        InFlightDownload dl,
        string? etag,
        string etagPath,
        string computedSha,
        string shaPath,
        bool isImmutable,
        CancellationToken ct)
    {
        var moved = false;
        Exception? lastMoveError = null;
        for (var attempt = 0; attempt < 16; attempt++)
        {
            try
            {
                File.Move(dl.TempPath, dl.TargetPath, overwrite: true);
                moved = true;
                break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                lastMoveError = ex;
                if (attempt < 15)
                {
                    var delayMs = attempt < 6 ? 25 : (attempt < 12 ? 75 : 150);
                    await Task.Delay(delayMs, ct).ConfigureAwait(false);
                }
            }
        }

        if (!moved)
        {
            // Fallback when a slow reader or OS scanner still holds an open handle on Windows
            for (var attempt = 0; attempt < 6; attempt++)
            {
                try
                {
                    File.Copy(dl.TempPath, dl.TargetPath, overwrite: true);
                    dl.ScheduleTempCleanup();
                    lastMoveError = null;
                    break;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    lastMoveError = ex;
                    if (attempt < 5)
                        await Task.Delay(100, ct).ConfigureAwait(false);
                }
            }

            if (lastMoveError is not null)
                throw lastMoveError;
        }

        try { File.SetLastWriteTimeUtc(dl.TargetPath, DateTime.UtcNow); } catch { }
        if (!string.IsNullOrWhiteSpace(etag))
            await WriteSmallTextFileAsync(etagPath, etag, ct).ConfigureAwait(false);
        else
            TryDeleteFile(etagPath);

        if (!string.IsNullOrWhiteSpace(computedSha))
            await WriteSmallTextFileAsync(shaPath, computedSha, ct).ConfigureAwait(false);

        if (isImmutable)
            PruneOldNupkgCaches();

        if (moved)
            dl.MarkCommitted();
    }

    private static async Task WriteSmallTextFileAsync(string path, string content, CancellationToken ct)
    {
        var tmpPath = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            await File.WriteAllTextAsync(tmpPath, content, ct).ConfigureAwait(false);
            for (var attempt = 0; attempt < 8; attempt++)
            {
                try
                {
                    File.Move(tmpPath, path, overwrite: true);
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (attempt < 7)
                        await Task.Delay(25, ct).ConfigureAwait(false);
                    else
                        throw;
                }
            }
        }
        finally
        {
            TryDeleteFile(tmpPath);
        }
    }

    /// <summary>
    /// 解析刚刚刷新的 <c>latest.json</c>：若包含有效的 Android APK 产物信息且本地缓存缺失或 SHA-256 过期，
    /// 立即在后台触发一次单飞预热下载，让手机点击“立即更新”时直接命中缓存或无缝续接已下载进度。
    /// </summary>
    private void TryPrewarmFromLatestManifest(string manifestPath)
    {
        if (_shutdownCts.IsCancellationRequested) return;
        try
        {
            using var stream = File.OpenRead(manifestPath);
            using var doc = JsonDocument.Parse(stream);
            if (!doc.RootElement.TryGetProperty("android", out var androidEl) ||
                androidEl.ValueKind != JsonValueKind.Object)
                return;

            var apkFileName = androidEl.TryGetProperty("fileName", out var fnEl)
                ? fnEl.GetString()?.Trim()
                : null;
            if (string.IsNullOrWhiteSpace(apkFileName) ||
                !IsAllowedFileName(apkFileName) ||
                MetadataFiles.Contains(apkFileName))
                return;

            var expectedSha = androidEl.TryGetProperty("sha256", out var shaEl)
                ? shaEl.GetString()?.Trim().ToLowerInvariant()
                : null;
            if (!string.IsNullOrWhiteSpace(expectedSha))
                _expectedSha256[apkFileName] = expectedSha;

            var apkPath = Path.Combine(_cacheDir, apkFileName);
            var isImmutable = NupkgFileRegex().IsMatch(apkFileName);
            var ttlSeconds = Math.Max(MinManifestTtlSeconds, _options.UpdateManifestTtlSeconds);
            if (IsCacheFresh(apkFileName, apkPath, isImmutable, ttlSeconds))
                return;

            _logger.LogInformation("Prewarming update artifact {File} in background after latest.json refresh", apkFileName);
            _ = GetOrStartInFlightDownload(apkFileName, apkPath, isImmutable);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Skipping background prewarm after parsing latest.json");
        }
    }

    private static bool ShouldBypassMetadataCache(HttpRequest request)
    {
        var cacheControl = request.Headers.CacheControl.ToString();
        if (!string.IsNullOrWhiteSpace(cacheControl) &&
            (cacheControl.Contains("no-cache", StringComparison.OrdinalIgnoreCase) ||
             cacheControl.Contains("no-store", StringComparison.OrdinalIgnoreCase) ||
             cacheControl.Contains("max-age=0", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        var pragma = request.Headers.Pragma.ToString();
        if (!string.IsNullOrWhiteSpace(pragma) &&
            pragma.Contains("no-cache", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var refresh = request.Query["refresh"].ToString();
        return string.Equals(refresh, "1", StringComparison.Ordinal) ||
               string.Equals(refresh, "true", StringComparison.OrdinalIgnoreCase);
    }

    private void InvalidateSiblingMetadataCaches(string updatedFileName)
    {
        var expiredUtc = DateTime.UtcNow.AddDays(-1);
        foreach (var sibling in MetadataFiles)
        {
            if (string.Equals(sibling, updatedFileName, StringComparison.Ordinal))
                continue;
            var siblingPath = Path.Combine(_cacheDir, sibling);
            if (!File.Exists(siblingPath))
                continue;
            try
            {
                File.SetLastWriteTimeUtc(siblingPath, expiredUtc);
            }
            catch { }
        }
    }

    private static string? TryComputeFileSha256(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
        }
        catch
        {
            return null;
        }
    }

    private string BuildUpstreamUrl(string fileName)
    {
        if (!string.IsNullOrWhiteSpace(_options.UpdateUpstreamBaseUrl))
        {
            var customBase = _options.UpdateUpstreamBaseUrl.Trim().TrimEnd('/');
            return $"{customBase}/{Uri.EscapeDataString(fileName)}";
        }
        var repo = string.IsNullOrWhiteSpace(_options.UpdateRepo) ? "mjping/clip-sync" : _options.UpdateRepo.Trim().Trim('/');
        return $"https://github.com/{repo}/releases/latest/download/{Uri.EscapeDataString(fileName)}";
    }

    private bool IsCacheFresh(string fileName, string path, bool isImmutable, int ttlSeconds)
    {
        if (!File.Exists(path)) return false;

        if (_expectedSha256.TryGetValue(fileName, out var expectedSha) &&
            !string.IsNullOrWhiteSpace(expectedSha))
        {
            // When latest.json specifies the expected artifact SHA-256, require exact match;
            // matching SHA-256 guarantees the cached APK matches the active release.
            return CachedFileMatchesSha(path, expectedSha);
        }

        if (isImmutable) return true;
        var age = DateTime.UtcNow - File.GetLastWriteTimeUtc(path);
        return age.TotalSeconds < ttlSeconds;
    }

    private static bool CachedFileMatchesSha(string filePath, string expectedShaLower)
    {
        var shaPath = filePath + ".sha256";
        try
        {
            if (File.Exists(shaPath))
            {
                using var shaFs = new FileStream(shaPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(shaFs);
                var recorded = reader.ReadToEnd().Trim().ToLowerInvariant();
                if (string.Equals(recorded, expectedShaLower, StringComparison.Ordinal))
                    return true;
                return false;
            }
            if (!File.Exists(filePath)) return false;
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var actual = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
            try { File.WriteAllText(shaPath, actual); } catch { }
            return string.Equals(actual, expectedShaLower, StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private void PruneOldNupkgCaches()
    {
        try
        {
            var nupkgs = Directory.GetFiles(_cacheDir, "*.nupkg")
                .Select(p => new FileInfo(p))
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Skip(MaxCachedNupkgFiles)
                .ToList();

            foreach (var old in nupkgs)
            {
                TryDeleteFile(old.FullName);
                TryDeleteFile(old.FullName + ".etag");
                TryDeleteFile(old.FullName + ".sha256");
            }
        }
        catch { }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch { }
    }

    public void Dispose()
    {
        try { _shutdownCts.Cancel(); } catch { }
        if (_ownsHttpClient)
            _http.Dispose();
        foreach (var gate in _fileLocks.Values)
            gate.Dispose();
        _shutdownCts.Dispose();
    }

    [GeneratedRegex(@"^ClipSyncApp-[0-9A-Za-z.\-]+-(full|delta)\.nupkg$", RegexOptions.CultureInvariant)]
    private static partial Regex NupkgFileRegex();

    private readonly record struct UpstreamHeaderResult(int StatusCode, long? ContentLength, bool UseExistingCache);

    /// <summary>
    /// 单个更新产物的单飞后台流式下载上下文：支持并发客户端从第 0 字节实时追读，
    /// 并在客户端全部断开后依然完成上游拉取与原子落盘。
    /// </summary>
    private sealed class InFlightDownload
    {
        private readonly object _sync = new();
        private TaskCompletionSource<bool> _progressTcs = CreateSignal();
        private readonly TaskCompletionSource<bool> _readersDrainedTcs = CreateSignal();
        private int _activeReaders;
        private long _writtenBytes;
        private bool _writeCompleted;
        private bool _draining;
        private bool _committed;
        private bool _cleanupTempRequested;
        private Exception? _writeError;

        public InFlightDownload(string fileName, string targetPath, string tempPath)
        {
            FileName = fileName;
            TargetPath = targetPath;
            TempPath = tempPath;
        }

        public string FileName { get; }
        public string TargetPath { get; }
        public string TempPath { get; }

        public TaskCompletionSource<UpstreamHeaderResult> HeadersReady { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> Finalized { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public long WrittenBytes => Volatile.Read(ref _writtenBytes);
        public bool WriteCompleted => Volatile.Read(ref _writeCompleted);
        public Exception? WriteError => Volatile.Read(ref _writeError);

        public void MarkHeadersReady(int statusCode, long? contentLength)
            => HeadersReady.TrySetResult(new UpstreamHeaderResult(statusCode, contentLength, UseExistingCache: false));

        public void MarkUseExistingCache()
            => HeadersReady.TrySetResult(new UpstreamHeaderResult(StatusCodes.Status200OK, null, UseExistingCache: true));

        public void MarkHeaderFailure(int statusCode)
            => HeadersReady.TrySetResult(new UpstreamHeaderResult(statusCode, null, UseExistingCache: false));

        public void AdvanceWritten(int bytes)
        {
            Interlocked.Add(ref _writtenBytes, bytes);
            SignalProgress();
        }

        public void MarkWriteCompleted()
        {
            lock (_sync)
            {
                _writeCompleted = true;
                // Stop admitting new temp-file readers before signalling drain completion
                // so no late reader attaches to TempPath right before File.Move.
                _draining = true;
                if (_activeReaders == 0)
                    _readersDrainedTcs.TrySetResult(true);
            }
            SignalProgress();
        }

        public void MarkWriteFailed(Exception ex)
        {
            lock (_sync)
            {
                _writeError = ex;
                _writeCompleted = true;
                if (_activeReaders == 0)
                    _readersDrainedTcs.TrySetResult(true);
            }
            SignalProgress();
        }

        public void MarkCommitted()
        {
            lock (_sync)
            {
                _committed = true;
            }
        }

        public void ScheduleTempCleanup()
        {
            var canDeleteNow = false;
            lock (_sync)
            {
                _cleanupTempRequested = true;
                _committed = true;
                if (_activeReaders == 0)
                    canDeleteNow = true;
            }
            if (canDeleteNow)
                TryDeleteFile(TempPath);
        }

        public void MarkFinalized(bool success) => Finalized.TrySetResult(success);

        public bool TryAttachReader()
        {
            lock (_sync)
            {
                if (_draining || _committed || _cleanupTempRequested)
                    return false;
                _activeReaders++;
                return true;
            }
        }

        public void ReleaseReader()
        {
            var shouldDeleteTemp = false;
            lock (_sync)
            {
                _activeReaders = Math.Max(0, _activeReaders - 1);
                if (_activeReaders == 0)
                {
                    if (_writeCompleted)
                        _readersDrainedTcs.TrySetResult(true);
                    if (_cleanupTempRequested)
                        shouldDeleteTemp = true;
                }
            }
            if (shouldDeleteTemp)
                TryDeleteFile(TempPath);
        }

        public async Task WaitForReadersToDrainAsync(TimeSpan timeout)
        {
            Task drainTask;
            lock (_sync)
            {
                _draining = true;
                if (_activeReaders == 0)
                {
                    _committed = true;
                    return;
                }
                drainTask = _readersDrainedTcs.Task;
            }
            try
            {
                await drainTask.WaitAsync(timeout).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // Caller falls back to File.Copy when a slow reader still holds the temp handle
            }
        }

        public Task WaitForProgressAsync(long knownOffset, CancellationToken ct)
        {
            Task signalTask;
            lock (_sync)
            {
                if (Volatile.Read(ref _writtenBytes) > knownOffset || _writeCompleted || _writeError is not null)
                    return Task.CompletedTask;
                signalTask = _progressTcs.Task;
            }
            return signalTask.WaitAsync(ct);
        }

        private void SignalProgress()
        {
            TaskCompletionSource<bool> previous;
            lock (_sync)
            {
                previous = _progressTcs;
                _progressTcs = CreateSignal();
            }
            previous.TrySetResult(true);
        }

        private static TaskCompletionSource<bool> CreateSignal() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
