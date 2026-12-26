package com.clipsync.app.protocol

import java.io.IOException
import java.nio.charset.StandardCharsets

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

    private fun validateHeader(header: FileChunkHeader) {
        if (header.transferId.isBlank() || header.senderId.isBlank()) {
            throw IOException("Missing transferId or senderId in file chunk header.")
        }
        if (header.chunkIndex < 0L) {
            throw IOException("Invalid file chunkIndex: ${header.chunkIndex}")
        }
    }
}
