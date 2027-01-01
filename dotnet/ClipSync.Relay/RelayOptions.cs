namespace ClipSync.Relay;

public sealed class RelayOptions
{
    public string? AccessToken { get; set; }
    public string? AllowedGroups { get; set; }
    public int MaxGroups { get; set; } = 1000;
    public long MaxCacheTotalBytes { get; set; } = 128L * 1024 * 1024;
    public int LatestCacheTtlMinutes { get; set; } = 24 * 60;
    public int ReadIdleTimeoutMs { get; set; } = 60_000;
    public int AuthTimeoutMs { get; set; } = 10_000;
    public bool EnableRoomLobby { get; set; } = true;
    public int MaxRoomPasswordFailuresPerMinute { get; set; } = 8;
    public bool EnableUpdateProxy { get; set; } = true;
    public string UpdateRepo { get; set; } = "mjping/clip-sync";
    public string? UpdateCacheDir { get; set; }
    public string? UpdateUpstreamBaseUrl { get; set; }
    public int UpdateManifestTtlSeconds { get; set; } = 30;
    public int StunUdpPort { get; set; } = 0;
    public int MaxP2pSignalsPer10Seconds { get; set; } = 80;

    public HashSet<string> GetAllowedGroupSet()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(AllowedGroups)) return set;

        foreach (var part in AllowedGroups.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.Length > 0)
                set.Add(part);
        }

        return set;
    }

    public bool RequiresAccessToken => !string.IsNullOrWhiteSpace(AccessToken);
}
