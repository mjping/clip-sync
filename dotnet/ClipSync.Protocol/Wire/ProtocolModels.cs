using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClipSync.Protocol.Wire;

public static class ProtocolJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };
}

public sealed record PeerInfo(
    string DeviceId,
    string DeviceName,
    string Platform);

public sealed record LatestItemMeta(
    string EventId,
    string SenderId,
    long Ts,
    string Kind,
    int TotalSize,
    string Nonce);

public sealed record ChallengeMessage(
    string T,
    int V,
    string Nonce,
    long ServerTime,
    string? ServerDeviceId = null,
    bool RequireRelayAuth = false)
{
    public static ChallengeMessage Create(string nonce, long serverTime, string? serverDeviceId = null, bool requireRelayAuth = false) =>
        new("challenge", ProtocolConstants.ProtocolVersion, nonce, serverTime, serverDeviceId, requireRelayAuth);
}

public sealed record AuthMessage(
    string T,
    int V,
    string GroupId,
    string DeviceId,
    string DeviceName,
    string Platform,
    string? LatestEventId,
    long LatestTs,
    string Sig,
    string? RelaySig = null)
{
    public static AuthMessage Create(
        string groupId,
        string deviceId,
        string deviceName,
        string platform,
        string? latestEventId,
        long latestTs,
        string sig,
        string? relaySig = null) =>
        new("auth", ProtocolConstants.ProtocolVersion, groupId, deviceId, deviceName, platform, latestEventId, latestTs, sig, relaySig);
}

public sealed record AuthOkMessage(
    string T,
    int V,
    string SessionId,
    string? ServerDeviceId,
    string? ServerSig,
    List<PeerInfo> Peers,
    LatestItemMeta? LatestMeta)
{
    public static AuthOkMessage Create(
        string sessionId,
        List<PeerInfo> peers,
        LatestItemMeta? latestMeta,
        string? serverDeviceId = null,
        string? serverSig = null) =>
        new("auth_ok", ProtocolConstants.ProtocolVersion, sessionId, serverDeviceId, serverSig, peers, latestMeta);
}

public sealed record AuthErrorMessage(
    string T,
    int V,
    string Code,
    string Message)
{
    public static AuthErrorMessage Create(string code, string message) =>
        new("auth_err", ProtocolConstants.ProtocolVersion, code, message);
}

public sealed record PeersMessage(
    string T,
    List<PeerInfo> Peers)
{
    public static PeersMessage Create(List<PeerInfo> peers) => new("peers", peers);
}

public sealed record PingMessage(
    string T,
    long Seq,
    long Ts)
{
    public static PingMessage Create(long seq, long ts) => new("ping", seq, ts);
}

public sealed record PongMessage(
    string T,
    long Seq,
    long Ts)
{
    public static PongMessage Create(long seq, long ts) => new("pong", seq, ts);
}

public sealed record AckMessage(
    string T,
    string EventId,
    string ReceiverId,
    long Ts)
{
    public static AckMessage Create(string eventId, string receiverId, long ts) =>
        new("ack", eventId, receiverId, ts);
}

public sealed record PullLatestMessage(
    string T,
    string EventId)
{
    public static PullLatestMessage Create(string eventId) => new("pull_latest", eventId);
}

public sealed record ChunkHeader(
    string EventId,
    string SenderId,
    long Ts,
    string Kind,
    int TotalSize,
    int ChunkIndex,
    int TotalChunks,
    string Nonce,
    List<string>? ExcludeDeviceIds = null,
    bool IsBackfill = false);

public sealed record EncryptedBlobEnvelope(
    string EventId,
    string SenderId,
    long Ts,
    string Kind,
    byte[] Nonce,
    byte[] CiphertextAndTag)
{
    public LatestItemMeta ToLatestMeta() => new(
        EventId,
        SenderId,
        Ts,
        Kind,
        CiphertextAndTag.Length,
        Convert.ToBase64String(Nonce));
}

public static class ControlMessageParser
{
    public static string? PeekType(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty("t", out var prop) && prop.ValueKind == JsonValueKind.String)
            return prop.GetString();
        return null;
    }

    public static T Deserialize<T>(string json) =>
        JsonSerializer.Deserialize<T>(json, ProtocolJson.Options)
        ?? throw new JsonException($"Failed to deserialize {typeof(T).Name}.");

    public static string Serialize<T>(T message) =>
        JsonSerializer.Serialize(message, ProtocolJson.Options);
}
