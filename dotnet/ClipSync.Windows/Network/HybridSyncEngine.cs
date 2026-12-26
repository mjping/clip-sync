using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using ClipSync.Protocol.Crypto;
using ClipSync.Protocol.Discovery;
using ClipSync.Protocol.Sync;
using ClipSync.Protocol.Wire;
using ClipSync.Windows.Clipboard;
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

public sealed record SyncStatusSnapshot(
    TrayStatusLevel Level,
    string SummaryText,
    string DetailText,
    string GroupId,
    string? LanEndpoint);

public sealed class HybridSyncEngine : IAsyncDisposable
{
    private readonly AppSettings _settings;
    private readonly DerivedKeys _keys;
    private readonly DeduplicationCache _dedup = new(256);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> _pendingAcks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ManagedWsClient> _outboundLanPeers = new(StringComparer.Ordinal);
    private readonly Lock _latestGate = new();

    private LanWsServer? _lanServer;
    private LanUdpDiscovery? _udpDiscovery;
    private ManagedWsClient? _relayClient;
    private EncryptedBlobEnvelope? _latestEnvelope;
    private bool _syncEnabled;
    private bool _disposed;

    public DerivedKeys Keys => _keys;
    public bool SyncEnabled => _syncEnabled;

    public event Action<SyncStatusSnapshot>? StatusChanged;
    public event Action<ClipboardPayload, string>? RemoteClipboardArrived;
    public event Action<SyncHistoryItem>? HistoryAdded;
    public event Action<FileTransferItem>? FileTransferAdded;
    public event Action<FileTransferItem>? RemoteFileReceived;

    public HybridSyncEngine(AppSettings settings)
    {
        _settings = settings;
        _keys = SyncCrypto.DeriveKeys(settings.SyncKey);
        _syncEnabled = settings.SyncEnabled;
    }

    public void Start()
    {
        _lanServer = new LanWsServer(
            _settings.LanWsPort,
            _settings.DeviceId,
            _settings.DeviceName,
            _keys,
            GetLatestEnvelope);
        _lanServer.PeersChanged += EmitStatus;
        _lanServer.AckReceived += HandleAck;
        _lanServer.EnvelopeReceived += (env, peerId, replyAck) =>
            _ = HandleIncomingEnvelopeAsync(env, "局域网", replyAck);
        _lanServer.Start();

        _udpDiscovery = new LanUdpDiscovery(
            _settings.LanUdpPort,
            _settings.LanWsPort,
            _settings.DeviceId,
            _settings.DeviceName,
            _keys);
        _udpDiscovery.PeerDiscovered += OnLanPeerDiscovered;
        _udpDiscovery.Start();

        if (!string.IsNullOrWhiteSpace(_settings.RelayUrl) &&
            Uri.TryCreate(_settings.RelayUrl.Trim(), UriKind.Absolute, out var relayUri) &&
            relayUri.Scheme is "ws" or "wss")
        {
            _relayClient = new ManagedWsClient(
                relayUri,
                _keys,
                _settings.DeviceId,
                _settings.DeviceName,
                isLanDirect: false,
                _settings.RelayToken,
                GetLatestMetaTuple);
            _relayClient.StateChanged += (_, _) => EmitStatus();
            _relayClient.PeersChanged += _ => EmitStatus();
            _relayClient.AckReceived += HandleAck;
            _relayClient.Authenticated += authOk => _ = HandleAuthenticatedAsync(_relayClient, authOk);
            _relayClient.EnvelopeReceived += env =>
                _ = HandleIncomingEnvelopeAsync(env, "中转", (ack, ct) => _relayClient.SendControlAsync(ack, ct));
            _relayClient.Start();
        }

        NetworkChange.NetworkAddressChanged += OnOsNetworkChanged;
        NetworkChange.NetworkAvailabilityChanged += OnOsNetworkAvailabilityChanged;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;

        EmitStatus();
    }

    public void SetSyncEnabled(bool enabled)
    {
        _syncEnabled = enabled;
        EmitStatus();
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

        if (!_syncEnabled)
            return new SyncStatusSnapshot(TrayStatusLevel.Paused, "同步已暂停", "点击恢复即可重新监听剪贴板", _keys.GroupId, lanEndpoint);

        var lanPeers = GetConnectedLanPeerIds();
        var relayState = _relayClient?.State;
        var relayPeers = _relayClient?.Peers ?? [];

        if (relayState == WsClientState.AuthFailed)
            return new SyncStatusSnapshot(TrayStatusLevel.Error, "中转认证失败", _relayClient?.LastError ?? "请检查中转访问令牌或允许组配置", _keys.GroupId, lanEndpoint);

        if (lanPeers.Count > 0)
        {
            var extraRelay = relayPeers.Count(p => !lanPeers.Contains(p.DeviceId));
            var detail = extraRelay > 0
                ? $"局域网直连 {lanPeers.Count} 台 + 中转在线 {extraRelay} 台"
                : $"局域网直连 {lanPeers.Count} 台（零外网流量）";
            return new SyncStatusSnapshot(TrayStatusLevel.LanDirect, $"局域网直连 ({lanPeers.Count}台)", detail, _keys.GroupId, lanEndpoint);
        }

        if (_relayClient is not null)
        {
            if (relayState == WsClientState.Ready)
            {
                return new SyncStatusSnapshot(
                    TrayStatusLevel.RelayOnline,
                    $"中转在线 ({relayPeers.Count}台)",
                    relayPeers.Count > 0 ? $"已连接中转，同组在线 {relayPeers.Count} 台设备" : "已连接中转，等待手机或其他设备上线",
                    _keys.GroupId,
                    lanEndpoint);
            }

            return new SyncStatusSnapshot(
                TrayStatusLevel.Connecting,
                "中转重连中...",
                string.IsNullOrWhiteSpace(_relayClient.LastError) ? "正在连接中转服务" : _relayClient.LastError,
                _keys.GroupId,
                lanEndpoint);
        }

        return new SyncStatusSnapshot(
            TrayStatusLevel.Idle,
            "局域网待机",
            lanEndpoint is not null ? $"监听 {lanEndpoint}，等待手机扫码/自动发现" : "未配置中转，等待局域网设备接入",
            _keys.GroupId,
            lanEndpoint);
    }

    public async Task PublishLocalCaptureAsync(LocalClipboardCaptured captured)
    {
        if (!_syncEnabled || _disposed) return;

        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var eventId = EventIdGenerator.Next();
        var payload = captured.Kind == ProtocolConstants.KindImage
            ? ClipboardPayload.CreateImage(eventId, _settings.DeviceId, _settings.DeviceName, nowMs, captured.Mime, captured.Data)
            : ClipboardPayload.CreateText(eventId, _settings.DeviceId, _settings.DeviceName, nowMs, captured.TextPreview ?? string.Empty);

        _dedup.TryMarkSeen(eventId);
        var envelope = SyncCrypto.EncryptPayload(_keys, payload);
        UpdateLatestEnvelope(envelope);

        string? cachedImgPath = null;
        if (payload.Kind == ProtocolConstants.KindImage)
            cachedImgPath = ImageCacheHelper.SaveImage(eventId, payload.Mime, payload.Data);

        var preview = payload.Kind == ProtocolConstants.KindImage
            ? $"[图片 {payload.Data.Length / 1024.0:F0} KB]"
            : CollapsePreview(payload.GetTextUtf8());

        var historyItem = new SyncHistoryItem(
            eventId,
            DateTime.Now,
            isIncoming: false,
            payload.Kind,
            payload.Mime,
            _settings.DeviceName,
            preview,
            payload.Kind == ProtocolConstants.KindText ? payload.GetTextUtf8() : null,
            cachedImgPath,
            payload.Data.Length,
            "发送中",
            "发送中...");
        HistoryAdded?.Invoke(historyItem);

        // 1~3. Deliver over LAN with fast Relay failover
        var delivery = await DeliverEnvelopeAsync(envelope, payload.Kind).ConfigureAwait(false);

        // 4. Update history status cleanly
        if (delivery.AckedLanCount > 0 && delivery.SentToRelay)
        {
            historyItem.TransportLabel = "局域网+中转";
            historyItem.StatusLabel = "已同步";
        }
        else if (delivery.AckedLanCount > 0)
        {
            historyItem.TransportLabel = "局域网";
            historyItem.StatusLabel = "已直连送达";
        }
        else if (delivery.SentToRelay)
        {
            historyItem.TransportLabel = "中转";
            historyItem.StatusLabel = delivery.RelayPeerCount > 0 ? "已中转发送" : "已缓存(待重连补发)";
        }
        else if (delivery.LanTargetCount == 0 && _relayClient is null)
        {
            historyItem.TransportLabel = "本地";
            historyItem.StatusLabel = "无在线设备(待局域网接入)";
        }
        else
        {
            historyItem.TransportLabel = "离线";
            historyItem.StatusLabel = "当前离线(重连后补发)";
            historyItem.IsError = true;
        }
    }

    public async Task<string?> SendFileAsync(string localFilePath)
    {
        if (_disposed) return "同步服务已停止";
        if (string.IsNullOrWhiteSpace(localFilePath) || !File.Exists(localFilePath))
            return "文件不存在";

        var info = new FileInfo(localFilePath);
        if (info.Length == 0)
            return $"无法发送空文件：{info.Name}";
        if (info.Length > ProtocolConstants.MaxFileBytes)
            return $"文件超过 50 MB 上限：{info.Name} ({FileSaveHelper.FormatSize(info.Length)})";

        byte[] bytes;
        try
        {
            bytes = await File.ReadAllBytesAsync(localFilePath).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return $"读取文件失败：{ex.Message}";
        }

        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var eventId = EventIdGenerator.Next();
        var mime = FileSaveHelper.GuessMimeFromFileName(info.Name);
        var payload = ClipboardPayload.CreateFile(eventId, _settings.DeviceId, _settings.DeviceName, nowMs, info.Name, mime, bytes);

        _dedup.TryMarkSeen(eventId);
        var envelope = SyncCrypto.EncryptPayload(_keys, payload);

        var transferItem = new FileTransferItem(
            eventId,
            DateTime.Now,
            isIncoming: false,
            payload.FileName ?? info.Name,
            payload.Mime,
            _settings.DeviceName,
            localFilePath,
            bytes.Length,
            "发送中",
            "传输中...");
        FileTransferAdded?.Invoke(transferItem);

        var delivery = await DeliverEnvelopeAsync(envelope, ProtocolConstants.KindFile).ConfigureAwait(false);

        if (delivery.AckedLanCount > 0 && delivery.SentToRelay)
        {
            transferItem.TransportLabel = "局域网+中转";
            transferItem.StatusLabel = "已送达";
        }
        else if (delivery.AckedLanCount > 0)
        {
            transferItem.TransportLabel = "局域网";
            transferItem.StatusLabel = "已直连送达";
        }
        else if (delivery.SentToRelay)
        {
            transferItem.TransportLabel = "中转";
            transferItem.StatusLabel = delivery.RelayPeerCount > 0 ? "已通过中转发送" : "中转在线但无对端";
            transferItem.IsError = delivery.RelayPeerCount == 0;
        }
        else
        {
            transferItem.TransportLabel = "离线";
            transferItem.StatusLabel = "无在线设备，发送失败";
            transferItem.IsError = true;
            return $"未找到在线设备，未能发送：{info.Name}";
        }

        return null;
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

        var relayReady = _relayClient is { IsReady: true };
        var relayPeerIds = (_relayClient?.Peers ?? []).Select(p => p.DeviceId).ToHashSet(StringComparer.Ordinal);
        var hasNonLanPeers = relayPeerIds.Any(id => !lanPeerIds.Contains(id));
        var sentToRelay = false;

        var shouldSendRelayNow = kind == ProtocolConstants.KindFile
            ? relayReady && hasNonLanPeers
            : relayReady && (lanPeerIds.Count == 0 || hasNonLanPeers);

        if (shouldSendRelayNow)
        {
            sentToRelay = await _relayClient!.SendEnvelopeAsync(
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
            if (failedLanPeers.Count > 0 && _relayClient is { IsReady: true })
            {
                var fallbackOk = await _relayClient.SendEnvelopeAsync(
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

            var preview = payload.Kind == ProtocolConstants.KindImage
                ? $"[图片 {payload.Data.Length / 1024.0:F0} KB]"
                : CollapsePreview(payload.GetTextUtf8());

            HistoryAdded?.Invoke(new SyncHistoryItem(
                payload.EventId,
                DateTime.Now,
                isIncoming: true,
                payload.Kind,
                payload.Mime,
                payload.SenderName,
                preview,
                payload.Kind == ProtocolConstants.KindText ? payload.GetTextUtf8() : null,
                cachedImgPath,
                payload.Data.Length,
                transportLabel,
                "已写入剪贴板"));

            RemoteClipboardArrived?.Invoke(payload, transportLabel);
        }
        catch (Exception ex)
        {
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

            HistoryAdded?.Invoke(new SyncHistoryItem(
                envelope.EventId,
                DateTime.Now,
                isIncoming: true,
                envelope.Kind,
                string.Empty,
                envelope.SenderId,
                $"解密/校验失败: {ex.Message}",
                null,
                null,
                envelope.CiphertextAndTag.Length,
                transportLabel,
                "失败",
                isError: true));
        }
    }

    private async Task HandleAuthenticatedAsync(ManagedWsClient client, AuthOkMessage authOk)
    {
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
            (remoteLatest is null || localLatest.Ts > remoteLatest.Ts) &&
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - localLatest.Ts <= 30 * 60 * 1000)
        {
            await client.SendEnvelopeAsync(localLatest, excludeDeviceIds: null, isBackfill: false, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private void OnLanPeerDiscovered(IPAddress ip, LanDiscoveryPacket packet)
    {
        // Only connect outbound to another LAN server (Windows) using lexicographical tie-breaking to avoid dual connections
        if (packet.Platform != ProtocolConstants.PlatformWindows || packet.WsPort <= 0) return;
        if (string.CompareOrdinal(_settings.DeviceId, packet.DeviceId) >= 0) return;
        if (_outboundLanPeers.ContainsKey(packet.DeviceId)) return;

        var uri = new Uri($"ws://{ip}:{packet.WsPort}/ws");
        var client = new ManagedWsClient(
            uri,
            _keys,
            _settings.DeviceId,
            _settings.DeviceName,
            isLanDirect: true,
            relayToken: null,
            GetLatestMetaTuple);

        if (!_outboundLanPeers.TryAdd(packet.DeviceId, client))
        {
            _ = client.DisposeAsync();
            return;
        }

        client.StateChanged += (_, _) => EmitStatus();
        client.AckReceived += HandleAck;
        client.Authenticated += authOk => _ = HandleAuthenticatedAsync(client, authOk);
        client.EnvelopeReceived += env =>
            _ = HandleIncomingEnvelopeAsync(env, "局域网", (ack, ct) => client.SendControlAsync(ack, ct));
        client.Start();
    }

    private void HandleAck(AckMessage ack)
    {
        var key = $"{ack.EventId}|{ack.ReceiverId}";
        if (_pendingAcks.TryRemove(key, out var tcs))
            tcs.TrySetResult(true);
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

    private EncryptedBlobEnvelope? GetLatestEnvelope()
    {
        lock (_latestGate) return _latestEnvelope;
    }

    private (string? EventId, long Ts) GetLatestMetaTuple()
    {
        lock (_latestGate) return (_latestEnvelope?.EventId, _latestEnvelope?.Ts ?? 0);
    }

    private void UpdateLatestEnvelope(EncryptedBlobEnvelope env)
    {
        lock (_latestGate)
        {
            if (_latestEnvelope is null || env.Ts >= _latestEnvelope.Ts)
                _latestEnvelope = env;
        }
    }

    private void OnOsNetworkChanged(object? sender, EventArgs e) => TriggerReconnectNow();
    private void OnOsNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        if (e.IsAvailable) TriggerReconnectNow();
        else EmitStatus();
    }
    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume) TriggerReconnectNow();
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

        NetworkChange.NetworkAddressChanged -= OnOsNetworkChanged;
        NetworkChange.NetworkAvailabilityChanged -= OnOsNetworkAvailabilityChanged;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;

        if (_udpDiscovery is not null) await _udpDiscovery.DisposeAsync().ConfigureAwait(false);
        if (_lanServer is not null) await _lanServer.DisposeAsync().ConfigureAwait(false);
        if (_relayClient is not null) await _relayClient.DisposeAsync().ConfigureAwait(false);
        foreach (var peer in _outboundLanPeers.Values)
            await peer.DisposeAsync().ConfigureAwait(false);
        _outboundLanPeers.Clear();
    }
}
