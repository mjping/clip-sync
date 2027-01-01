using System.Collections.Concurrent;
using System.IO;
using System.Net.WebSockets;
using ClipSync.Protocol.Crypto;
using ClipSync.Protocol.Transport;
using ClipSync.Protocol.Wire;
using ClipSync.Windows.Storage;

namespace ClipSync.Windows.Network;

public enum WsClientState
{
    Disconnected,
    Connecting,
    Authenticating,
    Ready,
    Reconnecting,
    AuthFailed
}

public sealed class ManagedWsClient : IAsyncDisposable
{
    private static readonly int[] BackoffSeconds = [1, 2, 4, 8, 15, 30];
    private static readonly TimeSpan LanAuthRetryInterval = TimeSpan.FromSeconds(30);

    private readonly Uri _endpoint;
    private readonly DerivedKeys _keys;
    private readonly string _deviceId;
    private readonly string _deviceName;
    private readonly string? _relayToken;
    private readonly bool _isLanDirect;
    private readonly Func<(string? EventId, long Ts)> _getLatestLocalInfo;
    private readonly Func<(string RoomName, bool VisibleInLobby)>? _getRoomMeta;
    private readonly Func<List<string>?>? _getCapabilities;

    private readonly CancellationTokenSource _rootCts = new();
    private readonly ChunkReassembler _reassembler = new();
    private readonly ConcurrentDictionary<long, TaskCompletionSource<bool>> _pendingPongs = new();
    private TaskCompletionSource<List<LobbyRoomInfo>>? _pendingRoomsList;
    private TaskCompletionSource<RoomMetaResultMessage>? _pendingRoomMetaResult;
    private TaskCompletionSource<CheckRoomNameResultMessage>? _pendingRoomNameCheck;

    private volatile WebSocketConnection? _activeConn;
    private volatile WsClientState _state = WsClientState.Disconnected;
    private volatile string _lastError = string.Empty;
    private volatile string? _publicRoomId;
    private int _advertisedStunPort;
    private TaskCompletionSource<bool>? _reconnectWakeTcs;
    private CancellationTokenSource? _attemptCts;
    private List<PeerInfo> _peers = [];
    private Task? _runTask;
    private long _pingSeq;

    public Uri Endpoint => _endpoint;
    public WsClientState State => _state;
    public string LastError => _lastError;
    public string? PublicRoomId => _publicRoomId;
    public int? AdvertisedStunPort
    {
        get
        {
            var port = Volatile.Read(ref _advertisedStunPort);
            return port > 0 ? port : null;
        }
    }
    public IReadOnlyList<PeerInfo> Peers => _peers;
    public bool IsReady => _state == WsClientState.Ready && _activeConn is { IsOpen: true };

    public event Action<WsClientState, string>? StateChanged;
    public event Action<IReadOnlyList<PeerInfo>>? PeersChanged;
    public event Action<AuthOkMessage>? Authenticated;
    public event Action<EncryptedBlobEnvelope>? EnvelopeReceived;
    public event Action<AckMessage>? AckReceived;
    public event Action<DeleteItemMessage>? DeleteItemReceived;
    public event Action<DeleteItemsMessage>? DeleteItemsReceived;
    public event Action? SessionDisconnected;
    public event Action<FileOfferMessage>? FileOfferReceived;
    public event Action<DecodedFileChunkFrame>? FileChunkReceived;
    public event Action<FileDoneMessage>? FileDoneReceived;
    public event Action<FileAckMessage>? FileAckReceived;
    public event Action<FileCancelMessage>? FileCancelReceived;
    public event Action<P2pSignalMessage>? P2pSignalReceived;
    public event Action<string, bool>? RoomMetaSynced;

    public ManagedWsClient(
        Uri endpoint,
        DerivedKeys keys,
        string deviceId,
        string deviceName,
        bool isLanDirect,
        string? relayToken,
        Func<(string? EventId, long Ts)> getLatestLocalInfo,
        Func<(string RoomName, bool VisibleInLobby)>? getRoomMeta = null,
        Func<List<string>?>? getCapabilities = null)
    {
        _endpoint = endpoint;
        _keys = keys;
        _deviceId = deviceId;
        _deviceName = deviceName;
        _isLanDirect = isLanDirect;
        _relayToken = relayToken;
        _getLatestLocalInfo = getLatestLocalInfo;
        _getRoomMeta = getRoomMeta;
        _getCapabilities = getCapabilities;
    }

    public void Start()
    {
        _runTask ??= Task.Run(() => RunLoopAsync(_rootCts.Token));
    }

    public void TriggerImmediateReconnect()
    {
        var currentState = _state;
        if (currentState == WsClientState.AuthFailed)
        {
            SetState(WsClientState.Reconnecting, string.Empty);
        }
        if (currentState is WsClientState.Connecting or WsClientState.Authenticating or WsClientState.AuthFailed)
        {
            var attemptCts = Interlocked.Exchange(ref _attemptCts, null);
            try { attemptCts?.Cancel(); } catch { }
        }
        var wake = Interlocked.Exchange(ref _reconnectWakeTcs, null);
        wake?.TrySetResult(true);
    }

    /// <summary>
    /// 仅在连接处于认证失败休眠或退避等待时立即唤醒重连，不中断已就绪连接。
    /// </summary>
    public void WakeIfNotReady()
    {
        if (_state is WsClientState.AuthFailed or WsClientState.Reconnecting)
            TriggerImmediateReconnect();
    }

    public async Task<bool> SendEnvelopeAsync(
        EncryptedBlobEnvelope envelope,
        IReadOnlyList<string>? excludeDeviceIds,
        bool isBackfill,
        CancellationToken ct)
    {
        var conn = _activeConn;
        if (conn is null || !conn.IsOpen || _state != WsClientState.Ready)
            return false;

        try
        {
            var frames = BinaryChunkCodec.SplitIntoFrames(envelope, excludeDeviceIds, isBackfill);
            foreach (var frame in frames)
                await conn.SendBinaryAsync(frame, ct).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task SendControlAsync<T>(T message, CancellationToken ct)
    {
        var conn = _activeConn;
        if (conn is not null && conn.IsOpen)
            await conn.SendControlAsync(message, ct).ConfigureAwait(false);
    }

    public async Task<RoomMetaResultMessage?> SendRoomMetaAsync(string roomName, bool visibleInLobby, CancellationToken ct = default)
    {
        var conn = _activeConn;
        if (conn is null || !conn.IsOpen || _state != WsClientState.Ready) return null;

        var tcs = new TaskCompletionSource<RoomMetaResultMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var prev = Interlocked.Exchange(ref _pendingRoomMetaResult, tcs);
        prev?.TrySetCanceled();

        try
        {
            await conn.SendControlAsync(RoomMetaMessage.Create(roomName, visibleInLobby), ct).ConfigureAwait(false);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
            return await tcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
        finally
        {
            Interlocked.CompareExchange(ref _pendingRoomMetaResult, null, tcs);
        }
    }

    public async Task<CheckRoomNameResultMessage?> CheckRoomNameAvailableAsync(string roomName, CancellationToken ct = default)
    {
        var conn = _activeConn;
        if (conn is null || !conn.IsOpen || _state != WsClientState.Ready) return null;

        var tcs = new TaskCompletionSource<CheckRoomNameResultMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var prev = Interlocked.Exchange(ref _pendingRoomNameCheck, tcs);
        prev?.TrySetCanceled();

        try
        {
            await conn.SendControlAsync(CheckRoomNameMessage.Create(roomName), ct).ConfigureAwait(false);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
            return await tcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
        finally
        {
            Interlocked.CompareExchange(ref _pendingRoomNameCheck, null, tcs);
        }
    }

    public async Task<List<LobbyRoomInfo>?> RequestRoomsListAsync(CancellationToken ct = default)
    {
        var conn = _activeConn;
        if (conn is null || !conn.IsOpen || _state != WsClientState.Ready) return null;

        var tcs = new TaskCompletionSource<List<LobbyRoomInfo>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var prev = Interlocked.Exchange(ref _pendingRoomsList, tcs);
        prev?.TrySetCanceled();

        try
        {
            await conn.SendControlAsync(ListRoomsMessage.Create(), ct).ConfigureAwait(false);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(6));
            return await tcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
        finally
        {
            Interlocked.CompareExchange(ref _pendingRoomsList, null, tcs);
        }
    }

    public async Task<bool> SendTextRawAsync(string text, CancellationToken ct)
    {
        var conn = _activeConn;
        if (conn is null || !conn.IsOpen || _state != WsClientState.Ready)
            return false;

        try
        {
            await conn.SendTextAsync(text, ct).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task<bool> SendBinaryFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken ct)
    {
        var conn = _activeConn;
        if (conn is null || !conn.IsOpen || _state != WsClientState.Ready)
            return false;

        try
        {
            await conn.SendBinaryAsync(frame, ct).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task<bool> SendP2pSignalAsync(P2pSignalMessage signal, CancellationToken ct)
    {
        var conn = _activeConn;
        if (conn is null || !conn.IsOpen || _state != WsClientState.Ready)
            return false;

        try
        {
            await conn.SendControlAsync(signal, ct).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        var attempt = 0;

        while (!ct.IsCancellationRequested)
        {
            if (_state == WsClientState.AuthFailed)
            {
                var wait = _isLanDirect ? LanAuthRetryInterval : Timeout.InfiniteTimeSpan;
                await WaitReconnectSignalAsync(wait, ct, exitIfStateNotAuthFailed: true).ConfigureAwait(false);
                if (ct.IsCancellationRequested) break;
                attempt = 0;
                if (_isLanDirect && _state == WsClientState.AuthFailed)
                    SetState(WsClientState.Reconnecting, string.Empty);
                continue;
            }

            SetState(WsClientState.Connecting, attempt == 0 ? string.Empty : _lastError);

            using var ws = new ClientWebSocket();
            ws.Options.KeepAliveInterval = _isLanDirect ? TimeSpan.FromSeconds(6) : TimeSpan.FromSeconds(25);
            if (_isLanDirect)
                ws.Options.KeepAliveTimeout = TimeSpan.FromSeconds(4);
            using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Interlocked.Exchange(ref _attemptCts, sessionCts);

            try
            {
                using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(sessionCts.Token))
                {
                    connectCts.CancelAfter(_isLanDirect ? ProtocolConstants.ConnectTimeoutMs : 12_000);
                    await ws.ConnectAsync(_endpoint, connectCts.Token).ConfigureAwait(false);
                }

                await using var conn = new WebSocketConnection(ws);
                SetState(WsClientState.Authenticating, string.Empty);

                var challengeRaw = await conn.ReceiveMessageAsync(10_000, sessionCts.Token).ConfigureAwait(false);
                if (challengeRaw is null || challengeRaw.Value.MessageType != WebSocketMessageType.Text)
                    throw new IOException("Expected challenge frame.");

                var challenge = ControlMessageParser.Deserialize<ChallengeMessage>(challengeRaw.Value.AsUtf8Text());
                var (latestId, latestTs) = _getLatestLocalInfo();
                var clientSig = SyncCrypto.ComputeClientAuthSignature(_keys.AuthKey, challenge.Nonce, _keys.GroupId, _deviceId, ProtocolConstants.PlatformWindows);
                var relaySig = !_isLanDirect && !string.IsNullOrWhiteSpace(_relayToken)
                    ? SyncCrypto.ComputeRelayAuthSignature(_relayToken, challenge.Nonce, _keys.GroupId, _deviceId, ProtocolConstants.PlatformWindows)
                    : null;
                var roomMeta = !_isLanDirect && _getRoomMeta is not null ? _getRoomMeta() : ((string?)null, (bool?)null);
                var capabilities = !_isLanDirect ? _getCapabilities?.Invoke() : null;

                await conn.SendControlAsync(
                    AuthMessage.Create(_keys.GroupId, _deviceId, _deviceName, ProtocolConstants.PlatformWindows, latestId, latestTs, clientSig, relaySig, roomMeta.Item1, roomMeta.Item2, expectedPublicRoomId: null, capabilities: capabilities),
                    sessionCts.Token).ConfigureAwait(false);

                var authRespRaw = await conn.ReceiveMessageAsync(10_000, sessionCts.Token).ConfigureAwait(false);
                if (authRespRaw is null || authRespRaw.Value.MessageType != WebSocketMessageType.Text)
                    throw new IOException("No auth response received.");

                var authRespJson = authRespRaw.Value.AsUtf8Text();
                var respType = ControlMessageParser.PeekType(authRespJson);
                if (respType == "auth_err")
                {
                    var err = ControlMessageParser.Deserialize<AuthErrorMessage>(authRespJson);
                    AppLogger.Error("WsClient", $"Auth rejected by {_endpoint.Host}:{_endpoint.Port} -> {err.Code}: {err.Message}");
                    SetState(WsClientState.AuthFailed, $"{err.Code}: {err.Message}");
                    continue;
                }

                if (respType != "auth_ok")
                    throw new IOException($"Unexpected auth response: {respType}");

                var authOk = ControlMessageParser.Deserialize<AuthOkMessage>(authRespJson);
                if (_isLanDirect)
                {
                    if (string.IsNullOrWhiteSpace(authOk.ServerDeviceId) || string.IsNullOrWhiteSpace(authOk.ServerSig))
                        throw new IOException("Missing LAN server signature.");

                    var expectedSrv = SyncCrypto.ComputeServerAuthSignature(_keys.AuthKey, challenge.Nonce, _keys.GroupId, authOk.ServerDeviceId);
                    if (!SyncCrypto.VerifyHexSignature(expectedSrv, authOk.ServerSig))
                    {
                        SetState(WsClientState.AuthFailed, "局域网对端密钥不匹配");
                        continue;
                    }
                }

                _activeConn = conn;
                _reassembler.Clear();
                attempt = 0;
                _publicRoomId = authOk.PublicRoomId;
                Volatile.Write(ref _advertisedStunPort, authOk.StunPort ?? 0);
                _peers = authOk.Peers ?? [];
                AppLogger.Info("WsClient", $"Connected ({(_isLanDirect ? "LAN" : "Relay")}) to {_endpoint.Host}:{_endpoint.Port}, peers={_peers.Count}" +
                    (authOk.StunPort is > 0 ? $", stunPort={authOk.StunPort}" : string.Empty));
                SetState(WsClientState.Ready, string.Empty);
                PeersChanged?.Invoke(_peers);
                Authenticated?.Invoke(authOk);

                var heartbeatTask = Task.Run(() => HeartbeatLoopAsync(conn, sessionCts), sessionCts.Token);
                try
                {
                    await ReceiveLoopAsync(conn, sessionCts.Token).ConfigureAwait(false);
                }
                finally
                {
                    await sessionCts.CancelAsync().ConfigureAwait(false);
                    try { await heartbeatTask.ConfigureAwait(false); } catch { }
                    _activeConn = null;
                    Volatile.Write(ref _advertisedStunPort, 0);
                    _peers = [];
                    PeersChanged?.Invoke(_peers);
                    ClearPendingPongs();
                    SessionDisconnected?.Invoke();
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                if (_state == WsClientState.AuthFailed)
                    continue;

                var delaySec = BackoffSeconds[Math.Min(attempt, BackoffSeconds.Length - 1)];
                attempt++;
                var jitterMs = Random.Shared.Next(50, 450);
                var errSummary = FormatExceptionMessage(ex);
                AppLogger.Warn("WsClient", $"Connection ({(_isLanDirect ? "LAN" : "Relay")}) to {_endpoint.Host}:{_endpoint.Port} lost; retrying in {delaySec}s: {errSummary}");
                SetState(WsClientState.Reconnecting, errSummary);
                await WaitReconnectSignalAsync(TimeSpan.FromSeconds(delaySec) + TimeSpan.FromMilliseconds(jitterMs), ct).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.CompareExchange(ref _attemptCts, null, sessionCts);
            }
        }

        SetState(WsClientState.Disconnected, string.Empty);
    }

    private async Task HeartbeatLoopAsync(WebSocketConnection conn, CancellationTokenSource sessionCts)
    {
        var ct = sessionCts.Token;
        while (!ct.IsCancellationRequested && conn.IsOpen)
        {
            await Task.Delay(ProtocolConstants.HeartbeatIntervalMs, ct).ConfigureAwait(false);
            var seq = Interlocked.Increment(ref _pingSeq);
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingPongs[seq] = tcs;

            try
            {
                await conn.SendControlAsync(PingMessage.Create(seq, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), ct).ConfigureAwait(false);
                using var pongTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                pongTimeout.CancelAfter(ProtocolConstants.PongTimeoutMs);
                await tcs.Task.WaitAsync(pongTimeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _pendingPongs.TryRemove(seq, out _);
                if (!ct.IsCancellationRequested)
                    AppLogger.Warn("WsClient", $"Heartbeat pong timeout/failure on {_endpoint.Host}:{_endpoint.Port}: {ex.Message}");
                await sessionCts.CancelAsync().ConfigureAwait(false);
                return;
            }
        }
    }

    private async Task ReceiveLoopAsync(WebSocketConnection conn, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && conn.IsOpen)
        {
            var incoming = await conn.ReceiveMessageAsync(ProtocolConstants.ReadIdleTimeoutMs, ct).ConfigureAwait(false);
            if (incoming is null) break;

            if (incoming.Value.MessageType == WebSocketMessageType.Text)
            {
                var json = incoming.Value.AsUtf8Text();
                switch (ControlMessageParser.PeekType(json))
                {
                    case "pong":
                    {
                        var pong = ControlMessageParser.Deserialize<PongMessage>(json);
                        if (_pendingPongs.TryRemove(pong.Seq, out var tcs))
                            tcs.TrySetResult(true);
                        break;
                    }
                    case "ping":
                    {
                        var ping = ControlMessageParser.Deserialize<PingMessage>(json);
                        await conn.SendControlAsync(PongMessage.Create(ping.Seq, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), ct).ConfigureAwait(false);
                        break;
                    }
                    case "peers":
                    {
                        var peers = ControlMessageParser.Deserialize<PeersMessage>(json);
                        _peers = peers.Peers ?? [];
                        PeersChanged?.Invoke(_peers);
                        break;
                    }
                    case "rooms_list":
                    {
                        var resp = ControlMessageParser.Deserialize<RoomsListMessage>(json);
                        var waiter = Interlocked.Exchange(ref _pendingRoomsList, null);
                        waiter?.TrySetResult(resp.Rooms ?? []);
                        break;
                    }
                    case "room_meta_res":
                    {
                        var resp = ControlMessageParser.Deserialize<RoomMetaResultMessage>(json);
                        var waiter = Interlocked.Exchange(ref _pendingRoomMetaResult, null);
                        waiter?.TrySetResult(resp);
                        break;
                    }
                    case "check_room_name_res":
                    {
                        var resp = ControlMessageParser.Deserialize<CheckRoomNameResultMessage>(json);
                        var waiter = Interlocked.Exchange(ref _pendingRoomNameCheck, null);
                        waiter?.TrySetResult(resp);
                        break;
                    }
                    case "room_meta":
                    {
                        var meta = ControlMessageParser.Deserialize<RoomMetaMessage>(json);
                        if (!string.IsNullOrWhiteSpace(meta.RoomName))
                            RoomMetaSynced?.Invoke(meta.RoomName, meta.RoomVisible);
                        break;
                    }
                    case "ack":
                    {
                        var ack = ControlMessageParser.Deserialize<AckMessage>(json);
                        AckReceived?.Invoke(ack);
                        break;
                    }
                    case "delete_item":
                    {
                        var del = ControlMessageParser.Deserialize<DeleteItemMessage>(json);
                        if (!string.IsNullOrWhiteSpace(del.EventId))
                            DeleteItemReceived?.Invoke(del);
                        break;
                    }
                    case "delete_items":
                    {
                        var batch = ControlMessageParser.Deserialize<DeleteItemsMessage>(json);
                        if (batch.EventIds is { Count: > 0 })
                            DeleteItemsReceived?.Invoke(batch);
                        break;
                    }
                    case "file_offer":
                    {
                        var offer = ControlMessageParser.Deserialize<FileOfferMessage>(json);
                        FileStreamCodec.ValidateOffer(offer);
                        FileOfferReceived?.Invoke(offer);
                        break;
                    }
                    case "file_ack":
                    {
                        var fileAck = ControlMessageParser.Deserialize<FileAckMessage>(json);
                        FileAckReceived?.Invoke(fileAck);
                        break;
                    }
                    case "file_done":
                    {
                        var done = ControlMessageParser.Deserialize<FileDoneMessage>(json);
                        FileDoneReceived?.Invoke(done);
                        break;
                    }
                    case "file_cancel":
                    {
                        var cancel = ControlMessageParser.Deserialize<FileCancelMessage>(json);
                        FileCancelReceived?.Invoke(cancel);
                        break;
                    }
                    case "p2p_signal":
                    {
                        var signal = ControlMessageParser.Deserialize<P2pSignalMessage>(json);
                        P2pSignalReceived?.Invoke(signal);
                        break;
                    }
                }
            }
            else if (incoming.Value.MessageType == WebSocketMessageType.Binary)
            {
                var payload = incoming.Value.Payload;
                if (payload.Length > 0 && payload[0] == ProtocolConstants.BinaryFrameTypeFileChunk)
                {
                    var decodedFile = FileStreamCodec.DecodeChunkFrame(payload);
                    FileChunkReceived?.Invoke(decodedFile);
                    continue;
                }

                var completed = _reassembler.AddFrame(payload);
                if (completed is not null)
                    EnvelopeReceived?.Invoke(completed.Envelope);
            }
        }
    }

    private async Task WaitReconnectSignalAsync(TimeSpan delay, CancellationToken ct, bool exitIfStateNotAuthFailed = false)
    {
        var wake = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var prev = Interlocked.Exchange(ref _reconnectWakeTcs, wake);
        prev?.TrySetResult(true);

        if (exitIfStateNotAuthFailed && _state != WsClientState.AuthFailed)
        {
            Interlocked.CompareExchange(ref _reconnectWakeTcs, null, wake);
            return;
        }

        try
        {
            if (delay == Timeout.InfiniteTimeSpan)
                await wake.Task.WaitAsync(ct).ConfigureAwait(false);
            else
                await wake.Task.WaitAsync(delay, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Backoff or LAN auth retry delay elapsed normally.
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
        finally
        {
            Interlocked.CompareExchange(ref _reconnectWakeTcs, null, wake);
        }
    }

    private void ClearPendingPongs()
    {
        foreach (var kv in _pendingPongs)
        {
            if (_pendingPongs.TryRemove(kv.Key, out var tcs))
                tcs.TrySetCanceled();
        }
    }

    private static string FormatExceptionMessage(Exception ex)
    {
        var root = ex;
        while (root.InnerException is not null)
            root = root.InnerException;
        if (ReferenceEquals(root, ex) || string.IsNullOrWhiteSpace(root.Message) ||
            ex.Message.Contains(root.Message, StringComparison.Ordinal))
            return ex.Message;
        return $"{ex.Message} ({root.Message})";
    }

    private void SetState(WsClientState state, string error)
    {
        _state = state;
        _lastError = error;
        StateChanged?.Invoke(state, error);
    }

    public async ValueTask DisposeAsync()
    {
        await _rootCts.CancelAsync().ConfigureAwait(false);
        TriggerImmediateReconnect();
        if (_runTask is not null)
        {
            try { await _runTask.ConfigureAwait(false); } catch { }
        }
        _rootCts.Dispose();
    }
}
