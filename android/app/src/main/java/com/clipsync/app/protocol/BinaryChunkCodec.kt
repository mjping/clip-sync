package com.clipsync.app.protocol

import java.io.IOException
import java.nio.charset.StandardCharsets
import java.util.Base64

data class DecodedChunkFrame(val header: ChunkHeader, val chunkData: ByteArray)
data class ReassembledTransfer(val envelope: EncryptedBlobEnvelope, val lastHeader: ChunkHeader)

object BinaryChunkCodec {
    fun splitIntoFrames(
        envelope: EncryptedBlobEnvelope,
        excludeDeviceIds: List<String>? = null,
        isBackfill: Boolean = false,
        chunkSize: Int = ProtocolConstants.CHUNK_SIZE_BYTES
    ): List<ByteArray> {
        require(chunkSize in 1..ProtocolConstants.CHUNK_SIZE_BYTES)
        val totalSize = envelope.ciphertextAndTag.size
        require(totalSize in 1..ProtocolConstants.MAX_ENCRYPTED_BLOB_BYTES)

        val totalChunks = (totalSize + chunkSize - 1) / chunkSize
        val nonceB64 = Base64.getEncoder().encodeToString(envelope.nonce)
        val frames = ArrayList<ByteArray>(totalChunks)

        for (i in 0 until totalChunks) {
            val offset = i * chunkSize
            val len = minOf(chunkSize, totalSize - offset)
            val header = ChunkHeader(
                eventId = envelope.eventId,
                senderId = envelope.senderId,
                ts = envelope.ts,
                kind = envelope.kind,
                totalSize = totalSize,
                chunkIndex = i,
                totalChunks = totalChunks,
                nonce = nonceB64,
                excludeDeviceIds = if (i == 0 && !excludeDeviceIds.isNullOrEmpty()) excludeDeviceIds else null,
                isBackfill = isBackfill
            )
            val headerBytes = ProtocolJson.encode(header).toByteArray(StandardCharsets.UTF_8)
            require(headerBytes.size <= 65535)

            val frame = ByteArray(1 + 2 + headerBytes.size + len)
            frame[0] = ProtocolConstants.BINARY_FRAME_TYPE_CLIP_CHUNK
            frame[1] = ((headerBytes.size ushr 8) and 0xFF).toByte()
            frame[2] = (headerBytes.size and 0xFF).toByte()
            System.arraycopy(headerBytes, 0, frame, 3, headerBytes.size)
            System.arraycopy(envelope.ciphertextAndTag, offset, frame, 3 + headerBytes.size, len)
            frames.add(frame)
        }

        return frames
    }

    fun decodeFrame(frame: ByteArray): DecodedChunkFrame {
        if (frame.size < 4) throw IOException("Binary frame too short.")
        if (frame[0] != ProtocolConstants.BINARY_FRAME_TYPE_CLIP_CHUNK) {
            throw IOException("Unsupported binary frame type: ${frame[0]}")
        }

        val headerLen = ((frame[1].toInt() and 0xFF) shl 8) or (frame[2].toInt() and 0xFF)
        if (3 + headerLen > frame.size) throw IOException("Header length out of bounds.")

        val headerJson = String(frame, 3, headerLen, StandardCharsets.UTF_8)
        val header = ProtocolJson.decode<ChunkHeader>(headerJson)
        validateHeader(header)

        val dataLen = frame.size - 3 - headerLen
        if (dataLen <= 0 || dataLen > ProtocolConstants.CHUNK_SIZE_BYTES) {
            throw IOException("Invalid chunk data size: $dataLen")
        }

        val chunkData = frame.copyOfRange(3 + headerLen, frame.size)
        return DecodedChunkFrame(header, chunkData)
    }

    private fun validateHeader(header: ChunkHeader) {
        if (header.eventId.isBlank() || header.senderId.isBlank()) throw IOException("Missing eventId/senderId.")
        if (!ProtocolConstants.isSupportedKind(header.kind)) throw IOException("Unsupported kind: ${header.kind}")
        if (header.totalSize <= 0 || header.totalSize > ProtocolConstants.MAX_ENCRYPTED_BLOB_BYTES) {
            throw IOException("totalSize out of bounds: ${header.totalSize}")
        }
        if (header.totalChunks <= 0 || header.totalChunks > ProtocolConstants.MAX_TOTAL_CHUNKS) {
            throw IOException("totalChunks out of bounds: ${header.totalChunks}")
        }
        if (header.chunkIndex < 0 || header.chunkIndex >= header.totalChunks) {
            throw IOException("chunkIndex out of bounds.")
        }
    }
}

class ChunkReassembler(
    private val maxConcurrent: Int = 8,
    private val timeoutMs: Long = ProtocolConstants.REASSEMBLY_TIMEOUT_MS
) {
    private val gate = Any()
    private val transfers = LinkedHashMap<String, PartialTransfer>()

    fun addFrame(frame: ByteArray, nowMs: Long = System.currentTimeMillis()): ReassembledTransfer? {
        val decoded = BinaryChunkCodec.decodeFrame(frame)
        return addChunk(decoded, nowMs)
    }

    fun addChunk(decoded: DecodedChunkFrame, nowMs: Long = System.currentTimeMillis()): ReassembledTransfer? {
        val header = decoded.header
        if (header.totalChunks == 1) {
            if (decoded.chunkData.size != header.totalSize) {
                throw IOException("Single-chunk length mismatch.")
            }
            val nonce = decodeNonce(header.nonce)
            return ReassembledTransfer(
                EncryptedBlobEnvelope(header.eventId, header.senderId, header.ts, header.kind, nonce, decoded.chunkData),
                header
            )
        }

        synchronized(gate) {
            pruneExpiredLocked(nowMs)
            val transfer = transfers[header.eventId] ?: run {
                if (transfers.size >= maxConcurrent) {
                    val oldestKey = transfers.entries.minByOrNull { it.value.updatedAtMs }?.key
                    if (oldestKey != null) transfers.remove(oldestKey)
                }
                PartialTransfer(header, decodeNonce(header.nonce), nowMs).also {
                    transfers[header.eventId] = it
                }
            }

            if (transfer.totalSize != header.totalSize ||
                transfer.totalChunks != header.totalChunks ||
                transfer.senderId != header.senderId
            ) {
                transfers.remove(header.eventId)
                throw IOException("Conflicting chunk metadata for eventId ${header.eventId}")
            }

            transfer.setChunk(header.chunkIndex, decoded.chunkData, nowMs)
            if (!transfer.isComplete) return null

            transfers.remove(header.eventId)
            val assembled = transfer.assemble()
            return ReassembledTransfer(
                EncryptedBlobEnvelope(transfer.eventId, transfer.senderId, transfer.ts, transfer.kind, transfer.nonce, assembled),
                header
            )
        }
    }

    fun clear() = synchronized(gate) { transfers.clear() }

    private fun pruneExpiredLocked(nowMs: Long) {
        val it = transfers.entries.iterator()
        while (it.hasNext()) {
            if (nowMs - it.next().value.updatedAtMs > timeoutMs) it.remove()
        }
    }

    private fun decodeNonce(b64: String): ByteArray {
        val bytes = Base64.getDecoder().decode(b64)
        if (bytes.size != 12) throw IOException("Invalid nonce length: ${bytes.size}")
        return bytes
    }

    private class PartialTransfer(
        first: ChunkHeader,
        val nonce: ByteArray,
        var updatedAtMs: Long
    ) {
        val eventId = first.eventId
        val senderId = first.senderId
        val ts = first.ts
        val kind = first.kind
        val totalSize = first.totalSize
        val totalChunks = first.totalChunks
        private val chunks = arrayOfNulls<ByteArray>(totalChunks)
        private var receivedCount = 0
        private var accumulatedBytes = 0

        val isComplete: Boolean get() = receivedCount == totalChunks

        fun setChunk(index: Int, data: ByteArray, nowMs: Long) {
            updatedAtMs = nowMs
            if (chunks[index] != null) return
            accumulatedBytes += data.size
            if (accumulatedBytes > totalSize) {
                throw IOException("Accumulated chunk bytes exceed totalSize.")
            }
            chunks[index] = data
            receivedCount++
        }

        fun assemble(): ByteArray {
            if (accumulatedBytes != totalSize) throw IOException("Reassembled size mismatch.")
            val result = ByteArray(totalSize)
            var offset = 0
            for (i in 0 until totalChunks) {
                val c = chunks[i] ?: throw IOException("Missing chunk $i")
                System.arraycopy(c, 0, result, offset, c.size)
                offset += c.size
            }
            return result
        }
    }
}
