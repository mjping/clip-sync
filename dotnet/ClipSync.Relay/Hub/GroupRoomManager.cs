using System.Collections.Concurrent;
using System.Security.Cryptography;
using ClipSync.Protocol.Transport;
using ClipSync.Protocol.Wire;

namespace ClipSync.Relay.Hub;

/// <summary>
/// 单次文件流式传输的定向路由缓存（允许的目标集合与排除集合）。
/// </summary>
public sealed record FileTransferRoute(
    HashSet<string>? Targets,
    HashSet<string>? Excludes);

public sealed class RelayPeerSession : IAsyncDisposable
{
    public string SessionId { get; } = Guid.NewGuid().ToString("N")[..12];
    public string GroupId { get; }
    public string DeviceId { get; }
    public string DeviceName { get; }
    public string Platform { get; }
    public string? RoomName { get; set; }
    public bool? RoomVisible { get; set; }
    public WebSocketConnection Connection { get; }
    public ChunkReassembler Reassembler { get; } = new();
    public ConcurrentDictionary<string, HashSet<string>> EventExcludes { get; } = new(StringComparer.Ordinal);
    public ConcurrentDictionary<string, FileTransferRoute> FileRoutes { get; } = new(StringComparer.Ordinal);

    public RelayPeerSession(
        string groupId,
        string deviceId,
        string deviceName,
        string platform,
        WebSocketConnection connection,
        string? roomName = null,
        bool? roomVisible = null)
    {
        GroupId = groupId;
        DeviceId = deviceId;
        DeviceName = deviceName;
        Platform = platform;
        Connection = connection;
        RoomName = roomName;
        RoomVisible = roomVisible;
    }

    public PeerInfo ToPeerInfo() => new(DeviceId, DeviceName, Platform);

    public ValueTask DisposeAsync() => Connection.DisposeAsync();
}

public sealed record CachedLatestEntry(EncryptedBlobEnvelope Envelope, DateTimeOffset StoredAtUtc)
{
    public int SizeBytes => Envelope.CiphertextAndTag.Length;
}

public sealed class GroupRoom
{
    public string GroupId { get; }
    public string PublicRoomId { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();
    public string RoomName { get; set; } = string.Empty;
    public bool VisibleInLobby { get; set; }
    public Lock Gate { get; } = new();
    public Dictionary<string, RelayPeerSession> Peers { get; } = new(StringComparer.Ordinal);
    public CachedLatestEntry? Latest { get; set; }
    public DateTimeOffset LastActivityUtc { get; set; } = DateTimeOffset.UtcNow;

    public GroupRoom(string groupId)
    {
        GroupId = groupId;
    }
}

public sealed class GroupRoomManager
{
    private readonly Lock _globalGate = new();
    private readonly Dictionary<string, GroupRoom> _rooms = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, GroupRoom> _roomsByPublicId = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Queue<DateTimeOffset>> _passwordFailuresByIp = new(StringComparer.OrdinalIgnoreCase);
    private readonly RelayOptions _options;
    private readonly ILogger<GroupRoomManager> _logger;
    private long _totalCachedBytes;

    public GroupRoomManager(RelayOptions options, ILogger<GroupRoomManager> logger)
    {
        _options = options;
        _logger = logger;
    }

    public (int ActiveGroups, int ActivePeers, long CachedBytes) GetStats()
    {
        lock (_globalGate)
        {
            var peerCount = 0;
            foreach (var room in _rooms.Values)
            {
                lock (room.Gate)
                {
                    peerCount += room.Peers.Count;
                }
            }
            return (_rooms.Count, peerCount, _totalCachedBytes);
        }
    }

    /// <summary>
    /// 返回所有当前在线且开启了大厅可见性的房间摘要（绝不包含 GroupId）。
    /// </summary>
    public List<LobbyRoomInfo> ListPublicRooms()
    {
        List<GroupRoom> snapshot;
        lock (_globalGate)
        {
            snapshot = _rooms.Values.ToList();
        }

        var result = new List<LobbyRoomInfo>();
        foreach (var room in snapshot)
        {
            lock (room.Gate)
            {
                if (room.Peers.Count <= 0 || !room.VisibleInLobby)
                    continue;

                var displayName = string.IsNullOrWhiteSpace(room.RoomName) ? "未命名房间" : room.RoomName;
                result.Add(new LobbyRoomInfo(room.PublicRoomId, displayName, room.Peers.Count));
            }
        }

        return result
            .OrderByDescending(r => r.PeerCount)
            .ThenBy(r => r.RoomName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// 校验客户端在房间大厅中输入的密码是否匹配目标公开房间（不暴露 GroupId，且不会误建幽灵房间）。
    /// </summary>
    public bool ValidateExpectedPublicRoom(
        string expectedPublicRoomId,
        string candidateGroupId,
        out string errCode,
        out string errMsg)
    {
        errCode = string.Empty;
        errMsg = string.Empty;

        GroupRoom? target;
        lock (_globalGate)
        {
            _roomsByPublicId.TryGetValue(expectedPublicRoomId.Trim(), out target);
        }

        if (target is null)
        {
            errCode = "ROOM_NOT_FOUND";
            errMsg = "该房间已关闭或无人在线";
            return false;
        }

        lock (target.Gate)
        {
            if (target.Peers.Count <= 0)
            {
                errCode = "ROOM_NOT_FOUND";
                errMsg = "该房间已关闭或无人在线";
                return false;
            }

            if (!string.Equals(target.GroupId, candidateGroupId, StringComparison.OrdinalIgnoreCase))
            {
                errCode = "ROOM_PASSWORD_INVALID";
                errMsg = "房间密码错误";
                return false;
            }
        }

        return true;
    }

    public bool IsPasswordRateLimited(string clientIp)
    {
        var max = Math.Max(1, _options.MaxRoomPasswordFailuresPerMinute);
        if (!_passwordFailuresByIp.TryGetValue(clientIp, out var queue))
            return false;

        var cutoff = DateTimeOffset.UtcNow.AddSeconds(-60);
        lock (queue)
        {
            while (queue.Count > 0 && queue.Peek() < cutoff)
                queue.Dequeue();
            return queue.Count >= max;
        }
    }

    public void RecordPasswordFailure(string clientIp)
    {
        var queue = _passwordFailuresByIp.GetOrAdd(clientIp, _ => new Queue<DateTimeOffset>());
        var now = DateTimeOffset.UtcNow;
        var cutoff = now.AddSeconds(-60);
        lock (queue)
        {
            while (queue.Count > 0 && queue.Peek() < cutoff)
                queue.Dequeue();
            queue.Enqueue(now);
        }
    }

    public (bool Available, string? Message) CheckRoomNameAvailable(string rawRoomName, string? excludeGroupId = null)
    {
        var normalized = RoomNameGenerator.Normalize(rawRoomName, string.Empty);
        if (string.IsNullOrWhiteSpace(normalized))
            return (false, "房间名不能为空");

        lock (_globalGate)
        {
            if (IsRoomNameTakenLocked(normalized, excludeGroupId))
                return (false, $"房间名「{normalized}」已被其他房间占用，请换一个名称");
        }
        return (true, null);
    }

    public async Task<RoomMetaResultMessage> TryUpdateRoomMetaAsync(
        GroupRoom room,
        RelayPeerSession session,
        string? roomName,
        bool visibleInLobby,
        CancellationToken ct)
    {
        List<RelayPeerSession> otherPeers = [];
        string effectiveName;

        lock (_globalGate)
        {
            lock (room.Gate)
            {
                var requested = string.IsNullOrWhiteSpace(roomName)
                    ? room.RoomName
                    : RoomNameGenerator.Normalize(roomName, room.RoomName);

                if (!string.IsNullOrWhiteSpace(requested) &&
                    IsRoomNameTakenLocked(requested, excludeGroupId: room.GroupId))
                {
                    return RoomMetaResultMessage.Create(
                        ok: false,
                        roomName: room.RoomName,
                        roomVisible: room.VisibleInLobby,
                        code: "ROOM_NAME_TAKEN",
                        message: $"房间名「{requested}」已被其他房间占用，请换一个名称");
                }

                room.LastActivityUtc = DateTimeOffset.UtcNow;
                if (!string.IsNullOrWhiteSpace(requested))
                {
                    session.RoomName = requested;
                    room.RoomName = requested;
                }
                session.RoomVisible = visibleInLobby;
                room.VisibleInLobby = visibleInLobby;
                effectiveName = room.RoomName;

                otherPeers = room.Peers.Values
                    .Where(p => !string.Equals(p.DeviceId, session.DeviceId, StringComparison.Ordinal))
                    .ToList();
            }
        }

        // Notify other online devices in the same room so their room name / visibility stays in sync.
        if (!string.IsNullOrWhiteSpace(effectiveName) && otherPeers.Count > 0)
        {
            var syncMsg = RoomMetaMessage.Create(effectiveName, visibleInLobby);
            foreach (var peer in otherPeers)
            {
                try
                {
                    if (peer.Connection.IsOpen)
                        await peer.Connection.SendControlAsync(syncMsg, ct).ConfigureAwait(false);
                }
                catch
                {
                    // Handled by peer receive loop.
                }
            }
        }

        return RoomMetaResultMessage.Create(ok: true, roomName: effectiveName, roomVisible: visibleInLobby);
    }

    private bool IsRoomNameTakenLocked(string normalizedName, string? excludeGroupId)
    {
        foreach (var candidate in _rooms.Values)
        {
            if (excludeGroupId is not null &&
                string.Equals(candidate.GroupId, excludeGroupId, StringComparison.OrdinalIgnoreCase))
                continue;

            lock (candidate.Gate)
            {
                if (candidate.Peers.Count <= 0)
                    continue;
                if (!string.IsNullOrWhiteSpace(candidate.RoomName) &&
                    string.Equals(candidate.RoomName.Trim(), normalizedName, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return false;
    }

    private string ResolveUniqueRoomNameLocked(string preferredName, string ownGroupId)
    {
        var baseName = RoomNameGenerator.Normalize(preferredName);
        if (!IsRoomNameTakenLocked(baseName, ownGroupId))
            return baseName;

        for (var idx = 2; idx <= 999; idx++)
        {
            var suffix = $"-{idx}";
            var maxBaseLen = Math.Max(1, RoomNameGenerator.MaxLength - suffix.Length);
            var trimmedBase = baseName.Length > maxBaseLen ? baseName[..maxBaseLen] : baseName;
            var candidate = trimmedBase + suffix;
            if (!IsRoomNameTakenLocked(candidate, ownGroupId))
                return candidate;
        }

        return RoomNameGenerator.Normalize($"{baseName[..Math.Min(baseName.Length, 16)]}-{RandomNumberGenerator.GetInt32(1000, 9999)}");
    }

    public async Task<(GroupRoom Room, List<PeerInfo> OtherPeers, LatestItemMeta? LatestMeta)> JoinAsync(
        RelayPeerSession session,
        CancellationToken ct)
    {
        GroupRoom room;
        RelayPeerSession? replaced = null;
        List<(GroupRoom OldRoom, RelayPeerSession OldSession)> evictedFromOtherRooms = [];
        List<PeerInfo> otherPeers;
        LatestItemMeta? latestMeta;

        lock (_globalGate)
        {
            // Immediately evict any lingering session of the same device in other rooms
            // so switching rooms never leaves a ghost 1-peer room in the lobby.
            foreach (var candidate in _rooms.Values)
            {
                if (string.Equals(candidate.GroupId, session.GroupId, StringComparison.OrdinalIgnoreCase))
                    continue;

                lock (candidate.Gate)
                {
                    if (candidate.Peers.TryGetValue(session.DeviceId, out var lingering))
                    {
                        candidate.Peers.Remove(session.DeviceId);
                        candidate.LastActivityUtc = DateTimeOffset.UtcNow;
                        evictedFromOtherRooms.Add((candidate, lingering));
                    }
                }
            }

            if (!_rooms.TryGetValue(session.GroupId, out room!))
            {
                if (_rooms.Count >= _options.MaxGroups)
                    EvictIdleRoomLocked();

                room = new GroupRoom(session.GroupId);
                _rooms[session.GroupId] = room;
                _roomsByPublicId[room.PublicRoomId] = room;
            }

            lock (room.Gate)
            {
                room.LastActivityUtc = DateTimeOffset.UtcNow;
                var hadOtherActivePeers = room.Peers.Values.Any(p => !string.Equals(p.DeviceId, session.DeviceId, StringComparison.Ordinal));

                if (!hadOtherActivePeers)
                {
                    var desired = !string.IsNullOrWhiteSpace(session.RoomName)
                        ? session.RoomName!
                        : room.RoomName;
                    if (!string.IsNullOrWhiteSpace(desired))
                    {
                        var uniqueName = ResolveUniqueRoomNameLocked(desired, room.GroupId);
                        room.RoomName = uniqueName;
                        session.RoomName = uniqueName;
                    }
                    if (session.RoomVisible.HasValue)
                        room.VisibleInLobby = session.RoomVisible.Value;
                }
                else
                {
                    // Same room already has active peers: adopt its authoritative name if set,
                    // otherwise assign a unique name from the incoming peer.
                    if (string.IsNullOrWhiteSpace(room.RoomName) && !string.IsNullOrWhiteSpace(session.RoomName))
                    {
                        var uniqueName = ResolveUniqueRoomNameLocked(session.RoomName!, room.GroupId);
                        room.RoomName = uniqueName;
                    }
                    session.RoomName = room.RoomName;
                    if (session.RoomVisible.HasValue && !room.VisibleInLobby)
                        room.VisibleInLobby = session.RoomVisible.Value;
                }

                if (room.Peers.TryGetValue(session.DeviceId, out var existing))
                    replaced = existing;

                room.Peers[session.DeviceId] = session;
                otherPeers = room.Peers.Values
                    .Where(p => !string.Equals(p.DeviceId, session.DeviceId, StringComparison.Ordinal))
                    .Select(p => p.ToPeerInfo())
                    .ToList();

                latestMeta = GetValidLatestLocked(room)?.Envelope.ToLatestMeta();
            }
        }

        foreach (var (oldRoom, oldSession) in evictedFromOtherRooms)
        {
            _logger.LogInformation("Evicting stale session {OldSession} for device {DeviceId} from previous group {OldGroup} after switching to {NewGroup}",
                oldSession.SessionId, session.DeviceId, oldRoom.GroupId[..8], session.GroupId[..8]);
            await oldSession.Connection.TryCloseAsync(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "switched_room").ConfigureAwait(false);
            await BroadcastPeersAsync(oldRoom, excludeDeviceId: null, CancellationToken.None).ConfigureAwait(false);
        }

        if (replaced is not null)
        {
            _logger.LogInformation("Replacing stale session {OldSession} for device {DeviceId} in group {GroupId}",
                replaced.SessionId, session.DeviceId, session.GroupId[..8]);
            await replaced.Connection.TryCloseAsync(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "replaced_by_new_session").ConfigureAwait(false);
        }

        await BroadcastPeersAsync(room, excludeDeviceId: session.DeviceId, ct).ConfigureAwait(false);
        return (room, otherPeers, latestMeta);
    }

    public async Task LeaveAsync(GroupRoom room, RelayPeerSession session)
    {
        var removed = false;
        lock (room.Gate)
        {
            if (room.Peers.TryGetValue(session.DeviceId, out var current) && ReferenceEquals(current, session))
            {
                room.Peers.Remove(session.DeviceId);
                room.LastActivityUtc = DateTimeOffset.UtcNow;
                removed = true;
            }
        }

        if (removed)
        {
            session.EventExcludes.Clear();
            session.FileRoutes.Clear();
            await BroadcastPeersAsync(room, excludeDeviceId: null, CancellationToken.None).ConfigureAwait(false);
        }
    }

    public async Task HandleFileOfferAsync(
        GroupRoom room,
        RelayPeerSession sender,
        string rawJson,
        FileOfferMessage offer,
        CancellationToken ct)
    {
        var targetSet = offer.TargetDeviceIds is { Count: > 0 }
            ? new HashSet<string>(offer.TargetDeviceIds, StringComparer.Ordinal)
            : null;
        var excludeSet = offer.ExcludeDeviceIds is { Count: > 0 }
            ? new HashSet<string>(offer.ExcludeDeviceIds, StringComparer.Ordinal)
            : null;

        if (targetSet is not null || excludeSet is not null)
            sender.FileRoutes[offer.TransferId] = new FileTransferRoute(targetSet, excludeSet);
        else
            sender.FileRoutes.TryRemove(offer.TransferId, out _);

        sender.FileRoutes.TryGetValue(offer.TransferId, out var route);
        var targets = GetFileForwardTargets(room, sender.DeviceId, route);

        foreach (var target in targets)
        {
            try
            {
                if (target.Connection.IsOpen)
                    await target.Connection.SendTextAsync(rawJson, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed forwarding file_offer {TransferId} to {Target}", offer.TransferId, target.DeviceId);
            }
        }
    }

    public async Task HandleIncomingFileChunkAsync(
        GroupRoom room,
        RelayPeerSession sender,
        byte[] rawFrame,
        FileChunkHeader header,
        CancellationToken ct)
    {
        sender.FileRoutes.TryGetValue(header.TransferId, out var route);
        var targets = GetFileForwardTargets(room, sender.DeviceId, route);

        foreach (var target in targets)
        {
            try
            {
                if (target.Connection.IsOpen)
                    await target.Connection.SendBinaryAsync(rawFrame, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed forwarding file chunk {TransferId}#{Idx} to {Target}",
                    header.TransferId, header.ChunkIndex, target.DeviceId);
            }
        }
    }

    public async Task HandleFileDoneAsync(
        GroupRoom room,
        RelayPeerSession sender,
        string rawJson,
        FileDoneMessage done,
        CancellationToken ct)
    {
        sender.FileRoutes.TryRemove(done.TransferId, out var route);
        var targets = GetFileForwardTargets(room, sender.DeviceId, route);

        foreach (var target in targets)
        {
            try
            {
                if (target.Connection.IsOpen)
                    await target.Connection.SendTextAsync(rawJson, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed forwarding file_done {TransferId} to {Target}", done.TransferId, target.DeviceId);
            }
        }
    }

    public async Task HandleFileAckAsync(
        GroupRoom room,
        RelayPeerSession from,
        string rawJson,
        FileAckMessage ack,
        CancellationToken ct)
    {
        RelayPeerSession? senderPeer = null;
        lock (room.Gate)
        {
            room.LastActivityUtc = DateTimeOffset.UtcNow;
            if (!string.Equals(ack.SenderId, from.DeviceId, StringComparison.Ordinal))
                room.Peers.TryGetValue(ack.SenderId, out senderPeer);
        }

        if (senderPeer is null || !senderPeer.Connection.IsOpen)
            return;

        try
        {
            await senderPeer.Connection.SendTextAsync(rawJson, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed forwarding file_ack {TransferId} to {Sender}", ack.TransferId, ack.SenderId);
        }
    }

    public async Task HandleFileCancelAsync(
        GroupRoom room,
        RelayPeerSession from,
        string rawJson,
        FileCancelMessage cancel,
        CancellationToken ct)
    {
        from.FileRoutes.TryRemove(cancel.TransferId, out var route);

        List<RelayPeerSession> targets;
        if (!string.IsNullOrWhiteSpace(cancel.TargetDeviceId))
        {
            targets = [];
            lock (room.Gate)
            {
                room.LastActivityUtc = DateTimeOffset.UtcNow;
                if (!string.Equals(cancel.TargetDeviceId, from.DeviceId, StringComparison.Ordinal) &&
                    room.Peers.TryGetValue(cancel.TargetDeviceId, out var directTarget))
                {
                    targets.Add(directTarget);
                }
            }
        }
        else
        {
            targets = GetFileForwardTargets(room, from.DeviceId, route);
        }

        foreach (var target in targets)
        {
            try
            {
                if (target.Connection.IsOpen)
                    await target.Connection.SendTextAsync(rawJson, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed forwarding file_cancel {TransferId} to {Target}", cancel.TransferId, target.DeviceId);
            }
        }
    }

    private static List<RelayPeerSession> GetFileForwardTargets(
        GroupRoom room,
        string senderDeviceId,
        FileTransferRoute? route)
    {
        lock (room.Gate)
        {
            room.LastActivityUtc = DateTimeOffset.UtcNow;
            return room.Peers.Values
                .Where(p => !string.Equals(p.DeviceId, senderDeviceId, StringComparison.Ordinal) &&
                            (route?.Targets is not { Count: > 0 } || route.Targets.Contains(p.DeviceId)) &&
                            (route?.Excludes is not { Count: > 0 } || !route.Excludes.Contains(p.DeviceId)))
                .ToList();
        }
    }

    public async Task HandleIncomingChunkAsync(
        GroupRoom room,
        RelayPeerSession sender,
        byte[] rawFrame,
        DecodedChunkFrame decoded,
        CancellationToken ct)
    {
        var header = decoded.Header;
        if (header.ChunkIndex == 0)
        {
            if (header.ExcludeDeviceIds is { Count: > 0 })
                sender.EventExcludes[header.EventId] = new HashSet<string>(header.ExcludeDeviceIds, StringComparer.Ordinal);
            else
                sender.EventExcludes.TryRemove(header.EventId, out _);
        }

        sender.EventExcludes.TryGetValue(header.EventId, out var excludes);

        List<RelayPeerSession> targets;
        lock (room.Gate)
        {
            room.LastActivityUtc = DateTimeOffset.UtcNow;
            targets = room.Peers.Values
                .Where(p => !string.Equals(p.DeviceId, sender.DeviceId, StringComparison.Ordinal) &&
                            (excludes is null || !excludes.Contains(p.DeviceId)))
                .ToList();
        }

        foreach (var target in targets)
        {
            try
            {
                if (target.Connection.IsOpen)
                    await target.Connection.SendBinaryAsync(rawFrame, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed forwarding chunk {EventId}#{Idx} to {Target}",
                    header.EventId, header.ChunkIndex, target.DeviceId);
            }
        }

        // Files are streamed directly through to online peers without buffering or overwriting the latest clipboard cache.
        if (string.Equals(header.Kind, ProtocolConstants.KindFile, StringComparison.Ordinal))
        {
            if (header.ChunkIndex == header.TotalChunks - 1)
                sender.EventExcludes.TryRemove(header.EventId, out _);
            return;
        }

        var reassembled = sender.Reassembler.AddChunk(decoded);
        if (reassembled is not null)
        {
            sender.EventExcludes.TryRemove(header.EventId, out _);
            if (!header.IsBackfill)
                StoreLatest(room, reassembled.Envelope);
        }
    }

    public async Task ForwardAckAsync(GroupRoom room, RelayPeerSession from, AckMessage ack, CancellationToken ct)
    {
        List<RelayPeerSession> targets;
        lock (room.Gate)
        {
            targets = room.Peers.Values
                .Where(p => !string.Equals(p.DeviceId, from.DeviceId, StringComparison.Ordinal))
                .ToList();
        }

        foreach (var target in targets)
        {
            try
            {
                if (target.Connection.IsOpen)
                    await target.Connection.SendControlAsync(ack, ct).ConfigureAwait(false);
            }
            catch
            {
                // Target disconnect will be handled by its own receive loop.
            }
        }
    }

    public async Task HandlePullLatestAsync(GroupRoom room, RelayPeerSession requester, string requestedEventId, CancellationToken ct)
    {
        EncryptedBlobEnvelope? envelope;
        lock (room.Gate)
        {
            var latest = GetValidLatestLocked(room);
            if (latest is null)
                return;

            if (!string.Equals(requestedEventId, "*", StringComparison.Ordinal) &&
                !string.Equals(latest.Envelope.EventId, requestedEventId, StringComparison.Ordinal))
            {
                return;
            }

            envelope = latest.Envelope;
        }

        var frames = BinaryChunkCodec.SplitIntoFrames(envelope, isBackfill: true);
        foreach (var frame in frames)
        {
            if (!requester.Connection.IsOpen) break;
            await requester.Connection.SendBinaryAsync(frame, ct).ConfigureAwait(false);
        }
    }

    private void StoreLatest(GroupRoom room, EncryptedBlobEnvelope envelope)
    {
        lock (_globalGate)
        {
            lock (room.Gate)
            {
                if (room.Latest is not null && envelope.Ts < room.Latest.Envelope.Ts)
                    return;

                var oldSize = room.Latest?.SizeBytes ?? 0;
                var newEntry = new CachedLatestEntry(envelope, DateTimeOffset.UtcNow);
                room.Latest = newEntry;
                room.LastActivityUtc = newEntry.StoredAtUtc;
                _totalCachedBytes = Math.Max(0, _totalCachedBytes - oldSize + newEntry.SizeBytes);
            }

            while (_totalCachedBytes > _options.MaxCacheTotalBytes)
            {
                if (!EvictOldestCacheEntryLocked(room.GroupId))
                    break;
            }
        }
    }

    private CachedLatestEntry? GetValidLatestLocked(GroupRoom room)
    {
        if (room.Latest is null) return null;
        var ttl = TimeSpan.FromMinutes(Math.Max(1, _options.LatestCacheTtlMinutes));
        if (DateTimeOffset.UtcNow - room.Latest.StoredAtUtc > ttl)
        {
            var expiredSize = room.Latest.SizeBytes;
            room.Latest = null;
            Interlocked.Add(ref _totalCachedBytes, -expiredSize);
            return null;
        }
        return room.Latest;
    }

    private bool EvictOldestCacheEntryLocked(string protectedGroupId)
    {
        GroupRoom? victim = null;
        DateTimeOffset oldest = DateTimeOffset.MaxValue;

        foreach (var candidate in _rooms.Values)
        {
            if (string.Equals(candidate.GroupId, protectedGroupId, StringComparison.OrdinalIgnoreCase))
                continue;

            lock (candidate.Gate)
            {
                if (candidate.Latest is not null && candidate.Latest.StoredAtUtc < oldest)
                {
                    oldest = candidate.Latest.StoredAtUtc;
                    victim = candidate;
                }
            }
        }

        if (victim is null) return false;
        lock (victim.Gate)
        {
            if (victim.Latest is not null)
            {
                _totalCachedBytes = Math.Max(0, _totalCachedBytes - victim.Latest.SizeBytes);
                victim.Latest = null;
                return true;
            }
        }
        return false;
    }

    private void EvictIdleRoomLocked()
    {
        string? victimKey = null;
        DateTimeOffset oldest = DateTimeOffset.MaxValue;

        foreach (var kv in _rooms)
        {
            lock (kv.Value.Gate)
            {
                if (kv.Value.Peers.Count == 0 && kv.Value.LastActivityUtc < oldest)
                {
                    oldest = kv.Value.LastActivityUtc;
                    victimKey = kv.Key;
                }
            }
        }

        if (victimKey is not null && _rooms.Remove(victimKey, out var removed))
        {
            _roomsByPublicId.Remove(removed.PublicRoomId);
            lock (removed.Gate)
            {
                if (removed.Latest is not null)
                    _totalCachedBytes = Math.Max(0, _totalCachedBytes - removed.Latest.SizeBytes);
            }
        }
    }

    private async Task BroadcastPeersAsync(GroupRoom room, string? excludeDeviceId, CancellationToken ct)
    {
        List<RelayPeerSession> snapshot;
        lock (room.Gate)
        {
            snapshot = room.Peers.Values.ToList();
        }

        foreach (var recipient in snapshot)
        {
            if (excludeDeviceId is not null && string.Equals(recipient.DeviceId, excludeDeviceId, StringComparison.Ordinal))
                continue;

            var others = snapshot
                .Where(p => !string.Equals(p.DeviceId, recipient.DeviceId, StringComparison.Ordinal))
                .Select(p => p.ToPeerInfo())
                .ToList();

            try
            {
                if (recipient.Connection.IsOpen)
                    await recipient.Connection.SendControlAsync(PeersMessage.Create(others), ct).ConfigureAwait(false);
            }
            catch
            {
                // Handled by recipient loop.
            }
        }
    }
}
