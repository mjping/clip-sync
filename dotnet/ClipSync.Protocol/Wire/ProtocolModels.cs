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
    string Platform,
    List<string>? Capabilities = null)
{
    public bool SupportsCapability(string capability) =>
        Capabilities is not null && Capabilities.Contains(capability, StringComparer.Ordinal);
}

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
    string? RelaySig = null,
    string? RoomName = null,
    bool? RoomVisible = null,
    string? ExpectedPublicRoomId = null,
    List<string>? Capabilities = null)
{
    public static AuthMessage Create(
        string groupId,
        string deviceId,
        string deviceName,
        string platform,
        string? latestEventId,
        long latestTs,
        string sig,
        string? relaySig = null,
        string? roomName = null,
        bool? roomVisible = null,
        string? expectedPublicRoomId = null,
        List<string>? capabilities = null) =>
        new("auth", ProtocolConstants.ProtocolVersion, groupId, deviceId, deviceName, platform, latestEventId, latestTs, sig, relaySig, roomName, roomVisible, expectedPublicRoomId, capabilities);
}

public sealed record AuthOkMessage(
    string T,
    int V,
    string SessionId,
    string? ServerDeviceId,
    string? ServerSig,
    List<PeerInfo> Peers,
    LatestItemMeta? LatestMeta,
    string? PublicRoomId = null,
    string? RoomName = null,
    bool? RoomVisible = null,
    int? StunPort = null)
{
    public static AuthOkMessage Create(
        string sessionId,
        List<PeerInfo> peers,
        LatestItemMeta? latestMeta,
        string? serverDeviceId = null,
        string? serverSig = null,
        string? publicRoomId = null,
        string? roomName = null,
        bool? roomVisible = null,
        int? stunPort = null) =>
        new("auth_ok", ProtocolConstants.ProtocolVersion, sessionId, serverDeviceId, serverSig, peers, latestMeta, publicRoomId, roomName, roomVisible, stunPort);
}

/// <summary>
/// 房间大厅中对外展示的公开房间摘要（不包含 GroupId，避免离线撞库）。
/// </summary>
public sealed record LobbyRoomInfo(
    string PublicRoomId,
    string RoomName,
    int PeerCount);

/// <summary>
/// 请求中转站返回公开房间大厅列表。
/// </summary>
public sealed record ListRoomsMessage(
    string T,
    int V,
    string? RelaySig = null)
{
    public static ListRoomsMessage Create(string? relaySig = null) =>
        new("list_rooms", ProtocolConstants.ProtocolVersion, relaySig);
}

/// <summary>
/// 中转站返回的公开房间列表响应。
/// </summary>
public sealed record RoomsListMessage(
    string T,
    List<LobbyRoomInfo> Rooms)
{
    public static RoomsListMessage Create(List<LobbyRoomInfo> rooms) =>
        new("rooms_list", rooms);
}

/// <summary>
/// 在线更新当前房间的显示名称与大厅可见性。
/// </summary>
public sealed record RoomMetaMessage(
    string T,
    string RoomName,
    bool RoomVisible)
{
    public static RoomMetaMessage Create(string roomName, bool roomVisible) =>
        new("room_meta", roomName, roomVisible);
}

/// <summary>
/// 中转站对在线更新房间元信息的校验结果（含房间名冲突错误码 ROOM_NAME_TAKEN）。
/// </summary>
public sealed record RoomMetaResultMessage(
    string T,
    bool Ok,
    string RoomName,
    bool RoomVisible,
    string? Code = null,
    string? Message = null)
{
    public static RoomMetaResultMessage Create(
        bool ok,
        string roomName,
        bool roomVisible,
        string? code = null,
        string? message = null) =>
        new("room_meta_res", ok, roomName, roomVisible, code, message);
}

/// <summary>
/// 新建房间前检查中转站内该房间名是否可用。
/// </summary>
public sealed record CheckRoomNameMessage(
    string T,
    string RoomName)
{
    public static CheckRoomNameMessage Create(string roomName) =>
        new("check_room_name", roomName);
}

/// <summary>
/// 中转站对房间名可用性的检查结果。
/// </summary>
public sealed record CheckRoomNameResultMessage(
    string T,
    bool Available,
    string? Message = null)
{
    public static CheckRoomNameResultMessage Create(bool available, string? message = null) =>
        new("check_room_name_res", available, message);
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

/// <summary>
/// 同步删除指定 eventId 的单条剪贴板历史记录（同房间在线设备同步移除并清理中转最新缓存）。
/// </summary>
public sealed record DeleteItemMessage(
    string T,
    string EventId,
    string SenderId,
    long Ts)
{
    public static DeleteItemMessage Create(string eventId, string senderId, long ts) =>
        new("delete_item", eventId, senderId, ts);
}

/// <summary>
/// 批量同步删除指定 eventId 列表的未置顶剪贴板历史记录（仅定向移除同房间在线设备共有的未置顶记录并清理匹配的中转最新缓存）。
/// </summary>
public sealed record DeleteItemsMessage(
    string T,
    List<string> EventIds,
    string SenderId,
    long Ts)
{
    public static DeleteItemsMessage Create(List<string> eventIds, string senderId, long ts) =>
        new("delete_items", eventIds, senderId, ts);
}

public sealed record PairRequestMessage(
    string T,
    int V,
    string DeviceId,
    string DeviceName,
    string Platform,
    string PubKey)
{
    public static PairRequestMessage Create(string deviceId, string deviceName, string platform, string pubKeyB64) =>
        new("pair_req", ProtocolConstants.ProtocolVersion, deviceId, deviceName, platform, pubKeyB64);
}

public sealed record PairVerifyMessage(
    string T,
    int V,
    string ServerDeviceId,
    string ServerDeviceName,
    string PubKey)
{
    public static PairVerifyMessage Create(string serverDeviceId, string serverDeviceName, string pubKeyB64) =>
        new("pair_verify", ProtocolConstants.ProtocolVersion, serverDeviceId, serverDeviceName, pubKeyB64);
}

public sealed record PairOkMessage(
    string T,
    int V,
    string Nonce,
    string EncryptedPayload)
{
    public static PairOkMessage Create(string nonceB64, string encryptedPayloadB64) =>
        new("pair_ok", ProtocolConstants.ProtocolVersion, nonceB64, encryptedPayloadB64);
}

public sealed record PairErrorMessage(
    string T,
    int V,
    string Code,
    string Message)
{
    public static PairErrorMessage Create(string code, string message) =>
        new("pair_err", ProtocolConstants.ProtocolVersion, code, message);
}

public sealed record PairSecretsPayload(
    string SyncKey,
    string RelayUrl,
    string RelayToken,
    string? RoomName = null,
    bool? RoomVisible = null);

public sealed record FileStreamMeta(
    string TransferId,
    string SenderId,
    string SenderName,
    long Ts,
    string FileName,
    string Mime,
    long TotalBytes,
    int ChunkSize,
    long TotalChunks,
    string? FileFingerprint = null);

public sealed record FileStreamFinal(
    string TransferId,
    long TotalBytes,
    long TotalChunks,
    string Sha256);

public sealed record FileOfferMessage(
    string T,
    string TransferId,
    string SenderId,
    long Ts,
    long TotalBytes,
    int ChunkSize,
    long TotalChunks,
    string BaseNonce,
    string EncryptedMeta,
    List<string>? ExcludeDeviceIds = null,
    List<string>? TargetDeviceIds = null)
{
    public static FileOfferMessage Create(
        string transferId,
        string senderId,
        long ts,
        long totalBytes,
        int chunkSize,
        long totalChunks,
        string baseNonce,
        string encryptedMeta,
        List<string>? excludeDeviceIds = null,
        List<string>? targetDeviceIds = null) =>
        new("file_offer", transferId, senderId, ts, totalBytes, chunkSize, totalChunks, baseNonce, encryptedMeta, excludeDeviceIds, targetDeviceIds);
}

public sealed record FileAckMessage(
    string T,
    string TransferId,
    string SenderId,
    string ReceiverId,
    long AckedChunk,
    bool Accepted = true,
    bool Completed = false,
    string? Reason = null,
    bool ResumeRequest = false)
{
    public static FileAckMessage Create(
        string transferId,
        string senderId,
        string receiverId,
        long ackedChunk,
        bool accepted = true,
        bool completed = false,
        string? reason = null,
        bool resumeRequest = false) =>
        new("file_ack", transferId, senderId, receiverId, ackedChunk, accepted, completed, reason, resumeRequest);
}

public sealed record FileDoneMessage(
    string T,
    string TransferId,
    string SenderId,
    long TotalBytes,
    long TotalChunks,
    string EncryptedFinal)
{
    public static FileDoneMessage Create(
        string transferId,
        string senderId,
        long totalBytes,
        long totalChunks,
        string encryptedFinal) =>
        new("file_done", transferId, senderId, totalBytes, totalChunks, encryptedFinal);
}

public sealed record FileCancelMessage(
    string T,
    string TransferId,
    string SenderId,
    string ActorId,
    string? TargetDeviceId = null,
    string? Reason = null,
    bool Pause = false)
{
    public static FileCancelMessage Create(
        string transferId,
        string senderId,
        string actorId,
        string? targetDeviceId = null,
        string? reason = null,
        bool pause = false) =>
        new("file_cancel", transferId, senderId, actorId, targetDeviceId, reason, pause);
}

/// <summary>
/// 端到端加密的 P2P 打洞信令外壳（由中转站仅在同房间内定向转发，不解密载荷）。
/// </summary>
public sealed record P2pSignalMessage(
    string T,
    string SessionId,
    string SenderId,
    string TargetDeviceId,
    long Seq,
    string Nonce,
    string EncryptedPayload)
{
    public static P2pSignalMessage Create(
        string sessionId,
        string senderId,
        string targetDeviceId,
        long seq,
        string nonceB64,
        string encryptedPayloadB64) =>
        new("p2p_signal", sessionId, senderId, targetDeviceId, seq, nonceB64, encryptedPayloadB64);
}

/// <summary>
/// P2P 信令加密明文载荷（SDP Offer/Answer、Trickle ICE 候选、拒绝或关闭通知）。
/// </summary>
public sealed record P2pSignalPayload(
    string Kind,
    string? Sdp = null,
    string? Candidate = null,
    string? Mid = null,
    string? Reason = null)
{
    public const string KindOffer = "offer";
    public const string KindAnswer = "answer";
    public const string KindCandidate = "candidate";
    public const string KindReject = "reject";
    public const string KindClose = "close";
}

public sealed record FileChunkHeader(
    string TransferId,
    string SenderId,
    long ChunkIndex,
    bool IsFinal);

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
