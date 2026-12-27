using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace ClipSync.Relay.Hub;

/// <summary>
/// 中转站内嵌的客户端更新缓存代理：按严格白名单代理并缓存 GitHub Releases 更新产物，
/// 为国内 Windows（Velopack 差量包）与 Android（APK）客户端提供低延迟稳定下载。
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

    private readonly RelayOptions _options;
    private readonly ILogger<UpdateProxyService> _logger;
    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private readonly string _cacheDir;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _fileLocks = new(StringComparer.Ordinal);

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
                Timeout = TimeSpan.FromMinutes(3)
            };
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("ClipSync-Relay-UpdateProxy/2.0");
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

    public async Task<(string? FilePath, int StatusCode)> GetOrFetchAsync(string fileName, CancellationToken ct)
    {
        if (!_options.EnableUpdateProxy || !IsAllowedFileName(fileName))
            return (null, StatusCodes.Status404NotFound);

        Directory.CreateDirectory(_cacheDir);
        var targetPath = Path.Combine(_cacheDir, fileName);
        var etagPath = targetPath + ".etag";
        var isImmutable = NupkgFileRegex().IsMatch(fileName);
        var ttlSeconds = Math.Max(30, _options.UpdateManifestTtlSeconds);

        // Fast path: immutable nupkg or fresh metadata/binary cache
        if (IsCacheFresh(targetPath, isImmutable, ttlSeconds))
            return (targetPath, StatusCodes.Status200OK);

        var gate = _fileLocks.GetOrAdd(fileName, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (IsCacheFresh(targetPath, isImmutable, ttlSeconds))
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
                using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (resp.StatusCode == HttpStatusCode.NotModified && File.Exists(targetPath))
                {
                    File.SetLastWriteTimeUtc(targetPath, DateTime.UtcNow);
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

                var tmpPath = targetPath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
                try
                {
                    await using (var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                    await using (var dst = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true))
                    {
                        await src.CopyToAsync(dst, ct).ConfigureAwait(false);
                    }

                    File.Move(tmpPath, targetPath, overwrite: true);
                    File.SetLastWriteTimeUtc(targetPath, DateTime.UtcNow);

                    var etag = resp.Headers.ETag?.ToString();
                    if (!string.IsNullOrWhiteSpace(etag))
                        await File.WriteAllTextAsync(etagPath, etag, ct).ConfigureAwait(false);
                    else if (File.Exists(etagPath))
                        File.Delete(etagPath);

                    if (isImmutable)
                        PruneOldNupkgCaches();

                    _logger.LogInformation("Cached update artifact {File} ({Bytes} bytes)", fileName, new FileInfo(targetPath).Length);
                    return (targetPath, StatusCodes.Status200OK);
                }
                catch
                {
                    try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                    throw;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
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

    private static bool IsCacheFresh(string path, bool isImmutable, int ttlSeconds)
    {
        if (!File.Exists(path)) return false;
        if (isImmutable) return true;
        var age = DateTime.UtcNow - File.GetLastWriteTimeUtc(path);
        return age.TotalSeconds < ttlSeconds;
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
                try { old.Delete(); } catch { }
                try
                {
                    var etag = old.FullName + ".etag";
                    if (File.Exists(etag)) File.Delete(etag);
                }
                catch { }
            }
        }
        catch { }
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
            _http.Dispose();
        foreach (var gate in _fileLocks.Values)
            gate.Dispose();
    }

    [GeneratedRegex(@"^ClipSyncApp-[0-9A-Za-z.\-]+-(full|delta)\.nupkg$", RegexOptions.CultureInvariant)]
    private static partial Regex NupkgFileRegex();
}
