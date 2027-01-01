using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using ClipSync.Protocol.Crypto;
using ClipSync.Protocol.Discovery;
using ClipSync.Protocol.Sync;
using ClipSync.Protocol.Wire;
using ClipSync.Windows.Clipboard;
using ClipSync.Windows.Network.P2p;
using ClipSync.Windows.Storage;
using Microsoft.Win32;

namespace ClipSync.Windows.Network;

public enum TrayStatusLevel
{
    LanDirect,
    RelayOnline,
    Connecting,
    Idle,
    Paused,
    Error
}

public enum RelayStatusLevel
{
    Disabled,
    Connecting,
    Connected,
    Error
}

public sealed record RelayPeerDisplayItem(
    string DeviceId,
    string DeviceName,
    string Platform,
    bool AlsoOnLan)
{
    public bool IsAndroid => string.Equals(Platform, ProtocolConstants.PlatformAndroid, StringComparison.OrdinalIgnoreCase);
    public string PlatformLabel => IsAndroid ? "Android" : "Windows";
    public string PlatformGlyph => IsAndroid ? "\uE8EA" : "\uE7F8";
    public string ChannelBadgeText => AlsoOnLan ? "局域网 + 中转" : "中转在线";
    public string SubtitleText => AlsoOnLan ? $"{PlatformLabel} · 当前走局域网直连，中转热备" : $"{PlatformLabel} · 经跨网中转加密连接";
}

/// <summary>
/// 文件定向发送的可选在线目标设备（已合并局域网直连与中转在线通道并按设备去重）。
/// </summary>
public sealed record FileTargetDevice(
    string DeviceId,
    string DeviceName,
    string Platform,
    bool HasLan,
    bool HasRelay)
{
    public bool IsAndroid => string.Equals(Platform, ProtocolConstants.PlatformAndroid, StringComparison.OrdinalIgnoreCase);
    public string PlatformLabel => IsAndroid ? "Android" : "Windows";
    public string PlatformGlyph => IsAndroid ? "\uE8EA" : "\uE7F8";
    public string ChannelBadgeText => HasLan ? "局域网" : "中转";
    public string SubtitleText => HasLan && HasRelay
        ? $"{PlatformLabel} · 优先局域网直连（中转热备）"
        : HasLan
            ? $"{PlatformLabel} · 局域网直连"
            : $"{PlatformLabel} · 跨网中转";
}

public sealed record SyncStatusSnapshot(
    TrayStatusLevel Level,
    string SummaryText,
    string DetailText,
    string GroupId,
    string? LanEndpoint,
    RelayStatusLevel RelayLevel = RelayStatusLevel.Disabled,
    string RelayBadgeText = "未开启",
    string RelayDetailText = "未开启跨网中转（仅局域网直连）",
    IReadOnlyList<RelayPeerDisplayItem>? RelayPeers = null,
    IReadOnlyList<FileTargetDevice>? OnlineFileTargets = null);

public sealed record DiscoveredLanDevice(
    string DeviceId,
    string DeviceName,
    string Platform,
    string Host,
    int WsPort,
    string GroupId,
    bool IsSameGroup,
    bool IsConnected,
    DateTimeOffset LastSeenUtc,
    string? RoomName = null,
    string? PublicRoomId = null,
    int PeerCount = 1)
{
    public string Endpoint => WsPort > 0 ? $"{Host}:{WsPort}" : Host;
    public bool IsAndroid => string.Equals(Platform, ProtocolConstants.PlatformAndroid, StringComparison.OrdinalIgnoreCase);
    public string PlatformLabel => IsAndroid ? "Android" : "Windows";
    public string PlatformGlyph => IsAndroid ? "\uE8EA" : "\uE7F8";

    public string StatusBadgeText => IsConnected
        ? "已连接"
        : IsSameGroup
            ? (WsPort > 0 ? "同房可直连" : "同房在线")
            : "需密码";

    public bool CanManualConnect => !IsConnected && WsPort > 0;
    public bool ShowAndroidClientHint => !IsConnected && WsPort <= 0;
    public string ConnectButtonText => IsSameGroup ? "直连" : "输入密码";
}

/// <summary>
/// 房间大厅展示项（聚合局域网公开房间与中转站公开房间，绝不暴露 GroupId）。
/// </summary>
public sealed record LobbyRoomDisplayItem(
    string RoomKey,
    string RoomName,
    string? PublicRoomId,
    int PeerCount,
    bool HasLan,
    bool HasRelay,
    bool IsCurrentRoom,
    string? LanHost = null,
    int LanWsPort = 0,
    string? LanDeviceId = null,
    string? LanDeviceName = null,
    bool IsLanConnected = false,
    bool IsRememberedRoom = false)
{
    public string SourceBadgeText => HasLan && HasRelay
        ? "局域网 + 中转"
        : HasLan
            ? "局域网"
            : "中转";

    public string SubtitleText
    {
        get
        {
            var online = $"{Math.Max(1, PeerCount)} 台在线";
            if (IsCurrentRoom)
                return IsLanConnected ? $"{online} · 当前所在房间（局域网已直连）" : $"{online} · 当前所在房间";
            if (IsRememberedRoom)
            {
                return HasLan && !string.IsNullOrWhiteSpace(LanDeviceName)
                    ? $"{online} · 房主 {LanDeviceName} · 已记住"
                    : $"{online} · 已记住，点击直接进入";
            }
            if (HasLan && !string.IsNullOrWhiteSpace(LanDeviceName))
                return $"{online} · 房主 {LanDeviceName}";
            return $"{online} · 需输入房间密码进入";
        }
    }

    public bool CanEnterWithPassword => !IsCurrentRoom && (HasRelay || (HasLan && LanWsPort > 0));
    public bool CanDirectConnectLan => IsCurrentRoom && HasLan && !IsLanConnected && LanWsPort > 0;
    public bool ShowCurrentBadge => IsCurrentRoom && !CanDirectConnectLan;
    public bool CanRequestLanPair => !IsCurrentRoom && HasLan && LanWsPort > 0 && !string.IsNullOrWhiteSpace(LanHost);
    public string ActionButtonText => CanDirectConnectLan ? "局域网直连" : IsRememberedRoom ? "直接进入" : "输入密码进入";
}

public sealed class HybridSyncEngine : IAsyncDisposable
{
    private readonly AppSettings _settings;
    private readonly HistoryDatabase _historyDb;
    private readonly DerivedKeys _keys;
    private readonly DeduplicationCache _dedup = new(256);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> _pendingAcks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ManagedWsClient> _outboundLanPeers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DiscoveredLanDevice> _discoveredLanDevices = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _sameGroupLanDeviceIds = new(StringComparer.Ordinal);
    private readonly Lock _latestGate = new();
    private readonly Lock _lobbyGate = new();
    private readonly Lock _roomMetaGate = new();
    private readonly Func<PairApprovalRequest, CancellationToken, Task<bool>>? _pairApprovalHandler;
    private readonly Func<IReadOnlyList<SavedRoom>>? _getSavedRooms;
    private readonly TaskCompletionSource<bool> _initialConnectSettledTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _refreshingLobby;
    private int _pendingLobbyRefresh;

    private LanWsServer? _lanServer;
    private LanUdpDiscovery? _udpDiscovery;
    private volatile ManagedWsClient? _relayClient;
    private P2pTransportManager? _p2pManager;
    private FileStreamTransferManager? _fileTransferManager;
    private EncryptedBlobEnvelope? _latestEnvelope;
    private SyncHistoryItem? _pendingBackfillItem;
    private List<LobbyRoomInfo> _relayLobbyRooms = [];
    private string? _relayLobbyNotice;
    private string _roomName;
    private bool _roomVisibleInLobby;
    private volatile bool _syncEnabled;
    private bool _disposed;

    public DerivedKeys Keys => _keys;
    public bool SyncEnabled => _syncEnabled;
    public string? RelayLobbyNotice => _relayLobbyNotice;

    public event Action<SyncStatusSnapshot>? StatusChanged;
    public event Action<ClipboardPayload, string>? RemoteClipboardArrived;
    public event Action<SyncHistoryItem, IReadOnlyList<string>>? HistoryAdded;
    public event Action<string, string, string, bool, bool>? HistoryStatusUpdated;
    public event Action<string, bool>? HistoryDeleted;
    public event Action<int, bool>? HistoryBatchDeleted;
    public event Action<FileTransferItem>? FileTransferAdded;
    public event Action<FileTransferItem>? RemoteFileReceived;
    public event Action<IReadOnlyList<DiscoveredLanDevice>>? DiscoveredDevicesChanged;
    public event Action<IReadOnlyList<LobbyRoomDisplayItem>, string?>? LobbyRoomsChanged;
    public event Action<string, bool>? RoomMetaSynced;
    public event Action<string>? RelayPublicRoomIdAssigned;
    public event Action<string>? StartupNotice;

    public HybridSyncEngine(
        AppSettings settings,
        HistoryDatabase historyDb,
        Func<PairApprovalRequest, CancellationToken, Task<bool>>? pairApprovalHandler = null,
        Func<IReadOnlyList<SavedRoom>>? getSavedRooms = null)
    {
        _settings = settings;
        _historyDb = historyDb;
        _pairApprovalHandler = pairApprovalHandler;
        _getSavedRooms = getSavedRooms;
        _keys = SyncCrypto.DeriveKeys(settings.SyncKey);
        _roomName = RoomNameGenerator.Normalize(settings.RoomName);
        _roomVisibleInLobby = settings.RoomVisibleInLobby;
        _syncEnabled = settings.SyncEnabled;
    }

    public void Start()
    {
        _p2pManager = new P2pTransportManager(
            _keys,
            _settings.DeviceId,
            () => _settings.P2pEnabled,
            ResolveActiveStunServers,
            SendP2pSignalViaRelayAsync);
        _p2pManager.FileOfferReceived += (offer, ch) => _fileTransferManager?.HandleIncomingOffer(offer, ch);
        _p2pManager.FileChunkReceived += (frame, _) => _fileTransferManager?.HandleIncomingChunk(frame);
        _p2pManager.FileDoneReceived += (done, _) => _fileTransferManager?.HandleIncomingDone(done);
        _p2pManager.FileAckReceived += (ack, chId) => _fileTransferManager?.HandleIncomingAck(ack, chId);
        _p2pManager.FileCancelReceived += (cancel, _) => _fileTransferManager?.HandleIncomingCancel(cancel);
        _p2pManager.ChannelDisconnected += chId => _fileTransferManager?.OnChannelDisconnected(chId);

        _fileTransferManager = new FileStreamTransferManager(
            _keys,
            _settings.DeviceId,
            _settings.DeviceName,
            () => _settings.FileDownloadDir,
            GetLanStreamChannels,
            GetRelayStreamChannel,
            _dedup,
            getCachedP2pChannel: peerId => _p2pManager?.GetCachedChannel(peerId),
            canAttemptP2p: (peerId, fileBytes) => _p2pManager?.CanAttemptP2p(peerId, fileBytes, RelayPeerSupportsP2p(peerId)) == true,
            tryAcquireP2pChannelAsync: (peerId, fileBytes, ct) => _p2pManager is not null
                ? _p2pManager.TryAcquireChannelAsync(peerId, fileBytes, ct)
                : Task.FromResult<StreamTransportChannel?>(null));
        _fileTransferManager.FileTransferAdded += item => FileTransferAdded?.Invoke(item);
        _fileTransferManager.RemoteFileReceived += item => RemoteFileReceived?.Invoke(item);

        _lanServer = new LanWsServer(
            _settings.LanWsPort,
            _settings.DeviceId,
            _settings.DeviceName,
            _keys,
            GetLatestEnvelope,
            () => new PairSecretsPayload(_settings.SyncKey, _settings.EffectiveRelayUrl, _settings.EffectiveRelayToken, _roomName, _roomVisibleInLobby),
            _pairApprovalHandler);
        _lanServer.PeersChanged += () =>
        {
            EmitStatus();
            EmitDiscoveredDevices();
        };
        _lanServer.PeerDisconnected += peerId =>
        {
            _fileTransferManager?.OnChannelDisconnected($"lan-in:{peerId}");
            EmitDiscoveredDevices();
        };
        _lanServer.AckReceived += ack => HandleAck(ack, "局域网");
        _lanServer.DeleteItemReceived += (del, peerId) => _ = HandleRemoteDeleteItemAsync(del, excludeLanPeerId: peerId);
        _lanServer.DeleteItemsReceived += (batch, peerId) => _ = HandleRemoteDeleteItemsAsync(batch, excludeLanPeerId: peerId);
        _lanServer.EnvelopeReceived += (env, peerId, replyAck) =>
            _ = HandleIncomingEnvelopeAsync(env, "局域网", replyAck);
        _lanServer.FileOfferReceived += (offer, peerId, conn) =>
        {
            var ch = new StreamTransportChannel(
                $"lan-in:{peerId}",
                "局域网",
                StreamTransportKind.Lan,
                [peerId],
                async (text, ct) => { try { await conn.SendTextAsync(text, ct).ConfigureAwait(false); return true; } catch { return false; } },
                async (bin, ct) => { try { await conn.SendBinaryAsync(bin, ct).ConfigureAwait(false); return true; } catch { return false; } });
            _fileTransferManager?.HandleIncomingOffer(offer, ch);
        };
        _lanServer.FileChunkReceived += (frame, _) => _fileTransferManager?.HandleIncomingChunk(frame);
        _lanServer.FileDoneReceived += (done, _) => _fileTransferManager?.HandleIncomingDone(done);
        _lanServer.FileAckReceived += (ack, peerId) => _fileTransferManager?.HandleIncomingAck(ack, $"lan-in:{peerId}");
        _lanServer.FileCancelReceived += (cancel, _) => _fileTransferManager?.HandleIncomingCancel(cancel);
        _lanServer.Start();
        if (!_lanServer.IsListening && !string.IsNullOrWhiteSpace(_lanServer.LastStartError))
            StartupNotice?.Invoke(_lanServer.LastStartError);

        _udpDiscovery = new LanUdpDiscovery(
            _settings.LanUdpPort,
            _settings.LanWsPort,
            _settings.DeviceId,
            _settings.DeviceName,
            _keys,
            () => (_roomName, _roomVisibleInLobby, 1 + GetConnectedLanPeerIds().Count));
        _udpDiscovery.PeerDiscovered += OnSignedLanPeerDiscovered;
        _udpDiscovery.OpenPeerDiscovered += OnOpenLanPeerDiscovered;
        _udpDiscovery.Start();

        StartRelayIfEnabled();
        NetworkChange.NetworkAddressChanged += OnOsNetworkChanged;
        NetworkChange.NetworkAvailabilityChanged += OnOsNetworkAvailabilityChanged;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;

        EmitStatus();
    }

    // 中转开关只调整中转连接，局域网会话和文件传输继续运行。
    public async Task ApplyRelaySwitchAsync()
    {
        _p2pManager?.InvalidateIdleSessions("relay_switch");
        if (_relayClient is { } previous)
        {
            await previous.DisposeAsync().ConfigureAwait(false);
            _relayClient = null;
        }
        if (_disposed) return;
        StartRelayIfEnabled();
        EmitStatus();
        _ = RefreshLobbyRoomsAsync();
    }

    // P2P 开关即时生效：关闭时清理缓存通道，中转在线时刷新能力声明并按需预热 STUN，不中断局域网连接。
    public async Task ApplyP2pSwitchAsync(bool enabled)
    {
        if (!enabled)
            _p2pManager?.InvalidateAll("p2p_disabled");
        if (_disposed) return;
        if (_relayClient is not null)
        {
            await ApplyRelaySwitchAsync().ConfigureAwait(false);
        }
        else if (enabled)
        {
            _p2pManager?.PrewarmStunServers();
        }
    }

    private void StartRelayIfEnabled()
    {
        if (!string.IsNullOrWhiteSpace(_settings.EffectiveRelayUrl) &&
            Uri.TryCreate(_settings.EffectiveRelayUrl, UriKind.Absolute, out var relayUri) &&
            relayUri.Scheme is "ws" or "wss")
        {
            var client = new ManagedWsClient(
                relayUri,
                _keys,
                _settings.DeviceId,
                _settings.DeviceName,
                isLanDirect: false,
                _settings.EffectiveRelayToken,
                GetLatestMetaTuple,
                () => (_roomName, _roomVisibleInLobby),
                () => _p2pManager is { CanAdvertiseP2p: true } ? [ProtocolConstants.CapabilityP2pV1] : null);
            _relayClient = client;
            _relayClient.StateChanged += (state, _) =>
            {
                if (state is WsClientState.AuthFailed or WsClientState.Reconnecting)
                    _initialConnectSettledTcs.TrySetResult(true);
                EmitStatus();
            };
            _relayClient.PeersChanged += peers =>
            {
                _fileTransferManager?.OnRelayPeersUpdated(peers);
                foreach (var p in peers)
                {
                    _lanServer?.ProbePeerLiveness(p.DeviceId);
                    if (_outboundLanPeers.TryGetValue(p.DeviceId, out var outbound))
                        outbound.WakeIfNotReady();
                }
                EmitStatus();
            };
            _relayClient.SessionDisconnected += () => _fileTransferManager?.OnChannelDisconnected("relay");
            _relayClient.AckReceived += ack => HandleAck(ack, "中转");
            _relayClient.DeleteItemReceived += del => _ = HandleRemoteDeleteItemAsync(del, excludeLanPeerId: null);
            _relayClient.DeleteItemsReceived += batch => _ = HandleRemoteDeleteItemsAsync(batch, excludeLanPeerId: null);
            _relayClient.Authenticated += authOk =>
            {
                if (!string.IsNullOrWhiteSpace(authOk.PublicRoomId))
                    RelayPublicRoomIdAssigned?.Invoke(authOk.PublicRoomId);
                string appliedName;
                bool appliedVisible;
                bool changed;
                lock (_roomMetaGate)
                {
                    var targetName = !string.IsNullOrWhiteSpace(authOk.RoomName)
                        ? RoomNameGenerator.Normalize(authOk.RoomName, _roomName)
                        : _roomName;
                    var targetVisible = authOk.RoomVisible ?? _roomVisibleInLobby;
                    changed = !string.Equals(targetName, _roomName, StringComparison.Ordinal) ||
                              targetVisible != _roomVisibleInLobby;
                    if (changed)
                    {
                        _roomName = targetName;
                        _roomVisibleInLobby = targetVisible;
                    }
                    appliedName = _roomName;
                    appliedVisible = _roomVisibleInLobby;
                }
                if (changed)
                {
                    RoomMetaSynced?.Invoke(appliedName, appliedVisible);
                    if (_udpDiscovery is not null && appliedVisible)
                        _ = _udpDiscovery.BroadcastAnnounceNowAsync();
                    EmitLobbyRooms();
                }
                _initialConnectSettledTcs.TrySetResult(true);
                if (authOk.Peers is not null)
                {
                    foreach (var p in authOk.Peers)
                    {
                        if (_outboundLanPeers.TryGetValue(p.DeviceId, out var outbound))
                            outbound.WakeIfNotReady();
                    }
                }
                _ = HandleAuthenticatedAsync(client, authOk, isLanDirect: false, transportLabel: "中转");
                _p2pManager?.PrewarmStunServers();
                _ = RefreshLobbyRoomsAsync();
            };
            _relayClient.RoomMetaSynced += (syncedName, syncedVisible) =>
            {
                string appliedName;
                bool appliedVisible;
                lock (_roomMetaGate)
                {
                    var targetName = RoomNameGenerator.Normalize(syncedName, _roomName);
                    if (string.Equals(targetName, _roomName, StringComparison.Ordinal) &&
                        syncedVisible == _roomVisibleInLobby)
                        return;
                    _roomName = targetName;
                    _roomVisibleInLobby = syncedVisible;
                    appliedName = _roomName;
                    appliedVisible = _roomVisibleInLobby;
                }
                RoomMetaSynced?.Invoke(appliedName, appliedVisible);
                if (_udpDiscovery is not null && appliedVisible)
                    _ = _udpDiscovery.BroadcastAnnounceNowAsync();
                EmitLobbyRooms();
                _ = RefreshLobbyRoomsAsync();
            };
            _relayClient.EnvelopeReceived += env =>
                _ = HandleIncomingEnvelopeAsync(env, "中转", (ack, ct) => client.SendControlAsync(ack, ct));
            _relayClient.FileOfferReceived += offer =>
            {
                var ch = GetRelayStreamChannel();
                if (ch is not null) _fileTransferManager?.HandleIncomingOffer(offer, ch);
            };
            _relayClient.FileChunkReceived += frame => _fileTransferManager?.HandleIncomingChunk(frame);
            _relayClient.FileDoneReceived += done => _fileTransferManager?.HandleIncomingDone(done);
            _relayClient.FileAckReceived += ack => _fileTransferManager?.HandleIncomingAck(ack, "relay");
            _relayClient.FileCancelReceived += cancel => _fileTransferManager?.HandleIncomingCancel(cancel);
            _relayClient.P2pSignalReceived += sig => _p2pManager?.HandleIncomingSignal(sig);
            _relayClient.Start();
        }
        else
        {
            _initialConnectSettledTcs.TrySetResult(true);
        }
    }

    /// <summary>
    /// 等待本轮引擎启动后的首轮中转认证/连接尝试收敛（成功、失败或超时），避免切房尚未完成就提前解锁交互。
    /// </summary>
    public async Task WaitForInitialConnectSettledAsync(int timeoutMs = 4_000, CancellationToken ct = default)
    {
        if (_disposed || _initialConnectSettledTcs.Task.IsCompleted) return;
        try
        {
            await _initialConnectSettledTcs.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Bounded wait so offline/blackhole networks never deadlock the UI.
        }
        catch (OperationCanceledException)
        {
            // Cancelled cleanly.
        }
    }

    public void SetSyncEnabled(bool enabled)
    {
        _syncEnabled = enabled;
        EmitStatus();
    }

    /// <summary>
    /// 删除本机指定剪贴板记录，清理未引用图片与最新补发缓存，并向当前房间内在线设备及中转站广播删除指令。
    /// </summary>
    public async Task<(bool DeletedLocally, bool Broadcasted)> DeleteHistoryItemAndBroadcastAsync(
        string eventId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(eventId))
            return (false, false);

        var deleted = DeleteLocalHistoryByEventId(eventId);
        var msg = DeleteItemMessage.Create(eventId, _settings.DeviceId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var broadcasted = await BroadcastDeleteItemAsync(msg, excludeLanPeerId: null, includeRelay: true, ct).ConfigureAwait(false);
        return (deleted, broadcasted);
    }

    private bool DeleteLocalHistoryByEventId(string eventId)
    {
        _dedup.TryMarkSeen(eventId);
        lock (_latestGate)
        {
            if (_latestEnvelope is not null && string.Equals(_latestEnvelope.EventId, eventId, StringComparison.Ordinal))
                _latestEnvelope = null;
            if (_pendingBackfillItem is not null && string.Equals(_pendingBackfillItem.EventId, eventId, StringComparison.Ordinal))
                _pendingBackfillItem = null;
        }

        var res = _historyDb.DeleteByEventId(eventId);
        if (res.Deleted && !res.ImageStillReferenced && !string.IsNullOrWhiteSpace(res.ImageFilePath))
        {
            try
            {
                if (File.Exists(res.ImageFilePath))
                    File.Delete(res.ImageFilePath);
            }
            catch
            {
                // Ignore transient file lock while thumbnail is releasing.
            }
        }
        return res.Deleted;
    }

    private async Task<bool> BroadcastDeleteItemAsync(
        DeleteItemMessage msg,
        string? excludeLanPeerId,
        bool includeRelay,
        CancellationToken ct)
    {
        var sentAny = false;
        var sentLanPeers = new HashSet<string>(StringComparer.Ordinal);

        if (_lanServer is not null)
        {
            foreach (var peer in _lanServer.GetConnectedPeers())
            {
                if (excludeLanPeerId is not null && string.Equals(peer.DeviceId, excludeLanPeerId, StringComparison.Ordinal))
                    continue;
                if (!sentLanPeers.Add(peer.DeviceId))
                    continue;
                try
                {
                    await peer.Connection.SendControlAsync(msg, ct).ConfigureAwait(false);
                    sentAny = true;
                }
                catch { }
            }
        }

        foreach (var (peerId, client) in _outboundLanPeers)
        {
            if (!client.IsReady) continue;
            if (excludeLanPeerId is not null && string.Equals(peerId, excludeLanPeerId, StringComparison.Ordinal))
                continue;
            if (!sentLanPeers.Add(peerId))
                continue;
            try
            {
                await client.SendControlAsync(msg, ct).ConfigureAwait(false);
                sentAny = true;
            }
            catch { }
        }

        if (includeRelay && _relayClient is { IsReady: true } relay)
        {
            try
            {
                await relay.SendControlAsync(msg, ct).ConfigureAwait(false);
                sentAny = true;
            }
            catch { }
        }

        return sentAny;
    }

    private async Task HandleRemoteDeleteItemAsync(DeleteItemMessage del, string? excludeLanPeerId)
    {
        if (string.IsNullOrWhiteSpace(del.EventId) ||
            string.Equals(del.SenderId, _settings.DeviceId, StringComparison.Ordinal))
            return;

        // If received from a LAN peer on our LAN server, forward to any other LAN peers (pure LAN multi-device).
        if (excludeLanPeerId is not null)
        {
            await BroadcastDeleteItemAsync(del, excludeLanPeerId, includeRelay: false, CancellationToken.None).ConfigureAwait(false);
        }

        if (DeleteLocalHistoryByEventId(del.EventId))
        {
            HistoryDeleted?.Invoke(del.EventId, true);
        }
    }

    /// <summary>
    /// 清空本机未置顶剪贴板历史，清理未引用图片与最新补发缓存；按需分批向当前房间在线设备及中转站定向同步移除对应未置顶记录。
    /// </summary>
    public async Task<(int DeletedCount, int KeptPinnedCount, bool Broadcasted)> ClearUnpinnedHistoryAsync(
        bool syncToPeers,
        CancellationToken ct = default)
    {
        var clearRes = await Task.Run(() =>
        {
            var res = _historyDb.ClearUnpinnedWithIds();
            if (res.KeptPinnedCount == 0)
            {
                ImageCacheHelper.ClearAll();
            }
            else
            {
                var activeImages = _historyDb.GetAllActiveImagePaths();
                ImageCacheHelper.DeleteUnused(activeImages);
            }
            return res;
        }, ct).ConfigureAwait(false);

        if (clearRes.DeletedEventIds.Count > 0)
        {
            var deletedSet = new HashSet<string>(clearRes.DeletedEventIds, StringComparer.Ordinal);
            ClearLatestCacheIfMatched(deletedSet);
        }

        var broadcasted = false;
        if (syncToPeers && clearRes.DeletedEventIds.Count > 0)
        {
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var batchSize = ProtocolConstants.MaxDeleteItemsBatchSize;
            for (var offset = 0; offset < clearRes.DeletedEventIds.Count; offset += batchSize)
            {
                var chunkCount = Math.Min(batchSize, clearRes.DeletedEventIds.Count - offset);
                var chunk = clearRes.DeletedEventIds.GetRange(offset, chunkCount);
                var msg = DeleteItemsMessage.Create(chunk, _settings.DeviceId, nowMs);
                broadcasted |= await BroadcastDeleteItemsAsync(msg, excludeLanPeerId: null, includeRelay: true, ct).ConfigureAwait(false);
            }
        }

        return (clearRes.DeletedEventIds.Count, clearRes.KeptPinnedCount, broadcasted);
    }

    private void ClearLatestCacheIfMatched(HashSet<string> eventIdSet)
    {
        lock (_latestGate)
        {
            if (_latestEnvelope is not null && eventIdSet.Contains(_latestEnvelope.EventId))
                _latestEnvelope = null;
            if (_pendingBackfillItem is not null && eventIdSet.Contains(_pendingBackfillItem.EventId))
                _pendingBackfillItem = null;
        }
    }

    private async Task<bool> BroadcastDeleteItemsAsync(
        DeleteItemsMessage msg,
        string? excludeLanPeerId,
        bool includeRelay,
        CancellationToken ct)
    {
        var sentAny = false;
        var sentLanPeers = new HashSet<string>(StringComparer.Ordinal);

        if (_lanServer is not null)
        {
            foreach (var peer in _lanServer.GetConnectedPeers())
            {
                if (excludeLanPeerId is not null && string.Equals(peer.DeviceId, excludeLanPeerId, StringComparison.Ordinal))
                    continue;
                if (!sentLanPeers.Add(peer.DeviceId))
                    continue;
                try
                {
                    await peer.Connection.SendControlAsync(msg, ct).ConfigureAwait(false);
                    sentAny = true;
                }
                catch { }
            }
        }

        foreach (var (peerId, client) in _outboundLanPeers)
        {
            if (!client.IsReady) continue;
            if (excludeLanPeerId is not null && string.Equals(peerId, excludeLanPeerId, StringComparison.Ordinal))
                continue;
            if (!sentLanPeers.Add(peerId))
                continue;
            try
            {
                await client.SendControlAsync(msg, ct).ConfigureAwait(false);
                sentAny = true;
            }
            catch { }
        }

        if (includeRelay && _relayClient is { IsReady: true } relay)
        {
            try
            {
                await relay.SendControlAsync(msg, ct).ConfigureAwait(false);
                sentAny = true;
            }
            catch { }
        }

        return sentAny;
    }

    private async Task HandleRemoteDeleteItemsAsync(DeleteItemsMessage batch, string? excludeLanPeerId)
    {
        if (batch.EventIds is not { Count: > 0 } ||
            string.Equals(batch.SenderId, _settings.DeviceId, StringComparison.Ordinal))
            return;

        if (excludeLanPeerId is not null)
        {
            await BroadcastDeleteItemsAsync(batch, excludeLanPeerId, includeRelay: false, CancellationToken.None).ConfigureAwait(false);
        }

        var res = await Task.Run(() => _historyDb.DeleteUnpinnedByEventIds(batch.EventIds)).ConfigureAwait(false);
        if (res.DeletedEventIds.Count == 0)
            return;

        var deletedSet = new HashSet<string>(res.DeletedEventIds, StringComparer.Ordinal);
        ClearLatestCacheIfMatched(deletedSet);

        foreach (var imgPath in res.OrphanedImagePaths)
        {
            try
            {
                if (File.Exists(imgPath))
                    File.Delete(imgPath);
            }
            catch
            {
                // Ignore transient file lock while thumbnail is releasing.
            }
        }

        HistoryBatchDeleted?.Invoke(res.DeletedEventIds.Count, true);
    }

    public async Task<(bool Available, string? ErrorMessage)> CheckNewRoomNameAvailableAsync(
        string rawName,
        IReadOnlyList<SavedRoom>? savedRooms,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rawName))
            return (false, "房间名不能为空");

        var normalized = RoomNameGenerator.Normalize(rawName);
        if (string.IsNullOrWhiteSpace(normalized))
            return (false, "房间名不能为空");

        if (string.Equals(normalized, _roomName, StringComparison.OrdinalIgnoreCase))
            return (false, $"房间名「{normalized}」已被当前房间使用，请换一个名称");

        if (savedRooms is not null &&
            savedRooms.Any(r => string.Equals(r.RoomName?.Trim(), normalized, StringComparison.OrdinalIgnoreCase)))
            return (false, $"「我的房间」中已存在同名房间「{normalized}」，请换一个名称");

        if (IsRoomNameTakenInKnownOtherRooms(normalized))
            return (false, $"房间名「{normalized}」已被其他房间占用，请换一个名称");

        if (_relayClient is { IsReady: true } relay)
        {
            var res = await relay.CheckRoomNameAvailableAsync(normalized, ct).ConfigureAwait(false);
            if (res is not null && !res.Available)
                return (false, res.Message ?? $"房间名「{normalized}」已被其他房间占用，请换一个名称");
        }
        else if (!string.IsNullOrWhiteSpace(_settings.EffectiveRelayUrl) &&
                 Uri.TryCreate(_settings.EffectiveRelayUrl, UriKind.Absolute, out var relayUri))
        {
            var fetched = await RoomLobbyClient.FetchRelayRoomsAsync(relayUri, _settings.EffectiveRelayToken, ct).ConfigureAwait(false);
            if (fetched.Rooms.Any(r => string.Equals(r.RoomName?.Trim(), normalized, StringComparison.OrdinalIgnoreCase)))
                return (false, $"房间名「{normalized}」已被其他房间占用，请换一个名称");
        }

        return (true, null);
    }

    public string PickUniqueRandomRoomName(IReadOnlyList<SavedRoom>? savedRooms)
    {
        var used = CollectUsedRoomNames(savedRooms, includeCurrent: true);
        for (var i = 0; i < 32; i++)
        {
            var candidate = RoomNameGenerator.Generate();
            if (!used.Contains(candidate))
                return candidate;
        }
        return RoomNameGenerator.Normalize($"{RoomNameGenerator.Generate()}-{Random.Shared.Next(10, 99)}");
    }

    private HashSet<string> CollectUsedRoomNames(IReadOnlyList<SavedRoom>? savedRooms, bool includeCurrent)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (includeCurrent && !string.IsNullOrWhiteSpace(_roomName))
            used.Add(_roomName.Trim());
        if (savedRooms is not null)
        {
            foreach (var r in savedRooms)
            {
                if (!string.IsNullOrWhiteSpace(r.RoomName))
                    used.Add(r.RoomName.Trim());
            }
        }
        var currentRelayPublicId = _relayClient?.PublicRoomId;
        lock (_lobbyGate)
        {
            foreach (var r in _relayLobbyRooms)
            {
                if (!includeCurrent && !string.IsNullOrWhiteSpace(currentRelayPublicId) &&
                    string.Equals(r.PublicRoomId, currentRelayPublicId, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!string.IsNullOrWhiteSpace(r.RoomName))
                    used.Add(r.RoomName.Trim());
            }
        }
        foreach (var d in _discoveredLanDevices.Values)
        {
            if (!includeCurrent && (d.IsSameGroup || _sameGroupLanDeviceIds.ContainsKey(d.DeviceId)))
                continue;
            if (!string.IsNullOrWhiteSpace(d.RoomName))
                used.Add(d.RoomName.Trim());
        }
        return used;
    }

    private bool IsRoomNameTakenInKnownOtherRooms(string normalized)
    {
        var usedByOthers = CollectUsedRoomNames(savedRooms: null, includeCurrent: false);
        return usedByOthers.Contains(normalized);
    }

    public async Task RefreshLobbyRoomsAsync(CancellationToken ct = default)
    {
        if (_disposed) return;
        if (Interlocked.CompareExchange(ref _refreshingLobby, 1, 0) != 0)
        {
            Volatile.Write(ref _pendingLobbyRefresh, 1);
            return;
        }

        try
        {
            while (!_disposed && !ct.IsCancellationRequested)
            {
                Volatile.Write(ref _pendingLobbyRefresh, 0);
                var lanTask = ScanLanDevicesAsync(ct);
                var relayTask = RefreshRelayLobbyRoomsAsync(ct);
                await Task.WhenAll(lanTask, relayTask).ConfigureAwait(false);
                if (!_disposed) EmitLobbyRooms();
                if (Interlocked.Exchange(ref _pendingLobbyRefresh, 0) == 0)
                    break;
            }
        }
        finally
        {
            Volatile.Write(ref _refreshingLobby, 0);
            if (!_disposed && Interlocked.Exchange(ref _pendingLobbyRefresh, 0) != 0)
                _ = RefreshLobbyRoomsAsync(CancellationToken.None);
        }
    }

    public SavedRoom? FindMatchingSavedRoom(LobbyRoomDisplayItem room, IReadOnlyList<SavedRoom>? savedRooms = null)
    {
        if (room.IsCurrentRoom) return null;
        var list = savedRooms ?? _getSavedRooms?.Invoke() ?? _settings.SavedRooms;
        if (list is null || list.Count == 0) return null;

        var currentGid = _keys.GroupId;
        var candidates = list
            .Where(s => !string.IsNullOrWhiteSpace(s.SyncKey) &&
                        !string.Equals(s.GroupId, currentGid, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (candidates.Count == 0) return null;

        if (!string.IsNullOrWhiteSpace(room.PublicRoomId))
        {
            var byPublicId = candidates.FirstOrDefault(s =>
                !string.IsNullOrWhiteSpace(s.LastPublicRoomId) &&
                string.Equals(s.LastPublicRoomId.Trim(), room.PublicRoomId.Trim(), StringComparison.OrdinalIgnoreCase));
            if (byPublicId is not null) return byPublicId;
        }

        if (!string.IsNullOrWhiteSpace(room.RoomName))
        {
            var byName = candidates.FirstOrDefault(s =>
                !string.IsNullOrWhiteSpace(s.RoomName) &&
                string.Equals(s.RoomName.Trim(), room.RoomName.Trim(), StringComparison.OrdinalIgnoreCase));
            if (byName is not null) return byName;
        }

        return null;
    }

    public void NotifySavedRoomsChanged() => EmitLobbyRooms();

    private async Task RefreshRelayLobbyRoomsAsync(CancellationToken ct)
    {
        var effectiveUrl = _settings.EffectiveRelayUrl;
        if (string.IsNullOrWhiteSpace(effectiveUrl) ||
            !Uri.TryCreate(effectiveUrl, UriKind.Absolute, out var relayUri) ||
            relayUri.Scheme is not ("ws" or "wss"))
        {
            lock (_lobbyGate)
            {
                _relayLobbyRooms = [];
                _relayLobbyNotice = null;
            }
            return;
        }

        if (_relayClient is { IsReady: true } relay)
        {
            var viaConn = await relay.RequestRoomsListAsync(ct).ConfigureAwait(false);
            if (_settings.EffectiveRelayUrl != effectiveUrl) return;
            if (viaConn is not null)
            {
                lock (_lobbyGate)
                {
                    _relayLobbyRooms = viaConn;
                    _relayLobbyNotice = null;
                }
                return;
            }
        }

        var fetched = await RoomLobbyClient.FetchRelayRoomsAsync(relayUri, _settings.EffectiveRelayToken, ct).ConfigureAwait(false);
        if (_settings.EffectiveRelayUrl != effectiveUrl) return;
        lock (_lobbyGate)
        {
            _relayLobbyRooms = fetched.Rooms;
            _relayLobbyNotice = fetched.ErrorMessage;
        }
    }

    public async Task<RoomLobbyClient.PasswordVerifyResult> VerifyLobbyRoomPasswordAsync(
        LobbyRoomDisplayItem room,
        string candidatePassword,
        CancellationToken ct = default)
    {
        if (room.HasRelay && !string.IsNullOrWhiteSpace(room.PublicRoomId) &&
            Uri.TryCreate(_settings.EffectiveRelayUrl, UriKind.Absolute, out var relayUri))
        {
            return await RoomLobbyClient.VerifyRelayRoomPasswordAsync(
                relayUri,
                _settings.EffectiveRelayToken,
                room.PublicRoomId,
                candidatePassword,
                _settings.DeviceId,
                _settings.DeviceName,
                ct).ConfigureAwait(false);
        }

        if (room.HasLan && !string.IsNullOrWhiteSpace(room.LanHost) && room.LanWsPort > 0)
        {
            return await RoomLobbyClient.VerifyLanRoomPasswordAsync(
                room.LanHost,
                room.LanWsPort,
                candidatePassword,
                _settings.DeviceId,
                _settings.DeviceName,
                ct).ConfigureAwait(false);
        }

        return new RoomLobbyClient.PasswordVerifyResult(false, "无法验证该房间的连接地址");
    }

    public IReadOnlyList<LobbyRoomDisplayItem> GetLobbyRoomsSnapshot()
    {
        PruneStaleDiscoveredDevices();
        var connectedIds = GetConnectedLanPeerIds();
        var relayPeerIds = (_relayClient?.Peers ?? []).Select(p => p.DeviceId).ToHashSet(StringComparer.Ordinal);
        var currentRelayPublicId = _relayClient?.PublicRoomId;

        List<LobbyRoomInfo> relayRooms;
        lock (_lobbyGate)
        {
            relayRooms = _relayLobbyRooms.ToList();
        }

        var result = new List<LobbyRoomDisplayItem>();
        var mergedLanDeviceIds = new HashSet<string>(StringComparer.Ordinal);

        var savedRooms = _getSavedRooms?.Invoke() ?? _settings.SavedRooms ?? [];
        var currentGid = _keys.GroupId;

        bool IsSameRoomHost(DiscoveredLanDevice d) =>
            connectedIds.Contains(d.DeviceId) ||
            d.IsSameGroup ||
            _sameGroupLanDeviceIds.ContainsKey(d.DeviceId) ||
            relayPeerIds.Contains(d.DeviceId);

        bool IsRemembered(string? publicRoomId, string? roomName)
        {
            foreach (var s in savedRooms)
            {
                if (string.IsNullOrWhiteSpace(s.SyncKey)) continue;
                if (string.Equals(s.GroupId, currentGid, StringComparison.OrdinalIgnoreCase)) continue;
                if (!string.IsNullOrWhiteSpace(publicRoomId) && !string.IsNullOrWhiteSpace(s.LastPublicRoomId) &&
                    string.Equals(s.LastPublicRoomId.Trim(), publicRoomId.Trim(), StringComparison.OrdinalIgnoreCase))
                    return true;
                if (!string.IsNullOrWhiteSpace(roomName) && !string.IsNullOrWhiteSpace(s.RoomName) &&
                    string.Equals(s.RoomName.Trim(), roomName.Trim(), StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        // 1. Add Relay lobby rooms first (already cleanly grouped by GroupRoom)
        foreach (var r in relayRooms)
        {
            var isCurrent = !string.IsNullOrWhiteSpace(currentRelayPublicId) &&
                            string.Equals(r.PublicRoomId, currentRelayPublicId, StringComparison.OrdinalIgnoreCase);
            var displayName = string.IsNullOrWhiteSpace(r.RoomName) ? "未命名房间" : r.RoomName;

            // Correlate with matching LAN host (same-room host for current room, or matching unique room name)
            DiscoveredLanDevice? matchedLan = null;
            if (isCurrent)
            {
                matchedLan = _discoveredLanDevices.Values
                    .Where(d => d.WsPort > 0 && IsSameRoomHost(d))
                    .OrderByDescending(d => connectedIds.Contains(d.DeviceId))
                    .FirstOrDefault();
            }
            else
            {
                matchedLan = _discoveredLanDevices.Values
                    .FirstOrDefault(d =>
                        d.WsPort > 0 &&
                        !IsSameRoomHost(d) &&
                        !mergedLanDeviceIds.Contains(d.DeviceId) &&
                        !string.IsNullOrWhiteSpace(d.RoomName) &&
                        string.Equals(d.RoomName.Trim(), displayName.Trim(), StringComparison.OrdinalIgnoreCase));
            }
            if (matchedLan is not null)
                mergedLanDeviceIds.Add(matchedLan.DeviceId);

            result.Add(new LobbyRoomDisplayItem(
                RoomKey: $"relay:{r.PublicRoomId}",
                RoomName: displayName,
                PublicRoomId: r.PublicRoomId,
                PeerCount: Math.Max(1, r.PeerCount),
                HasLan: matchedLan is not null,
                HasRelay: true,
                IsCurrentRoom: isCurrent,
                LanHost: matchedLan?.Host,
                LanWsPort: matchedLan?.WsPort ?? 0,
                LanDeviceId: matchedLan?.DeviceId,
                LanDeviceName: matchedLan?.DeviceName,
                IsLanConnected: matchedLan is not null && connectedIds.Contains(matchedLan.DeviceId),
                IsRememberedRoom: !isCurrent && IsRemembered(r.PublicRoomId, displayName)));
        }

        // 2. Add LAN-discovered Windows hosts as LAN rooms (deduplicated if already merged into a Relay room)
        var lanHosts = _discoveredLanDevices.Values
            .Where(d => d.WsPort > 0)
            .OrderByDescending(d => connectedIds.Contains(d.DeviceId))
            .ThenByDescending(d => IsSameRoomHost(d))
            .ThenBy(d => d.DeviceName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var hasCurrentRelay = result.Any(r => r.IsCurrentRoom);
        foreach (var host in lanHosts)
        {
            if (mergedLanDeviceIds.Contains(host.DeviceId))
                continue;
            var isConnected = connectedIds.Contains(host.DeviceId);
            var isSameRoom = IsSameRoomHost(host);
            if (isSameRoom && hasCurrentRelay)
                continue;

            var roomName = !string.IsNullOrWhiteSpace(host.RoomName)
                ? host.RoomName!
                : $"{host.DeviceName} 的房间";

            if (!isSameRoom && result.Any(r => !r.IsCurrentRoom && string.Equals(r.RoomName.Trim(), roomName.Trim(), StringComparison.OrdinalIgnoreCase)))
                continue;

            result.Add(new LobbyRoomDisplayItem(
                RoomKey: $"lan:{host.DeviceId}",
                RoomName: roomName,
                PublicRoomId: host.PublicRoomId,
                PeerCount: Math.Max(1, host.PeerCount),
                HasLan: true,
                HasRelay: false,
                IsCurrentRoom: isSameRoom,
                LanHost: host.Host,
                LanWsPort: host.WsPort,
                LanDeviceId: host.DeviceId,
                LanDeviceName: host.DeviceName,
                IsLanConnected: isConnected,
                IsRememberedRoom: !isSameRoom && IsRemembered(host.PublicRoomId, roomName)));
        }

        return result
            .OrderByDescending(r => r.IsCurrentRoom)
            .ThenByDescending(r => r.HasLan)
            .ThenByDescending(r => r.PeerCount)
            .ThenBy(r => r.RoomName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public void TriggerReconnectNow()
    {
        _relayClient?.TriggerImmediateReconnect();
        foreach (var peer in _outboundLanPeers.Values)
            peer.TriggerImmediateReconnect();
        if (_udpDiscovery is not null)
            _ = _udpDiscovery.BroadcastAnnounceNowAsync();
        EmitStatus();
    }

    public SyncStatusSnapshot GetStatusSnapshot()
    {
        var lanIp = LanUdpDiscovery.GetPrimaryLanIp();
        var lanEndpoint = lanIp is not null ? $"{lanIp}:{_settings.LanWsPort}" : null;

        var lanPeers = GetConnectedLanPeerIds();
        var relay = _relayClient;
        var relayState = relay?.State;
        var relayPeers = relay?.Peers ?? [];
        var onlineFileTargets = BuildOnlineFileTargets();
        var relayDisplayPeers = relayPeers
            .Select(p => new RelayPeerDisplayItem(
                p.DeviceId,
                string.IsNullOrWhiteSpace(p.DeviceName) ? p.DeviceId : p.DeviceName,
                p.Platform,
                lanPeers.Contains(p.DeviceId)))
            .OrderByDescending(p => !p.AlsoOnLan)
            .ThenBy(p => p.DeviceName, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var (relayLevel, relayBadge, relayDetail) = ComputeRelayStatus(relayState, relayPeers, relay?.LastError);

        if (!_syncEnabled)
            return new SyncStatusSnapshot(TrayStatusLevel.Paused, "剪贴板已暂停", "仅传文件，点击恢复开启剪贴板", _keys.GroupId, lanEndpoint, relayLevel, relayBadge, relayDetail, relayDisplayPeers, onlineFileTargets);

        if (relayState == WsClientState.AuthFailed)
            return new SyncStatusSnapshot(TrayStatusLevel.Error, "中转认证失败", relay?.LastError ?? "请检查中转访问令牌或允许组配置", _keys.GroupId, lanEndpoint, relayLevel, relayBadge, relayDetail, relayDisplayPeers, onlineFileTargets);

        var roomOnlineCount = 1 + onlineFileTargets.Count;
        if (lanPeers.Count > 0)
        {
            var extraRelay = relayPeers.Count(p => !lanPeers.Contains(p.DeviceId));
            var detail = relayLevel switch
            {
                RelayStatusLevel.Connected when extraRelay > 0 => $"局域网直连 {lanPeers.Count} 台 · 中转另连 {extraRelay} 台",
                RelayStatusLevel.Connected => $"局域网直连中 · 中转已连接",
                RelayStatusLevel.Connecting => $"局域网直连中 · 中转连接中...",
                RelayStatusLevel.Error => $"局域网直连中 · 中转连接失败",
                _ => $"局域网直连 {lanPeers.Count} 台（零外网流量）"
            };
            return new SyncStatusSnapshot(TrayStatusLevel.LanDirect, $"房间在线 {roomOnlineCount} 台", detail, _keys.GroupId, lanEndpoint, relayLevel, relayBadge, relayDetail, relayDisplayPeers, onlineFileTargets);
        }

        if (relay is not null)
        {
            if (relayState == WsClientState.Ready)
            {
                var namesSummary = FormatPeerNames(relayPeers);
                return new SyncStatusSnapshot(
                    TrayStatusLevel.RelayOnline,
                    $"房间在线 {roomOnlineCount} 台",
                    relayPeers.Count > 0 ? $"已连接：{namesSummary}" : "已连接中转，等待手机或其他设备上线",
                    _keys.GroupId,
                    lanEndpoint,
                    relayLevel,
                    relayBadge,
                    relayDetail,
                    relayDisplayPeers,
                    onlineFileTargets);
            }

            return new SyncStatusSnapshot(
                relayLevel == RelayStatusLevel.Error ? TrayStatusLevel.Error : TrayStatusLevel.Connecting,
                relayLevel == RelayStatusLevel.Error ? "中转连接失败" : "中转连接中...",
                string.IsNullOrWhiteSpace(relay.LastError) ? "正在连接中转服务" : relay.LastError,
                _keys.GroupId,
                lanEndpoint,
                relayLevel,
                relayBadge,
                relayDetail,
                relayDisplayPeers,
                onlineFileTargets);
        }

        return new SyncStatusSnapshot(
            TrayStatusLevel.Idle,
            "局域网待机",
            lanEndpoint is not null ? $"监听 {lanEndpoint}，等待设备配对或接入" : "未开启中转，等待局域网设备接入",
            _keys.GroupId,
            lanEndpoint,
            relayLevel,
            relayBadge,
            relayDetail,
            relayDisplayPeers,
            onlineFileTargets);
    }

    private static string FormatPeerNames(IReadOnlyList<PeerInfo> peers)
    {
        if (peers.Count == 0) return string.Empty;
        var names = peers.Select(p => string.IsNullOrWhiteSpace(p.DeviceName) ? p.DeviceId : p.DeviceName).ToList();
        return names.Count <= 2 ? string.Join("、", names) : $"{names[0]}、{names[1]} 等 {names.Count} 台";
    }

    private (RelayStatusLevel Level, string Badge, string Detail) ComputeRelayStatus(
        WsClientState? relayState,
        IReadOnlyList<PeerInfo> relayPeers,
        string? lastError)
    {
        if (relayState is null && _settings.RelayEnabled && string.IsNullOrWhiteSpace(_settings.EffectiveRelayUrl))
            return (RelayStatusLevel.Disabled, "待配置", "填写中转地址并保存后连接");
        if (relayState is null)
            return (RelayStatusLevel.Disabled, "未开启", "未开启跨网中转（仅局域网直连）");

        var err = lastError?.Trim() ?? string.Empty;
        var names = FormatPeerNames(relayPeers);
        return relayState switch
        {
            WsClientState.Ready => (
                RelayStatusLevel.Connected,
                relayPeers.Count > 0 ? $"已连接 · {relayPeers.Count}台" : "已连接",
                relayPeers.Count > 0
                    ? $"已连上中转服务（在线：{names}）"
                    : "已连接中转站，暂无同组设备在线。请在「设备配对」页确认各端配对口令一致。"),
            WsClientState.AuthFailed => (
                RelayStatusLevel.Error,
                "认证失败",
                string.IsNullOrEmpty(err) ? "中转认证失败，请检查访问令牌或允许组配置" : $"中转认证失败：{err}"),
            WsClientState.Authenticating => (
                RelayStatusLevel.Connecting,
                "认证中...",
                "已连通中转端口，正在验证身份..."),
            WsClientState.Connecting when string.IsNullOrEmpty(err) => (
                RelayStatusLevel.Connecting,
                "连接中...",
                $"正在连接 {_settings.EffectiveRelayUrl} ..."),
            _ => (
                RelayStatusLevel.Error,
                "连接失败",
                string.IsNullOrEmpty(err)
                    ? "中转连接断开，正在自动重连..."
                    : $"连接失败：{err}（自动重连中）")
        };
    }

    public async Task PublishLocalCaptureAsync(LocalClipboardCaptured captured)
    {
        if (_disposed) return;

        var syncEnabled = _syncEnabled;
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var eventId = EventIdGenerator.Next();
        var payload = captured.Kind == ProtocolConstants.KindImage
            ? ClipboardPayload.CreateImage(eventId, _settings.DeviceId, _settings.DeviceName, nowMs, captured.Mime, captured.Data)
            : ClipboardPayload.CreateRichText(eventId, _settings.DeviceId, _settings.DeviceName, nowMs, captured.TextPreview ?? string.Empty, captured.HtmlContent, captured.RtfContent);

        _dedup.TryMarkSeen(eventId);

        string? cachedImgPath = null;
        if (payload.Kind == ProtocolConstants.KindImage)
            cachedImgPath = ImageCacheHelper.SaveImage(eventId, payload.Mime, payload.Data);

        var rich = payload.Kind == ProtocolConstants.KindText ? payload.GetRichText() : null;
        var preview = payload.Kind == ProtocolConstants.KindImage
            ? $"[图片 {payload.Data.Length / 1024.0:F0} KB]"
            : HistoryDatabase.TruncatePreview(rich?.Text);
        var contentSha = payload.Kind == ProtocolConstants.KindImage
            ? payload.Sha256Hex
            : SyncCrypto.Sha256Hex(rich?.Text ?? string.Empty);

        // 暂停剪贴板同步时仅记录到本地历史（供主窗口与 Win+V 浮窗使用），不加密发网也不写入 _latestEnvelope 避免恢复后补发外泄
        if (!syncEnabled)
        {
            var localInsert = _historyDb.InsertOrPromote(
                eventId: eventId,
                timeMs: nowMs,
                isIncoming: false,
                kind: payload.Kind,
                mime: payload.Mime,
                senderName: _settings.DeviceName,
                previewText: preview,
                fullText: rich?.Text,
                htmlContent: rich?.Html,
                rtfContent: rich?.Rtf,
                imageFilePath: cachedImgPath,
                byteSize: payload.Data.Length,
                transportLabel: "本地",
                statusLabel: "仅本机",
                contentSha: contentSha);

            var localItem = new SyncHistoryItem(
                eventId,
                DateTimeOffset.FromUnixTimeMilliseconds(nowMs).LocalDateTime,
                isIncoming: false,
                payload.Kind,
                payload.Mime,
                _settings.DeviceName,
                preview,
                cachedImgPath,
                payload.Data.Length,
                "本地",
                "仅本机",
                isError: false,
                isPendingBackfill: false,
                hasHtml: !string.IsNullOrWhiteSpace(rich?.Html),
                hasRtf: !string.IsNullOrWhiteSpace(rich?.Rtf));
            HistoryAdded?.Invoke(localItem, localInsert.ReplacedEventIds);
            return;
        }

        var envelope = SyncCrypto.EncryptPayload(_keys, payload);
        UpdateLatestEnvelope(envelope);

        var insertRes = _historyDb.InsertOrPromote(
            eventId: eventId,
            timeMs: nowMs,
            isIncoming: false,
            kind: payload.Kind,
            mime: payload.Mime,
            senderName: _settings.DeviceName,
            previewText: preview,
            fullText: rich?.Text,
            htmlContent: rich?.Html,
            rtfContent: rich?.Rtf,
            imageFilePath: cachedImgPath,
            byteSize: payload.Data.Length,
            transportLabel: "发送中",
            statusLabel: "发送中",
            contentSha: contentSha);

        var historyItem = new SyncHistoryItem(
            eventId,
            DateTimeOffset.FromUnixTimeMilliseconds(nowMs).LocalDateTime,
            isIncoming: false,
            payload.Kind,
            payload.Mime,
            _settings.DeviceName,
            preview,
            cachedImgPath,
            payload.Data.Length,
            "发送中",
            "发送中",
            isError: false,
            isPendingBackfill: false,
            hasHtml: !string.IsNullOrWhiteSpace(rich?.Html),
            hasRtf: !string.IsNullOrWhiteSpace(rich?.Rtf));
        HistoryAdded?.Invoke(historyItem, insertRes.ReplacedEventIds);

        // 1~3. Deliver over LAN with fast Relay failover
        var delivery = await DeliverEnvelopeAsync(envelope, payload.Kind).ConfigureAwait(false);

        // 4. Update history status cleanly (only the latest envelope can be backfilled on reconnect)
        if (delivery.AckedLanCount > 0)
        {
            UpdateHistoryItemStatus(historyItem, "局域网", "已同步", isError: false, isPendingBackfill: false);
        }
        else if (delivery.SentToRelay && delivery.RelayPeerCount > 0)
        {
            UpdateHistoryItemStatus(historyItem, "中转", "已同步", isError: false, isPendingBackfill: false);
        }
        else if (delivery.SentToRelay)
        {
            ApplyPendingOrSupersededStatus(historyItem, "中转", "待补发");
        }
        else if (delivery.LanTargetCount == 0 && _relayClient is null)
        {
            ApplyPendingOrSupersededStatus(historyItem, "本地", "待补发");
        }
        else
        {
            ApplyPendingOrSupersededStatus(historyItem, "离线", "待补发");
        }
    }

    public IReadOnlyList<FileTargetDevice> GetOnlineFileTargets() => BuildOnlineFileTargets();

    public Task<string?> SendFileAsync(string localFilePath, string? targetDeviceId = null, string? targetDeviceName = null)
    {
        if (_disposed || _fileTransferManager is null)
            return Task.FromResult<string?>("同步服务已停止");
        return _fileTransferManager.SendFileAsync(localFilePath, targetDeviceId, targetDeviceName);
    }

    private List<FileTargetDevice> BuildOnlineFileTargets()
    {
        var merged = new Dictionary<string, FileTargetDevice>(StringComparer.Ordinal);

        if (_lanServer is not null)
        {
            foreach (var peer in _lanServer.GetConnectedPeers())
            {
                if (string.Equals(peer.DeviceId, _settings.DeviceId, StringComparison.Ordinal)) continue;
                merged[peer.DeviceId] = new FileTargetDevice(
                    peer.DeviceId,
                    string.IsNullOrWhiteSpace(peer.DeviceName) ? peer.DeviceId : peer.DeviceName,
                    string.IsNullOrWhiteSpace(peer.Platform) ? ProtocolConstants.PlatformAndroid : peer.Platform,
                    HasLan: true,
                    HasRelay: false);
            }
        }

        foreach (var (peerId, client) in _outboundLanPeers)
        {
            if (!client.IsReady || string.Equals(peerId, _settings.DeviceId, StringComparison.Ordinal)) continue;
            var peerInfo = client.Peers.FirstOrDefault(p => string.Equals(p.DeviceId, peerId, StringComparison.Ordinal))
                           ?? client.Peers.FirstOrDefault();
            _discoveredLanDevices.TryGetValue(peerId, out var disc);
            var name = !string.IsNullOrWhiteSpace(peerInfo?.DeviceName)
                ? peerInfo.DeviceName
                : !string.IsNullOrWhiteSpace(disc?.DeviceName)
                    ? disc.DeviceName
                    : peerId;
            var platform = !string.IsNullOrWhiteSpace(peerInfo?.Platform)
                ? peerInfo.Platform
                : !string.IsNullOrWhiteSpace(disc?.Platform)
                    ? disc.Platform
                    : ProtocolConstants.PlatformWindows;
            merged[peerId] = new FileTargetDevice(peerId, name, platform, HasLan: true, HasRelay: false);
        }

        if (_relayClient is { IsReady: true } relay)
        {
            foreach (var peer in relay.Peers)
            {
                if (string.Equals(peer.DeviceId, _settings.DeviceId, StringComparison.Ordinal)) continue;
                var name = string.IsNullOrWhiteSpace(peer.DeviceName) ? peer.DeviceId : peer.DeviceName;
                var platform = string.IsNullOrWhiteSpace(peer.Platform) ? ProtocolConstants.PlatformAndroid : peer.Platform;
                if (merged.TryGetValue(peer.DeviceId, out var existing))
                {
                    merged[peer.DeviceId] = existing with
                    {
                        DeviceName = string.Equals(existing.DeviceName, existing.DeviceId, StringComparison.Ordinal) ? name : existing.DeviceName,
                        HasRelay = true
                    };
                }
                else
                {
                    merged[peer.DeviceId] = new FileTargetDevice(peer.DeviceId, name, platform, HasLan: false, HasRelay: true);
                }
            }
        }

        return merged.Values
            .OrderByDescending(d => d.HasLan)
            .ThenBy(d => d.DeviceName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public void PauseFileTransfer(string transferId)
    {
        _fileTransferManager?.PauseTransfer(transferId);
    }

    public Task<string?> ResumeFileTransferAsync(FileTransferItem item)
    {
        return _fileTransferManager is not null
            ? _fileTransferManager.ResumeTransferAsync(item.EventId, item)
            : Task.FromResult<string?>("同步服务尚未就绪");
    }

    public void DeletePartialForFileTransfer(string? resumeKey, string? uiEventId = null)
    {
        _fileTransferManager?.DeletePartialForRecord(resumeKey, uiEventId);
    }

    public void CancelFileTransfer(string transferId, FileTransferItem? fallbackItem = null)
    {
        _fileTransferManager?.CancelTransfer(transferId, fallbackItem);
    }

    private sealed record DeliveryResult(int LanTargetCount, int AckedLanCount, bool SentToRelay, int RelayPeerCount);

    private async Task<DeliveryResult> DeliverEnvelopeAsync(EncryptedBlobEnvelope envelope, string kind)
    {
        var eventId = envelope.EventId;
        var lanTargets = GetLanSendTargets();
        var lanPeerIds = lanTargets.Select(t => t.DeviceId).ToHashSet(StringComparer.Ordinal);
        var ackTasks = new Dictionary<string, Task<bool>>(StringComparer.Ordinal);

        foreach (var target in lanTargets)
        {
            var ackKey = $"{eventId}|{target.DeviceId}";
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingAcks[ackKey] = tcs;
            ackTasks[target.DeviceId] = tcs.Task;

            _ = Task.Run(async () =>
            {
                var ok = await target.SendAsync(envelope, CancellationToken.None).ConfigureAwait(false);
                if (!ok && _pendingAcks.TryRemove(ackKey, out var pending))
                    pending.TrySetResult(false);
            });
        }

        var relay = _relayClient;
        var relayReady = relay is { IsReady: true };
        var relayPeerIds = (relay?.Peers ?? []).Select(p => p.DeviceId).ToHashSet(StringComparer.Ordinal);
        var hasNonLanPeers = relayPeerIds.Any(id => !lanPeerIds.Contains(id));
        var sentToRelay = false;

        var shouldSendRelayNow = kind == ProtocolConstants.KindFile
            ? relayReady && hasNonLanPeers
            : relayReady && (lanPeerIds.Count == 0 || hasNonLanPeers);

        if (shouldSendRelayNow)
        {
            sentToRelay = await relay!.SendEnvelopeAsync(
                envelope,
                excludeDeviceIds: lanPeerIds.Count > 0 ? lanPeerIds.ToList() : null,
                isBackfill: false,
                CancellationToken.None).ConfigureAwait(false);
        }

        var ackedLanPeers = new HashSet<string>(StringComparer.Ordinal);
        if (ackTasks.Count > 0)
        {
            var timeoutMs = kind switch
            {
                ProtocolConstants.KindFile => ProtocolConstants.LanAckFallbackFileTimeoutMs,
                ProtocolConstants.KindImage => ProtocolConstants.LanAckFallbackImageTimeoutMs,
                _ => ProtocolConstants.LanAckFallbackTextTimeoutMs
            };

            using var waitCts = new CancellationTokenSource(timeoutMs);
            var waitAll = Task.WhenAll(ackTasks.Values);
            try
            {
                await waitAll.WaitAsync(waitCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Timeout: inspect which LAN peers actually ACKed.
            }

            foreach (var (peerId, task) in ackTasks)
            {
                _pendingAcks.TryRemove($"{eventId}|{peerId}", out _);
                if (task.IsCompletedSuccessfully && task.Result)
                    ackedLanPeers.Add(peerId);
            }

            var failedLanPeers = lanPeerIds.Where(id => !ackedLanPeers.Contains(id)).ToList();
            foreach (var failedId in failedLanPeers)
                _lanServer?.ProbePeerLiveness(failedId);
            if (failedLanPeers.Count > 0 && _relayClient is { IsReady: true } fallbackRelay)
            {
                var fallbackOk = await fallbackRelay.SendEnvelopeAsync(
                    envelope,
                    excludeDeviceIds: ackedLanPeers.Count > 0 ? ackedLanPeers.ToList() : null,
                    isBackfill: false,
                    CancellationToken.None).ConfigureAwait(false);
                sentToRelay |= fallbackOk;
            }
        }

        return new DeliveryResult(lanTargets.Count, ackedLanPeers.Count, sentToRelay, relayPeerIds.Count);
    }

    private async Task HandleIncomingEnvelopeAsync(
        EncryptedBlobEnvelope envelope,
        string transportLabel,
        Func<AckMessage, CancellationToken, Task> sendAck)
    {
        if (_disposed) return;
        var isFile = string.Equals(envelope.Kind, ProtocolConstants.KindFile, StringComparison.Ordinal);
        if (!isFile && !_syncEnabled) return;
        if (string.Equals(envelope.SenderId, _settings.DeviceId, StringComparison.Ordinal)) return;
        if (string.Equals(transportLabel, "中转", StringComparison.Ordinal))
            _lanServer?.ProbePeerLiveness(envelope.SenderId);
        if (!_dedup.TryMarkSeen(envelope.EventId)) return;

        try
        {
            var payload = SyncCrypto.DecryptEnvelope(_keys, envelope);

            try
            {
                await sendAck(
                    AckMessage.Create(payload.EventId, _settings.DeviceId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // ACK send failure should not block applying payload locally.
            }

            if (string.Equals(payload.Kind, ProtocolConstants.KindFile, StringComparison.Ordinal))
            {
                var savedPath = FileSaveHelper.SaveIncomingFile(_settings.FileDownloadDir, payload.FileName, payload.Data);
                var fileItem = new FileTransferItem(
                    payload.EventId,
                    DateTime.Now,
                    isIncoming: true,
                    Path.GetFileName(savedPath),
                    payload.Mime,
                    payload.SenderName,
                    savedPath,
                    payload.Data.Length,
                    transportLabel,
                    "已保存");
                FileTransferAdded?.Invoke(fileItem);
                RemoteFileReceived?.Invoke(fileItem);
                return;
            }

            UpdateLatestEnvelope(envelope);

            string? cachedImgPath = null;
            if (payload.Kind == ProtocolConstants.KindImage)
                cachedImgPath = ImageCacheHelper.SaveImage(payload.EventId, payload.Mime, payload.Data);

            var receivedMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var rich = payload.Kind == ProtocolConstants.KindText ? payload.GetRichText() : null;
            var preview = payload.Kind == ProtocolConstants.KindImage
                ? $"[图片 {payload.Data.Length / 1024.0:F0} KB]"
                : HistoryDatabase.TruncatePreview(rich?.Text);
            var contentSha = payload.Kind == ProtocolConstants.KindImage
                ? payload.Sha256Hex
                : SyncCrypto.Sha256Hex(rich?.Text ?? string.Empty);

            var insertRes = _historyDb.InsertOrPromote(
                eventId: payload.EventId,
                timeMs: receivedMs,
                isIncoming: true,
                kind: payload.Kind,
                mime: payload.Mime,
                senderName: payload.SenderName,
                previewText: preview,
                fullText: rich?.Text,
                htmlContent: rich?.Html,
                rtfContent: rich?.Rtf,
                imageFilePath: cachedImgPath,
                byteSize: payload.Data.Length,
                transportLabel: transportLabel,
                statusLabel: "已同步",
                contentSha: contentSha);

            HistoryAdded?.Invoke(new SyncHistoryItem(
                payload.EventId,
                DateTimeOffset.FromUnixTimeMilliseconds(receivedMs).LocalDateTime,
                isIncoming: true,
                payload.Kind,
                payload.Mime,
                payload.SenderName,
                preview,
                cachedImgPath,
                payload.Data.Length,
                transportLabel,
                "已同步",
                isError: false,
                isPendingBackfill: false,
                hasHtml: !string.IsNullOrWhiteSpace(rich?.Html),
                hasRtf: !string.IsNullOrWhiteSpace(rich?.Rtf)), insertRes.ReplacedEventIds);

            RemoteClipboardArrived?.Invoke(payload, transportLabel);
        }
        catch (Exception ex)
        {
            AppLogger.Error("SyncEngine", $"Incoming envelope failed (event={envelope.EventId}, kind={envelope.Kind}, transport={transportLabel})", ex);
            if (isFile)
            {
                FileTransferAdded?.Invoke(new FileTransferItem(
                    envelope.EventId,
                    DateTime.Now,
                    isIncoming: true,
                    "接收文件失败",
                    string.Empty,
                    envelope.SenderId,
                    string.Empty,
                    envelope.CiphertextAndTag.Length,
                    transportLabel,
                    $"失败: {ex.Message}",
                    isError: true));
                return;
            }

            var errMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var errPreview = HistoryDatabase.TruncatePreview($"解密/校验失败: {ex.Message}");
            _historyDb.Insert(
                eventId: envelope.EventId,
                timeMs: errMs,
                isIncoming: true,
                kind: envelope.Kind,
                mime: string.Empty,
                senderName: envelope.SenderId,
                previewText: errPreview,
                fullText: null,
                htmlContent: null,
                rtfContent: null,
                imageFilePath: null,
                byteSize: envelope.CiphertextAndTag.Length,
                transportLabel: transportLabel,
                statusLabel: "失败",
                isError: true,
                deduplicateUnpinned: false);

            HistoryAdded?.Invoke(new SyncHistoryItem(
                envelope.EventId,
                DateTimeOffset.FromUnixTimeMilliseconds(errMs).LocalDateTime,
                isIncoming: true,
                envelope.Kind,
                string.Empty,
                envelope.SenderId,
                errPreview,
                null,
                envelope.CiphertextAndTag.Length,
                transportLabel,
                "失败",
                isError: true), Array.Empty<string>());
        }
    }

    private async Task HandleAuthenticatedAsync(ManagedWsClient client, AuthOkMessage authOk, bool isLanDirect, string transportLabel)
    {
        if (!_syncEnabled) return;

        var remoteLatest = authOk.LatestMeta;
        var localLatest = GetLatestEnvelope();

        // Latest-1 reconnect backfill rule
        if (remoteLatest is not null &&
            !string.Equals(remoteLatest.SenderId, _settings.DeviceId, StringComparison.Ordinal) &&
            !_dedup.HasSeen(remoteLatest.EventId) &&
            (localLatest is null || remoteLatest.Ts > localLatest.Ts))
        {
            await client.SendControlAsync(PullLatestMessage.Create(remoteLatest.EventId), CancellationToken.None).ConfigureAwait(false);
            return;
        }

        // If our local latest copy is newer (copied while offline within 30 min), push latest 1 to catch peer/relay up
        if (localLatest is not null &&
            string.Equals(localLatest.SenderId, _settings.DeviceId, StringComparison.Ordinal) &&
            (remoteLatest is null || localLatest.Ts > remoteLatest.Ts))
        {
            if (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - localLatest.Ts <= 30 * 60 * 1000)
            {
                var sent = await client.SendEnvelopeAsync(localLatest, excludeDeviceIds: null, isBackfill: false, CancellationToken.None).ConfigureAwait(false);
                if (sent)
                {
                    var hasOnlinePeer = isLanDirect || (authOk.Peers?.Count ?? 0) > 0;
                    if (hasOnlinePeer)
                        ResolvePendingBackfill(localLatest.EventId, transportLabel, "已同步", isError: false, keepPending: false);
                    else
                        ResolvePendingBackfill(localLatest.EventId, "中转", "待补发", isError: false, keepPending: true);
                }
            }
            else
            {
                ResolvePendingBackfill(localLatest.EventId, null, "未同步", isError: true, keepPending: false);
            }
        }
    }

    public async Task ScanLanDevicesAsync(CancellationToken ct = default)
    {
        if (_disposed || _udpDiscovery is null) return;
        PruneStaleDiscoveredDevices();
        EmitDiscoveredDevices();
        await _udpDiscovery.ScanLanNowAsync(ct).ConfigureAwait(false);
        try { await Task.Delay(700, ct).ConfigureAwait(false); } catch (OperationCanceledException) { }
        PruneStaleDiscoveredDevices();
        EmitDiscoveredDevices();
    }

    public IReadOnlyList<DiscoveredLanDevice> GetDiscoveredDevicesSnapshot()
    {
        var connectedInbound = _lanServer?.GetConnectedPeers() ?? [];
        var connectedIds = GetConnectedLanPeerIds();
        var merged = new Dictionary<string, DiscoveredLanDevice>(StringComparer.Ordinal);

        foreach (var kv in _discoveredLanDevices)
        {
            var dev = kv.Value;
            var isSameGroup = dev.IsSameGroup ||
                _sameGroupLanDeviceIds.ContainsKey(dev.DeviceId) ||
                string.Equals(dev.GroupId, _keys.GroupId, StringComparison.OrdinalIgnoreCase);
            merged[kv.Key] = dev with
            {
                IsSameGroup = isSameGroup,
                IsConnected = connectedIds.Contains(dev.DeviceId)
            };
        }

        foreach (var peer in connectedInbound)
        {
            if (merged.TryGetValue(peer.DeviceId, out var existing))
            {
                merged[peer.DeviceId] = existing with { IsConnected = true, IsSameGroup = true };
            }
            else
            {
                merged[peer.DeviceId] = new DiscoveredLanDevice(
                    peer.DeviceId,
                    peer.DeviceName,
                    peer.Platform,
                    peer.RemoteIp,
                    0,
                    _keys.GroupId,
                    IsSameGroup: true,
                    IsConnected: true,
                    DateTimeOffset.UtcNow);
            }
        }

        return merged.Values
            .OrderByDescending(d => d.IsConnected)
            .ThenByDescending(d => d.IsSameGroup)
            .ThenByDescending(d => d.WsPort > 0)
            .ThenBy(d => d.DeviceName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    internal static Uri? BuildLanWsUri(string host, int wsPort)
    {
        if (wsPort is <= 0 or > 65535 || string.IsNullOrWhiteSpace(host))
            return null;
        var trimmed = host.Trim();
        var formattedHost = trimmed.Contains(':') && !trimmed.StartsWith('[')
            ? $"[{trimmed}]"
            : trimmed;
        return Uri.TryCreate($"ws://{formattedHost}:{wsPort}/ws", UriKind.Absolute, out var uri)
            ? uri
            : null;
    }

    internal static bool IsSameEndpoint(Uri a, Uri b) =>
        Uri.Compare(a, b, UriComponents.HostAndPort | UriComponents.Path, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0;

    public void ConnectOutboundLanPeer(string deviceId, string host, int wsPort)
    {
        if (_disposed || string.IsNullOrWhiteSpace(deviceId)) return;
        var uri = BuildLanWsUri(host, wsPort);
        if (uri is null) return;

        if (_outboundLanPeers.TryGetValue(deviceId, out var fastExisting) && IsSameEndpoint(fastExisting.Endpoint, uri))
        {
            fastExisting.TriggerImmediateReconnect();
            return;
        }

        var client = new ManagedWsClient(
            uri,
            _keys,
            _settings.DeviceId,
            _settings.DeviceName,
            isLanDirect: true,
            relayToken: null,
            GetLatestMetaTuple);

        var channelId = $"lan-out:{deviceId}";
        client.StateChanged += (_, _) =>
        {
            if (_outboundLanPeers.TryGetValue(deviceId, out var cur) && !ReferenceEquals(cur, client)) return;
            EmitStatus();
            EmitDiscoveredDevices();
        };
        client.SessionDisconnected += () =>
        {
            if (_outboundLanPeers.TryGetValue(deviceId, out var cur) && !ReferenceEquals(cur, client)) return;
            _fileTransferManager?.OnChannelDisconnected(channelId);
            EmitDiscoveredDevices();
        };
        client.AckReceived += ack =>
        {
            if (_outboundLanPeers.TryGetValue(deviceId, out var cur) && !ReferenceEquals(cur, client)) return;
            HandleAck(ack, "局域网");
        };
        client.DeleteItemReceived += del =>
        {
            if (_outboundLanPeers.TryGetValue(deviceId, out var cur) && !ReferenceEquals(cur, client)) return;
            _ = HandleRemoteDeleteItemAsync(del, excludeLanPeerId: deviceId);
        };
        client.DeleteItemsReceived += batch =>
        {
            if (_outboundLanPeers.TryGetValue(deviceId, out var cur) && !ReferenceEquals(cur, client)) return;
            _ = HandleRemoteDeleteItemsAsync(batch, excludeLanPeerId: deviceId);
        };
        client.Authenticated += authOk =>
        {
            if (_outboundLanPeers.TryGetValue(deviceId, out var cur) && !ReferenceEquals(cur, client)) return;
            _ = HandleAuthenticatedAsync(client, authOk, isLanDirect: true, transportLabel: "局域网");
        };
        client.EnvelopeReceived += env =>
        {
            if (_outboundLanPeers.TryGetValue(deviceId, out var cur) && !ReferenceEquals(cur, client)) return;
            _ = HandleIncomingEnvelopeAsync(env, "局域网", (ack, ct) => client.SendControlAsync(ack, ct));
        };
        client.FileOfferReceived += offer =>
        {
            if (_outboundLanPeers.TryGetValue(deviceId, out var cur) && !ReferenceEquals(cur, client)) return;
            var ch = new StreamTransportChannel(
                channelId,
                "局域网",
                StreamTransportKind.Lan,
                [deviceId],
                client.SendTextRawAsync,
                client.SendBinaryFrameAsync);
            _fileTransferManager?.HandleIncomingOffer(offer, ch);
        };
        client.FileChunkReceived += frame =>
        {
            if (_outboundLanPeers.TryGetValue(deviceId, out var cur) && !ReferenceEquals(cur, client)) return;
            _fileTransferManager?.HandleIncomingChunk(frame);
        };
        client.FileDoneReceived += done =>
        {
            if (_outboundLanPeers.TryGetValue(deviceId, out var cur) && !ReferenceEquals(cur, client)) return;
            _fileTransferManager?.HandleIncomingDone(done);
        };
        client.FileAckReceived += ack =>
        {
            if (_outboundLanPeers.TryGetValue(deviceId, out var cur) && !ReferenceEquals(cur, client)) return;
            _fileTransferManager?.HandleIncomingAck(ack, channelId);
        };
        client.FileCancelReceived += cancel =>
        {
            if (_outboundLanPeers.TryGetValue(deviceId, out var cur) && !ReferenceEquals(cur, client)) return;
            _fileTransferManager?.HandleIncomingCancel(cancel);
        };

        ManagedWsClient? replaced = null;
        while (true)
        {
            if (_disposed)
            {
                _ = DisposeClientQuietlyAsync(client);
                return;
            }
            if (_outboundLanPeers.TryGetValue(deviceId, out var existing))
            {
                if (IsSameEndpoint(existing.Endpoint, uri))
                {
                    _ = DisposeClientQuietlyAsync(client);
                    existing.TriggerImmediateReconnect();
                    return;
                }
                if (_outboundLanPeers.TryUpdate(deviceId, client, existing))
                {
                    replaced = existing;
                    break;
                }
            }
            else if (_outboundLanPeers.TryAdd(deviceId, client))
            {
                break;
            }
        }

        if (replaced is not null)
        {
            AppLogger.Info("LAN", $"Outbound LAN peer {deviceId} endpoint changed: {replaced.Endpoint} -> {uri}; replacing client.");
            _ = DisposeClientQuietlyAsync(replaced);
        }

        client.Start();
        EmitStatus();
        EmitDiscoveredDevices();
    }

    private static async Task DisposeClientQuietlyAsync(ManagedWsClient client)
    {
        try
        {
            await client.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("LAN", $"Error disposing replaced outbound LAN client ({client.Endpoint}): {ex.Message}");
        }
    }

    public async Task DisconnectLanDeviceAsync(string deviceId)
    {
        if (_outboundLanPeers.TryRemove(deviceId, out var outbound))
        {
            await outbound.DisposeAsync().ConfigureAwait(false);
        }

        if (_lanServer is not null)
        {
            await _lanServer.DisconnectPeerAsync(deviceId).ConfigureAwait(false);
        }

        EmitStatus();
        EmitDiscoveredDevices();
    }

    private void OnSignedLanPeerDiscovered(IPAddress ip, LanDiscoveryPacket packet)
    {
        if (string.Equals(packet.DeviceId, _settings.DeviceId, StringComparison.Ordinal)) return;
        _sameGroupLanDeviceIds[packet.DeviceId] = 1;
        if (_outboundLanPeers.TryGetValue(packet.DeviceId, out var outbound))
        {
            var discoveredUri = BuildLanWsUri(ip.ToString(), packet.WsPort);
            if (!outbound.IsReady && discoveredUri is not null && !IsSameEndpoint(outbound.Endpoint, discoveredUri))
            {
                ConnectOutboundLanPeer(packet.DeviceId, ip.ToString(), packet.WsPort);
            }
            else
            {
                outbound.WakeIfNotReady();
            }
        }
        UpsertDiscoveredLanDevice(ip, packet, isVerifiedSameGroup: true);
    }

    private void OnOpenLanPeerDiscovered(IPAddress ip, LanDiscoveryPacket packet)
    {
        if (string.Equals(packet.DeviceId, _settings.DeviceId, StringComparison.Ordinal)) return;
        var legacySameGroup = !string.IsNullOrWhiteSpace(packet.GroupId) &&
                              string.Equals(packet.GroupId, _keys.GroupId, StringComparison.OrdinalIgnoreCase);
        var isSameGroup = legacySameGroup || _sameGroupLanDeviceIds.ContainsKey(packet.DeviceId);
        UpsertDiscoveredLanDevice(ip, packet, isVerifiedSameGroup: isSameGroup);
    }

    private void UpsertDiscoveredLanDevice(IPAddress ip, LanDiscoveryPacket packet, bool isVerifiedSameGroup)
    {
        var host = ip.ToString();
        var isConnected = GetConnectedLanPeerIds().Contains(packet.DeviceId);
        _discoveredLanDevices.TryGetValue(packet.DeviceId, out var existing);

        var roomName = !string.IsNullOrWhiteSpace(packet.RoomName) ? packet.RoomName.Trim() : existing?.RoomName;
        var publicRoomId = !string.IsNullOrWhiteSpace(packet.PublicRoomId) ? packet.PublicRoomId.Trim() : existing?.PublicRoomId;
        var peerCount = packet.PeerCount is > 0 ? packet.PeerCount.Value : (existing?.PeerCount ?? 1);

        var resolvedGroupId = !string.IsNullOrWhiteSpace(packet.GroupId)
            ? packet.GroupId
            : (existing?.GroupId ?? string.Empty);

        _discoveredLanDevices[packet.DeviceId] = new DiscoveredLanDevice(
            packet.DeviceId,
            string.IsNullOrWhiteSpace(packet.DeviceName) ? packet.DeviceId : packet.DeviceName.Trim(),
            string.IsNullOrWhiteSpace(packet.Platform) ? ProtocolConstants.PlatformWindows : packet.Platform.Trim().ToLowerInvariant(),
            host,
            packet.WsPort,
            resolvedGroupId,
            isVerifiedSameGroup || (existing?.IsSameGroup ?? false),
            isConnected,
            DateTimeOffset.UtcNow,
            roomName,
            publicRoomId,
            peerCount);

        EmitDiscoveredDevices();
        EmitLobbyRooms();
    }

    private void PruneStaleDiscoveredDevices()
    {
        var connected = GetConnectedLanPeerIds();
        var cutoff = DateTimeOffset.UtcNow.AddSeconds(-60);
        foreach (var kv in _discoveredLanDevices)
        {
            if (!connected.Contains(kv.Key) && kv.Value.LastSeenUtc < cutoff)
                _discoveredLanDevices.TryRemove(kv.Key, out _);
        }
    }

    private void EmitDiscoveredDevices() =>
        DiscoveredDevicesChanged?.Invoke(GetDiscoveredDevicesSnapshot());

    private void EmitLobbyRooms() =>
        LobbyRoomsChanged?.Invoke(GetLobbyRoomsSnapshot(), _relayLobbyNotice);

    private void HandleAck(AckMessage ack, string transportLabel)
    {
        var key = $"{ack.EventId}|{ack.ReceiverId}";
        if (_pendingAcks.TryRemove(key, out var tcs))
            tcs.TrySetResult(true);
        ResolvePendingBackfill(ack.EventId, transportLabel, "已同步", isError: false, keepPending: false);
    }

    private HashSet<string> GetConnectedLanPeerIds()
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        if (_lanServer is not null)
        {
            foreach (var p in _lanServer.GetConnectedPeers())
                ids.Add(p.DeviceId);
        }
        foreach (var kv in _outboundLanPeers)
        {
            if (kv.Value.IsReady)
                ids.Add(kv.Key);
        }
        return ids;
    }

    private List<(string DeviceId, Func<EncryptedBlobEnvelope, CancellationToken, Task<bool>> SendAsync)> GetLanSendTargets()
    {
        var targets = new List<(string, Func<EncryptedBlobEnvelope, CancellationToken, Task<bool>>)>();
        var added = new HashSet<string>(StringComparer.Ordinal);

        if (_lanServer is not null)
        {
            foreach (var peer in _lanServer.GetConnectedPeers())
            {
                if (!added.Add(peer.DeviceId)) continue;
                var conn = peer.Connection;
                targets.Add((peer.DeviceId, async (env, ct) =>
                {
                    try
                    {
                        foreach (var frame in BinaryChunkCodec.SplitIntoFrames(env))
                            await conn.SendBinaryAsync(frame, ct).ConfigureAwait(false);
                        return true;
                    }
                    catch { return false; }
                }));
            }
        }

        foreach (var (peerId, client) in _outboundLanPeers)
        {
            if (!client.IsReady || !added.Add(peerId)) continue;
            targets.Add((peerId, (env, ct) => client.SendEnvelopeAsync(env, null, false, ct)));
        }

        return targets;
    }

    private List<StreamTransportChannel> GetLanStreamChannels()
    {
        var channels = new List<StreamTransportChannel>();
        var added = new HashSet<string>(StringComparer.Ordinal);

        if (_lanServer is not null)
        {
            foreach (var peer in _lanServer.GetConnectedPeers())
            {
                if (!added.Add(peer.DeviceId)) continue;
                var conn = peer.Connection;
                channels.Add(new StreamTransportChannel(
                    $"lan-in:{peer.DeviceId}",
                    "局域网",
                    StreamTransportKind.Lan,
                    [peer.DeviceId],
                    async (text, ct) => { try { await conn.SendTextAsync(text, ct).ConfigureAwait(false); return true; } catch { return false; } },
                    async (bin, ct) => { try { await conn.SendBinaryAsync(bin, ct).ConfigureAwait(false); return true; } catch { return false; } }));
            }
        }

        foreach (var (peerId, client) in _outboundLanPeers)
        {
            if (!client.IsReady || !added.Add(peerId)) continue;
            channels.Add(new StreamTransportChannel(
                $"lan-out:{peerId}",
                "局域网",
                StreamTransportKind.Lan,
                [peerId],
                client.SendTextRawAsync,
                client.SendBinaryFrameAsync));
        }

        return channels;
    }

    private StreamTransportChannel? GetRelayStreamChannel()
    {
        if (_relayClient is not { IsReady: true } relay) return null;
        var peerIds = relay.Peers.Select(p => p.DeviceId).ToList();
        return new StreamTransportChannel(
            "relay",
            "中转",
            StreamTransportKind.Relay,
            peerIds,
            relay.SendTextRawAsync,
            relay.SendBinaryFrameAsync);
    }

    private EncryptedBlobEnvelope? GetLatestEnvelope()
    {
        lock (_latestGate) return _latestEnvelope;
    }

    private (string? EventId, long Ts) GetLatestMetaTuple()
    {
        lock (_latestGate) return (_latestEnvelope?.EventId, _latestEnvelope?.Ts ?? 0);
    }

    private static string SupersededStatusFor(string transportLabel) => "未同步";

    private void UpdateHistoryItemStatus(
        SyncHistoryItem item,
        string transportLabel,
        string statusLabel,
        bool isError,
        bool isPendingBackfill)
    {
        item.TransportLabel = transportLabel;
        item.StatusLabel = statusLabel;
        item.IsError = isError;
        item.IsPendingBackfill = isPendingBackfill;
        _historyDb.UpdateStatus(item.EventId, transportLabel, statusLabel, isError, isPendingBackfill);
        HistoryStatusUpdated?.Invoke(item.EventId, transportLabel, statusLabel, isError, isPendingBackfill);
    }

    private void ApplyPendingOrSupersededStatus(SyncHistoryItem item, string transportLabel, string pendingStatus)
    {
        SyncHistoryItem? previousPending = null;
        bool isStillLatest;
        lock (_latestGate)
        {
            isStillLatest = _latestEnvelope is not null &&
                            string.Equals(_latestEnvelope.EventId, item.EventId, StringComparison.Ordinal);
            if (isStillLatest)
            {
                if (_pendingBackfillItem is not null &&
                    !string.Equals(_pendingBackfillItem.EventId, item.EventId, StringComparison.Ordinal))
                {
                    previousPending = _pendingBackfillItem;
                }
                _pendingBackfillItem = item;
            }
        }

        if (previousPending is not null)
        {
            UpdateHistoryItemStatus(
                previousPending,
                previousPending.TransportLabel,
                SupersededStatusFor(previousPending.TransportLabel),
                isError: true,
                isPendingBackfill: false);
        }

        if (isStillLatest)
            UpdateHistoryItemStatus(item, transportLabel, pendingStatus, isError: false, isPendingBackfill: true);
        else
            UpdateHistoryItemStatus(item, transportLabel, SupersededStatusFor(transportLabel), isError: true, isPendingBackfill: false);
    }

    private void ResolvePendingBackfill(string eventId, string? transportLabel, string statusLabel, bool isError, bool keepPending)
    {
        SyncHistoryItem? target = null;
        lock (_latestGate)
        {
            if (_pendingBackfillItem is not null &&
                string.Equals(_pendingBackfillItem.EventId, eventId, StringComparison.Ordinal))
            {
                target = _pendingBackfillItem;
                if (!keepPending) _pendingBackfillItem = null;
            }
        }

        if (target is null) return;
        var nextTransport = !string.IsNullOrEmpty(transportLabel) ? transportLabel : target.TransportLabel;
        UpdateHistoryItemStatus(target, nextTransport, statusLabel, isError, keepPending);
    }

    private void UpdateLatestEnvelope(EncryptedBlobEnvelope env)
    {
        SyncHistoryItem? superseded = null;
        lock (_latestGate)
        {
            if (_latestEnvelope is null || env.Ts >= _latestEnvelope.Ts)
            {
                _latestEnvelope = env;
                if (_pendingBackfillItem is not null &&
                    !string.Equals(_pendingBackfillItem.EventId, env.EventId, StringComparison.Ordinal))
                {
                    superseded = _pendingBackfillItem;
                    _pendingBackfillItem = null;
                }
            }
        }

        if (superseded is not null)
        {
            UpdateHistoryItemStatus(
                superseded,
                superseded.TransportLabel,
                SupersededStatusFor(superseded.TransportLabel),
                isError: true,
                isPendingBackfill: false);
        }
    }

    private IReadOnlyList<string> ResolveActiveStunServers()
    {
        Uri? relayUri = null;
        if (!string.IsNullOrWhiteSpace(_settings.EffectiveRelayUrl))
            Uri.TryCreate(_settings.EffectiveRelayUrl, UriKind.Absolute, out relayUri);
        return P2pDataChannelCodec.ResolveStunServers(_settings.CustomStunServers, relayUri, _relayClient?.AdvertisedStunPort);
    }

    private bool RelayPeerSupportsP2p(string peerId)
    {
        var peers = _relayClient?.Peers;
        if (peers is null) return false;
        foreach (var p in peers)
        {
            if (string.Equals(p.DeviceId, peerId, StringComparison.Ordinal))
                return p.SupportsCapability(ProtocolConstants.CapabilityP2pV1);
        }
        return false;
    }

    private Task<bool> SendP2pSignalViaRelayAsync(P2pSignalMessage signal, CancellationToken ct)
    {
        var relay = _relayClient;
        return relay is { IsReady: true }
            ? relay.SendP2pSignalAsync(signal, ct)
            : Task.FromResult(false);
    }

    private void OnOsNetworkChanged(object? sender, EventArgs e)
    {
        _p2pManager?.InvalidateIdleSessions("os_network_changed");
        TriggerReconnectNow();
    }
    private void OnOsNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        if (e.IsAvailable)
        {
            _p2pManager?.InvalidateIdleSessions("os_network_available");
            TriggerReconnectNow();
        }
        else
        {
            _p2pManager?.InvalidateAll("os_network_unavailable");
            EmitStatus();
        }
    }
    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
        {
            _p2pManager?.InvalidateAll("os_power_resume");
            TriggerReconnectNow();
        }
    }

    private void EmitStatus() => StatusChanged?.Invoke(GetStatusSnapshot());

    private static string CollapsePreview(string text)
    {
        var singleLine = text.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ').Trim();
        return singleLine.Length <= 80 ? singleLine : singleLine[..80] + "…";
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _initialConnectSettledTcs.TrySetResult(false);

        NetworkChange.NetworkAddressChanged -= OnOsNetworkChanged;
        NetworkChange.NetworkAvailabilityChanged -= OnOsNetworkAvailabilityChanged;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;

        if (_fileTransferManager is not null) await _fileTransferManager.DisposeAsync().ConfigureAwait(false);
        if (_p2pManager is not null) await _p2pManager.DisposeAsync().ConfigureAwait(false);
        if (_udpDiscovery is not null) await _udpDiscovery.DisposeAsync().ConfigureAwait(false);
        if (_lanServer is not null) await _lanServer.DisposeAsync().ConfigureAwait(false);
        if (_relayClient is not null) await _relayClient.DisposeAsync().ConfigureAwait(false);
        foreach (var peer in _outboundLanPeers.Values)
            await peer.DisposeAsync().ConfigureAwait(false);
        _outboundLanPeers.Clear();
    }
}
