using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using ClipSync.Protocol.Crypto;
using ClipSync.Protocol.Wire;
using ClipSync.Windows.Storage;

namespace ClipSync.Windows.Network.P2p;

/// <summary>
/// Windows 端 P2P 文件直连会话管理器（基于 libdatachannel + 中转加密信令）。
/// 负责按设备缓存 DataChannel、虚拟网卡候选过滤、双端并发 Offer 冲突消解、32 KiB 子分包背压与 3 分钟空闲自动释放。
/// </summary>
public sealed class P2pTransportManager : IAsyncDisposable
{
    private static readonly string[] ExcludedVirtualNicKeywords =
        ["vethernet", "wsl", "hyper-v", "docker", "vmware", "virtualbox", "loopback", "bluetooth", "teredo", "isatap"];

    private readonly DerivedKeys _keys;
    private readonly string _localDeviceId;
    private readonly Func<bool> _isP2pEnabled;
    private readonly Func<IReadOnlyList<string>> _getStunServers;
    private readonly Func<P2pSignalMessage, CancellationToken, Task<bool>> _sendSignalAsync;

    private readonly ConcurrentDictionary<string, PeerP2pSession> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ConcurrentQueue<(string Candidate, string Mid)>> _earlyCandidates = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _closedOfferSessions = new(StringComparer.Ordinal);
    private readonly StunServerSelector _stunSelector = new();
    private readonly CancellationTokenSource _rootCts = new();
    private readonly Task _maintenanceTask;
    private int _disposed;

    public bool IsNativeAvailable => LibDataChannelNative.TryEnsureLoaded();
    public bool CanAdvertiseP2p => _isP2pEnabled() && IsNativeAvailable;

    public event Action<FileOfferMessage, StreamTransportChannel>? FileOfferReceived;
    public event Action<DecodedFileChunkFrame, string>? FileChunkReceived;
    public event Action<FileDoneMessage, string>? FileDoneReceived;
    public event Action<FileAckMessage, string>? FileAckReceived;
    public event Action<FileCancelMessage, string>? FileCancelReceived;
    public event Action<string>? ChannelDisconnected;

    public P2pTransportManager(
        DerivedKeys keys,
        string localDeviceId,
        Func<bool> isP2pEnabled,
        Func<IReadOnlyList<string>> getStunServers,
        Func<P2pSignalMessage, CancellationToken, Task<bool>> sendSignalAsync)
    {
        _keys = keys;
        _localDeviceId = localDeviceId;
        _isP2pEnabled = isP2pEnabled;
        _getStunServers = getStunServers;
        _sendSignalAsync = sendSignalAsync;
        _maintenanceTask = Task.Run(() => MaintenanceLoopAsync(_rootCts.Token));
    }

    public StreamTransportChannel? GetCachedChannel(string peerId)
    {
        if (Volatile.Read(ref _disposed) != 0 || !_isP2pEnabled()) return null;
        if (_sessions.TryGetValue(peerId, out var session) && session.IsReady)
        {
            session.TouchActivity();
            return session.AsStreamChannel();
        }
        return null;
    }

    public bool CanAttemptP2p(string peerId, long fileSizeBytes, bool peerSupportsP2p)
    {
        if (Volatile.Read(ref _disposed) != 0 || !_isP2pEnabled() || !IsNativeAvailable)
            return false;
        if (GetCachedChannel(peerId) is not null)
            return true;
        return peerSupportsP2p && fileSizeBytes >= ProtocolConstants.P2pMinFileSizeBytes;
    }

    /// <summary>
    /// 获取或按需建立到目标设备的 P2P DataChannel（受 P2pConnectTimeoutMs 约束，失败返回 null 以无缝回退中转）。
    /// </summary>
    public async Task<StreamTransportChannel?> TryAcquireChannelAsync(
        string peerId,
        long fileSizeBytes,
        CancellationToken ct)
    {
        if (Volatile.Read(ref _disposed) != 0 || !_isP2pEnabled() || !IsNativeAvailable)
            return null;

        if (_sessions.TryGetValue(peerId, out var existing))
        {
            if (existing.IsReady)
            {
                existing.TouchActivity();
                return existing.AsStreamChannel();
            }
            if (!existing.IsClosed)
            {
                var reusedOk = await existing.WaitUntilReadyAsync(ProtocolConstants.P2pConnectTimeoutMs, ct).ConfigureAwait(false);
                if (reusedOk && existing.IsReady)
                    return existing.AsStreamChannel();
            }
        }

        if (fileSizeBytes < ProtocolConstants.P2pMinFileSizeBytes)
            return null;

        var sessionId = Guid.NewGuid().ToString("N")[..16];
        var stunServers = await _stunSelector.SelectAsync(_getStunServers(), ct).ConfigureAwait(false);
        var session = CreateSession(peerId, sessionId, isInitiator: true, stunServers);

        if (!_sessions.TryAdd(peerId, session))
        {
            if (_sessions.TryGetValue(peerId, out var concurrent) && !concurrent.IsClosed)
            {
                DisposeSessionAsync(session, sendCloseSignal: false);
                var ok = await concurrent.WaitUntilReadyAsync(ProtocolConstants.P2pConnectTimeoutMs, ct).ConfigureAwait(false);
                return ok && concurrent.IsReady ? concurrent.AsStreamChannel() : null;
            }
            _sessions[peerId] = session;
        }

        try
        {
            AppLogger.Info("P2P", $"Initiating P2P hole-punch to {peerId} (session={sessionId}, stun={stunServers.FirstOrDefault() ?? "none"})");
            session.StartAsInitiator();

            var ready = await session.WaitUntilReadyAsync(ProtocolConstants.P2pConnectTimeoutMs, ct).ConfigureAwait(false);
            if (ready && session.IsReady)
            {
                session.TouchActivity();
                return session.AsStreamChannel();
            }

            AppLogger.Info("P2P", $"P2P connect to {peerId} did not succeed within budget (session={sessionId}, {session.FormatDiagnostics()}); falling back to Relay.");
            RemoveAndDisposeSession(peerId, session, sendCloseSignal: true);
            return null;
        }
        catch (OperationCanceledException)
        {
            RemoveAndDisposeSession(peerId, session, sendCloseSignal: true);
            throw;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("P2P", $"P2P initiation error for {peerId}: {ex.Message}");
            RemoveAndDisposeSession(peerId, session, sendCloseSignal: false);
            return null;
        }
    }

    public void HandleIncomingSignal(P2pSignalMessage message)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        if (!string.Equals(message.TargetDeviceId, _localDeviceId, StringComparison.Ordinal)) return;
        if (string.Equals(message.SenderId, _localDeviceId, StringComparison.Ordinal)) return;

        P2pSignalPayload payload;
        try
        {
            payload = SyncCrypto.DecryptP2pSignal(_keys, message);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("P2P", $"Failed to decrypt p2p_signal from {message.SenderId}: {ex.Message}");
            return;
        }

        var peerId = message.SenderId;
        var sessionId = message.SessionId;

        switch (payload.Kind)
        {
            case P2pSignalPayload.KindOffer:
                HandleIncomingOffer(peerId, sessionId, payload.Sdp);
                break;

            case P2pSignalPayload.KindAnswer:
                if (_sessions.TryGetValue(peerId, out var answerTarget) &&
                    string.Equals(answerTarget.SessionId, sessionId, StringComparison.Ordinal) &&
                    !string.IsNullOrWhiteSpace(payload.Sdp))
                {
                    answerTarget.ApplyRemoteDescription(payload.Sdp, "answer");
                    FlushEarlyCandidates(peerId, sessionId, answerTarget);
                }
                break;

            case P2pSignalPayload.KindCandidate:
                if (!string.IsNullOrWhiteSpace(payload.Candidate))
                {
                    var mid = payload.Mid ?? "0";
                    if (_sessions.TryGetValue(peerId, out var candTarget) &&
                        string.Equals(candTarget.SessionId, sessionId, StringComparison.Ordinal))
                    {
                        candTarget.AddOrQueueRemoteCandidate(payload.Candidate, mid);
                    }
                    else
                    {
                        var queue = _earlyCandidates.GetOrAdd(EarlyKey(peerId, sessionId), _ => new());
                        if (queue.Count < 64)
                            queue.Enqueue((payload.Candidate, mid));
                    }
                }
                break;

            case P2pSignalPayload.KindReject:
            case P2pSignalPayload.KindClose:
                var closeKey = EarlyKey(peerId, sessionId);
                if (_sessions.TryGetValue(peerId, out var closing) &&
                    string.Equals(closing.SessionId, sessionId, StringComparison.Ordinal))
                {
                    var diagSuffix = closing.HasEverOpened ? string.Empty : $", {closing.FormatDiagnostics()}";
                    AppLogger.Info("P2P", $"Remote peer {peerId} sent p2p {payload.Kind} (session={sessionId}, reason={payload.Reason}{diagSuffix})");
                    RemoveAndDisposeSession(peerId, closing, sendCloseSignal: false);
                }
                else
                {
                    _closedOfferSessions[closeKey] = Environment.TickCount64;
                }
                _earlyCandidates.TryRemove(closeKey, out _);
                break;
        }
    }

    /// <summary>
    /// 在中转认证完成后异步预热首选 STUN 探测缓存（优先当前中转站 STUN，失败回退存活公共 STUN）。
    /// </summary>
    public void PrewarmStunServers()
    {
        if (Volatile.Read(ref _disposed) != 0 || !_isP2pEnabled() || !IsNativeAvailable) return;
        _ = Task.Run(async () =>
        {
            try
            {
                var candidates = _getStunServers();
                if (candidates.Count <= 1 || _stunSelector.GetCached(candidates) is not null) return;
                var selected = await _stunSelector.SelectAsync(candidates, _rootCts.Token).ConfigureAwait(false);
                AppLogger.Info("P2P", $"Prewarmed preferred STUN server: {selected.FirstOrDefault() ?? "none"} (from {candidates.Count} candidates)");
            }
            catch { }
        });
    }

    public void InvalidateAll(string reason)
    {
        _stunSelector.Invalidate();
        _closedOfferSessions.Clear();
        var snapshot = _sessions.ToArray();
        _earlyCandidates.Clear();
        if (snapshot.Length == 0) return;
        AppLogger.Info("P2P", $"Invalidating {snapshot.Length} P2P session(s): {reason}");
        foreach (var (peerId, session) in snapshot)
        {
            RemoveAndDisposeSession(peerId, session, sendCloseSignal: false);
        }
    }

    public void InvalidateIdleSessions(string reason)
    {
        _stunSelector.Invalidate();
        foreach (var (peerId, session) in _sessions.ToArray())
        {
            if (session.IsIdleSince(TimeSpan.FromSeconds(5)))
            {
                AppLogger.Info("P2P", $"Closing idle P2P session to {peerId}: {reason}");
                RemoveAndDisposeSession(peerId, session, sendCloseSignal: false);
            }
        }
    }

    private void HandleIncomingOffer(string peerId, string sessionId, string? sdp)
    {
        if (string.IsNullOrWhiteSpace(sdp)) return;

        if (!_isP2pEnabled() || !IsNativeAvailable)
        {
            _ = SendEncryptedSignalAsync(peerId, sessionId, seq: 1,
                new P2pSignalPayload(P2pSignalPayload.KindReject, Reason: "p2p_disabled"));
            return;
        }

        var rawStuns = _getStunServers();
        var cachedStuns = _stunSelector.GetCached(rawStuns);
        if (cachedStuns is not null || rawStuns.Count <= 1)
        {
            AcceptIncomingOfferWithStuns(peerId, sessionId, sdp, cachedStuns ?? rawStuns);
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var selected = await _stunSelector.SelectAsync(rawStuns, _rootCts.Token).ConfigureAwait(false);
                if (Volatile.Read(ref _disposed) != 0) return;
                if (_closedOfferSessions.TryRemove(EarlyKey(peerId, sessionId), out _)) return;
                AcceptIncomingOfferWithStuns(peerId, sessionId, sdp, selected);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                AppLogger.Warn("P2P", $"Failed resolving STUN for incoming offer from {peerId}: {ex.Message}");
            }
        });
    }

    private void AcceptIncomingOfferWithStuns(string peerId, string sessionId, string sdp, IReadOnlyList<string> stunServers)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        PruneStaleClosedOffers();
        if (_closedOfferSessions.TryRemove(EarlyKey(peerId, sessionId), out _)) return;

        if (_sessions.TryGetValue(peerId, out var existing) && !existing.IsClosed)
        {
            if (!existing.IsReady && !string.Equals(existing.SessionId, sessionId, StringComparison.Ordinal))
            {
                // Deterministic glare tie-breaker: lexicographically smaller DeviceId is polite and yields.
                var isPolite = string.CompareOrdinal(_localDeviceId, peerId) < 0;
                if (!isPolite)
                {
                    AppLogger.Info("P2P", $"Glare with {peerId}: local is impolite, ignoring remote offer {sessionId}.");
                    return;
                }
                AppLogger.Info("P2P", $"Glare with {peerId}: local is polite, yielding outbound {existing.SessionId} for remote offer {sessionId}.");
                RemoveAndDisposeSession(peerId, existing, sendCloseSignal: false);
            }
            else if (existing.IsReady && !string.Equals(existing.SessionId, sessionId, StringComparison.Ordinal))
            {
                // Peer recreated its P2P session; replace stale cached session.
                RemoveAndDisposeSession(peerId, existing, sendCloseSignal: false);
            }
        }

        var session = CreateSession(peerId, sessionId, isInitiator: false, stunServers);
        _sessions[peerId] = session;

        try
        {
            AppLogger.Info("P2P", $"Accepted P2P offer from {peerId} (session={sessionId}, stun={stunServers.FirstOrDefault() ?? "none"})");
            session.ApplyRemoteDescription(sdp, "offer");
            FlushEarlyCandidates(peerId, sessionId, session);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("P2P", $"Failed handling P2P offer from {peerId}: {ex.Message}");
            RemoveAndDisposeSession(peerId, session, sendCloseSignal: false);
        }
    }

    private void PruneStaleClosedOffers()
    {
        if (_closedOfferSessions.IsEmpty) return;
        var cutoff = Environment.TickCount64 - 30_000;
        foreach (var kv in _closedOfferSessions)
        {
            if (kv.Value < cutoff)
                _closedOfferSessions.TryRemove(kv.Key, out _);
        }
    }

    private PeerP2pSession CreateSession(string peerId, string sessionId, bool isInitiator, IReadOnlyList<string> stunServers)
    {
        var excludedIps = CollectVirtualAdapterIps();
        return new PeerP2pSession(
            this,
            peerId,
            sessionId,
            isInitiator,
            stunServers,
            excludedIps);
    }

    private void FlushEarlyCandidates(string peerId, string sessionId, PeerP2pSession session)
    {
        if (_earlyCandidates.TryRemove(EarlyKey(peerId, sessionId), out var queue))
        {
            while (queue.TryDequeue(out var item))
                session.AddOrQueueRemoteCandidate(item.Candidate, item.Mid);
        }
    }

    private void RemoveAndDisposeSession(string peerId, PeerP2pSession session, bool sendCloseSignal)
    {
        if (_sessions.TryGetValue(peerId, out var current) && ReferenceEquals(current, session))
        {
            _sessions.TryRemove(peerId, out _);
        }
        _earlyCandidates.TryRemove(EarlyKey(peerId, session.SessionId), out _);
        DisposeSessionAsync(session, sendCloseSignal);
    }

    private void DisposeSessionAsync(PeerP2pSession session, bool sendCloseSignal)
    {
        if (sendCloseSignal)
        {
            _ = SendEncryptedSignalAsync(session.PeerId, session.SessionId, session.NextSignalSeq(),
                new P2pSignalPayload(P2pSignalPayload.KindClose, Reason: "local_closed"));
        }
        // Always offload libdatachannel teardown off native callback threads to prevent callback-mutex deadlock.
        _ = Task.Run(() => session.Dispose());
    }

    internal async Task<bool> SendEncryptedSignalAsync(string peerId, string sessionId, long seq, P2pSignalPayload payload)
    {
        if (Volatile.Read(ref _disposed) != 0) return false;
        try
        {
            var msg = SyncCrypto.EncryptP2pSignal(_keys, sessionId, _localDeviceId, peerId, seq, payload);
            var sent = await _sendSignalAsync(msg, CancellationToken.None).ConfigureAwait(false);
            if (!sent)
                AppLogger.Warn("P2P", $"Relay did not send p2p_signal ({payload.Kind}) to {peerId} (session={sessionId}, seq={seq})");
            return sent;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("P2P", $"Failed sending p2p_signal ({payload.Kind}) to {peerId}: {ex.Message}");
            return false;
        }
    }

    internal void NotifyChannelDisconnected(string peerId, PeerP2pSession session)
    {
        var removed = false;
        if (_sessions.TryGetValue(peerId, out var current) && ReferenceEquals(current, session))
        {
            removed = _sessions.TryRemove(peerId, out _);
        }
        if (removed)
        {
            ChannelDisconnected?.Invoke(session.ChannelId);
        }
        _ = Task.Run(() => session.Dispose());
    }

    internal void DispatchDecodedMessage(PeerP2pSession session, P2pDecodedMessage msg)
    {
        switch (msg.Type)
        {
            case P2pFrameType.KeepalivePing:
                try
                {
                    var ts = P2pDataChannelCodec.DecodeKeepaliveTimestamp(msg.Payload);
                    session.SendKeepalivePong(ts);
                }
                catch { }
                break;

            case P2pFrameType.KeepalivePong:
                session.TouchKeepalive();
                break;

            case P2pFrameType.TextControl:
                session.TouchActivity();
                DispatchControlText(session, msg.AsUtf8Text());
                break;

            case P2pFrameType.BinaryFileChunk:
                session.TouchActivity();
                try
                {
                    var decoded = FileStreamCodec.DecodeChunkFrame(msg.Payload);
                    if (string.Equals(decoded.Header.SenderId, session.PeerId, StringComparison.Ordinal))
                        FileChunkReceived?.Invoke(decoded, session.ChannelId);
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("P2P", $"Malformed binary file chunk on {session.ChannelId}: {ex.Message}");
                }
                break;
        }
    }

    private void DispatchControlText(PeerP2pSession session, string json)
    {
        try
        {
            switch (ControlMessageParser.PeekType(json))
            {
                case "file_offer":
                {
                    var offer = ControlMessageParser.Deserialize<FileOfferMessage>(json);
                    FileStreamCodec.ValidateOffer(offer);
                    if (string.Equals(offer.SenderId, session.PeerId, StringComparison.Ordinal))
                        FileOfferReceived?.Invoke(offer, session.AsStreamChannel());
                    break;
                }
                case "file_ack":
                {
                    var ack = ControlMessageParser.Deserialize<FileAckMessage>(json);
                    if (string.Equals(ack.ReceiverId, session.PeerId, StringComparison.Ordinal))
                        FileAckReceived?.Invoke(ack, session.ChannelId);
                    break;
                }
                case "file_done":
                {
                    var done = ControlMessageParser.Deserialize<FileDoneMessage>(json);
                    if (string.Equals(done.SenderId, session.PeerId, StringComparison.Ordinal))
                        FileDoneReceived?.Invoke(done, session.ChannelId);
                    break;
                }
                case "file_cancel":
                {
                    var cancel = ControlMessageParser.Deserialize<FileCancelMessage>(json);
                    if (string.Equals(cancel.ActorId, session.PeerId, StringComparison.Ordinal))
                        FileCancelReceived?.Invoke(cancel, session.ChannelId);
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("P2P", $"Malformed control message on {session.ChannelId}: {ex.Message}");
        }
    }

    private async Task MaintenanceLoopAsync(CancellationToken ct)
    {
        var idleTtl = TimeSpan.FromMilliseconds(ProtocolConstants.P2pIdleTimeoutMs);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(ProtocolConstants.P2pKeepaliveIntervalMs, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            foreach (var (peerId, session) in _sessions.ToArray())
            {
                if (session.IsClosed)
                {
                    RemoveAndDisposeSession(peerId, session, sendCloseSignal: false);
                    continue;
                }
                if (session.IsReady)
                {
                    if (session.IsIdleSince(idleTtl))
                    {
                        AppLogger.Info("P2P", $"Closing idle cached P2P channel to {peerId} after {ProtocolConstants.P2pIdleTimeoutMs / 1000}s.");
                        RemoveAndDisposeSession(peerId, session, sendCloseSignal: true);
                    }
                    else
                    {
                        session.SendKeepalivePing();
                    }
                }
            }
        }
    }

    private static string EarlyKey(string peerId, string sessionId) => $"{peerId}|{sessionId}";

    private static HashSet<string> CollectVirtualAdapterIps()
    {
        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                var desc = $"{nic.Name} {nic.Description}".ToLowerInvariant();
                var isVirtual = nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel ||
                                ExcludedVirtualNicKeywords.Any(k => desc.Contains(k));
                if (!isVirtual) continue;

                foreach (var uni in nic.GetIPProperties().UnicastAddresses)
                {
                    excluded.Add(StripScopeId(uni.Address.ToString()));
                }
            }
        }
        catch { }
        return excluded;
    }

    internal static bool ShouldFilterCandidate(string candidate, HashSet<string> excludedVirtualIps)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return true;
        // Standard SDP ICE candidate format: "candidate:<foundation> <comp> <proto> <prio> <ip> <port> typ <type> ..."
        var parts = candidate.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 8) return false;
        var ipRaw = StripScopeId(parts[4]);
        if (excludedVirtualIps.Contains(ipRaw)) return true;
        if (IPAddress.TryParse(ipRaw, out var ip))
        {
            if (IPAddress.IsLoopback(ip)) return true;
            if (ip.AddressFamily == AddressFamily.InterNetwork)
            {
                var b = ip.GetAddressBytes();
                if (b[0] == 169 && b[1] == 254) return true; // IPv4 link-local
            }
            else if (ip.AddressFamily == AddressFamily.InterNetworkV6 && ip.IsIPv6LinkLocal)
            {
                return true; // fe80:: link-local
            }
        }
        return false;
    }

    private static string StripScopeId(string ipText)
    {
        var pct = ipText.IndexOf('%');
        return pct >= 0 ? ipText[..pct] : ipText;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _rootCts.CancelAsync().ConfigureAwait(false);
        try { await _maintenanceTask.ConfigureAwait(false); } catch { }
        _rootCts.Dispose();
        InvalidateAll("engine_disposed");
    }

    internal sealed class PeerP2pSession : IDisposable
    {
        private readonly P2pTransportManager _owner;
        private readonly NativePeerConnection _pc;
        private readonly HashSet<string> _excludedVirtualIps;
        private readonly Lock _gate = new();
        private readonly Queue<(string Candidate, string Mid)> _pendingRemoteCandidates = new();
        private readonly P2pFrameReassembler _reassembler = new();
        private readonly SemaphoreSlim _sendLock = new(1, 1);
        private readonly TaskCompletionSource<bool> _readyTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private NativeDataChannel? _dc;
        private TaskCompletionSource<bool> _bufferLowTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _remoteDescriptionSet;
        private long _signalSeq;
        private uint _nextMessageId;
        private long _lastTransferActivityTicks = DateTimeOffset.UtcNow.UtcTicks;
        private long _lastKeepaliveTicks = DateTimeOffset.UtcNow.UtcTicks;
        private readonly long _createdTickMs = Environment.TickCount64;
        private int _everOpened;
        private int _localHostCandidates;
        private int _localSrflxCandidates;
        private int _remoteHostCandidates;
        private int _remoteSrflxCandidates;
        private int _signalSendFailures;
        private string _localDescKind = "none";
        private RtcState _lastPeerState = RtcState.New;
        private RtcIceState _lastIceState = RtcIceState.New;
        private int _disposed;

        public string PeerId { get; }
        public string SessionId { get; }
        public string ChannelId => $"p2p:{PeerId}";
        public bool IsClosed => Volatile.Read(ref _disposed) != 0;
        public bool HasEverOpened => Volatile.Read(ref _everOpened) != 0;
        public bool IsReady => Volatile.Read(ref _disposed) == 0 && _dc is { IsOpen: true };

        public PeerP2pSession(
            P2pTransportManager owner,
            string peerId,
            string sessionId,
            bool isInitiator,
            IReadOnlyList<string> stunServers,
            HashSet<string> excludedVirtualIps)
        {
            _owner = owner;
            PeerId = peerId;
            SessionId = sessionId;
            _excludedVirtualIps = excludedVirtualIps;

            _pc = new NativePeerConnection(stunServers, maxMessageSize: ProtocolConstants.P2pSubFramePayloadBytes + P2pDataChannelCodec.HeaderBytes + 1024);
            _pc.LocalDescriptionReady += (sdp, type) =>
            {
                if (IsClosed) return;
                var kind = string.Equals(type, "answer", StringComparison.OrdinalIgnoreCase)
                    ? P2pSignalPayload.KindAnswer
                    : P2pSignalPayload.KindOffer;
                Volatile.Write(ref _localDescKind, kind);
                _ = SendSignalTrackedAsync(new P2pSignalPayload(kind, Sdp: sdp));
            };
            _pc.LocalCandidateReady += (cand, mid) =>
            {
                if (IsClosed || ShouldFilterCandidate(cand, _excludedVirtualIps)) return;
                CountCandidate(cand, isLocal: true);
                _ = SendSignalTrackedAsync(new P2pSignalPayload(P2pSignalPayload.KindCandidate, Candidate: cand, Mid: mid));
            };
            _pc.StateChanged += state =>
            {
                _lastPeerState = state;
                if (state is RtcState.Failed or RtcState.Closed)
                {
                    if (!HasEverOpened && state == RtcState.Failed)
                        AppLogger.Info("P2P", $"PeerConnection failed before open for {PeerId} (session={SessionId}, {FormatDiagnostics()})");
                    _readyTcs.TrySetResult(false);
                    SignalBufferWake(false);
                    _owner.NotifyChannelDisconnected(PeerId, this);
                }
            };
            _pc.IceStateChanged += state =>
            {
                _lastIceState = state;
                if (state == RtcIceState.Failed)
                {
                    if (!HasEverOpened)
                        AppLogger.Info("P2P", $"ICE failed before open for {PeerId} (session={SessionId}, {FormatDiagnostics()})");
                    _readyTcs.TrySetResult(false);
                    SignalBufferWake(false);
                    _owner.NotifyChannelDisconnected(PeerId, this);
                }
            };
            if (!isInitiator)
            {
                _pc.DataChannelReceived += AttachDataChannel;
            }
        }

        public long NextSignalSeq() => Interlocked.Increment(ref _signalSeq);

        public void StartAsInitiator()
        {
            var dc = _pc.CreateDataChannel(ProtocolConstants.P2pDataChannelLabel, ProtocolConstants.P2pBufferedAmountLowWaterBytes);
            AttachDataChannel(dc);
        }

        public void ApplyRemoteDescription(string sdp, string type)
        {
            if (IsClosed) return;
            if (!_pc.SetRemoteDescription(sdp, type))
            {
                _readyTcs.TrySetResult(false);
                return;
            }

            List<(string Candidate, string Mid)> toFlush;
            lock (_gate)
            {
                _remoteDescriptionSet = true;
                toFlush = new List<(string, string)>(_pendingRemoteCandidates.Count);
                while (_pendingRemoteCandidates.Count > 0)
                    toFlush.Add(_pendingRemoteCandidates.Dequeue());
            }

            foreach (var (cand, mid) in toFlush)
                _pc.AddRemoteCandidate(cand, mid);
        }

        public void AddOrQueueRemoteCandidate(string candidate, string mid)
        {
            if (IsClosed) return;
            CountCandidate(candidate, isLocal: false);
            bool applyNow;
            lock (_gate)
            {
                applyNow = _remoteDescriptionSet;
                if (!applyNow && _pendingRemoteCandidates.Count < 64)
                    _pendingRemoteCandidates.Enqueue((candidate, mid));
            }
            if (applyNow)
                _pc.AddRemoteCandidate(candidate, mid);
        }

        public string FormatDiagnostics()
        {
            var elapsed = Environment.TickCount64 - _createdTickMs;
            bool remoteSet;
            int pendingRemote;
            lock (_gate)
            {
                remoteSet = _remoteDescriptionSet;
                pendingRemote = _pendingRemoteCandidates.Count;
            }
            return $"elapsed={elapsed}ms, ice={_lastIceState}, peer={_lastPeerState}, localDesc={Volatile.Read(ref _localDescKind)}, remoteDesc={remoteSet}, localCand={Volatile.Read(ref _localHostCandidates)}h/{Volatile.Read(ref _localSrflxCandidates)}s, remoteCand={Volatile.Read(ref _remoteHostCandidates)}h/{Volatile.Read(ref _remoteSrflxCandidates)}s(q={pendingRemote}), sigFail={Volatile.Read(ref _signalSendFailures)}";
        }

        private async Task SendSignalTrackedAsync(P2pSignalPayload payload)
        {
            var ok = await _owner.SendEncryptedSignalAsync(PeerId, SessionId, NextSignalSeq(), payload).ConfigureAwait(false);
            if (!ok) Interlocked.Increment(ref _signalSendFailures);
        }

        private void CountCandidate(string candidate, bool isLocal)
        {
            if (candidate.Contains(" typ srflx", StringComparison.OrdinalIgnoreCase))
            {
                if (isLocal) Interlocked.Increment(ref _localSrflxCandidates);
                else Interlocked.Increment(ref _remoteSrflxCandidates);
            }
            else if (candidate.Contains(" typ host", StringComparison.OrdinalIgnoreCase))
            {
                if (isLocal) Interlocked.Increment(ref _localHostCandidates);
                else Interlocked.Increment(ref _remoteHostCandidates);
            }
        }

        public async Task<bool> WaitUntilReadyAsync(int timeoutMs, CancellationToken ct)
        {
            if (IsReady) return true;
            if (IsClosed) return false;
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(timeoutMs);
                return await _readyTcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return false;
            }
        }

        public void TouchActivity()
        {
            var now = DateTimeOffset.UtcNow.UtcTicks;
            Interlocked.Exchange(ref _lastTransferActivityTicks, now);
            Interlocked.Exchange(ref _lastKeepaliveTicks, now);
        }

        public void TouchKeepalive() =>
            Interlocked.Exchange(ref _lastKeepaliveTicks, DateTimeOffset.UtcNow.UtcTicks);

        public bool IsIdleSince(TimeSpan duration)
        {
            var last = new DateTimeOffset(Interlocked.Read(ref _lastTransferActivityTicks), TimeSpan.Zero);
            return DateTimeOffset.UtcNow - last >= duration;
        }

        public StreamTransportChannel AsStreamChannel() =>
            new(
                ChannelId,
                "P2P 直连",
                StreamTransportKind.P2p,
                [PeerId],
                SendTextAsync,
                SendBinaryAsync);

        public void SendKeepalivePing()
        {
            if (!IsReady) return;
            var msgId = Interlocked.Increment(ref _nextMessageId);
            var frame = P2pDataChannelCodec.EncodeKeepalive(P2pFrameType.KeepalivePing, msgId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            _ = SendSingleRawSubFrameBestEffortAsync(frame);
        }

        public void SendKeepalivePong(long timestampMs)
        {
            if (!IsReady) return;
            var msgId = Interlocked.Increment(ref _nextMessageId);
            var frame = P2pDataChannelCodec.EncodeKeepalive(P2pFrameType.KeepalivePong, msgId, timestampMs);
            _ = SendSingleRawSubFrameBestEffortAsync(frame);
        }

        private async Task SendSingleRawSubFrameBestEffortAsync(byte[] frame)
        {
            if (IsClosed || !IsReady) return;
            if (!await _sendLock.WaitAsync(200).ConfigureAwait(false)) return;
            try
            {
                var dc = _dc;
                if (dc is { IsOpen: true } && dc.GetBufferedAmount() < ProtocolConstants.P2pBufferedAmountLowWaterBytes)
                    dc.TrySendBinary(frame);
            }
            catch { }
            finally
            {
                _sendLock.Release();
            }
        }

        private Task<bool> SendTextAsync(string text, CancellationToken ct) =>
            SendFramedAsync(P2pFrameType.TextControl, System.Text.Encoding.UTF8.GetBytes(text), ct);

        private Task<bool> SendBinaryAsync(ReadOnlyMemory<byte> payload, CancellationToken ct) =>
            SendFramedAsync(P2pFrameType.BinaryFileChunk, payload, ct);

        private async Task<bool> SendFramedAsync(P2pFrameType type, ReadOnlyMemory<byte> payload, CancellationToken ct)
        {
            if (!IsReady) return false;
            TouchActivity();
            var msgId = Interlocked.Increment(ref _nextMessageId);
            var parts = P2pDataChannelCodec.SplitMessage(type, msgId, payload.Span);

            await _sendLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var dc = _dc;
                if (dc is null || !dc.IsOpen || IsClosed) return false;

                foreach (var part in parts)
                {
                    if (!await WaitForSendBufferAsync(dc, ct).ConfigureAwait(false))
                        return false;
                    if (!dc.TrySendBinary(part))
                        return false;
                }
                TouchActivity();
                return true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return false;
            }
            finally
            {
                _sendLock.Release();
            }
        }

        private async Task<bool> WaitForSendBufferAsync(NativeDataChannel dc, CancellationToken ct)
        {
            var deadline = Environment.TickCount64 + ProtocolConstants.FileStreamAckTimeoutMs;
            while (true)
            {
                if (IsClosed || !dc.IsOpen) return false;
                var buffered = dc.GetBufferedAmount();
                if (buffered < 0) return false;
                if (buffered < ProtocolConstants.P2pBufferedAmountHighWaterBytes) return true;

                Task<bool> waitTask;
                lock (_gate)
                {
                    waitTask = _bufferLowTcs.Task;
                }

                var remaining = deadline - Environment.TickCount64;
                if (remaining <= 0) return false;
                try
                {
                    using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    waitCts.CancelAfter((int)Math.Min(remaining, 250));
                    var ok = await waitTask.WaitAsync(waitCts.Token).ConfigureAwait(false);
                    if (!ok) return false;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // Short poll slice elapsed; re-check dc.GetBufferedAmount() in case event fired before wait.
                }
            }
        }

        private void AttachDataChannel(NativeDataChannel dc)
        {
            _dc = dc;
            dc.Opened += () =>
            {
                Interlocked.Exchange(ref _everOpened, 1);
                TouchActivity();
                var pair = _pc.TryGetSelectedCandidatePair();
                AppLogger.Info("P2P", $"P2P DataChannel opened to {PeerId} (session={SessionId}, elapsed={Environment.TickCount64 - _createdTickMs}ms, pair={pair?.Local} <-> {pair?.Remote})");
                _readyTcs.TrySetResult(true);
            };
            dc.Closed += () =>
            {
                _readyTcs.TrySetResult(false);
                SignalBufferWake(false);
                _owner.NotifyChannelDisconnected(PeerId, this);
            };
            dc.ErrorOccurred += err =>
            {
                AppLogger.Warn("P2P", $"P2P DataChannel error to {PeerId}: {err}");
            };
            dc.BufferedAmountLow += () => SignalBufferWake(true);
            dc.BinaryMessageReceived += raw =>
            {
                if (IsClosed) return;
                try
                {
                    P2pDecodedMessage? completed;
                    lock (_reassembler)
                    {
                        completed = _reassembler.AddSubFrame(raw);
                    }
                    if (completed is not null)
                        _owner.DispatchDecodedMessage(this, completed);
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("P2P", $"Failed decoding P2P sub-frame from {PeerId}: {ex.Message}");
                }
            };
            dc.CheckInitialOpen();
        }

        private void SignalBufferWake(bool canContinue)
        {
            lock (_gate)
            {
                var prev = _bufferLowTcs;
                _bufferLowTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                prev.TrySetResult(canContinue);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _readyTcs.TrySetResult(false);
            SignalBufferWake(false);
            var dc = Interlocked.Exchange(ref _dc, null);
            try { dc?.Dispose(); } catch { }
            try { _pc.Dispose(); } catch { }
            _sendLock.Dispose();
        }
    }
}
