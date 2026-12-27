using System.Reflection;
using ClipSync.Protocol.Crypto;
using ClipSync.Relay;
using ClipSync.Relay.Hub;
using Microsoft.AspNetCore.HttpOverrides;

var builder = WebApplication.CreateBuilder(args);

var relayLogDir = Environment.GetEnvironmentVariable("CLIPSYNC_LOG_DIR");
if (!string.Equals(relayLogDir, "off", StringComparison.OrdinalIgnoreCase))
{
    var resolvedLogDir = string.IsNullOrWhiteSpace(relayLogDir)
        ? Path.Combine(AppContext.BaseDirectory, "logs")
        : relayLogDir.Trim();
    builder.Logging.AddProvider(new DailyFileLoggerProvider(resolvedLogDir));
}

var relayOptions = new RelayOptions();
builder.Configuration.GetSection("Relay").Bind(relayOptions);

// Environment variable overrides for simple Docker / systemd deployments
if (Environment.GetEnvironmentVariable("CLIPSYNC_ACCESS_TOKEN") is { } envToken)
    relayOptions.AccessToken = envToken;
if (Environment.GetEnvironmentVariable("CLIPSYNC_ALLOWED_GROUPS") is { } envGroups)
    relayOptions.AllowedGroups = envGroups;
if (int.TryParse(Environment.GetEnvironmentVariable("CLIPSYNC_READ_IDLE_TIMEOUT_MS"), out var envIdle) && envIdle >= 5000)
    relayOptions.ReadIdleTimeoutMs = envIdle;
if (long.TryParse(Environment.GetEnvironmentVariable("CLIPSYNC_MAX_CACHE_BYTES"), out var envCache) && envCache >= 1024 * 1024)
    relayOptions.MaxCacheTotalBytes = envCache;
if (Environment.GetEnvironmentVariable("CLIPSYNC_ENABLE_ROOM_LOBBY") is { } envLobby &&
    bool.TryParse(envLobby, out var lobbyEnabled))
    relayOptions.EnableRoomLobby = lobbyEnabled;
if (Environment.GetEnvironmentVariable("CLIPSYNC_ENABLE_UPDATE_PROXY") is { } envUpdateProxy &&
    bool.TryParse(envUpdateProxy, out var updateProxyEnabled))
    relayOptions.EnableUpdateProxy = updateProxyEnabled;
if (Environment.GetEnvironmentVariable("CLIPSYNC_UPDATE_REPO") is { } envUpdateRepo &&
    !string.IsNullOrWhiteSpace(envUpdateRepo))
    relayOptions.UpdateRepo = envUpdateRepo.Trim();
if (Environment.GetEnvironmentVariable("CLIPSYNC_UPDATE_CACHE_DIR") is { } envUpdateCacheDir &&
    !string.IsNullOrWhiteSpace(envUpdateCacheDir))
    relayOptions.UpdateCacheDir = envUpdateCacheDir.Trim();
if (int.TryParse(Environment.GetEnvironmentVariable("CLIPSYNC_UPDATE_MANIFEST_TTL_SECONDS"), out var envManifestTtl) && envManifestTtl >= 30)
    relayOptions.UpdateManifestTtlSeconds = envManifestTtl;

builder.Services.AddSingleton(relayOptions);
builder.Services.AddSingleton<GroupRoomManager>();
builder.Services.AddSingleton<RelayConnectionHandler>();
builder.Services.AddSingleton<UpdateProxyService>();

var bindUrl = Environment.GetEnvironmentVariable("CLIPSYNC_BIND_URL");
if (!string.IsNullOrWhiteSpace(bindUrl))
{
    builder.WebHost.UseUrls(bindUrl);
}

var app = builder.Build();

app.UseForwardedHeaders(new ForwardedHeadersOptions
{
    ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto
});

app.UseWebSockets(new WebSocketOptions
{
    KeepAliveInterval = TimeSpan.FromSeconds(25)
});

var appVersionRaw = Assembly.GetExecutingAssembly()
    .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
    ?? Assembly.GetExecutingAssembly().GetName().Version?.ToString(3)
    ?? "2.0.0";
var appVersion = appVersionRaw.Split('+')[0];

app.MapGet("/healthz", (GroupRoomManager rooms, RelayOptions opts) =>
{
    var stats = rooms.GetStats();
    return Results.Ok(new
    {
        status = "ok",
        version = 1,
        appVersion,
        updateProxyEnabled = opts.EnableUpdateProxy,
        groups = stats.ActiveGroups,
        peers = stats.ActivePeers,
        cachedBytes = stats.CachedBytes
    });
});

app.MapMethods("/updates/{fileName}", ["GET", "HEAD"], async (HttpContext http, string fileName, RelayOptions opts, UpdateProxyService proxy, CancellationToken ct) =>
{
    if (!string.IsNullOrWhiteSpace(opts.AccessToken))
    {
        var tsRaw = http.Request.Headers[SyncCrypto.UpdateTsHeader].ToString();
        var authRaw = http.Request.Headers[SyncCrypto.UpdateAuthHeader].ToString();
        if (!long.TryParse(tsRaw, out var ts) ||
            !SyncCrypto.VerifyUpdateProxySignature(opts.AccessToken, ts, fileName, authRaw))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
    }

    var (filePath, statusCode) = await proxy.GetOrFetchAsync(fileName, ct).ConfigureAwait(false);
    if (filePath is null)
        return Results.StatusCode(statusCode);

    return Results.File(filePath, UpdateProxyService.GetContentType(fileName), enableRangeProcessing: true);
});

app.Map("/ws", (HttpContext ctx, RelayConnectionHandler handler) => handler.HandleAsync(ctx));

app.Run();

public partial class Program;
