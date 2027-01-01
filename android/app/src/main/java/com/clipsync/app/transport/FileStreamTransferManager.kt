package com.clipsync.app.transport

import android.net.Uri
import android.os.SystemClock
import com.clipsync.app.crypto.DerivedKeys
import com.clipsync.app.crypto.SyncCrypto
import com.clipsync.app.data.AppLogger
import com.clipsync.app.data.FileTransferItem
import com.clipsync.app.data.FileTransferStore
import com.clipsync.app.data.LocalFileSource
import com.clipsync.app.data.ResumableIncomingSink
import com.clipsync.app.protocol.DecodedFileChunkFrame
import com.clipsync.app.protocol.DeduplicationCache
import com.clipsync.app.protocol.EventIdGenerator
import com.clipsync.app.protocol.FileAckMessage
import com.clipsync.app.protocol.FileCancelMessage
import com.clipsync.app.protocol.FileChunkHeader
import com.clipsync.app.protocol.FileDoneMessage
import com.clipsync.app.protocol.FileOfferMessage
import com.clipsync.app.protocol.FileStreamCodec
import com.clipsync.app.protocol.FileStreamFinal
import com.clipsync.app.protocol.FileStreamMeta
import com.clipsync.app.protocol.PeerInfo
import com.clipsync.app.protocol.ProtocolConstants
import com.clipsync.app.protocol.ProtocolJson
import com.clipsync.app.service.FileTransferNotifier
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitAll
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.delay
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull
import java.io.IOException
import java.io.InputStream
import java.security.GeneralSecurityException
import java.security.MessageDigest
import java.util.Base64
import java.util.concurrent.ConcurrentHashMap

/**
 * 文件流式传输底层通道类型（用于区分局域网直连、跨网 P2P 打洞直连与中转兜底，并隔离各通道生命周期）。
 */
enum class StreamTransportKind {
    LAN,
    P2P,
    RELAY
}

data class StreamTransportChannel(
    val channelId: String,
    val transportLabel: String,
    val kind: StreamTransportKind,
    val peerIds: List<String>,
    val sendText: (String) -> Boolean,
    val sendBinary: suspend (ByteArray) -> Boolean
) {
    val isLan: Boolean get() = kind == StreamTransportKind.LAN
    val isP2p: Boolean get() = kind == StreamTransportKind.P2P
    val isRelay: Boolean get() = kind == StreamTransportKind.RELAY
}

class FileStreamTransferManager(
    private val scope: CoroutineScope,
    private val fileTransferStore: FileTransferStore,
    private val notifier: FileTransferNotifier,
    private val onUserNotice: (String) -> Unit,
    private val dedup: DeduplicationCache,
    private val getKeys: () -> DerivedKeys?,
    private val getLocalDeviceInfo: () -> Pair<String, String>,
    private val getLanChannels: () -> List<StreamTransportChannel>,
    private val getRelayChannel: () -> StreamTransportChannel?,
    private val getCachedP2pChannel: ((String) -> StreamTransportChannel?)? = null,
    private val canAttemptP2p: ((String, Long) -> Boolean)? = null,
    private val tryAcquireP2pChannel: (suspend (String, Long) -> StreamTransportChannel?)? = null
) {
    private val outgoing = ConcurrentHashMap<String, OutgoingSession>()
    private val incoming = ConcurrentHashMap<String, IncomingSession>()
    private val uiToActiveWire = ConcurrentHashMap<String, String>()
    private val resumableOutgoing = ConcurrentHashMap<String, ResumableOutgoingRecord>()
    private val resumableIncoming = ConcurrentHashMap<String, ResumableIncomingRecord>()
    private val resumeKeyToIncomingUiId = ConcurrentHashMap<String, String>()
    private val activeIncomingByResumeKey = ConcurrentHashMap<String, IncomingSession>()
    private val outgoingUiInFlight = ConcurrentHashMap<String, Boolean>()

    suspend fun sendFile(
        source: LocalFileSource,
        targetDeviceId: String? = null,
        targetDeviceName: String? = null
    ): String? {
        if (getKeys() == null) {
            source.closeQuietly()
            return "尚未配对，请先扫码连接电脑"
        }
        val (_, localDeviceName) = getLocalDeviceInfo()

        if (source.byteSize <= 0L) {
            source.closeQuietly()
            return "无法发送空文件：${source.fileName}"
        }

        val normalizedTargetId = targetDeviceId?.trim()?.takeIf { it.isNotBlank() }
        val targetDisplayName = if (normalizedTargetId == null) {
            null
        } else {
            targetDeviceName?.trim()?.takeIf { it.isNotBlank() } ?: normalizedTargetId
        }
        val peerDisplayLabel = if (targetDisplayName != null) "发给 $targetDisplayName" else localDeviceName

        val nowMs = System.currentTimeMillis()
        val uiEventId = EventIdGenerator.next(nowMs)

        fileTransferStore.add(
            FileTransferItem(
                eventId = uiEventId,
                timeMillis = nowMs,
                isIncoming = false,
                fileName = source.fileName,
                mime = source.mime,
                senderName = peerDisplayLabel,
                localUri = source.localUri,
                byteSize = source.byteSize,
                transportLabel = "准备中",
                statusLabel = if (targetDisplayName != null) "等待 $targetDisplayName 响应..." else "等待对端响应...",
                isError = false,
                isInProgress = true,
                targetDeviceId = normalizedTargetId,
                targetDeviceName = targetDisplayName
            )
        )

        return sendFileCore(
            uiEventId = uiEventId,
            source = source,
            normalizedTargetId = normalizedTargetId,
            targetDisplayName = targetDisplayName,
            isResumingExisting = false
        )
    }

    /**
     * 从断点恢复指定的暂停或中断传输（发送端直接重新发起续传，接收端向发送方发送续传请求）。
     */
    suspend fun resumeTransfer(item: FileTransferItem): String? {
        val uiEventId = item.eventId
        if (uiEventId.isBlank()) return null
        if (getKeys() == null) return "尚未配对，请先扫码连接电脑"

        resumableOutgoing[uiEventId]?.let { outRec ->
            return sendFileCore(
                uiEventId = uiEventId,
                source = outRec.source,
                normalizedTargetId = outRec.targetDeviceId,
                targetDisplayName = outRec.targetDeviceName,
                isResumingExisting = true
            )
        }

        resumableIncoming[uiEventId]?.let { inRec ->
            return requestRemoteResume(
                item = item,
                senderId = inRec.senderId,
                wireTransferId = inRec.lastWireTransferId,
                resumeKey = inRec.resumeKey,
                receivedChunks = inRec.receivedChunks
            )
        }

        // Cold-start fallback: recover persisted resumable transfer across process restart
        if (!item.canResume) return null
        if (!item.isIncoming) {
            val uri = runCatching { Uri.parse(item.localUri) }.getOrNull()
            if (uri == null || item.localUri.isBlank()) {
                fileTransferStore.markFailed(uiEventId, "文件缺失", "源文件不可用，无法续传", canResume = false)
                return "源文件不可用，无法续传：${item.fileName}"
            }
            val inspected = fileTransferStore.inspectFileUri(uri, preopenFd = false).getOrNull()
            if (inspected == null) {
                fileTransferStore.markFailed(uiEventId, "文件缺失", "源文件不存在或无权读取，无法续传", canResume = false)
                return "源文件不存在或无权读取：${item.fileName}"
            }
            return sendFileCore(
                uiEventId = uiEventId,
                source = inspected,
                normalizedTargetId = item.targetDeviceId,
                targetDisplayName = item.targetDeviceName,
                isResumingExisting = true
            )
        }

        val resumeKey = item.resumeKey?.takeIf { it.isNotBlank() }
        val senderId = item.senderDeviceId?.takeIf { it.isNotBlank() }
        if (resumeKey != null && senderId != null) {
            val meta = fileTransferStore.readResumeMetadata(resumeKey)
            if (meta != null && meta.receivedChunks > 0L) {
                resumeKeyToIncomingUiId[resumeKey] = uiEventId
                return requestRemoteResume(
                    item = item,
                    senderId = senderId,
                    wireTransferId = uiEventId,
                    resumeKey = resumeKey,
                    receivedChunks = meta.receivedChunks
                )
            }
        }
        fileTransferStore.markFailed(uiEventId, "断点失效", "临时分片已过期，请在发送端重发", canResume = false)
        return "临时分片已过期，请在发送端重新发送"
    }

    private fun requestRemoteResume(
        item: FileTransferItem,
        senderId: String,
        wireTransferId: String,
        resumeKey: String,
        receivedChunks: Long
    ): String? {
        val (localDeviceId, _) = getLocalDeviceInfo()
        val lanCh = getLanChannels().firstOrNull { senderId in it.peerIds }
        val relayCh = getRelayChannel()
        val relayHasSender = relayCh != null && senderId in relayCh.peerIds
        val channel = lanCh ?: if (relayHasSender) relayCh else null
        if (channel == null) {
            return "发送方当前不在线，待上线后可点击继续"
        }

        fileTransferStore.markResuming(item.eventId, channel.transportLabel, "请求发送方续传...")
        val reqJson = ProtocolJson.encode(
            FileAckMessage(
                transferId = wireTransferId,
                senderId = senderId,
                receiverId = localDeviceId,
                ackedChunk = maxOf(0L, receivedChunks - 1L),
                accepted = true,
                completed = false,
                reason = resumeKey,
                resumeRequest = true
            )
        )
        if (!channel.sendText(reqJson)) {
            fileTransferStore.markPaused(item.eventId, "已暂停，发送方未响应", channel.transportLabel, canResume = true)
            return "发送续传请求失败，请在发送端点击继续"
        }

        scope.launch {
            delay(5_000L)
            val latest = fileTransferStore.getByEventId(item.eventId)
            if (latest != null && latest.isInProgress && !activeIncomingByResumeKey.containsKey(resumeKey)) {
                val pct = if (latest.byteSize > 0L) ((latest.transferredBytes * 100.0) / latest.byteSize).toInt().coerceIn(0, 100) else 0
                fileTransferStore.markPaused(
                    item.eventId,
                    "已暂停 ($pct%)，请在发送端继续",
                    channel.transportLabel,
                    canResume = true
                )
            }
        }
        return null
    }

    private suspend fun sendFileCore(
        uiEventId: String,
        source: LocalFileSource,
        normalizedTargetId: String?,
        targetDisplayName: String?,
        isResumingExisting: Boolean
    ): String? {
        if (outgoingUiInFlight.putIfAbsent(uiEventId, true) != null) {
            return null
        }

        try {
            val derived = getKeys() ?: run {
                removeAndCloseResumableOutgoing(uiEventId, source)
                fileTransferStore.markFailed(uiEventId, "离线", "尚未配对，无法发送", canResume = false)
                return "尚未配对，请先扫码连接电脑"
            }
            val (localDeviceId, localDeviceName) = getLocalDeviceInfo()

            val totalBytes = source.byteSize
            if (totalBytes <= 0L) {
                removeAndCloseResumableOutgoing(uiEventId, source)
                fileTransferStore.markFailed(uiEventId, "失败", "无法发送空文件", canResume = false)
                return "无法发送空文件：${source.fileName}"
            }

            val chunkSize = ProtocolConstants.FILE_STREAM_CHUNK_SIZE_BYTES
            val totalChunks = (totalBytes + chunkSize - 1L) / chunkSize

            val fileFingerprint = withContext(Dispatchers.IO) {
                fileTransferStore.computeFileFingerprint(source)
            }
            val resumeKey = fileFingerprint?.takeIf { it.isNotBlank() }?.let { fp ->
                FileStreamCodec.computeResumeKey(localDeviceId, source.fileName, totalBytes, chunkSize, fp)
            }

            if (isResumingExisting) {
                fileTransferStore.markResuming(
                    eventId = uiEventId,
                    transportLabel = "准备中",
                    statusLabel = if (targetDisplayName != null) "正在续传，等待 $targetDisplayName 响应..." else "正在续传，等待对端响应...",
                    resumeKey = resumeKey
                )
            }

            val baseRecord = ResumableOutgoingRecord(
                uiEventId = uiEventId,
                source = source,
                targetDeviceId = normalizedTargetId,
                targetDeviceName = targetDisplayName,
                fileFingerprint = fileFingerprint,
                resumeKey = resumeKey,
                lastWireTransferId = uiEventId
            )
            resumableOutgoing[uiEventId] = baseRecord

            for (attempt in 0..ProtocolConstants.FILE_AUTO_RESUME_MAX_RETRIES) {
                val lanChannels = getLanChannels()
                val relayChannel = getRelayChannel()
                val lanPeerIds = lanChannels.flatMap { it.peerIds }.toSet()
                val relayPeerIds = relayChannel?.peerIds?.toSet() ?: emptySet()

                var targetedLanChannel: StreamTransportChannel? = null
                var relayHasTarget = false
                if (normalizedTargetId != null) {
                    targetedLanChannel = lanChannels.firstOrNull { normalizedTargetId in it.peerIds }
                    relayHasTarget = relayChannel != null && normalizedTargetId in relayPeerIds
                    if (targetedLanChannel == null && !relayHasTarget) {
                        if (attempt < ProtocolConstants.FILE_AUTO_RESUME_MAX_RETRIES && attempt > 0) {
                            val currentBytes = fileTransferStore.getByEventId(uiEventId)?.transferredBytes ?: 0L
                            fileTransferStore.updateProgress(uiEventId, currentBytes, 0.0, "重连中", "等待 $targetDisplayName 重连续传...")
                            delay(if (attempt == 1) 1_500L else 3_000L)
                            continue
                        }
                        fileTransferStore.markFailed(uiEventId, "离线", "目标设备 $targetDisplayName 未在线，可继续", canResume = true)
                        return "目标设备 $targetDisplayName 未在线，未能发送 ${source.fileName}"
                    }
                } else if (lanPeerIds.isEmpty() && relayPeerIds.isEmpty()) {
                    if (attempt < ProtocolConstants.FILE_AUTO_RESUME_MAX_RETRIES && attempt > 0) {
                        val currentBytes = fileTransferStore.getByEventId(uiEventId)?.transferredBytes ?: 0L
                        fileTransferStore.updateProgress(uiEventId, currentBytes, 0.0, "重连中", "等待设备重连续传...")
                        delay(if (attempt == 1) 1_500L else 3_000L)
                        continue
                    }
                    fileTransferStore.markFailed(uiEventId, "离线", "无在线设备，可继续", canResume = true)
                    return "当前无在线设备，未能发送 ${source.fileName}"
                }

                val nowMs = System.currentTimeMillis()
                val wireTransferId = if (attempt == 0 && !isResumingExisting) uiEventId else EventIdGenerator.next(nowMs)
                val baseNonce = SyncCrypto.generateStreamBaseNonce()

                val streamMeta = FileStreamMeta(
                    transferId = wireTransferId,
                    senderId = localDeviceId,
                    senderName = localDeviceName,
                    ts = nowMs,
                    fileName = source.fileName,
                    mime = source.mime,
                    totalBytes = totalBytes,
                    chunkSize = chunkSize,
                    totalChunks = totalChunks,
                    fileFingerprint = fileFingerprint
                )
                val encryptedMeta = SyncCrypto.encryptFileMeta(derived, baseNonce, streamMeta)
                val baseNonceB64 = Base64.getEncoder().encodeToString(baseNonce)
                val encryptedMetaB64 = Base64.getEncoder().encodeToString(encryptedMeta)
                dedup.tryMarkSeen(wireTransferId)

                val transferJob = Job(currentCoroutineContext()[Job])
                val session = OutgoingSession(wireTransferId, totalChunks, transferJob, normalizedTargetId)
                outgoing[wireTransferId] = session
                uiToActiveWire[uiEventId] = wireTransferId
                resumableOutgoing[uiEventId] = baseRecord.copy(lastWireTransferId = wireTransferId)

                var activeChannels: List<StreamTransportChannel> = emptyList()
                var finalTransportLabel = "离线"
                var sentCancelToRemote = false
                var shouldAutoRetry = false
                var terminalError: String? = null

                try {
                    val outcome = withContext(Dispatchers.IO + transferJob) {
                        // Phase 1: Offer negotiation (LAN > P2P > Relay automatic priority & fallback)
                        if (normalizedTargetId != null) {
                            val targetIds = listOf(normalizedTargetId)
                            if (targetedLanChannel != null) {
                                session.registerOfferedChannel(targetedLanChannel)
                                val offerJson = ProtocolJson.encode(
                                    FileOfferMessage(
                                        transferId = wireTransferId,
                                        senderId = localDeviceId,
                                        ts = nowMs,
                                        totalBytes = totalBytes,
                                        chunkSize = chunkSize,
                                        totalChunks = totalChunks,
                                        baseNonce = baseNonceB64,
                                        encryptedMeta = encryptedMetaB64,
                                        excludeDeviceIds = null,
                                        targetDeviceIds = targetIds
                                    )
                                )
                                targetedLanChannel.sendText(offerJson)
                                session.waitForOfferResponses(1, ProtocolConstants.FILE_OFFER_LAN_TIMEOUT_MS)

                                if (session.acceptedReceiverCount == 0 && !session.wasExplicitlyRejected && relayHasTarget && relayChannel != null) {
                                    val p2pChannel = if (attempt == 0) {
                                        tryResolveP2pChannel(normalizedTargetId, totalBytes, uiEventId, showProbingStatus = true)
                                    } else {
                                        getCachedP2pChannel?.invoke(normalizedTargetId)
                                    }
                                    if (p2pChannel != null) {
                                        session.registerOfferedChannel(p2pChannel)
                                        val p2pOfferJson = ProtocolJson.encode(
                                            FileOfferMessage(
                                                transferId = wireTransferId,
                                                senderId = localDeviceId,
                                                ts = nowMs,
                                                totalBytes = totalBytes,
                                                chunkSize = chunkSize,
                                                totalChunks = totalChunks,
                                                baseNonce = baseNonceB64,
                                                encryptedMeta = encryptedMetaB64,
                                                excludeDeviceIds = null,
                                                targetDeviceIds = targetIds
                                            )
                                        )
                                        if (p2pChannel.sendText(p2pOfferJson)) {
                                            session.waitForOfferResponses(1, ProtocolConstants.P2P_OFFER_TIMEOUT_MS)
                                        }
                                    }

                                    if (session.acceptedReceiverCount == 0 && !session.wasExplicitlyRejected) {
                                        val currentBytes = fileTransferStore.getByEventId(uiEventId)?.transferredBytes ?: 0L
                                        fileTransferStore.updateProgress(uiEventId, currentBytes, 0.0, "中转", "切换中转等待对端响应...")
                                        session.registerOfferedChannel(relayChannel)
                                        val fallbackOfferJson = ProtocolJson.encode(
                                            FileOfferMessage(
                                                transferId = wireTransferId,
                                                senderId = localDeviceId,
                                                ts = nowMs,
                                                totalBytes = totalBytes,
                                                chunkSize = chunkSize,
                                                totalChunks = totalChunks,
                                                baseNonce = baseNonceB64,
                                                encryptedMeta = encryptedMetaB64,
                                                excludeDeviceIds = null,
                                                targetDeviceIds = targetIds
                                            )
                                        )
                                        relayChannel.sendText(fallbackOfferJson)
                                        session.waitForAnyAccept(ProtocolConstants.FILE_OFFER_RELAY_TIMEOUT_MS)
                                    }
                                }
                            } else if (relayHasTarget && relayChannel != null) {
                                var attemptedP2p = false
                                var p2pChannel = getCachedP2pChannel?.invoke(normalizedTargetId)
                                if (p2pChannel == null && attempt == 0 && canAttemptP2p?.invoke(normalizedTargetId, totalBytes) == true) {
                                    attemptedP2p = true
                                    p2pChannel = tryResolveP2pChannel(normalizedTargetId, totalBytes, uiEventId, showProbingStatus = true)
                                }

                                if (p2pChannel != null) {
                                    attemptedP2p = true
                                    session.registerOfferedChannel(p2pChannel)
                                    val p2pOfferJson = ProtocolJson.encode(
                                        FileOfferMessage(
                                            transferId = wireTransferId,
                                            senderId = localDeviceId,
                                            ts = nowMs,
                                            totalBytes = totalBytes,
                                            chunkSize = chunkSize,
                                            totalChunks = totalChunks,
                                            baseNonce = baseNonceB64,
                                            encryptedMeta = encryptedMetaB64,
                                            excludeDeviceIds = null,
                                            targetDeviceIds = targetIds
                                        )
                                    )
                                    if (p2pChannel.sendText(p2pOfferJson)) {
                                        session.waitForOfferResponses(1, ProtocolConstants.P2P_OFFER_TIMEOUT_MS)
                                    }
                                }

                                if (session.acceptedReceiverCount == 0 && !session.wasExplicitlyRejected) {
                                    if (attemptedP2p) {
                                        val currentBytes = fileTransferStore.getByEventId(uiEventId)?.transferredBytes ?: 0L
                                        fileTransferStore.updateProgress(uiEventId, currentBytes, 0.0, "中转", "P2P 未连通，自动切换中转...")
                                    }
                                    session.registerOfferedChannel(relayChannel)
                                    val offerJson = ProtocolJson.encode(
                                        FileOfferMessage(
                                            transferId = wireTransferId,
                                            senderId = localDeviceId,
                                            ts = nowMs,
                                            totalBytes = totalBytes,
                                            chunkSize = chunkSize,
                                            totalChunks = totalChunks,
                                            baseNonce = baseNonceB64,
                                            encryptedMeta = encryptedMetaB64,
                                            excludeDeviceIds = null,
                                            targetDeviceIds = targetIds
                                        )
                                    )
                                    relayChannel.sendText(offerJson)
                                    session.waitForOfferResponses(1, ProtocolConstants.FILE_OFFER_RELAY_TIMEOUT_MS)
                                }
                            }
                        } else {
                            val offeredChannelIds = linkedSetOf<String>()
                            for (ch in lanChannels) {
                                offeredChannelIds.add(ch.channelId)
                                session.registerOfferedChannel(ch)
                                val offerJson = ProtocolJson.encode(
                                    FileOfferMessage(
                                        transferId = wireTransferId,
                                        senderId = localDeviceId,
                                        ts = nowMs,
                                        totalBytes = totalBytes,
                                        chunkSize = chunkSize,
                                        totalChunks = totalChunks,
                                        baseNonce = baseNonceB64,
                                        encryptedMeta = encryptedMetaB64,
                                        excludeDeviceIds = null
                                    )
                                )
                                ch.sendText(offerJson)
                            }

                            val p2pPeerIds = linkedSetOf<String>()
                            val nonLanRelayPeers = relayPeerIds.filter { it !in lanPeerIds }
                            if (relayChannel != null && nonLanRelayPeers.isNotEmpty() && attempt == 0) {
                                val p2pChannels = acquireP2pChannelsForPeers(
                                    nonLanRelayPeers,
                                    totalBytes,
                                    uiEventId,
                                    showProbingStatus = lanChannels.isEmpty()
                                )
                                for ((peerId, p2pCh) in p2pChannels) {
                                    offeredChannelIds.add(p2pCh.channelId)
                                    session.registerOfferedChannel(p2pCh)
                                    val p2pOfferJson = ProtocolJson.encode(
                                        FileOfferMessage(
                                            transferId = wireTransferId,
                                            senderId = localDeviceId,
                                            ts = nowMs,
                                            totalBytes = totalBytes,
                                            chunkSize = chunkSize,
                                            totalChunks = totalChunks,
                                            baseNonce = baseNonceB64,
                                            encryptedMeta = encryptedMetaB64,
                                            excludeDeviceIds = null,
                                            targetDeviceIds = listOf(peerId)
                                        )
                                    )
                                    if (p2pCh.sendText(p2pOfferJson)) {
                                        p2pPeerIds.add(peerId)
                                    }
                                }
                            }

                            val directPeerIds = lanPeerIds + p2pPeerIds
                            var offeredPeerCount = directPeerIds.size
                            val hasRemainingRelayPeers = relayChannel != null && relayPeerIds.any { it !in directPeerIds }
                            if (relayChannel != null && (directPeerIds.isEmpty() || hasRemainingRelayPeers)) {
                                offeredChannelIds.add(relayChannel.channelId)
                                session.registerOfferedChannel(relayChannel)
                                val excludes = directPeerIds.toList().takeIf { it.isNotEmpty() }
                                val offerJson = ProtocolJson.encode(
                                    FileOfferMessage(
                                        transferId = wireTransferId,
                                        senderId = localDeviceId,
                                        ts = nowMs,
                                        totalBytes = totalBytes,
                                        chunkSize = chunkSize,
                                        totalChunks = totalChunks,
                                        baseNonce = baseNonceB64,
                                        encryptedMeta = encryptedMetaB64,
                                        excludeDeviceIds = excludes
                                    )
                                )
                                relayChannel.sendText(offerJson)
                                offeredPeerCount = (directPeerIds + relayPeerIds).size
                            }

                            val initialOfferTimeout = if (directPeerIds.isNotEmpty()) {
                                maxOf(ProtocolConstants.FILE_OFFER_LAN_TIMEOUT_MS, ProtocolConstants.P2P_OFFER_TIMEOUT_MS)
                            } else {
                                ProtocolConstants.FILE_OFFER_RELAY_TIMEOUT_MS
                            }
                            session.waitForOfferResponses(offeredPeerCount, initialOfferTimeout)

                            if (directPeerIds.isNotEmpty() && relayChannel != null) {
                                val responded = session.getRespondedPeerIds()
                                val missingDirectPeers = directPeerIds.filter { it !in responded && it in relayPeerIds }
                                if (missingDirectPeers.isNotEmpty()) {
                                    if (offeredChannelIds.add(relayChannel.channelId)) {
                                        session.registerOfferedChannel(relayChannel)
                                    }
                                    val excludes = responded.toList().takeIf { it.isNotEmpty() }
                                    val fallbackOfferJson = ProtocolJson.encode(
                                        FileOfferMessage(
                                            transferId = wireTransferId,
                                            senderId = localDeviceId,
                                            ts = nowMs,
                                            totalBytes = totalBytes,
                                            chunkSize = chunkSize,
                                            totalChunks = totalChunks,
                                            baseNonce = baseNonceB64,
                                            encryptedMeta = encryptedMetaB64,
                                            excludeDeviceIds = excludes
                                        )
                                    )
                                    relayChannel.sendText(fallbackOfferJson)
                                    val waitMs = if (session.acceptedReceiverCount > 0) 2_500L else ProtocolConstants.FILE_OFFER_RELAY_TIMEOUT_MS
                                    session.waitForAnyAccept(waitMs)
                                }
                            }
                        }

                        activeChannels = session.getActiveAcceptedChannels()
                        if (activeChannels.isEmpty()) {
                            val rejectReason = session.lastRejectReason
                            if (session.wasExplicitlyRejected) {
                                removeAndCloseResumableOutgoing(uiEventId, source)
                                val msg = if (rejectReason.isNullOrBlank()) "对端拒绝接收" else "对端拒绝接收: $rejectReason"
                                fileTransferStore.markFailed(uiEventId, "离线", msg, canResume = false)
                                return@withContext AttemptOutcome.Terminal("$msg（${source.fileName}）")
                            }
                            if (attempt < ProtocolConstants.FILE_AUTO_RESUME_MAX_RETRIES) {
                                return@withContext AttemptOutcome.Retry
                            }
                            fileTransferStore.markFailed(uiEventId, "离线", "对端未响应，可继续", canResume = true)
                            return@withContext AttemptOutcome.Terminal("对端未响应，发送失败（${source.fileName}）")
                        }

                        val hasLan = activeChannels.any { it.isLan }
                        val hasP2p = activeChannels.any { it.isP2p }
                        val hasRelay = activeChannels.any { it.isRelay }
                        finalTransportLabel = formatCombinedTransportLabel(hasLan, hasP2p, hasRelay)

                        val minInitialAck = session.getMinAckedChunk()
                        val startChunk = (minInitialAck + 1L).coerceIn(0L, totalChunks - 1L)
                        val resumedOffset = startChunk * chunkSize.toLong()

                        // Phase 2: Stream chunks from InputStream (pre-hashing skipped prefix for full SHA-256)
                        val digest = MessageDigest.getInstance("SHA-256")
                        val readBuf = ByteArray(chunkSize)
                        var totalSent = 0L
                        var lastUiMs = 0L
                        var lastSpeedMs = SystemClock.elapsedRealtime()
                        var lastSpeedBytes = resumedOffset
                        var currentSpeed = 0.0

                        fileTransferStore.openInputStream(source).use { input ->
                            if (startChunk > 0L) {
                                val initPct = ((resumedOffset * 100.0) / totalBytes).toInt().coerceIn(0, 100)
                                fileTransferStore.updateProgress(uiEventId, resumedOffset, 0.0, finalTransportLabel, "续传校验中 ($initPct%)...")
                                for (skipIdx in 0L until startChunk) {
                                    session.ensureActive()
                                    val n = readExactOrEof(input, readBuf, chunkSize)
                                    if (n != chunkSize) {
                                        throw TransferAbortedException(
                                            "源文件在续传校验过程中发生变化",
                                            remoteCancelled = false,
                                            remotePaused = false,
                                            allowAutoRetry = false
                                        )
                                    }
                                    digest.update(readBuf, 0, n)
                                    totalSent += n
                                }
                                AppLogger.info(
                                    "FileStream",
                                    "Resuming outgoing file ${source.fileName} from chunk $startChunk/$totalChunks ($resumedOffset/${totalBytes}B) via $finalTransportLabel"
                                )
                            }

                            val initSendPct = ((totalSent * 100.0) / totalBytes).toInt().coerceIn(0, 100)
                            fileTransferStore.updateProgress(
                                uiEventId,
                                totalSent,
                                0.0,
                                finalTransportLabel,
                                if (startChunk > 0L) "续传中 $initSendPct%" else "发送中 0%"
                            )
                            lastSpeedMs = SystemClock.elapsedRealtime()
                            lastSpeedBytes = totalSent

                            for (chunkIndex in startChunk until totalChunks) {
                                session.ensureActive()

                                while (chunkIndex - session.getMinAckedChunk() >= ProtocolConstants.FILE_STREAM_WINDOW_CHUNKS) {
                                    val progressed = session.waitForWindowSpace(chunkIndex, ProtocolConstants.FILE_STREAM_ACK_TIMEOUT_MS)
                                    if (!progressed) {
                                        if (session.activeReceiverCount == 0) {
                                            throw TransferAbortedException(
                                                session.abortReason ?: "连接中断",
                                                remoteCancelled = session.wasRemoteCancelled,
                                                remotePaused = session.wasRemotePaused,
                                                allowAutoRetry = !session.wasRemoteCancelled && !session.wasRemotePaused
                                            )
                                        }
                                        throw TransferAbortedException(
                                            "接收确认超时",
                                            remoteCancelled = false,
                                            remotePaused = false,
                                            allowAutoRetry = true
                                        )
                                    }
                                }

                                if (session.activeReceiverCount == 0) {
                                    throw TransferAbortedException(
                                        session.abortReason ?: "连接中断",
                                        remoteCancelled = session.wasRemoteCancelled,
                                        remotePaused = session.wasRemotePaused,
                                        allowAutoRetry = !session.wasRemoteCancelled && !session.wasRemotePaused
                                    )
                                }

                                val expectedLen = minOf(chunkSize.toLong(), totalBytes - totalSent).toInt()
                                val bytesRead = readExactOrEof(input, readBuf, expectedLen)
                                if (bytesRead != expectedLen) {
                                    throw TransferAbortedException(
                                        "源文件在发送过程中发生变化",
                                        remoteCancelled = false,
                                        remotePaused = false,
                                        allowAutoRetry = false
                                    )
                                }

                                digest.update(readBuf, 0, bytesRead)
                                val isFinal = chunkIndex == totalChunks - 1L
                                val cipherChunk = SyncCrypto.encryptFileChunk(
                                    keys = derived,
                                    baseNonce = baseNonce,
                                    transferId = wireTransferId,
                                    senderId = localDeviceId,
                                    chunkIndex = chunkIndex,
                                    isFinal = isFinal,
                                    plaintext = readBuf,
                                    offset = 0,
                                    length = bytesRead
                                )
                                val frame = FileStreamCodec.encodeChunkFrame(
                                    FileChunkHeader(wireTransferId, localDeviceId, chunkIndex, isFinal),
                                    cipherChunk
                                )

                                val channelsNow = session.getActiveAcceptedChannels()
                                if (channelsNow.isEmpty()) {
                                    throw TransferAbortedException(
                                        session.abortReason ?: "连接中断",
                                        remoteCancelled = session.wasRemoteCancelled,
                                        remotePaused = session.wasRemotePaused,
                                        allowAutoRetry = !session.wasRemoteCancelled && !session.wasRemotePaused
                                    )
                                }

                                for (ch in channelsNow) {
                                    session.ensureActive()
                                    val ok = ch.sendBinary(frame)
                                    session.ensureActive()
                                    if (!ok) {
                                        session.removeChannel(ch.channelId, "连接中断")
                                    }
                                }

                                if (session.activeReceiverCount == 0) {
                                    throw TransferAbortedException(
                                        session.abortReason ?: "连接中断",
                                        remoteCancelled = session.wasRemoteCancelled,
                                        remotePaused = session.wasRemotePaused,
                                        allowAutoRetry = !session.wasRemoteCancelled && !session.wasRemotePaused
                                    )
                                }

                                totalSent += bytesRead
                                val nowElapsed = SystemClock.elapsedRealtime()
                                if (nowElapsed - lastSpeedMs >= 400L) {
                                    val dtSec = (nowElapsed - lastSpeedMs) / 1000.0
                                    if (dtSec > 0.0) {
                                        currentSpeed = (totalSent - lastSpeedBytes) / dtSec
                                    }
                                    lastSpeedMs = nowElapsed
                                    lastSpeedBytes = totalSent
                                }

                                if (isFinal || nowElapsed - lastUiMs >= 120L) {
                                    lastUiMs = nowElapsed
                                    val pct = ((totalSent * 100.0) / totalBytes).toInt().coerceIn(0, 100)
                                    fileTransferStore.updateProgress(uiEventId, totalSent, currentSpeed, finalTransportLabel, "发送中 $pct%")
                                }
                            }
                        }

                        // Phase 3: Send encrypted final SHA-256 and await receiver commit ACK
                        val sha256Hex = SyncCrypto.toHexLower(digest.digest())
                        val finalMeta = FileStreamFinal(wireTransferId, totalBytes, totalChunks, sha256Hex)
                        val encryptedFinal = SyncCrypto.encryptFileFinal(derived, baseNonce, localDeviceId, finalMeta)
                        val doneJson = ProtocolJson.encode(
                            FileDoneMessage(
                                transferId = wireTransferId,
                                senderId = localDeviceId,
                                totalBytes = totalBytes,
                                totalChunks = totalChunks,
                                encryptedFinal = Base64.getEncoder().encodeToString(encryptedFinal)
                            )
                        )

                        fileTransferStore.updateProgress(uiEventId, totalBytes, currentSpeed, finalTransportLabel, "等待对端校验保存...")

                        for (ch in session.getActiveAcceptedChannels()) {
                            session.ensureActive()
                            if (!ch.sendText(doneJson)) {
                                session.removeChannel(ch.channelId, "连接中断")
                            }
                        }

                        val completed = session.waitForCompletion(ProtocolConstants.FILE_STREAM_ACK_TIMEOUT_MS)
                        if (!completed) {
                            if (session.activeReceiverCount == 0) {
                                throw TransferAbortedException(
                                    session.abortReason ?: "连接中断",
                                    remoteCancelled = session.wasRemoteCancelled,
                                    remotePaused = session.wasRemotePaused,
                                    allowAutoRetry = !session.wasRemoteCancelled && !session.wasRemotePaused
                                )
                            }
                            throw TransferAbortedException(
                                "等待对端校验确认超时",
                                remoteCancelled = false,
                                remotePaused = false,
                                allowAutoRetry = true
                            )
                        }

                        val doneStatus = if ((hasLan || hasP2p) && !hasRelay) "已直连送达" else "已送达"
                        AppLogger.info(
                            "FileStream",
                            "Sent file ok: id=$wireTransferId, name=${source.fileName}, bytes=$totalBytes, startChunk=$startChunk, transport=$finalTransportLabel"
                        )
                        removeAndCloseResumableOutgoing(uiEventId, source)
                        fileTransferStore.markCompleted(uiEventId, source.fileName, source.localUri, finalTransportLabel, doneStatus)
                        AttemptOutcome.Success
                    }

                    when (outcome) {
                        AttemptOutcome.Success -> return null
                        AttemptOutcome.Retry -> shouldAutoRetry = true
                        is AttemptOutcome.Terminal -> terminalError = outcome.error
                    }
                } catch (ce: CancellationException) {
                    sentCancelToRemote = true
                    if (session.locallyPaused) {
                        AppLogger.info("FileStream", "Send paused locally: id=$wireTransferId, name=${source.fileName}")
                        broadcastCancel(activeChannels, wireTransferId, localDeviceId, normalizedTargetId, "发送方已暂停", pause = true)
                        val cur = fileTransferStore.getByEventId(uiEventId)
                        val pct = if (totalBytes > 0L) (((cur?.transferredBytes ?: 0L) * 100.0) / totalBytes).toInt().coerceIn(0, 100) else 0
                        fileTransferStore.markPaused(
                            uiEventId,
                            "已暂停 ($pct%)",
                            if (finalTransportLabel == "离线") "已暂停" else finalTransportLabel,
                            canResume = true
                        )
                        return null
                    }
                    AppLogger.info("FileStream", "Send cancelled locally: id=$wireTransferId, name=${source.fileName}")
                    removeAndCloseResumableOutgoing(uiEventId, source)
                    broadcastCancel(activeChannels, wireTransferId, localDeviceId, normalizedTargetId, "发送方已取消", pause = false)
                    fileTransferStore.markCancelled(uiEventId, "已取消", if (finalTransportLabel == "离线") "取消" else finalTransportLabel)
                    if (session.locallyCancelled) return null
                    throw ce
                } catch (ex: TransferAbortedException) {
                    AppLogger.warn(
                        "FileStream",
                        "Send aborted: id=$wireTransferId, name=${source.fileName}, remoteCancelled=${ex.remoteCancelled}, remotePaused=${ex.remotePaused}, reason=${ex.message}"
                    )
                    if (ex.remotePaused) {
                        val cur = fileTransferStore.getByEventId(uiEventId)
                        val pct = if (totalBytes > 0L) (((cur?.transferredBytes ?: 0L) * 100.0) / totalBytes).toInt().coerceIn(0, 100) else 0
                        fileTransferStore.markPaused(uiEventId, "${ex.message ?: "对端已暂停"} ($pct%)", finalTransportLabel, canResume = true)
                        return null
                    }
                    if (ex.remoteCancelled) {
                        removeAndCloseResumableOutgoing(uiEventId, source)
                        fileTransferStore.markCancelled(uiEventId, ex.message ?: "对端已取消", finalTransportLabel)
                        return null
                    }
                    if (ex.allowAutoRetry && attempt < ProtocolConstants.FILE_AUTO_RESUME_MAX_RETRIES) {
                        shouldAutoRetry = true
                    } else {
                        if (!sentCancelToRemote) {
                            broadcastCancel(activeChannels, wireTransferId, localDeviceId, normalizedTargetId, ex.message ?: "发送中断", pause = true)
                        }
                        if (!ex.allowAutoRetry) {
                            removeAndCloseResumableOutgoing(uiEventId, source)
                        }
                        fileTransferStore.markFailed(
                            uiEventId,
                            finalTransportLabel,
                            "${ex.message ?: "发送中断"}，可继续",
                            canResume = ex.allowAutoRetry
                        )
                        terminalError = "${source.fileName}：${ex.message}"
                    }
                } catch (t: Throwable) {
                    AppLogger.error("FileStream", "Send failed: id=$wireTransferId, name=${source.fileName}", t)
                    if (!sentCancelToRemote) {
                        broadcastCancel(activeChannels, wireTransferId, localDeviceId, normalizedTargetId, t.message ?: "发送失败", pause = true)
                    }
                    fileTransferStore.markFailed(uiEventId, finalTransportLabel, "发送失败: ${t.message}", canResume = true)
                    terminalError = "发送失败（${source.fileName}）：${t.message}"
                } finally {
                    outgoing.remove(wireTransferId)
                    uiToActiveWire.remove(uiEventId, wireTransferId)
                    transferJob.cancel()
                }

                if (shouldAutoRetry) {
                    val currentBytes = fileTransferStore.getByEventId(uiEventId)?.transferredBytes ?: 0L
                    fileTransferStore.updateProgress(uiEventId, currentBytes, 0.0, "自动续传", "连接中断，正在自动续传...")
                    delay(if (attempt == 0) 1_500L else 3_000L)
                    continue
                }

                return terminalError
            }

            return null
        } finally {
            outgoingUiInFlight.remove(uiEventId)
        }
    }

    fun pauseTransfer(transferId: String) {
        if (transferId.isBlank()) return
        val activeWireId = uiToActiveWire[transferId] ?: transferId
        outgoing[activeWireId]?.pauseLocally()
        incoming[activeWireId]?.pauseLocally("接收方已暂停")
    }

    fun cancelTransfer(transferId: String) {
        if (transferId.isBlank()) return
        val activeWireId = uiToActiveWire[transferId] ?: transferId

        var cancelledActive = false
        outgoing[activeWireId]?.let {
            it.cancelLocally()
            cancelledActive = true
        }
        incoming[activeWireId]?.let {
            it.cancelLocally("接收方已取消")
            cancelledActive = true
        }
        if (cancelledActive) return

        // Cancel a paused/interrupted resumable transfer and clean up its partial file.
        val (localDeviceId, _) = getLocalDeviceInfo()
        resumableOutgoing.remove(transferId)?.let { outRec ->
            outRec.source.closeQuietly()
            fileTransferStore.markCancelled(transferId, "已取消")
            notifyPeerCancelPaused(outRec.lastWireTransferId, localDeviceId, outRec.targetDeviceId, "发送方已取消")
            return
        }

        resumableIncoming.remove(transferId)?.let { inRec ->
            resumeKeyToIncomingUiId.remove(inRec.resumeKey)
            fileTransferStore.deleteResumeArtifacts(inRec.resumeKey)
            fileTransferStore.markCancelled(transferId, "已取消")
            notifier.cancelProgress(transferId)
            notifyPeerCancelPaused(inRec.lastWireTransferId, inRec.senderId, inRec.senderId, "接收方已取消")
            return
        }

        // Cold-start fallback for paused item reloaded from disk
        val persisted = fileTransferStore.getByEventId(transferId)
        if (persisted != null && (persisted.isPaused || persisted.canResume)) {
            if (!persisted.resumeKey.isNullOrBlank()) {
                resumeKeyToIncomingUiId.remove(persisted.resumeKey)
                fileTransferStore.deleteResumeArtifacts(persisted.resumeKey)
            }
            fileTransferStore.markCancelled(transferId, "已取消")
            notifier.cancelProgress(transferId)
            if (persisted.isIncoming && !persisted.senderDeviceId.isNullOrBlank()) {
                notifyPeerCancelPaused(transferId, persisted.senderDeviceId, persisted.senderDeviceId, "接收方已取消")
            } else if (!persisted.isIncoming) {
                notifyPeerCancelPaused(transferId, localDeviceId, persisted.targetDeviceId, "发送方已取消")
            }
        }
    }

    fun deletePartialForRecord(resumeKey: String?, uiEventId: String? = null) {
        if (!uiEventId.isNullOrBlank()) {
            resumableOutgoing.remove(uiEventId)?.source?.closeQuietly()
            resumableIncoming.remove(uiEventId)
        }
        if (!resumeKey.isNullOrBlank()) {
            resumeKeyToIncomingUiId.remove(resumeKey)
            fileTransferStore.deleteResumeArtifacts(resumeKey)
        }
    }

    fun cancelAllAndCleanup() {
        for (s in outgoing.values) s.pauseLocally()
        for (s in incoming.values) s.abortFromDisconnect("连接已重置")
        for (rec in resumableOutgoing.values) rec.source.closeQuietly()
        resumableOutgoing.clear()
        resumableIncoming.clear()
    }

    private fun removeAndCloseResumableOutgoing(uiEventId: String, fallbackSource: LocalFileSource? = null) {
        val removed = resumableOutgoing.remove(uiEventId)
        removed?.source?.closeQuietly()
        if (removed == null || removed.source !== fallbackSource) {
            fallbackSource?.closeQuietly()
        }
    }

    private fun notifyPeerCancelPaused(wireTransferId: String, senderId: String, targetDeviceId: String?, reason: String) {
        val cancelJson = ProtocolJson.encode(
            FileCancelMessage(
                transferId = wireTransferId,
                senderId = senderId,
                actorId = getLocalDeviceInfo().first,
                targetDeviceId = targetDeviceId,
                reason = reason,
                pause = false
            )
        )
        for (ch in getLanChannels()) {
            if (targetDeviceId == null || targetDeviceId in ch.peerIds) {
                runCatching { ch.sendText(cancelJson) }
            }
        }
        val relay = getRelayChannel()
        if (relay != null && (targetDeviceId == null || targetDeviceId in relay.peerIds)) {
            runCatching { relay.sendText(cancelJson) }
        }
    }

    fun handleIncomingOffer(offer: FileOfferMessage, replyChannel: StreamTransportChannel) {
        val derived = getKeys() ?: return
        val (localDeviceId, _) = getLocalDeviceInfo()
        if (offer.senderId == localDeviceId) return
        if (!offer.targetDeviceIds.isNullOrEmpty() && localDeviceId !in offer.targetDeviceIds) return
        if (!dedup.tryMarkSeen(offer.transferId)) return

        val baseNonce: ByteArray
        val meta: FileStreamMeta
        try {
            FileStreamCodec.validateOffer(offer)
            baseNonce = SyncCrypto.decodeStreamBaseNonce(offer.baseNonce)
            meta = SyncCrypto.decryptFileMeta(derived, offer)
        } catch (t: Throwable) {
            sendRejectAck(replyChannel, offer, localDeviceId, "元数据校验失败: ${t.message}")
            return
        }

        val resumeKey = meta.fileFingerprint?.takeIf { it.isNotBlank() }?.let { fp ->
            FileStreamCodec.computeResumeKey(offer.senderId, meta.fileName, offer.totalBytes, offer.chunkSize, fp)
        }

        val sessionJob = Job(scope.coroutineContext[Job])
        scope.launch(Dispatchers.IO + sessionJob) {
            // If a previous incoming session for the same resumeKey is still winding down on a stale channel, suspend it first so RandomAccessFile releases cleanly.
            if (resumeKey != null) {
                activeIncomingByResumeKey[resumeKey]?.let { prev ->
                    prev.suspendForTakeover()
                    withTimeoutOrNull(2_000L) { prev.closedDeferred.await() }
                }
            }

            val sink = try {
                fileTransferStore.openResumableIncomingSink(offer.transferId, resumeKey, meta)
            } catch (t: Throwable) {
                dedup.remove(offer.transferId)
                sendRejectAck(replyChannel, offer, localDeviceId, "无法创建本地临时文件: ${t.message}")
                return@launch
            }

            val resumeChunks = sink.resumeChunks
            val resumedBytes = sink.initialBytes
            val initPct = if (offer.totalBytes > 0L) ((resumedBytes * 100.0) / offer.totalBytes).toInt().coerceIn(0, 100) else 0

            val candidateUiId = resumeKey?.let { resumeKeyToIncomingUiId[it] } ?: sink.existingUiEventId
            val existingItem = candidateUiId?.let { fileTransferStore.getByEventId(it) }
            val uiEventId = existingItem?.eventId ?: candidateUiId ?: offer.transferId

            val session = IncomingSession(
                offer = offer,
                meta = meta,
                baseNonce = baseNonce,
                resumeKey = resumeKey,
                uiEventId = uiEventId,
                sink = sink,
                replyChannel = replyChannel,
                job = sessionJob
            )

            if (incoming.putIfAbsent(offer.transferId, session) != null) {
                if (resumeChunks > 0L && resumeKey != null) {
                    sink.suspendForResume(resumeChunks, uiEventId)
                } else {
                    sink.abortAndDelete()
                }
                session.closedDeferred.complete(Unit)
                sessionJob.cancel()
                return@launch
            }

            uiToActiveWire[uiEventId] = offer.transferId
            if (resumeKey != null) {
                resumeKeyToIncomingUiId[resumeKey] = uiEventId
                activeIncomingByResumeKey[resumeKey] = session
            }

            val initStatus = if (resumeChunks > 0L) "续传接收中 $initPct%" else "接收中 0%"
            if (existingItem != null) {
                fileTransferStore.markResuming(
                    eventId = uiEventId,
                    transportLabel = replyChannel.transportLabel,
                    statusLabel = initStatus,
                    transferredBytes = resumedBytes,
                    resumeKey = resumeKey,
                    senderDeviceId = offer.senderId
                )
            } else {
                fileTransferStore.add(
                    FileTransferItem(
                        eventId = uiEventId,
                        timeMillis = System.currentTimeMillis(),
                        isIncoming = true,
                        fileName = meta.fileName,
                        mime = meta.mime,
                        senderName = meta.senderName,
                        localUri = "",
                        byteSize = meta.totalBytes,
                        transportLabel = replyChannel.transportLabel,
                        statusLabel = initStatus,
                        isError = false,
                        isInProgress = true,
                        transferredBytes = resumedBytes,
                        progressPercent = initPct,
                        resumeKey = resumeKey,
                        senderDeviceId = offer.senderId
                    )
                )
            }

            val acceptJson = ProtocolJson.encode(
                FileAckMessage(
                    transferId = offer.transferId,
                    senderId = offer.senderId,
                    receiverId = localDeviceId,
                    ackedChunk = resumeChunks - 1L,
                    accepted = true,
                    completed = false
                )
            )
            if (!replyChannel.sendText(acceptJson)) {
                incoming.remove(offer.transferId)
                uiToActiveWire.remove(uiEventId, offer.transferId)
                if (resumeKey != null) activeIncomingByResumeKey.remove(resumeKey, session)
                dedup.remove(offer.transferId)
                if (resumeChunks > 0L && resumeKey != null) {
                    sink.suspendForResume(resumeChunks, uiEventId)
                    resumableIncoming[uiEventId] = ResumableIncomingRecord(
                        uiEventId, offer.senderId, resumeKey, offer.transferId,
                        resumeChunks, offer.totalChunks, offer.totalBytes
                    )
                    fileTransferStore.markFailed(uiEventId, replyChannel.transportLabel, "连接中断 ($initPct%)，可继续", canResume = true)
                } else {
                    sink.abortAndDelete()
                    fileTransferStore.markFailed(uiEventId, replyChannel.transportLabel, "连接中断")
                }
                session.closedDeferred.complete(Unit)
                sessionJob.cancel()
                return@launch
            }

            notifier.showReceivingProgress(
                transferId = uiEventId,
                fileName = meta.fileName,
                senderName = meta.senderName,
                transferredBytes = resumedBytes,
                totalBytes = meta.totalBytes,
                speedBytesPerSec = 0.0
            )
            if (existingItem == null) {
                onUserNotice("开始接收来自 ${meta.senderName} 的文件：${meta.fileName}")
            }

            runIncomingReceiveLoop(derived, localDeviceId, session)
        }
    }

    fun handleIncomingChunk(frame: DecodedFileChunkFrame) {
        val session = incoming[frame.header.transferId] ?: return
        if (frame.header.senderId != session.offer.senderId) return
        if (session.events.trySend(IncomingEvent.Chunk(frame)).isFailure) {
            session.failInternal("接收窗口溢出，已中断")
        }
    }

    fun handleIncomingDone(done: FileDoneMessage) {
        val session = incoming[done.transferId] ?: return
        if (done.senderId != session.offer.senderId) return
        if (session.events.trySend(IncomingEvent.Done(done)).isFailure) {
            session.failInternal("接收队列已满，已中断")
        }
    }

    fun handleIncomingAck(ack: FileAckMessage, channelId: String) {
        val (localDeviceId, _) = getLocalDeviceInfo()
        if (ack.senderId != localDeviceId) return

        if (ack.resumeRequest) {
            val matchedInMemory = resumableOutgoing.values.firstOrNull { r ->
                r.lastWireTransferId == ack.transferId ||
                    r.uiEventId == ack.transferId ||
                    (!ack.reason.isNullOrBlank() && r.resumeKey == ack.reason)
            }
            val itemToResume = matchedInMemory?.let { fileTransferStore.getByEventId(it.uiEventId) }
                ?: fileTransferStore.items.value.firstOrNull { item ->
                    !item.isIncoming && item.canResume && (
                        item.eventId == ack.transferId ||
                            (!ack.reason.isNullOrBlank() && item.resumeKey == ack.reason)
                        )
                }
            if (itemToResume != null) {
                AppLogger.info("FileStream", "Received resume request from ${ack.receiverId} for ${itemToResume.fileName}; resuming transfer.")
                scope.launch(Dispatchers.IO) {
                    resumeTransfer(itemToResume)
                }
            }
            return
        }

        outgoing[ack.transferId]?.onAckReceived(ack, channelId)
    }

    fun handleIncomingCancel(cancel: FileCancelMessage) {
        val outSession = outgoing[cancel.transferId]
        if (outSession != null) {
            outSession.onRemoteCancel(cancel.actorId, cancel.reason ?: if (cancel.pause) "对端已暂停" else "对端已取消", cancel.pause)
        } else if (!cancel.pause) {
            val pausedOut = resumableOutgoing.values.firstOrNull { r ->
                r.lastWireTransferId == cancel.transferId || r.uiEventId == cancel.transferId
            }
            if (pausedOut != null && resumableOutgoing.remove(pausedOut.uiEventId) != null) {
                pausedOut.source.closeQuietly()
                fileTransferStore.markCancelled(pausedOut.uiEventId, cancel.reason ?: "对端已取消")
            }
        }

        val inSession = incoming[cancel.transferId]
        if (inSession != null) {
            if (cancel.actorId == inSession.offer.senderId) {
                inSession.cancelFromRemote(cancel.reason ?: if (cancel.pause) "发送方已暂停" else "发送方已取消", cancel.pause)
            }
        } else if (!cancel.pause) {
            val pausedIn = resumableIncoming.values.firstOrNull { r ->
                (r.lastWireTransferId == cancel.transferId || r.uiEventId == cancel.transferId) &&
                    r.senderId == cancel.actorId
            }
            if (pausedIn != null && resumableIncoming.remove(pausedIn.uiEventId) != null) {
                resumeKeyToIncomingUiId.remove(pausedIn.resumeKey)
                fileTransferStore.deleteResumeArtifacts(pausedIn.resumeKey)
                fileTransferStore.markCancelled(pausedIn.uiEventId, cancel.reason ?: "发送方已取消")
                notifier.cancelProgress(pausedIn.uiEventId)
            }
        }
    }

    fun onChannelDisconnected(channelId: String) {
        for (outSession in outgoing.values) {
            outSession.removeChannel(channelId, "连接中断")
        }
        for (inSession in incoming.values) {
            if (inSession.replyChannel.channelId == channelId) {
                inSession.abortFromDisconnect("连接中断")
            }
        }
    }

    fun onRelayPeersUpdated(peers: List<PeerInfo>) {
        val onlineIds = peers.map { it.deviceId }.toSet()
        for (outSession in outgoing.values) {
            outSession.pruneRelayReceiversNotIn(onlineIds)
        }
        for (inSession in incoming.values) {
            if (inSession.replyChannel.isRelay && inSession.offer.senderId !in onlineIds) {
                inSession.abortFromDisconnect("发送方已离线")
            }
        }
    }

    private suspend fun tryResolveP2pChannel(
        peerId: String,
        totalBytes: Long,
        uiEventId: String,
        showProbingStatus: Boolean
    ): StreamTransportChannel? {
        getCachedP2pChannel?.invoke(peerId)?.let { return it }
        val acquirer = tryAcquireP2pChannel ?: return null
        if (canAttemptP2p?.invoke(peerId, totalBytes) != true) return null

        if (showProbingStatus) {
            val currentBytes = fileTransferStore.getByEventId(uiEventId)?.transferredBytes ?: 0L
            fileTransferStore.updateProgress(uiEventId, currentBytes, 0.0, "P2P 探测", "正在尝试 P2P 直连...")
        }
        return try {
            acquirer(peerId, totalBytes)
        } catch (ce: CancellationException) {
            throw ce
        } catch (t: Throwable) {
            AppLogger.warn("FileStream", "P2P acquire failed for $peerId, falling back to Relay: ${t.message}")
            null
        }
    }

    private suspend fun acquireP2pChannelsForPeers(
        candidatePeerIds: List<String>,
        totalBytes: Long,
        uiEventId: String,
        showProbingStatus: Boolean
    ): List<Pair<String, StreamTransportChannel>> {
        val resolved = ArrayList<Pair<String, StreamTransportChannel>>()
        val toPunch = ArrayList<String>()

        for (peerId in candidatePeerIds) {
            val cached = getCachedP2pChannel?.invoke(peerId)
            if (cached != null) {
                resolved.add(peerId to cached)
            } else if (tryAcquireP2pChannel != null && canAttemptP2p?.invoke(peerId, totalBytes) == true) {
                toPunch.add(peerId)
            }
        }

        val acquirer = tryAcquireP2pChannel
        if (toPunch.isEmpty() || acquirer == null) return resolved

        if (showProbingStatus && resolved.isEmpty()) {
            val currentBytes = fileTransferStore.getByEventId(uiEventId)?.transferredBytes ?: 0L
            fileTransferStore.updateProgress(uiEventId, currentBytes, 0.0, "P2P 探测", "正在尝试 P2P 直连...")
        }

        val jobs = toPunch.map { peerId ->
            scope.async(Dispatchers.IO) {
                try {
                    peerId to acquirer(peerId, totalBytes)
                } catch (ce: CancellationException) {
                    throw ce
                } catch (t: Throwable) {
                    AppLogger.warn("FileStream", "P2P acquire failed for $peerId: ${t.message}")
                    peerId to null
                }
            }
        }
        for ((peerId, ch) in jobs.awaitAll()) {
            if (ch != null) resolved.add(peerId to ch)
        }
        return resolved
    }

    companion object {
        internal fun formatCombinedTransportLabel(hasLan: Boolean, hasP2p: Boolean, hasRelay: Boolean): String {
            val activeCount = (if (hasLan) 1 else 0) + (if (hasP2p) 1 else 0) + (if (hasRelay) 1 else 0)
            if (activeCount == 0) return "离线"
            if (activeCount == 1) {
                return when {
                    hasLan -> "局域网"
                    hasP2p -> "P2P 直连"
                    else -> "中转"
                }
            }
            val parts = ArrayList<String>(3)
            if (hasLan) parts.add("局域网")
            if (hasP2p) parts.add("P2P")
            if (hasRelay) parts.add("中转")
            return parts.joinToString("+")
        }
    }

    private suspend fun runIncomingReceiveLoop(
        derived: DerivedKeys,
        localDeviceId: String,
        session: IncomingSession
    ) {
        val digest = MessageDigest.getInstance("SHA-256")
        var expectedChunk = session.sink.resumeChunks
        var bytesWritten = session.sink.initialBytes
        var committed = false
        var preservePartial = false
        var lastUiMs = 0L
        var lastNotifMs = 0L
        var lastSpeedMs = SystemClock.elapsedRealtime()
        var lastSpeedBytes = bytesWritten
        var currentSpeed = 0.0

        try {
            if (bytesWritten > 0L) {
                session.sink.preHashPrefix(digest)
                AppLogger.info(
                    "FileStream",
                    "Resuming incoming file ${session.meta.fileName} from chunk $expectedChunk/${session.offer.totalChunks} ($bytesWritten/${session.offer.totalBytes}B)"
                )
            }

            while (true) {
                val ev = withTimeoutOrNull(ProtocolConstants.FILE_STREAM_RECEIVE_IDLE_TIMEOUT_MS) {
                    session.events.receive()
                } ?: throw TransferAbortedException("传输超时", remoteCancelled = false, remotePaused = false)

                when (ev) {
                    is IncomingEvent.Cancel -> {
                        when {
                            ev.forTakeover -> {
                                preservePartial = expectedChunk > 0L && session.resumeKey != null
                                if (preservePartial) {
                                    session.sink.suspendForResume(expectedChunk, session.uiEventId)
                                }
                                return
                            }
                            ev.localPause -> throw CancellationException(ev.reason)
                            ev.fromRemote -> throw TransferAbortedException(
                                ev.reason,
                                remoteCancelled = !ev.isPause,
                                remotePaused = ev.isPause
                            )
                            ev.localUserCancel -> throw CancellationException(ev.reason)
                            else -> throw TransferAbortedException(ev.reason, remoteCancelled = false, remotePaused = false)
                        }
                    }

                    is IncomingEvent.Chunk -> {
                        val h = ev.frame.header
                        // Multi-receiver broadcast with mixed resume offsets: skip already-persisted prefix chunks while advancing ACK window.
                        if (h.chunkIndex < expectedChunk) {
                            if ((h.chunkIndex + 1L) % ProtocolConstants.FILE_STREAM_ACK_STRIDE == 0L) {
                                val skipAckJson = ProtocolJson.encode(
                                    FileAckMessage(
                                        transferId = session.offer.transferId,
                                        senderId = session.offer.senderId,
                                        receiverId = localDeviceId,
                                        ackedChunk = expectedChunk - 1L,
                                        accepted = true,
                                        completed = false
                                    )
                                )
                                session.replyChannel.sendText(skipAckJson)
                            }
                            continue
                        }

                        if (h.chunkIndex != expectedChunk) {
                            throw IOException("分片序号异常（期望 $expectedChunk，收到 ${h.chunkIndex}）")
                        }
                        val expectFinal = h.chunkIndex == session.offer.totalChunks - 1L
                        if (h.isFinal != expectFinal) {
                            throw IOException("分片终止标记不匹配")
                        }

                        val plaintext = SyncCrypto.decryptFileChunk(
                            keys = derived,
                            baseNonce = session.baseNonce,
                            transferId = session.offer.transferId,
                            senderId = session.offer.senderId,
                            chunkIndex = h.chunkIndex,
                            isFinal = h.isFinal,
                            ciphertextAndTag = ev.frame.ciphertextAndTag
                        )

                        if (bytesWritten + plaintext.size > session.offer.totalBytes) {
                            throw IOException("接收字节数超过声明文件大小")
                        }

                        digest.update(plaintext)
                        session.sink.writeChunk(plaintext)
                        bytesWritten += plaintext.size
                        expectedChunk++

                        val nowElapsed = SystemClock.elapsedRealtime()
                        if (nowElapsed - lastSpeedMs >= 400L) {
                            val dtSec = (nowElapsed - lastSpeedMs) / 1000.0
                            if (dtSec > 0.0) {
                                currentSpeed = (bytesWritten - lastSpeedBytes) / dtSec
                            }
                            lastSpeedMs = nowElapsed
                            lastSpeedBytes = bytesWritten
                        }

                        if (h.isFinal || nowElapsed - lastUiMs >= 120L) {
                            lastUiMs = nowElapsed
                            val pct = ((bytesWritten * 100.0) / session.offer.totalBytes).toInt().coerceIn(0, 100)
                            fileTransferStore.updateProgress(
                                session.uiEventId,
                                bytesWritten,
                                currentSpeed,
                                session.replyChannel.transportLabel,
                                "接收中 $pct%"
                            )
                        }

                        if (h.isFinal || nowElapsed - lastNotifMs >= 450L) {
                            lastNotifMs = nowElapsed
                            notifier.showReceivingProgress(
                                transferId = session.uiEventId,
                                fileName = session.meta.fileName,
                                senderName = session.meta.senderName,
                                transferredBytes = bytesWritten,
                                totalBytes = session.offer.totalBytes,
                                speedBytesPerSec = currentSpeed
                            )
                        }

                        if ((h.chunkIndex + 1L) % ProtocolConstants.FILE_STREAM_ACK_STRIDE == 0L || h.isFinal) {
                            if (!h.isFinal && session.resumeKey != null) {
                                session.sink.flushAndSaveProgress(expectedChunk, session.uiEventId)
                            }
                            val ackJson = ProtocolJson.encode(
                                FileAckMessage(
                                    transferId = session.offer.transferId,
                                    senderId = session.offer.senderId,
                                    receiverId = localDeviceId,
                                    ackedChunk = h.chunkIndex,
                                    accepted = true,
                                    completed = false
                                )
                            )
                            if (!session.replyChannel.sendText(ackJson)) {
                                throw TransferAbortedException("连接中断", remoteCancelled = false, remotePaused = false)
                            }
                        }
                    }

                    is IncomingEvent.Done -> {
                        if (expectedChunk != session.offer.totalChunks || bytesWritten != session.offer.totalBytes) {
                            throw IOException("文件分片不完整，已丢弃")
                        }
                        val finalMeta = SyncCrypto.decryptFileFinal(derived, session.baseNonce, ev.done)
                        val actualSha = SyncCrypto.toHexLower(digest.digest())
                        if (!actualSha.equals(finalMeta.sha256, ignoreCase = true)) {
                            throw GeneralSecurityException("文件 SHA-256 校验失败")
                        }

                        val (actualName, actualUri) = session.sink.commit()
                        committed = true
                        if (session.resumeKey != null) resumeKeyToIncomingUiId.remove(session.resumeKey)
                        resumableIncoming.remove(session.uiEventId)

                        val completeAckJson = ProtocolJson.encode(
                            FileAckMessage(
                                transferId = session.offer.transferId,
                                senderId = session.offer.senderId,
                                receiverId = localDeviceId,
                                ackedChunk = session.offer.totalChunks - 1L,
                                accepted = true,
                                completed = true
                            )
                        )
                        session.replyChannel.sendText(completeAckJson)

                        fileTransferStore.markCompleted(
                            session.uiEventId,
                            actualName,
                            actualUri,
                            session.replyChannel.transportLabel,
                            "已存至 Download/ClipSync"
                        )
                        notifier.showFileReceived(
                            transferId = session.uiEventId,
                            fileName = actualName,
                            senderName = session.meta.senderName,
                            totalBytes = session.offer.totalBytes,
                            mime = session.meta.mime,
                            localUri = actualUri
                        )
                        onUserNotice("已收到文件：$actualName (${FileTransferStore.formatSize(session.offer.totalBytes)})")
                        AppLogger.info(
                            "FileStream",
                            "Received file ok: id=${session.offer.transferId}, name=$actualName, bytes=${session.offer.totalBytes}, resumedFrom=${session.sink.resumeChunks}, transport=${session.replyChannel.transportLabel}"
                        )
                        break
                    }
                }
            }
        } catch (ce: CancellationException) {
            if (session.forTakeover) {
                preservePartial = expectedChunk > 0L && session.resumeKey != null
                if (preservePartial) {
                    session.sink.suspendForResume(expectedChunk, session.uiEventId)
                }
                return
            }

            if (session.locallyPaused) {
                preservePartial = session.resumeKey != null && expectedChunk > 0L
                session.sink.suspendForResume(expectedChunk, session.uiEventId)
                val cancelJson = ProtocolJson.encode(
                    FileCancelMessage(
                        transferId = session.offer.transferId,
                        senderId = session.offer.senderId,
                        actorId = localDeviceId,
                        targetDeviceId = session.offer.senderId,
                        reason = "接收方已暂停",
                        pause = true
                    )
                )
                session.replyChannel.sendText(cancelJson)
                val pct = if (session.offer.totalBytes > 0L) ((bytesWritten * 100.0) / session.offer.totalBytes).toInt().coerceIn(0, 100) else 0
                if (session.resumeKey != null) {
                    resumableIncoming[session.uiEventId] = ResumableIncomingRecord(
                        session.uiEventId, session.offer.senderId, session.resumeKey, session.offer.transferId,
                        expectedChunk, session.offer.totalChunks, session.offer.totalBytes
                    )
                }
                fileTransferStore.markPaused(
                    session.uiEventId,
                    "已暂停 ($pct%)",
                    session.replyChannel.transportLabel,
                    canResume = session.resumeKey != null,
                    transferredBytes = bytesWritten
                )
                notifier.cancelProgress(session.uiEventId)
                AppLogger.info("FileStream", "Receive paused locally: id=${session.offer.transferId}, name=${session.meta.fileName}, chunks=$expectedChunk/${session.offer.totalChunks}")
                return
            }

            AppLogger.info("FileStream", "Receive cancelled locally: id=${session.offer.transferId}, name=${session.meta.fileName}")
            if (!committed) session.sink.abortAndDelete()
            if (session.resumeKey != null) resumeKeyToIncomingUiId.remove(session.resumeKey)
            resumableIncoming.remove(session.uiEventId)
            val cancelJson = ProtocolJson.encode(
                FileCancelMessage(
                    transferId = session.offer.transferId,
                    senderId = session.offer.senderId,
                    actorId = localDeviceId,
                    targetDeviceId = session.offer.senderId,
                    reason = session.localCancelReason ?: "接收方已取消",
                    pause = false
                )
            )
            session.replyChannel.sendText(cancelJson)
            fileTransferStore.markCancelled(session.uiEventId, "已取消")
            notifier.cancelProgress(session.uiEventId)
        } catch (ex: TransferAbortedException) {
            AppLogger.warn(
                "FileStream",
                "Receive aborted: id=${session.offer.transferId}, name=${session.meta.fileName}, remoteCancelled=${ex.remoteCancelled}, remotePaused=${ex.remotePaused}, reason=${ex.message}"
            )
            val keepPart = !ex.remoteCancelled && session.resumeKey != null && expectedChunk > 0L
            preservePartial = keepPart
            if (!committed) {
                if (keepPart) session.sink.suspendForResume(expectedChunk, session.uiEventId)
                else session.sink.abortAndDelete()
            }
            if (!committed && bytesWritten == 0L && !ex.remoteCancelled && !ex.remotePaused) {
                dedup.remove(session.offer.transferId)
            }
            val pct = if (session.offer.totalBytes > 0L) ((bytesWritten * 100.0) / session.offer.totalBytes).toInt().coerceIn(0, 100) else 0
            when {
                ex.remotePaused -> {
                    if (session.resumeKey != null) {
                        resumableIncoming[session.uiEventId] = ResumableIncomingRecord(
                            session.uiEventId, session.offer.senderId, session.resumeKey, session.offer.transferId,
                            expectedChunk, session.offer.totalChunks, session.offer.totalBytes
                        )
                    }
                    fileTransferStore.markPaused(
                        session.uiEventId,
                        "${ex.message ?: "发送方已暂停"} ($pct%)",
                        session.replyChannel.transportLabel,
                        canResume = session.resumeKey != null,
                        transferredBytes = bytesWritten
                    )
                    notifier.cancelProgress(session.uiEventId)
                }

                ex.remoteCancelled -> {
                    if (session.resumeKey != null) resumeKeyToIncomingUiId.remove(session.resumeKey)
                    resumableIncoming.remove(session.uiEventId)
                    fileTransferStore.markCancelled(session.uiEventId, ex.message ?: "发送方已取消")
                    notifier.showTransferEnded(session.uiEventId, session.meta.fileName, isError = false, reason = ex.message ?: "发送方已取消")
                }

                keepPart -> {
                    val key = session.resumeKey!!
                    resumableIncoming[session.uiEventId] = ResumableIncomingRecord(
                        session.uiEventId, session.offer.senderId, key, session.offer.transferId,
                        expectedChunk, session.offer.totalChunks, session.offer.totalBytes
                    )
                    fileTransferStore.markFailed(
                        session.uiEventId,
                        session.replyChannel.transportLabel,
                        "${ex.message ?: "连接中断"} ($pct%)，可继续",
                        canResume = true
                    )
                    notifier.cancelProgress(session.uiEventId)
                }

                else -> {
                    if (session.resumeKey != null) resumeKeyToIncomingUiId.remove(session.resumeKey)
                    resumableIncoming.remove(session.uiEventId)
                    fileTransferStore.markFailed(session.uiEventId, session.replyChannel.transportLabel, ex.message ?: "接收中断")
                    notifier.showTransferEnded(session.uiEventId, session.meta.fileName, isError = true, reason = ex.message ?: "接收中断")
                }
            }
        } catch (t: Throwable) {
            AppLogger.error("FileStream", "Receive failed: id=${session.offer.transferId}, name=${session.meta.fileName}", t)
            if (!committed) session.sink.abortAndDelete()
            if (session.resumeKey != null) resumeKeyToIncomingUiId.remove(session.resumeKey)
            resumableIncoming.remove(session.uiEventId)
            val cancelJson = ProtocolJson.encode(
                FileCancelMessage(
                    transferId = session.offer.transferId,
                    senderId = session.offer.senderId,
                    actorId = localDeviceId,
                    targetDeviceId = session.offer.senderId,
                    reason = t.message ?: "接收异常",
                    pause = false
                )
            )
            session.replyChannel.sendText(cancelJson)
            fileTransferStore.markFailed(session.uiEventId, session.replyChannel.transportLabel, "接收失败: ${t.message}")
            notifier.showTransferEnded(session.uiEventId, session.meta.fileName, isError = true, reason = "接收失败: ${t.message}")
        } finally {
            if (!committed) {
                if (preservePartial) session.sink.suspendForResume(expectedChunk, session.uiEventId)
                else session.sink.abortAndDelete()
            }
            incoming.remove(session.offer.transferId)
            uiToActiveWire.remove(session.uiEventId, session.offer.transferId)
            if (session.resumeKey != null) {
                activeIncomingByResumeKey.remove(session.resumeKey, session)
            }
            session.events.close()
            session.closedDeferred.complete(Unit)
            session.job.cancel()
        }
    }

    private fun sendRejectAck(ch: StreamTransportChannel, offer: FileOfferMessage, localDeviceId: String, reason: String) {
        val json = ProtocolJson.encode(
            FileAckMessage(
                transferId = offer.transferId,
                senderId = offer.senderId,
                receiverId = localDeviceId,
                ackedChunk = -1L,
                accepted = false,
                completed = false,
                reason = reason
            )
        )
        ch.sendText(json)
    }

    private fun broadcastCancel(
        channels: List<StreamTransportChannel>,
        transferId: String,
        senderId: String,
        targetDeviceId: String?,
        reason: String,
        pause: Boolean = false
    ) {
        if (channels.isEmpty()) return
        val json = ProtocolJson.encode(
            FileCancelMessage(
                transferId = transferId,
                senderId = senderId,
                actorId = senderId,
                targetDeviceId = targetDeviceId,
                reason = reason,
                pause = pause
            )
        )
        for (ch in channels) {
            runCatching { ch.sendText(json) }
        }
    }

    private fun readExactOrEof(input: InputStream, buf: ByteArray, count: Int): Int {
        var total = 0
        while (total < count) {
            val n = input.read(buf, total, count - total)
            if (n <= 0) break
            total += n
        }
        return total
    }

    private sealed class AttemptOutcome {
        data object Success : AttemptOutcome()
        data object Retry : AttemptOutcome()
        data class Terminal(val error: String) : AttemptOutcome()
    }

    /** 发送端可续传上下文快照（保留源文件与最近一次 wireTransferId，供暂停恢复与远端续传请求复用）。 */
    private data class ResumableOutgoingRecord(
        val uiEventId: String,
        val source: LocalFileSource,
        val targetDeviceId: String?,
        val targetDeviceName: String?,
        val fileFingerprint: String?,
        val resumeKey: String?,
        val lastWireTransferId: String
    )

    /** 接收端可续传上下文快照（用于暂停后向发送方发起续传或取消时通知对端清理）。 */
    private data class ResumableIncomingRecord(
        val uiEventId: String,
        val senderId: String,
        val resumeKey: String,
        val lastWireTransferId: String,
        val receivedChunks: Long,
        val totalChunks: Long,
        val totalBytes: Long
    )

    private class TransferAbortedException(
        message: String,
        val remoteCancelled: Boolean,
        val remotePaused: Boolean = false,
        val allowAutoRetry: Boolean = false
    ) : Exception(message)

    private sealed class IncomingEvent {
        data class Chunk(val frame: DecodedFileChunkFrame) : IncomingEvent()
        data class Done(val done: FileDoneMessage) : IncomingEvent()
        data class Cancel(
            val reason: String,
            val fromRemote: Boolean,
            val localUserCancel: Boolean,
            val localPause: Boolean = false,
            val isPause: Boolean = false,
            val forTakeover: Boolean = false
        ) : IncomingEvent()
    }

    private class IncomingSession(
        val offer: FileOfferMessage,
        val meta: FileStreamMeta,
        val baseNonce: ByteArray,
        val resumeKey: String?,
        val uiEventId: String,
        val sink: ResumableIncomingSink,
        val replyChannel: StreamTransportChannel,
        val job: Job
    ) {
        val events = Channel<IncomingEvent>(capacity = 32)
        val closedDeferred = CompletableDeferred<Unit>()

        @Volatile
        var localCancelReason: String? = null

        @Volatile
        var locallyPaused: Boolean = false

        @Volatile
        var forTakeover: Boolean = false

        fun pauseLocally(reason: String) {
            locallyPaused = true
            localCancelReason = reason
            events.trySend(IncomingEvent.Cancel(reason, fromRemote = false, localUserCancel = false, localPause = true, isPause = true))
            job.cancel(CancellationException(reason))
        }

        fun suspendForTakeover() {
            forTakeover = true
            events.trySend(IncomingEvent.Cancel("takeover", fromRemote = false, localUserCancel = false, forTakeover = true))
            job.cancel(CancellationException("takeover"))
        }

        fun cancelLocally(reason: String) {
            localCancelReason = reason
            events.trySend(IncomingEvent.Cancel(reason, fromRemote = false, localUserCancel = true))
            job.cancel(CancellationException(reason))
        }

        fun cancelFromRemote(reason: String, isPause: Boolean) {
            events.trySend(IncomingEvent.Cancel(reason, fromRemote = true, localUserCancel = false, isPause = isPause))
        }

        fun abortFromDisconnect(reason: String) {
            events.trySend(IncomingEvent.Cancel(reason, fromRemote = false, localUserCancel = false))
        }

        fun failInternal(reason: String) {
            events.trySend(IncomingEvent.Cancel(reason, fromRemote = false, localUserCancel = false))
        }
    }

    private class ReceiverState(
        val deviceId: String,
        val channel: StreamTransportChannel,
        var ackedChunk: Long = -1L,
        var completed: Boolean = false
    )

    private class OutgoingSession(
        val transferId: String,
        val totalChunks: Long,
        private val job: Job,
        private val expectedTargetDeviceId: String? = null
    ) {
        private val gate = Any()
        private val channels = LinkedHashMap<String, StreamTransportChannel>()
        private val receivers = LinkedHashMap<String, ReceiverState>()
        private val respondedPeers = LinkedHashSet<String>()
        private var signal = CompletableDeferred<Unit>()

        @Volatile
        var locallyPaused = false
            private set

        @Volatile
        var locallyCancelled = false
            private set

        @Volatile
        var lastRejectReason: String? = null
            private set

        @Volatile
        var wasExplicitlyRejected: Boolean = false
            private set

        @Volatile
        var abortReason: String? = null
            private set

        @Volatile
        var wasRemoteCancelled: Boolean = false
            private set

        @Volatile
        var wasRemotePaused: Boolean = false
            private set

        val acceptedReceiverCount: Int get() = synchronized(gate) { receivers.size }
        val activeReceiverCount: Int get() = synchronized(gate) { receivers.size }

        fun ensureActive() {
            if (locallyPaused) throw CancellationException("发送方已暂停")
            if (locallyCancelled) throw CancellationException("用户已取消")
            job.ensureActive()
        }

        fun registerOfferedChannel(channel: StreamTransportChannel) {
            synchronized(gate) { channels[channel.channelId] = channel }
        }

        fun pauseLocally() {
            locallyPaused = true
            job.cancel(CancellationException("发送方已暂停"))
            synchronized(gate) { notifyLocked() }
        }

        fun cancelLocally() {
            locallyCancelled = true
            job.cancel(CancellationException("发送方已取消"))
            synchronized(gate) { notifyLocked() }
        }

        fun onAckReceived(ack: FileAckMessage, channelId: String) {
            if (expectedTargetDeviceId != null && ack.receiverId != expectedTargetDeviceId) {
                return
            }
            synchronized(gate) {
                respondedPeers.add(ack.receiverId)
                if (!ack.accepted) {
                    lastRejectReason = ack.reason ?: "对端拒绝接收"
                    wasExplicitlyRejected = true
                    receivers.remove(ack.receiverId)
                    notifyLocked()
                    return
                }

                val state = receivers[ack.receiverId] ?: run {
                    val ch = channels[channelId] ?: return
                    ReceiverState(ack.receiverId, ch).also { receivers[ack.receiverId] = it }
                }

                if (ack.ackedChunk > state.ackedChunk) state.ackedChunk = ack.ackedChunk
                if (ack.completed) state.completed = true
                notifyLocked()
            }
        }

        fun onRemoteCancel(actorId: String, reason: String, isPause: Boolean) {
            if (expectedTargetDeviceId != null && actorId != expectedTargetDeviceId) {
                return
            }
            synchronized(gate) {
                respondedPeers.add(actorId)
                if (receivers.remove(actorId) != null && receivers.isEmpty()) {
                    abortReason = reason
                    wasRemotePaused = isPause
                    wasRemoteCancelled = !isPause
                } else if (receivers.isEmpty()) {
                    lastRejectReason = reason
                }
                notifyLocked()
            }
        }

        fun removeChannel(channelId: String, reason: String) {
            synchronized(gate) {
                val removed = receivers.values.filter { it.channel.channelId == channelId }.map { it.deviceId }
                for (id in removed) receivers.remove(id)
                if (removed.isNotEmpty()) {
                    if (receivers.isEmpty() && abortReason == null) abortReason = reason
                    notifyLocked()
                }
            }
        }

        fun pruneRelayReceiversNotIn(onlineRelayPeerIds: Set<String>) {
            synchronized(gate) {
                val removed = receivers.values.filter { it.channel.isRelay && it.deviceId !in onlineRelayPeerIds }.map { it.deviceId }
                for (id in removed) receivers.remove(id)
                if (removed.isNotEmpty()) {
                    if (receivers.isEmpty() && abortReason == null) abortReason = "对端已离线"
                    notifyLocked()
                }
            }
        }

        fun getRespondedPeerIds(): Set<String> = synchronized(gate) { respondedPeers.toSet() }

        fun getActiveAcceptedChannels(): List<StreamTransportChannel> = synchronized(gate) {
            receivers.values.map { it.channel }.distinctBy { it.channelId }
        }

        fun getMinAckedChunk(): Long = synchronized(gate) {
            if (receivers.isEmpty()) Long.MAX_VALUE else receivers.values.minOf { it.ackedChunk }
        }

        suspend fun waitForOfferResponses(expectedPeerCount: Int, timeoutMs: Long) {
            val deadline = SystemClock.elapsedRealtime() + timeoutMs
            while (true) {
                ensureActive()
                val waiter: CompletableDeferred<Unit>
                synchronized(gate) {
                    if (expectedPeerCount > 0 && respondedPeers.size >= expectedPeerCount) return
                    waiter = signal
                }
                val rem = deadline - SystemClock.elapsedRealtime()
                if (rem <= 0L) return
                withTimeoutOrNull(rem) { waiter.await() } ?: return
            }
        }

        suspend fun waitForAnyAccept(timeoutMs: Long) {
            val deadline = SystemClock.elapsedRealtime() + timeoutMs
            while (true) {
                ensureActive()
                val waiter: CompletableDeferred<Unit>
                synchronized(gate) {
                    if (receivers.isNotEmpty()) return
                    waiter = signal
                }
                val rem = deadline - SystemClock.elapsedRealtime()
                if (rem <= 0L) return
                withTimeoutOrNull(rem) { waiter.await() } ?: return
            }
        }

        suspend fun waitForWindowSpace(nextChunkIndex: Long, timeoutMs: Long): Boolean {
            val deadline = SystemClock.elapsedRealtime() + timeoutMs
            while (true) {
                ensureActive()
                val waiter: CompletableDeferred<Unit>
                synchronized(gate) {
                    if (receivers.isEmpty()) return false
                    val minAck = receivers.values.minOf { it.ackedChunk }
                    if (nextChunkIndex - minAck < ProtocolConstants.FILE_STREAM_WINDOW_CHUNKS) return true
                    waiter = signal
                }
                val rem = deadline - SystemClock.elapsedRealtime()
                if (rem <= 0L) return false
                withTimeoutOrNull(rem) { waiter.await() } ?: return false
            }
        }

        suspend fun waitForCompletion(timeoutMs: Long): Boolean {
            val deadline = SystemClock.elapsedRealtime() + timeoutMs
            while (true) {
                ensureActive()
                val waiter: CompletableDeferred<Unit>
                synchronized(gate) {
                    if (receivers.isEmpty()) return false
                    if (receivers.values.all { it.completed }) return true
                    waiter = signal
                }
                val rem = deadline - SystemClock.elapsedRealtime()
                if (rem <= 0L) return false
                withTimeoutOrNull(rem) { waiter.await() } ?: return false
            }
        }

        private fun notifyLocked() {
            val prev = signal
            signal = CompletableDeferred()
            prev.complete(Unit)
        }
    }
}
