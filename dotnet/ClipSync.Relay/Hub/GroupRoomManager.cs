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
    private readonly Lock _signalRateGate = new();
    private readonly Queue<DateTimeOffset> _p2pSignalTimestamps = new();

    public string SessionId { get; } = Guid.NewGuid().ToString("N")[..12];
    public string GroupId { get; }
    public string DeviceId { get; }
    public string DeviceName { get; }
    public string Platform { get; }
    public string? RoomName { get; set; }
    public bool? RoomVisible { get; set; }
    public IReadOnlyList<string>? Capabilities { get; }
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
        bool? roomVisible = null,
        IEnumerable<string>? capabilities = null)
    {
        GroupId = groupId;
        DeviceId = deviceId;
        DeviceName = deviceName;
        Platform = platform;
        Connection = connection;
        RoomName = roomName;
        RoomVisible = roomVisible;
        Capabilities = SanitizeCapabilities(capabilities);
    }

    public PeerInfo ToPeerInfo() =>
        new(DeviceId, DeviceName, Platform, Capabilities is { Count: > 0 } ? Capabilities.ToList() : null);

    public bool TryConsumeP2pSignalQuota(int maxPer10Seconds)
    {
        var limit = Math.Max(1, maxPer10Seconds);
        var now = DateTimeOffset.UtcNow;
        var cutoff = now.AddSeconds(-10);
        lock (_signalRateGate)
        {
            while (_p2pSignalTimestamps.Count > 0 && _p2pSignalTimestamps.Peek() < cutoff)
                _p2pSignalTimestamps.Dequeue();

            if (_p2pSignalTimestamps.Count >= limit)
                return false;

            _p2pSignalTimestamps.Enqueue(now);
            return true;
        }
    }

    private static IReadOnlyList<string>? SanitizeCapabilities(IEnumerable<string>? raw)
    {
        if (raw is null) return null;
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in raw)
        {
            if (string.IsNullOrWhiteSpace(item)) continue;
            var trimmed = item.Trim();
            if (trimmed.Length > 32) continue;
            if (seen.Add(trimmed))
            {
                list.Add(trimmed);
                if (list.Count >= 8) break;
            }
        }
        return list.Count > 0 ? list : null;
    }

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
    private const int MaxTrackedRateLimitIps = 4096;
    private readonly Lock _globalGate = new();
    private readonly Lock _rateLimitGate = new();
    private readonly Dictionary<string, GroupRoom> _rooms = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, GroupRoom> _roomsByPublicId = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Queue<DateTimeOffset>> _passwordFailuresByIp = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Queue<(DateTimeOffset At, string GroupId)>> _groupProbesByIp = new(StringComparer.OrdinalIgnoreCase);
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
        var cutoff = DateTimeOffset.UtcNow.AddSeconds(-60);
        lock (_rateLimitGate)
        {
            if (!_passwordFailuresByIp.TryGetValue(clientIp, out var queue))
                return false;

            while (queue.Count > 0 && queue.Peek() < cutoff)
                queue.Dequeue();

            if (queue.Count == 0)
            {
                _passwordFailuresByIp.Remove(clientIp);
                return false;
            }
            return queue.Count >= max;
        }
    }

    public void RecordPasswordFailure(string clientIp)
    {
        var now = DateTimeOffset.UtcNow;
        var cutoff = now.AddSeconds(-60);
        lock (_rateLimitGate)
        {
            PruneStaleRateLimitEntriesLocked(cutoff);
            if (!_passwordFailuresByIp.TryGetValue(clientIp, out var queue))
            {
                queue = new Queue<DateTimeOffset>();
                _passwordFailuresByIp[clientIp] = queue;
            }
            while (queue.Count > 0 && queue.Peek() < cutoff)
                queue.Dequeue();
            queue.Enqueue(now);
        }
    }

    /// <summary>
    /// 限制单 IP 每分钟对大量不同 GroupId 的盲测探测（允许同一房间正常重连），防止省略 expectedPublicRoomId 绕过大厅密码限流。
    /// </summary>
    public bool TryRecordGroupAuthAttempt(string clientIp, string groupId)
    {
        var maxDistinctGroups = Math.Max(20, _options.MaxRoomPasswordFailuresPerMinute * 3);
        var now = DateTimeOffset.UtcNow;
        var cutoff = now.AddSeconds(-60);
        lock (_rateLimitGate)
        {
            PruneStaleRateLimitEntriesLocked(cutoff);
            if (!_groupProbesByIp.TryGetValue(clientIp, out var queue))
            {
                queue = new Queue<(DateTimeOffset, string)>();
                _groupProbesByIp[clientIp] = queue;
            }

            while (queue.Count > 0 && queue.Peek().At < cutoff)
                queue.Dequeue();

            var seenGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in queue)
                seenGroups.Add(entry.GroupId);

            if (!seenGroups.Contains(groupId) && seenGroups.Count >= maxDistinctGroups)
                return false;

            queue.Enqueue((now, groupId));
            return true;
        }
    }

    private void PruneStaleRateLimitEntriesLocked(DateTimeOffset cutoff)
    {
        if (_passwordFailuresByIp.Count > 64)
        {
            var expiredIps = new List<string>();
            foreach (var kv in _passwordFailuresByIp)
            {
                while (kv.Value.Count > 0 && kv.Value.Peek() < cutoff)
                    kv.Value.Dequeue();
                if (kv.Value.Count == 0)
                    expiredIps.Add(kv.Key);
            }
            foreach (var ip in expiredIps)
                _passwordFailuresByIp.Remove(ip);

            if (_passwordFailuresByIp.Count >= MaxTrackedRateLimitIps)
                _passwordFailuresByIp.Clear();
        }

        if (_groupProbesByIp.Count > 64)
        {
            var expiredProbeIps = new List<string>();
            foreach (var kv in _groupProbesByIp)
            {
                while (kv.Value.Count > 0 && kv.Value.Peek().At < cutoff)
                    kv.Value.Dequeue();
                if (kv.Value.Count == 0)
                    expiredProbeIps.Add(kv.Key);
            }
            foreach (var ip in expiredProbeIps)
                _groupProbesByIp.Remove(ip);

            if (_groupProbesByIp.Count >= MaxTrackedRateLimitIps)
                _groupProbesByIp.Clear();
        }
    }

    public (bool Available, string? Message) CheckRoomNameAvailable(string? rawRoomName, string? excludeGroupId = null)
    {
        if (string.IsNullOrWhiteSpace(rawRoomName))
            return (false, "房间名不能为空");

        var normalized = RoomNameGenerator.Normalize(rawRoomName);
        if (string.IsNullOrWhiteSpace(normalized))
            return (false, "房间名不能为空");

        lock (_globalGate)
        {
            if (IsRoomNameTakenLocked(normalized, excludeGroupId))
                return (false, $"房间名「{normalized}」已被其他房间占用，请换一个名称");
        }
        return (true, null);
    }

    public Task<RoomMetaResultMessage> TryUpdateRoomMetaAsync(
        GroupRoom room,
        RelayPeerSession session,
        string? roomName,
        bool visibleInLobby,
        CancellationToken ct)
    {
        string currentName;
        bool currentVisible;
        lock (room.Gate)
        {
            currentName = room.RoomName;
            currentVisible = room.VisibleInLobby;
        }

        // Room attributes are fixed upon creation; reject live mutation from legacy clients
        // and return the room's authoritative metadata so they can restore UI state cleanly.
        return Task.FromResult(RoomMetaResultMessage.Create(
            ok: false,
            roomName: currentName,
            roomVisible: currentVisible,
            code: "ROOM_META_IMMUTABLE",
            message: "房间属性创建后不可修改，如需调整请新建房间"));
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

                if (_rooms.Count >= _options.MaxGroups)
                    throw new RelayCapacityExceededException("当前中转站活跃房间已达上限，请稍后再试");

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
                    // Same room already has active peers: room name and lobby visibility are immutable
                    // and authoritative; incoming peers adopt them and must never flip a hidden room public.
                    if (string.IsNullOrWhiteSpace(room.RoomName) && !string.IsNullOrWhiteSpace(session.RoomName))
                    {
                        var uniqueName = ResolveUniqueRoomNameLocked(session.RoomName!, room.GroupId);
                        room.RoomName = uniqueName;
                    }
                    session.RoomName = room.RoomName;
                    session.RoomVisible = room.VisibleInLobby;
                }

                if (room.Peers.TryGetValue(session.DeviceId, out var existing))
                    replaced = existing;

                room.Peers[session.DeviceId] = session;
                otherPeers = room.Peers.Values
                    .Where(p => !string.Equals(p.DeviceId, session.DeviceId, StringComparison.Ordinal))
                    .Select(p => p.ToPeerInfo())
                    .ToList();

                latestMeta = GetValidLatestUnderGlobalGateLocked(room)?.Envelope.ToLatestMeta();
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
        if (string.IsNullOrWhiteSpace(done.TransferId))
            return;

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
        if (string.IsNullOrWhiteSpace(ack.TransferId) || string.IsNullOrWhiteSpace(ack.SenderId))
            return;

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
        if (string.IsNullOrWhiteSpace(cancel.TransferId))
            return;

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

    /// <summary>
    /// 在同房间内将加密的 P2P 打洞信令定向转发给目标设备（不解密载荷，不跨房，带每会话频率限流）。
    /// </summary>
    public async Task HandleP2pSignalAsync(
        GroupRoom room,
        RelayPeerSession sender,
        string rawJson,
        P2pSignalMessage signal,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(signal.SessionId) ||
            string.IsNullOrWhiteSpace(signal.TargetDeviceId) ||
            string.Equals(signal.TargetDeviceId, sender.DeviceId, StringComparison.Ordinal))
        {
            return;
        }

        if (!sender.TryConsumeP2pSignalQuota(_options.MaxP2pSignalsPer10Seconds))
        {
            _logger.LogWarning("Rate limited p2p_signal from {Sender} in group {Group}", sender.DeviceId, room.GroupId[..8]);
            return;
        }

        RelayPeerSession? targetPeer;
        lock (room.Gate)
        {
            room.LastActivityUtc = DateTimeOffset.UtcNow;
            room.Peers.TryGetValue(signal.TargetDeviceId, out targetPeer);
        }

        if (targetPeer is null || !targetPeer.Connection.IsOpen)
            return;

        try
        {
            await targetPeer.Connection.SendTextAsync(rawJson, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed forwarding p2p_signal {SessionId}#{Seq} from {Sender} to {Target}",
                signal.SessionId, signal.Seq, sender.DeviceId, signal.TargetDeviceId);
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

    public async Task HandleDeleteItemAsync(GroupRoom room, RelayPeerSession from, DeleteItemMessage msg, CancellationToken ct)
    {
        List<RelayPeerSession> targets;
        lock (_globalGate)
        {
            lock (room.Gate)
            {
                room.LastActivityUtc = DateTimeOffset.UtcNow;
                if (room.Latest is not null &&
                    string.Equals(room.Latest.Envelope.EventId, msg.EventId, StringComparison.Ordinal))
                {
                    _totalCachedBytes = Math.Max(0, _totalCachedBytes - room.Latest.SizeBytes);
                    room.Latest = null;
                }

                targets = room.Peers.Values
                    .Where(p => !string.Equals(p.DeviceId, from.DeviceId, StringComparison.Ordinal))
                    .ToList();
            }
        }

        foreach (var target in targets)
        {
            try
            {
                if (target.Connection.IsOpen)
                    await target.Connection.SendControlAsync(msg, ct).ConfigureAwait(false);
            }
            catch
            {
                // Target disconnect will be handled by its own receive loop.
            }
        }
    }

    public async Task HandleDeleteItemsAsync(GroupRoom room, RelayPeerSession from, DeleteItemsMessage msg, CancellationToken ct)
    {
        if (msg.EventIds is not { Count: > 0 }) return;
        var idSet = new HashSet<string>(msg.EventIds, StringComparer.Ordinal);

        List<RelayPeerSession> targets;
        lock (_globalGate)
        {
            lock (room.Gate)
            {
                room.LastActivityUtc = DateTimeOffset.UtcNow;
                if (room.Latest is not null && idSet.Contains(room.Latest.Envelope.EventId))
                {
                    _totalCachedBytes = Math.Max(0, _totalCachedBytes - room.Latest.SizeBytes);
                    room.Latest = null;
                }

                targets = room.Peers.Values
                    .Where(p => !string.Equals(p.DeviceId, from.DeviceId, StringComparison.Ordinal))
                    .ToList();
            }
        }

        foreach (var target in targets)
        {
            try
            {
                if (target.Connection.IsOpen)
                    await target.Connection.SendControlAsync(msg, ct).ConfigureAwait(false);
            }
            catch
            {
                // Target disconnect will be handled by its own receive loop.
            }
        }
    }

    public async Task HandlePullLatestAsync(GroupRoom room, RelayPeerSession requester, string requestedEventId, CancellationToken ct)
    {
        EncryptedBlobEnvelope? envelope = null;
        var needsExpiryCleanup = false;
        var ttl = TimeSpan.FromMinutes(Math.Max(1, _options.LatestCacheTtlMinutes));

        lock (room.Gate)
        {
            var latest = room.Latest;
            if (latest is null)
                return;

            if (DateTimeOffset.UtcNow - latest.StoredAtUtc > ttl)
            {
                needsExpiryCleanup = true;
            }
            else if (string.Equals(requestedEventId, "*", StringComparison.Ordinal) ||
                     string.Equals(latest.Envelope.EventId, requestedEventId, StringComparison.Ordinal))
            {
                envelope = latest.Envelope;
            }
        }

        if (needsExpiryCleanup)
        {
            lock (_globalGate)
            {
                lock (room.Gate)
                {
                    _ = GetValidLatestUnderGlobalGateLocked(room);
                }
            }
            return;
        }

        if (envelope is null)
            return;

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

    private CachedLatestEntry? GetValidLatestUnderGlobalGateLocked(GroupRoom room)
    {
        if (room.Latest is null) return null;
        var ttl = TimeSpan.FromMinutes(Math.Max(1, _options.LatestCacheTtlMinutes));
        if (DateTimeOffset.UtcNow - room.Latest.StoredAtUtc > ttl)
        {
            var expiredSize = room.Latest.SizeBytes;
            room.Latest = null;
            _totalCachedBytes = Math.Max(0, _totalCachedBytes - expiredSize);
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
        string? emptyVictimKey = null;
        DateTimeOffset oldestEmpty = DateTimeOffset.MaxValue;
        string? cachedVictimKey = null;
        DateTimeOffset oldestCached = DateTimeOffset.MaxValue;

        foreach (var kv in _rooms)
        {
            lock (kv.Value.Gate)
            {
                if (kv.Value.Peers.Count != 0)
                    continue;

                // 优先淘汰无离线缓存的空房间，避免短连随机建房轻易挤空正常离线房间的待补发缓存
                if (kv.Value.Latest is null)
                {
                    if (kv.Value.LastActivityUtc < oldestEmpty)
                    {
                        oldestEmpty = kv.Value.LastActivityUtc;
                        emptyVictimKey = kv.Key;
                    }
                }
                else if (kv.Value.LastActivityUtc < oldestCached)
                {
                    oldestCached = kv.Value.LastActivityUtc;
                    cachedVictimKey = kv.Key;
                }
            }
        }

        var victimKey = emptyVictimKey ?? cachedVictimKey;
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

public sealed class RelayCapacityExceededException(string message) : Exception(message);
