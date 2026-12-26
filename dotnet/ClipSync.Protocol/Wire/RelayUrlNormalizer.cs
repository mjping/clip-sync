using System.Net;
using System.Net.Sockets;

namespace ClipSync.Protocol.Wire;

/// <summary>
/// Normalizes user-friendly relay inputs (bare domain, IP:port, http/https, or full ws/wss URLs)
/// into canonical WebSocket endpoint URLs ending with /ws when no explicit path is specified.
/// </summary>
public static class RelayUrlNormalizer
{
    public const string DefaultPath = "/ws";

    public static string NormalizeOrEmpty(string? raw) =>
        TryNormalize(raw, out var normalized, out _) ? normalized : string.Empty;

    public static bool TryNormalize(string? raw, out string normalized, out string? error)
    {
        normalized = string.Empty;
        error = null;

        var trimmed = raw?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            error = "请填写中转域名或 IP:端口";
            return false;
        }

        foreach (var ch in trimmed)
        {
            if (char.IsWhiteSpace(ch))
            {
                error = "中转地址不能包含空格";
                return false;
            }
        }

        string? explicitScheme = null;
        string rest;

        var schemeIdx = trimmed.IndexOf("://", StringComparison.Ordinal);
        if (schemeIdx >= 0)
        {
            var rawScheme = trimmed[..schemeIdx].ToLowerInvariant();
            explicitScheme = rawScheme switch
            {
                "ws" or "http" => "ws",
                "wss" or "https" => "wss",
                _ => null
            };
            if (explicitScheme is null)
            {
                error = "仅支持填写域名、IP:端口，或 ws://、wss://、http://、https:// 地址";
                return false;
            }
            rest = trimmed[(schemeIdx + 3)..];
        }
        else
        {
            rest = trimmed;
        }

        var hashIdx = rest.IndexOf('#');
        if (hashIdx >= 0)
            rest = rest[..hashIdx];

        var pathStart = rest.IndexOfAny(['/', '?']);
        var authority = pathStart >= 0 ? rest[..pathStart] : rest;
        var pathAndQuery = pathStart >= 0 ? rest[pathStart..] : string.Empty;

        if (string.IsNullOrEmpty(authority) || authority.Contains('@'))
        {
            error = "中转地址格式不正确，请填写域名或 IP:端口";
            return false;
        }

        if (!TryParseAuthority(authority, out var host, out var port, out var isIpOrLocalhost, out error))
            return false;

        var scheme = explicitScheme ?? (isIpOrLocalhost
            ? (port == 443 ? "wss" : "ws")
            : (port == 80 ? "ws" : "wss"));

        var includePort = port.HasValue &&
            !((scheme == "ws" && port.Value == 80) || (scheme == "wss" && port.Value == 443));
        var formattedAuthority = includePort ? $"{host}:{port!.Value}" : host;

        string path;
        string query;
        var qIdx = pathAndQuery.IndexOf('?');
        if (qIdx >= 0)
        {
            path = pathAndQuery[..qIdx];
            query = pathAndQuery[qIdx..];
        }
        else
        {
            path = pathAndQuery;
            query = string.Empty;
        }

        if (string.IsNullOrEmpty(path) || path == "/")
            path = DefaultPath;
        else if (!path.StartsWith('/'))
            path = "/" + path;

        normalized = $"{scheme}://{formattedAuthority}{path}{query}";
        return true;
    }

    private static bool TryParseAuthority(
        string authority,
        out string normalizedHost,
        out int? port,
        out bool isIpOrLocalhost,
        out string? error)
    {
        normalizedHost = string.Empty;
        port = null;
        isIpOrLocalhost = false;
        error = null;

        string rawHost;
        string? rawPort = null;

        if (authority.StartsWith('['))
        {
            var closeIdx = authority.IndexOf(']');
            if (closeIdx <= 1)
            {
                error = "IPv6 地址格式不正确，示例：[::1]:19528";
                return false;
            }
            var ipv6Inner = authority[1..closeIdx];
            if (!IPAddress.TryParse(ipv6Inner, out var ip6) || ip6.AddressFamily != AddressFamily.InterNetworkV6)
            {
                error = "IPv6 地址格式不正确";
                return false;
            }
            var tail = authority[(closeIdx + 1)..];
            if (tail.Length > 0)
            {
                if (!tail.StartsWith(':') || tail.Length == 1)
                {
                    error = "端口格式不正确";
                    return false;
                }
                rawPort = tail[1..];
            }
            normalizedHost = $"[{ip6.ToString().ToLowerInvariant()}]";
            isIpOrLocalhost = true;
            return TryParseOptionalPort(rawPort, out port, out error);
        }

        var firstColon = authority.IndexOf(':');
        var lastColon = authority.LastIndexOf(':');
        if (firstColon != lastColon)
        {
            // Bare IPv6 address without brackets (no port)
            if (IPAddress.TryParse(authority, out var bareIp6) && bareIp6.AddressFamily == AddressFamily.InterNetworkV6)
            {
                normalizedHost = $"[{bareIp6.ToString().ToLowerInvariant()}]";
                isIpOrLocalhost = true;
                return true;
            }
            error = "中转地址格式不正确，IPv6 带端口请用方括号如 [::1]:19528";
            return false;
        }

        if (firstColon >= 0)
        {
            rawHost = authority[..firstColon];
            rawPort = authority[(firstColon + 1)..];
            if (string.IsNullOrEmpty(rawPort))
            {
                error = "端口号不能为空";
                return false;
            }
        }
        else
        {
            rawHost = authority;
        }

        if (!TryParseOptionalPort(rawPort, out port, out error))
            return false;

        if (string.IsNullOrEmpty(rawHost))
        {
            error = "请填写中转域名或 IP";
            return false;
        }

        if (IsNumericDotSequence(rawHost))
        {
            if (!TryValidateStrictIpv4(rawHost))
            {
                error = "IPv4 地址格式不正确";
                return false;
            }
            normalizedHost = rawHost;
            isIpOrLocalhost = true;
            return true;
        }

        var lowerHost = rawHost.ToLowerInvariant();
        if (!IsValidHostname(lowerHost))
        {
            error = "域名格式不正确，请检查是否包含非法字符";
            return false;
        }

        normalizedHost = lowerHost;
        isIpOrLocalhost = lowerHost == "localhost" || lowerHost.EndsWith(".local", StringComparison.Ordinal);
        return true;
    }

    private static bool TryParseOptionalPort(string? rawPort, out int? port, out string? error)
    {
        port = null;
        error = null;
        if (rawPort is null) return true;

        foreach (var ch in rawPort)
        {
            if (ch is < '0' or > '9')
            {
                error = "端口必须为 1~65535 的数字";
                return false;
            }
        }

        if (!int.TryParse(rawPort, out var p) || p is < 1 or > 65535)
        {
            error = "端口需在 1~65535 之间";
            return false;
        }

        port = p;
        return true;
    }

    private static bool IsNumericDotSequence(string s)
    {
        var hasDigit = false;
        foreach (var ch in s)
        {
            if (ch is >= '0' and <= '9')
                hasDigit = true;
            else if (ch != '.')
                return false;
        }
        return hasDigit;
    }

    private static bool TryValidateStrictIpv4(string s)
    {
        var parts = s.Split('.');
        if (parts.Length != 4) return false;
        foreach (var p in parts)
        {
            if (p.Length == 0 || p.Length > 3) return false;
            if (!int.TryParse(p, out var val) || val is < 0 or > 255) return false;
        }
        return true;
    }

    private static bool IsValidHostname(string host)
    {
        if (host.Length == 0 || host.Length > 253) return false;
        if (host.StartsWith('.') || host.EndsWith('.')) return false;

        var labels = host.Split('.');
        foreach (var label in labels)
        {
            if (label.Length is 0 or > 63) return false;
            if (label[0] == '-' || label[^1] == '-') return false;
            foreach (var ch in label)
            {
                var ok = (ch is >= 'a' and <= 'z') || (ch is >= '0' and <= '9') || ch == '-';
                if (!ok) return false;
            }
        }
        return true;
    }
}
