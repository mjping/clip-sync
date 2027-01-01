package com.clipsync.app.transport

import android.os.Build
import com.clipsync.app.crypto.DerivedKeys
import com.clipsync.app.crypto.SyncCrypto
import com.clipsync.app.data.AppLogger
import com.clipsync.app.protocol.DecodedFileChunkFrame
import com.clipsync.app.protocol.FileAckMessage
import com.clipsync.app.protocol.FileCancelMessage
import com.clipsync.app.protocol.FileDoneMessage
import com.clipsync.app.protocol.FileOfferMessage
import com.clipsync.app.protocol.FileStreamCodec
import com.clipsync.app.protocol.P2pDataChannelCodec
import com.clipsync.app.protocol.P2pDecodedMessage
import com.clipsync.app.protocol.P2pFrameReassembler
import com.clipsync.app.protocol.P2pFrameType
import com.clipsync.app.protocol.P2pSignalMessage
import com.clipsync.app.protocol.P2pSignalPayload
import com.clipsync.app.protocol.ProtocolConstants
import com.clipsync.app.protocol.ProtocolJson
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withTimeoutOrNull
import tel.schich.libdatachannel.DataChannel
import tel.schich.libdatachannel.DataChannelCallback
import tel.schich.libdatachannel.IceState
import tel.schich.libdatachannel.LibDataChannel
import tel.schich.libdatachannel.PeerConnection
import tel.schich.libdatachannel.PeerConnectionConfiguration
import tel.schich.libdatachannel.PeerState
import tel.schich.libdatachannel.SessionDescriptionType
import java.net.Inet4Address
import java.net.Inet6Address
import java.net.InetAddress
import java.nio.ByteBuffer
import java.nio.charset.StandardCharsets
import java.util.UUID
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.ConcurrentLinkedQueue
import java.util.concurrent.Executor
import java.util.concurrent.Executors
import java.util.concurrent.RejectedExecutionException
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.atomic.AtomicLong

/**
 * 原生 libdatachannel 运行时探测（Android 13+ 支持 java.lang.ref.Cleaner；旧系统及单元测试环境安全降级禁用 P2P）。
 */
internal object LibDataChannelRuntime {
    private val lock = Any()
    @Volatile
    private var probed = false
    @Volatile
    private var available = false

    fun isAvailable(): Boolean {
        if (probed) return available
        synchronized(lock) {
            if (probed) return available
            probed = true
            available = try {
                // libdatachannel-java uses java.lang.ref.Cleaner (Android API 33+ / JDK 9+)
                val sdkInt = runCatching { Build.VERSION.SDK_INT }.getOrDefault(0)
                if (sdkInt in 1 until Build.VERSION_CODES.TIRAMISU) {
                    AppLogger.info("P2P", "Android API $sdkInt < 33; libdatachannel P2P disabled (falling back to LAN + Relay).")
                    false
                } else {
                    LibDataChannel.initialize()
                    AppLogger.info("P2P", "Loaded native libdatachannel-java successfully.")
                    true
                }
            } catch (t: Throwable) {
                AppLogger.warn("P2P", "libdatachannel unavailable; P2P disabled (falling back to LAN + Relay): ${t.message}")
                false
            }
            return available
        }
    }
}

/**
 * Android 端 P2P 文件直连会话管理器（基于 tel.schich:libdatachannel-java-android + 中转加密信令）。
 * 负责按设备缓存 DataChannel、双端并发 Offer 冲突消解、32 KiB 子分包背压、15s 保活与 3 分钟空闲释放。
 */
class P2pTransportManager(
    private val scope: CoroutineScope,
    private val getKeys: () -> DerivedKeys?,
    private val getLocalDeviceId: () -> String,
    private val isP2pEnabled: () -> Boolean,
    private val getStunServers: () -> List<String>,
    private val sendSignalViaRelay: (P2pSignalMessage) -> Boolean,
    private val onFileOfferReceived: (FileOfferMessage, StreamTransportChannel) -> Unit,
    private val onFileChunkReceived: (DecodedFileChunkFrame) -> Unit,
    private val onFileDoneReceived: (FileDoneMessage) -> Unit,
    private val onFileAckReceived: (FileAckMessage, String) -> Unit,
    private val onFileCancelReceived: (FileCancelMessage) -> Unit,
    private val onChannelDisconnected: (String) -> Unit
) {
    private val callbackExecutor = Executors.newSingleThreadExecutor { r ->
        Thread(r, "clipsync-p2p-cb").apply { isDaemon = true }
    }
    private val sessions = ConcurrentHashMap<String, PeerP2pSession>()
    private val earlyCandidates = ConcurrentHashMap<String, ConcurrentLinkedQueue<Pair<String, String>>>()
    private val closedOfferSessions = ConcurrentHashMap<String, Long>()
    private val stunSelector = StunServerSelector()
    private val maintenanceJob: Job

    val isNativeAvailable: Boolean get() = LibDataChannelRuntime.isAvailable()
    val canAdvertiseP2p: Boolean get() = isP2pEnabled() && isNativeAvailable

    init {
        maintenanceJob = scope.launch(Dispatchers.IO) {
            maintenanceLoop()
        }
    }

    fun getCachedChannel(peerId: String): StreamTransportChannel? {
        if (!isP2pEnabled()) return null
        val session = sessions[peerId] ?: return null
        if (session.isReady) {
            session.touchActivity()
            return session.asStreamChannel()
        }
        return null
    }

    fun canAttemptP2p(peerId: String, fileSizeBytes: Long, peerSupportsP2p: Boolean): Boolean {
        if (!isP2pEnabled() || !isNativeAvailable) return false
        if (getCachedChannel(peerId) != null) return true
        return peerSupportsP2p && fileSizeBytes >= ProtocolConstants.P2P_MIN_FILE_SIZE_BYTES
    }

    suspend fun tryAcquireChannel(peerId: String, fileSizeBytes: Long): StreamTransportChannel? {
        if (!isP2pEnabled() || !isNativeAvailable) return null
        val derived = getKeys() ?: return null
        val localDeviceId = getLocalDeviceId()

        sessions[peerId]?.let { existing ->
            if (existing.isReady) {
                existing.touchActivity()
                return existing.asStreamChannel()
            }
            if (!existing.isClosed) {
                val reused = existing.waitUntilReady(ProtocolConstants.P2P_CONNECT_TIMEOUT_MS)
                if (reused && existing.isReady) return existing.asStreamChannel()
            }
        }

        if (fileSizeBytes < ProtocolConstants.P2P_MIN_FILE_SIZE_BYTES) return null

        val sessionId = UUID.randomUUID().toString().replace("-", "").take(16)
        val stunServers = stunSelector.select(getStunServers())
        val session = PeerP2pSession(
            owner = this,
            keys = derived,
            localDeviceId = localDeviceId,
            peerId = peerId,
            sessionId = sessionId,
            isInitiator = true,
            stunServers = stunServers
        )

        val raced = sessions.putIfAbsent(peerId, session)
        if (raced != null && !raced.isClosed) {
            disposeSessionAsync(session, sendCloseSignal = false)
            val ok = raced.waitUntilReady(ProtocolConstants.P2P_CONNECT_TIMEOUT_MS)
            return if (ok && raced.isReady) raced.asStreamChannel() else null
        } else if (raced != null) {
            sessions[peerId] = session
        }

        return try {
            AppLogger.info("P2P", "Initiating P2P hole-punch to $peerId (session=$sessionId, stun=${stunServers.firstOrNull() ?: "none"})")
            session.startAsInitiator()

            val ready = session.waitUntilReady(ProtocolConstants.P2P_CONNECT_TIMEOUT_MS)
            if (ready && session.isReady) {
                session.touchActivity()
                session.asStreamChannel()
            } else {
                AppLogger.info("P2P", "P2P connect to $peerId did not succeed within budget (session=$sessionId, ${session.formatDiagnostics()}); falling back to Relay.")
                removeAndDisposeSession(peerId, session, sendCloseSignal = true)
                null
            }
        } catch (ce: CancellationException) {
            removeAndDisposeSession(peerId, session, sendCloseSignal = true)
            throw ce
        } catch (t: Throwable) {
            AppLogger.warn("P2P", "P2P initiation error for $peerId: ${t.message}")
            removeAndDisposeSession(peerId, session, sendCloseSignal = false)
            null
        }
    }

    fun handleIncomingSignal(message: P2pSignalMessage) {
        val derived = getKeys() ?: return
        val localDeviceId = getLocalDeviceId()
        if (message.targetDeviceId != localDeviceId || message.senderId == localDeviceId) return

        val payload = try {
            SyncCrypto.decryptP2pSignal(derived, message)
        } catch (t: Throwable) {
            AppLogger.warn("P2P", "Failed to decrypt p2p_signal from ${message.senderId}: ${t.message}")
            return
        }

        val peerId = message.senderId
        val sessionId = message.sessionId
        when (payload.kind) {
            P2pSignalPayload.KIND_OFFER -> handleIncomingOffer(derived, localDeviceId, peerId, sessionId, payload.sdp)
            P2pSignalPayload.KIND_ANSWER -> {
                val target = sessions[peerId]
                if (target != null && target.sessionId == sessionId && !payload.sdp.isNullOrBlank()) {
                    target.applyRemoteDescription(payload.sdp, SessionDescriptionType.ANSWER)
                    flushEarlyCandidates(peerId, sessionId, target)
                }
            }
            P2pSignalPayload.KIND_CANDIDATE -> {
                if (!payload.candidate.isNullOrBlank()) {
                    val mid = payload.mid ?: "0"
                    val target = sessions[peerId]
                    if (target != null && target.sessionId == sessionId) {
                        target.addOrQueueRemoteCandidate(payload.candidate, mid)
                    } else {
                        val queue = earlyCandidates.computeIfAbsent(earlyKey(peerId, sessionId)) { ConcurrentLinkedQueue() }
                        if (queue.size < 64) queue.add(payload.candidate to mid)
                    }
                }
            }
            P2pSignalPayload.KIND_REJECT, P2pSignalPayload.KIND_CLOSE -> {
                val closeKey = earlyKey(peerId, sessionId)
                val closing = sessions[peerId]
                if (closing != null && closing.sessionId == sessionId) {
                    val diagSuffix = if (closing.hasEverOpened) "" else ", ${closing.formatDiagnostics()}"
                    AppLogger.info("P2P", "Remote peer $peerId sent p2p ${payload.kind} (session=$sessionId, reason=${payload.reason}$diagSuffix)")
                    removeAndDisposeSession(peerId, closing, sendCloseSignal = false)
                } else {
                    closedOfferSessions[closeKey] = System.currentTimeMillis()
                }
                earlyCandidates.remove(closeKey)
            }
        }
    }

    /**
     * 在中转认证完成后异步预热首选 STUN 探测缓存（优先当前中转站 STUN，失败回退存活公共 STUN）。
     */
    fun prewarmStunServers() {
        if (!isP2pEnabled() || !isNativeAvailable) return
        scope.launch(Dispatchers.IO) {
            runCatching {
                val candidates = getStunServers()
                if (candidates.size <= 1 || stunSelector.getCached(candidates) != null) return@launch
                val selected = stunSelector.select(candidates)
                AppLogger.info("P2P", "Prewarmed preferred STUN server: ${selected.firstOrNull() ?: "none"} (from ${candidates.size} candidates)")
            }
        }
    }

    fun invalidateAll(reason: String) {
        stunSelector.invalidate()
        closedOfferSessions.clear()
        val snapshot = sessions.entries.toList()
        earlyCandidates.clear()
        if (snapshot.isEmpty()) return
        AppLogger.info("P2P", "Invalidating ${snapshot.size} P2P session(s): $reason")
        for ((peerId, session) in snapshot) {
            removeAndDisposeSession(peerId, session, sendCloseSignal = false)
        }
    }

    fun shutdown() {
        maintenanceJob.cancel()
        invalidateAll("engine_stop")
        runCatching { callbackExecutor.shutdownNow() }
    }

    internal fun enqueueCallback(task: () -> Unit) {
        try {
            callbackExecutor.execute {
                try {
                    task()
                } catch (t: Throwable) {
                    AppLogger.warn("P2P", "Unhandled P2P callback error: ${t.message}", t)
                }
            }
        } catch (_: RejectedExecutionException) {
            // Manager already shutting down.
        }
    }

    private fun handleIncomingOffer(
        derived: DerivedKeys,
        localDeviceId: String,
        peerId: String,
        sessionId: String,
        sdp: String?
    ) {
        if (sdp.isNullOrBlank()) return

        if (!isP2pEnabled() || !isNativeAvailable) {
            sendEncryptedSignal(derived, localDeviceId, peerId, sessionId, 1L,
                P2pSignalPayload(kind = P2pSignalPayload.KIND_REJECT, reason = "p2p_disabled"))
            return
        }

        val rawStuns = getStunServers()
        val cachedStuns = stunSelector.getCached(rawStuns)
        if (cachedStuns != null || rawStuns.size <= 1) {
            acceptIncomingOfferWithStuns(derived, localDeviceId, peerId, sessionId, sdp, cachedStuns ?: rawStuns)
            return
        }

        scope.launch(Dispatchers.IO) {
            try {
                val selected = stunSelector.select(rawStuns)
                if (closedOfferSessions.remove(earlyKey(peerId, sessionId)) != null) return@launch
                acceptIncomingOfferWithStuns(derived, localDeviceId, peerId, sessionId, sdp, selected)
            } catch (ce: CancellationException) {
                throw ce
            } catch (t: Throwable) {
                AppLogger.warn("P2P", "Failed resolving STUN for incoming offer from $peerId: ${t.message}")
            }
        }
    }

    private fun acceptIncomingOfferWithStuns(
        derived: DerivedKeys,
        localDeviceId: String,
        peerId: String,
        sessionId: String,
        sdp: String,
        stunServers: List<String>
    ) {
        pruneStaleClosedOffers()
        if (closedOfferSessions.remove(earlyKey(peerId, sessionId)) != null) return

        val existing = sessions[peerId]
        if (existing != null && !existing.isClosed) {
            if (!existing.isReady && existing.sessionId != sessionId) {
                val isPolite = localDeviceId < peerId
                if (!isPolite) {
                    AppLogger.info("P2P", "Glare with $peerId: local is impolite, ignoring remote offer $sessionId.")
                    return
                }
                AppLogger.info("P2P", "Glare with $peerId: local is polite, yielding outbound ${existing.sessionId} for remote offer $sessionId.")
                removeAndDisposeSession(peerId, existing, sendCloseSignal = false)
            } else if (existing.isReady && existing.sessionId != sessionId) {
                removeAndDisposeSession(peerId, existing, sendCloseSignal = false)
            }
        }

        val session = PeerP2pSession(
            owner = this,
            keys = derived,
            localDeviceId = localDeviceId,
            peerId = peerId,
            sessionId = sessionId,
            isInitiator = false,
            stunServers = stunServers
        )
        sessions[peerId] = session

        try {
            AppLogger.info("P2P", "Accepted P2P offer from $peerId (session=$sessionId, stun=${stunServers.firstOrNull() ?: "none"})")
            session.applyRemoteDescription(sdp, SessionDescriptionType.OFFER)
            flushEarlyCandidates(peerId, sessionId, session)
        } catch (t: Throwable) {
            AppLogger.warn("P2P", "Failed handling P2P offer from $peerId: ${t.message}")
            removeAndDisposeSession(peerId, session, sendCloseSignal = false)
        }
    }

    private fun pruneStaleClosedOffers() {
        if (closedOfferSessions.isEmpty()) return
        val cutoff = System.currentTimeMillis() - 30_000L
        val iter = closedOfferSessions.entries.iterator()
        while (iter.hasNext()) {
            if (iter.next().value < cutoff) iter.remove()
        }
    }

    private fun flushEarlyCandidates(peerId: String, sessionId: String, session: PeerP2pSession) {
        val queue = earlyCandidates.remove(earlyKey(peerId, sessionId)) ?: return
        while (true) {
            val item = queue.poll() ?: break
            session.addOrQueueRemoteCandidate(item.first, item.second)
        }
    }

    private fun removeAndDisposeSession(peerId: String, session: PeerP2pSession, sendCloseSignal: Boolean) {
        sessions.remove(peerId, session)
        earlyCandidates.remove(earlyKey(peerId, session.sessionId))
        disposeSessionAsync(session, sendCloseSignal)
    }

    private fun disposeSessionAsync(session: PeerP2pSession, sendCloseSignal: Boolean) {
        if (sendCloseSignal) {
            sendEncryptedSignal(
                session.keys,
                session.localDeviceId,
                session.peerId,
                session.sessionId,
                session.nextSignalSeq(),
                P2pSignalPayload(kind = P2pSignalPayload.KIND_CLOSE, reason = "local_closed")
            )
        }
        scope.launch(Dispatchers.IO) {
            session.closeQuietly()
        }
    }

    internal fun sendEncryptedSignal(
        keys: DerivedKeys,
        localDeviceId: String,
        peerId: String,
        sessionId: String,
        seq: Long,
        payload: P2pSignalPayload
    ): Boolean {
        return try {
            val msg = SyncCrypto.encryptP2pSignal(keys, sessionId, localDeviceId, peerId, seq, payload)
            val sent = sendSignalViaRelay(msg)
            if (!sent) {
                AppLogger.warn("P2P", "Relay did not send p2p_signal (${payload.kind}) to $peerId (session=$sessionId, seq=$seq)")
            }
            sent
        } catch (err: Throwable) {
            AppLogger.warn("P2P", "Failed sending p2p_signal (${payload.kind}) to $peerId: ${err.message}")
            false
        }
    }

    internal fun notifyChannelDisconnected(peerId: String, session: PeerP2pSession) {
        val removed = sessions.remove(peerId, session)
        if (removed) {
            onChannelDisconnected(session.channelId)
        }
        scope.launch(Dispatchers.IO) { session.closeQuietly() }
    }

    internal fun dispatchDecodedMessage(session: PeerP2pSession, msg: P2pDecodedMessage) {
        when (msg.type) {
            P2pFrameType.KEEPALIVE_PING -> {
                runCatching {
                    val ts = P2pDataChannelCodec.decodeKeepaliveTimestamp(msg.payload)
                    session.sendKeepalivePong(ts)
                }
            }
            P2pFrameType.KEEPALIVE_PONG -> session.touchKeepalive()
            P2pFrameType.TEXT_CONTROL -> {
                session.touchActivity()
                dispatchControlText(session, msg.asUtf8Text())
            }
            P2pFrameType.BINARY_FILE_CHUNK -> {
                session.touchActivity()
                runCatching {
                    val decoded = FileStreamCodec.decodeChunkFrame(msg.payload)
                    if (decoded.header.senderId == session.peerId) {
                        onFileChunkReceived(decoded)
                    }
                }.onFailure { err ->
                    AppLogger.warn("P2P", "Malformed binary file chunk on ${session.channelId}: ${err.message}")
                }
            }
        }
    }

    private fun dispatchControlText(session: PeerP2pSession, json: String) {
        runCatching {
            when (ProtocolJson.peekType(json)) {
                "file_offer" -> {
                    val offer = ProtocolJson.decode<FileOfferMessage>(json)
                    FileStreamCodec.validateOffer(offer)
                    if (offer.senderId == session.peerId) {
                        onFileOfferReceived(offer, session.asStreamChannel())
                    }
                }
                "file_ack" -> {
                    val ack = ProtocolJson.decode<FileAckMessage>(json)
                    if (ack.receiverId == session.peerId) {
                        onFileAckReceived(ack, session.channelId)
                    }
                }
                "file_done" -> {
                    val done = ProtocolJson.decode<FileDoneMessage>(json)
                    if (done.senderId == session.peerId) {
                        onFileDoneReceived(done)
                    }
                }
                "file_cancel" -> {
                    val cancel = ProtocolJson.decode<FileCancelMessage>(json)
                    if (cancel.actorId == session.peerId) {
                        onFileCancelReceived(cancel)
                    }
                }
            }
        }.onFailure { err ->
            AppLogger.warn("P2P", "Malformed control message on ${session.channelId}: ${err.message}")
        }
    }

    private suspend fun maintenanceLoop() {
        while (scope.isActive) {
            delay(ProtocolConstants.P2P_KEEPALIVE_INTERVAL_MS)
            for ((peerId, session) in sessions.entries.toList()) {
                if (session.isClosed) {
                    removeAndDisposeSession(peerId, session, sendCloseSignal = false)
                    continue
                }
                if (session.isReady) {
                    if (session.isIdleSince(ProtocolConstants.P2P_IDLE_TIMEOUT_MS)) {
                        AppLogger.info("P2P", "Closing idle cached P2P channel to $peerId after ${ProtocolConstants.P2P_IDLE_TIMEOUT_MS / 1000}s.")
                        removeAndDisposeSession(peerId, session, sendCloseSignal = true)
                    } else {
                        session.sendKeepalivePing()
                    }
                }
            }
        }
    }

    private fun earlyKey(peerId: String, sessionId: String): String = "$peerId|$sessionId"

    internal class PeerP2pSession(
        private val owner: P2pTransportManager,
        val keys: DerivedKeys,
        val localDeviceId: String,
        val peerId: String,
        val sessionId: String,
        isInitiator: Boolean,
        stunServers: List<String>
    ) {
        private val gate = Any()
        private val sendGate = Any()
        private val pendingRemoteCandidates = ArrayDeque<Pair<String, String>>()
        private val reassembler = P2pFrameReassembler()
        private val sendMutex = Mutex()
        private val readyDeferred = CompletableDeferred<Boolean>()
        private val openFired = AtomicBoolean(false)
        private val closedFlag = AtomicBoolean(false)
        private val signalSeq = AtomicLong(0L)
        private val nextMessageId = AtomicLong(0L)
        private val createdAtMs = System.currentTimeMillis()
        private val localHostCandidates = AtomicInteger(0)
        private val localSrflxCandidates = AtomicInteger(0)
        private val remoteHostCandidates = AtomicInteger(0)
        private val remoteSrflxCandidates = AtomicInteger(0)
        private val signalSendFailures = AtomicInteger(0)

        @Volatile
        private var localDescKind = "none"
        @Volatile
        private var lastPeerState = "NEW"
        @Volatile
        private var lastIceState = "NEW"
        @Volatile
        private var lastTransferActivityMs = System.currentTimeMillis()
        @Volatile
        private var lastKeepaliveMs = System.currentTimeMillis()
        @Volatile
        private var remoteDescriptionSet = false
        @Volatile
        private var dataChannel: DataChannel? = null
        private var bufferLowSignal = CompletableDeferred<Boolean>()

        private val peerConnection: PeerConnection

        val channelId: String = "p2p:$peerId"
        val isClosed: Boolean get() = closedFlag.get()
        val hasEverOpened: Boolean get() = openFired.get()
        val isReady: Boolean get() = !closedFlag.get() && runCatching { dataChannel?.isOpen == true }.getOrDefault(false)

        init {
            val uris = if (stunServers.isNotEmpty()) {
                PeerConnectionConfiguration.uris(*stunServers.toTypedArray())
            } else {
                emptyList()
            }
            val cfg = PeerConnectionConfiguration.DEFAULT
                .withIceServers(uris)
                .withMaxMessageSize(ProtocolConstants.P2P_SUB_FRAME_PAYLOAD_BYTES + P2pDataChannelCodec.HEADER_BYTES + 1024)

            // 必须使用同步执行器：libdatachannel-java 的 handle_channel_message 用 NewDirectByteBuffer
            // 零拷贝包装 C++ 原生指针并在回调返回后立即释放内存；传异步 Executor 会引发 Use-After-Free
            // （表现为 BAD_DECRYPT 或子分包头损坏丢片），且会导致 onDataChannel 晚注册回调。
            peerConnection = PeerConnection.createPeer(cfg, DIRECT_EXECUTOR)
            peerConnection.onLocalDescription.register { _, sdp, type ->
                if (isClosed) return@register
                val kind = if (type == SessionDescriptionType.ANSWER) {
                    P2pSignalPayload.KIND_ANSWER
                } else {
                    P2pSignalPayload.KIND_OFFER
                }
                localDescKind = kind
                owner.enqueueCallback {
                    if (isClosed) return@enqueueCallback
                    val ok = owner.sendEncryptedSignal(keys, localDeviceId, peerId, sessionId, nextSignalSeq(),
                        P2pSignalPayload(kind = kind, sdp = sdp))
                    if (!ok) signalSendFailures.incrementAndGet()
                }
            }
            peerConnection.onLocalCandidate.register { _, candidate, mid ->
                if (isClosed || shouldFilterCandidate(candidate)) return@register
                countCandidate(candidate, isLocal = true)
                owner.enqueueCallback {
                    if (isClosed) return@enqueueCallback
                    val ok = owner.sendEncryptedSignal(keys, localDeviceId, peerId, sessionId, nextSignalSeq(),
                        P2pSignalPayload(kind = P2pSignalPayload.KIND_CANDIDATE, candidate = candidate, mid = mid))
                    if (!ok) signalSendFailures.incrementAndGet()
                }
            }
            peerConnection.onStateChange.register { _, state ->
                lastPeerState = state.name
                if (state == PeerState.RTC_FAILED || state == PeerState.RTC_CLOSED) {
                    if (!hasEverOpened && state == PeerState.RTC_FAILED) {
                        owner.enqueueCallback {
                            AppLogger.info("P2P", "PeerConnection failed before open for $peerId (session=$sessionId, ${formatDiagnostics()})")
                        }
                    }
                    readyDeferred.complete(false)
                    signalBufferWake(false)
                    owner.enqueueCallback {
                        owner.notifyChannelDisconnected(peerId, this)
                    }
                }
            }
            peerConnection.onIceStateChange.register { _, iceState ->
                lastIceState = iceState.name
                if (iceState == IceState.RTC_ICE_FAILED) {
                    if (!hasEverOpened) {
                        owner.enqueueCallback {
                            AppLogger.info("P2P", "ICE failed before open for $peerId (session=$sessionId, ${formatDiagnostics()})")
                        }
                    }
                    readyDeferred.complete(false)
                    signalBufferWake(false)
                    owner.enqueueCallback {
                        owner.notifyChannelDisconnected(peerId, this)
                    }
                }
            }
            if (!isInitiator) {
                peerConnection.onDataChannel.register { _, dc ->
                    attachDataChannel(dc)
                }
            }
        }

        fun nextSignalSeq(): Long = signalSeq.incrementAndGet()

        fun startAsInitiator() {
            val dc = peerConnection.createDataChannel(ProtocolConstants.P2P_DATA_CHANNEL_LABEL)
            attachDataChannel(dc)
        }

        fun applyRemoteDescription(sdp: String, type: SessionDescriptionType) {
            if (isClosed) return
            runCatching {
                peerConnection.setRemoteDescription(sdp, type)
            }.onFailure { err ->
                AppLogger.warn("P2P", "setRemoteDescription($type) failed for $peerId: ${err.message}")
                readyDeferred.complete(false)
                return
            }

            val toFlush = synchronized(gate) {
                remoteDescriptionSet = true
                ArrayList(pendingRemoteCandidates).also { pendingRemoteCandidates.clear() }
            }
            for ((cand, mid) in toFlush) {
                runCatching { peerConnection.addRemoteCandidate(cand, mid) }
            }
        }

        fun addOrQueueRemoteCandidate(candidate: String, mid: String) {
            if (isClosed) return
            countCandidate(candidate, isLocal = false)
            val applyNow = synchronized(gate) {
                if (remoteDescriptionSet) {
                    true
                } else {
                    if (pendingRemoteCandidates.size < 64) {
                        pendingRemoteCandidates.addLast(candidate to mid)
                    }
                    false
                }
            }
            if (applyNow) {
                runCatching { peerConnection.addRemoteCandidate(candidate, mid) }
            }
        }

        fun formatDiagnostics(): String {
            val elapsed = System.currentTimeMillis() - createdAtMs
            val (remoteSet, pendingRemote) = synchronized(gate) {
                remoteDescriptionSet to pendingRemoteCandidates.size
            }
            return "elapsed=${elapsed}ms, ice=$lastIceState, peer=$lastPeerState, localDesc=$localDescKind, remoteDesc=$remoteSet, localCand=${localHostCandidates.get()}h/${localSrflxCandidates.get()}s, remoteCand=${remoteHostCandidates.get()}h/${remoteSrflxCandidates.get()}s(q=$pendingRemote), sigFail=${signalSendFailures.get()}"
        }

        private fun countCandidate(candidate: String, isLocal: Boolean) {
            if (candidate.contains(" typ srflx", ignoreCase = true)) {
                if (isLocal) localSrflxCandidates.incrementAndGet() else remoteSrflxCandidates.incrementAndGet()
            } else if (candidate.contains(" typ host", ignoreCase = true)) {
                if (isLocal) localHostCandidates.incrementAndGet() else remoteHostCandidates.incrementAndGet()
            }
        }

        suspend fun waitUntilReady(timeoutMs: Long): Boolean {
            if (isReady) return true
            if (isClosed) return false
            return withTimeoutOrNull(timeoutMs) { readyDeferred.await() } == true
        }

        fun touchActivity() {
            val now = System.currentTimeMillis()
            lastTransferActivityMs = now
            lastKeepaliveMs = now
        }

        fun touchKeepalive() {
            lastKeepaliveMs = System.currentTimeMillis()
        }

        fun isIdleSince(durationMs: Long): Boolean =
            System.currentTimeMillis() - lastTransferActivityMs >= durationMs

        fun asStreamChannel(): StreamTransportChannel =
            StreamTransportChannel(
                channelId = channelId,
                transportLabel = "P2P 直连",
                kind = StreamTransportKind.P2P,
                peerIds = listOf(peerId),
                sendText = { text -> sendTextSync(text) },
                sendBinary = { bin -> sendBinarySuspending(bin) }
            )

        fun sendKeepalivePing() {
            if (!isReady) return
            val frame = P2pDataChannelCodec.encodeKeepalive(
                P2pFrameType.KEEPALIVE_PING,
                nextMessageId.incrementAndGet(),
                System.currentTimeMillis()
            )
            sendBestEffortKeepalive(frame)
        }

        fun sendKeepalivePong(ts: Long) {
            if (!isReady) return
            val frame = P2pDataChannelCodec.encodeKeepalive(
                P2pFrameType.KEEPALIVE_PONG,
                nextMessageId.incrementAndGet(),
                ts
            )
            sendBestEffortKeepalive(frame)
        }

        private fun sendBestEffortKeepalive(frame: ByteArray) {
            owner.scope.launch(Dispatchers.IO) {
                if (isClosed || !isReady) return@launch
                if (!sendMutex.tryLock()) return@launch
                try {
                    synchronized(sendGate) {
                        val dc = dataChannel
                        if (!isClosed && dc != null && dc.isOpen && dc.bufferedAmount() < ProtocolConstants.P2P_BUFFERED_AMOUNT_LOW_WATER_BYTES) {
                            dc.sendMessage(toDirectBuffer(frame))
                        }
                    }
                } catch (_: Throwable) {
                } finally {
                    sendMutex.unlock()
                }
            }
        }

        private fun sendTextSync(text: String): Boolean {
            if (isClosed) return false
            touchActivity()
            val parts = P2pDataChannelCodec.splitText(nextMessageId.incrementAndGet(), text)
            return synchronized(sendGate) {
                val dc = dataChannel ?: return@synchronized false
                if (isClosed || !dc.isOpen) return@synchronized false
                try {
                    for (part in parts) {
                        if (isClosed || !dc.isOpen) return@synchronized false
                        dc.sendMessage(toDirectBuffer(part))
                    }
                    touchActivity()
                    true
                } catch (_: Throwable) {
                    false
                }
            }
        }

        private suspend fun sendBinarySuspending(payload: ByteArray): Boolean {
            if (!isReady) return false
            touchActivity()
            val parts = P2pDataChannelCodec.splitMessage(
                P2pFrameType.BINARY_FILE_CHUNK,
                nextMessageId.incrementAndGet(),
                payload
            )
            return sendMutex.withLock {
                val dc = dataChannel ?: return@withLock false
                if (isClosed || !dc.isOpen) return@withLock false
                try {
                    for (part in parts) {
                        if (!waitForSendBuffer(dc)) return@withLock false
                        synchronized(sendGate) {
                            val activeDc = dataChannel
                            if (isClosed || activeDc == null || !activeDc.isOpen) return@withLock false
                            activeDc.sendMessage(toDirectBuffer(part))
                        }
                    }
                    touchActivity()
                    true
                } catch (ce: CancellationException) {
                    throw ce
                } catch (_: Throwable) {
                    false
                }
            }
        }

        private suspend fun waitForSendBuffer(dc: DataChannel): Boolean {
            val deadline = System.currentTimeMillis() + ProtocolConstants.FILE_STREAM_ACK_TIMEOUT_MS
            while (true) {
                if (isClosed || !dc.isOpen) return false
                val buffered = runCatching { dc.bufferedAmount() }.getOrDefault(-1)
                if (buffered < 0) return false
                if (buffered < ProtocolConstants.P2P_BUFFERED_AMOUNT_HIGH_WATER_BYTES) return true

                val waiter = synchronized(gate) { bufferLowSignal }
                val rem = deadline - System.currentTimeMillis()
                if (rem <= 0L) return false
                val woke = withTimeoutOrNull(minOf(rem, 250L)) { waiter.await() }
                if (woke == false) return false
            }
        }

        private fun attachDataChannel(dc: DataChannel) {
            val alreadyClosed = synchronized(sendGate) {
                if (isClosed) {
                    true
                } else {
                    dataChannel = dc
                    false
                }
            }
            if (alreadyClosed) {
                owner.scope.launch(Dispatchers.IO) { runCatching { dc.close() } }
                return
            }

            runCatching { dc.bufferedAmountLowThreshold(ProtocolConstants.P2P_BUFFERED_AMOUNT_LOW_WATER_BYTES) }
            dc.onOpen.register { _ -> markOpened() }
            dc.onClosed.register { _ ->
                readyDeferred.complete(false)
                signalBufferWake(false)
                owner.enqueueCallback {
                    owner.notifyChannelDisconnected(peerId, this)
                }
            }
            dc.onError.register { _, err ->
                owner.enqueueCallback {
                    AppLogger.warn("P2P", "P2P DataChannel error to $peerId: $err")
                }
            }
            dc.onBufferedAmountLow.register { _ -> signalBufferWake(true) }
            dc.onMessage.register(DataChannelCallback.Message.handleBinary { _, buf ->
                if (isClosed) return@handleBinary
                // 在 JNI 回调返回前必须同步拷贝原生 DirectByteBuffer，避免底层立即释放/复用内存。
                val copy = try {
                    copyBinaryPayload(buf)
                } catch (t: Throwable) {
                    owner.enqueueCallback {
                        AppLogger.warn("P2P", "Failed copying P2P binary payload from $peerId: ${t.message}")
                    }
                    null
                } ?: return@handleBinary

                owner.enqueueCallback {
                    if (isClosed) return@enqueueCallback
                    try {
                        val completed = synchronized(reassembler) {
                            reassembler.addSubFrame(copy)
                        }
                        if (completed != null) {
                            owner.dispatchDecodedMessage(this, completed)
                        }
                    } catch (t: Throwable) {
                        AppLogger.warn("P2P", "Failed decoding P2P sub-frame from $peerId: ${t.message}")
                    }
                }
            })
            if (runCatching { dc.isOpen }.getOrDefault(false)) {
                markOpened()
            }
        }

        private fun markOpened() {
            if (!openFired.compareAndSet(false, true)) return
            touchActivity()
            readyDeferred.complete(true)
            owner.enqueueCallback {
                if (isClosed) return@enqueueCallback
                val pair = runCatching { peerConnection.selectedCandidatePair() }.getOrNull()
                AppLogger.info("P2P", "P2P DataChannel opened to $peerId (session=$sessionId, elapsed=${System.currentTimeMillis() - createdAtMs}ms, pair=${pair?.local()} <-> ${pair?.remote()})")
            }
        }

        private fun signalBufferWake(canContinue: Boolean) {
            val prev = synchronized(gate) {
                val p = bufferLowSignal
                bufferLowSignal = CompletableDeferred()
                p
            }
            prev.complete(canContinue)
        }

        fun closeQuietly() {
            if (!closedFlag.compareAndSet(false, true)) return
            readyDeferred.complete(false)
            signalBufferWake(false)
            val dc = synchronized(sendGate) {
                dataChannel.also { dataChannel = null }
            }
            runCatching { dc?.close() }
            runCatching { peerConnection.close() }
        }

        private fun toDirectBuffer(bytes: ByteArray): ByteBuffer =
            ByteBuffer.allocateDirect(bytes.size).apply {
                put(bytes)
                flip()
            }
    }

    companion object {
        private val DIRECT_EXECUTOR = Executor { command -> command.run() }

        internal fun copyBinaryPayload(buf: ByteBuffer): ByteArray? {
            val remaining = buf.remaining()
            if (remaining <= 0) return null
            val copy = ByteArray(remaining)
            buf.get(copy)
            return copy
        }

        internal fun shouldFilterCandidate(candidate: String): Boolean {
            if (candidate.isBlank()) return true
            val parts = candidate.trim().split(Regex("\\s+"))
            if (parts.size < 8) return false
            val ipRaw = parts[4].substringBefore('%')
            val addr = runCatching { InetAddress.getByName(ipRaw) }.getOrNull() ?: return false
            if (addr.isLoopbackAddress) return true
            if (addr is Inet4Address) {
                val b = addr.address
                if ((b[0].toInt() and 0xFF) == 169 && (b[1].toInt() and 0xFF) == 254) return true
            } else if (addr is Inet6Address && addr.isLinkLocalAddress) {
                return true
            }
            return false
        }
    }
}
