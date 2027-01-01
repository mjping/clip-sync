package com.clipsync.app.protocol

import java.io.IOException
import java.net.URI
import java.nio.charset.StandardCharsets

/**
 * WebRTC DataChannel 子分包消息类型。
 */
enum class P2pFrameType(val code: Byte) {
    TEXT_CONTROL(0x01),
    BINARY_FILE_CHUNK(0x02),
    KEEPALIVE_PING(0x03),
    KEEPALIVE_PONG(0x04);

    companion object {
        fun fromCode(code: Byte): P2pFrameType? = entries.firstOrNull { it.code == code }
    }
}

/**
 * 从 DataChannel 子分包重组完成后的完整应用层消息。
 */
data class P2pDecodedMessage(
    val type: P2pFrameType,
    val messageId: Long,
    val payload: ByteArray
) {
    fun asUtf8Text(): String = String(payload, StandardCharsets.UTF_8)
}

/**
 * WebRTC DataChannel 32 KiB 子分包编解码器与 STUN 列表解析器。
 * 帧格式：[1B type][4B uint32 messageId][2B uint16 partIndex][2B uint16 totalParts][payload]
 */
object P2pDataChannelCodec {
    const val HEADER_BYTES = 9
    const val MAX_PART_PAYLOAD_BYTES = ProtocolConstants.P2P_SUB_FRAME_PAYLOAD_BYTES
    const val MAX_MESSAGE_BYTES = ProtocolConstants.MAX_WS_FRAME_BYTES
    const val MAX_PARTS_PER_MESSAGE = 64

    fun splitMessage(
        type: P2pFrameType,
        messageId: Long,
        payload: ByteArray,
        maxPartPayloadBytes: Int = MAX_PART_PAYLOAD_BYTES
    ): List<ByteArray> {
        require(maxPartPayloadBytes in 1..MAX_PART_PAYLOAD_BYTES) {
            "Invalid maxPartPayloadBytes: $maxPartPayloadBytes"
        }
        require(payload.size <= MAX_MESSAGE_BYTES) {
            "P2P message exceeds $MAX_MESSAGE_BYTES bytes."
        }

        val totalParts = if (payload.isEmpty()) 1 else (payload.size + maxPartPayloadBytes - 1) / maxPartPayloadBytes
        require(totalParts <= MAX_PARTS_PER_MESSAGE) {
            "P2P message splits into too many parts ($totalParts)."
        }

        val frames = ArrayList<ByteArray>(totalParts)
        val msgIdBits = messageId and 0xFFFFFFFFL
        for (i in 0 until totalParts) {
            val offset = i * maxPartPayloadBytes
            val len = if (payload.isEmpty()) 0 else minOf(maxPartPayloadBytes, payload.size - offset)
            val frame = ByteArray(HEADER_BYTES + len)
            frame[0] = type.code
            frame[1] = ((msgIdBits ushr 24) and 0xFFL).toByte()
            frame[2] = ((msgIdBits ushr 16) and 0xFFL).toByte()
            frame[3] = ((msgIdBits ushr 8) and 0xFFL).toByte()
            frame[4] = (msgIdBits and 0xFFL).toByte()
            frame[5] = ((i ushr 8) and 0xFF).toByte()
            frame[6] = (i and 0xFF).toByte()
            frame[7] = ((totalParts ushr 8) and 0xFF).toByte()
            frame[8] = (totalParts and 0xFF).toByte()
            if (len > 0) {
                System.arraycopy(payload, offset, frame, HEADER_BYTES, len)
            }
            frames.add(frame)
        }
        return frames
    }

    fun splitText(
        messageId: Long,
        utf8Text: String,
        maxPartPayloadBytes: Int = MAX_PART_PAYLOAD_BYTES
    ): List<ByteArray> = splitMessage(
        P2pFrameType.TEXT_CONTROL,
        messageId,
        utf8Text.toByteArray(StandardCharsets.UTF_8),
        maxPartPayloadBytes
    )

    fun encodeKeepalive(type: P2pFrameType, messageId: Long, timestampMs: Long): ByteArray {
        require(type == P2pFrameType.KEEPALIVE_PING || type == P2pFrameType.KEEPALIVE_PONG) {
            "Invalid keepalive type: $type"
        }
        val payload = ByteArray(8)
        for (i in 0 until 8) {
            payload[i] = ((timestampMs ushr ((7 - i) * 8)) and 0xFFL).toByte()
        }
        return splitMessage(type, messageId, payload)[0]
    }

    fun decodeKeepaliveTimestamp(payload: ByteArray): Long {
        if (payload.size != 8) throw IOException("Invalid keepalive payload length: ${payload.size}")
        var value = 0L
        for (i in 0 until 8) {
            value = (value shl 8) or (payload[i].toLong() and 0xFFL)
        }
        return value
    }

    /**
     * 解析并规范化 STUN 服务器列表，支持逗号/分号/空白分隔及省略 stun: 前缀或端口的写法。
     */
    fun resolveStunServers(customRaw: String?, relayUrl: String?, relayStunPort: Int?): List<String> {
        val result = ArrayList<String>()
        val seen = LinkedHashSet<String>()

        fun tryAdd(normalized: String?) {
            if (!normalized.isNullOrBlank() && result.size < 6 && seen.add(normalized.lowercase())) {
                result.add(normalized)
            }
        }

        var hasCustom = false
        if (!customRaw.isNullOrBlank()) {
            val tokens = customRaw.split(Regex("[,;\\s]+"))
            for (token in tokens) {
                val normalized = normalizeStunUri(token)
                if (normalized != null) {
                    hasCustom = true
                    tryAdd(normalized)
                }
            }
        }

        if (!relayUrl.isNullOrBlank() && relayStunPort != null && relayStunPort in 1..65535) {
            val host = runCatching { URI(relayUrl).host }.getOrNull()
            if (!host.isNullOrBlank()) {
                val formattedHost = if (host.contains(':') && !host.startsWith('[')) "[$host]" else host
                tryAdd("stun:${formattedHost.lowercase()}:$relayStunPort")
            }
        }

        if (!hasCustom) {
            for (fallback in ProtocolConstants.DEFAULT_STUN_SERVERS) {
                tryAdd(fallback)
            }
        }

        return result
    }

    fun normalizeStunUri(raw: String?): String? {
        if (raw.isNullOrBlank()) return null
        var trimmed = raw.trim()
        when {
            trimmed.startsWith("stun://", ignoreCase = true) -> trimmed = trimmed.substring(7)
            trimmed.startsWith("stun:", ignoreCase = true) -> trimmed = trimmed.substring(5)
            trimmed.contains("://") -> return null
        }
        trimmed = trimmed.trim().trimEnd('/')
        if (trimmed.isEmpty()) return null
        if (trimmed.any { it.isWhitespace() || it == '/' || it == '?' || it == '#' || it == '@' }) {
            return null
        }

        val host: String
        var port = ProtocolConstants.DEFAULT_STUN_PORT
        if (trimmed.startsWith('[')) {
            val closeIdx = trimmed.indexOf(']')
            if (closeIdx <= 1) return null
            host = trimmed.substring(0, closeIdx + 1)
            if (closeIdx + 1 < trimmed.length) {
                if (trimmed[closeIdx + 1] != ':') return null
                port = trimmed.substring(closeIdx + 2).toIntOrNull() ?: return null
                if (port !in 1..65535) return null
            }
        } else {
            val firstColon = trimmed.indexOf(':')
            val lastColon = trimmed.lastIndexOf(':')
            if (firstColon > 0 && firstColon == lastColon) {
                host = trimmed.substring(0, firstColon)
                port = trimmed.substring(firstColon + 1).toIntOrNull() ?: return null
                if (port !in 1..65535) return null
            } else if (firstColon != lastColon) {
                host = "[$trimmed]"
            } else {
                host = trimmed
            }
        }

        if (host.isBlank()) return null
        return "stun:${host.lowercase()}:$port"
    }

    /**
     * 从规范化（或原始）STUN URI 中解析裸主机名（去除 IPv6 方括号）与端口号。
     */
    fun parseStunHostPort(rawOrNormalized: String?): Pair<String, Int>? {
        val normalized = normalizeStunUri(rawOrNormalized) ?: return null
        val body = normalized.substring(5) // strip "stun:"
        return if (body.startsWith('[')) {
            val closeIdx = body.indexOf(']')
            if (closeIdx <= 1 || closeIdx + 2 >= body.length || body[closeIdx + 1] != ':') return null
            val host = body.substring(1, closeIdx)
            val port = body.substring(closeIdx + 2).toIntOrNull() ?: return null
            if (port in 1..65535) host to port else null
        } else {
            val colonIdx = body.lastIndexOf(':')
            if (colonIdx <= 0 || colonIdx + 1 >= body.length) return null
            val host = body.substring(0, colonIdx)
            val port = body.substring(colonIdx + 1).toIntOrNull() ?: return null
            if (port in 1..65535) host to port else null
        }
    }
}

/**
 * 有界内存的 DataChannel 子分包重组器（非线程安全，单通道接收串行调用）。
 */
class P2pFrameReassembler {
    private class PartialEntry(
        val type: P2pFrameType,
        val totalParts: Int
    ) {
        val parts = arrayOfNulls<ByteArray>(totalParts)
        var receivedCount = 0
        var accumulatedBytes = 0
        var lastUpdatedMs = System.currentTimeMillis()
    }

    private val inFlight = LinkedHashMap<Long, PartialEntry>()

    fun addSubFrame(frame: ByteArray): P2pDecodedMessage? {
        if (frame.size < P2pDataChannelCodec.HEADER_BYTES) {
            throw IOException("P2P sub-frame too short.")
        }
        val type = P2pFrameType.fromCode(frame[0])
            ?: throw IOException("Unknown P2P sub-frame type: 0x${(frame[0].toInt() and 0xFF).toString(16)}")

        val messageId = ((frame[1].toLong() and 0xFFL) shl 24) or
            ((frame[2].toLong() and 0xFFL) shl 16) or
            ((frame[3].toLong() and 0xFFL) shl 8) or
            (frame[4].toLong() and 0xFFL)
        val partIndex = ((frame[5].toInt() and 0xFF) shl 8) or (frame[6].toInt() and 0xFF)
        val totalParts = ((frame[7].toInt() and 0xFF) shl 8) or (frame[8].toInt() and 0xFF)

        if (totalParts == 0 || totalParts > P2pDataChannelCodec.MAX_PARTS_PER_MESSAGE) {
            throw IOException("Invalid P2P totalParts: $totalParts")
        }
        if (partIndex >= totalParts) {
            throw IOException("Invalid P2P partIndex $partIndex for totalParts $totalParts")
        }

        val payloadLen = frame.size - P2pDataChannelCodec.HEADER_BYTES
        if (payloadLen > P2pDataChannelCodec.MAX_PART_PAYLOAD_BYTES) {
            throw IOException("P2P sub-frame payload too large: $payloadLen")
        }

        if (totalParts == 1) {
            val payload = ByteArray(payloadLen)
            if (payloadLen > 0) {
                System.arraycopy(frame, P2pDataChannelCodec.HEADER_BYTES, payload, 0, payloadLen)
            }
            return P2pDecodedMessage(type, messageId, payload)
        }

        pruneStaleEntries()

        var entry = inFlight[messageId]
        if (entry == null) {
            if (inFlight.size >= MAX_IN_FLIGHT_MESSAGES) {
                val oldestKey = inFlight.entries.minByOrNull { it.value.lastUpdatedMs }?.key
                if (oldestKey != null) inFlight.remove(oldestKey)
            }
            entry = PartialEntry(type, totalParts)
            inFlight[messageId] = entry
        } else if (entry.type != type || entry.totalParts != totalParts) {
            inFlight.remove(messageId)
            throw IOException("Conflicting P2P sub-frame header for in-flight message.")
        }

        if (entry.parts[partIndex] == null) {
            val nextTotal = entry.accumulatedBytes + payloadLen
            if (nextTotal > P2pDataChannelCodec.MAX_MESSAGE_BYTES) {
                inFlight.remove(messageId)
                throw IOException("Reassembled P2P message exceeds ${P2pDataChannelCodec.MAX_MESSAGE_BYTES} bytes.")
            }
            val part = ByteArray(payloadLen)
            if (payloadLen > 0) {
                System.arraycopy(frame, P2pDataChannelCodec.HEADER_BYTES, part, 0, payloadLen)
            }
            entry.parts[partIndex] = part
            entry.accumulatedBytes = nextTotal
            entry.receivedCount++
            entry.lastUpdatedMs = System.currentTimeMillis()
        }

        if (entry.receivedCount < entry.totalParts) return null

        inFlight.remove(messageId)
        val combined = ByteArray(entry.accumulatedBytes)
        var pos = 0
        for (i in 0 until entry.totalParts) {
            val part = entry.parts[i]!!
            System.arraycopy(part, 0, combined, pos, part.size)
            pos += part.size
        }
        return P2pDecodedMessage(entry.type, messageId, combined)
    }

    fun clear() {
        inFlight.clear()
    }

    private fun pruneStaleEntries() {
        if (inFlight.isEmpty()) return
        val cutoff = System.currentTimeMillis() - STALE_ENTRY_TIMEOUT_MS
        val iter = inFlight.entries.iterator()
        while (iter.hasNext()) {
            if (iter.next().value.lastUpdatedMs < cutoff) {
                iter.remove()
            }
        }
    }

    companion object {
        private const val MAX_IN_FLIGHT_MESSAGES = 16
        private const val STALE_ENTRY_TIMEOUT_MS = 30_000L
    }
}
