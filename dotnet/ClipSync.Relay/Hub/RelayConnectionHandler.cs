using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ClipSync.Protocol.Crypto;
using ClipSync.Protocol.Transport;
using ClipSync.Protocol.Wire;

namespace ClipSync.Relay.Hub;

public sealed class RelayConnectionHandler
{
    private readonly GroupRoomManager _rooms;
    private readonly RelayOptions _options;
    private readonly ILogger<RelayConnectionHandler> _logger;
    private readonly StunUdpHostedService? _stunService;

    public RelayConnectionHandler(
        GroupRoomManager rooms,
        RelayOptions options,
        ILogger<RelayConnectionHandler> logger,
        StunUdpHostedService? stunService = null)
    {
        _rooms = rooms;
        _options = options;
        _logger = logger;
        _stunService = stunService;
    }

    public async Task HandleAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsync("WebSocket upgrade required.").ConfigureAwait(false);
            return;
        }

        using var ws = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
        await using var conn = new WebSocketConnection(ws);
        var ct = context.RequestAborted;

        GroupRoom? joinedRoom = null;
        RelayPeerSession? session = null;

        try
        {
            var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            await conn.SendControlAsync(
                ChallengeMessage.Create(nonce, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), requireRelayAuth: _options.RequiresAccessToken),
                ct).ConfigureAwait(false);

            var authMsgRaw = await conn.ReceiveMessageAsync(_options.AuthTimeoutMs, ct).ConfigureAwait(false);
            if (authMsgRaw is null || authMsgRaw.Value.MessageType != WebSocketMessageType.Text)
                return;

            var authJson = authMsgRaw.Value.AsUtf8Text();
            var firstType = ControlMessageParser.PeekType(authJson);
            if (firstType == "list_rooms")
            {
                var listReq = ControlMessageParser.Deserialize<ListRoomsMessage>(authJson);
                if (_options.RequiresAccessToken)
                {
                    var expectedLobbySig = SyncCrypto.ComputeRelayAuthSignature(
                        _options.AccessToken!, nonce, "lobby", "lobby", "lobby");
                    if (!SyncCrypto.VerifyHexSignature(expectedLobbySig, listReq.RelaySig))
                    {
                        await SendAuthErrorAndCloseAsync(conn, "INVALID_RELAY_TOKEN", "Invalid relay access token.", ct).ConfigureAwait(false);
                        return;
                    }
                }

                var rooms = _options.EnableRoomLobby ? _rooms.ListPublicRooms() : [];
                await conn.SendControlAsync(RoomsListMessage.Create(rooms), ct).ConfigureAwait(false);
                await conn.TryCloseAsync(WebSocketCloseStatus.NormalClosure, "rooms_listed").ConfigureAwait(false);
                return;
            }

            if (firstType != "auth")
            {
                await SendAuthErrorAndCloseAsync(conn, "PROTOCOL_ERROR", "Expected auth frame.", ct).ConfigureAwait(false);
                return;
            }

            var auth = ControlMessageParser.Deserialize<AuthMessage>(authJson);
            if (!ValidateAuth(auth, nonce, out var errCode, out var errMessage))
            {
                await SendAuthErrorAndCloseAsync(conn, errCode, errMessage, ct).ConfigureAwait(false);
                return;
            }

            var clientIp = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var normalizedGroupId = auth.GroupId.ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(auth.ExpectedPublicRoomId))
            {
                if (_rooms.IsPasswordRateLimited(clientIp))
                {
                    await SendAuthErrorAndCloseAsync(conn, "RATE_LIMITED", "密码尝试过于频繁，请 1 分钟后再试", ct).ConfigureAwait(false);
                    return;
                }

                if (!_rooms.ValidateExpectedPublicRoom(auth.ExpectedPublicRoomId, normalizedGroupId, out var roomErrCode, out var roomErrMsg))
                {
                    if (roomErrCode == "ROOM_PASSWORD_INVALID")
                        _rooms.RecordPasswordFailure(clientIp);
                    await SendAuthErrorAndCloseAsync(conn, roomErrCode, roomErrMsg, ct).ConfigureAwait(false);
                    return;
                }
            }
            else if (!_rooms.TryRecordGroupAuthAttempt(clientIp, normalizedGroupId))
            {
                await SendAuthErrorAndCloseAsync(conn, "RATE_LIMITED", "房间连接尝试过于频繁，请 1 分钟后再试", ct).ConfigureAwait(false);
                return;
            }

            var normalizedRoomName = string.IsNullOrWhiteSpace(auth.RoomName)
                ? null
                : RoomNameGenerator.Normalize(auth.RoomName);
            session = new RelayPeerSession(
                normalizedGroupId,
                auth.DeviceId.Trim(),
                string.IsNullOrWhiteSpace(auth.DeviceName) ? auth.DeviceId : auth.DeviceName.Trim(),
                auth.Platform.Trim().ToLowerInvariant(),
                conn,
                normalizedRoomName,
                auth.RoomVisible,
                auth.Capabilities);

            GroupRoom room;
            List<PeerInfo> otherPeers;
            LatestItemMeta? latestMeta;
            try
            {
                (room, otherPeers, latestMeta) = await _rooms.JoinAsync(session, ct).ConfigureAwait(false);
            }
            catch (RelayCapacityExceededException capEx)
            {
                await SendAuthErrorAndCloseAsync(conn, "SERVER_BUSY", capEx.Message, ct).ConfigureAwait(false);
                return;
            }
            joinedRoom = room;

            await conn.SendControlAsync(
                AuthOkMessage.Create(
                    session.SessionId,
                    otherPeers,
                    latestMeta,
                    publicRoomId: room.PublicRoomId,
                    roomName: string.IsNullOrWhiteSpace(room.RoomName) ? null : room.RoomName,
                    roomVisible: room.VisibleInLobby,
                    stunPort: _stunService?.ActivePort),
                ct).ConfigureAwait(false);

            _logger.LogInformation("Peer connected: device={Device} platform={Platform} group={Group} peers={Count}",
                session.DeviceId, session.Platform, session.GroupId[..8], otherPeers.Count + 1);

            while (conn.IsOpen && !ct.IsCancellationRequested)
            {
                var incoming = await conn.ReceiveMessageAsync(_options.ReadIdleTimeoutMs, ct).ConfigureAwait(false);
                if (incoming is null)
                    break;

                if (incoming.Value.MessageType == WebSocketMessageType.Text)
                {
                    await HandleControlFrameAsync(room, session, incoming.Value.AsUtf8Text(), ct).ConfigureAwait(false);
                }
                else if (incoming.Value.MessageType == WebSocketMessageType.Binary)
                {
                    var payload = incoming.Value.Payload;
                    if (payload.Length > 0 && payload[0] == ProtocolConstants.BinaryFrameTypeFileChunk)
                    {
                        var decodedFile = FileStreamCodec.DecodeChunkFrame(payload);
                        if (!string.Equals(decodedFile.Header.SenderId, session.DeviceId, StringComparison.Ordinal))
                        {
                            _logger.LogWarning("Rejected spoofed file chunk senderId {Claimed} from {Actual}",
                                decodedFile.Header.SenderId, session.DeviceId);
                            continue;
                        }

                        await _rooms.HandleIncomingFileChunkAsync(room, session, payload, decodedFile.Header, ct).ConfigureAwait(false);
                        continue;
                    }

                    var decoded = BinaryChunkCodec.DecodeFrame(payload);
                    if (!string.Equals(decoded.Header.SenderId, session.DeviceId, StringComparison.Ordinal))
                    {
                        _logger.LogWarning("Rejected spoofed senderId {Claimed} from {Actual}", decoded.Header.SenderId, session.DeviceId);
                        continue;
                    }

                    await _rooms.HandleIncomingChunkAsync(room, session, payload, decoded, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Read idle timeout or client shutdown.
            if (session is not null)
                _logger.LogInformation("Peer timed out or cancelled: device={Device}", session.DeviceId);
        }
        catch (Exception ex) when (ex is WebSocketException or InvalidDataException or JsonException or FormatException or ArgumentException)
        {
            if (joinedRoom is null && conn.IsOpen && ex is not WebSocketException)
            {
                await SendAuthErrorAndCloseAsync(conn, "PROTOCOL_ERROR", "Malformed protocol message.", CancellationToken.None).ConfigureAwait(false);
            }
            if (session is not null)
                _logger.LogInformation("Peer disconnected ({Reason}): device={Device}", ex.Message, session.DeviceId);
            else
                _logger.LogDebug("Rejected malformed client frame before auth: {Reason}", ex.Message);
        }
        finally
        {
            if (joinedRoom is not null && session is not null)
            {
                await _rooms.LeaveAsync(joinedRoom, session).ConfigureAwait(false);
                _logger.LogInformation("Peer left: device={Device} group={Group}", session.DeviceId, session.GroupId[..8]);
            }
        }
    }

    private async Task HandleControlFrameAsync(GroupRoom room, RelayPeerSession session, string json, CancellationToken ct)
    {
        var type = ControlMessageParser.PeekType(json);
        switch (type)
        {
            case "ping":
            {
                var ping = ControlMessageParser.Deserialize<PingMessage>(json);
                await session.Connection.SendControlAsync(
                    PongMessage.Create(ping.Seq, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
                    ct).ConfigureAwait(false);
                break;
            }
            case "ack":
            {
                var ack = ControlMessageParser.Deserialize<AckMessage>(json);
                await _rooms.ForwardAckAsync(room, session, ack, ct).ConfigureAwait(false);
                break;
            }
            case "pull_latest":
            {
                var pull = ControlMessageParser.Deserialize<PullLatestMessage>(json);
                await _rooms.HandlePullLatestAsync(room, session, pull.EventId, ct).ConfigureAwait(false);
                break;
            }
            case "delete_item":
            {
                var del = ControlMessageParser.Deserialize<DeleteItemMessage>(json);
                if (!string.Equals(del.SenderId, session.DeviceId, StringComparison.Ordinal))
                {
                    _logger.LogWarning("Rejected spoofed delete_item senderId {Claimed} from {Actual}", del.SenderId, session.DeviceId);
                    break;
                }
                if (!string.IsNullOrWhiteSpace(del.EventId))
                    await _rooms.HandleDeleteItemAsync(room, session, del, ct).ConfigureAwait(false);
                break;
            }
            case "delete_items":
            {
                var batch = ControlMessageParser.Deserialize<DeleteItemsMessage>(json);
                if (!string.Equals(batch.SenderId, session.DeviceId, StringComparison.Ordinal))
                {
                    _logger.LogWarning("Rejected spoofed delete_items senderId {Claimed} from {Actual}", batch.SenderId, session.DeviceId);
                    break;
                }
                if (batch.EventIds is { Count: > 0 })
                {
                    var sanitizedIds = batch.EventIds
                        .Where(id => !string.IsNullOrWhiteSpace(id))
                        .Select(id => id.Trim())
                        .Distinct(StringComparer.Ordinal)
                        .Take(ProtocolConstants.MaxDeleteItemsBatchSize)
                        .ToList();
                    if (sanitizedIds.Count > 0)
                    {
                        var sanitized = DeleteItemsMessage.Create(sanitizedIds, session.DeviceId, batch.Ts);
                        await _rooms.HandleDeleteItemsAsync(room, session, sanitized, ct).ConfigureAwait(false);
                    }
                }
                break;
            }
            case "list_rooms":
            {
                var rooms = _options.EnableRoomLobby ? _rooms.ListPublicRooms() : [];
                await session.Connection.SendControlAsync(RoomsListMessage.Create(rooms), ct).ConfigureAwait(false);
                break;
            }
            case "room_meta":
            {
                var meta = ControlMessageParser.Deserialize<RoomMetaMessage>(json);
                var res = await _rooms.TryUpdateRoomMetaAsync(room, session, meta.RoomName, meta.RoomVisible, ct).ConfigureAwait(false);
                await session.Connection.SendControlAsync(res, ct).ConfigureAwait(false);
                break;
            }
            case "check_room_name":
            {
                var req = ControlMessageParser.Deserialize<CheckRoomNameMessage>(json);
                var (available, message) = _rooms.CheckRoomNameAvailable(req.RoomName);
                await session.Connection.SendControlAsync(
                    CheckRoomNameResultMessage.Create(available, message),
                    ct).ConfigureAwait(false);
                break;
            }
            case "file_offer":
            {
                var offer = ControlMessageParser.Deserialize<FileOfferMessage>(json);
                FileStreamCodec.ValidateOffer(offer);
                if (!string.Equals(offer.SenderId, session.DeviceId, StringComparison.Ordinal))
                {
                    _logger.LogWarning("Rejected spoofed file_offer senderId {Claimed} from {Actual}", offer.SenderId, session.DeviceId);
                    break;
                }
                await _rooms.HandleFileOfferAsync(room, session, json, offer, ct).ConfigureAwait(false);
                break;
            }
            case "file_ack":
            {
                var fileAck = ControlMessageParser.Deserialize<FileAckMessage>(json);
                if (!string.Equals(fileAck.ReceiverId, session.DeviceId, StringComparison.Ordinal))
                {
                    _logger.LogWarning("Rejected spoofed file_ack receiverId {Claimed} from {Actual}", fileAck.ReceiverId, session.DeviceId);
                    break;
                }
                await _rooms.HandleFileAckAsync(room, session, json, fileAck, ct).ConfigureAwait(false);
                break;
            }
            case "file_done":
            {
                var done = ControlMessageParser.Deserialize<FileDoneMessage>(json);
                if (!string.Equals(done.SenderId, session.DeviceId, StringComparison.Ordinal))
                {
                    _logger.LogWarning("Rejected spoofed file_done senderId {Claimed} from {Actual}", done.SenderId, session.DeviceId);
                    break;
                }
                await _rooms.HandleFileDoneAsync(room, session, json, done, ct).ConfigureAwait(false);
                break;
            }
            case "file_cancel":
            {
                var cancel = ControlMessageParser.Deserialize<FileCancelMessage>(json);
                if (!string.Equals(cancel.ActorId, session.DeviceId, StringComparison.Ordinal))
                {
                    _logger.LogWarning("Rejected spoofed file_cancel actorId {Claimed} from {Actual}", cancel.ActorId, session.DeviceId);
                    break;
                }
                await _rooms.HandleFileCancelAsync(room, session, json, cancel, ct).ConfigureAwait(false);
                break;
            }
            case "p2p_signal":
            {
                if (Encoding.UTF8.GetByteCount(json) > ProtocolConstants.MaxP2pSignalBytes)
                {
                    _logger.LogWarning("Rejected oversized p2p_signal frame from {Device}", session.DeviceId);
                    break;
                }
                var signal = ControlMessageParser.Deserialize<P2pSignalMessage>(json);
                if (!string.Equals(signal.SenderId, session.DeviceId, StringComparison.Ordinal))
                {
                    _logger.LogWarning("Rejected spoofed p2p_signal senderId {Claimed} from {Actual}", signal.SenderId, session.DeviceId);
                    break;
                }
                if (string.IsNullOrWhiteSpace(signal.SessionId) ||
                    string.IsNullOrWhiteSpace(signal.TargetDeviceId) ||
                    string.IsNullOrWhiteSpace(signal.Nonce) ||
                    string.IsNullOrWhiteSpace(signal.EncryptedPayload) ||
                    signal.Seq < 0)
                {
                    _logger.LogWarning("Rejected malformed p2p_signal from {Device}", session.DeviceId);
                    break;
                }
                await _rooms.HandleP2pSignalAsync(room, session, json, signal, ct).ConfigureAwait(false);
                break;
            }
        }
    }

    private bool ValidateAuth(AuthMessage auth, string nonce, out string errCode, out string errMsg)
    {
        errCode = string.Empty;
        errMsg = string.Empty;

        if (auth.V != ProtocolConstants.ProtocolVersion)
        {
            errCode = "UNSUPPORTED_VERSION";
            errMsg = $"Protocol version {auth.V} is not supported.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(auth.GroupId) || auth.GroupId.Length != 32 || !IsHex(auth.GroupId))
        {
            errCode = "INVALID_GROUP";
            errMsg = "GroupId must be a 32-character hex string.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(auth.DeviceId) || auth.DeviceId.Length > 64)
        {
            errCode = "INVALID_DEVICE";
            errMsg = "Invalid deviceId.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(auth.Platform) || auth.Platform.Length > 32)
        {
            errCode = "INVALID_PLATFORM";
            errMsg = "Invalid platform.";
            return false;
        }

        var allowed = _options.GetAllowedGroupSet();
        if (allowed.Count > 0 && !allowed.Contains(auth.GroupId))
        {
            errCode = "GROUP_NOT_ALLOWED";
            errMsg = "Group is not in relay allowlist.";
            return false;
        }

        if (_options.RequiresAccessToken)
        {
            var expected = SyncCrypto.ComputeRelayAuthSignature(
                _options.AccessToken!,
                nonce,
                auth.GroupId.ToLowerInvariant(),
                auth.DeviceId.Trim(),
                auth.Platform.Trim().ToLowerInvariant());

            if (!SyncCrypto.VerifyHexSignature(expected, auth.RelaySig))
            {
                errCode = "INVALID_RELAY_TOKEN";
                errMsg = "Invalid relay access token.";
                return false;
            }
        }

        return true;
    }

    private static bool IsHex(string value)
    {
        foreach (var ch in value)
        {
            if (!Uri.IsHexDigit(ch)) return false;
        }
        return true;
    }

    private static async Task SendAuthErrorAndCloseAsync(WebSocketConnection conn, string code, string message, CancellationToken ct)
    {
        try
        {
            await conn.SendControlAsync(AuthErrorMessage.Create(code, message), ct).ConfigureAwait(false);
            await conn.TryCloseAsync(WebSocketCloseStatus.PolicyViolation, code).ConfigureAwait(false);
        }
        catch
        {
            // Ignore write errors during rejection.
        }
    }
}
