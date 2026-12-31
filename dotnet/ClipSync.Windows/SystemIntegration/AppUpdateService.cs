using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using ClipSync.Protocol.Crypto;
using ClipSync.Windows.Storage;
using Velopack;
using Velopack.Sources;

namespace ClipSync.Windows.SystemIntegration;

/// <summary>
/// 检查更新结果摘要（统一兼容 Velopack 安装版差量更新与便携版 latest.json 检查）。
/// </summary>
public sealed class AppUpdateCheckResult
{
    public bool Success { get; init; }
    public bool HasUpdate { get; init; }
    public bool IsInstalledMode { get; init; }
    public bool IsDeltaAvailable { get; init; }
    public string CurrentVersion { get; init; } = string.Empty;
    public string? TargetVersion { get; init; }
    public string? ReleaseNotes { get; init; }
    public string? SourceLabel { get; set; }
    public bool ViaRelay { get; set; }
    public string? DownloadUrl { get; init; }
    public string? ErrorMessage { get; init; }

    internal UpdateManager? VelopackManager { get; set; }
    internal UpdateInfo? VelopackUpdate { get; set; }
}

/// <summary>
/// Windows 客户端更新服务：安装版基于 Velopack（支持二进制差量更新），优先走中转站 /updates/ 缓存加速，
/// 不可用时自动回退至 GitHub Releases；便携版亦可通过 latest.json 检查新版本并引导下载安装版。
/// </summary>
public sealed class AppUpdateService
{
    public const string RepositoryUrl = "https://github.com/mjping/clip-sync";
    public const string DefaultGitHubDownloadBase = "https://github.com/mjping/clip-sync/releases/latest/download/";
    public const string ReleasesPageUrl = "https://github.com/mjping/clip-sync/releases/latest";

    private static readonly HttpClient SharedHttp = CreateHttpClient(bypassSystemProxy: false);
    private static readonly HttpClient DirectRelayHttp = CreateHttpClient(bypassSystemProxy: true);

    private static HttpClient CreateHttpClient(bool bypassSystemProxy)
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            UseProxy = !bypassSystemProxy
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"ClipSync-Windows/{CurrentVersion}");
        return client;
    }

    private sealed class ClipSyncFileDownloader(bool bypassSystemProxy, string? relayAccessToken = null) : HttpClientFileDownloader
    {
        private readonly bool _bypassSystemProxy = bypassSystemProxy;
        private readonly string? _relayAccessToken = string.IsNullOrWhiteSpace(relayAccessToken)
            ? null
            : relayAccessToken.Trim();

        protected override HttpClientHandler CreateHttpClientHandler() => new()
        {
            AllowAutoRedirect = true,
            UseProxy = !_bypassSystemProxy
        };

        private IDictionary<string, string>? WithRequestHeaders(string url, IDictionary<string, string>? headers)
        {
            var fileName = ExtractFileNameFromUrl(url);
            var isMetadata = IsMetadataFile(fileName);
            var needsAuth = !string.IsNullOrWhiteSpace(_relayAccessToken) && !string.IsNullOrWhiteSpace(fileName);
            if (!isMetadata && !needsAuth)
                return headers;

            var merged = headers is null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase);

            if (isMetadata)
            {
                merged["Cache-Control"] = "no-cache";
                merged["Pragma"] = "no-cache";
            }

            if (needsAuth)
            {
                var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                merged[SyncCrypto.UpdateTsHeader] = ts.ToString();
                merged[SyncCrypto.UpdateAuthHeader] = SyncCrypto.ComputeUpdateProxySignature(_relayAccessToken!, ts, fileName);
            }

            return merged;
        }

        public override Task DownloadFile(
            string url,
            string targetFile,
            Action<int> progress,
            IDictionary<string, string>? headers = null,
            double timeout = 30,
            CancellationToken cancelToken = default) =>
            base.DownloadFile(url, targetFile, progress, WithRequestHeaders(url, headers), timeout, cancelToken);

        public override Task<byte[]> DownloadBytes(
            string url,
            IDictionary<string, string>? headers = null,
            double timeout = 30) =>
            base.DownloadBytes(url, WithRequestHeaders(url, headers), timeout);

        public override Task<string> DownloadString(
            string url,
            IDictionary<string, string>? headers = null,
            double timeout = 30) =>
            base.DownloadString(url, WithRequestHeaders(url, headers), timeout);
    }

    private static bool IsMetadataFile(string fileName) =>
        fileName.Equals("latest.json", StringComparison.OrdinalIgnoreCase) ||
        fileName.Equals("releases.win.json", StringComparison.OrdinalIgnoreCase) ||
        fileName.Equals("RELEASES", StringComparison.OrdinalIgnoreCase) ||
        fileName.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase);

    private static string ExtractFileNameFromUrl(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return Path.GetFileName(uri.AbsolutePath);
        return Path.GetFileName(url.Split('?', '#')[0]);
    }

    public static string CurrentVersion
    {
        get
        {
            var infoVer = Assembly.GetExecutingAssembly()
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(infoVer))
                return infoVer.Split('+')[0].Trim();
            return Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "2.0.0";
        }
    }

    public bool IsInstalledMode
    {
        get
        {
            try
            {
                var mgr = new UpdateManager(new SimpleWebSource(DefaultGitHubDownloadBase));
                return mgr.IsInstalled;
            }
            catch
            {
                return false;
            }
        }
    }

    public static string? TryDeriveRelayUpdateBase(string? effectiveRelayUrl)
    {
        if (string.IsNullOrWhiteSpace(effectiveRelayUrl)) return null;
        if (!Uri.TryCreate(effectiveRelayUrl.Trim(), UriKind.Absolute, out var uri)) return null;

        var httpScheme = uri.Scheme.ToLowerInvariant() switch
        {
            "wss" => "https",
            "ws" => "http",
            "https" => "https",
            "http" => "http",
            _ => null
        };
        if (httpScheme is null) return null;

        var rawPath = (uri.AbsolutePath ?? string.Empty).TrimEnd('/');
        var prefixPath = rawPath.Equals("/ws", StringComparison.OrdinalIgnoreCase)
            ? string.Empty
            : rawPath.EndsWith("/ws", StringComparison.OrdinalIgnoreCase)
                ? rawPath[..^3]
                : rawPath;
        var builder = new UriBuilder(httpScheme, uri.Host, uri.IsDefaultPort ? -1 : uri.Port, $"{prefixPath}/updates/");
        return builder.Uri.ToString();
    }

    public static int CompareSemVer(string? left, string? right)
    {
        var l = ParseSemVer(left);
        var r = ParseSemVer(right);
        for (var i = 0; i < 3; i++)
        {
            if (l[i] != r[i]) return l[i].CompareTo(r[i]);
        }
        return 0;
    }

    private static int[] ParseSemVer(string? raw)
    {
        var parts = new int[3];
        if (string.IsNullOrWhiteSpace(raw)) return parts;
        var cleaned = raw.Trim().TrimStart('v', 'V').Split('-', '+')[0];
        var segs = cleaned.Split('.');
        for (var i = 0; i < Math.Min(3, segs.Length); i++)
        {
            if (int.TryParse(segs[i], out var v))
                parts[i] = v;
        }
        return parts;
    }

    public async Task<AppUpdateCheckResult> CheckForUpdatesAsync(
        string? effectiveRelayUrl,
        string? effectiveRelayToken = null,
        CancellationToken ct = default)
    {
        var sources = new List<(string BaseUrl, string Label, bool ViaRelay)>();
        var relayBase = TryDeriveRelayUpdateBase(effectiveRelayUrl);
        if (!string.IsNullOrWhiteSpace(relayBase))
            sources.Add((relayBase, "中转站加速", true));
        sources.Add((DefaultGitHubDownloadBase, "GitHub", false));

        var installed = IsInstalledMode;
        if (installed)
            return await CheckViaVelopackAsync(sources, effectiveRelayToken, ct).ConfigureAwait(false);

        return await CheckViaLatestManifestAsync(sources, effectiveRelayToken, ct).ConfigureAwait(false);
    }

    private async Task<AppUpdateCheckResult> CheckViaVelopackAsync(
        List<(string BaseUrl, string Label, bool ViaRelay)> sources,
        string? relayToken,
        CancellationToken ct)
    {
        string? lastError = null;
        foreach (var (baseUrl, label, viaRelay) in sources)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var webSource = viaRelay
                    ? new SimpleWebSource(baseUrl, new ClipSyncFileDownloader(bypassSystemProxy: true, relayAccessToken: relayToken))
                    : new SimpleWebSource(baseUrl, new ClipSyncFileDownloader(bypassSystemProxy: false));
                var mgr = new UpdateManager(webSource);
                var update = await mgr.CheckForUpdatesAsync().ConfigureAwait(false);
                if (update is null)
                {
                    return new AppUpdateCheckResult
                    {
                        Success = true,
                        HasUpdate = false,
                        IsInstalledMode = true,
                        CurrentVersion = CurrentVersion,
                        SourceLabel = label
                    };
                }

                var targetVer = update.TargetFullRelease.Version.ToString();

                return new AppUpdateCheckResult
                {
                    Success = true,
                    HasUpdate = true,
                    IsInstalledMode = true,
                    IsDeltaAvailable = update.DeltasToTarget is { Length: > 0 },
                    CurrentVersion = CurrentVersion,
                    TargetVersion = targetVer,
                    ReleaseNotes = update.TargetFullRelease.NotesMarkdown,
                    SourceLabel = label,
                    ViaRelay = viaRelay,
                    DownloadUrl = ReleasesPageUrl,
                    VelopackManager = mgr,
                    VelopackUpdate = update
                };
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lastError = FormatFriendlyError(ex);
                AppLogger.Warn("Update", $"Velopack check failed via {label} ({baseUrl}): {ex.Message}");
            }
        }

        return new AppUpdateCheckResult
        {
            Success = false,
            HasUpdate = false,
            IsInstalledMode = true,
            CurrentVersion = CurrentVersion,
            ErrorMessage = lastError ?? "无法连接更新源，请检查网络"
        };
    }

    private async Task<AppUpdateCheckResult> CheckViaLatestManifestAsync(
        List<(string BaseUrl, string Label, bool ViaRelay)> sources,
        string? relayToken,
        CancellationToken ct)
    {
        string? lastError = null;
        foreach (var (baseUrl, label, viaRelay) in sources)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var manifest = await FetchLatestManifestAsync(baseUrl, viaRelay, relayToken, ct).ConfigureAwait(false);
                if (manifest is null || string.IsNullOrWhiteSpace(manifest.Version))
                {
                    lastError = "线上更新清单格式无效";
                    continue;
                }

                var hasUpdate = CompareSemVer(manifest.Version, CurrentVersion) > 0;
                var setupFile = string.IsNullOrWhiteSpace(manifest.Windows?.SetupFileName)
                    ? "ClipSyncApp-win-Setup.exe"
                    : manifest.Windows.SetupFileName;

                // 便携版通过系统浏览器下载时无法附带自定义鉴权头，若中转配置了门禁口令则跳转 GitHub 下载链接
                var browserDownloadBase = viaRelay && !string.IsNullOrWhiteSpace(relayToken)
                    ? DefaultGitHubDownloadBase
                    : baseUrl;

                return new AppUpdateCheckResult
                {
                    Success = true,
                    HasUpdate = hasUpdate,
                    IsInstalledMode = false,
                    CurrentVersion = CurrentVersion,
                    TargetVersion = manifest.Version.TrimStart('v', 'V'),
                    ReleaseNotes = manifest.Notes,
                    SourceLabel = label,
                    DownloadUrl = browserDownloadBase.TrimEnd('/') + "/" + setupFile
                };
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lastError = FormatFriendlyError(ex);
                AppLogger.Warn("Update", $"Manifest check failed via {label} ({baseUrl}): {ex.Message}");
            }
        }

        return new AppUpdateCheckResult
        {
            Success = false,
            HasUpdate = false,
            IsInstalledMode = false,
            CurrentVersion = CurrentVersion,
            ErrorMessage = lastError ?? "无法连接更新源，请检查网络"
        };
    }

    /// <summary>
    /// 将底层 HTTP/网络异常转换为面向用户的简明中文提示。
    /// </summary>
    public static string FormatFriendlyError(Exception ex)
    {
        if (ex is TaskCanceledException or TimeoutException)
            return "连接更新源超时，请检查网络";

        if (ex is HttpRequestException httpEx)
        {
            if (httpEx.StatusCode is { } status)
                return FormatFriendlyStatusCode(status);

            if (httpEx.InnerException is SocketException)
                return "无法连接更新源，请检查网络";
            return "无法连接更新源，请检查网络";
        }

        if (ex is JsonException)
            return "线上更新清单格式异常，请稍后再试";

        var msg = ex.Message ?? string.Empty;
        if (msg.Contains("404", StringComparison.OrdinalIgnoreCase) || msg.Contains("Not Found", StringComparison.OrdinalIgnoreCase))
            return "暂未检测到线上发布版本";
        if (msg.Contains("502", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("503", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("504", StringComparison.OrdinalIgnoreCase))
            return "更新服务暂时不可用，请稍后再试";
        if (msg.Contains("403", StringComparison.OrdinalIgnoreCase) || msg.Contains("429", StringComparison.OrdinalIgnoreCase))
            return "更新源访问受限，请稍后再试";
        if (msg.Contains("timeout", StringComparison.OrdinalIgnoreCase) || msg.Contains("timed out", StringComparison.OrdinalIgnoreCase))
            return "连接更新源超时，请检查网络";

        return "检查更新失败，请检查网络后重试";
    }

    private static string FormatFriendlyStatusCode(HttpStatusCode status) => status switch
    {
        HttpStatusCode.NotFound => "暂未检测到线上发布版本",
        HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests => "更新源访问受限，请稍后再试",
        HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout => "更新服务暂时不可用，请稍后再试",
        _ => $"更新源返回异常状态（{(int)status}）"
    };

    public async Task DownloadVelopackUpdateAsync(
        AppUpdateCheckResult result,
        Action<int>? onProgress = null,
        CancellationToken ct = default,
        Action<string>? onSourceFallback = null)
    {
        if (result.VelopackManager is null || result.VelopackUpdate is null)
            throw new InvalidOperationException("当前不是 Velopack 安装版更新任务");

        try
        {
            await result.VelopackManager.DownloadUpdatesAsync(
                result.VelopackUpdate,
                progress: p => onProgress?.Invoke(Math.Clamp(p, 0, 100)),
                cancelToken: ct).ConfigureAwait(false);
            return;
        }
        catch (Exception ex) when (ex is not OperationCanceledException && result.ViaRelay)
        {
            AppLogger.Warn("Update", $"Velopack relay download failed ({ex.Message}); falling back to GitHub");
        }

        // 中转站代理下载安装包失败时自动回退至 GitHub Releases
        onSourceFallback?.Invoke("GitHub");
        var githubMgr = new UpdateManager(new SimpleWebSource(DefaultGitHubDownloadBase, new ClipSyncFileDownloader(bypassSystemProxy: false)));
        var githubUpdate = await githubMgr.CheckForUpdatesAsync().ConfigureAwait(false)
            ?? throw new InvalidOperationException("GitHub 未检测到对应新版本，请稍后再试");

        await githubMgr.DownloadUpdatesAsync(
            githubUpdate,
            progress: p => onProgress?.Invoke(Math.Clamp(p, 0, 100)),
            cancelToken: ct).ConfigureAwait(false);

        result.VelopackManager = githubMgr;
        result.VelopackUpdate = githubUpdate;
        result.ViaRelay = false;
        result.SourceLabel = "GitHub";
    }

    public void ApplyUpdatesAndRestart(AppUpdateCheckResult result)
    {
        if (result.VelopackManager is null || result.VelopackUpdate is null)
            throw new InvalidOperationException("当前无已下载的 Velopack 更新包");

        result.VelopackManager.ApplyUpdatesAndRestart(result.VelopackUpdate.TargetFullRelease);
    }

    private static async Task<LatestManifestDto?> FetchLatestManifestAsync(
        string baseUrl,
        bool viaRelay,
        string? relayToken,
        CancellationToken ct)
    {
        var url = baseUrl.TrimEnd('/') + "/latest.json";
        var http = viaRelay ? DirectRelayHttp : SharedHttp;
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true };
        req.Headers.TryAddWithoutValidation("Pragma", "no-cache");
        if (viaRelay && !string.IsNullOrWhiteSpace(relayToken))
        {
            var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            req.Headers.TryAddWithoutValidation(SyncCrypto.UpdateTsHeader, ts.ToString());
            req.Headers.TryAddWithoutValidation(
                SyncCrypto.UpdateAuthHeader,
                SyncCrypto.ComputeUpdateProxySignature(relayToken, ts, "latest.json"));
        }
        using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<LatestManifestDto>(json, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        });
    }

    private sealed record LatestManifestDto(
        string? Version,
        string? Tag,
        string? Notes,
        LatestWindowsDto? Windows);

    private sealed record LatestWindowsDto(
        string? PackId,
        string? SetupFileName,
        string? PortableFileName);
}
