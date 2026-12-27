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

builder.Services.AddSingleton(relayOptions);
builder.Services.AddSingleton<GroupRoomManager>();
builder.Services.AddSingleton<RelayConnectionHandler>();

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

app.MapGet("/healthz", (GroupRoomManager rooms) =>
{
    var stats = rooms.GetStats();
    return Results.Ok(new
    {
        status = "ok",
        version = 1,
        groups = stats.ActiveGroups,
        peers = stats.ActivePeers,
        cachedBytes = stats.CachedBytes
    });
});

app.Map("/ws", (HttpContext ctx, RelayConnectionHandler handler) => handler.HandleAsync(ctx));

app.Run();

public partial class Program;
