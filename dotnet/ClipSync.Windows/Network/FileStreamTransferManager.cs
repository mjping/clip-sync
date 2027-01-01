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

/// <summary>
/// 文件流式传输底层通道类型（用于区分局域网直连、跨网 P2P 打洞直连与中转兜底，并隔离各通道生命周期）。
/// </summary>
public enum StreamTransportKind
{
    Lan,
    P2p,
    Relay
}

public sealed record StreamTransportChannel(
    string ChannelId,
    string TransportLabel,
    StreamTransportKind Kind,
    IReadOnlyList<string> PeerIds,
    Func<string, CancellationToken, Task<bool>> SendTextAsync,
    Func<ReadOnlyMemory<byte>, CancellationToken, Task<bool>> SendBinaryAsync)
{
    public bool IsLan => Kind == StreamTransportKind.Lan;
    public bool IsP2p => Kind == StreamTransportKind.P2p;
    public bool IsRelay => Kind == StreamTransportKind.Relay;
}

public sealed class FileStreamTransferManager : IAsyncDisposable
{
    private readonly DerivedKeys _keys;
    private readonly string _localDeviceId;
    private readonly string _localDeviceName;
    private readonly Func<string> _getDownloadDir;
    private readonly Func<List<StreamTransportChannel>> _getLanChannels;
    private readonly Func<StreamTransportChannel?> _getRelayChannel;
    private readonly DeduplicationCache _dedup;
    private readonly Func<string, StreamTransportChannel?>? _getCachedP2pChannel;
    private readonly Func<string, long, bool>? _canAttemptP2p;
    private readonly Func<string, long, CancellationToken, Task<StreamTransportChannel?>>? _tryAcquireP2pChannelAsync;

    private readonly ConcurrentDictionary<string, OutgoingSession> _outgoing = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, IncomingSession> _incoming = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _uiToActiveWire = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ResumableOutgoingRecord> _resumableOutgoing = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ResumableIncomingRecord> _resumableIncoming = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, FileTransferItem> _resumeKeyToIncomingItem = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, IncomingSession> _activeIncomingByResumeKey = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _outgoingUiInFlight = new(StringComparer.Ordinal);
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
        DeduplicationCache dedup,
        Func<string, StreamTransportChannel?>? getCachedP2pChannel = null,
        Func<string, long, bool>? canAttemptP2p = null,
        Func<string, long, CancellationToken, Task<StreamTransportChannel?>>? tryAcquireP2pChannelAsync = null)
    {
        _keys = keys;
        _localDeviceId = localDeviceId;
        _localDeviceName = localDeviceName;
        _getDownloadDir = getDownloadDir;
        _getLanChannels = getLanChannels;
        _getRelayChannel = getRelayChannel;
        _dedup = dedup;
        _getCachedP2pChannel = getCachedP2pChannel;
        _canAttemptP2p = canAttemptP2p;
        _tryAcquireP2pChannelAsync = tryAcquireP2pChannelAsync;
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
        var uiEventId = EventIdGenerator.Next();
        var safeName = ClipboardPayload.SanitizeFileName(info.Name);
        var mime = FileSaveHelper.GuessMimeFromFileName(safeName);
        var totalBytes = info.Length;

        var transferItem = new FileTransferItem(
            uiEventId,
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
            isInProgress: true,
            targetDeviceId: normalizedTargetId,
            targetDeviceName: targetDisplayName);
        FileTransferAdded?.Invoke(transferItem);

        return await SendFileCoreAsync(
            transferItem,
            localFilePath,
            normalizedTargetId,
            targetDisplayName,
            isResumingExisting: false).ConfigureAwait(false);
    }

    /// <summary>
    /// 从断点恢复指定的暂停/中断传输（发送端直接续传，接收端向发送方发出续传请求）。
    /// </summary>
    public async Task<string?> ResumeTransferAsync(string uiEventId, FileTransferItem? fallbackItem = null)
    {
        if (_disposed) return "同步服务已停止";
        if (string.IsNullOrWhiteSpace(uiEventId)) return null;

        if (_resumableOutgoing.TryGetValue(uiEventId, out var outRec))
        {
            if (!File.Exists(outRec.LocalFilePath))
            {
                _resumableOutgoing.TryRemove(uiEventId, out _);
                outRec.Item.MarkFailed("文件缺失", "源文件不存在，无法续传", canResume: false);
                return $"源文件不存在，无法续传：{outRec.Item.FileName}";
            }
            return await SendFileCoreAsync(
                outRec.Item,
                outRec.LocalFilePath,
                outRec.TargetDeviceId,
                outRec.TargetDeviceName,
                isResumingExisting: true).ConfigureAwait(false);
        }

        if (_resumableIncoming.TryGetValue(uiEventId, out var inRec))
        {
            return await RequestRemoteResumeAsync(inRec.Item, inRec.SenderId, inRec.LastWireTransferId, inRec.ResumeKey, inRec.ReceivedChunks).ConfigureAwait(false);
        }

        // Cold-start fallback: item persisted across app restart
        if (fallbackItem is not null && fallbackItem.CanResume)
        {
            if (!fallbackItem.IsIncoming)
            {
                if (string.IsNullOrWhiteSpace(fallbackItem.LocalFilePath) || !File.Exists(fallbackItem.LocalFilePath))
                {
                    fallbackItem.MarkFailed("文件缺失", "源文件不存在，无法续传", canResume: false);
                    return $"源文件不存在，无法续传：{fallbackItem.FileName}";
                }
                return await SendFileCoreAsync(
                    fallbackItem,
                    fallbackItem.LocalFilePath,
                    fallbackItem.TargetDeviceId,
                    fallbackItem.TargetDeviceName,
                    isResumingExisting: true).ConfigureAwait(false);
            }

            if (!string.IsNullOrWhiteSpace(fallbackItem.ResumeKey) && !string.IsNullOrWhiteSpace(fallbackItem.SenderDeviceId))
            {
                var meta = FileSaveHelper.TryReadResumeMetadataByKey(_getDownloadDir(), fallbackItem.ResumeKey);
                if (meta is not null && meta.ReceivedChunks > 0)
                {
                    _resumeKeyToIncomingItem[fallbackItem.ResumeKey] = fallbackItem;
                    return await RequestRemoteResumeAsync(
                        fallbackItem,
                        fallbackItem.SenderDeviceId,
                        fallbackItem.EventId,
                        fallbackItem.ResumeKey,
                        meta.ReceivedChunks).ConfigureAwait(false);
                }
                fallbackItem.MarkFailed("断点失效", "临时分片已过期，请在发送端重发", canResume: false);
                return "临时分片已过期，请在发送端重新发送";
            }
        }

        return null;
    }

    private async Task<string?> RequestRemoteResumeAsync(
        FileTransferItem item,
        string senderId,
        string wireTransferId,
        string resumeKey,
        long receivedChunks)
    {
        var lanCh = _getLanChannels().FirstOrDefault(c => c.PeerIds.Contains(senderId, StringComparer.Ordinal));
        var relayCh = _getRelayChannel();
        var relayHasSender = relayCh is not null && relayCh.PeerIds.Contains(senderId, StringComparer.Ordinal);
        var channel = lanCh ?? (relayHasSender ? relayCh : null);
        if (channel is null)
        {
            return "发送方当前不在线，待上线后可点击继续";
        }

        item.MarkResuming(channel.TransportLabel, "请求发送方续传...");
        var reqJson = ControlMessageParser.Serialize(FileAckMessage.Create(
            transferId: wireTransferId,
            senderId: senderId,
            receiverId: _localDeviceId,
            ackedChunk: Math.Max(0L, receivedChunks - 1L),
            accepted: true,
            completed: false,
            reason: resumeKey,
            resumeRequest: true));

        var ok = await channel.SendTextAsync(reqJson, CancellationToken.None).ConfigureAwait(false);
        if (!ok)
        {
            item.MarkPaused("已暂停，发送方未响应", channel.TransportLabel, canResume: true);
            return "发送续传请求失败，请在发送端点击继续";
        }

        // Wait briefly for the sender to reply with a fresh file_offer; if not received (e.g. sender restarted), restore paused state cleanly.
        _ = Task.Run(async () =>
        {
            await Task.Delay(5_000).ConfigureAwait(false);
            if (!_disposed && item.IsInProgress && !_activeIncomingByResumeKey.ContainsKey(resumeKey))
            {
                var pct = item.ByteSize > 0 ? item.TransferredBytes * 100.0 / item.ByteSize : 0;
                item.MarkPaused($"已暂停 ({pct:F0}%)，请在发送端继续", channel.TransportLabel, canResume: true);
            }
        });
        return null;
    }

    private async Task<string?> SendFileCoreAsync(
        FileTransferItem transferItem,
        string localFilePath,
        string? normalizedTargetId,
        string? targetDisplayName,
        bool isResumingExisting)
    {
        var uiEventId = transferItem.EventId;
        if (!_outgoingUiInFlight.TryAdd(uiEventId, 1))
            return null;

        try
        {
            if (!File.Exists(localFilePath))
            {
                transferItem.MarkFailed("文件缺失", "源文件不存在", canResume: false);
                return $"文件不存在：{transferItem.FileName}";
            }

            FileInfo info;
            try
            {
                info = new FileInfo(localFilePath);
            }
            catch (Exception ex)
            {
                transferItem.MarkFailed("失败", $"读取文件失败: {ex.Message}", canResume: false);
                return $"读取文件信息失败：{ex.Message}";
            }

            if (info.Length <= 0)
            {
                transferItem.MarkFailed("失败", "无法发送空文件", canResume: false);
                return $"无法发送空文件：{info.Name}";
            }

            var safeName = transferItem.FileName;
            var mime = transferItem.Mime;
            var totalBytes = info.Length;
            var chunkSize = ProtocolConstants.FileStreamChunkSizeBytes;
            var totalChunks = (totalBytes + chunkSize - 1L) / chunkSize;

            string? fileFingerprint = null;
            try
            {
                await using var fpStream = new FileStream(localFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                fileFingerprint = FileStreamCodec.ComputeFileFingerprint(fpStream, totalBytes);
            }
            catch (Exception ex)
            {
                AppLogger.Warn("FileStream", $"Failed computing fingerprint for {safeName}: {ex.Message}");
            }

            var resumeKey = !string.IsNullOrWhiteSpace(fileFingerprint)
                ? FileStreamCodec.ComputeResumeKey(_localDeviceId, safeName, totalBytes, chunkSize, fileFingerprint)
                : null;

            if (isResumingExisting)
            {
                transferItem.MarkResuming(
                    "准备中",
                    targetDisplayName is not null ? $"正在续传，等待 {targetDisplayName} 响应..." : "正在续传，等待对端响应...");
            }

            var resumableRecord = new ResumableOutgoingRecord(
                transferItem,
                localFilePath,
                normalizedTargetId,
                targetDisplayName,
                fileFingerprint,
                resumeKey,
                uiEventId);
            _resumableOutgoing[uiEventId] = resumableRecord;

            for (var attempt = 0; attempt <= ProtocolConstants.FileAutoResumeMaxRetries; attempt++)
            {
                if (_disposed) return "同步服务已停止";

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
                        if (attempt < ProtocolConstants.FileAutoResumeMaxRetries && attempt > 0)
                        {
                            transferItem.UpdateProgress(transferItem.TransferredBytes, 0, "重连中", $"等待 {targetDisplayName} 重连续传...");
                            await Task.Delay(attempt == 1 ? 1_500 : 3_000).ConfigureAwait(false);
                            continue;
                        }
                        transferItem.MarkFailed("离线", $"目标设备 {targetDisplayName} 未在线，可继续", canResume: true);
                        return $"目标设备 {targetDisplayName} 未在线，未能发送：{safeName}";
                    }
                }
                else if (lanPeerIds.Count == 0 && relayPeerIds.Count == 0)
                {
                    if (attempt < ProtocolConstants.FileAutoResumeMaxRetries && attempt > 0)
                    {
                        transferItem.UpdateProgress(transferItem.TransferredBytes, 0, "重连中", "等待设备重连续传...");
                        await Task.Delay(attempt == 1 ? 1_500 : 3_000).ConfigureAwait(false);
                        continue;
                    }
                    transferItem.MarkFailed("离线", "无在线设备，可继续", canResume: true);
                    return $"未找到在线设备，未能发送：{safeName}";
                }

                var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var wireTransferId = (attempt == 0 && !isResumingExisting) ? uiEventId : EventIdGenerator.Next();
                var baseNonce = SyncCrypto.GenerateStreamBaseNonce();

                var streamMeta = new FileStreamMeta(
                    wireTransferId,
                    _localDeviceId,
                    _localDeviceName,
                    nowMs,
                    safeName,
                    mime,
                    totalBytes,
                    chunkSize,
                    totalChunks,
                    fileFingerprint);

                var encryptedMeta = SyncCrypto.EncryptFileMeta(_keys, baseNonce, streamMeta);
                var baseNonceB64 = Convert.ToBase64String(baseNonce);
                var encryptedMetaB64 = Convert.ToBase64String(encryptedMeta);
                _dedup.TryMarkSeen(wireTransferId);

                var session = new OutgoingSession(wireTransferId, totalChunks, transferItem, normalizedTargetId);
                _outgoing[wireTransferId] = session;
                _uiToActiveWire[uiEventId] = wireTransferId;
                _resumableOutgoing[uiEventId] = resumableRecord with { LastWireTransferId = wireTransferId };

                var activeChannels = new List<StreamTransportChannel>();
                var finalTransportLabel = "离线";
                var sentCancelToRemote = false;
                var shouldAutoRetry = false;
                string? terminalError = null;

                try
                {
                    var ct = session.Cts.Token;

                    // Phase 1: Offer negotiation (LAN > P2P > Relay automatic priority & fallback)
                    if (normalizedTargetId is not null)
                    {
                        var targetIds = new List<string> { normalizedTargetId };
                        if (targetedLanChannel is not null)
                        {
                            session.RegisterOfferedChannel(targetedLanChannel);
                            var offerJson = ControlMessageParser.Serialize(FileOfferMessage.Create(
                                wireTransferId, _localDeviceId, nowMs, totalBytes, chunkSize, totalChunks,
                                baseNonceB64, encryptedMetaB64, excludeDeviceIds: null, targetDeviceIds: targetIds));
                            ct.ThrowIfCancellationRequested();
                            _ = await targetedLanChannel.SendTextAsync(offerJson, CancellationToken.None).ConfigureAwait(false);

                            await session.WaitForOfferResponsesAsync(
                                expectedPeerCount: 1,
                                timeoutMs: ProtocolConstants.FileOfferLanTimeoutMs,
                                ct: ct).ConfigureAwait(false);

                            if (session.AcceptedReceiverCount == 0 && !session.WasExplicitlyRejected && relayHasTarget && relayChannel is not null)
                            {
                                var p2pChannel = await TryResolveP2pChannelAsync(normalizedTargetId, totalBytes, transferItem, showProbingStatus: true, ct).ConfigureAwait(false);
                                if (p2pChannel is not null)
                                {
                                    session.RegisterOfferedChannel(p2pChannel);
                                    var p2pOfferJson = ControlMessageParser.Serialize(FileOfferMessage.Create(
                                        wireTransferId, _localDeviceId, nowMs, totalBytes, chunkSize, totalChunks,
                                        baseNonceB64, encryptedMetaB64, excludeDeviceIds: null, targetDeviceIds: targetIds));
                                    ct.ThrowIfCancellationRequested();
                                    if (await p2pChannel.SendTextAsync(p2pOfferJson, CancellationToken.None).ConfigureAwait(false))
                                    {
                                        await session.WaitForOfferResponsesAsync(1, ProtocolConstants.P2pOfferTimeoutMs, ct).ConfigureAwait(false);
                                    }
                                }

                                if (session.AcceptedReceiverCount == 0 && !session.WasExplicitlyRejected)
                                {
                                    transferItem.UpdateProgress(transferItem.TransferredBytes, 0, "中转", "切换中转等待对端响应...");
                                    session.RegisterOfferedChannel(relayChannel);
                                    var fallbackOfferJson = ControlMessageParser.Serialize(FileOfferMessage.Create(
                                        wireTransferId, _localDeviceId, nowMs, totalBytes, chunkSize, totalChunks,
                                        baseNonceB64, encryptedMetaB64, excludeDeviceIds: null, targetDeviceIds: targetIds));
                                    ct.ThrowIfCancellationRequested();
                                    _ = await relayChannel.SendTextAsync(fallbackOfferJson, CancellationToken.None).ConfigureAwait(false);
                                    await session.WaitForAnyAcceptAsync(ProtocolConstants.FileOfferRelayTimeoutMs, ct).ConfigureAwait(false);
                                }
                            }
                        }
                        else if (relayHasTarget && relayChannel is not null)
                        {
                            var attemptedP2p = false;
                            // On auto-retry after P2P dropped mid-transfer, try P2P again only if cached or first attempt; otherwise prefer Relay fast recovery.
                            var p2pChannel = _getCachedP2pChannel?.Invoke(normalizedTargetId);
                            if (p2pChannel is null && attempt == 0 && _canAttemptP2p?.Invoke(normalizedTargetId, totalBytes) == true)
                            {
                                attemptedP2p = true;
                                p2pChannel = await TryResolveP2pChannelAsync(normalizedTargetId, totalBytes, transferItem, showProbingStatus: true, ct).ConfigureAwait(false);
                            }

                            if (p2pChannel is not null)
                            {
                                attemptedP2p = true;
                                session.RegisterOfferedChannel(p2pChannel);
                                var p2pOfferJson = ControlMessageParser.Serialize(FileOfferMessage.Create(
                                    wireTransferId, _localDeviceId, nowMs, totalBytes, chunkSize, totalChunks,
                                    baseNonceB64, encryptedMetaB64, excludeDeviceIds: null, targetDeviceIds: targetIds));
                                ct.ThrowIfCancellationRequested();
                                if (await p2pChannel.SendTextAsync(p2pOfferJson, CancellationToken.None).ConfigureAwait(false))
                                {
                                    await session.WaitForOfferResponsesAsync(1, ProtocolConstants.P2pOfferTimeoutMs, ct).ConfigureAwait(false);
                                }
                            }

                            if (session.AcceptedReceiverCount == 0 && !session.WasExplicitlyRejected)
                            {
                                if (attemptedP2p)
                                    transferItem.UpdateProgress(transferItem.TransferredBytes, 0, "中转", "P2P 未连通，自动切换中转...");
                                session.RegisterOfferedChannel(relayChannel);
                                var offerJson = ControlMessageParser.Serialize(FileOfferMessage.Create(
                                    wireTransferId, _localDeviceId, nowMs, totalBytes, chunkSize, totalChunks,
                                    baseNonceB64, encryptedMetaB64, excludeDeviceIds: null, targetDeviceIds: targetIds));
                                ct.ThrowIfCancellationRequested();
                                _ = await relayChannel.SendTextAsync(offerJson, CancellationToken.None).ConfigureAwait(false);
                                await session.WaitForOfferResponsesAsync(
                                    expectedPeerCount: 1,
                                    timeoutMs: ProtocolConstants.FileOfferRelayTimeoutMs,
                                    ct: ct).ConfigureAwait(false);
                            }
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
                                wireTransferId, _localDeviceId, nowMs, totalBytes, chunkSize, totalChunks,
                                baseNonceB64, encryptedMetaB64, excludeDeviceIds: null));
                            ct.ThrowIfCancellationRequested();
                            _ = await ch.SendTextAsync(offerJson, CancellationToken.None).ConfigureAwait(false);
                        }

                        var p2pPeerIds = new HashSet<string>(StringComparer.Ordinal);
                        var nonLanRelayPeers = relayPeerIds.Where(id => !lanPeerIds.Contains(id)).ToList();
                        if (relayChannel is not null && nonLanRelayPeers.Count > 0 && attempt == 0)
                        {
                            var p2pChannels = await AcquireP2pChannelsForPeersAsync(
                                nonLanRelayPeers, totalBytes, transferItem, showProbingStatus: lanChannels.Count == 0, ct).ConfigureAwait(false);

                            foreach (var (peerId, p2pCh) in p2pChannels)
                            {
                                offeredChannels[p2pCh.ChannelId] = p2pCh;
                                session.RegisterOfferedChannel(p2pCh);
                                var p2pOfferJson = ControlMessageParser.Serialize(FileOfferMessage.Create(
                                    wireTransferId, _localDeviceId, nowMs, totalBytes, chunkSize, totalChunks,
                                    baseNonceB64, encryptedMetaB64, excludeDeviceIds: null, targetDeviceIds: [peerId]));
                                ct.ThrowIfCancellationRequested();
                                if (await p2pCh.SendTextAsync(p2pOfferJson, CancellationToken.None).ConfigureAwait(false))
                                {
                                    p2pPeerIds.Add(peerId);
                                }
                            }
                        }

                        var directPeerIds = new HashSet<string>(lanPeerIds, StringComparer.Ordinal);
                        directPeerIds.UnionWith(p2pPeerIds);

                        var offeredPeerCount = directPeerIds.Count;
                        var hasRemainingRelayPeers = relayChannel is not null && relayPeerIds.Any(id => !directPeerIds.Contains(id));
                        if (relayChannel is not null && (directPeerIds.Count == 0 || hasRemainingRelayPeers))
                        {
                            offeredChannels[relayChannel.ChannelId] = relayChannel;
                            session.RegisterOfferedChannel(relayChannel);
                            var excludes = directPeerIds.Count > 0 ? directPeerIds.ToList() : null;
                            var offerJson = ControlMessageParser.Serialize(FileOfferMessage.Create(
                                wireTransferId, _localDeviceId, nowMs, totalBytes, chunkSize, totalChunks,
                                baseNonceB64, encryptedMetaB64, excludeDeviceIds: excludes));
                            ct.ThrowIfCancellationRequested();
                            _ = await relayChannel.SendTextAsync(offerJson, CancellationToken.None).ConfigureAwait(false);
                            offeredPeerCount = directPeerIds.Union(relayPeerIds).Count();
                        }

                        var initialOfferTimeout = directPeerIds.Count > 0
                            ? Math.Max(ProtocolConstants.FileOfferLanTimeoutMs, ProtocolConstants.P2pOfferTimeoutMs)
                            : ProtocolConstants.FileOfferRelayTimeoutMs;

                        await session.WaitForOfferResponsesAsync(
                            expectedPeerCount: offeredPeerCount,
                            timeoutMs: initialOfferTimeout,
                            ct: ct).ConfigureAwait(false);

                        if (directPeerIds.Count > 0 && relayChannel is not null)
                        {
                            var respondedPeers = session.GetRespondedPeerIds();
                            var missingDirectPeers = directPeerIds.Where(id => !respondedPeers.Contains(id) && relayPeerIds.Contains(id)).ToList();
                            if (missingDirectPeers.Count > 0)
                            {
                                if (!offeredChannels.ContainsKey(relayChannel.ChannelId))
                                {
                                    offeredChannels[relayChannel.ChannelId] = relayChannel;
                                    session.RegisterOfferedChannel(relayChannel);
                                }

                                var excludes = respondedPeers.Count > 0 ? respondedPeers.ToList() : null;
                                var fallbackOfferJson = ControlMessageParser.Serialize(FileOfferMessage.Create(
                                    wireTransferId, _localDeviceId, nowMs, totalBytes, chunkSize, totalChunks,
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
                        if (session.WasExplicitlyRejected)
                        {
                            _resumableOutgoing.TryRemove(uiEventId, out _);
                            var msg = string.IsNullOrWhiteSpace(rejectReason) ? "对端拒绝接收" : $"对端拒绝接收: {rejectReason}";
                            transferItem.MarkFailed("离线", msg, canResume: false);
                            return $"{msg}（{safeName}）";
                        }

                        if (attempt < ProtocolConstants.FileAutoResumeMaxRetries)
                        {
                            shouldAutoRetry = true;
                        }
                        else
                        {
                            transferItem.MarkFailed("离线", "对端未响应，可继续", canResume: true);
                            terminalError = $"对端未响应，发送失败（{safeName}）";
                        }
                    }
                    else
                    {
                        var hasLan = activeChannels.Any(c => c.IsLan);
                        var hasP2p = activeChannels.Any(c => c.IsP2p);
                        var hasRelay = activeChannels.Any(c => c.IsRelay);
                        finalTransportLabel = FormatCombinedTransportLabel(hasLan, hasP2p, hasRelay);

                        var minInitialAck = session.GetMinAckedChunk();
                        var startChunk = Math.Clamp(minInitialAck + 1L, 0L, totalChunks - 1L);
                        var resumedOffset = startChunk * chunkSize;

                        // Phase 2: Stream chunks with sliding-window backpressure (hashing skipped prefix for full SHA-256)
                        await using var fs = new FileStream(
                            localFilePath,
                            FileMode.Open,
                            FileAccess.Read,
                            FileShare.Read,
                            bufferSize: chunkSize,
                            useAsync: true);

                        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                        var readBuf = new byte[chunkSize];
                        var totalSent = 0L;

                        if (startChunk > 0)
                        {
                            var initPct = resumedOffset * 100.0 / totalBytes;
                            transferItem.UpdateProgress(resumedOffset, 0, finalTransportLabel, $"续传校验中 ({initPct:F0}%)...");
                            for (long skipIdx = 0; skipIdx < startChunk; skipIdx++)
                            {
                                ct.ThrowIfCancellationRequested();
                                var n = await ReadExactOrEofAsync(fs, readBuf, chunkSize, ct).ConfigureAwait(false);
                                if (n != chunkSize)
                                    throw new TransferAbortedException("源文件在续传校验过程中发生变化", remoteCancelled: false, remotePaused: false, allowAutoRetry: false);
                                hasher.AppendData(readBuf, 0, n);
                                totalSent += n;
                            }
                            AppLogger.Info("FileStream", $"Resuming outgoing file {safeName} from chunk {startChunk}/{totalChunks} ({resumedOffset}/{totalBytes}B) via {finalTransportLabel}");
                        }

                        var initSendPct = totalSent * 100.0 / totalBytes;
                        transferItem.UpdateProgress(totalSent, 0, finalTransportLabel, startChunk > 0 ? $"续传中 {initSendPct:F0}%" : "发送中 0%");

                        var sw = Stopwatch.StartNew();
                        var lastUiMs = 0L;
                        var lastSpeedMs = 0L;
                        var lastSpeedBytes = totalSent;
                        var currentSpeed = 0.0;

                        for (long chunkIndex = startChunk; chunkIndex < totalChunks; chunkIndex++)
                        {
                            ct.ThrowIfCancellationRequested();

                            while (chunkIndex - session.GetMinAckedChunk() >= ProtocolConstants.FileStreamWindowChunks)
                            {
                                var progressed = await session.WaitForWindowSpaceAsync(chunkIndex, ProtocolConstants.FileStreamAckTimeoutMs, ct).ConfigureAwait(false);
                                if (!progressed)
                                {
                                    if (session.ActiveReceiverCount == 0)
                                        throw new TransferAbortedException(session.AbortReason ?? "连接中断", session.WasRemoteCancelled, session.WasRemotePaused, allowAutoRetry: !session.WasRemoteCancelled && !session.WasRemotePaused);
                                    throw new TransferAbortedException("接收确认超时", remoteCancelled: false, remotePaused: false, allowAutoRetry: true);
                                }
                            }

                            if (session.ActiveReceiverCount == 0)
                                throw new TransferAbortedException(session.AbortReason ?? "连接中断", session.WasRemoteCancelled, session.WasRemotePaused, allowAutoRetry: !session.WasRemoteCancelled && !session.WasRemotePaused);

                            var expectedChunkLen = (int)Math.Min(chunkSize, totalBytes - totalSent);
                            var bytesRead = await ReadExactOrEofAsync(fs, readBuf, expectedChunkLen, ct).ConfigureAwait(false);
                            if (bytesRead != expectedChunkLen)
                                throw new TransferAbortedException("源文件在发送过程中发生变化", remoteCancelled: false, remotePaused: false, allowAutoRetry: false);

                            hasher.AppendData(readBuf, 0, bytesRead);
                            var isFinal = chunkIndex == totalChunks - 1;
                            var cipherChunk = SyncCrypto.EncryptFileChunk(
                                _keys, baseNonce, wireTransferId, _localDeviceId, chunkIndex, isFinal, readBuf.AsSpan(0, bytesRead));
                            var frame = FileStreamCodec.EncodeChunkFrame(
                                new FileChunkHeader(wireTransferId, _localDeviceId, chunkIndex, isFinal),
                                cipherChunk);

                            var channelsNow = session.GetActiveAcceptedChannels();
                            if (channelsNow.Count == 0)
                                throw new TransferAbortedException(session.AbortReason ?? "连接中断", session.WasRemoteCancelled, session.WasRemotePaused, allowAutoRetry: !session.WasRemoteCancelled && !session.WasRemotePaused);

                            foreach (var ch in channelsNow)
                            {
                                ct.ThrowIfCancellationRequested();
                                var ok = await ch.SendBinaryAsync(frame, CancellationToken.None).ConfigureAwait(false);
                                ct.ThrowIfCancellationRequested();
                                if (!ok)
                                    session.RemoveChannel(ch.ChannelId, "连接中断");
                            }

                            if (session.ActiveReceiverCount == 0)
                                throw new TransferAbortedException(session.AbortReason ?? "连接中断", session.WasRemoteCancelled, session.WasRemotePaused, allowAutoRetry: !session.WasRemoteCancelled && !session.WasRemotePaused);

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
                        var finalMeta = new FileStreamFinal(wireTransferId, totalBytes, totalChunks, sha256Hex);
                        var encryptedFinal = SyncCrypto.EncryptFileFinal(_keys, baseNonce, _localDeviceId, finalMeta);
                        var doneJson = ControlMessageParser.Serialize(FileDoneMessage.Create(
                            wireTransferId,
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
                                throw new TransferAbortedException(session.AbortReason ?? "连接中断", session.WasRemoteCancelled, session.WasRemotePaused, allowAutoRetry: !session.WasRemoteCancelled && !session.WasRemotePaused);
                            throw new TransferAbortedException("等待对端校验确认超时", remoteCancelled: false, remotePaused: false, allowAutoRetry: true);
                        }

                        var doneStatus = (hasLan || hasP2p) && !hasRelay ? "已直连送达" : "已送达";
                        AppLogger.Info("FileStream", $"Sent file ok: id={wireTransferId}, name={safeName}, bytes={totalBytes}, startChunk={startChunk}, transport={finalTransportLabel}");
                        _resumableOutgoing.TryRemove(uiEventId, out _);
                        transferItem.MarkCompleted(safeName, localFilePath, finalTransportLabel, doneStatus);
                        return null;
                    }
                }
                catch (OperationCanceledException)
                {
                    sentCancelToRemote = true;
                    if (session.LocallyPaused)
                    {
                        AppLogger.Info("FileStream", $"Send paused locally: id={wireTransferId}, name={safeName}");
                        await BroadcastCancelAsync(activeChannels, wireTransferId, _localDeviceId, normalizedTargetId, "发送方已暂停", pause: true).ConfigureAwait(false);
                        var pct = totalBytes > 0 ? transferItem.TransferredBytes * 100.0 / totalBytes : 0;
                        transferItem.MarkPaused($"已暂停 ({pct:F0}%)", finalTransportLabel == "离线" ? "已暂停" : finalTransportLabel, canResume: true);
                        return null;
                    }

                    AppLogger.Info("FileStream", $"Send cancelled locally: id={wireTransferId}, name={safeName}");
                    _resumableOutgoing.TryRemove(uiEventId, out _);
                    await BroadcastCancelAsync(activeChannels, wireTransferId, _localDeviceId, normalizedTargetId, "发送方已取消", pause: false).ConfigureAwait(false);
                    transferItem.MarkCancelled("已取消", finalTransportLabel == "离线" ? "取消" : finalTransportLabel);
                    return null;
                }
                catch (TransferAbortedException ex)
                {
                    AppLogger.Warn("FileStream", $"Send aborted: id={wireTransferId}, name={safeName}, remoteCancelled={ex.RemoteCancelled}, remotePaused={ex.RemotePaused}, reason={ex.Message}");
                    if (ex.RemotePaused)
                    {
                        var pct = totalBytes > 0 ? transferItem.TransferredBytes * 100.0 / totalBytes : 0;
                        transferItem.MarkPaused($"{ex.Message} ({pct:F0}%)", finalTransportLabel, canResume: true);
                        return null;
                    }
                    if (ex.RemoteCancelled)
                    {
                        _resumableOutgoing.TryRemove(uiEventId, out _);
                        transferItem.MarkCancelled(ex.Message, finalTransportLabel);
                        return null;
                    }

                    if (ex.AllowAutoRetry && attempt < ProtocolConstants.FileAutoResumeMaxRetries && !_disposed)
                    {
                        shouldAutoRetry = true;
                    }
                    else
                    {
                        if (!sentCancelToRemote)
                            await BroadcastCancelAsync(activeChannels, wireTransferId, _localDeviceId, normalizedTargetId, ex.Message, pause: true).ConfigureAwait(false);
                        transferItem.MarkFailed(finalTransportLabel, $"{ex.Message}，可继续", canResume: ex.AllowAutoRetry);
                        if (!ex.AllowAutoRetry) _resumableOutgoing.TryRemove(uiEventId, out _);
                        terminalError = $"{safeName}：{ex.Message}";
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.Error("FileStream", $"Send failed: id={wireTransferId}, name={safeName}", ex);
                    if (!sentCancelToRemote)
                        await BroadcastCancelAsync(activeChannels, wireTransferId, _localDeviceId, normalizedTargetId, ex.Message, pause: true).ConfigureAwait(false);
                    transferItem.MarkFailed(finalTransportLabel, $"发送失败: {ex.Message}", canResume: true);
                    terminalError = $"发送失败（{safeName}）：{ex.Message}";
                }
                finally
                {
                    _outgoing.TryRemove(wireTransferId, out _);
                    _uiToActiveWire.TryRemove(new KeyValuePair<string, string>(uiEventId, wireTransferId));
                    session.Dispose();
                }

                if (shouldAutoRetry)
                {
                    var delayMs = attempt == 0 ? 1_500 : 3_000;
                    transferItem.UpdateProgress(transferItem.TransferredBytes, 0, "自动续传", "连接中断，正在自动续传...");
                    await Task.Delay(delayMs).ConfigureAwait(false);
                    continue;
                }

                return terminalError;
            }

            return null;
        }
        finally
        {
            _outgoingUiInFlight.TryRemove(uiEventId, out _);
        }
    }

    public void PauseTransfer(string transferId)
    {
        if (string.IsNullOrWhiteSpace(transferId)) return;
        var activeWireId = _uiToActiveWire.TryGetValue(transferId, out var mapped) ? mapped : transferId;

        if (_outgoing.TryGetValue(activeWireId, out var outSession))
            outSession.PauseLocally();

        if (_incoming.TryGetValue(activeWireId, out var inSession))
            inSession.PauseLocally("接收方已暂停");
    }

    public void CancelTransfer(string transferId, FileTransferItem? fallbackItem = null)
    {
        if (string.IsNullOrWhiteSpace(transferId)) return;
        var activeWireId = _uiToActiveWire.TryGetValue(transferId, out var mapped) ? mapped : transferId;

        var cancelledActive = false;
        if (_outgoing.TryGetValue(activeWireId, out var outSession))
        {
            outSession.CancelLocally();
            cancelledActive = true;
        }

        if (_incoming.TryGetValue(activeWireId, out var inSession))
        {
            inSession.CancelLocally("接收方已取消");
            cancelledActive = true;
        }

        if (cancelledActive) return;

        // Cancel a currently paused/interrupted resumable transfer and clean up its partial file.
        if (_resumableOutgoing.TryRemove(transferId, out var outRec))
        {
            outRec.Item.MarkCancelled("已取消");
            _ = NotifyPeerCancelPausedAsync(outRec.LastWireTransferId, _localDeviceId, outRec.TargetDeviceId, "发送方已取消");
            return;
        }

        if (_resumableIncoming.TryRemove(transferId, out var inRec))
        {
            _resumeKeyToIncomingItem.TryRemove(inRec.ResumeKey, out _);
            FileSaveHelper.DeleteResumeArtifacts(_getDownloadDir(), inRec.ResumeKey);
            inRec.Item.MarkCancelled("已取消");
            _ = NotifyPeerCancelPausedAsync(inRec.LastWireTransferId, inRec.SenderId, inRec.SenderId, "接收方已取消");
            return;
        }

        // Cold-start fallback: item reloaded from disk while paused/resumable
        if (fallbackItem is not null && (fallbackItem.IsPaused || fallbackItem.CanResume))
        {
            if (!string.IsNullOrWhiteSpace(fallbackItem.ResumeKey))
            {
                _resumeKeyToIncomingItem.TryRemove(fallbackItem.ResumeKey, out _);
                FileSaveHelper.DeleteResumeArtifacts(_getDownloadDir(), fallbackItem.ResumeKey);
            }
            fallbackItem.MarkCancelled("已取消");
            if (fallbackItem.IsIncoming && !string.IsNullOrWhiteSpace(fallbackItem.SenderDeviceId))
            {
                _ = NotifyPeerCancelPausedAsync(transferId, fallbackItem.SenderDeviceId, fallbackItem.SenderDeviceId, "接收方已取消");
            }
            else if (!fallbackItem.IsIncoming)
            {
                _ = NotifyPeerCancelPausedAsync(transferId, _localDeviceId, fallbackItem.TargetDeviceId, "发送方已取消");
            }
        }
    }

    public void DeletePartialForRecord(string? resumeKey, string? uiEventId = null)
    {
        if (!string.IsNullOrWhiteSpace(uiEventId))
        {
            _resumableOutgoing.TryRemove(uiEventId, out _);
            _resumableIncoming.TryRemove(uiEventId, out _);
        }
        if (!string.IsNullOrWhiteSpace(resumeKey))
        {
            _resumeKeyToIncomingItem.TryRemove(resumeKey, out _);
            FileSaveHelper.DeleteResumeArtifacts(_getDownloadDir(), resumeKey);
        }
    }

    private async Task NotifyPeerCancelPausedAsync(string wireTransferId, string senderId, string? targetDeviceId, string reason)
    {
        var cancelJson = ControlMessageParser.Serialize(FileCancelMessage.Create(
            wireTransferId, senderId, _localDeviceId, targetDeviceId: targetDeviceId, reason: reason, pause: false));
        foreach (var ch in _getLanChannels())
        {
            if (targetDeviceId is null || ch.PeerIds.Contains(targetDeviceId, StringComparer.Ordinal))
            {
                try { await ch.SendTextAsync(cancelJson, CancellationToken.None).ConfigureAwait(false); } catch { }
            }
        }
        var relay = _getRelayChannel();
        if (relay is not null && (targetDeviceId is null || relay.PeerIds.Contains(targetDeviceId, StringComparer.Ordinal)))
        {
            try { await relay.SendTextAsync(cancelJson, CancellationToken.None).ConfigureAwait(false); } catch { }
        }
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

        var resumeKey = !string.IsNullOrWhiteSpace(meta.FileFingerprint)
            ? FileStreamCodec.ComputeResumeKey(offer.SenderId, meta.FileName, offer.TotalBytes, offer.ChunkSize, meta.FileFingerprint)
            : null;

        _ = Task.Run(async () =>
        {
            // If a previous incoming session for the same resumeKey is still winding down on a stale channel, suspend it first so FileStream releases cleanly.
            if (resumeKey is not null && _activeIncomingByResumeKey.TryGetValue(resumeKey, out var prevSession))
            {
                prevSession.SuspendForTakeover();
                try
                {
                    await prevSession.ClosedTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                }
                catch { }
            }

            ResumableIncomingFile opened;
            try
            {
                opened = FileSaveHelper.OpenResumableIncomingTempFile(_getDownloadDir(), offer.TransferId, resumeKey, meta);
            }
            catch (Exception ex)
            {
                _dedup.Remove(offer.TransferId);
                await SendRejectAckAsync(replyChannel, offer, $"无法创建临时文件: {ex.Message}").ConfigureAwait(false);
                return;
            }

            var resumeChunks = opened.ResumeChunks;
            var resumedBytes = resumeChunks * offer.ChunkSize;
            var initPct = offer.TotalBytes > 0 ? resumedBytes * 100.0 / offer.TotalBytes : 0;

            FileTransferItem item;
            var reusedExistingItem = false;
            if (resumeKey is not null && _resumeKeyToIncomingItem.TryGetValue(resumeKey, out var existingItem))
            {
                item = existingItem;
                item.ResumeKey = resumeKey;
                item.SenderDeviceId = offer.SenderId;
                item.MarkResuming(
                    replyChannel.TransportLabel,
                    resumeChunks > 0 ? $"续传接收中 {initPct:F0}%" : "接收中 0%",
                    transferredBytes: resumedBytes);
                reusedExistingItem = true;
            }
            else
            {
                var uiId = !string.IsNullOrWhiteSpace(opened.ExistingUiEventId) ? opened.ExistingUiEventId : offer.TransferId;
                item = new FileTransferItem(
                    uiId,
                    DateTime.Now,
                    isIncoming: true,
                    meta.FileName,
                    meta.Mime,
                    meta.SenderName,
                    string.Empty,
                    meta.TotalBytes,
                    replyChannel.TransportLabel,
                    resumeChunks > 0 ? $"续传接收中 {initPct:F0}%" : "接收中 0%",
                    isError: false,
                    isInProgress: true,
                    transferredBytes: resumedBytes,
                    progressPercent: initPct,
                    resumeKey: resumeKey,
                    senderDeviceId: offer.SenderId);
                if (resumeKey is not null)
                    _resumeKeyToIncomingItem[resumeKey] = item;
            }

            var session = new IncomingSession(
                offer,
                meta,
                baseNonce,
                opened.TempPath,
                opened.MetaPath,
                resumeKey,
                opened.Stream,
                resumeChunks,
                replyChannel,
                item);

            if (!_incoming.TryAdd(offer.TransferId, session))
            {
                await CleanupIncomingAsync(session, committed: false, preserveForResume: resumeChunks > 0).ConfigureAwait(false);
                session.MarkClosed();
                session.Dispose();
                return;
            }

            _uiToActiveWire[item.EventId] = offer.TransferId;
            if (resumeKey is not null)
                _activeIncomingByResumeKey[resumeKey] = session;

            if (!reusedExistingItem)
                FileTransferAdded?.Invoke(item);

            var acceptAckJson = ControlMessageParser.Serialize(FileAckMessage.Create(
                offer.TransferId,
                offer.SenderId,
                _localDeviceId,
                ackedChunk: resumeChunks - 1L,
                accepted: true,
                completed: false));

            var ackSent = await replyChannel.SendTextAsync(acceptAckJson, CancellationToken.None).ConfigureAwait(false);
            if (!ackSent)
            {
                await CleanupIncomingAsync(session, committed: false, preserveForResume: resumeChunks > 0).ConfigureAwait(false);
                _incoming.TryRemove(offer.TransferId, out _);
                _uiToActiveWire.TryRemove(new KeyValuePair<string, string>(item.EventId, offer.TransferId));
                if (resumeKey is not null)
                    _activeIncomingByResumeKey.TryRemove(new KeyValuePair<string, IncomingSession>(resumeKey, session));
                _dedup.Remove(offer.TransferId);
                session.MarkClosed();
                session.Dispose();
                if (resumeChunks > 0 && resumeKey is not null)
                {
                    _resumableIncoming[item.EventId] = new ResumableIncomingRecord(item, offer.SenderId, resumeKey, offer.TransferId, resumeChunks, offer.TotalChunks, offer.TotalBytes);
                    item.MarkFailed(replyChannel.TransportLabel, $"连接中断 ({initPct:F0}%)，可继续", canResume: true);
                }
                else
                {
                    item.MarkFailed(replyChannel.TransportLabel, "连接中断");
                }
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
        if (!string.Equals(ack.SenderId, _localDeviceId, StringComparison.Ordinal))
            return;

        if (ack.ResumeRequest)
        {
            var matched = _resumableOutgoing.Values.FirstOrDefault(r =>
                string.Equals(r.LastWireTransferId, ack.TransferId, StringComparison.Ordinal) ||
                string.Equals(r.Item.EventId, ack.TransferId, StringComparison.Ordinal) ||
                (!string.IsNullOrWhiteSpace(ack.Reason) && string.Equals(r.ResumeKey, ack.Reason, StringComparison.Ordinal)));
            if (matched is not null)
            {
                AppLogger.Info("FileStream", $"Received resume request from {ack.ReceiverId} for {matched.Item.FileName}; resuming transfer.");
                _ = Task.Run(() => ResumeTransferAsync(matched.Item.EventId));
            }
            return;
        }

        if (!_outgoing.TryGetValue(ack.TransferId, out var session))
            return;

        session.OnAckReceived(ack, channelId);
    }

    public void HandleIncomingCancel(FileCancelMessage cancel)
    {
        if (_outgoing.TryGetValue(cancel.TransferId, out var outSession))
        {
            outSession.OnRemoteCancel(cancel.ActorId, cancel.Reason ?? (cancel.Pause ? "对端已暂停" : "对端已取消"), cancel.Pause);
        }
        else if (!cancel.Pause)
        {
            var pausedOut = _resumableOutgoing.Values.FirstOrDefault(r =>
                string.Equals(r.LastWireTransferId, cancel.TransferId, StringComparison.Ordinal) ||
                string.Equals(r.Item.EventId, cancel.TransferId, StringComparison.Ordinal));
            if (pausedOut is not null && _resumableOutgoing.TryRemove(pausedOut.Item.EventId, out _))
            {
                pausedOut.Item.MarkCancelled(cancel.Reason ?? "对端已取消");
            }
        }

        if (_incoming.TryGetValue(cancel.TransferId, out var inSession))
        {
            if (string.Equals(cancel.ActorId, inSession.Offer.SenderId, StringComparison.Ordinal))
                inSession.CancelFromRemote(cancel.Reason ?? (cancel.Pause ? "发送方已暂停" : "发送方已取消"), cancel.Pause);
        }
        else if (!cancel.Pause)
        {
            var pausedIn = _resumableIncoming.Values.FirstOrDefault(r =>
                (string.Equals(r.LastWireTransferId, cancel.TransferId, StringComparison.Ordinal) ||
                 string.Equals(r.Item.EventId, cancel.TransferId, StringComparison.Ordinal)) &&
                string.Equals(r.SenderId, cancel.ActorId, StringComparison.Ordinal));
            if (pausedIn is not null && _resumableIncoming.TryRemove(pausedIn.Item.EventId, out _))
            {
                _resumeKeyToIncomingItem.TryRemove(pausedIn.ResumeKey, out _);
                FileSaveHelper.DeleteResumeArtifacts(_getDownloadDir(), pausedIn.ResumeKey);
                pausedIn.Item.MarkCancelled(cancel.Reason ?? "发送方已取消");
            }
        }
    }

    public void OnChannelDisconnected(string channelId)
    {
        foreach (var outSession in _outgoing.Values)
            outSession.RemoveChannel(channelId, "连接中断");

        foreach (var inSession in _incoming.Values)
        {
            if (string.Equals(inSession.ReplyChannel.ChannelId, channelId, StringComparison.Ordinal))
                inSession.AbortFromDisconnect("连接中断");
        }
    }

    public void OnRelayPeersUpdated(IReadOnlyList<PeerInfo> peers)
    {
        var onlineIds = peers.Select(p => p.DeviceId).ToHashSet(StringComparer.Ordinal);
        foreach (var outSession in _outgoing.Values)
            outSession.PruneRelayReceiversNotIn(onlineIds);

        foreach (var inSession in _incoming.Values)
        {
            if (inSession.ReplyChannel.IsRelay && !onlineIds.Contains(inSession.Offer.SenderId))
                inSession.AbortFromDisconnect("发送方已离线");
        }
    }

    private async Task<StreamTransportChannel?> TryResolveP2pChannelAsync(
        string peerId,
        long totalBytes,
        FileTransferItem transferItem,
        bool showProbingStatus,
        CancellationToken ct)
    {
        var cached = _getCachedP2pChannel?.Invoke(peerId);
        if (cached is not null)
            return cached;

        if (_tryAcquireP2pChannelAsync is null || _canAttemptP2p?.Invoke(peerId, totalBytes) != true)
            return null;

        if (showProbingStatus)
            transferItem.UpdateProgress(transferItem.TransferredBytes, 0, "P2P 探测", "正在尝试 P2P 直连...");

        try
        {
            return await _tryAcquireP2pChannelAsync(peerId, totalBytes, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("FileStream", $"P2P acquire failed for {peerId}, falling back to Relay: {ex.Message}");
            return null;
        }
    }

    private async Task<List<(string PeerId, StreamTransportChannel Channel)>> AcquireP2pChannelsForPeersAsync(
        IReadOnlyList<string> candidatePeerIds,
        long totalBytes,
        FileTransferItem transferItem,
        bool showProbingStatus,
        CancellationToken ct)
    {
        var resolved = new List<(string PeerId, StreamTransportChannel Channel)>();
        var toPunch = new List<string>();

        foreach (var peerId in candidatePeerIds)
        {
            var cached = _getCachedP2pChannel?.Invoke(peerId);
            if (cached is not null)
                resolved.Add((peerId, cached));
            else if (_tryAcquireP2pChannelAsync is not null && _canAttemptP2p?.Invoke(peerId, totalBytes) == true)
                toPunch.Add(peerId);
        }

        if (toPunch.Count == 0 || _tryAcquireP2pChannelAsync is null)
            return resolved;

        if (showProbingStatus && resolved.Count == 0)
            transferItem.UpdateProgress(transferItem.TransferredBytes, 0, "P2P 探测", "正在尝试 P2P 直连...");

        var tasks = toPunch.Select(async peerId =>
        {
            try
            {
                var ch = await _tryAcquireP2pChannelAsync(peerId, totalBytes, ct).ConfigureAwait(false);
                return (peerId, ch);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                AppLogger.Warn("FileStream", $"P2P acquire failed for {peerId}: {ex.Message}");
                return (peerId, (StreamTransportChannel?)null);
            }
        }).ToArray();

        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        foreach (var (peerId, ch) in results)
        {
            if (ch is not null)
                resolved.Add((peerId, ch));
        }

        return resolved;
    }

    internal static string FormatCombinedTransportLabel(bool hasLan, bool hasP2p, bool hasRelay)
    {
        var activeCount = (hasLan ? 1 : 0) + (hasP2p ? 1 : 0) + (hasRelay ? 1 : 0);
        if (activeCount == 0) return "离线";
        if (activeCount == 1)
        {
            if (hasLan) return "局域网";
            if (hasP2p) return "P2P 直连";
            return "中转";
        }

        var parts = new List<string>(3);
        if (hasLan) parts.Add("局域网");
        if (hasP2p) parts.Add("P2P");
        if (hasRelay) parts.Add("中转");
        return string.Join("+", parts);
    }

    private async Task RunIncomingReceiveLoopAsync(IncomingSession session)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var sw = Stopwatch.StartNew();
        var lastUiMs = 0L;
        var lastSpeedMs = 0L;
        var currentSpeed = 0.0;

        long expectedChunk = session.InitialResumeChunks;
        long bytesWritten = session.InitialResumeChunks * session.Offer.ChunkSize;
        var lastSpeedBytes = bytesWritten;
        var committed = false;
        var preservePartial = false;

        void PersistResumeProgress(long completedChunks)
        {
            if (session.ResumeKey is null || session.MetaPath is null || string.IsNullOrWhiteSpace(session.Meta.FileFingerprint))
                return;
            if (completedChunks <= 0) return;
            FileSaveHelper.SaveResumeMetadata(session.MetaPath, new IncomingResumeMetadata(
                ResumeKey: session.ResumeKey,
                SenderId: session.Offer.SenderId,
                SenderName: session.Meta.SenderName,
                FileName: session.Meta.FileName,
                Mime: session.Meta.Mime,
                TotalBytes: session.Offer.TotalBytes,
                ChunkSize: session.Offer.ChunkSize,
                TotalChunks: session.Offer.TotalChunks,
                FileFingerprint: session.Meta.FileFingerprint,
                ReceivedChunks: completedChunks,
                UiEventId: session.Item.EventId,
                UpdatedAtMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        }

        try
        {
            // Pre-hash existing resumed prefix on disk before appending new chunks so final SHA-256 validates full file integrity.
            if (bytesWritten > 0)
            {
                session.FileStream.Seek(0, SeekOrigin.Begin);
                var preBuf = new byte[session.Offer.ChunkSize];
                var remaining = bytesWritten;
                while (remaining > 0)
                {
                    var toRead = (int)Math.Min(preBuf.Length, remaining);
                    var n = await ReadExactOrEofAsync(session.FileStream, preBuf, toRead, session.Cts.Token).ConfigureAwait(false);
                    if (n != toRead)
                        throw new InvalidDataException("本地断点临时文件损坏，请重新传输");
                    hasher.AppendData(preBuf, 0, n);
                    remaining -= n;
                }
                session.FileStream.Seek(bytesWritten, SeekOrigin.Begin);
                AppLogger.Info("FileStream", $"Resuming incoming file {session.Meta.FileName} from chunk {expectedChunk}/{session.Offer.TotalChunks} ({bytesWritten}/{session.Offer.TotalBytes}B)");
            }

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
                    throw new TransferAbortedException("传输超时", remoteCancelled: false, remotePaused: false);
                }

                if (ev is IncomingCancelSignal cancelSignal)
                {
                    if (cancelSignal.ForTakeover)
                    {
                        preservePartial = expectedChunk > 0 && session.ResumeKey is not null;
                        if (preservePartial)
                        {
                            try { await session.FileStream.FlushAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
                            PersistResumeProgress(expectedChunk);
                        }
                        return;
                    }
                    if (cancelSignal.IsLocalPause)
                    {
                        throw new OperationCanceledException(cancelSignal.Reason);
                    }
                    if (cancelSignal.FromRemote)
                        throw new TransferAbortedException(cancelSignal.Reason, remoteCancelled: !cancelSignal.IsPause, remotePaused: cancelSignal.IsPause);
                    if (cancelSignal.IsLocalUserCancel)
                        throw new OperationCanceledException(cancelSignal.Reason);
                    throw new TransferAbortedException(cancelSignal.Reason, remoteCancelled: false, remotePaused: false);
                }

                if (ev is DecodedFileChunkFrame chunk)
                {
                    var h = chunk.Header;
                    // Multi-receiver broadcast with mixed resume offsets: ignore already-persisted prefix chunks while still advancing ACK window.
                    if (h.ChunkIndex < expectedChunk)
                    {
                        if ((h.ChunkIndex + 1) % ProtocolConstants.FileStreamAckStride == 0)
                        {
                            var skipAckJson = ControlMessageParser.Serialize(FileAckMessage.Create(
                                session.Offer.TransferId,
                                session.Offer.SenderId,
                                _localDeviceId,
                                ackedChunk: expectedChunk - 1,
                                accepted: true,
                                completed: false));
                            _ = await session.ReplyChannel.SendTextAsync(skipAckJson, CancellationToken.None).ConfigureAwait(false);
                        }
                        continue;
                    }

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
                        if (!h.IsFinal && session.ResumeKey is not null)
                        {
                            await session.FileStream.FlushAsync(session.Cts.Token).ConfigureAwait(false);
                            PersistResumeProgress(expectedChunk);
                        }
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
                            throw new TransferAbortedException("连接中断", remoteCancelled: false, remotePaused: false);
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

                    var finalPath = FileSaveHelper.CommitIncomingTempFile(session.TempPath, _getDownloadDir(), session.Meta.FileName, session.MetaPath);
                    committed = true;
                    if (session.ResumeKey is not null)
                        _resumeKeyToIncomingItem.TryRemove(session.ResumeKey, out _);
                    _resumableIncoming.TryRemove(session.Item.EventId, out _);

                    var completeAckJson = ControlMessageParser.Serialize(FileAckMessage.Create(
                        session.Offer.TransferId,
                        session.Offer.SenderId,
                        _localDeviceId,
                        ackedChunk: session.Offer.TotalChunks - 1,
                        accepted: true,
                        completed: true));
                    _ = await session.ReplyChannel.SendTextAsync(completeAckJson, CancellationToken.None).ConfigureAwait(false);

                    session.Item.MarkCompleted(Path.GetFileName(finalPath), finalPath, session.ReplyChannel.TransportLabel, "已保存");
                    AppLogger.Info("FileStream", $"Received file ok: id={session.Offer.TransferId}, name={Path.GetFileName(finalPath)}, bytes={session.Offer.TotalBytes}, resumedFrom={session.InitialResumeChunks}, transport={session.ReplyChannel.TransportLabel}");
                    RemoteFileReceived?.Invoke(session.Item);
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            if (session.ForTakeover)
            {
                preservePartial = expectedChunk > 0 && session.ResumeKey is not null;
                if (preservePartial)
                {
                    try { await session.FileStream.FlushAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
                    PersistResumeProgress(expectedChunk);
                }
                return;
            }

            if (session.LocallyPaused)
            {
                preservePartial = session.ResumeKey is not null && expectedChunk > 0;
                if (preservePartial)
                {
                    try { await session.FileStream.FlushAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
                    PersistResumeProgress(expectedChunk);
                }
                await CleanupIncomingAsync(session, committed: false, preserveForResume: preservePartial).ConfigureAwait(false);
                var cancelJson = ControlMessageParser.Serialize(FileCancelMessage.Create(
                    session.Offer.TransferId,
                    session.Offer.SenderId,
                    _localDeviceId,
                    targetDeviceId: session.Offer.SenderId,
                    reason: "接收方已暂停",
                    pause: true));
                _ = await session.ReplyChannel.SendTextAsync(cancelJson, CancellationToken.None).ConfigureAwait(false);

                var pct = session.Offer.TotalBytes > 0 ? bytesWritten * 100.0 / session.Offer.TotalBytes : 0;
                if (session.ResumeKey is not null)
                {
                    _resumableIncoming[session.Item.EventId] = new ResumableIncomingRecord(
                        session.Item, session.Offer.SenderId, session.ResumeKey, session.Offer.TransferId,
                        expectedChunk, session.Offer.TotalChunks, session.Offer.TotalBytes);
                }
                session.Item.MarkPaused($"已暂停 ({pct:F0}%)", session.ReplyChannel.TransportLabel, canResume: session.ResumeKey is not null, transferredBytes: bytesWritten);
                AppLogger.Info("FileStream", $"Receive paused locally: id={session.Offer.TransferId}, name={session.Meta.FileName}, chunks={expectedChunk}/{session.Offer.TotalChunks}");
                return;
            }

            AppLogger.Info("FileStream", $"Receive cancelled locally: id={session.Offer.TransferId}, name={session.Meta.FileName}");
            await CleanupIncomingAsync(session, committed: false, preserveForResume: false).ConfigureAwait(false);
            if (session.ResumeKey is not null)
                _resumeKeyToIncomingItem.TryRemove(session.ResumeKey, out _);
            _resumableIncoming.TryRemove(session.Item.EventId, out _);
            var reason = session.LocalCancelReason ?? "已取消";
            var cancelJson2 = ControlMessageParser.Serialize(FileCancelMessage.Create(
                session.Offer.TransferId,
                session.Offer.SenderId,
                _localDeviceId,
                targetDeviceId: session.Offer.SenderId,
                reason: reason,
                pause: false));
            _ = await session.ReplyChannel.SendTextAsync(cancelJson2, CancellationToken.None).ConfigureAwait(false);
            session.Item.MarkCancelled("已取消");
        }
        catch (TransferAbortedException ex)
        {
            AppLogger.Warn("FileStream", $"Receive aborted: id={session.Offer.TransferId}, name={session.Meta.FileName}, remoteCancelled={ex.RemoteCancelled}, remotePaused={ex.RemotePaused}, reason={ex.Message}");
            var keepPart = !ex.RemoteCancelled && session.ResumeKey is not null && expectedChunk > 0;
            preservePartial = keepPart;
            if (keepPart)
            {
                try { await session.FileStream.FlushAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
                PersistResumeProgress(expectedChunk);
            }
            await CleanupIncomingAsync(session, committed: false, preserveForResume: keepPart).ConfigureAwait(false);
            if (!committed && bytesWritten == 0 && !ex.RemoteCancelled && !ex.RemotePaused)
                _dedup.Remove(session.Offer.TransferId);

            var pct = session.Offer.TotalBytes > 0 ? bytesWritten * 100.0 / session.Offer.TotalBytes : 0;
            if (ex.RemotePaused)
            {
                if (session.ResumeKey is not null)
                {
                    _resumableIncoming[session.Item.EventId] = new ResumableIncomingRecord(
                        session.Item, session.Offer.SenderId, session.ResumeKey, session.Offer.TransferId,
                        expectedChunk, session.Offer.TotalChunks, session.Offer.TotalBytes);
                }
                session.Item.MarkPaused($"{ex.Message} ({pct:F0}%)", session.ReplyChannel.TransportLabel, canResume: session.ResumeKey is not null, transferredBytes: bytesWritten);
            }
            else if (ex.RemoteCancelled)
            {
                if (session.ResumeKey is not null)
                    _resumeKeyToIncomingItem.TryRemove(session.ResumeKey, out _);
                _resumableIncoming.TryRemove(session.Item.EventId, out _);
                session.Item.MarkCancelled(ex.Message);
            }
            else if (keepPart && session.ResumeKey is not null)
            {
                _resumableIncoming[session.Item.EventId] = new ResumableIncomingRecord(
                    session.Item, session.Offer.SenderId, session.ResumeKey, session.Offer.TransferId,
                    expectedChunk, session.Offer.TotalChunks, session.Offer.TotalBytes);
                session.Item.MarkFailed(session.ReplyChannel.TransportLabel, $"{ex.Message} ({pct:F0}%)，可继续", canResume: true);
            }
            else
            {
                if (session.ResumeKey is not null)
                    _resumeKeyToIncomingItem.TryRemove(session.ResumeKey, out _);
                _resumableIncoming.TryRemove(session.Item.EventId, out _);
                session.Item.MarkFailed(session.ReplyChannel.TransportLabel, ex.Message);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("FileStream", $"Receive failed: id={session.Offer.TransferId}, name={session.Meta.FileName}", ex);
            // Data integrity error (corrupt part/SHA mismatch): wipe part so next retry starts cleanly.
            await CleanupIncomingAsync(session, committed: false, preserveForResume: false).ConfigureAwait(false);
            if (session.ResumeKey is not null)
                _resumeKeyToIncomingItem.TryRemove(session.ResumeKey, out _);
            _resumableIncoming.TryRemove(session.Item.EventId, out _);
            var cancelJson = ControlMessageParser.Serialize(FileCancelMessage.Create(
                session.Offer.TransferId,
                session.Offer.SenderId,
                _localDeviceId,
                targetDeviceId: session.Offer.SenderId,
                reason: ex.Message,
                pause: false));
            _ = await session.ReplyChannel.SendTextAsync(cancelJson, CancellationToken.None).ConfigureAwait(false);
            session.Item.MarkFailed(session.ReplyChannel.TransportLabel, $"接收失败: {ex.Message}");
        }
        finally
        {
            if (!committed)
                await CleanupIncomingAsync(session, committed, preserveForResume: preservePartial).ConfigureAwait(false);
            _incoming.TryRemove(session.Offer.TransferId, out _);
            _uiToActiveWire.TryRemove(new KeyValuePair<string, string>(session.Item.EventId, session.Offer.TransferId));
            if (session.ResumeKey is not null)
                _activeIncomingByResumeKey.TryRemove(new KeyValuePair<string, IncomingSession>(session.ResumeKey, session));
            session.MarkClosed();
            session.Dispose();
        }
    }

    private static async Task CleanupIncomingAsync(IncomingSession session, bool committed, bool preserveForResume = false)
    {
        if (!session.StreamDisposed)
        {
            session.StreamDisposed = true;
            try { await session.FileStream.DisposeAsync().ConfigureAwait(false); } catch { }
        }
        if (!committed && !preserveForResume)
        {
            FileSaveHelper.DeleteTempFileQuietly(session.TempPath);
            FileSaveHelper.DeleteTempFileQuietly(session.MetaPath);
        }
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
        string reason,
        bool pause = false)
    {
        if (channels.Count == 0) return;
        var cancelJson = ControlMessageParser.Serialize(FileCancelMessage.Create(
            transferId, senderId, senderId, targetDeviceId: targetDeviceId, reason: reason, pause: pause));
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
            outSession.PauseLocally();
        foreach (var inSession in _incoming.Values)
            inSession.AbortFromDisconnect("应用正在关闭");

        await Task.Delay(80).ConfigureAwait(false);
    }

    private sealed record ResumableOutgoingRecord(
        FileTransferItem Item,
        string LocalFilePath,
        string? TargetDeviceId,
        string? TargetDeviceName,
        string? FileFingerprint,
        string? ResumeKey,
        string LastWireTransferId);

    private sealed record ResumableIncomingRecord(
        FileTransferItem Item,
        string SenderId,
        string ResumeKey,
        string LastWireTransferId,
        long ReceivedChunks,
        long TotalChunks,
        long TotalBytes);

    private sealed class TransferAbortedException(
        string message,
        bool remoteCancelled,
        bool remotePaused = false,
        bool allowAutoRetry = false) : Exception(message)
    {
        public bool RemoteCancelled { get; } = remoteCancelled;
        public bool RemotePaused { get; } = remotePaused;
        public bool AllowAutoRetry { get; } = allowAutoRetry;
    }

    private sealed record IncomingCancelSignal(
        string Reason,
        bool FromRemote,
        bool IsLocalUserCancel,
        bool IsLocalPause = false,
        bool IsPause = false,
        bool ForTakeover = false);

    private sealed class IncomingSession : IDisposable
    {
        private readonly TaskCompletionSource _closedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public FileOfferMessage Offer { get; }
        public FileStreamMeta Meta { get; }
        public byte[] BaseNonce { get; }
        public string TempPath { get; }
        public string? MetaPath { get; }
        public string? ResumeKey { get; }
        public FileStream FileStream { get; }
        public long InitialResumeChunks { get; }
        public StreamTransportChannel ReplyChannel { get; }
        public FileTransferItem Item { get; }
        public Channel<object> Events { get; }
        public CancellationTokenSource Cts { get; } = new();
        public bool StreamDisposed { get; set; }
        public string? LocalCancelReason { get; private set; }
        public bool LocallyPaused { get; private set; }
        public bool ForTakeover { get; private set; }
        public Task ClosedTask => _closedTcs.Task;

        public IncomingSession(
            FileOfferMessage offer,
            FileStreamMeta meta,
            byte[] baseNonce,
            string tempPath,
            string? metaPath,
            string? resumeKey,
            FileStream fileStream,
            long initialResumeChunks,
            StreamTransportChannel replyChannel,
            FileTransferItem item)
        {
            Offer = offer;
            Meta = meta;
            BaseNonce = baseNonce;
            TempPath = tempPath;
            MetaPath = metaPath;
            ResumeKey = resumeKey;
            FileStream = fileStream;
            InitialResumeChunks = initialResumeChunks;
            ReplyChannel = replyChannel;
            Item = item;
            Events = Channel.CreateBounded<object>(new BoundedChannelOptions(32)
            {
                SingleReader = true,
                FullMode = BoundedChannelFullMode.Wait
            });
        }

        public void PauseLocally(string reason)
        {
            LocallyPaused = true;
            LocalCancelReason = reason;
            Events.Writer.TryWrite(new IncomingCancelSignal(reason, FromRemote: false, IsLocalUserCancel: false, IsLocalPause: true, IsPause: true));
            try { Cts.Cancel(); } catch { }
        }

        public void SuspendForTakeover()
        {
            ForTakeover = true;
            Events.Writer.TryWrite(new IncomingCancelSignal("takeover", FromRemote: false, IsLocalUserCancel: false, ForTakeover: true));
            try { Cts.Cancel(); } catch { }
        }

        public void CancelLocally(string reason)
        {
            LocalCancelReason = reason;
            Events.Writer.TryWrite(new IncomingCancelSignal(reason, FromRemote: false, IsLocalUserCancel: true));
            try { Cts.Cancel(); } catch { }
        }

        public void CancelFromRemote(string reason, bool isPause)
        {
            Events.Writer.TryWrite(new IncomingCancelSignal(reason, FromRemote: true, IsLocalUserCancel: false, IsPause: isPause));
        }

        public void AbortFromDisconnect(string reason)
        {
            Events.Writer.TryWrite(new IncomingCancelSignal(reason, FromRemote: false, IsLocalUserCancel: false));
        }

        public void FailInternal(string reason)
        {
            Events.Writer.TryWrite(new IncomingCancelSignal(reason, FromRemote: false, IsLocalUserCancel: false));
        }

        public void MarkClosed() => _closedTcs.TrySetResult();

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
        public bool WasRemotePaused { get; private set; }
        public bool LocallyPaused { get; private set; }
        public bool LocallyCancelled { get; private set; }

        public int AcceptedReceiverCount { get { lock (_gate) return _receivers.Count; } }
        public int ActiveReceiverCount { get { lock (_gate) return _receivers.Count; } }

        public void RegisterOfferedChannel(StreamTransportChannel channel)
        {
            lock (_gate)
            {
                _channels[channel.ChannelId] = channel;
            }
        }

        public void PauseLocally()
        {
            LocallyPaused = true;
            try { Cts.Cancel(); } catch { }
            lock (_gate) NotifyLocked();
        }

        public void CancelLocally()
        {
            LocallyCancelled = true;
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

        public void OnRemoteCancel(string actorId, string reason, bool isPause)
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
                    WasRemotePaused = isPause;
                    WasRemoteCancelled = !isPause;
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
                    .Where(r => r.Channel.IsRelay && !onlineRelayPeerIds.Contains(r.DeviceId))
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
