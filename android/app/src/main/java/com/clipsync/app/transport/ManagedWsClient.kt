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
import com.clipsync.app.protocol.EncryptedBlobEnvelope
import com.clipsync.app.protocol.FileAckMessage
import com.clipsync.app.protocol.FileCancelMessage
import com.clipsync.app.protocol.FileDoneMessage
import com.clipsync.app.protocol.FileOfferMessage
import com.clipsync.app.protocol.FileStreamCodec
import com.clipsync.app.protocol.ListRoomsMessage
import com.clipsync.app.protocol.LobbyRoomInfo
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
    private val onRoomMetaSynced: (String, Boolean) -> Unit = { _, _ -> }
) {
    private val backoffSec = intArrayOf(1, 2, 4, 8, 15, 30)
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private val reassembler = ChunkReassembler()
    private val pingSeq = AtomicLong(0)
    private val pendingPongs = ConcurrentHashMap<Long, CompletableDeferred<Boolean>>()

    @Volatile
    private var pendingRoomsList: CompletableDeferred<List<LobbyRoomInfo>>? = null

    @Volatile
    private var pendingRoomMetaResult: CompletableDeferred<RoomMetaResultMessage>? = null

    @Volatile
    private var pendingRoomNameCheck: CompletableDeferred<CheckRoomNameResultMessage>? = null

    @Volatile
    var publicRoomId: String? = null
        private set

    private val okHttp = OkHttpClient.Builder()
        .connectTimeout(ProtocolConstants.CONNECT_TIMEOUT_MS, TimeUnit.MILLISECONDS)
        .readTimeout(0, TimeUnit.MILLISECONDS)
        .pingInterval(25, TimeUnit.SECONDS)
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
    private var wakeSignal: CompletableDeferred<Unit>? = null

    private var runJob: Job? = null

    val isReady: Boolean get() = state == WsClientState.Ready && activeSocket != null

    fun start() {
        if (runJob != null) return
        runJob = scope.launch { runLoop() }
    }

    fun triggerImmediateReconnect() {
        wakeSignal?.complete(Unit)
    }

    fun forceResetConnection() {
        activeSocket?.cancel()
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

    suspend fun sendRoomMetaAndAwait(roomName: String, visibleInLobby: Boolean): RoomMetaResultMessage? {
        val ws = activeSocket ?: return null
        if (state != WsClientState.Ready) return null
        val deferred = CompletableDeferred<RoomMetaResultMessage>()
        pendingRoomMetaResult?.cancel()
        pendingRoomMetaResult = deferred
        val sent = runCatching {
            ws.send(ProtocolJson.encode(RoomMetaMessage(roomName = roomName, roomVisible = visibleInLobby)))
        }.getOrDefault(false)
        if (!sent) {
            pendingRoomMetaResult = null
            return null
        }
        return withTimeoutOrNull(2_500L) { deferred.await() }.also {
            if (pendingRoomMetaResult === deferred) pendingRoomMetaResult = null
        }
    }

    suspend fun checkRoomNameAvailable(roomName: String): CheckRoomNameResultMessage? {
        val ws = activeSocket ?: return null
        if (state != WsClientState.Ready) return null
        val deferred = CompletableDeferred<CheckRoomNameResultMessage>()
        pendingRoomNameCheck?.cancel()
        pendingRoomNameCheck = deferred
        val sent = runCatching {
            ws.send(ProtocolJson.encode(CheckRoomNameMessage(roomName = roomName)))
        }.getOrDefault(false)
        if (!sent) {
            pendingRoomNameCheck = null
            return null
        }
        return withTimeoutOrNull(2_500L) { deferred.await() }.also {
            if (pendingRoomNameCheck === deferred) pendingRoomNameCheck = null
        }
    }

    suspend fun requestRoomsList(): List<LobbyRoomInfo>? {
        val ws = activeSocket ?: return null
        if (state != WsClientState.Ready) return null
        val deferred = CompletableDeferred<List<LobbyRoomInfo>>()
        pendingRoomsList?.cancel()
        pendingRoomsList = deferred
        val sent = runCatching { ws.send(ProtocolJson.encode(ListRoomsMessage())) }.getOrDefault(false)
        if (!sent) {
            pendingRoomsList = null
            return null
        }
        return withTimeoutOrNull(3_000L) { deferred.await() }.also {
            if (pendingRoomsList === deferred) pendingRoomsList = null
        }
    }

    suspend fun sendBinaryWithBackpressure(frame: ByteArray): Boolean {
        val ws = activeSocket ?: return false
        if (state != WsClientState.Ready) return false

        val maxQueuedBytes = 2L * 1024L * 1024L
        val deadline = System.currentTimeMillis() + ProtocolConstants.FILE_STREAM_ACK_TIMEOUT_MS
        while (ws.queueSize() >= maxQueuedBytes) {
            if (activeSocket !== ws || state != WsClientState.Ready) return false
            if (System.currentTimeMillis() > deadline) return false
            delay(10L)
        }
        return runCatching { ws.send(frame.toByteString()) }.getOrDefault(false)
    }

    fun stop() {
        activeSocket?.close(1000, "stop")
        activeSocket = null
        scope.cancel()
        okHttp.dispatcher.executorService.shutdown()
        okHttp.connectionPool.evictAll()
    }

    private suspend fun runLoop() {
        var attempt = 0
        while (scope.isActive) {
            if (state == WsClientState.AuthFailed) {
                awaitWake(Long.MAX_VALUE)
                attempt = 0
                continue
            }

            setState(WsClientState.Connecting, if (attempt == 0) "" else lastError)
            val sessionDone = CompletableDeferred<String>()
            var heartbeatJob: Job? = null
            var expectedNonce: String? = null

            val request = Request.Builder().url(endpointUrl).build()
            val ws = okHttp.newWebSocket(request, object : WebSocketListener() {
                override fun onOpen(webSocket: WebSocket, response: Response) {
                    setState(WsClientState.Authenticating, "")
                }

                override fun onMessage(webSocket: WebSocket, text: String) {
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
                                    roomVisible = meta?.second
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
                            setState(WsClientState.AuthFailed, msg)
                            webSocket.close(1008, "auth_err")
                            sessionDone.complete(msg)
                        }

                        "auth_ok" -> {
                            runCatching {
                                val ok = ProtocolJson.decode<AuthOkMessage>(text)
                                if (isLanDirect) {
                                    val nonce = expectedNonce ?: error("missing nonce")
                                    val srvId = ok.serverDeviceId ?: error("missing serverDeviceId")
                                    val srvSig = ok.serverSig ?: error("missing serverSig")
                                    val expected = SyncCrypto.computeServerAuthSignature(keys.authKey, nonce, keys.groupId, srvId)
                                    if (!SyncCrypto.verifyHexSignature(expected, srvSig)) {
                                        setState(WsClientState.AuthFailed, "局域网对端密钥不匹配")
                                        webSocket.close(1008, "bad_srv_sig")
                                        sessionDone.complete("局域网对端密钥不匹配")
                                        return
                                    }
                                }

                                activeSocket = webSocket
                                reassembler.clear()
                                attempt = 0
                                publicRoomId = ok.publicRoomId
                                peers = ok.peers
                                AppLogger.info("WsClient", "Connected (${if (isLanDirect) "LAN" else "Relay"}) to $endpointUrl, peers=${peers.size}")
                                setState(WsClientState.Ready, "")
                                onPeersChanged(peers)
                                onAuthenticated(ok)

                                heartbeatJob = scope.launch { heartbeatLoop(webSocket, sessionDone) }
                            }.onFailure {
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
                    }
                }

                override fun onMessage(webSocket: WebSocket, bytes: ByteString) {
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
                    webSocket.close(code, reason)
                    sessionDone.complete(reason.ifBlank { "连接已关闭 ($code)" })
                }

                override fun onClosed(webSocket: WebSocket, code: Int, reason: String) {
                    sessionDone.complete(reason.ifBlank { "连接已断开 ($code)" })
                }

                override fun onFailure(webSocket: WebSocket, t: Throwable, response: Response?) {
                    sessionDone.complete(t.message ?: t.javaClass.simpleName)
                }
            })

            val reason = sessionDone.await()
            heartbeatJob?.cancel()
            activeSocket = null
            peers = emptyList()
            onPeersChanged(peers)
            clearPendingPongs()
            onSessionDisconnected()
            ws.cancel()

            if (!scope.isActive) break
            if (state == WsClientState.AuthFailed) continue

            val delaySec = backoffSec[minOf(attempt, backoffSec.lastIndex)]
            attempt++
            AppLogger.warn("WsClient", "Connection (${if (isLanDirect) "LAN" else "Relay"}) to $endpointUrl lost ($reason); retrying in ${delaySec}s")
            setState(WsClientState.Reconnecting, reason)
            awaitWake(delaySec * 1000L + Random.nextLong(50, 450))
        }
        setState(WsClientState.Disconnected, "")
    }

    private suspend fun heartbeatLoop(ws: WebSocket, sessionDone: CompletableDeferred<String>) {
        while (scope.isActive && !sessionDone.isCompleted) {
            delay(ProtocolConstants.HEARTBEAT_INTERVAL_MS)
            if (sessionDone.isCompleted) break

            val seq = pingSeq.incrementAndGet()
            val pongWaiter = CompletableDeferred<Boolean>()
            pendingPongs[seq] = pongWaiter

            val sent = runCatching {
                ws.send(ProtocolJson.encode(PingMessage(seq = seq, ts = System.currentTimeMillis())))
            }.getOrDefault(false)

            if (!sent) {
                pendingPongs.remove(seq)
                ws.cancel()
                sessionDone.complete("心跳发送失败")
                return
            }

            val gotPong = withTimeoutOrNull(ProtocolConstants.PONG_TIMEOUT_MS) { pongWaiter.await() }
            pendingPongs.remove(seq)
            if (gotPong != true) {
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
