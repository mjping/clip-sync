using System.Text;

namespace ClipSync.Protocol.Wire;

public sealed record PairingInfo(
    string SyncKey,
    string? RelayUrl,
    string? RelayToken,
    string? LanEndpoint,
    string? RoomName = null,
    bool? RoomVisible = null);

public static class PairingUri
{
    public const string Scheme = "clipsync";

    public static string Encode(
        string syncKey,
        string? relayUrl = null,
        string? relayToken = null,
        string? lanEndpoint = null,
        string? roomName = null,
        bool? roomVisible = null)
    {
        if (string.IsNullOrWhiteSpace(syncKey))
            throw new ArgumentException("SyncKey cannot be empty.", nameof(syncKey));

        var sb = new StringBuilder();
        sb.Append("clipsync://pair?v=1&k=").Append(Uri.EscapeDataString(syncKey.Trim()));

        if (!string.IsNullOrWhiteSpace(relayUrl))
            sb.Append("&r=").Append(Uri.EscapeDataString(relayUrl.Trim()));
        if (!string.IsNullOrWhiteSpace(relayToken))
            sb.Append("&rt=").Append(Uri.EscapeDataString(relayToken.Trim()));
        if (!string.IsNullOrWhiteSpace(lanEndpoint))
            sb.Append("&lan=").Append(Uri.EscapeDataString(lanEndpoint.Trim()));
        if (!string.IsNullOrWhiteSpace(roomName))
            sb.Append("&rn=").Append(Uri.EscapeDataString(roomName.Trim()));
        if (roomVisible.HasValue)
            sb.Append("&rv=").Append(roomVisible.Value ? "1" : "0");

        return sb.ToString();
    }

    public static bool TryParse(string raw, out PairingInfo? info, out string? error)
    {
        info = null;
        error = null;

        if (string.IsNullOrWhiteSpace(raw) || !Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri))
        {
            error = "无效的配对二维码格式";
            return false;
        }

        if (!string.Equals(uri.Scheme, Scheme, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(uri.Host, "pair", StringComparison.OrdinalIgnoreCase))
        {
            error = "不是 ClipSync 配对二维码";
            return false;
        }

        var query = ParseQuery(uri.Query);
        if (!query.TryGetValue("k", out var syncKey) || string.IsNullOrWhiteSpace(syncKey))
        {
            error = "二维码缺少同步密钥";
            return false;
        }

        query.TryGetValue("r", out var relayUrl);
        query.TryGetValue("rt", out var relayToken);
        query.TryGetValue("lan", out var lanEndpoint);
        query.TryGetValue("rn", out var roomName);
        query.TryGetValue("rv", out var roomVisibleRaw);
        bool? roomVisible = roomVisibleRaw?.Trim().ToLowerInvariant() switch
        {
            "1" or "true" => true,
            "0" or "false" => false,
            _ => null
        };

        info = new PairingInfo(
            syncKey.Trim(),
            string.IsNullOrWhiteSpace(relayUrl) ? null : relayUrl.Trim(),
            string.IsNullOrWhiteSpace(relayToken) ? null : relayToken.Trim(),
            string.IsNullOrWhiteSpace(lanEndpoint) ? null : lanEndpoint.Trim(),
            string.IsNullOrWhiteSpace(roomName) ? null : roomName.Trim(),
            roomVisible);
        return true;
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(query)) return map;

        var trimmed = query.StartsWith('?') ? query[1..] : query;
        foreach (var pair in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = pair.IndexOf('=');
            if (idx <= 0) continue;
            var k = Uri.UnescapeDataString(pair[..idx]);
            var v = Uri.UnescapeDataString(pair[(idx + 1)..]);
            map[k] = v;
        }

        return map;
    }
}
