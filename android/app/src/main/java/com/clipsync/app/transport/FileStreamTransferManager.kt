package com.clipsync.app.transport

import android.os.SystemClock
import com.clipsync.app.crypto.DerivedKeys
import com.clipsync.app.crypto.SyncCrypto
import com.clipsync.app.data.AppLogger
import com.clipsync.app.data.FileTransferItem
import com.clipsync.app.data.FileTransferStore
import com.clipsync.app.data.IncomingFileSink
import com.clipsync.app.data.LocalFileSource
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

    suspend fun sendFile(
        source: LocalFileSource,
        targetDeviceId: String? = null,
        targetDeviceName: String? = null
    ): String? {
        val derived = getKeys() ?: run {
            source.closeQuietly()
            return "尚未配对，请先扫码连接电脑"
        }
        val (localDeviceId, localDeviceName) = getLocalDeviceInfo()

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
        val transferId = EventIdGenerator.next(nowMs)
        val totalBytes = source.byteSize
        val chunkSize = ProtocolConstants.FILE_STREAM_CHUNK_SIZE_BYTES
        val totalChunks = (totalBytes + chunkSize - 1L) / chunkSize
        val baseNonce = SyncCrypto.generateStreamBaseNonce()

        val streamMeta = FileStreamMeta(
            transferId = transferId,
            senderId = localDeviceId,
            senderName = localDeviceName,
            ts = nowMs,
            fileName = source.fileName,
            mime = source.mime,
            totalBytes = totalBytes,
            chunkSize = chunkSize,
            totalChunks = totalChunks
        )
        val encryptedMeta = SyncCrypto.encryptFileMeta(derived, baseNonce, streamMeta)
        val baseNonceB64 = Base64.getEncoder().encodeToString(baseNonce)
        val encryptedMetaB64 = Base64.getEncoder().encodeToString(encryptedMeta)

        dedup.tryMarkSeen(transferId)

        fileTransferStore.add(
            FileTransferItem(
                eventId = transferId,
                timeMillis = nowMs,
                isIncoming = false,
                fileName = source.fileName,
                mime = source.mime,
                senderName = peerDisplayLabel,
                localUri = source.localUri,
                byteSize = totalBytes,
                transportLabel = "准备中",
                statusLabel = if (targetDisplayName != null) "等待 $targetDisplayName 响应..." else "等待对端响应...",
                isError = false,
                isInProgress = true
            )
        )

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
                source.closeQuietly()
                fileTransferStore.markFailed(transferId, "离线", "目标设备 $targetDisplayName 未在线")
                return "目标设备 $targetDisplayName 未在线，未能发送 ${source.fileName}"
            }
        } else if (lanPeerIds.isEmpty() && relayPeerIds.isEmpty()) {
            source.closeQuietly()
            fileTransferStore.markFailed(transferId, "离线", "无在线设备，发送失败")
            return "当前无在线设备，未能发送 ${source.fileName}"
        }

        val transferJob = Job(currentCoroutineContext()[Job])
        val session = OutgoingSession(transferId, totalChunks, transferJob, normalizedTargetId)
        outgoing[transferId] = session

        var activeChannels: List<StreamTransportChannel> = emptyList()
        var finalTransportLabel = "离线"
        var sentCancelToRemote = false

        try {
            return withContext(Dispatchers.IO + transferJob) {
                // Phase 1: Offer negotiation (LAN > P2P > Relay automatic priority & fallback)
                if (normalizedTargetId != null) {
                    val targetIds = listOf(normalizedTargetId)
                    if (targetedLanChannel != null) {
                        session.registerOfferedChannel(targetedLanChannel)
                        val offerJson = ProtocolJson.encode(
                            FileOfferMessage(
                                transferId = transferId,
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
                            val p2pChannel = tryResolveP2pChannel(normalizedTargetId, totalBytes, transferId, showProbingStatus = true)
                            if (p2pChannel != null) {
                                session.registerOfferedChannel(p2pChannel)
                                val p2pOfferJson = ProtocolJson.encode(
                                    FileOfferMessage(
                                        transferId = transferId,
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
                                fileTransferStore.updateProgress(transferId, 0L, 0.0, "中转", "切换中转等待对端响应...")
                                session.registerOfferedChannel(relayChannel)
                                val fallbackOfferJson = ProtocolJson.encode(
                                    FileOfferMessage(
                                        transferId = transferId,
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
                        if (p2pChannel == null && canAttemptP2p?.invoke(normalizedTargetId, totalBytes) == true) {
                            attemptedP2p = true
                            p2pChannel = tryResolveP2pChannel(normalizedTargetId, totalBytes, transferId, showProbingStatus = true)
                        }

                        if (p2pChannel != null) {
                            attemptedP2p = true
                            session.registerOfferedChannel(p2pChannel)
                            val p2pOfferJson = ProtocolJson.encode(
                                FileOfferMessage(
                                    transferId = transferId,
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
                                fileTransferStore.updateProgress(transferId, 0L, 0.0, "中转", "P2P 未连通，自动切换中转...")
                            }
                            session.registerOfferedChannel(relayChannel)
                            val offerJson = ProtocolJson.encode(
                                FileOfferMessage(
                                    transferId = transferId,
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
                                transferId = transferId,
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
                    if (relayChannel != null && nonLanRelayPeers.isNotEmpty()) {
                        val p2pChannels = acquireP2pChannelsForPeers(
                            nonLanRelayPeers,
                            totalBytes,
                            transferId,
                            showProbingStatus = lanChannels.isEmpty()
                        )
                        for ((peerId, p2pCh) in p2pChannels) {
                            offeredChannelIds.add(p2pCh.channelId)
                            session.registerOfferedChannel(p2pCh)
                            val p2pOfferJson = ProtocolJson.encode(
                                FileOfferMessage(
                                    transferId = transferId,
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
                                transferId = transferId,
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
                                    transferId = transferId,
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
                    val msg = if (rejectReason.isNullOrBlank()) "对端未响应，发送失败" else "对端拒绝接收: $rejectReason"
                    fileTransferStore.markFailed(transferId, "离线", msg)
                    return@withContext "$msg（${source.fileName}）"
                }

                val hasLan = activeChannels.any { it.isLan }
                val hasP2p = activeChannels.any { it.isP2p }
                val hasRelay = activeChannels.any { it.isRelay }
                finalTransportLabel = formatCombinedTransportLabel(hasLan, hasP2p, hasRelay)
                fileTransferStore.updateProgress(transferId, 0L, 0.0, finalTransportLabel, "发送中 0%")

                // Phase 2: Stream chunks from InputStream with constant memory + sliding window
                val digest = MessageDigest.getInstance("SHA-256")
                val readBuf = ByteArray(chunkSize)
                var totalSent = 0L
                var lastUiMs = 0L
                var lastSpeedMs = SystemClock.elapsedRealtime()
                var lastSpeedBytes = 0L
                var currentSpeed = 0.0

                fileTransferStore.openInputStream(source).use { input ->
                    for (chunkIndex in 0L until totalChunks) {
                        session.ensureActive()

                        while (chunkIndex - session.getMinAckedChunk() >= ProtocolConstants.FILE_STREAM_WINDOW_CHUNKS) {
                            val progressed = session.waitForWindowSpace(chunkIndex, ProtocolConstants.FILE_STREAM_ACK_TIMEOUT_MS)
                            if (!progressed) {
                                if (session.activeReceiverCount == 0) {
                                    throw TransferAbortedException(session.abortReason ?: "连接中断", session.wasRemoteCancelled)
                                }
                                throw TransferAbortedException("接收确认超时", remoteCancelled = false)
                            }
                        }

                        if (session.activeReceiverCount == 0) {
                            throw TransferAbortedException(session.abortReason ?: "连接中断", session.wasRemoteCancelled)
                        }

                        val expectedLen = minOf(chunkSize.toLong(), totalBytes - totalSent).toInt()
                        val bytesRead = readExactOrEof(input, readBuf, expectedLen)
                        if (bytesRead != expectedLen) {
                            throw TransferAbortedException("源文件在发送过程中发生变化", remoteCancelled = false)
                        }

                        digest.update(readBuf, 0, bytesRead)
                        val isFinal = chunkIndex == totalChunks - 1L
                        val cipherChunk = SyncCrypto.encryptFileChunk(
                            keys = derived,
                            baseNonce = baseNonce,
                            transferId = transferId,
                            senderId = localDeviceId,
                            chunkIndex = chunkIndex,
                            isFinal = isFinal,
                            plaintext = readBuf,
                            offset = 0,
                            length = bytesRead
                        )
                        val frame = FileStreamCodec.encodeChunkFrame(
                            FileChunkHeader(transferId, localDeviceId, chunkIndex, isFinal),
                            cipherChunk
                        )

                        val channelsNow = session.getActiveAcceptedChannels()
                        if (channelsNow.isEmpty()) {
                            throw TransferAbortedException(session.abortReason ?: "连接中断", session.wasRemoteCancelled)
                        }

                        for (ch in channelsNow) {
                            val ok = ch.sendBinary(frame)
                            if (!ok) {
                                session.removeChannel(ch.channelId, "连接中断")
                            }
                        }

                        if (session.activeReceiverCount == 0) {
                            throw TransferAbortedException(session.abortReason ?: "连接中断", session.wasRemoteCancelled)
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
                            fileTransferStore.updateProgress(transferId, totalSent, currentSpeed, finalTransportLabel, "发送中 $pct%")
                        }
                    }
                }

                // Phase 3: Send encrypted final SHA-256 and await receiver commit ACK
                val sha256Hex = SyncCrypto.toHexLower(digest.digest())
                val finalMeta = FileStreamFinal(transferId, totalBytes, totalChunks, sha256Hex)
                val encryptedFinal = SyncCrypto.encryptFileFinal(derived, baseNonce, localDeviceId, finalMeta)
                val doneJson = ProtocolJson.encode(
                    FileDoneMessage(
                        transferId = transferId,
                        senderId = localDeviceId,
                        totalBytes = totalBytes,
                        totalChunks = totalChunks,
                        encryptedFinal = Base64.getEncoder().encodeToString(encryptedFinal)
                    )
                )

                fileTransferStore.updateProgress(transferId, totalBytes, currentSpeed, finalTransportLabel, "等待对端校验保存...")

                for (ch in session.getActiveAcceptedChannels()) {
                    if (!ch.sendText(doneJson)) {
                        session.removeChannel(ch.channelId, "连接中断")
                    }
                }

                val completed = session.waitForCompletion(ProtocolConstants.FILE_STREAM_ACK_TIMEOUT_MS)
                if (!completed) {
                    if (session.activeReceiverCount == 0) {
                        throw TransferAbortedException(session.abortReason ?: "连接中断", session.wasRemoteCancelled)
                    }
                    throw TransferAbortedException("等待对端校验确认超时", remoteCancelled = false)
                }

                val doneStatus = if ((hasLan || hasP2p) && !hasRelay) "已直连送达" else "已送达"
                AppLogger.info("FileStream", "Sent file ok: id=$transferId, name=${source.fileName}, bytes=$totalBytes, transport=$finalTransportLabel")
                fileTransferStore.markCompleted(transferId, source.fileName, source.localUri, finalTransportLabel, doneStatus)
                null
            }
        } catch (ce: CancellationException) {
            sentCancelToRemote = true
            AppLogger.info("FileStream", "Send cancelled: id=$transferId, name=${source.fileName}")
            broadcastCancel(activeChannels, transferId, localDeviceId, normalizedTargetId, "发送方已取消")
            fileTransferStore.markCancelled(transferId, "已取消", if (finalTransportLabel == "离线") "取消" else finalTransportLabel)
            if (session.locallyCancelled) return null
            throw ce
        } catch (ex: TransferAbortedException) {
            AppLogger.warn("FileStream", "Send aborted: id=$transferId, name=${source.fileName}, remoteCancelled=${ex.remoteCancelled}, reason=${ex.message}")
            if (ex.remoteCancelled) {
                fileTransferStore.markCancelled(transferId, ex.message ?: "对端已取消", finalTransportLabel)
                return null
            }
            if (!sentCancelToRemote) {
                broadcastCancel(activeChannels, transferId, localDeviceId, normalizedTargetId, ex.message ?: "发送中断")
            }
            fileTransferStore.markFailed(transferId, finalTransportLabel, ex.message ?: "发送失败")
            return "${source.fileName}：${ex.message}"
        } catch (t: Throwable) {
            AppLogger.error("FileStream", "Send failed: id=$transferId, name=${source.fileName}", t)
            if (!sentCancelToRemote) {
                broadcastCancel(activeChannels, transferId, localDeviceId, normalizedTargetId, t.message ?: "发送失败")
            }
            fileTransferStore.markFailed(transferId, finalTransportLabel, "发送失败: ${t.message}")
            return "发送失败（${source.fileName}）：${t.message}"
        } finally {
            source.closeQuietly()
            outgoing.remove(transferId)
            transferJob.cancel()
        }
    }

    fun cancelTransfer(transferId: String) {
        if (transferId.isBlank()) return
        outgoing[transferId]?.cancelLocally()
        incoming[transferId]?.cancelLocally("接收方已取消")
    }

    fun cancelAllAndCleanup() {
        for (s in outgoing.values) s.cancelLocally()
        for (s in incoming.values) s.abortFromDisconnect("连接已重置，已清理临时文件")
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

        val sink = try {
            fileTransferStore.openIncomingFileSink(meta.fileName, meta.mime, offer.transferId)
        } catch (t: Throwable) {
            sendRejectAck(replyChannel, offer, localDeviceId, "无法创建本地文件: ${t.message}")
            return
        }

        val sessionJob = Job(scope.coroutineContext[Job])
        val session = IncomingSession(
            offer = offer,
            meta = meta,
            baseNonce = baseNonce,
            sink = sink,
            replyChannel = replyChannel,
            job = sessionJob
        )

        if (incoming.putIfAbsent(offer.transferId, session) != null) {
            sink.abort()
            sessionJob.cancel()
            return
        }

        fileTransferStore.add(
            FileTransferItem(
                eventId = offer.transferId,
                timeMillis = System.currentTimeMillis(),
                isIncoming = true,
                fileName = meta.fileName,
                mime = meta.mime,
                senderName = meta.senderName,
                localUri = "",
                byteSize = meta.totalBytes,
                transportLabel = replyChannel.transportLabel,
                statusLabel = "接收中 0%",
                isError = false,
                isInProgress = true
            )
        )

        val acceptJson = ProtocolJson.encode(
            FileAckMessage(
                transferId = offer.transferId,
                senderId = offer.senderId,
                receiverId = localDeviceId,
                ackedChunk = -1L,
                accepted = true,
                completed = false
            )
        )
        if (!replyChannel.sendText(acceptJson)) {
            incoming.remove(offer.transferId)
            dedup.remove(offer.transferId)
            sink.abort()
            sessionJob.cancel()
            fileTransferStore.markFailed(offer.transferId, replyChannel.transportLabel, "连接中断，已清理临时文件")
            return
        }

        notifier.showReceivingProgress(
            transferId = offer.transferId,
            fileName = meta.fileName,
            senderName = meta.senderName,
            transferredBytes = 0L,
            totalBytes = meta.totalBytes,
            speedBytesPerSec = 0.0
        )
        onUserNotice("开始接收来自 ${meta.senderName} 的文件：${meta.fileName}")

        scope.launch(Dispatchers.IO + sessionJob) {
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
        outgoing[ack.transferId]?.onAckReceived(ack, channelId)
    }

    fun handleIncomingCancel(cancel: FileCancelMessage) {
        outgoing[cancel.transferId]?.onRemoteCancel(cancel.actorId, cancel.reason ?: "对端已取消")
        incoming[cancel.transferId]?.let { inSession ->
            if (cancel.actorId == inSession.offer.senderId) {
                inSession.cancelFromRemote(cancel.reason ?: "发送方已取消")
            }
        }
    }

    fun onChannelDisconnected(channelId: String) {
        for (outSession in outgoing.values) {
            outSession.removeChannel(channelId, "连接中断")
        }
        for (inSession in incoming.values) {
            if (inSession.replyChannel.channelId == channelId) {
                inSession.abortFromDisconnect("连接中断，已清理临时文件")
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
                inSession.abortFromDisconnect("发送方已离线，已清理临时文件")
            }
        }
    }

    private suspend fun tryResolveP2pChannel(
        peerId: String,
        totalBytes: Long,
        transferId: String,
        showProbingStatus: Boolean
    ): StreamTransportChannel? {
        getCachedP2pChannel?.invoke(peerId)?.let { return it }
        val acquirer = tryAcquireP2pChannel ?: return null
        if (canAttemptP2p?.invoke(peerId, totalBytes) != true) return null

        if (showProbingStatus) {
            fileTransferStore.updateProgress(transferId, 0L, 0.0, "P2P 探测", "正在尝试 P2P 直连...")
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
        transferId: String,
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
            fileTransferStore.updateProgress(transferId, 0L, 0.0, "P2P 探测", "正在尝试 P2P 直连...")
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
        var expectedChunk = 0L
        var bytesWritten = 0L
        var committed = false
        var lastUiMs = 0L
        var lastNotifMs = 0L
        var lastSpeedMs = SystemClock.elapsedRealtime()
        var lastSpeedBytes = 0L
        var currentSpeed = 0.0

        try {
            while (true) {
                val ev = withTimeoutOrNull(ProtocolConstants.FILE_STREAM_RECEIVE_IDLE_TIMEOUT_MS) {
                    session.events.receive()
                } ?: throw TransferAbortedException("传输超时，已清理临时文件", remoteCancelled = false)

                when (ev) {
                    is IncomingEvent.Cancel -> {
                        when {
                            ev.fromRemote -> throw TransferAbortedException(ev.reason, remoteCancelled = true)
                            ev.localUserCancel -> throw CancellationException(ev.reason)
                            else -> throw TransferAbortedException(ev.reason, remoteCancelled = false)
                        }
                    }

                    is IncomingEvent.Chunk -> {
                        val h = ev.frame.header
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
                        session.sink.outputStream.write(plaintext)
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
                                session.offer.transferId,
                                bytesWritten,
                                currentSpeed,
                                session.replyChannel.transportLabel,
                                "接收中 $pct%"
                            )
                        }

                        if (h.isFinal || nowElapsed - lastNotifMs >= 450L) {
                            lastNotifMs = nowElapsed
                            notifier.showReceivingProgress(
                                transferId = session.offer.transferId,
                                fileName = session.meta.fileName,
                                senderName = session.meta.senderName,
                                transferredBytes = bytesWritten,
                                totalBytes = session.offer.totalBytes,
                                speedBytesPerSec = currentSpeed
                            )
                        }

                        if ((h.chunkIndex + 1L) % ProtocolConstants.FILE_STREAM_ACK_STRIDE == 0L || h.isFinal) {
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
                                throw TransferAbortedException("连接中断，已清理临时文件", remoteCancelled = false)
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
                            session.offer.transferId,
                            actualName,
                            actualUri,
                            session.replyChannel.transportLabel,
                            "已存至 Download/ClipSync"
                        )
                        notifier.showFileReceived(
                            transferId = session.offer.transferId,
                            fileName = actualName,
                            senderName = session.meta.senderName,
                            totalBytes = session.offer.totalBytes,
                            mime = session.meta.mime,
                            localUri = actualUri
                        )
                        onUserNotice("已收到文件：$actualName (${FileTransferStore.formatSize(session.offer.totalBytes)})")
                        AppLogger.info("FileStream", "Received file ok: id=${session.offer.transferId}, name=$actualName, bytes=${session.offer.totalBytes}, transport=${session.replyChannel.transportLabel}")
                        break
                    }
                }
            }
        } catch (ce: CancellationException) {
            AppLogger.info("FileStream", "Receive cancelled locally: id=${session.offer.transferId}, name=${session.meta.fileName}")
            if (!committed) session.sink.abort()
            val cancelJson = ProtocolJson.encode(
                FileCancelMessage(
                    transferId = session.offer.transferId,
                    senderId = session.offer.senderId,
                    actorId = localDeviceId,
                    targetDeviceId = session.offer.senderId,
                    reason = session.localCancelReason ?: "接收方已取消"
                )
            )
            session.replyChannel.sendText(cancelJson)
            fileTransferStore.markCancelled(session.offer.transferId, "已取消")
            notifier.cancelProgress(session.offer.transferId)
        } catch (ex: TransferAbortedException) {
            AppLogger.warn("FileStream", "Receive aborted: id=${session.offer.transferId}, name=${session.meta.fileName}, remoteCancelled=${ex.remoteCancelled}, reason=${ex.message}")
            if (!committed) session.sink.abort()
            if (!committed && bytesWritten == 0L && !ex.remoteCancelled) {
                dedup.remove(session.offer.transferId)
            }
            if (ex.remoteCancelled) {
                fileTransferStore.markCancelled(session.offer.transferId, ex.message ?: "发送方已取消")
                notifier.showTransferEnded(session.offer.transferId, session.meta.fileName, isError = false, reason = ex.message ?: "发送方已取消")
            } else {
                fileTransferStore.markFailed(session.offer.transferId, session.replyChannel.transportLabel, ex.message ?: "接收中断")
                notifier.showTransferEnded(session.offer.transferId, session.meta.fileName, isError = true, reason = ex.message ?: "接收中断")
            }
        } catch (t: Throwable) {
            AppLogger.error("FileStream", "Receive failed: id=${session.offer.transferId}, name=${session.meta.fileName}", t)
            if (!committed) session.sink.abort()
            val cancelJson = ProtocolJson.encode(
                FileCancelMessage(
                    transferId = session.offer.transferId,
                    senderId = session.offer.senderId,
                    actorId = localDeviceId,
                    targetDeviceId = session.offer.senderId,
                    reason = t.message ?: "接收异常"
                )
            )
            session.replyChannel.sendText(cancelJson)
            fileTransferStore.markFailed(session.offer.transferId, session.replyChannel.transportLabel, "接收失败: ${t.message}")
            notifier.showTransferEnded(session.offer.transferId, session.meta.fileName, isError = true, reason = "接收失败: ${t.message}")
        } finally {
            if (!committed) session.sink.abort()
            incoming.remove(session.offer.transferId)
            session.events.close()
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
        reason: String
    ) {
        if (channels.isEmpty()) return
        val json = ProtocolJson.encode(
            FileCancelMessage(
                transferId = transferId,
                senderId = senderId,
                actorId = senderId,
                targetDeviceId = targetDeviceId,
                reason = reason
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

    private class TransferAbortedException(message: String, val remoteCancelled: Boolean) : Exception(message)

    private sealed class IncomingEvent {
        data class Chunk(val frame: DecodedFileChunkFrame) : IncomingEvent()
        data class Done(val done: FileDoneMessage) : IncomingEvent()
        data class Cancel(val reason: String, val fromRemote: Boolean, val localUserCancel: Boolean) : IncomingEvent()
    }

    private class IncomingSession(
        val offer: FileOfferMessage,
        val meta: FileStreamMeta,
        val baseNonce: ByteArray,
        val sink: IncomingFileSink,
        val replyChannel: StreamTransportChannel,
        val job: Job
    ) {
        val events = Channel<IncomingEvent>(capacity = 32)

        @Volatile
        var localCancelReason: String? = null

        fun cancelLocally(reason: String) {
            localCancelReason = reason
            events.trySend(IncomingEvent.Cancel(reason, fromRemote = false, localUserCancel = true))
            job.cancel(CancellationException(reason))
        }

        fun cancelFromRemote(reason: String) {
            events.trySend(IncomingEvent.Cancel(reason, fromRemote = true, localUserCancel = false))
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

        val acceptedReceiverCount: Int get() = synchronized(gate) { receivers.size }
        val activeReceiverCount: Int get() = synchronized(gate) { receivers.size }

        fun ensureActive() {
            if (locallyCancelled) throw CancellationException("用户已取消")
            job.ensureActive()
        }

        fun registerOfferedChannel(channel: StreamTransportChannel) {
            synchronized(gate) { channels[channel.channelId] = channel }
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

        fun onRemoteCancel(actorId: String, reason: String) {
            if (expectedTargetDeviceId != null && actorId != expectedTargetDeviceId) {
                return
            }
            synchronized(gate) {
                respondedPeers.add(actorId)
                if (receivers.remove(actorId) != null && receivers.isEmpty()) {
                    abortReason = reason
                    wasRemoteCancelled = true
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
