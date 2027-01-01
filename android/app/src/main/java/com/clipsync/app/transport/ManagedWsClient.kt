package com.clipsync.app.transport

import com.clipsync.app.crypto.DerivedKeys
import com.clipsync.app.crypto.SyncCrypto
import com.clipsync.app.data.AppLogger
import com.clipsync.app.protocol.AckMessage
import com.clipsync.app.protocol.AuthErrorMessage
import com.clipsync.app.protocol.AuthMessage
import com.clipsync.app.protocol.AuthOkMessage
import com.clipsync.app.protocol.BinaryChunkCodec
import com.clipsync.app.protocol.ChallengeMessage
import com.clipsync.app.protocol.CheckRoomNameMessage
import com.clipsync.app.protocol.CheckRoomNameResultMessage
import com.clipsync.app.protocol.ChunkReassembler
import com.clipsync.app.protocol.DecodedFileChunkFrame
import com.clipsync.app.protocol.DeleteItemMessage
import com.clipsync.app.protocol.DeleteItemsMessage
import com.clipsync.app.protocol.EncryptedBlobEnvelope
import com.clipsync.app.protocol.FileAckMessage
import com.clipsync.app.protocol.FileCancelMessage
import com.clipsync.app.protocol.FileDoneMessage
import com.clipsync.app.protocol.FileOfferMessage
import com.clipsync.app.protocol.FileStreamCodec
import com.clipsync.app.protocol.ListRoomsMessage
import com.clipsync.app.protocol.LobbyRoomInfo
import com.clipsync.app.protocol.P2pSignalMessage
import com.clipsync.app.protocol.PeerInfo
import com.clipsync.app.protocol.PeersMessage
import com.clipsync.app.protocol.PingMessage
import com.clipsync.app.protocol.PongMessage
import com.clipsync.app.protocol.ProtocolConstants
import com.clipsync.app.protocol.ProtocolJson
import com.clipsync.app.protocol.RoomMetaMessage
import com.clipsync.app.protocol.RoomMetaResultMessage
import com.clipsync.app.protocol.RoomsListMessage
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineExceptionHandler
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.withTimeoutOrNull
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.Response
import okhttp3.WebSocket
import okhttp3.WebSocketListener
import okio.ByteString
import okio.ByteString.Companion.toByteString
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicLong
import kotlin.random.Random

enum class WsClientState {
    Disconnected,
    Connecting,
    Authenticating,
    Ready,
    Reconnecting,
    AuthFailed
}

/**
 * 弱网/大文件上传场景下的 WebSocket 心跳与二进制发送背压策略（纯逻辑，便于 JVM 单测）。
 */
internal object WsHeartbeatPolicy {
    const val LAN_BINARY_QUEUE_LIMIT_BYTES = 1024L * 1024L
    const val RELAY_BINARY_QUEUE_LIMIT_BYTES = 512L * 1024L
    const val QUEUE_DRAIN_WAIT_MAX_MS = 30_000L
    const val TRANSFER_PONG_TIMEOUT_MS = 25_000L
    const val QUEUE_POLL_SLICE_MS = 50L

    fun maxBinaryQueueBytes(isLanDirect: Boolean): Long =
        if (isLanDirect) LAN_BINARY_QUEUE_LIMIT_BYTES else RELAY_BINARY_QUEUE_LIMIT_BYTES

    fun isTransferBusy(
        queueSizeBytes: Long,
        lastBinarySendAtMs: Long,
        hasSentBinary: Boolean,
        nowMs: Long,
        intervalMs: Long
    ): Boolean {
        if (queueSizeBytes > 0L) return true
        if (!hasSentBinary) return false
        val elapsed = nowMs - lastBinarySendAtMs
        return elapsed in 0L..intervalMs
    }

    fun effectivePongTimeoutMs(transferBusy: Boolean): Long =
        if (transferBusy) TRANSFER_PONG_TIMEOUT_MS else ProtocolConstants.PONG_TIMEOUT_MS

    fun shouldTreatInboundAsAlive(
        transferBusy: Boolean,
        pingSentAtMs: Long,
        lastInboundActivityMs: Long
    ): Boolean = transferBusy && (lastInboundActivityMs - pingSentAtMs) > 0L
}

class ManagedWsClient(
    private val endpointUrl: String,
    private val keys: DerivedKeys,
    private val deviceId: String,
    private val deviceName: String,
    private val isLanDirect: Boolean,
    private val relayToken: String?,
    private val getLatestLocalMeta: () -> Pair<String?, Long>,
    private val onStateChanged: (WsClientState, String) -> Unit,
    private val onPeersChanged: (List<PeerInfo>) -> Unit,
    private val onAuthenticated: (AuthOkMessage) -> Unit,
    private val onEnvelopeReceived: (EncryptedBlobEnvelope) -> Unit,
    private val onAckReceived: (AckMessage) -> Unit,
    private val onSessionDisconnected: () -> Unit = {},
    private val onFileOfferReceived: (FileOfferMessage) -> Unit = {},
    private val onFileChunkReceived: (DecodedFileChunkFrame) -> Unit = {},
    private val onFileDoneReceived: (FileDoneMessage) -> Unit = {},
    private val onFileAckReceived: (FileAckMessage) -> Unit = {},
    private val onFileCancelReceived: (FileCancelMessage) -> Unit = {},
    private val getRoomMeta: (() -> Pair<String, Boolean>)? = null,
    private val onRoomMetaSynced: (String, Boolean) -> Unit = { _, _ -> },
    private val onDeleteItemReceived: (DeleteItemMessage) -> Unit = {},
    private val onDeleteItemsReceived: (DeleteItemsMessage) -> Unit = {},
    private val getCapabilities: (() -> List<String>?)? = null,
    private val onP2pSignalReceived: (P2pSignalMessage) -> Unit = {}
) {
    private val backoffSec = intArrayOf(1, 2, 4, 8, 15, 30)
    private val exceptionHandler = CoroutineExceptionHandler { _, throwable ->
        AppLogger.error("WsClient", "Unhandled exception in WebSocket loop ($endpointUrl)", throwable)
        setState(WsClientState.Disconnected, throwable.message ?: "连接异常")
    }
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO + exceptionHandler)
    private val reassembler = ChunkReassembler()
    private val pingSeq = AtomicLong(0)
    private val pendingPongs = ConcurrentHashMap<Long, CompletableDeferred<Boolean>>()

    @Volatile
    private var pendingRoomsList: CompletableDeferred<List<LobbyRoomInfo>?>? = null

    @Volatile
    private var pendingRoomMetaResult: CompletableDeferred<RoomMetaResultMessage?>? = null

    @Volatile
    private var pendingRoomNameCheck: CompletableDeferred<CheckRoomNameResultMessage?>? = null

    @Volatile
    var publicRoomId: String? = null
        private set

    @Volatile
    var advertisedStunPort: Int? = null
        private set

    private val okHttp = OkHttpClient.Builder()
        .connectTimeout(if (isLanDirect) 5_000L else 12_000L, TimeUnit.MILLISECONDS)
        .writeTimeout(15_000L, TimeUnit.MILLISECONDS)
        .readTimeout(0, TimeUnit.MILLISECONDS)
        .pingInterval(if (isLanDirect) 15L else 25L, TimeUnit.SECONDS)
        .build()

    @Volatile
    var state: WsClientState = WsClientState.Disconnected
        private set

    @Volatile
    var lastError: String = ""
        private set

    @Volatile
    var peers: List<PeerInfo> = emptyList()
        private set

    @Volatile
    private var activeSocket: WebSocket? = null

    @Volatile
    private var currentSocket: WebSocket? = null

    @Volatile
    private var currentSessionDone: CompletableDeferred<String>? = null

    @Volatile
    private var wakeSignal: CompletableDeferred<Unit>? = null

    @Volatile
    private var lastInboundActivityMs: Long = 0L

    @Volatile
    private var lastBinarySendAtMs: Long = 0L

    @Volatile
    private var hasSentBinaryInSession: Boolean = false

    @Volatile
    private var heartbeatYieldPending: Boolean = false

    private var runJob: Job? = null

    private fun nowMonotonicMs(): Long = System.nanoTime() / 1_000_000L

    val isReady: Boolean get() = state == WsClientState.Ready && activeSocket != null

    fun start() {
        if (runJob != null) return
        runJob = scope.launch { runLoop() }
    }

    fun triggerImmediateReconnect(abortInFlightHandshake: Boolean = false) {
        if (state == WsClientState.AuthFailed) {
            setState(WsClientState.Reconnecting, "")
        }
        if (abortInFlightHandshake &&
            (state == WsClientState.Connecting || state == WsClientState.Authenticating)
        ) {
            currentSocket?.cancel()
            currentSessionDone?.complete(REASON_MANUAL_RECONNECT)
        }
        wakeSignal?.complete(Unit)
    }

    /** 仅当连接处于认证失败休眠或退避等待时立即唤醒重试，不打断已就绪或正在握手的连接。 */
    fun wakeIfNotReady() {
        if (state == WsClientState.AuthFailed || state == WsClientState.Reconnecting) {
            triggerImmediateReconnect(abortInFlightHandshake = false)
        }
    }

    fun forceResetConnection() {
        val oldActive = activeSocket
        val oldCurrent = currentSocket
        val oldDone = currentSessionDone
        activeSocket = null
        currentSocket = null
        val hadPeers = peers.isNotEmpty()
        peers = emptyList()
        cancelPendingRequests()
        clearPendingPongs()
        if (hadPeers) {
            onPeersChanged(emptyList())
        }
        if (state != WsClientState.Disconnected) {
            setState(WsClientState.Reconnecting, "")
        }
        oldActive?.cancel()
        if (oldCurrent !== oldActive) {
            oldCurrent?.cancel()
        }
        runCatching { okHttp.connectionPool.evictAll() }
        oldDone?.complete(REASON_NETWORK_RESET)
        wakeSignal?.complete(Unit)
    }

    fun sendEnvelope(
        envelope: EncryptedBlobEnvelope,
        excludeDeviceIds: List<String>? = null,
        isBackfill: Boolean = false
    ): Boolean {
        val ws = activeSocket ?: return false
        if (state != WsClientState.Ready) return false
        return try {
            val frames = BinaryChunkCodec.splitIntoFrames(envelope, excludeDeviceIds, isBackfill)
            for (f in frames) {
                if (!ws.send(f.toByteString())) return false
            }
            true
        } catch (_: Exception) {
            false
        }
    }

    fun sendControlJson(json: String): Boolean {
        val ws = activeSocket ?: return false
        return runCatching { ws.send(json) }.getOrDefault(false)
    }

    fun sendP2pSignal(signal: P2pSignalMessage): Boolean {
        val ws = activeSocket ?: return false
        if (state != WsClientState.Ready) return false
        return runCatching { ws.send(ProtocolJson.encode(signal)) }.getOrDefault(false)
    }

    suspend fun sendRoomMetaAndAwait(roomName: String, visibleInLobby: Boolean): RoomMetaResultMessage? {
        val ws = activeSocket ?: return null
        if (state != WsClientState.Ready) return null
        val deferred = CompletableDeferred<RoomMetaResultMessage?>()
        pendingRoomMetaResult?.complete(null)
        pendingRoomMetaResult = deferred
        val sent = runCatching {
            ws.send(ProtocolJson.encode(RoomMetaMessage(roomName = roomName, roomVisible = visibleInLobby)))
        }.getOrDefault(false)
        if (!sent) {
            if (pendingRoomMetaResult === deferred) pendingRoomMetaResult = null
            return null
        }
        return withTimeoutOrNull(5_000L) { deferred.await() }.also {
            if (pendingRoomMetaResult === deferred) pendingRoomMetaResult = null
        }
    }

    suspend fun checkRoomNameAvailable(roomName: String): CheckRoomNameResultMessage? {
        val ws = activeSocket ?: return null
        if (state != WsClientState.Ready) return null
        val deferred = CompletableDeferred<CheckRoomNameResultMessage?>()
        pendingRoomNameCheck?.complete(null)
        pendingRoomNameCheck = deferred
        val sent = runCatching {
            ws.send(ProtocolJson.encode(CheckRoomNameMessage(roomName = roomName)))
        }.getOrDefault(false)
        if (!sent) {
            if (pendingRoomNameCheck === deferred) pendingRoomNameCheck = null
            return null
        }
        return withTimeoutOrNull(5_000L) { deferred.await() }.also {
            if (pendingRoomNameCheck === deferred) pendingRoomNameCheck = null
        }
    }

    suspend fun requestRoomsList(): List<LobbyRoomInfo>? {
        val ws = activeSocket ?: return null
        if (state != WsClientState.Ready) return null
        val deferred = CompletableDeferred<List<LobbyRoomInfo>?>()
        pendingRoomsList?.complete(null)
        pendingRoomsList = deferred
        val sent = runCatching { ws.send(ProtocolJson.encode(ListRoomsMessage())) }.getOrDefault(false)
        if (!sent) {
            if (pendingRoomsList === deferred) pendingRoomsList = null
            return null
        }
        return withTimeoutOrNull(6_000L) { deferred.await() }.also {
            if (pendingRoomsList === deferred) pendingRoomsList = null
        }
    }

    suspend fun sendBinaryWithBackpressure(frame: ByteArray): Boolean {
        val ws = activeSocket ?: return false
        if (state != WsClientState.Ready) return false

        val maxQueuedBytes = WsHeartbeatPolicy.maxBinaryQueueBytes(isLanDirect)
        val startMs = nowMonotonicMs()
        while (ws.queueSize() >= maxQueuedBytes || heartbeatYieldPending) {
            if (activeSocket !== ws || state != WsClientState.Ready) return false
            if (nowMonotonicMs() - startMs > ProtocolConstants.FILE_STREAM_ACK_TIMEOUT_MS) return false
            delay(10L)
        }
        val sent = runCatching { ws.send(frame.toByteString()) }.getOrDefault(false)
        if (sent) {
            lastBinarySendAtMs = nowMonotonicMs()
            hasSentBinaryInSession = true
        }
        return sent
    }

    fun stop() {
        cancelPendingRequests()
        clearPendingPongs()
        activeSocket?.close(1000, "stop")
        currentSocket?.cancel()
        currentSessionDone?.complete(REASON_STOP)
        activeSocket = null
        currentSocket = null
        currentSessionDone = null
        scope.cancel()
        okHttp.dispatcher.executorService.shutdown()
        okHttp.connectionPool.evictAll()
    }

    private suspend fun runLoop() {
        var attempt = 0
        val handshakeTimeoutMs = if (isLanDirect) 8_000L else 15_000L
        while (scope.isActive) {
            if (state == WsClientState.AuthFailed) {
                val waitMs = if (isLanDirect) ProtocolConstants.LAN_AUTH_RETRY_INTERVAL_MS else Long.MAX_VALUE
                awaitWake(waitMs)
                if (!scope.isActive) break
                attempt = 0
                if (isLanDirect && state == WsClientState.AuthFailed) {
                    setState(WsClientState.Reconnecting, "")
                }
                continue
            }

            setState(WsClientState.Connecting, if (attempt == 0) "" else lastError)
            val sessionDone = CompletableDeferred<String>()
            val authCompleted = CompletableDeferred<Boolean>()
            currentSessionDone = sessionDone
            var heartbeatJob: Job? = null
            var expectedNonce: String? = null

            val transportTag = if (isLanDirect) "LAN" else "Relay"
            AppLogger.info("WsClient", "Connecting ($transportTag) to $endpointUrl (attempt=$attempt)")
            val request = runCatching { Request.Builder().url(endpointUrl).build() }.getOrElse { err ->
                AppLogger.error("WsClient", "Invalid WebSocket URL ($transportTag): '$endpointUrl'", err)
                currentSessionDone = null
                setState(WsClientState.Disconnected, "连接地址格式无效")
                return
            }
            val ws = okHttp.newWebSocket(request, object : WebSocketListener() {
                override fun onOpen(webSocket: WebSocket, response: Response) {
                    if (sessionDone.isCompleted) {
                        webSocket.cancel()
                        return
                    }
                    lastInboundActivityMs = nowMonotonicMs()
                    hasSentBinaryInSession = false
                    heartbeatYieldPending = false
                    AppLogger.info("WsClient", "WebSocket opened ($transportTag) to $endpointUrl; awaiting challenge")
                    setState(WsClientState.Authenticating, "")
                }

                override fun onMessage(webSocket: WebSocket, text: String) {
                    if (sessionDone.isCompleted) return
                    lastInboundActivityMs = nowMonotonicMs()
                    val type = ProtocolJson.peekType(text) ?: return
                    when (type) {
                        "challenge" -> {
                            runCatching {
                                val ch = ProtocolJson.decode<ChallengeMessage>(text)
                                expectedNonce = ch.nonce
                                val (latestId, latestTs) = getLatestLocalMeta()
                                val sig = SyncCrypto.computeClientAuthSignature(
                                    keys.authKey, ch.nonce, keys.groupId, deviceId, ProtocolConstants.PLATFORM_ANDROID
                                )
                                val relaySig = if (!isLanDirect && !relayToken.isNullOrBlank()) {
                                    SyncCrypto.computeRelayAuthSignature(
                                        relayToken, ch.nonce, keys.groupId, deviceId, ProtocolConstants.PLATFORM_ANDROID
                                    )
                                } else null
                                val meta = if (!isLanDirect) getRoomMeta?.invoke() else null
                                val capabilities = if (!isLanDirect) getCapabilities?.invoke() else null

                                val auth = AuthMessage(
                                    groupId = keys.groupId,
                                    deviceId = deviceId,
                                    deviceName = deviceName,
                                    platform = ProtocolConstants.PLATFORM_ANDROID,
                                    latestEventId = latestId,
                                    latestTs = latestTs,
                                    sig = sig,
                                    relaySig = relaySig,
                                    roomName = meta?.first,
                                    roomVisible = meta?.second,
                                    capabilities = capabilities
                                )
                                webSocket.send(ProtocolJson.encode(auth))
                            }.onFailure {
                                webSocket.close(1002, "bad_challenge")
                                sessionDone.complete(it.message ?: "握手解析失败")
                            }
                        }

                        "auth_err" -> {
                            val err = runCatching { ProtocolJson.decode<AuthErrorMessage>(text) }.getOrNull()
                            val msg = if (err != null) "${err.code}: ${err.message}" else "认证失败"
                            AppLogger.error("WsClient", "Auth rejected by $endpointUrl -> $msg")
                            authCompleted.complete(false)
                            setState(WsClientState.AuthFailed, msg)
                            webSocket.close(1008, "auth_err")
                            sessionDone.complete(msg)
                        }

                        "auth_ok" -> {
                            runCatching {
                                if (sessionDone.isCompleted) return
                                val ok = ProtocolJson.decode<AuthOkMessage>(text)
                                if (isLanDirect) {
                                    val nonce = expectedNonce ?: error("missing nonce")
                                    val srvId = ok.serverDeviceId ?: error("missing serverDeviceId")
                                    val srvSig = ok.serverSig ?: error("missing serverSig")
                                    val expected = SyncCrypto.computeServerAuthSignature(keys.authKey, nonce, keys.groupId, srvId)
                                    if (!SyncCrypto.verifyHexSignature(expected, srvSig)) {
                                        authCompleted.complete(false)
                                        setState(WsClientState.AuthFailed, "局域网对端密钥不匹配")
                                        webSocket.close(1008, "bad_srv_sig")
                                        sessionDone.complete("局域网对端密钥不匹配")
                                        return
                                    }
                                }
                                if (sessionDone.isCompleted) {
                                    webSocket.cancel()
                                    return
                                }

                                activeSocket = webSocket
                                authCompleted.complete(true)
                                reassembler.clear()
                                attempt = 0
                                publicRoomId = ok.publicRoomId
                                advertisedStunPort = ok.stunPort
                                peers = ok.peers
                                AppLogger.info(
                                    "WsClient",
                                    "Connected ($transportTag) to $endpointUrl, peers=${peers.size}" +
                                        if (ok.stunPort != null) ", stunPort=${ok.stunPort}" else ""
                                )
                                setState(WsClientState.Ready, "")
                                onPeersChanged(peers)
                                onAuthenticated(ok)

                                heartbeatJob = scope.launch { heartbeatLoop(webSocket, sessionDone) }
                            }.onFailure {
                                authCompleted.complete(false)
                                webSocket.close(1002, "auth_ok_err")
                                sessionDone.complete(it.message ?: "认证响应异常")
                            }
                        }

                        "peers" -> {
                            runCatching {
                                val msg = ProtocolJson.decode<PeersMessage>(text)
                                peers = msg.peers
                                onPeersChanged(peers)
                            }
                        }

                        "rooms_list" -> {
                            runCatching {
                                val msg = ProtocolJson.decode<RoomsListMessage>(text)
                                pendingRoomsList?.complete(msg.rooms)
                            }
                        }

                        "room_meta_res" -> {
                            runCatching {
                                val msg = ProtocolJson.decode<RoomMetaResultMessage>(text)
                                pendingRoomMetaResult?.complete(msg)
                            }
                        }

                        "check_room_name_res" -> {
                            runCatching {
                                val msg = ProtocolJson.decode<CheckRoomNameResultMessage>(text)
                                pendingRoomNameCheck?.complete(msg)
                            }
                        }

                        "room_meta" -> {
                            runCatching {
                                val msg = ProtocolJson.decode<RoomMetaMessage>(text)
                                if (msg.roomName.isNotBlank()) {
                                    onRoomMetaSynced(msg.roomName, msg.roomVisible)
                                }
                            }
                        }

                        "ping" -> {
                            runCatching {
                                val ping = ProtocolJson.decode<PingMessage>(text)
                                webSocket.send(ProtocolJson.encode(PongMessage(seq = ping.seq, ts = System.currentTimeMillis())))
                            }
                        }

                        "pong" -> {
                            runCatching {
                                val pong = ProtocolJson.decode<PongMessage>(text)
                                pendingPongs.remove(pong.seq)?.complete(true)
                            }
                        }

                        "ack" -> {
                            runCatching {
                                val ack = ProtocolJson.decode<AckMessage>(text)
                                onAckReceived(ack)
                            }
                        }

                        "delete_item" -> {
                            runCatching {
                                val del = ProtocolJson.decode<DeleteItemMessage>(text)
                                if (del.eventId.isNotBlank()) {
                                    onDeleteItemReceived(del)
                                }
                            }
                        }

                        "delete_items" -> {
                            runCatching {
                                val batch = ProtocolJson.decode<DeleteItemsMessage>(text)
                                if (batch.eventIds.isNotEmpty()) {
                                    onDeleteItemsReceived(batch)
                                }
                            }
                        }

                        "file_offer" -> {
                            runCatching {
                                val offer = ProtocolJson.decode<FileOfferMessage>(text)
                                FileStreamCodec.validateOffer(offer)
                                onFileOfferReceived(offer)
                            }
                        }

                        "file_ack" -> {
                            runCatching {
                                val ack = ProtocolJson.decode<FileAckMessage>(text)
                                onFileAckReceived(ack)
                            }
                        }

                        "file_done" -> {
                            runCatching {
                                val done = ProtocolJson.decode<FileDoneMessage>(text)
                                onFileDoneReceived(done)
                            }
                        }

                        "file_cancel" -> {
                            runCatching {
                                val cancel = ProtocolJson.decode<FileCancelMessage>(text)
                                onFileCancelReceived(cancel)
                            }
                        }

                        "p2p_signal" -> {
                            runCatching {
                                val signal = ProtocolJson.decode<P2pSignalMessage>(text)
                                onP2pSignalReceived(signal)
                            }
                        }
                    }
                }

                override fun onMessage(webSocket: WebSocket, bytes: ByteString) {
                    if (sessionDone.isCompleted) return
                    lastInboundActivityMs = nowMonotonicMs()
                    runCatching {
                        val raw = bytes.toByteArray()
                        if (raw.isNotEmpty() && raw[0] == ProtocolConstants.BINARY_FRAME_TYPE_FILE_CHUNK) {
                            val decodedFile = FileStreamCodec.decodeChunkFrame(raw)
                            onFileChunkReceived(decodedFile)
                            return
                        }
                        val completed = reassembler.addFrame(raw)
                        if (completed != null) {
                            onEnvelopeReceived(completed.envelope)
                        }
                    }
                }

                override fun onClosing(webSocket: WebSocket, code: Int, reason: String) {
                    authCompleted.complete(false)
                    webSocket.close(code, reason)
                    sessionDone.complete(reason.ifBlank { "连接已关闭 ($code)" })
                }

                override fun onClosed(webSocket: WebSocket, code: Int, reason: String) {
                    authCompleted.complete(false)
                    sessionDone.complete(reason.ifBlank { "连接已断开 ($code)" })
                }

                override fun onFailure(webSocket: WebSocket, t: Throwable, response: Response?) {
                    authCompleted.complete(false)
                    sessionDone.complete(t.message ?: t.javaClass.simpleName)
                }
            })
            currentSocket = ws

            val handshakeTimeoutJob = scope.launch {
                val ok = withTimeoutOrNull(handshakeTimeoutMs) { authCompleted.await() }
                if (ok == null && !sessionDone.isCompleted) {
                    AppLogger.warn("WsClient", "Handshake/auth timeout (${handshakeTimeoutMs}ms) ($transportTag) to $endpointUrl")
                    ws.cancel()
                    sessionDone.complete("连接握手超时")
                }
            }

            val reason = sessionDone.await()
            handshakeTimeoutJob.cancel()
            heartbeatJob?.cancel()
            heartbeatYieldPending = false
            hasSentBinaryInSession = false
            if (activeSocket === ws) activeSocket = null
            if (currentSocket === ws) currentSocket = null
            if (currentSessionDone === sessionDone) currentSessionDone = null
            advertisedStunPort = null
            if (peers.isNotEmpty()) {
                peers = emptyList()
                onPeersChanged(peers)
            }
            cancelPendingRequests()
            clearPendingPongs()
            onSessionDisconnected()
            ws.cancel()

            if (!scope.isActive || reason == REASON_STOP) break
            if (state == WsClientState.AuthFailed) continue
            if (reason == REASON_MANUAL_RECONNECT || reason == REASON_NETWORK_RESET) {
                attempt = 0
                continue
            }

            val delaySec = backoffSec[minOf(attempt, backoffSec.lastIndex)]
            attempt++
            AppLogger.warn("WsClient", "Connection ($transportTag) to $endpointUrl lost ($reason); retrying in ${delaySec}s")
            setState(WsClientState.Reconnecting, reason)
            awaitWake(delaySec * 1000L + Random.nextLong(50, 450))
        }
        setState(WsClientState.Disconnected, "")
    }

    companion object {
        private const val REASON_MANUAL_RECONNECT = "__manual_reconnect__"
        private const val REASON_NETWORK_RESET = "__network_reset__"
        private const val REASON_STOP = "__stop__"
    }

    private suspend fun heartbeatLoop(ws: WebSocket, sessionDone: CompletableDeferred<String>) {
        val intervalMs = if (isLanDirect) {
            ProtocolConstants.LAN_HEARTBEAT_INTERVAL_MS
        } else {
            ProtocolConstants.HEARTBEAT_INTERVAL_MS
        }
        while (scope.isActive && !sessionDone.isCompleted) {
            delay(intervalMs)
            if (sessionDone.isCompleted || activeSocket !== ws) break

            val startMs = nowMonotonicMs()
            val hadQueueBeforePing = ws.queueSize() > 0L
            val transferBusy = WsHeartbeatPolicy.isTransferBusy(
                queueSizeBytes = ws.queueSize(),
                lastBinarySendAtMs = lastBinarySendAtMs,
                hasSentBinary = hasSentBinaryInSession,
                nowMs = startMs,
                intervalMs = intervalMs
            )

            val seq = pingSeq.incrementAndGet()
            val pongWaiter = CompletableDeferred<Boolean>()
            pendingPongs[seq] = pongWaiter

            var sent = false
            var pingSentAtMs = startMs
            if (hadQueueBeforePing) {
                // 暂停继续向 OkHttp 队列塞入大文件二进制分片，避免应用层 ping 长期堵在队尾误触发超时
                heartbeatYieldPending = true
            }
            try {
                if (hadQueueBeforePing) {
                    while (scope.isActive && !sessionDone.isCompleted && activeSocket === ws && ws.queueSize() > 0L) {
                        if (nowMonotonicMs() - startMs >= WsHeartbeatPolicy.QUEUE_DRAIN_WAIT_MAX_MS) {
                            if (lastInboundActivityMs - startMs <= 0L) {
                                pendingPongs.remove(seq)
                                ws.cancel()
                                sessionDone.complete("发送队列阻塞超时，正在重连")
                                return
                            }
                            break
                        }
                        delay(WsHeartbeatPolicy.QUEUE_POLL_SLICE_MS)
                    }
                    if (sessionDone.isCompleted || activeSocket !== ws) {
                        pendingPongs.remove(seq)
                        return
                    }
                }

                pingSentAtMs = nowMonotonicMs()
                sent = runCatching {
                    ws.send(ProtocolJson.encode(PingMessage(seq = seq, ts = System.currentTimeMillis())))
                }.getOrDefault(false)
            } finally {
                heartbeatYieldPending = false
            }

            if (!sent) {
                pendingPongs.remove(seq)
                ws.cancel()
                sessionDone.complete("心跳发送失败")
                return
            }

            val pongTimeoutMs = WsHeartbeatPolicy.effectivePongTimeoutMs(transferBusy)
            val gotPong = withTimeoutOrNull(pongTimeoutMs) { pongWaiter.await() }
            pendingPongs.remove(seq)
            if (gotPong != true) {
                if (WsHeartbeatPolicy.shouldTreatInboundAsAlive(transferBusy, pingSentAtMs, lastInboundActivityMs)) {
                    AppLogger.info(
                        "WsClient",
                        "Heartbeat pong delayed during active transfer ($endpointUrl), but inbound traffic is healthy; keeping session."
                    )
                    continue
                }
                ws.cancel()
                sessionDone.complete("心跳超时，正在重连")
                return
            }
        }
    }

    private suspend fun awaitWake(timeoutMs: Long) {
        val signal = CompletableDeferred<Unit>()
        wakeSignal = signal
        if (timeoutMs == Long.MAX_VALUE) {
            signal.await()
        } else {
            withTimeoutOrNull(timeoutMs) { signal.await() }
        }
    }

    private fun cancelPendingRequests() {
        pendingRoomsList?.complete(null)
        pendingRoomsList = null
        pendingRoomMetaResult?.complete(null)
        pendingRoomMetaResult = null
        pendingRoomNameCheck?.complete(null)
        pendingRoomNameCheck = null
    }

    private fun clearPendingPongs() {
        for ((k, v) in pendingPongs) {
            if (pendingPongs.remove(k) != null) v.complete(false)
        }
    }

    private fun setState(newState: WsClientState, error: String) {
        state = newState
        lastError = error
        onStateChanged(newState, error)
    }
}
