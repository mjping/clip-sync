package com.clipsync.app.protocol

import com.clipsync.app.crypto.SyncCrypto
import java.io.IOException
import java.nio.ByteBuffer
import java.nio.channels.FileChannel
import java.nio.charset.StandardCharsets
import java.security.MessageDigest

data class DecodedFileChunkFrame(
    val header: FileChunkHeader,
    val ciphertextAndTag: ByteArray
)

object FileStreamCodec {
    const val MAX_ENCRYPTED_CHUNK_BYTES = ProtocolConstants.FILE_STREAM_CHUNK_SIZE_BYTES + 16

    fun encodeChunkFrame(header: FileChunkHeader, ciphertextAndTag: ByteArray): ByteArray {
        validateHeader(header)
        require(ciphertextAndTag.size in 17..MAX_ENCRYPTED_CHUNK_BYTES) {
            "Invalid encrypted file chunk size: ${ciphertextAndTag.size}"
        }

        val headerBytes = ProtocolJson.encode(header).toByteArray(StandardCharsets.UTF_8)
        require(headerBytes.size <= 65535) { "File chunk header exceeds 65535 bytes." }

        val frame = ByteArray(1 + 2 + headerBytes.size + ciphertextAndTag.size)
        frame[0] = ProtocolConstants.BINARY_FRAME_TYPE_FILE_CHUNK
        frame[1] = ((headerBytes.size ushr 8) and 0xFF).toByte()
        frame[2] = (headerBytes.size and 0xFF).toByte()
        System.arraycopy(headerBytes, 0, frame, 3, headerBytes.size)
        System.arraycopy(ciphertextAndTag, 0, frame, 3 + headerBytes.size, ciphertextAndTag.size)
        return frame
    }

    fun decodeChunkFrame(frame: ByteArray): DecodedFileChunkFrame {
        if (frame.size < 4) throw IOException("File stream binary frame too short.")
        if (frame[0] != ProtocolConstants.BINARY_FRAME_TYPE_FILE_CHUNK) {
            throw IOException("Unexpected file stream frame type: ${frame[0]}")
        }

        val headerLen = ((frame[1].toInt() and 0xFF) shl 8) or (frame[2].toInt() and 0xFF)
        if (3 + headerLen > frame.size) throw IOException("File stream header length out of bounds.")

        val headerJson = String(frame, 3, headerLen, StandardCharsets.UTF_8)
        val header = ProtocolJson.decode<FileChunkHeader>(headerJson)
        validateHeader(header)

        val dataLen = frame.size - 3 - headerLen
        if (dataLen < 17 || dataLen > MAX_ENCRYPTED_CHUNK_BYTES) {
            throw IOException("Invalid encrypted file chunk size: $dataLen")
        }

        val ciphertextAndTag = frame.copyOfRange(3 + headerLen, frame.size)
        return DecodedFileChunkFrame(header, ciphertextAndTag)
    }

    fun validateOffer(offer: FileOfferMessage) {
        if (offer.transferId.isBlank() || offer.senderId.isBlank()) {
            throw IOException("Missing transferId or senderId in file_offer.")
        }
        if (offer.totalBytes <= 0L) {
            throw IOException("Invalid file_offer totalBytes: ${offer.totalBytes}")
        }
        if (offer.chunkSize <= 0 || offer.chunkSize > ProtocolConstants.FILE_STREAM_CHUNK_SIZE_BYTES) {
            throw IOException("Invalid file_offer chunkSize: ${offer.chunkSize}")
        }
        val expectedChunks = (offer.totalBytes + offer.chunkSize - 1L) / offer.chunkSize
        if (offer.totalChunks != expectedChunks || offer.totalChunks <= 0L) {
            throw IOException("Invalid file_offer totalChunks: ${offer.totalChunks} (expected $expectedChunks)")
        }
        if (offer.baseNonce.isBlank() || offer.encryptedMeta.isBlank()) {
            throw IOException("Missing baseNonce or encryptedMeta in file_offer.")
        }
    }

    /**
     * 计算用于断点续传匹配的文件快速指纹（小于等于 192 KiB 哈希全文，大文件采样头/中/尾各 64 KiB + 总长度）。
     */
    fun computeFileFingerprint(channel: FileChannel, totalBytes: Long): String {
        require(totalBytes > 0L) { "File size must be positive." }
        val sampleBytes = ProtocolConstants.FILE_RESUME_FINGERPRINT_SAMPLE_BYTES
        val digest = MessageDigest.getInstance("SHA-256")
        digest.update("v1|file-fp|$totalBytes|".toByteArray(StandardCharsets.UTF_8))

        val buf = ByteArray(sampleBytes)
        if (totalBytes <= sampleBytes.toLong() * 3L) {
            channel.position(0L)
            var remaining = totalBytes
            while (remaining > 0L) {
                val toRead = minOf(buf.size.toLong(), remaining).toInt()
                val n = readExact(channel, buf, toRead)
                if (n != toRead) throw IOException("Unexpected EOF while computing file fingerprint.")
                digest.update(buf, 0, n)
                remaining -= n
            }
        } else {
            val offsets = longArrayOf(
                0L,
                (totalBytes - sampleBytes.toLong()) / 2L,
                totalBytes - sampleBytes.toLong()
            )
            for (offset in offsets) {
                channel.position(offset)
                val n = readExact(channel, buf, sampleBytes)
                if (n != sampleBytes) throw IOException("Unexpected EOF while sampling file fingerprint.")
                digest.update(buf, 0, n)
            }
        }

        return SyncCrypto.toHexLower(digest.digest())
    }

    /**
     * 基于发送方、文件名、总长度、分片大小与快速指纹生成确定性 32 位十六进制断点续传标识。
     */
    fun computeResumeKey(
        senderId: String,
        fileName: String,
        totalBytes: Long,
        chunkSize: Int,
        fileFingerprint: String
    ): String {
        val raw = "v1|resume|$senderId|$fileName|$totalBytes|$chunkSize|$fileFingerprint".toByteArray(StandardCharsets.UTF_8)
        val hash = MessageDigest.getInstance("SHA-256").digest(raw)
        return SyncCrypto.toHexLower(hash.copyOfRange(0, 16))
    }

    private fun readExact(channel: FileChannel, dst: ByteArray, count: Int): Int {
        val bb = ByteBuffer.wrap(dst, 0, count)
        var total = 0
        while (total < count) {
            val n = channel.read(bb)
            if (n <= 0) break
            total += n
        }
        return total
    }

    private fun validateHeader(header: FileChunkHeader) {
        if (header.transferId.isBlank() || header.senderId.isBlank()) {
            throw IOException("Missing transferId or senderId in file chunk header.")
        }
        if (header.chunkIndex < 0L) {
            throw IOException("Invalid file chunkIndex: ${header.chunkIndex}")
        }
    }
}
