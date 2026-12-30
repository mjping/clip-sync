using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Threading.Channels;
using ClipSync.Protocol.Crypto;
using ClipSync.Protocol.Sync;
using ClipSync.Protocol.Wire;
using ClipSync.Windows.Storage;

namespace ClipSync.Windows.Network;

public sealed record StreamTransportChannel(
    string ChannelId,
    string TransportLabel,
    bool IsLan,
    IReadOnlyList<string> PeerIds,
    Func<string, CancellationToken, Task<bool>> SendTextAsync,
    Func<ReadOnlyMemory<byte>, CancellationToken, Task<bool>> SendBinaryAsync);

public sealed class FileStreamTransferManager : IAsyncDisposable
{
    private readonly DerivedKeys _keys;
    private readonly string _localDeviceId;
    private readonly string _localDeviceName;
    private readonly Func<string> _getDownloadDir;
    private readonly Func<List<StreamTransportChannel>> _getLanChannels;
    private readonly Func<StreamTransportChannel?> _getRelayChannel;
    private readonly DeduplicationCache _dedup;

    private readonly ConcurrentDictionary<string, OutgoingSession> _outgoing = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, IncomingSession> _incoming = new(StringComparer.Ordinal);
    private volatile bool _disposed;

    public event Action<FileTransferItem>? FileTransferAdded;
    public event Action<FileTransferItem>? RemoteFileReceived;

    public FileStreamTransferManager(
        DerivedKeys keys,
        string localDeviceId,
        string localDeviceName,
        Func<string> getDownloadDir,
        Func<List<StreamTransportChannel>> getLanChannels,
        Func<StreamTransportChannel?> getRelayChannel,
        DeduplicationCache dedup)
    {
        _keys = keys;
        _localDeviceId = localDeviceId;
        _localDeviceName = localDeviceName;
        _getDownloadDir = getDownloadDir;
        _getLanChannels = getLanChannels;
        _getRelayChannel = getRelayChannel;
        _dedup = dedup;
    }

    public async Task<string?> SendFileAsync(
        string localFilePath,
        string? targetDeviceId = null,
        string? targetDeviceName = null)
    {
        if (_disposed) return "同步服务已停止";
        if (string.IsNullOrWhiteSpace(localFilePath) || !File.Exists(localFilePath))
            return "文件不存在";

        FileInfo info;
        try
        {
            info = new FileInfo(localFilePath);
        }
        catch (Exception ex)
        {
            return $"读取文件信息失败：{ex.Message}";
        }

        if (info.Length <= 0)
            return $"无法发送空文件：{info.Name}";

        var normalizedTargetId = string.IsNullOrWhiteSpace(targetDeviceId) ? null : targetDeviceId.Trim();
        var targetDisplayName = normalizedTargetId is null
            ? null
            : string.IsNullOrWhiteSpace(targetDeviceName) ? normalizedTargetId : targetDeviceName.Trim();
        var peerDisplayLabel = targetDisplayName is not null ? $"发给 {targetDisplayName}" : _localDeviceName;

        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var transferId = EventIdGenerator.Next();
        var safeName = ClipboardPayload.SanitizeFileName(info.Name);
        var mime = FileSaveHelper.GuessMimeFromFileName(safeName);
        var totalBytes = info.Length;
        var chunkSize = ProtocolConstants.FileStreamChunkSizeBytes;
        var totalChunks = (totalBytes + chunkSize - 1L) / chunkSize;
        var baseNonce = SyncCrypto.GenerateStreamBaseNonce();

        var streamMeta = new FileStreamMeta(
            transferId,
            _localDeviceId,
            _localDeviceName,
            nowMs,
            safeName,
            mime,
            totalBytes,
            chunkSize,
            totalChunks);

        var encryptedMeta = SyncCrypto.EncryptFileMeta(_keys, baseNonce, streamMeta);
        var baseNonceB64 = Convert.ToBase64String(baseNonce);
        var encryptedMetaB64 = Convert.ToBase64String(encryptedMeta);

        _dedup.TryMarkSeen(transferId);

        var transferItem = new FileTransferItem(
            transferId,
            DateTime.Now,
            isIncoming: false,
            safeName,
            mime,
            peerDisplayLabel,
            localFilePath,
            totalBytes,
            "准备中",
            targetDisplayName is not null ? $"等待 {targetDisplayName} 响应..." : "等待对端响应...",
            isError: false,
            isInProgress: true);
        FileTransferAdded?.Invoke(transferItem);

        var lanChannels = _getLanChannels();
        var relayChannel = _getRelayChannel();
        var lanPeerIds = lanChannels.SelectMany(c => c.PeerIds).ToHashSet(StringComparer.Ordinal);
        var relayPeerIds = relayChannel?.PeerIds.ToHashSet(StringComparer.Ordinal) ?? [];

        StreamTransportChannel? targetedLanChannel = null;
        var relayHasTarget = false;
        if (normalizedTargetId is not null)
        {
            targetedLanChannel = lanChannels.FirstOrDefault(c => c.PeerIds.Contains(normalizedTargetId, StringComparer.Ordinal));
            relayHasTarget = relayChannel is not null && relayPeerIds.Contains(normalizedTargetId);
            if (targetedLanChannel is null && !relayHasTarget)
            {
                transferItem.MarkFailed("离线", $"目标设备 {targetDisplayName} 未在线");
                return $"目标设备 {targetDisplayName} 未在线，未能发送：{safeName}";
            }
        }
        else if (lanPeerIds.Count == 0 && relayPeerIds.Count == 0)
        {
            transferItem.MarkFailed("离线", "无在线设备，发送失败");
            return $"未找到在线设备，未能发送：{safeName}";
        }

        var session = new OutgoingSession(transferId, totalChunks, transferItem, normalizedTargetId);
        _outgoing[transferId] = session;

        var activeChannels = new List<StreamTransportChannel>();
        var finalTransportLabel = "离线";
        var sentCancelToRemote = false;

        try
        {
            var ct = session.Cts.Token;

            // Phase 1: Offer negotiation (point-to-point when targetDeviceId is specified; LAN first with Relay failover)
            if (normalizedTargetId is not null)
            {
                var targetIds = new List<string> { normalizedTargetId };
                if (targetedLanChannel is not null)
                {
                    session.RegisterOfferedChannel(targetedLanChannel);
                    var offerJson = ControlMessageParser.Serialize(FileOfferMessage.Create(
                        transferId, _localDeviceId, nowMs, totalBytes, chunkSize, totalChunks,
                        baseNonceB64, encryptedMetaB64, excludeDeviceIds: null, targetDeviceIds: targetIds));
                    ct.ThrowIfCancellationRequested();
                    _ = await targetedLanChannel.SendTextAsync(offerJson, CancellationToken.None).ConfigureAwait(false);

                    await session.WaitForOfferResponsesAsync(
                        expectedPeerCount: 1,
                        timeoutMs: ProtocolConstants.FileOfferLanTimeoutMs,
                        ct: ct).ConfigureAwait(false);

                    if (session.AcceptedReceiverCount == 0 && !session.WasExplicitlyRejected && relayHasTarget && relayChannel is not null)
                    {
                        session.RegisterOfferedChannel(relayChannel);
                        var fallbackOfferJson = ControlMessageParser.Serialize(FileOfferMessage.Create(
                            transferId, _localDeviceId, nowMs, totalBytes, chunkSize, totalChunks,
                            baseNonceB64, encryptedMetaB64, excludeDeviceIds: null, targetDeviceIds: targetIds));
                        ct.ThrowIfCancellationRequested();
                        _ = await relayChannel.SendTextAsync(fallbackOfferJson, CancellationToken.None).ConfigureAwait(false);
                        await session.WaitForAnyAcceptAsync(ProtocolConstants.FileOfferRelayTimeoutMs, ct).ConfigureAwait(false);
                    }
                }
                else if (relayHasTarget && relayChannel is not null)
                {
                    session.RegisterOfferedChannel(relayChannel);
                    var offerJson = ControlMessageParser.Serialize(FileOfferMessage.Create(
                        transferId, _localDeviceId, nowMs, totalBytes, chunkSize, totalChunks,
                        baseNonceB64, encryptedMetaB64, excludeDeviceIds: null, targetDeviceIds: targetIds));
                    ct.ThrowIfCancellationRequested();
                    _ = await relayChannel.SendTextAsync(offerJson, CancellationToken.None).ConfigureAwait(false);
                    await session.WaitForOfferResponsesAsync(
                        expectedPeerCount: 1,
                        timeoutMs: ProtocolConstants.FileOfferRelayTimeoutMs,
                        ct: ct).ConfigureAwait(false);
                }
            }
            else
            {
                var offeredChannels = new Dictionary<string, StreamTransportChannel>(StringComparer.Ordinal);
                foreach (var ch in lanChannels)
                {
                    offeredChannels[ch.ChannelId] = ch;
                    session.RegisterOfferedChannel(ch);
                    var offerJson = ControlMessageParser.Serialize(FileOfferMessage.Create(
                        transferId, _localDeviceId, nowMs, totalBytes, chunkSize, totalChunks,
                        baseNonceB64, encryptedMetaB64, excludeDeviceIds: null));
                    ct.ThrowIfCancellationRequested();
                    _ = await ch.SendTextAsync(offerJson, CancellationToken.None).ConfigureAwait(false);
                }

                var offeredPeerCount = lanPeerIds.Count;
                var hasNonLanRelayPeers = relayChannel is not null && relayPeerIds.Any(id => !lanPeerIds.Contains(id));
                if (relayChannel is not null && (lanChannels.Count == 0 || hasNonLanRelayPeers))
                {
                    offeredChannels[relayChannel.ChannelId] = relayChannel;
                    session.RegisterOfferedChannel(relayChannel);
                    var excludes = lanPeerIds.Count > 0 ? lanPeerIds.ToList() : null;
                    var offerJson = ControlMessageParser.Serialize(FileOfferMessage.Create(
                        transferId, _localDeviceId, nowMs, totalBytes, chunkSize, totalChunks,
                        baseNonceB64, encryptedMetaB64, excludeDeviceIds: excludes));
                    ct.ThrowIfCancellationRequested();
                    _ = await relayChannel.SendTextAsync(offerJson, CancellationToken.None).ConfigureAwait(false);
                    offeredPeerCount = lanPeerIds.Union(relayPeerIds).Count();
                }

                var initialOfferTimeout = lanChannels.Count > 0
                    ? ProtocolConstants.FileOfferLanTimeoutMs
                    : ProtocolConstants.FileOfferRelayTimeoutMs;

                await session.WaitForOfferResponsesAsync(
                    expectedPeerCount: offeredPeerCount,
                    timeoutMs: initialOfferTimeout,
                    ct: ct).ConfigureAwait(false);

                // Failover unresponded LAN peers to Relay if Relay has them online
                if (lanChannels.Count > 0 && relayChannel is not null)
                {
                    var respondedPeers = session.GetRespondedPeerIds();
                    var missingLanPeers = lanPeerIds.Where(id => !respondedPeers.Contains(id) && relayPeerIds.Contains(id)).ToList();
                    if (missingLanPeers.Count > 0)
                    {
                        if (!offeredChannels.ContainsKey(relayChannel.ChannelId))
                        {
                            offeredChannels[relayChannel.ChannelId] = relayChannel;
                            session.RegisterOfferedChannel(relayChannel);
                        }

                        var excludes = respondedPeers.Count > 0 ? respondedPeers.ToList() : null;
                        var fallbackOfferJson = ControlMessageParser.Serialize(FileOfferMessage.Create(
                            transferId, _localDeviceId, nowMs, totalBytes, chunkSize, totalChunks,
                            baseNonceB64, encryptedMetaB64, excludeDeviceIds: excludes));
                        ct.ThrowIfCancellationRequested();
                        _ = await relayChannel.SendTextAsync(fallbackOfferJson, CancellationToken.None).ConfigureAwait(false);

                        var failoverWait = session.AcceptedReceiverCount > 0 ? 2_500 : ProtocolConstants.FileOfferRelayTimeoutMs;
                        await session.WaitForAnyAcceptAsync(failoverWait, ct).ConfigureAwait(false);
                    }
                }
            }

            activeChannels = session.GetActiveAcceptedChannels();
            if (activeChannels.Count == 0)
            {
                var rejectReason = session.LastRejectReason;
                var msg = string.IsNullOrWhiteSpace(rejectReason) ? "对端未响应，发送失败" : $"对端拒绝接收: {rejectReason}";
                transferItem.MarkFailed("离线", msg);
                return $"{msg}（{safeName}）";
            }

            var hasLan = activeChannels.Any(c => c.IsLan);
            var hasRelay = activeChannels.Any(c => !c.IsLan);
            finalTransportLabel = (hasLan, hasRelay) switch
            {
                (true, true) => "局域网+中转",
                (true, false) => "局域网",
                _ => "中转"
            };
            transferItem.UpdateProgress(0, 0, finalTransportLabel, "发送中 0%");

            // Phase 2: Stream chunks with sliding-window backpressure
            await using var fs = new FileStream(
                localFilePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: chunkSize,
                useAsync: true);

            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var readBuf = new byte[chunkSize];
            var sw = Stopwatch.StartNew();
            var lastUiMs = 0L;
            var lastSpeedMs = 0L;
            var lastSpeedBytes = 0L;
            var currentSpeed = 0.0;
            var totalSent = 0L;

            for (long chunkIndex = 0; chunkIndex < totalChunks; chunkIndex++)
            {
                ct.ThrowIfCancellationRequested();

                // Enforce sliding window: allow at most FileStreamWindowChunks unacked chunks in flight
                while (chunkIndex - session.GetMinAckedChunk() >= ProtocolConstants.FileStreamWindowChunks)
                {
                    var progressed = await session.WaitForWindowSpaceAsync(chunkIndex, ProtocolConstants.FileStreamAckTimeoutMs, ct).ConfigureAwait(false);
                    if (!progressed)
                    {
                        if (session.ActiveReceiverCount == 0)
                            throw new TransferAbortedException(session.AbortReason ?? "连接中断", session.WasRemoteCancelled);
                        throw new TransferAbortedException("接收确认超时", remoteCancelled: false);
                    }
                }

                if (session.ActiveReceiverCount == 0)
                    throw new TransferAbortedException(session.AbortReason ?? "连接中断", session.WasRemoteCancelled);

                var expectedChunkLen = (int)Math.Min(chunkSize, totalBytes - totalSent);
                var bytesRead = await ReadExactOrEofAsync(fs, readBuf, expectedChunkLen, ct).ConfigureAwait(false);
                if (bytesRead != expectedChunkLen)
                    throw new TransferAbortedException("源文件在发送过程中发生变化", remoteCancelled: false);

                hasher.AppendData(readBuf, 0, bytesRead);
                var isFinal = chunkIndex == totalChunks - 1;
                var cipherChunk = SyncCrypto.EncryptFileChunk(
                    _keys, baseNonce, transferId, _localDeviceId, chunkIndex, isFinal, readBuf.AsSpan(0, bytesRead));
                var frame = FileStreamCodec.EncodeChunkFrame(
                    new FileChunkHeader(transferId, _localDeviceId, chunkIndex, isFinal),
                    cipherChunk);

                var channelsNow = session.GetActiveAcceptedChannels();
                if (channelsNow.Count == 0)
                    throw new TransferAbortedException(session.AbortReason ?? "连接中断", session.WasRemoteCancelled);

                foreach (var ch in channelsNow)
                {
                    ct.ThrowIfCancellationRequested();
                    var ok = await ch.SendBinaryAsync(frame, CancellationToken.None).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    if (!ok)
                        session.RemoveChannel(ch.ChannelId, "连接中断");
                }

                if (session.ActiveReceiverCount == 0)
                    throw new TransferAbortedException(session.AbortReason ?? "连接中断", session.WasRemoteCancelled);

                totalSent += bytesRead;
                var elapsedMs = sw.ElapsedMilliseconds;
                if (elapsedMs - lastSpeedMs >= 400)
                {
                    var dtSec = (elapsedMs - lastSpeedMs) / 1000.0;
                    if (dtSec > 0)
                        currentSpeed = (totalSent - lastSpeedBytes) / dtSec;
                    lastSpeedMs = elapsedMs;
                    lastSpeedBytes = totalSent;
                }

                if (isFinal || elapsedMs - lastUiMs >= 120)
                {
                    lastUiMs = elapsedMs;
                    var pct = totalSent * 100.0 / totalBytes;
                    transferItem.UpdateProgress(totalSent, currentSpeed, finalTransportLabel, $"发送中 {pct:F0}%");
                }
            }

            // Phase 3: Send encrypted final SHA-256 & wait for receiver commit ACK
            var sha256Hex = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
            var finalMeta = new FileStreamFinal(transferId, totalBytes, totalChunks, sha256Hex);
            var encryptedFinal = SyncCrypto.EncryptFileFinal(_keys, baseNonce, _localDeviceId, finalMeta);
            var doneJson = ControlMessageParser.Serialize(FileDoneMessage.Create(
                transferId,
                _localDeviceId,
                totalBytes,
                totalChunks,
                Convert.ToBase64String(encryptedFinal)));

            transferItem.UpdateProgress(totalBytes, currentSpeed, finalTransportLabel, "等待对端校验保存...");

            foreach (var ch in session.GetActiveAcceptedChannels())
            {
                ct.ThrowIfCancellationRequested();
                var ok = await ch.SendTextAsync(doneJson, CancellationToken.None).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (!ok)
                    session.RemoveChannel(ch.ChannelId, "连接中断");
            }

            var completed = await session.WaitForCompletionAsync(ProtocolConstants.FileStreamAckTimeoutMs, ct).ConfigureAwait(false);
            if (!completed)
            {
                if (session.ActiveReceiverCount == 0)
                    throw new TransferAbortedException(session.AbortReason ?? "连接中断", session.WasRemoteCancelled);
                throw new TransferAbortedException("等待对端校验确认超时", remoteCancelled: false);
            }

            var doneStatus = hasLan && !hasRelay ? "已直连送达" : "已送达";
            AppLogger.Info("FileStream", $"Sent file ok: id={transferId}, name={safeName}, bytes={totalBytes}, transport={finalTransportLabel}");
            transferItem.MarkCompleted(safeName, localFilePath, finalTransportLabel, doneStatus);
            return null;
        }
        catch (OperationCanceledException)
        {
            sentCancelToRemote = true;
            AppLogger.Info("FileStream", $"Send cancelled locally: id={transferId}, name={safeName}");
            await BroadcastCancelAsync(activeChannels, transferId, _localDeviceId, normalizedTargetId, "发送方已取消").ConfigureAwait(false);
            transferItem.MarkCancelled("已取消", finalTransportLabel == "离线" ? "取消" : finalTransportLabel);
            return null;
        }
        catch (TransferAbortedException ex)
        {
            AppLogger.Warn("FileStream", $"Send aborted: id={transferId}, name={safeName}, remoteCancelled={ex.RemoteCancelled}, reason={ex.Message}");
            if (ex.RemoteCancelled)
            {
                transferItem.MarkCancelled(ex.Message, finalTransportLabel);
                return null;
            }

            if (!sentCancelToRemote)
                await BroadcastCancelAsync(activeChannels, transferId, _localDeviceId, normalizedTargetId, ex.Message).ConfigureAwait(false);
            transferItem.MarkFailed(finalTransportLabel, ex.Message);
            return $"{safeName}：{ex.Message}";
        }
        catch (Exception ex)
        {
            AppLogger.Error("FileStream", $"Send failed: id={transferId}, name={safeName}", ex);
            if (!sentCancelToRemote)
                await BroadcastCancelAsync(activeChannels, transferId, _localDeviceId, normalizedTargetId, ex.Message).ConfigureAwait(false);
            transferItem.MarkFailed(finalTransportLabel, $"发送失败: {ex.Message}");
            return $"发送失败（{safeName}）：{ex.Message}";
        }
        finally
        {
            _outgoing.TryRemove(transferId, out _);
            session.Dispose();
        }
    }

    public void CancelTransfer(string transferId)
    {
        if (string.IsNullOrWhiteSpace(transferId)) return;

        if (_outgoing.TryGetValue(transferId, out var outSession))
            outSession.CancelLocally();

        if (_incoming.TryGetValue(transferId, out var inSession))
            inSession.CancelLocally("接收方已取消");
    }

    public void HandleIncomingOffer(
        FileOfferMessage offer,
        StreamTransportChannel replyChannel)
    {
        if (_disposed) return;
        if (string.Equals(offer.SenderId, _localDeviceId, StringComparison.Ordinal)) return;
        if (offer.TargetDeviceIds is { Count: > 0 } &&
            !offer.TargetDeviceIds.Contains(_localDeviceId, StringComparer.Ordinal))
        {
            return;
        }
        if (!_dedup.TryMarkSeen(offer.TransferId)) return;

        FileStreamMeta meta;
        byte[] baseNonce;
        try
        {
            FileStreamCodec.ValidateOffer(offer);
            baseNonce = SyncCrypto.DecodeStreamBaseNonce(offer.BaseNonce);
            meta = SyncCrypto.DecryptFileMeta(_keys, offer);
        }
        catch (Exception ex)
        {
            _ = SendRejectAckAsync(replyChannel, offer, $"元数据校验失败: {ex.Message}");
            return;
        }

        string tempPath;
        FileStream fileStream;
        try
        {
            (tempPath, fileStream) = FileSaveHelper.OpenIncomingTempFile(_getDownloadDir(), offer.TransferId);
        }
        catch (Exception ex)
        {
            _ = SendRejectAckAsync(replyChannel, offer, $"无法创建临时文件: {ex.Message}");
            return;
        }

        var item = new FileTransferItem(
            offer.TransferId,
            DateTime.Now,
            isIncoming: true,
            meta.FileName,
            meta.Mime,
            meta.SenderName,
            string.Empty,
            meta.TotalBytes,
            replyChannel.TransportLabel,
            "接收中 0%",
            isError: false,
            isInProgress: true);

        var session = new IncomingSession(
            offer,
            meta,
            baseNonce,
            tempPath,
            fileStream,
            replyChannel,
            item);

        if (!_incoming.TryAdd(offer.TransferId, session))
        {
            fileStream.Dispose();
            FileSaveHelper.DeleteTempFileQuietly(tempPath);
            return;
        }

        FileTransferAdded?.Invoke(item);

        var acceptAckJson = ControlMessageParser.Serialize(FileAckMessage.Create(
            offer.TransferId,
            offer.SenderId,
            _localDeviceId,
            ackedChunk: -1,
            accepted: true,
            completed: false));

        _ = Task.Run(async () =>
        {
            var ackSent = await replyChannel.SendTextAsync(acceptAckJson, CancellationToken.None).ConfigureAwait(false);
            if (!ackSent)
            {
                await CleanupIncomingAsync(session, committed: false).ConfigureAwait(false);
                _incoming.TryRemove(offer.TransferId, out _);
                _dedup.Remove(offer.TransferId);
                session.Dispose();
                session.Item.MarkFailed(replyChannel.TransportLabel, "连接中断，已清理临时文件");
                return;
            }
            await RunIncomingReceiveLoopAsync(session).ConfigureAwait(false);
        });
    }

    public void HandleIncomingChunk(DecodedFileChunkFrame frame)
    {
        if (!_incoming.TryGetValue(frame.Header.TransferId, out var session))
            return;

        if (!string.Equals(frame.Header.SenderId, session.Offer.SenderId, StringComparison.Ordinal))
            return;

        if (!session.Events.Writer.TryWrite(frame))
            session.FailInternal("接收窗口溢出，已中断");
    }

    public void HandleIncomingDone(FileDoneMessage done)
    {
        if (!_incoming.TryGetValue(done.TransferId, out var session))
            return;

        if (!string.Equals(done.SenderId, session.Offer.SenderId, StringComparison.Ordinal))
            return;

        if (!session.Events.Writer.TryWrite(done))
            session.FailInternal("接收队列已满，已中断");
    }

    public void HandleIncomingAck(FileAckMessage ack, string channelId)
    {
        if (!_outgoing.TryGetValue(ack.TransferId, out var session))
            return;

        if (!string.Equals(ack.SenderId, _localDeviceId, StringComparison.Ordinal))
            return;

        session.OnAckReceived(ack, channelId);
    }

    public void HandleIncomingCancel(FileCancelMessage cancel)
    {
        if (_outgoing.TryGetValue(cancel.TransferId, out var outSession))
        {
            outSession.OnRemoteCancel(cancel.ActorId, cancel.Reason ?? "对端已取消");
        }

        if (_incoming.TryGetValue(cancel.TransferId, out var inSession))
        {
            if (string.Equals(cancel.ActorId, inSession.Offer.SenderId, StringComparison.Ordinal))
                inSession.CancelFromRemote(cancel.Reason ?? "发送方已取消");
        }
    }

    public void OnChannelDisconnected(string channelId)
    {
        foreach (var outSession in _outgoing.Values)
            outSession.RemoveChannel(channelId, "连接中断");

        foreach (var inSession in _incoming.Values)
        {
            if (string.Equals(inSession.ReplyChannel.ChannelId, channelId, StringComparison.Ordinal))
                inSession.AbortFromDisconnect("连接中断，已清理临时文件");
        }
    }

    public void OnRelayPeersUpdated(IReadOnlyList<PeerInfo> peers)
    {
        var onlineIds = peers.Select(p => p.DeviceId).ToHashSet(StringComparer.Ordinal);
        foreach (var outSession in _outgoing.Values)
            outSession.PruneRelayReceiversNotIn(onlineIds);

        foreach (var inSession in _incoming.Values)
        {
            if (!inSession.ReplyChannel.IsLan && !onlineIds.Contains(inSession.Offer.SenderId))
                inSession.AbortFromDisconnect("发送方已离线，已清理临时文件");
        }
    }

    private async Task RunIncomingReceiveLoopAsync(IncomingSession session)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var sw = Stopwatch.StartNew();
        var lastUiMs = 0L;
        var lastSpeedMs = 0L;
        var lastSpeedBytes = 0L;
        var currentSpeed = 0.0;

        long expectedChunk = 0;
        long bytesWritten = 0;
        var committed = false;

        try
        {
            var reader = session.Events.Reader;
            while (true)
            {
                using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(session.Cts.Token);
                idleCts.CancelAfter(ProtocolConstants.FileStreamReceiveIdleTimeoutMs);

                object ev;
                try
                {
                    ev = await reader.ReadAsync(idleCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!session.Cts.IsCancellationRequested)
                {
                    throw new TransferAbortedException("传输超时，已清理临时文件", remoteCancelled: false);
                }

                if (ev is IncomingCancelSignal cancelSignal)
                {
                    if (cancelSignal.FromRemote)
                        throw new TransferAbortedException(cancelSignal.Reason, remoteCancelled: true);
                    if (cancelSignal.IsLocalUserCancel)
                        throw new OperationCanceledException(cancelSignal.Reason);
                    throw new TransferAbortedException(cancelSignal.Reason, remoteCancelled: false);
                }

                if (ev is DecodedFileChunkFrame chunk)
                {
                    var h = chunk.Header;
                    if (h.ChunkIndex != expectedChunk)
                        throw new InvalidDataException($"分片序号异常（期望 {expectedChunk}，收到 {h.ChunkIndex}）");

                    var expectFinal = h.ChunkIndex == session.Offer.TotalChunks - 1;
                    if (h.IsFinal != expectFinal)
                        throw new InvalidDataException("分片终止标记不匹配");

                    var plaintext = SyncCrypto.DecryptFileChunk(
                        _keys,
                        session.BaseNonce,
                        session.Offer.TransferId,
                        session.Offer.SenderId,
                        h.ChunkIndex,
                        h.IsFinal,
                        chunk.CiphertextAndTag);

                    if (bytesWritten + plaintext.Length > session.Offer.TotalBytes)
                        throw new InvalidDataException("接收字节数超过声明文件大小");

                    hasher.AppendData(plaintext);
                    await session.FileStream.WriteAsync(plaintext, session.Cts.Token).ConfigureAwait(false);

                    bytesWritten += plaintext.Length;
                    expectedChunk++;

                    var elapsedMs = sw.ElapsedMilliseconds;
                    if (elapsedMs - lastSpeedMs >= 400)
                    {
                        var dtSec = (elapsedMs - lastSpeedMs) / 1000.0;
                        if (dtSec > 0)
                            currentSpeed = (bytesWritten - lastSpeedBytes) / dtSec;
                        lastSpeedMs = elapsedMs;
                        lastSpeedBytes = bytesWritten;
                    }

                    if (h.IsFinal || elapsedMs - lastUiMs >= 120)
                    {
                        lastUiMs = elapsedMs;
                        var pct = bytesWritten * 100.0 / session.Offer.TotalBytes;
                        session.Item.UpdateProgress(bytesWritten, currentSpeed, session.ReplyChannel.TransportLabel, $"接收中 {pct:F0}%");
                    }

                    if ((h.ChunkIndex + 1) % ProtocolConstants.FileStreamAckStride == 0 || h.IsFinal)
                    {
                        var ackJson = ControlMessageParser.Serialize(FileAckMessage.Create(
                            session.Offer.TransferId,
                            session.Offer.SenderId,
                            _localDeviceId,
                            ackedChunk: h.ChunkIndex,
                            accepted: true,
                            completed: false));
                        session.Cts.Token.ThrowIfCancellationRequested();
                        var ackOk = await session.ReplyChannel.SendTextAsync(ackJson, CancellationToken.None).ConfigureAwait(false);
                        session.Cts.Token.ThrowIfCancellationRequested();
                        if (!ackOk)
                            throw new TransferAbortedException("连接中断，已清理临时文件", remoteCancelled: false);
                    }
                }
                else if (ev is FileDoneMessage done)
                {
                    if (expectedChunk != session.Offer.TotalChunks || bytesWritten != session.Offer.TotalBytes)
                        throw new InvalidDataException("文件分片不完整，已丢弃");

                    var finalMeta = SyncCrypto.DecryptFileFinal(_keys, session.BaseNonce, done);
                    var actualSha = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
                    if (!string.Equals(actualSha, finalMeta.Sha256, StringComparison.OrdinalIgnoreCase))
                        throw new CryptographicException("文件 SHA-256 校验失败");

                    await session.FileStream.FlushAsync(session.Cts.Token).ConfigureAwait(false);
                    await session.FileStream.DisposeAsync().ConfigureAwait(false);
                    session.StreamDisposed = true;

                    var finalPath = FileSaveHelper.CommitIncomingTempFile(session.TempPath, _getDownloadDir(), session.Meta.FileName);
                    committed = true;

                    var completeAckJson = ControlMessageParser.Serialize(FileAckMessage.Create(
                        session.Offer.TransferId,
                        session.Offer.SenderId,
                        _localDeviceId,
                        ackedChunk: session.Offer.TotalChunks - 1,
                        accepted: true,
                        completed: true));
                    _ = await session.ReplyChannel.SendTextAsync(completeAckJson, CancellationToken.None).ConfigureAwait(false);

                    session.Item.MarkCompleted(Path.GetFileName(finalPath), finalPath, session.ReplyChannel.TransportLabel, "已保存");
                    AppLogger.Info("FileStream", $"Received file ok: id={session.Offer.TransferId}, name={Path.GetFileName(finalPath)}, bytes={session.Offer.TotalBytes}, transport={session.ReplyChannel.TransportLabel}");
                    RemoteFileReceived?.Invoke(session.Item);
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            AppLogger.Info("FileStream", $"Receive cancelled locally: id={session.Offer.TransferId}, name={session.Meta.FileName}");
            await CleanupIncomingAsync(session, committed).ConfigureAwait(false);
            var reason = session.LocalCancelReason ?? "已取消";
            var cancelJson = ControlMessageParser.Serialize(FileCancelMessage.Create(
                session.Offer.TransferId,
                session.Offer.SenderId,
                _localDeviceId,
                targetDeviceId: session.Offer.SenderId,
                reason: reason));
            _ = await session.ReplyChannel.SendTextAsync(cancelJson, CancellationToken.None).ConfigureAwait(false);
            session.Item.MarkCancelled("已取消");
        }
        catch (TransferAbortedException ex)
        {
            AppLogger.Warn("FileStream", $"Receive aborted: id={session.Offer.TransferId}, name={session.Meta.FileName}, remoteCancelled={ex.RemoteCancelled}, reason={ex.Message}");
            await CleanupIncomingAsync(session, committed).ConfigureAwait(false);
            if (!committed && bytesWritten == 0 && !ex.RemoteCancelled)
                _dedup.Remove(session.Offer.TransferId);
            if (ex.RemoteCancelled)
            {
                session.Item.MarkCancelled(ex.Message);
            }
            else
            {
                session.Item.MarkFailed(session.ReplyChannel.TransportLabel, ex.Message);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("FileStream", $"Receive failed: id={session.Offer.TransferId}, name={session.Meta.FileName}", ex);
            await CleanupIncomingAsync(session, committed).ConfigureAwait(false);
            var cancelJson = ControlMessageParser.Serialize(FileCancelMessage.Create(
                session.Offer.TransferId,
                session.Offer.SenderId,
                _localDeviceId,
                targetDeviceId: session.Offer.SenderId,
                reason: ex.Message));
            _ = await session.ReplyChannel.SendTextAsync(cancelJson, CancellationToken.None).ConfigureAwait(false);
            session.Item.MarkFailed(session.ReplyChannel.TransportLabel, $"接收失败: {ex.Message}");
        }
        finally
        {
            if (!committed)
                await CleanupIncomingAsync(session, committed).ConfigureAwait(false);
            _incoming.TryRemove(session.Offer.TransferId, out _);
            session.Dispose();
        }
    }

    private static async Task CleanupIncomingAsync(IncomingSession session, bool committed)
    {
        if (!session.StreamDisposed)
        {
            session.StreamDisposed = true;
            try { await session.FileStream.DisposeAsync().ConfigureAwait(false); } catch { }
        }
        if (!committed)
            FileSaveHelper.DeleteTempFileQuietly(session.TempPath);
    }

    private async Task SendRejectAckAsync(StreamTransportChannel ch, FileOfferMessage offer, string reason)
    {
        try
        {
            var json = ControlMessageParser.Serialize(FileAckMessage.Create(
                offer.TransferId,
                offer.SenderId,
                _localDeviceId,
                ackedChunk: -1,
                accepted: false,
                completed: false,
                reason: reason));
            await ch.SendTextAsync(json, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Ignore reject reply failure.
        }
    }

    private static async Task BroadcastCancelAsync(
        IReadOnlyList<StreamTransportChannel> channels,
        string transferId,
        string senderId,
        string? targetDeviceId,
        string reason)
    {
        if (channels.Count == 0) return;
        var cancelJson = ControlMessageParser.Serialize(FileCancelMessage.Create(
            transferId, senderId, senderId, targetDeviceId: targetDeviceId, reason: reason));
        foreach (var ch in channels)
        {
            try { await ch.SendTextAsync(cancelJson, CancellationToken.None).ConfigureAwait(false); } catch { }
        }
    }

    private static async Task<int> ReadExactOrEofAsync(Stream stream, byte[] buffer, int count, CancellationToken ct)
    {
        var total = 0;
        while (total < count)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(total, count - total), ct).ConfigureAwait(false);
            if (n == 0) break;
            total += n;
        }
        return total;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        foreach (var outSession in _outgoing.Values)
            outSession.CancelLocally();
        foreach (var inSession in _incoming.Values)
            inSession.AbortFromDisconnect("应用正在关闭，已清理临时文件");

        await Task.Delay(50).ConfigureAwait(false);
    }

    private sealed class TransferAbortedException(string message, bool remoteCancelled) : Exception(message)
    {
        public bool RemoteCancelled { get; } = remoteCancelled;
    }

    private sealed record IncomingCancelSignal(string Reason, bool FromRemote, bool IsLocalUserCancel);

    private sealed class IncomingSession : IDisposable
    {
        public FileOfferMessage Offer { get; }
        public FileStreamMeta Meta { get; }
        public byte[] BaseNonce { get; }
        public string TempPath { get; }
        public FileStream FileStream { get; }
        public StreamTransportChannel ReplyChannel { get; }
        public FileTransferItem Item { get; }
        public Channel<object> Events { get; }
        public CancellationTokenSource Cts { get; } = new();
        public bool StreamDisposed { get; set; }
        public string? LocalCancelReason { get; private set; }

        public IncomingSession(
            FileOfferMessage offer,
            FileStreamMeta meta,
            byte[] baseNonce,
            string tempPath,
            FileStream fileStream,
            StreamTransportChannel replyChannel,
            FileTransferItem item)
        {
            Offer = offer;
            Meta = meta;
            BaseNonce = baseNonce;
            TempPath = tempPath;
            FileStream = fileStream;
            ReplyChannel = replyChannel;
            Item = item;
            Events = Channel.CreateBounded<object>(new BoundedChannelOptions(32)
            {
                SingleReader = true,
                FullMode = BoundedChannelFullMode.Wait
            });
        }

        public void CancelLocally(string reason)
        {
            LocalCancelReason = reason;
            Events.Writer.TryWrite(new IncomingCancelSignal(reason, FromRemote: false, IsLocalUserCancel: true));
            try { Cts.Cancel(); } catch { }
        }

        public void CancelFromRemote(string reason)
        {
            Events.Writer.TryWrite(new IncomingCancelSignal(reason, FromRemote: true, IsLocalUserCancel: false));
        }

        public void AbortFromDisconnect(string reason)
        {
            Events.Writer.TryWrite(new IncomingCancelSignal(reason, FromRemote: false, IsLocalUserCancel: false));
        }

        public void FailInternal(string reason)
        {
            Events.Writer.TryWrite(new IncomingCancelSignal(reason, FromRemote: false, IsLocalUserCancel: false));
        }

        public void Dispose() => Cts.Dispose();
    }

    private sealed class ReceiverState(string deviceId, StreamTransportChannel channel)
    {
        public string DeviceId { get; } = deviceId;
        public StreamTransportChannel Channel { get; } = channel;
        public long AckedChunk { get; set; } = -1;
        public bool Completed { get; set; }
    }

    private sealed class OutgoingSession(
        string transferId,
        long totalChunks,
        FileTransferItem item,
        string? expectedTargetDeviceId = null) : IDisposable
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<string, StreamTransportChannel> _channels = new(StringComparer.Ordinal);
        private readonly Dictionary<string, ReceiverState> _receivers = new(StringComparer.Ordinal);
        private readonly HashSet<string> _respondedPeers = new(StringComparer.Ordinal);
        private readonly string? _expectedTargetDeviceId = expectedTargetDeviceId;
        private TaskCompletionSource<bool> _signal = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string TransferId { get; } = transferId;
        public long TotalChunks { get; } = totalChunks;
        public FileTransferItem Item { get; } = item;
        public CancellationTokenSource Cts { get; } = new();
        public string? LastRejectReason { get; private set; }
        public bool WasExplicitlyRejected { get; private set; }
        public string? AbortReason { get; private set; }
        public bool WasRemoteCancelled { get; private set; }

        public int AcceptedReceiverCount { get { lock (_gate) return _receivers.Count; } }
        public int ActiveReceiverCount { get { lock (_gate) return _receivers.Count; } }

        public void RegisterOfferedChannel(StreamTransportChannel channel)
        {
            lock (_gate)
            {
                _channels[channel.ChannelId] = channel;
            }
        }

        public void CancelLocally()
        {
            try { Cts.Cancel(); } catch { }
            lock (_gate) NotifyLocked();
        }

        public void OnAckReceived(FileAckMessage ack, string channelId)
        {
            if (_expectedTargetDeviceId is not null &&
                !string.Equals(ack.ReceiverId, _expectedTargetDeviceId, StringComparison.Ordinal))
            {
                return;
            }

            lock (_gate)
            {
                _respondedPeers.Add(ack.ReceiverId);
                if (!ack.Accepted)
                {
                    LastRejectReason = ack.Reason ?? "对端拒绝接收";
                    WasExplicitlyRejected = true;
                    _receivers.Remove(ack.ReceiverId);
                    NotifyLocked();
                    return;
                }

                if (!_receivers.TryGetValue(ack.ReceiverId, out var state))
                {
                    if (!_channels.TryGetValue(channelId, out var ch))
                        return;
                    state = new ReceiverState(ack.ReceiverId, ch);
                    _receivers[ack.ReceiverId] = state;
                }

                if (ack.AckedChunk > state.AckedChunk)
                    state.AckedChunk = ack.AckedChunk;
                if (ack.Completed)
                    state.Completed = true;

                NotifyLocked();
            }
        }

        public void OnRemoteCancel(string actorId, string reason)
        {
            if (_expectedTargetDeviceId is not null &&
                !string.Equals(actorId, _expectedTargetDeviceId, StringComparison.Ordinal))
            {
                return;
            }

            lock (_gate)
            {
                _respondedPeers.Add(actorId);
                if (_receivers.Remove(actorId) && _receivers.Count == 0)
                {
                    AbortReason = reason;
                    WasRemoteCancelled = true;
                }
                else if (_receivers.Count == 0)
                {
                    LastRejectReason = reason;
                }
                NotifyLocked();
            }
        }

        public void RemoveChannel(string channelId, string reason)
        {
            lock (_gate)
            {
                var toRemove = _receivers.Values
                    .Where(r => string.Equals(r.Channel.ChannelId, channelId, StringComparison.Ordinal))
                    .Select(r => r.DeviceId)
                    .ToList();
                foreach (var id in toRemove)
                    _receivers.Remove(id);

                if (toRemove.Count > 0)
                {
                    if (_receivers.Count == 0)
                        AbortReason ??= reason;
                    NotifyLocked();
                }
            }
        }

        public void PruneRelayReceiversNotIn(HashSet<string> onlineRelayPeerIds)
        {
            lock (_gate)
            {
                var toRemove = _receivers.Values
                    .Where(r => !r.Channel.IsLan && !onlineRelayPeerIds.Contains(r.DeviceId))
                    .Select(r => r.DeviceId)
                    .ToList();
                foreach (var id in toRemove)
                    _receivers.Remove(id);

                if (toRemove.Count > 0)
                {
                    if (_receivers.Count == 0)
                        AbortReason ??= "对端已离线";
                    NotifyLocked();
                }
            }
        }

        public HashSet<string> GetRespondedPeerIds()
        {
            lock (_gate) return new HashSet<string>(_respondedPeers, StringComparer.Ordinal);
        }

        public List<StreamTransportChannel> GetActiveAcceptedChannels()
        {
            lock (_gate)
            {
                return _receivers.Values
                    .Select(r => r.Channel)
                    .GroupBy(c => c.ChannelId, StringComparer.Ordinal)
                    .Select(g => g.First())
                    .ToList();
            }
        }

        public long GetMinAckedChunk()
        {
            lock (_gate)
            {
                if (_receivers.Count == 0) return long.MaxValue;
                var min = long.MaxValue;
                foreach (var r in _receivers.Values)
                {
                    if (r.AckedChunk < min) min = r.AckedChunk;
                }
                return min;
            }
        }

        public async Task WaitForOfferResponsesAsync(int expectedPeerCount, int timeoutMs, CancellationToken ct)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeoutMs);

            while (true)
            {
                Task waitTask;
                lock (_gate)
                {
                    if (expectedPeerCount > 0 && _respondedPeers.Count >= expectedPeerCount)
                        return;
                    waitTask = _signal.Task;
                }

                try
                {
                    await waitTask.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    return;
                }
            }
        }

        public async Task WaitForAnyAcceptAsync(int timeoutMs, CancellationToken ct)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeoutMs);

            while (true)
            {
                Task waitTask;
                lock (_gate)
                {
                    if (_receivers.Count > 0) return;
                    waitTask = _signal.Task;
                }

                try
                {
                    await waitTask.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    return;
                }
            }
        }

        public async Task<bool> WaitForWindowSpaceAsync(long nextChunkIndex, int timeoutMs, CancellationToken ct)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeoutMs);

            while (true)
            {
                Task waitTask;
                lock (_gate)
                {
                    if (_receivers.Count == 0) return false;
                    var minAck = _receivers.Values.Min(r => r.AckedChunk);
                    if (nextChunkIndex - minAck < ProtocolConstants.FileStreamWindowChunks)
                        return true;
                    waitTask = _signal.Task;
                }

                try
                {
                    await waitTask.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    return false;
                }
            }
        }

        public async Task<bool> WaitForCompletionAsync(int timeoutMs, CancellationToken ct)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeoutMs);

            while (true)
            {
                Task waitTask;
                lock (_gate)
                {
                    if (_receivers.Count == 0) return false;
                    if (_receivers.Values.All(r => r.Completed)) return true;
                    waitTask = _signal.Task;
                }

                try
                {
                    await waitTask.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    return false;
                }
            }
        }

        private void NotifyLocked()
        {
            var prev = _signal;
            _signal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            prev.TrySetResult(true);
        }

        public void Dispose() => Cts.Dispose();
    }
}
