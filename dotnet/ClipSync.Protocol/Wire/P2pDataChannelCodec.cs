using System.Buffers.Binary;
using System.Text;

namespace ClipSync.Protocol.Wire;

/// <summary>
/// WebRTC DataChannel 子分包消息类型。
/// </summary>
public enum P2pFrameType : byte
{
    TextControl = 0x01,
    BinaryFileChunk = 0x02,
    KeepalivePing = 0x03,
    KeepalivePong = 0x04
}

/// <summary>
/// 从 DataChannel 子分包重组完成后的完整应用层消息。
/// </summary>
public sealed record P2pDecodedMessage(
    P2pFrameType Type,
    uint MessageId,
    byte[] Payload)
{
    public string AsUtf8Text() => Encoding.UTF8.GetString(Payload);
}

/// <summary>
/// WebRTC DataChannel 32 KiB 子分包编解码器与重组器（用于规避 SCTP 单消息体积上限并平滑背压）。
/// 帧格式：[1B type][4B uint32 messageId][2B uint16 partIndex][2B uint16 totalParts][payload]
/// </summary>
public static class P2pDataChannelCodec
{
    public const int HeaderBytes = 9;
    public const int MaxPartPayloadBytes = ProtocolConstants.P2pSubFramePayloadBytes;
    public const int MaxMessageBytes = ProtocolConstants.MaxWsFrameBytes;
    public const int MaxPartsPerMessage = 64;

    public static List<byte[]> SplitMessage(
        P2pFrameType type,
        uint messageId,
        ReadOnlySpan<byte> payload,
        int maxPartPayloadBytes = MaxPartPayloadBytes)
    {
        if (maxPartPayloadBytes <= 0 || maxPartPayloadBytes > MaxPartPayloadBytes)
            throw new ArgumentOutOfRangeException(nameof(maxPartPayloadBytes));
        if (payload.Length > MaxMessageBytes)
            throw new ArgumentOutOfRangeException(nameof(payload), $"P2P message exceeds {MaxMessageBytes} bytes.");

        var totalParts = payload.Length == 0
            ? 1
            : (payload.Length + maxPartPayloadBytes - 1) / maxPartPayloadBytes;
        if (totalParts > MaxPartsPerMessage)
            throw new InvalidOperationException($"P2P message splits into too many parts ({totalParts}).");

        var frames = new List<byte[]>(totalParts);
        for (var i = 0; i < totalParts; i++)
        {
            var offset = i * maxPartPayloadBytes;
            var len = payload.Length == 0 ? 0 : Math.Min(maxPartPayloadBytes, payload.Length - offset);
            var frame = new byte[HeaderBytes + len];
            frame[0] = (byte)type;
            BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(1, 4), messageId);
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(5, 2), (ushort)i);
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(7, 2), (ushort)totalParts);
            if (len > 0)
                payload.Slice(offset, len).CopyTo(frame.AsSpan(HeaderBytes));
            frames.Add(frame);
        }
        return frames;
    }

    public static List<byte[]> SplitText(uint messageId, string utf8Text, int maxPartPayloadBytes = MaxPartPayloadBytes) =>
        SplitMessage(P2pFrameType.TextControl, messageId, Encoding.UTF8.GetBytes(utf8Text), maxPartPayloadBytes);

    public static byte[] EncodeKeepalive(P2pFrameType type, uint messageId, long timestampMs)
    {
        if (type is not (P2pFrameType.KeepalivePing or P2pFrameType.KeepalivePong))
            throw new ArgumentOutOfRangeException(nameof(type));
        Span<byte> payload = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(payload, timestampMs);
        return SplitMessage(type, messageId, payload)[0];
    }

    public static long DecodeKeepaliveTimestamp(ReadOnlySpan<byte> payload)
    {
        if (payload.Length != 8)
            throw new InvalidDataException($"Invalid keepalive payload length: {payload.Length}");
        return BinaryPrimitives.ReadInt64BigEndian(payload);
    }

    /// <summary>
    /// 解析并规范化 STUN 服务器列表，支持逗号/分号/空白分隔及省略 stun: 前缀或端口的写法。
    /// </summary>
    public static List<string> ResolveStunServers(string? customRaw, Uri? relayUri, int? relayStunPort)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string? normalized)
        {
            if (!string.IsNullOrWhiteSpace(normalized) && result.Count < 6 && seen.Add(normalized))
                result.Add(normalized);
        }

        var hasCustom = false;
        if (!string.IsNullOrWhiteSpace(customRaw))
        {
            var tokens = customRaw.Split([',', ';', '\r', '\n', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var token in tokens)
            {
                if (TryNormalizeStunUri(token, out var normalized))
                {
                    hasCustom = true;
                    TryAdd(normalized);
                }
            }
        }

        if (relayUri is not null && relayStunPort is > 0 and <= 65535 && !string.IsNullOrWhiteSpace(relayUri.Host))
        {
            var host = relayUri.Host;
            var formattedHost = host.Contains(':') && !host.StartsWith('[') ? $"[{host}]" : host;
            TryAdd($"stun:{formattedHost}:{relayStunPort.Value}");
        }

        if (!hasCustom)
        {
            foreach (var fallback in ProtocolConstants.DefaultStunServers)
                TryAdd(fallback);
        }

        return result;
    }

    public static bool TryNormalizeStunUri(string? raw, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        var trimmed = raw.Trim();
        if (trimmed.StartsWith("stun://", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[7..];
        else if (trimmed.StartsWith("stun:", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[5..];
        else if (trimmed.Contains("://", StringComparison.Ordinal))
            return false;

        trimmed = trimmed.Trim().TrimEnd('/');
        if (string.IsNullOrWhiteSpace(trimmed)) return false;
        foreach (var ch in trimmed)
        {
            if (char.IsWhiteSpace(ch) || ch == '/' || ch == '?' || ch == '#' || ch == '@')
                return false;
        }

        string host;
        var port = ProtocolConstants.DefaultStunPort;

        if (trimmed.StartsWith('['))
        {
            var closeIdx = trimmed.IndexOf(']');
            if (closeIdx <= 1) return false;
            host = trimmed[..(closeIdx + 1)];
            if (closeIdx + 1 < trimmed.Length)
            {
                if (trimmed[closeIdx + 1] != ':') return false;
                if (!int.TryParse(trimmed[(closeIdx + 2)..], out port) || port is <= 0 or > 65535)
                    return false;
            }
        }
        else
        {
            var firstColon = trimmed.IndexOf(':');
            var lastColon = trimmed.LastIndexOf(':');
            if (firstColon > 0 && firstColon == lastColon)
            {
                host = trimmed[..firstColon];
                if (!int.TryParse(trimmed[(firstColon + 1)..], out port) || port is <= 0 or > 65535)
                    return false;
            }
            else if (firstColon != lastColon)
            {
                // Bare IPv6 literal without brackets
                host = $"[{trimmed}]";
            }
            else
            {
                host = trimmed;
            }
        }

        if (string.IsNullOrWhiteSpace(host)) return false;
        normalized = $"stun:{host.ToLowerInvariant()}:{port}";
        return true;
    }

    /// <summary>
    /// 从规范化（或原始）STUN URI 中解析裸主机名（去除 IPv6 方括号）与端口号。
    /// </summary>
    public static bool TryParseStunHostPort(string? rawOrNormalized, out string host, out int port)
    {
        host = string.Empty;
        port = 0;
        if (!TryNormalizeStunUri(rawOrNormalized, out var normalized))
            return false;

        var body = normalized[5..]; // strip "stun:"
        if (body.StartsWith('['))
        {
            var closeIdx = body.IndexOf(']');
            if (closeIdx <= 1 || closeIdx + 2 >= body.Length || body[closeIdx + 1] != ':')
                return false;
            host = body[1..closeIdx];
            return int.TryParse(body[(closeIdx + 2)..], out port) && port is > 0 and <= 65535;
        }

        var colonIdx = body.LastIndexOf(':');
        if (colonIdx <= 0 || colonIdx + 1 >= body.Length)
            return false;
        host = body[..colonIdx];
        return int.TryParse(body[(colonIdx + 1)..], out port) && port is > 0 and <= 65535;
    }
}

/// <summary>
/// 有界内存的 DataChannel 子分包重组器（非线程安全，单通道接收串行调用）。
/// </summary>
public sealed class P2pFrameReassembler
{
    private const int MaxInFlightMessages = 16;
    private static readonly TimeSpan StaleEntryTimeout = TimeSpan.FromSeconds(30);

    private readonly Dictionary<uint, PartialEntry> _inFlight = new();

    public P2pDecodedMessage? AddSubFrame(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < P2pDataChannelCodec.HeaderBytes)
            throw new InvalidDataException("P2P sub-frame too short.");

        var rawType = frame[0];
        if (!Enum.IsDefined(typeof(P2pFrameType), rawType))
            throw new InvalidDataException($"Unknown P2P sub-frame type: 0x{rawType:X2}");

        var type = (P2pFrameType)rawType;
        var messageId = BinaryPrimitives.ReadUInt32BigEndian(frame.Slice(1, 4));
        var partIndex = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(5, 2));
        var totalParts = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(7, 2));

        if (totalParts == 0 || totalParts > P2pDataChannelCodec.MaxPartsPerMessage)
            throw new InvalidDataException($"Invalid P2P totalParts: {totalParts}");
        if (partIndex >= totalParts)
            throw new InvalidDataException($"Invalid P2P partIndex {partIndex} for totalParts {totalParts}");

        var payloadSpan = frame.Slice(P2pDataChannelCodec.HeaderBytes);
        if (payloadSpan.Length > P2pDataChannelCodec.MaxPartPayloadBytes)
            throw new InvalidDataException($"P2P sub-frame payload too large: {payloadSpan.Length}");

        if (totalParts == 1)
        {
            return new P2pDecodedMessage(type, messageId, payloadSpan.ToArray());
        }

        PruneStaleEntries();

        if (!_inFlight.TryGetValue(messageId, out var entry))
        {
            if (_inFlight.Count >= MaxInFlightMessages)
            {
                var oldestKey = _inFlight.MinBy(kv => kv.Value.LastUpdatedUtc).Key;
                _inFlight.Remove(oldestKey);
            }

            entry = new PartialEntry(type, totalParts);
            _inFlight[messageId] = entry;
        }
        else if (entry.Type != type || entry.TotalParts != totalParts)
        {
            _inFlight.Remove(messageId);
            throw new InvalidDataException("Conflicting P2P sub-frame header for in-flight message.");
        }

        if (entry.Parts[partIndex] is null)
        {
            var nextTotal = entry.AccumulatedBytes + payloadSpan.Length;
            if (nextTotal > P2pDataChannelCodec.MaxMessageBytes)
            {
                _inFlight.Remove(messageId);
                throw new InvalidDataException($"Reassembled P2P message exceeds {P2pDataChannelCodec.MaxMessageBytes} bytes.");
            }

            entry.Parts[partIndex] = payloadSpan.ToArray();
            entry.AccumulatedBytes = nextTotal;
            entry.ReceivedCount++;
            entry.LastUpdatedUtc = DateTimeOffset.UtcNow;
        }

        if (entry.ReceivedCount < entry.TotalParts)
            return null;

        _inFlight.Remove(messageId);
        var combined = new byte[entry.AccumulatedBytes];
        var pos = 0;
        for (var i = 0; i < entry.TotalParts; i++)
        {
            var part = entry.Parts[i]!;
            Buffer.BlockCopy(part, 0, combined, pos, part.Length);
            pos += part.Length;
        }
        return new P2pDecodedMessage(entry.Type, messageId, combined);
    }

    public void Clear() => _inFlight.Clear();

    private void PruneStaleEntries()
    {
        if (_inFlight.Count == 0) return;
        var cutoff = DateTimeOffset.UtcNow - StaleEntryTimeout;
        List<uint>? expired = null;
        foreach (var kv in _inFlight)
        {
            if (kv.Value.LastUpdatedUtc < cutoff)
            {
                expired ??= [];
                expired.Add(kv.Key);
            }
        }
        if (expired is not null)
        {
            foreach (var id in expired)
                _inFlight.Remove(id);
        }
    }

    private sealed class PartialEntry(P2pFrameType type, int totalParts)
    {
        public P2pFrameType Type { get; } = type;
        public int TotalParts { get; } = totalParts;
        public byte[]?[] Parts { get; } = new byte[]?[totalParts];
        public int ReceivedCount { get; set; }
        public int AccumulatedBytes { get; set; }
        public DateTimeOffset LastUpdatedUtc { get; set; } = DateTimeOffset.UtcNow;
    }
}
