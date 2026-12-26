package com.clipsync.app.transport

import com.clipsync.app.crypto.SyncCrypto
import com.clipsync.app.protocol.ChallengeMessage
import com.clipsync.app.protocol.PairErrorMessage
import com.clipsync.app.protocol.PairOkMessage
import com.clipsync.app.protocol.PairRequestMessage
import com.clipsync.app.protocol.PairSecretsPayload
import com.clipsync.app.protocol.PairVerifyMessage
import com.clipsync.app.protocol.ProtocolConstants
import com.clipsync.app.protocol.ProtocolJson
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.withTimeout
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.Response
import okhttp3.WebSocket
import okhttp3.WebSocketListener
import java.io.IOException
import java.util.Base64
import java.util.concurrent.TimeUnit

object LanPairingClient {
    suspend fun pairWithHost(
        host: String,
        wsPort: Int,
        localDeviceId: String,
        localDeviceName: String,
        onSasCodeReady: (sasCode: String, serverName: String) -> Unit
    ): PairSecretsPayload {
        val client = OkHttpClient.Builder()
            .connectTimeout(ProtocolConstants.CONNECT_TIMEOUT_MS, TimeUnit.MILLISECONDS)
            .readTimeout(0, TimeUnit.MILLISECONDS)
            .build()

        val result = CompletableDeferred<PairSecretsPayload>()
        val clientKp = SyncCrypto.createPairingKeyPair()
        val clientPubSpki = SyncCrypto.exportPairingPublicKey(clientKp)

        var challengeNonce: String? = null
        var serverDeviceId: String? = null
        var serverPubSpki: ByteArray? = null
        var sharedSecret: ByteArray? = null

        val req = Request.Builder().url("ws://$host:$wsPort/ws").build()
        val ws = client.newWebSocket(req, object : WebSocketListener() {
            override fun onMessage(webSocket: WebSocket, text: String) {
                val type = ProtocolJson.peekType(text) ?: return
                runCatching {
                    when (type) {
                        "challenge" -> {
                            val ch = ProtocolJson.decode<ChallengeMessage>(text)
                            challengeNonce = ch.nonce
                            val pairReq = PairRequestMessage(
                                deviceId = localDeviceId,
                                deviceName = localDeviceName,
                                platform = ProtocolConstants.PLATFORM_ANDROID,
                                pubKey = Base64.getEncoder().encodeToString(clientPubSpki)
                            )
                            webSocket.send(ProtocolJson.encode(pairReq))
                        }

                        "pair_verify" -> {
                            val verify = ProtocolJson.decode<PairVerifyMessage>(text)
                            val nonce = challengeNonce ?: error("Missing challenge nonce")
                            val srvPub = Base64.getDecoder().decode(verify.pubKey)
                            val secret = SyncCrypto.derivePairingSharedSecret(clientKp, srvPub)
                            val sas = SyncCrypto.computePairingSasCode(secret, nonce, clientPubSpki, srvPub)
                            serverDeviceId = verify.serverDeviceId
                            serverPubSpki = srvPub
                            sharedSecret = secret
                            onSasCodeReady(sas, verify.serverDeviceName.ifBlank { verify.serverDeviceId })
                        }

                        "pair_ok" -> {
                            val ok = ProtocolJson.decode<PairOkMessage>(text)
                            val nonce = challengeNonce ?: error("Missing challenge nonce")
                            val srvId = serverDeviceId ?: error("Missing serverDeviceId")
                            val srvPub = serverPubSpki ?: error("Missing server public key")
                            val secret = sharedSecret ?: error("Missing ECDH shared secret")
                            val secrets = SyncCrypto.decryptPairSecrets(
                                sharedSecret = secret,
                                challengeNonce = nonce,
                                clientPubSpki = clientPubSpki,
                                serverPubSpki = srvPub,
                                clientDeviceId = localDeviceId,
                                serverDeviceId = srvId,
                                nonce = Base64.getDecoder().decode(ok.nonce),
                                ciphertextAndTag = Base64.getDecoder().decode(ok.encryptedPayload)
                            )
                            webSocket.close(1000, "paired")
                            result.complete(secrets)
                        }

                        "pair_err" -> {
                            val err = ProtocolJson.decode<PairErrorMessage>(text)
                            webSocket.close(1000, "pair_err")
                            result.completeExceptionally(
                                IllegalStateException(err.message.ifBlank { err.code })
                            )
                        }
                    }
                }.onFailure { err ->
                    webSocket.close(1002, "pair_fail")
                    result.completeExceptionally(err)
                }
            }

            override fun onClosed(webSocket: WebSocket, code: Int, reason: String) {
                if (!result.isCompleted) {
                    result.completeExceptionally(IOException("配对连接已关闭"))
                }
            }

            override fun onFailure(webSocket: WebSocket, t: Throwable, response: Response?) {
                if (!result.isCompleted) {
                    result.completeExceptionally(IOException(t.message ?: "无法连接到目标电脑"))
                }
            }
        })

        return try {
            withTimeout(65_000L) { result.await() }
        } catch (ce: CancellationException) {
            ws.cancel()
            throw ce
        } finally {
            ws.cancel()
            client.dispatcher.executorService.shutdown()
            client.connectionPool.evictAll()
        }
    }
}
