using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using ClipSync.Protocol.Crypto;
using ClipSync.Protocol.Transport;
using ClipSync.Protocol.Wire;
using ClipSync.Windows.Storage;

namespace ClipSync.Windows.Network;

public sealed record PairApprovalRequest(
    string DeviceId,
    string DeviceName,
    string Platform,
    string RemoteIp,
    string SasCode);

public sealed class LanPeerConnection
{
    public string DeviceId { get; }
    public string DeviceName { get; }
    public string Platform { get; }
    public string RemoteIp { get; }
    public WebSocketConnection Connection { get; }
    public ChunkReassembler Reassembler { get; } = new();

    private long _probeSeq;
    private int _probing;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<bool>> _pendingPongs = new();

    public LanPeerConnection(string deviceId, string deviceName, string platform, string remoteIp, WebSocketConnection connection)
    {
        DeviceId = deviceId;
        DeviceName = deviceName;
        Platform = platform;
        RemoteIp = remoteIp;
        Connection = connection;
    }

    public PeerInfo ToPeerInfo() => new(DeviceId, DeviceName, Platform);

    internal bool TryBeginProbe() => Interlocked.CompareExchange(ref _probing, 1, 0) == 0;
    internal void EndProbe() => Volatile.Write(ref _probing, 0);
    internal long NextProbeSeq() => Interlocked.Increment(ref _probeSeq);

    internal TaskCompletionSource<bool> RegisterPongWaiter(long seq)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingPongs[seq] = tcs;
        return tcs;
    }

    internal void RemovePongWaiter(long seq) => _pendingPongs.TryRemove(seq, out _);

    internal void CompletePong(long seq)
    {
        if (_pendingPongs.TryRemove(seq, out var tcs))
            tcs.TrySetResult(true);
    }

    internal void CancelPendingPongs()
    {
        foreach (var kv in _pendingPongs)
        {
            if (_pendingPongs.TryRemove(kv.Key, out var tcs))
                tcs.TrySetCanceled();
        }
    }
}

/// <summary>
/// Lightweight RFC 6455 WebSocket server over TcpListener (no Admin / netsh urlacl required on Windows).
/// </summary>
public sealed class LanWsServer : IAsyncDisposable
{
    private const string WsMagicGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

    private readonly int _port;
    private readonly string _localDeviceId;
    private readonly string _localDeviceName;
    private readonly DerivedKeys _keys;
    private readonly Func<EncryptedBlobEnvelope?> _getLatestEnvelope;
    private readonly Func<PairSecretsPayload>? _getPairingSecrets;
    private readonly Func<PairApprovalRequest, CancellationToken, Task<bool>>? _pairApprovalHandler;
    private readonly ConcurrentDictionary<string, LanPeerConnection> _peers = new(StringComparer.Ordinal);

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;

    public event Action? PeersChanged;
    public event Action<string>? PeerDisconnected;
    public event Action<EncryptedBlobEnvelope, string, Func<AckMessage, CancellationToken, Task>>? EnvelopeReceived;
    public event Action<AckMessage>? AckReceived;
    public event Action<DeleteItemMessage, string>? DeleteItemReceived;
    public event Action<DeleteItemsMessage, string>? DeleteItemsReceived;
    public event Action<FileOfferMessage, string, WebSocketConnection>? FileOfferReceived;
    public event Action<DecodedFileChunkFrame, string>? FileChunkReceived;
    public event Action<FileDoneMessage, string>? FileDoneReceived;
    public event Action<FileAckMessage, string>? FileAckReceived;
    public event Action<FileCancelMessage, string>? FileCancelReceived;

    public LanWsServer(
        int port,
        string localDeviceId,
        string localDeviceName,
        DerivedKeys keys,
        Func<EncryptedBlobEnvelope?> getLatestEnvelope,
        Func<PairSecretsPayload>? getPairingSecrets = null,
        Func<PairApprovalRequest, CancellationToken, Task<bool>>? pairApprovalHandler = null)
    {
        _port = port;
        _localDeviceId = localDeviceId;
        _localDeviceName = localDeviceName;
        _keys = keys;
        _getLatestEnvelope = getLatestEnvelope;
        _getPairingSecrets = getPairingSecrets;
        _pairApprovalHandler = pairApprovalHandler;
    }

    public IReadOnlyList<LanPeerConnection> GetConnectedPeers() =>
        _peers.Values.Where(p => p.Connection.IsOpen).ToList();

    public async Task DisconnectPeerAsync(string deviceId)
    {
        if (_peers.TryRemove(deviceId, out var peer))
        {
            peer.CancelPendingPongs();
            await peer.Connection.TryCloseAsync(WebSocketCloseStatus.NormalClosure, "disconnected_by_user").ConfigureAwait(false);
            PeersChanged?.Invoke();
            PeerDisconnected?.Invoke(deviceId);
        }
    }

    /// <summary>
    /// Actively pings a LAN peer with a short timeout to quickly clear half-open TCP sockets
    /// (for example when a phone switches off Wi-Fi and reconnects via Relay).
    /// </summary>
    public void ProbePeerLiveness(string deviceId, int timeoutMs = 1_500)
    {
        if (!_peers.TryGetValue(deviceId, out var peer) || !peer.Connection.IsOpen)
            return;
        if (!peer.TryBeginProbe())
            return;

        _ = Task.Run(async () =>
        {
            var seq = peer.NextProbeSeq();
            var waiter = peer.RegisterPongWaiter(seq);
            try
            {
                using var sendCts = new CancellationTokenSource(timeoutMs);
                await peer.Connection.SendControlAsync(
                    PingMessage.Create(seq, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
                    sendCts.Token).ConfigureAwait(false);

                await waiter.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs)).ConfigureAwait(false);
            }
            catch
            {
                if (_peers.TryGetValue(deviceId, out var current) && ReferenceEquals(current, peer))
                {
                    AppLogger.Info("LanServer", $"LAN peer {deviceId} failed active liveness probe ({timeoutMs}ms); closing stale socket.");
                    await peer.Connection.DisposeAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                peer.RemovePongWaiter(seq);
                peer.EndProbe();
            }
        });
    }

    public bool IsListening { get; private set; }
    public string? LastStartError { get; private set; }

    public void Start()
    {
        IsListening = false;
        LastStartError = null;
        try
        {
            _cts = new CancellationTokenSource();
            _listener = new TcpListener(IPAddress.Any, _port);
            _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _listener.Start();
            IsListening = true;
            AppLogger.Info("LanServer", $"LAN WebSocket server listening on port {_port}");
            _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
        }
        catch (SocketException ex)
        {
            LastStartError = $"局域网监听端口 {_port} 不可用（可能被占用或受系统保留），当前仅中转模式可用，可在设置中修改端口";
            AppLogger.Error("LanServer", $"Failed to start LAN WebSocket server on port {_port}: {ex.Message}", ex);
            try { _listener?.Stop(); } catch { }
            _listener = null;
            try { _cts?.Dispose(); } catch { }
            _cts = null;
        }
        catch (Exception ex)
        {
            LastStartError = $"局域网监听服务启动失败（端口 {_port}）：{ex.Message}";
            AppLogger.Error("LanServer", $"Unexpected error starting LAN WebSocket server on port {_port}: {ex.Message}", ex);
            try { _listener?.Stop(); } catch { }
            _listener = null;
            try { _cts?.Dispose(); } catch { }
            _cts = null;
        }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener is not null)
        {
            TcpClient? tcp = null;
            try
            {
                tcp = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                tcp.NoDelay = true;
                _ = Task.Run(() => HandleClientAsync(tcp, ct), ct);
            }
            catch (OperationCanceledException)
            {
                tcp?.Dispose();
                break;
            }
            catch
            {
                tcp?.Dispose();
                await Task.Delay(200, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task HandleClientAsync(TcpClient tcp, CancellationToken ct)
    {
        LanPeerConnection? peer = null;
        try
        {
            using (tcp)
            await using (var stream = tcp.GetStream())
            {
                using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                handshakeCts.CancelAfter(TimeSpan.FromSeconds(5));

                var wsKey = await ReadWebSocketUpgradeKeyAsync(stream, handshakeCts.Token).ConfigureAwait(false);
                if (wsKey is null)
                {
                    var badResp = "HTTP/1.1 400 Bad Request\r\nConnection: close\r\n\r\n"u8.ToArray();
                    await stream.WriteAsync(badResp, handshakeCts.Token).ConfigureAwait(false);
                    return;
                }

                var acceptKey = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(wsKey + WsMagicGuid)));
                var upgradeResp =
                    "HTTP/1.1 101 Switching Protocols\r\n" +
                    "Upgrade: websocket\r\n" +
                    "Connection: Upgrade\r\n" +
                    $"Sec-WebSocket-Accept: {acceptKey}\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(upgradeResp), handshakeCts.Token).ConfigureAwait(false);

                using var ws = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions
                {
                    IsServer = true,
                    KeepAliveInterval = TimeSpan.FromSeconds(6),
                    KeepAliveTimeout = TimeSpan.FromSeconds(4)
                });
                await using var conn = new WebSocketConnection(ws);

                var remoteIp = (tcp.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "未知 IP";
                var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
                await conn.SendControlAsync(
                    ChallengeMessage.Create(nonce, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), _localDeviceId),
                    ct).ConfigureAwait(false);

                var authRaw = await conn.ReceiveMessageAsync(10_000, ct).ConfigureAwait(false);
                if (authRaw is null || authRaw.Value.MessageType != WebSocketMessageType.Text)
                    return;

                var authJson = authRaw.Value.AsUtf8Text();
                var firstType = ControlMessageParser.PeekType(authJson);
                if (firstType == "pair_req")
                {
                    await HandlePairingHandshakeAsync(conn, authJson, nonce, remoteIp, ct).ConfigureAwait(false);
                    return;
                }

                if (firstType != "auth")
                    return;

                var auth = ControlMessageParser.Deserialize<AuthMessage>(authJson);
                if (auth.V != ProtocolConstants.ProtocolVersion ||
                    !string.Equals(auth.GroupId, _keys.GroupId, StringComparison.OrdinalIgnoreCase) ||
                    string.IsNullOrWhiteSpace(auth.DeviceId))
                {
                    await conn.SendControlAsync(AuthErrorMessage.Create("INVALID_AUTH", "Group mismatch."), ct).ConfigureAwait(false);
                    return;
                }

                var expectedSig = SyncCrypto.ComputeClientAuthSignature(_keys.AuthKey, nonce, _keys.GroupId, auth.DeviceId.Trim(), auth.Platform.Trim().ToLowerInvariant());
                if (!SyncCrypto.VerifyHexSignature(expectedSig, auth.Sig))
                {
                    await conn.SendControlAsync(AuthErrorMessage.Create("INVALID_AUTH", "Invalid LAN signature."), ct).ConfigureAwait(false);
                    return;
                }

                peer = new LanPeerConnection(
                    auth.DeviceId.Trim(),
                    string.IsNullOrWhiteSpace(auth.DeviceName) ? auth.DeviceId : auth.DeviceName.Trim(),
                    auth.Platform.Trim().ToLowerInvariant(),
                    remoteIp,
                    conn);

                if (_peers.TryGetValue(peer.DeviceId, out var oldPeer))
                    await oldPeer.Connection.TryCloseAsync(WebSocketCloseStatus.NormalClosure, "replaced").ConfigureAwait(false);

                _peers[peer.DeviceId] = peer;
                AppLogger.Info("LanServer", $"LAN peer authenticated: device={peer.DeviceId}, platform={peer.Platform}, name={peer.DeviceName}");
                PeersChanged?.Invoke();

                var serverSig = SyncCrypto.ComputeServerAuthSignature(_keys.AuthKey, nonce, _keys.GroupId, _localDeviceId);
                var latestMeta = _getLatestEnvelope()?.ToLatestMeta();
                var selfPeer = new List<PeerInfo> { new(_localDeviceId, _localDeviceName, ProtocolConstants.PlatformWindows) };

                await conn.SendControlAsync(
                    AuthOkMessage.Create(Guid.NewGuid().ToString("N")[..12], selfPeer, latestMeta, _localDeviceId, serverSig),
                    ct).ConfigureAwait(false);

                while (conn.IsOpen && !ct.IsCancellationRequested)
                {
                    var incoming = await conn.ReceiveMessageAsync(ProtocolConstants.ReadIdleTimeoutMs, ct).ConfigureAwait(false);
                    if (incoming is null) break;

                    if (incoming.Value.MessageType == WebSocketMessageType.Text)
                    {
                        var json = incoming.Value.AsUtf8Text();
                        switch (ControlMessageParser.PeekType(json))
                        {
                            case "ping":
                            {
                                var ping = ControlMessageParser.Deserialize<PingMessage>(json);
                                await conn.SendControlAsync(PongMessage.Create(ping.Seq, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), ct).ConfigureAwait(false);
                                break;
                            }
                            case "pong":
                            {
                                var pong = ControlMessageParser.Deserialize<PongMessage>(json);
                                peer.CompletePong(pong.Seq);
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
                                if (string.Equals(del.SenderId, peer.DeviceId, StringComparison.Ordinal) &&
                                    !string.IsNullOrWhiteSpace(del.EventId))
                                {
                                    DeleteItemReceived?.Invoke(del, peer.DeviceId);
                                }
                                break;
                            }
                            case "delete_items":
                            {
                                var batch = ControlMessageParser.Deserialize<DeleteItemsMessage>(json);
                                if (string.Equals(batch.SenderId, peer.DeviceId, StringComparison.Ordinal) &&
                                    batch.EventIds is { Count: > 0 })
                                {
                                    var sanitizedIds = batch.EventIds
                                        .Where(id => !string.IsNullOrWhiteSpace(id))
                                        .Select(id => id.Trim())
                                        .Distinct(StringComparer.Ordinal)
                                        .Take(ProtocolConstants.MaxDeleteItemsBatchSize)
                                        .ToList();
                                    if (sanitizedIds.Count > 0)
                                    {
                                        DeleteItemsReceived?.Invoke(
                                            DeleteItemsMessage.Create(sanitizedIds, peer.DeviceId, batch.Ts),
                                            peer.DeviceId);
                                    }
                                }
                                break;
                            }
                            case "pull_latest":
                            {
                                var pull = ControlMessageParser.Deserialize<PullLatestMessage>(json);
                                var latest = _getLatestEnvelope();
                                if (latest is not null &&
                                    (pull.EventId == "*" || string.Equals(latest.EventId, pull.EventId, StringComparison.Ordinal)))
                                {
                                    foreach (var frame in BinaryChunkCodec.SplitIntoFrames(latest, isBackfill: true))
                                        await conn.SendBinaryAsync(frame, ct).ConfigureAwait(false);
                                }
                                break;
                            }
                            case "file_offer":
                            {
                                var offer = ControlMessageParser.Deserialize<FileOfferMessage>(json);
                                FileStreamCodec.ValidateOffer(offer);
                                if (string.Equals(offer.SenderId, peer.DeviceId, StringComparison.Ordinal))
                                    FileOfferReceived?.Invoke(offer, peer.DeviceId, conn);
                                break;
                            }
                            case "file_ack":
                            {
                                var fileAck = ControlMessageParser.Deserialize<FileAckMessage>(json);
                                if (string.Equals(fileAck.ReceiverId, peer.DeviceId, StringComparison.Ordinal))
                                    FileAckReceived?.Invoke(fileAck, peer.DeviceId);
                                break;
                            }
                            case "file_done":
                            {
                                var done = ControlMessageParser.Deserialize<FileDoneMessage>(json);
                                if (string.Equals(done.SenderId, peer.DeviceId, StringComparison.Ordinal))
                                    FileDoneReceived?.Invoke(done, peer.DeviceId);
                                break;
                            }
                            case "file_cancel":
                            {
                                var cancel = ControlMessageParser.Deserialize<FileCancelMessage>(json);
                                if (string.Equals(cancel.ActorId, peer.DeviceId, StringComparison.Ordinal))
                                    FileCancelReceived?.Invoke(cancel, peer.DeviceId);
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
                            if (string.Equals(decodedFile.Header.SenderId, peer.DeviceId, StringComparison.Ordinal))
                                FileChunkReceived?.Invoke(decodedFile, peer.DeviceId);
                            continue;
                        }

                        var completed = peer.Reassembler.AddFrame(payload);
                        if (completed is not null)
                        {
                            EnvelopeReceived?.Invoke(
                                completed.Envelope,
                                peer.DeviceId,
                                (ackMsg, token) => conn.SendControlAsync(ackMsg, token));
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Normal server shutdown.
        }
        catch (OperationCanceledException)
        {
            AppLogger.Warn("LanServer", $"LAN peer session timed out: device={peer?.DeviceId ?? "unauthenticated"}");
        }
        catch (Exception ex)
        {
            AppLogger.Warn("LanServer", $"LAN peer session ended ({peer?.DeviceId ?? "unauthenticated"}): {ex.Message}", ex);
        }
        finally
        {
            peer?.CancelPendingPongs();
            if (peer is not null && _peers.TryGetValue(peer.DeviceId, out var current) && ReferenceEquals(current, peer))
            {
                _peers.TryRemove(peer.DeviceId, out _);
                AppLogger.Info("LanServer", $"LAN peer disconnected: device={peer.DeviceId}");
                PeersChanged?.Invoke();
                PeerDisconnected?.Invoke(peer.DeviceId);
            }
        }
    }

    private async Task HandlePairingHandshakeAsync(
        WebSocketConnection conn,
        string pairReqJson,
        string challengeNonce,
        string remoteIp,
        CancellationToken ct)
    {
        if (_pairApprovalHandler is null || _getPairingSecrets is null)
        {
            await conn.SendControlAsync(PairErrorMessage.Create("UNSUPPORTED", "当前电脑未开启局域网配对确认"), ct).ConfigureAwait(false);
            return;
        }

        PairRequestMessage req;
        byte[] clientPubSpki;
        try
        {
            req = ControlMessageParser.Deserialize<PairRequestMessage>(pairReqJson);
            if (req.V != ProtocolConstants.ProtocolVersion || string.IsNullOrWhiteSpace(req.DeviceId) || string.IsNullOrWhiteSpace(req.PubKey))
                throw new InvalidDataException("配对请求参数无效");
            clientPubSpki = Convert.FromBase64String(req.PubKey);
        }
        catch (Exception ex)
        {
            await conn.SendControlAsync(PairErrorMessage.Create("INVALID_REQUEST", ex.Message), ct).ConfigureAwait(false);
            return;
        }

        using var serverKp = SyncCrypto.CreatePairingKeyPair();
        byte[] serverPubSpki;
        byte[] sharedSecret;
        string sasCode;
        try
        {
            serverPubSpki = SyncCrypto.ExportPairingPublicKey(serverKp);
            sharedSecret = SyncCrypto.DerivePairingSharedSecret(serverKp, clientPubSpki);
            sasCode = SyncCrypto.ComputePairingSasCode(sharedSecret, challengeNonce, clientPubSpki, serverPubSpki);
        }
        catch (Exception ex)
        {
            await conn.SendControlAsync(PairErrorMessage.Create("CRYPTO_ERROR", $"密钥交换失败: {ex.Message}"), ct).ConfigureAwait(false);
            return;
        }

        await conn.SendControlAsync(
            PairVerifyMessage.Create(_localDeviceId, _localDeviceName, Convert.ToBase64String(serverPubSpki)),
            ct).ConfigureAwait(false);

        var approvalReq = new PairApprovalRequest(
            req.DeviceId.Trim(),
            string.IsNullOrWhiteSpace(req.DeviceName) ? req.DeviceId.Trim() : req.DeviceName.Trim(),
            string.IsNullOrWhiteSpace(req.Platform) ? "unknown" : req.Platform.Trim().ToLowerInvariant(),
            remoteIp,
            sasCode);

        using var approvalCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        approvalCts.CancelAfter(TimeSpan.FromSeconds(60));

        bool approved;
        try
        {
            approved = await _pairApprovalHandler(approvalReq, approvalCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await conn.SendControlAsync(PairErrorMessage.Create("TIMEOUT", "电脑端确认超时"), CancellationToken.None).ConfigureAwait(false);
            return;
        }

        if (!approved)
        {
            await conn.SendControlAsync(PairErrorMessage.Create("REJECTED", "电脑端已拒绝此次配对请求"), ct).ConfigureAwait(false);
            return;
        }

        var secrets = _getPairingSecrets();
        var (pairNonce, cipher) = SyncCrypto.EncryptPairSecrets(
            sharedSecret,
            challengeNonce,
            clientPubSpki,
            serverPubSpki,
            approvalReq.DeviceId,
            _localDeviceId,
            secrets);

        await conn.SendControlAsync(
            PairOkMessage.Create(Convert.ToBase64String(pairNonce), Convert.ToBase64String(cipher)),
            ct).ConfigureAwait(false);
    }

    private static async Task<string?> ReadWebSocketUpgradeKeyAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[8192];
        var total = 0;
        var headerEnd = -1;

        while (total < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct).ConfigureAwait(false);
            if (n <= 0) return null;
            total += n;

            for (var i = Math.Max(0, total - n - 3); i <= total - 4; i++)
            {
                if (buffer[i] == '\r' && buffer[i + 1] == '\n' && buffer[i + 2] == '\r' && buffer[i + 3] == '\n')
                {
                    headerEnd = i + 4;
                    break;
                }
            }

            if (headerEnd > 0) break;
        }

        if (headerEnd <= 0) return null;

        var headerText = Encoding.ASCII.GetString(buffer, 0, headerEnd);
        var lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0 || !lines[0].StartsWith("GET ", StringComparison.OrdinalIgnoreCase))
            return null;

        string? wsKey = null;
        var isUpgrade = false;
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var name = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();

            if (name.Equals("Sec-WebSocket-Key", StringComparison.OrdinalIgnoreCase))
                wsKey = value;
            else if (name.Equals("Upgrade", StringComparison.OrdinalIgnoreCase) &&
                     value.Contains("websocket", StringComparison.OrdinalIgnoreCase))
                isUpgrade = true;
        }

        return isUpgrade && !string.IsNullOrWhiteSpace(wsKey) ? wsKey : null;
    }

    public async ValueTask DisposeAsync()
    {
        if (_cts is not null)
        {
            await _cts.CancelAsync().ConfigureAwait(false);
            _cts.Dispose();
        }

        try { _listener?.Stop(); } catch { }

        foreach (var peer in _peers.Values)
            await peer.Connection.DisposeAsync().ConfigureAwait(false);
        _peers.Clear();

        if (_acceptLoop is not null)
        {
            try { await _acceptLoop.ConfigureAwait(false); } catch { }
        }
    }
}
