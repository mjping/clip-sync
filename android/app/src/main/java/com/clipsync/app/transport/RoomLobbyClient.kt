package com.clipsync.app.transport

import com.clipsync.app.crypto.SyncCrypto
import com.clipsync.app.protocol.AuthErrorMessage
import com.clipsync.app.protocol.AuthMessage
import com.clipsync.app.protocol.AuthOkMessage
import com.clipsync.app.protocol.ChallengeMessage
import com.clipsync.app.protocol.ListRoomsMessage
import com.clipsync.app.protocol.LobbyRoomInfo
import com.clipsync.app.protocol.ProtocolConstants
import com.clipsync.app.protocol.ProtocolJson
import com.clipsync.app.protocol.RoomsListMessage
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.Response
import okhttp3.WebSocket
import okhttp3.WebSocketListener
import java.net.Proxy
import java.util.concurrent.TimeUnit

/**
 * 房间大厅短连接查询与密码预校验客户端（验密通过前不中断当前房间连接）。
 */
object RoomLobbyClient {

    data class LobbyFetchResult(
        val rooms: List<LobbyRoomInfo>,
        val supported: Boolean,
        val errorMessage: String? = null
    )

    data class PasswordVerifyResult(
        val success: Boolean,
        val errorMessage: String? = null
    )

    private val okHttp = OkHttpClient.Builder()
        .connectTimeout(10, TimeUnit.SECONDS)
        .writeTimeout(10, TimeUnit.SECONDS)
        .readTimeout(0, TimeUnit.MILLISECONDS)
        .build()

    private val okHttpDirect = okHttp.newBuilder()
        .proxy(Proxy.NO_PROXY)
        .build()

    private fun relayClient(bypassSystemProxy: Boolean): OkHttpClient =
        if (bypassSystemProxy) okHttpDirect else okHttp

    suspend fun fetchRelayRooms(
        relayUrl: String,
        relayToken: String?,
        bypassSystemProxy: Boolean = false
    ): LobbyFetchResult = withContext(Dispatchers.IO) {
        val result = CompletableDeferred<LobbyFetchResult>()
        val req = runCatching { Request.Builder().url(relayUrl).build() }.getOrElse {
            return@withContext LobbyFetchResult(emptyList(), false, "中转站地址无效")
        }

        val ws = relayClient(bypassSystemProxy).newWebSocket(req, object : WebSocketListener() {
            override fun onMessage(webSocket: WebSocket, text: String) {
                when (ProtocolJson.peekType(text)) {
                    "challenge" -> {
                        runCatching {
                            val ch = ProtocolJson.decode<ChallengeMessage>(text)
                            val relaySig = if (!relayToken.isNullOrBlank()) {
                                SyncCrypto.computeRelayAuthSignature(
                                    relayToken.trim(), ch.nonce, "lobby", "lobby", "lobby"
                                )
                            } else null
                            webSocket.send(ProtocolJson.encode(ListRoomsMessage(relaySig = relaySig)))
                        }.onFailure {
                            result.complete(LobbyFetchResult(emptyList(), false, "中转站握手失败"))
                            webSocket.close(1000, "err")
                        }
                    }

                    "rooms_list" -> {
                        val rooms = runCatching { ProtocolJson.decode<RoomsListMessage>(text).rooms }.getOrDefault(emptyList())
                        result.complete(LobbyFetchResult(rooms, true, null))
                        webSocket.close(1000, "done")
                    }

                    "auth_err" -> {
                        val err = runCatching { ProtocolJson.decode<AuthErrorMessage>(text) }.getOrNull()
                        if (err?.code == "PROTOCOL_ERROR") {
                            result.complete(LobbyFetchResult(emptyList(), false, "当前中转站版本暂不支持房间大厅"))
                        } else {
                            result.complete(LobbyFetchResult(emptyList(), true, mapAuthError(err)))
                        }
                        webSocket.close(1000, "err")
                    }
                }
            }

            override fun onFailure(webSocket: WebSocket, t: Throwable, response: Response?) {
                if (!result.isCompleted) {
                    result.complete(LobbyFetchResult(emptyList(), false, "连接中转站失败：${t.message ?: t.javaClass.simpleName}"))
                }
            }

            override fun onClosed(webSocket: WebSocket, code: Int, reason: String) {
                if (!result.isCompleted) {
                    result.complete(LobbyFetchResult(emptyList(), false, "当前中转站版本暂不支持房间大厅"))
                }
            }
        })

        val res = withTimeoutOrNull(12_000L) { result.await() }
        ws.cancel()
        res ?: LobbyFetchResult(emptyList(), false, "拉取中转房间列表超时")
    }

    suspend fun verifyRelayRoomPassword(
        relayUrl: String,
        relayToken: String?,
        expectedPublicRoomId: String,
        candidatePassword: String,
        deviceId: String,
        deviceName: String,
        bypassSystemProxy: Boolean = false
    ): PasswordVerifyResult = withContext(Dispatchers.IO) {
        val key = candidatePassword.trim()
        if (key.length < 8) return@withContext PasswordVerifyResult(false, "房间密码至少需要 8 位")
        val derived = runCatching { SyncCrypto.deriveKeys(key) }.getOrElse {
            return@withContext PasswordVerifyResult(false, "房间密码格式无效")
        }

        val result = CompletableDeferred<PasswordVerifyResult>()
        val req = runCatching { Request.Builder().url(relayUrl).build() }.getOrElse {
            return@withContext PasswordVerifyResult(false, "中转站地址无效")
        }

        val ws = relayClient(bypassSystemProxy).newWebSocket(req, object : WebSocketListener() {
            override fun onMessage(webSocket: WebSocket, text: String) {
                when (ProtocolJson.peekType(text)) {
                    "challenge" -> {
                        runCatching {
                            val ch = ProtocolJson.decode<ChallengeMessage>(text)
                            val verifyId = "$deviceId-verify"
                            val sig = SyncCrypto.computeClientAuthSignature(
                                derived.authKey, ch.nonce, derived.groupId, verifyId, ProtocolConstants.PLATFORM_ANDROID
                            )
                            val relaySig = if (!relayToken.isNullOrBlank()) {
                                SyncCrypto.computeRelayAuthSignature(
                                    relayToken.trim(), ch.nonce, derived.groupId, verifyId, ProtocolConstants.PLATFORM_ANDROID
                                )
                            } else null
                            webSocket.send(
                                ProtocolJson.encode(
                                    AuthMessage(
                                        groupId = derived.groupId,
                                        deviceId = verifyId,
                                        deviceName = deviceName,
                                        platform = ProtocolConstants.PLATFORM_ANDROID,
                                        sig = sig,
                                        relaySig = relaySig,
                                        expectedPublicRoomId = expectedPublicRoomId
                                    )
                                )
                            )
                        }.onFailure {
                            result.complete(PasswordVerifyResult(false, "中转站握手失败"))
                            webSocket.close(1000, "err")
                        }
                    }

                    "auth_ok" -> {
                        result.complete(PasswordVerifyResult(true, null))
                        webSocket.close(1000, "verified")
                    }

                    "auth_err" -> {
                        val err = runCatching { ProtocolJson.decode<AuthErrorMessage>(text) }.getOrNull()
                        result.complete(PasswordVerifyResult(false, mapAuthError(err)))
                        webSocket.close(1000, "rejected")
                    }
                }
            }

            override fun onFailure(webSocket: WebSocket, t: Throwable, response: Response?) {
                if (!result.isCompleted) {
                    result.complete(PasswordVerifyResult(false, "连接中转站失败：${t.message ?: t.javaClass.simpleName}"))
                }
            }

            override fun onClosed(webSocket: WebSocket, code: Int, reason: String) {
                if (!result.isCompleted) {
                    result.complete(PasswordVerifyResult(false, "连接已断开，请重试"))
                }
            }
        })

        val res = withTimeoutOrNull(12_000L) { result.await() }
        ws.cancel()
        res ?: PasswordVerifyResult(false, "连接中转站超时，请重试")
    }

    suspend fun verifyLanRoomPassword(
        host: String,
        wsPort: Int,
        candidatePassword: String,
        deviceId: String,
        deviceName: String
    ): PasswordVerifyResult = withContext(Dispatchers.IO) {
        val key = candidatePassword.trim()
        if (key.length < 8) return@withContext PasswordVerifyResult(false, "房间密码至少需要 8 位")
        val derived = runCatching { SyncCrypto.deriveKeys(key) }.getOrElse {
            return@withContext PasswordVerifyResult(false, "房间密码格式无效")
        }

        val result = CompletableDeferred<PasswordVerifyResult>()
        val url = "ws://$host:$wsPort/ws"
        val req = runCatching { Request.Builder().url(url).build() }.getOrElse {
            return@withContext PasswordVerifyResult(false, "局域网地址无效")
        }

        var expectedNonce: String? = null
        val ws = okHttp.newWebSocket(req, object : WebSocketListener() {
            override fun onMessage(webSocket: WebSocket, text: String) {
                when (ProtocolJson.peekType(text)) {
                    "challenge" -> {
                        runCatching {
                            val ch = ProtocolJson.decode<ChallengeMessage>(text)
                            expectedNonce = ch.nonce
                            val verifyId = "$deviceId-verify"
                            val sig = SyncCrypto.computeClientAuthSignature(
                                derived.authKey, ch.nonce, derived.groupId, verifyId, ProtocolConstants.PLATFORM_ANDROID
                            )
                            webSocket.send(
                                ProtocolJson.encode(
                                    AuthMessage(
                                        groupId = derived.groupId,
                                        deviceId = verifyId,
                                        deviceName = deviceName,
                                        platform = ProtocolConstants.PLATFORM_ANDROID,
                                        sig = sig
                                    )
                                )
                            )
                        }.onFailure {
                            result.complete(PasswordVerifyResult(false, "局域网握手失败"))
                            webSocket.close(1000, "err")
                        }
                    }

                    "auth_ok" -> {
                        val ok = runCatching { ProtocolJson.decode<AuthOkMessage>(text) }.getOrNull()
                        val nonce = expectedNonce
                        if (ok != null && nonce != null && !ok.serverDeviceId.isNullOrBlank() && !ok.serverSig.isNullOrBlank()) {
                            val expectedSrv = SyncCrypto.computeServerAuthSignature(
                                derived.authKey, nonce, derived.groupId, ok.serverDeviceId
                            )
                            if (SyncCrypto.verifyHexSignature(expectedSrv, ok.serverSig)) {
                                result.complete(PasswordVerifyResult(true, null))
                            } else {
                                result.complete(PasswordVerifyResult(false, "房间密码错误"))
                            }
                        } else {
                            result.complete(PasswordVerifyResult(false, "目标主机签名无效"))
                        }
                        webSocket.close(1000, "verified")
                    }

                    "auth_err" -> {
                        result.complete(PasswordVerifyResult(false, "房间密码错误"))
                        webSocket.close(1000, "rejected")
                    }
                }
            }

            override fun onFailure(webSocket: WebSocket, t: Throwable, response: Response?) {
                if (!result.isCompleted) {
                    result.complete(PasswordVerifyResult(false, "无法连接局域网主机：${t.message ?: t.javaClass.simpleName}"))
                }
            }

            override fun onClosed(webSocket: WebSocket, code: Int, reason: String) {
                if (!result.isCompleted) {
                    result.complete(PasswordVerifyResult(false, "房间密码错误"))
                }
            }
        })

        val res = withTimeoutOrNull(5_500L) { result.await() }
        ws.cancel()
        res ?: PasswordVerifyResult(false, "连接局域网主机超时")
    }

    private fun mapAuthError(err: AuthErrorMessage?): String = when (err?.code) {
        "ROOM_PASSWORD_INVALID" -> "房间密码错误"
        "ROOM_NOT_FOUND" -> "该房间已关闭或无人在线"
        "RATE_LIMITED" -> err.message.ifBlank { "密码尝试过于频繁，请稍后再试" }
        "INVALID_RELAY_TOKEN" -> "中转站门禁口令错误，请在系统设置中核对"
        "GROUP_NOT_ALLOWED" -> "该房间不在中转站白名单中"
        else -> err?.message?.takeIf { it.isNotBlank() } ?: "校验失败，请重试"
    }
}
