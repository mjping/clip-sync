package com.clipsync.app.transport

import com.clipsync.app.protocol.P2pDataChannelCodec
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.Inet4Address
import java.net.InetAddress
import java.security.SecureRandom
import java.util.zip.CRC32

/**
 * 基于 RFC 5389 UDP Binding 探测的 STUN 优先级选择器。
 * 用于规避 libdatachannel 内部对多 STUN 随机打乱且无失败回退的问题：
 * 按候选优先级并发探测（给予第 0 项短暂优先窗口），只返回单个已确认存活的 STUN 地址并缓存结果。
 */
class StunServerSelector(
    private val probeFunc: suspend (String) -> Boolean = ::probeUdpStun,
    private val primaryGraceMs: Long = DEFAULT_PRIMARY_GRACE_MS,
    private val probeTimeoutMs: Long = DEFAULT_PROBE_TIMEOUT_MS,
    private val cacheTtlMs: Long = DEFAULT_CACHE_TTL_MS
) {
    private val cacheGate = Any()
    private var cachedKey: String? = null
    private var cachedWinner: String? = null
    private var cachedAtMs: Long = 0L

    /**
     * 同步读取未过期的优先 STUN 缓存；命中时返回单元素列表，未命中返回 null。
     */
    fun getCached(candidates: List<String>): List<String>? {
        if (candidates.size <= 1) return candidates
        val key = buildCacheKey(candidates)
        val now = System.currentTimeMillis()
        synchronized(cacheGate) {
            val winner = cachedWinner
            if (winner != null && cachedKey == key && now - cachedAtMs < cacheTtlMs) {
                return listOf(winner)
            }
        }
        return null
    }

    /**
     * 清空已缓存的 STUN 探测结果（用于网络切换或中转配置变更后重新择优）。
     */
    fun invalidate() {
        synchronized(cacheGate) {
            cachedKey = null
            cachedWinner = null
            cachedAtMs = 0L
        }
    }

    /**
     * 按优先级并发探测候选 STUN，返回单个已确认存活的 STUN 地址（全部超时时回退返回第 0 项且不写缓存）。
     */
    suspend fun select(candidates: List<String>): List<String> {
        if (candidates.size <= 1) return candidates
        getCached(candidates)?.let { return it }

        val key = buildCacheKey(candidates)
        val count = candidates.size
        val results = IntArray(count) // 0=pending, 1=ok, -1=failed
        val winnerDeferred = CompletableDeferred<String?>()
        val stateGate = Any()
        var graceElapsed = primaryGraceMs <= 0L
        var remaining = count

        fun tryResolveLocked() {
            if (results[0] == 1) {
                winnerDeferred.complete(candidates[0])
                return
            }
            if (results[0] == -1 || graceElapsed) {
                for (i in 0 until count) {
                    if (results[i] == 1) {
                        winnerDeferred.complete(candidates[i])
                        return
                    }
                }
            }
            if (remaining <= 0) {
                winnerDeferred.complete(null)
            }
        }

        val probeScope = CoroutineScope(Dispatchers.IO + SupervisorJob())
        val callerCancelHandle = currentCoroutineContext()[Job]?.invokeOnCompletion {
            probeScope.cancel()
        }
        val winner: String? = try {
            for (i in 0 until count) {
                val uri = candidates[i]
                probeScope.launch {
                    val ok = try {
                        probeFunc(uri)
                    } catch (ce: CancellationException) {
                        throw ce
                    } catch (_: Throwable) {
                        false
                    }
                    synchronized(stateGate) {
                        results[i] = if (ok) 1 else -1
                        remaining--
                        tryResolveLocked()
                    }
                }
            }

            if (primaryGraceMs > 0L) {
                probeScope.launch {
                    delay(primaryGraceMs)
                    synchronized(stateGate) {
                        graceElapsed = true
                        tryResolveLocked()
                    }
                }
            }

            val awaited = withTimeoutOrNull(probeTimeoutMs) { winnerDeferred.await() }
            awaited ?: synchronized(stateGate) {
                (0 until count).firstOrNull { results[it] == 1 }?.let { candidates[it] }
            }
        } finally {
            callerCancelHandle?.dispose()
            probeScope.cancel()
        }

        if (!winner.isNullOrBlank()) {
            synchronized(cacheGate) {
                cachedKey = key
                cachedWinner = winner
                cachedAtMs = System.currentTimeMillis()
            }
            return listOf(winner)
        }

        return listOf(candidates[0])
    }

    private fun buildCacheKey(candidates: List<String>): String = candidates.joinToString("|")

    companion object {
        const val DEFAULT_PRIMARY_GRACE_MS = 350L
        const val DEFAULT_PROBE_TIMEOUT_MS = 1_200L
        const val DEFAULT_CACHE_TTL_MS = 300_000L

        private const val STUN_HEADER_BYTES = 20
        private const val STUN_FINGERPRINT_XOR = 0x5354554EL
        private val SOFTWARE_LIBJUICE = byteArrayOf(
            0x80.toByte(), 0x22, 0x00, 0x08,
            'l'.code.toByte(), 'i'.code.toByte(), 'b'.code.toByte(), 'j'.code.toByte(),
            'u'.code.toByte(), 'i'.code.toByte(), 'c'.code.toByte(), 'e'.code.toByte()
        )
        private val rng = SecureRandom()

        suspend fun probeUdpStun(stunUri: String): Boolean = withContext(Dispatchers.IO) {
            val (host, port) = P2pDataChannelCodec.parseStunHostPort(stunUri) ?: return@withContext false
            val targetAddr = try {
                val all = InetAddress.getAllByName(host)
                all.firstOrNull { it is Inet4Address } ?: all.firstOrNull()
            } catch (_: Throwable) {
                null
            } ?: return@withContext false

            val txId = ByteArray(12).also { rng.nextBytes(it) }
            val request = buildBindingRequest(txId)

            val socket = DatagramSocket()
            val cancelHandle = currentCoroutineContext()[Job]?.invokeOnCompletion {
                runCatching { socket.close() }
            }
            try {
                socket.soTimeout = DEFAULT_PROBE_TIMEOUT_MS.toInt()
                socket.send(DatagramPacket(request, request.size, targetAddr, port))
                val recvBuf = ByteArray(256)
                val packet = DatagramPacket(recvBuf, recvBuf.size)
                socket.receive(packet)
                isValidBindingSuccessResponse(recvBuf, packet.length, txId)
            } catch (_: Throwable) {
                false
            } finally {
                cancelHandle?.dispose()
                runCatching { socket.close() }
            }
        }

        /**
         * 构造与 libjuice 一致的 RFC 5389 STUN Binding Request（含 SOFTWARE="libjuice" 与 FINGERPRINT 属性），
         * 防止仅接受 20B 裸请求但丢弃带 FINGERPRINT 请求的 STUN 节点（如 stun.hitv.com）被误判可用。
         */
        internal fun buildBindingRequest(txId: ByteArray): ByteArray {
            val bodyBytes = SOFTWARE_LIBJUICE.size + 8 // SOFTWARE(12B) + FINGERPRINT(8B)
            val req = ByteArray(STUN_HEADER_BYTES + bodyBytes)
            req[0] = 0x00
            req[1] = 0x01
            req[2] = ((bodyBytes ushr 8) and 0xFF).toByte()
            req[3] = (bodyBytes and 0xFF).toByte()
            req[4] = 0x21
            req[5] = 0x12
            req[6] = 0xA4.toByte()
            req[7] = 0x42
            System.arraycopy(txId, 0, req, 8, 12)
            System.arraycopy(SOFTWARE_LIBJUICE, 0, req, STUN_HEADER_BYTES, SOFTWARE_LIBJUICE.size)

            val fpOffset = STUN_HEADER_BYTES + SOFTWARE_LIBJUICE.size
            val crc = CRC32().apply { update(req, 0, fpOffset) }.value xor STUN_FINGERPRINT_XOR
            req[fpOffset] = 0x80.toByte()
            req[fpOffset + 1] = 0x28
            req[fpOffset + 2] = 0x00
            req[fpOffset + 3] = 0x04
            req[fpOffset + 4] = ((crc ushr 24) and 0xFFL).toByte()
            req[fpOffset + 5] = ((crc ushr 16) and 0xFFL).toByte()
            req[fpOffset + 6] = ((crc ushr 8) and 0xFFL).toByte()
            req[fpOffset + 7] = (crc and 0xFFL).toByte()
            return req
        }

        internal fun isValidBindingSuccessResponse(
            response: ByteArray,
            length: Int,
            expectedTxId: ByteArray
        ): Boolean {
            if (length < STUN_HEADER_BYTES || expectedTxId.size != 12) return false
            if (response[0] != 0x01.toByte() || response[1] != 0x01.toByte()) return false
            if (response[4] != 0x21.toByte() ||
                response[5] != 0x12.toByte() ||
                response[6] != 0xA4.toByte() ||
                response[7] != 0x42.toByte()
            ) return false
            for (i in 0 until 12) {
                if (response[8 + i] != expectedTxId[i]) return false
            }
            return true
        }
    }
}
