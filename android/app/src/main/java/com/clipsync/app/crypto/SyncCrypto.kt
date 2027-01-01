package com.clipsync.app.crypto

import com.clipsync.app.protocol.EncryptedBlobEnvelope
import com.clipsync.app.protocol.FileDoneMessage
import com.clipsync.app.protocol.FileOfferMessage
import com.clipsync.app.protocol.FileStreamFinal
import com.clipsync.app.protocol.FileStreamMeta
import com.clipsync.app.protocol.P2pSignalMessage
import com.clipsync.app.protocol.P2pSignalPayload
import com.clipsync.app.protocol.PairSecretsPayload
import com.clipsync.app.protocol.ProtocolConstants
import com.clipsync.app.protocol.ProtocolJson
import kotlinx.serialization.Serializable
import java.nio.ByteBuffer
import java.nio.charset.StandardCharsets
import java.security.GeneralSecurityException
import java.security.KeyFactory
import java.security.KeyPair
import java.security.KeyPairGenerator
import java.security.MessageDigest
import java.security.SecureRandom
import java.security.spec.ECGenParameterSpec
import java.security.spec.X509EncodedKeySpec
import java.util.Base64
import javax.crypto.Cipher
import javax.crypto.KeyAgreement
import javax.crypto.Mac
import javax.crypto.spec.GCMParameterSpec
import javax.crypto.spec.SecretKeySpec

data class DerivedKeys(
    val groupId: String,
    val authKey: ByteArray,
    val encKey: ByteArray
)

@Serializable
data class RichTextBundle(
    val text: String = "",
    val html: String? = null,
    val rtf: String? = null
)

data class EncodedTextContent(
    val mime: String,
    val data: ByteArray,
    val html: String?,
    val rtf: String?
)

data class ClipboardPayload(
    val eventId: String,
    val senderId: String,
    val senderName: String,
    val ts: Long,
    val kind: String,
    val mime: String,
    val sha256Hex: String,
    val data: ByteArray,
    val fileName: String? = null
) {
    val isRichTextBundle: Boolean
        get() = mime.equals(ProtocolConstants.MIME_RICH_TEXT_BUNDLE, ignoreCase = true)

    fun getRichText(): RichTextBundle {
        if (isRichTextBundle) {
            val parsed = runCatching {
                ProtocolJson.decode<RichTextBundle>(String(data, StandardCharsets.UTF_8))
            }.getOrNull()
            if (parsed != null) {
                return RichTextBundle(
                    text = parsed.text,
                    html = parsed.html?.takeIf { it.isNotBlank() },
                    rtf = parsed.rtf?.takeIf { it.isNotBlank() }
                )
            }
        }
        return RichTextBundle(text = String(data, StandardCharsets.UTF_8))
    }

    fun getTextUtf8(): String =
        if (isRichTextBundle) getRichText().text else String(data, StandardCharsets.UTF_8)

    companion object {
        fun encodeTextContent(
            plainText: String,
            html: String? = null,
            rtf: String? = null
        ): EncodedTextContent {
            val cleanHtml = html?.takeIf { it.isNotBlank() }
            val cleanRtf = rtf?.takeIf { it.isNotBlank() }

            if (cleanHtml != null || cleanRtf != null) {
                val fullBytes = ProtocolJson.encode(RichTextBundle(plainText, cleanHtml, cleanRtf))
                    .toByteArray(StandardCharsets.UTF_8)
                if (fullBytes.size <= ProtocolConstants.MAX_TEXT_BYTES) {
                    return EncodedTextContent(ProtocolConstants.MIME_RICH_TEXT_BUNDLE, fullBytes, cleanHtml, cleanRtf)
                }
                if (cleanHtml != null && cleanRtf != null) {
                    val htmlOnlyBytes = ProtocolJson.encode(RichTextBundle(plainText, cleanHtml, null))
                        .toByteArray(StandardCharsets.UTF_8)
                    if (htmlOnlyBytes.size <= ProtocolConstants.MAX_TEXT_BYTES) {
                        return EncodedTextContent(ProtocolConstants.MIME_RICH_TEXT_BUNDLE, htmlOnlyBytes, cleanHtml, null)
                    }
                }
            }

            val plainBytes = plainText.toByteArray(StandardCharsets.UTF_8)
            require(plainBytes.size <= ProtocolConstants.MAX_TEXT_BYTES) {
                "Text exceeds max size (${ProtocolConstants.MAX_TEXT_BYTES} bytes)."
            }
            return EncodedTextContent(ProtocolConstants.MIME_TEXT_PLAIN, plainBytes, null, null)
        }

        fun createText(
            eventId: String,
            senderId: String,
            senderName: String,
            ts: Long,
            text: String
        ): ClipboardPayload {
            val bytes = text.toByteArray(StandardCharsets.UTF_8)
            require(bytes.size <= ProtocolConstants.MAX_TEXT_BYTES) {
                "Text exceeds max size (${ProtocolConstants.MAX_TEXT_BYTES} bytes)."
            }
            return ClipboardPayload(
                eventId = eventId,
                senderId = senderId,
                senderName = senderName,
                ts = ts,
                kind = ProtocolConstants.KIND_TEXT,
                mime = ProtocolConstants.MIME_TEXT_PLAIN,
                sha256Hex = SyncCrypto.sha256Hex(bytes),
                data = bytes
            )
        }

        fun createRichText(
            eventId: String,
            senderId: String,
            senderName: String,
            ts: Long,
            plainText: String,
            html: String? = null,
            rtf: String? = null
        ): ClipboardPayload {
            val encoded = encodeTextContent(plainText, html, rtf)
            return ClipboardPayload(
                eventId = eventId,
                senderId = senderId,
                senderName = senderName,
                ts = ts,
                kind = ProtocolConstants.KIND_TEXT,
                mime = encoded.mime,
                sha256Hex = SyncCrypto.sha256Hex(encoded.data),
                data = encoded.data
            )
        }

        fun createImage(
            eventId: String,
            senderId: String,
            senderName: String,
            ts: Long,
            mime: String,
            imageBytes: ByteArray
        ): ClipboardPayload {
            require(imageBytes.isNotEmpty() && imageBytes.size <= ProtocolConstants.MAX_IMAGE_BYTES) {
                "Image size must be 1..${ProtocolConstants.MAX_IMAGE_BYTES} bytes."
            }
            return ClipboardPayload(
                eventId = eventId,
                senderId = senderId,
                senderName = senderName,
                ts = ts,
                kind = ProtocolConstants.KIND_IMAGE,
                mime = mime,
                sha256Hex = SyncCrypto.sha256Hex(imageBytes),
                data = imageBytes
            )
        }

        fun createFile(
            eventId: String,
            senderId: String,
            senderName: String,
            ts: Long,
            fileName: String,
            mime: String,
            fileBytes: ByteArray
        ): ClipboardPayload {
            require(fileBytes.isNotEmpty() && fileBytes.size <= ProtocolConstants.MAX_FILE_BYTES) {
                "File size must be 1..${ProtocolConstants.MAX_FILE_BYTES} bytes."
            }
            return ClipboardPayload(
                eventId = eventId,
                senderId = senderId,
                senderName = senderName,
                ts = ts,
                kind = ProtocolConstants.KIND_FILE,
                mime = mime.trim().ifBlank { ProtocolConstants.MIME_OCTET_STREAM },
                sha256Hex = SyncCrypto.sha256Hex(fileBytes),
                data = fileBytes,
                fileName = sanitizeFileName(fileName)
            )
        }

        fun sanitizeFileName(rawName: String?): String {
            val normalized = (rawName ?: "").replace('\\', '/').trim()
            val base = normalized.substringAfterLast('/')
            val cleaned = buildString {
                for (ch in base) {
                    if (ch.code < 32 || ch in "<>:\"/\\|?*") continue
                    append(ch)
                }
            }.trim().trim('.')
            if (cleaned.isBlank()) return "file.bin"
            return if (cleaned.length > 180) cleaned.substring(0, 180) else cleaned
        }
    }
}

object SyncCrypto {
    private val rng = SecureRandom()
    private val salt = "clipsync-v1-salt".toByteArray(StandardCharsets.UTF_8)
    private val infoGroup = "clipsync-v1-group".toByteArray(StandardCharsets.UTF_8)
    private val infoAuth = "clipsync-v1-auth".toByteArray(StandardCharsets.UTF_8)
    private val infoEnc = "clipsync-v1-enc".toByteArray(StandardCharsets.UTF_8)
    private val infoPairEnc = "clipsync-v1-pair-enc".toByteArray(StandardCharsets.UTF_8)
    private val pairSasPrefix = "clipsync-pair-sas-v1|".toByteArray(StandardCharsets.UTF_8)

    @Serializable
    private data class PayloadMeta(
        val eventId: String,
        val senderId: String,
        val senderName: String,
        val ts: Long,
        val kind: String,
        val mime: String,
        val sha256: String,
        val fileName: String? = null
    )

    fun generateSyncKey(): String {
        val raw = ByteArray(32)
        rng.nextBytes(raw)
        return Base64.getUrlEncoder().withoutPadding().encodeToString(raw)
    }

    fun deriveKeys(syncKey: String): DerivedKeys {
        val trimmed = syncKey.trim()
        require(trimmed.isNotEmpty()) { "SyncKey cannot be empty." }
        val ikm = trimmed.toByteArray(StandardCharsets.UTF_8)

        val groupBytes = hkdfSha256(ikm, salt, infoGroup, 16)
        val authKey = hkdfSha256(ikm, salt, infoAuth, 32)
        val encKey = hkdfSha256(ikm, salt, infoEnc, 32)
        return DerivedKeys(toHexLower(groupBytes), authKey, encKey)
    }

    fun computeClientAuthSignature(
        authKey: ByteArray,
        nonce: String,
        groupId: String,
        deviceId: String,
        platform: String
    ): String = computeHmacHex(authKey, "$nonce|$groupId|$deviceId|$platform")

    fun computeServerAuthSignature(
        authKey: ByteArray,
        nonce: String,
        groupId: String,
        serverDeviceId: String
    ): String = computeHmacHex(authKey, "srv|$nonce|$groupId|$serverDeviceId")

    fun computeRelayAuthSignature(
        relayToken: String,
        nonce: String,
        groupId: String,
        deviceId: String,
        platform: String
    ): String = computeHmacHex(relayToken.trim().toByteArray(StandardCharsets.UTF_8), "relay|$nonce|$groupId|$deviceId|$platform")

    fun computeDiscoverySignature(
        authKey: ByteArray,
        type: String,
        groupId: String,
        deviceId: String,
        wsPort: Int,
        ts: Long
    ): String = computeHmacHex(authKey, "lan|$type|$groupId|$deviceId|$wsPort|$ts")

    fun verifyHexSignature(expectedHex: String, actualHex: String?): Boolean {
        if (actualHex.isNullOrEmpty() || expectedHex.length != actualHex.length) return false
        return try {
            MessageDigest.isEqual(fromHex(expectedHex), fromHex(actualHex))
        } catch (_: Exception) {
            false
        }
    }

    fun buildPayloadAad(groupId: String, eventId: String, senderId: String, kind: String): ByteArray =
        "v1|$groupId|$eventId|$senderId|$kind".toByteArray(StandardCharsets.UTF_8)

    fun buildFileOfferAad(groupId: String, transferId: String, senderId: String): ByteArray =
        "v1|file-offer|$groupId|$transferId|$senderId".toByteArray(StandardCharsets.UTF_8)

    fun buildFileChunkAad(
        groupId: String,
        transferId: String,
        senderId: String,
        chunkIndex: Long,
        isFinal: Boolean
    ): ByteArray =
        "v1|file-chunk|$groupId|$transferId|$senderId|$chunkIndex|${if (isFinal) 1 else 0}".toByteArray(StandardCharsets.UTF_8)

    fun buildFileDoneAad(
        groupId: String,
        transferId: String,
        senderId: String,
        totalBytes: Long,
        totalChunks: Long
    ): ByteArray =
        "v1|file-done|$groupId|$transferId|$senderId|$totalBytes|$totalChunks".toByteArray(StandardCharsets.UTF_8)

    fun buildP2pSignalAad(
        groupId: String,
        sessionId: String,
        senderId: String,
        targetDeviceId: String,
        seq: Long
    ): ByteArray =
        "v1|p2p-signal|$groupId|$sessionId|$senderId|$targetDeviceId|$seq".toByteArray(StandardCharsets.UTF_8)

    fun generateStreamBaseNonce(): ByteArray = ByteArray(12).also { rng.nextBytes(it) }

    fun deriveStreamNonce(baseNonce: ByteArray, domain: Byte, sequence: Long): ByteArray {
        require(baseNonce.size == 12) { "Base nonce must be 12 bytes." }
        require(sequence >= 0L) { "Sequence must be non-negative." }
        val nonce = baseNonce.copyOf()
        nonce[3] = (nonce[3].toInt() xor domain.toInt()).toByte()
        nonce[4] = (nonce[4].toInt() xor ((sequence ushr 56) and 0xFFL).toInt()).toByte()
        nonce[5] = (nonce[5].toInt() xor ((sequence ushr 48) and 0xFFL).toInt()).toByte()
        nonce[6] = (nonce[6].toInt() xor ((sequence ushr 40) and 0xFFL).toInt()).toByte()
        nonce[7] = (nonce[7].toInt() xor ((sequence ushr 32) and 0xFFL).toInt()).toByte()
        nonce[8] = (nonce[8].toInt() xor ((sequence ushr 24) and 0xFFL).toInt()).toByte()
        nonce[9] = (nonce[9].toInt() xor ((sequence ushr 16) and 0xFFL).toInt()).toByte()
        nonce[10] = (nonce[10].toInt() xor ((sequence ushr 8) and 0xFFL).toInt()).toByte()
        nonce[11] = (nonce[11].toInt() xor (sequence and 0xFFL).toInt()).toByte()
        return nonce
    }

    fun decodeStreamBaseNonce(baseNonceB64: String): ByteArray {
        val bytes = Base64.getDecoder().decode(baseNonceB64)
        if (bytes.size != 12) throw GeneralSecurityException("Invalid stream base nonce length: ${bytes.size}")
        return bytes
    }

    fun encryptFileMeta(keys: DerivedKeys, baseNonce: ByteArray, meta: FileStreamMeta): ByteArray {
        val plaintext = ProtocolJson.encode(meta).toByteArray(StandardCharsets.UTF_8)
        val nonce = deriveStreamNonce(baseNonce, ProtocolConstants.FILE_STREAM_NONCE_DOMAIN_OFFER, 0L)
        val aad = buildFileOfferAad(keys.groupId, meta.transferId, meta.senderId)
        return encryptAead(keys.encKey, nonce, plaintext, 0, plaintext.size, aad)
    }

    fun decryptFileMeta(keys: DerivedKeys, offer: FileOfferMessage): FileStreamMeta {
        val baseNonce = decodeStreamBaseNonce(offer.baseNonce)
        val ciphertextAndTag = Base64.getDecoder().decode(offer.encryptedMeta)
        val nonce = deriveStreamNonce(baseNonce, ProtocolConstants.FILE_STREAM_NONCE_DOMAIN_OFFER, 0L)
        val aad = buildFileOfferAad(keys.groupId, offer.transferId, offer.senderId)
        val plaintext = decryptAead(keys.encKey, nonce, ciphertextAndTag, aad)
        val meta = ProtocolJson.decode<FileStreamMeta>(String(plaintext, StandardCharsets.UTF_8))

        if (meta.transferId != offer.transferId ||
            meta.senderId != offer.senderId ||
            meta.totalBytes != offer.totalBytes ||
            meta.chunkSize != offer.chunkSize ||
            meta.totalChunks != offer.totalChunks
        ) {
            throw GeneralSecurityException("File offer envelope does not match authenticated metadata.")
        }

        return meta.copy(
            fileName = ClipboardPayload.sanitizeFileName(meta.fileName),
            mime = meta.mime.trim().ifBlank { ProtocolConstants.MIME_OCTET_STREAM }
        )
    }

    fun encryptFileChunk(
        keys: DerivedKeys,
        baseNonce: ByteArray,
        transferId: String,
        senderId: String,
        chunkIndex: Long,
        isFinal: Boolean,
        plaintext: ByteArray,
        offset: Int = 0,
        length: Int = plaintext.size
    ): ByteArray {
        require(length in 1..ProtocolConstants.FILE_STREAM_CHUNK_SIZE_BYTES) {
            "Invalid plaintext chunk length: $length"
        }
        val nonce = deriveStreamNonce(baseNonce, ProtocolConstants.FILE_STREAM_NONCE_DOMAIN_CHUNK, chunkIndex)
        val aad = buildFileChunkAad(keys.groupId, transferId, senderId, chunkIndex, isFinal)
        return encryptAead(keys.encKey, nonce, plaintext, offset, length, aad)
    }

    fun decryptFileChunk(
        keys: DerivedKeys,
        baseNonce: ByteArray,
        transferId: String,
        senderId: String,
        chunkIndex: Long,
        isFinal: Boolean,
        ciphertextAndTag: ByteArray
    ): ByteArray {
        if (ciphertextAndTag.size < 17) throw GeneralSecurityException("Encrypted file chunk too short.")
        val nonce = deriveStreamNonce(baseNonce, ProtocolConstants.FILE_STREAM_NONCE_DOMAIN_CHUNK, chunkIndex)
        val aad = buildFileChunkAad(keys.groupId, transferId, senderId, chunkIndex, isFinal)
        return decryptAead(keys.encKey, nonce, ciphertextAndTag, aad)
    }

    fun encryptFileFinal(
        keys: DerivedKeys,
        baseNonce: ByteArray,
        senderId: String,
        finalMeta: FileStreamFinal
    ): ByteArray {
        val plaintext = ProtocolJson.encode(finalMeta).toByteArray(StandardCharsets.UTF_8)
        val nonce = deriveStreamNonce(baseNonce, ProtocolConstants.FILE_STREAM_NONCE_DOMAIN_DONE, finalMeta.totalChunks)
        val aad = buildFileDoneAad(keys.groupId, finalMeta.transferId, senderId, finalMeta.totalBytes, finalMeta.totalChunks)
        return encryptAead(keys.encKey, nonce, plaintext, 0, plaintext.size, aad)
    }

    fun decryptFileFinal(
        keys: DerivedKeys,
        baseNonce: ByteArray,
        done: FileDoneMessage
    ): FileStreamFinal {
        val ciphertextAndTag = Base64.getDecoder().decode(done.encryptedFinal)
        val nonce = deriveStreamNonce(baseNonce, ProtocolConstants.FILE_STREAM_NONCE_DOMAIN_DONE, done.totalChunks)
        val aad = buildFileDoneAad(keys.groupId, done.transferId, done.senderId, done.totalBytes, done.totalChunks)
        val plaintext = decryptAead(keys.encKey, nonce, ciphertextAndTag, aad)
        val finalMeta = ProtocolJson.decode<FileStreamFinal>(String(plaintext, StandardCharsets.UTF_8))
        if (finalMeta.transferId != done.transferId ||
            finalMeta.totalBytes != done.totalBytes ||
            finalMeta.totalChunks != done.totalChunks
        ) {
            throw GeneralSecurityException("File done envelope does not match authenticated digest.")
        }
        return finalMeta
    }

    /**
     * 使用房间派生密钥加密 P2P 信令明文并封装为可经中转站定向转发的 P2pSignalMessage。
     */
    fun encryptP2pSignal(
        keys: DerivedKeys,
        sessionId: String,
        senderId: String,
        targetDeviceId: String,
        seq: Long,
        payload: P2pSignalPayload,
        deterministicNonce: ByteArray? = null
    ): P2pSignalMessage {
        require(sessionId.isNotBlank() && senderId.isNotBlank() && targetDeviceId.isNotBlank()) {
            "P2P signal sessionId/senderId/targetDeviceId must be non-empty."
        }
        require(seq >= 0L) { "P2P signal seq must be non-negative." }

        val nonce = if (deterministicNonce != null) {
            require(deterministicNonce.size == 12) { "Nonce must be 12 bytes." }
            deterministicNonce.copyOf()
        } else {
            ByteArray(12).also { rng.nextBytes(it) }
        }
        val plaintext = ProtocolJson.encode(payload).toByteArray(StandardCharsets.UTF_8)
        val aad = buildP2pSignalAad(keys.groupId, sessionId, senderId, targetDeviceId, seq)
        val cipher = encryptAead(keys.encKey, nonce, plaintext, 0, plaintext.size, aad)
        return P2pSignalMessage(
            sessionId = sessionId,
            senderId = senderId,
            targetDeviceId = targetDeviceId,
            seq = seq,
            nonce = Base64.getEncoder().encodeToString(nonce),
            encryptedPayload = Base64.getEncoder().encodeToString(cipher)
        )
    }

    /**
     * 校验 AAD 并解密收到的 P2P 加密信令载荷。
     */
    fun decryptP2pSignal(keys: DerivedKeys, message: P2pSignalMessage): P2pSignalPayload {
        if (message.sessionId.isBlank() ||
            message.senderId.isBlank() ||
            message.targetDeviceId.isBlank() ||
            message.seq < 0L ||
            message.nonce.isBlank() ||
            message.encryptedPayload.isBlank()
        ) {
            throw GeneralSecurityException("Incomplete P2P signal envelope.")
        }
        val nonce = Base64.getDecoder().decode(message.nonce)
        if (nonce.size != 12) throw GeneralSecurityException("Invalid P2P signal nonce length: ${nonce.size}")
        val cipher = Base64.getDecoder().decode(message.encryptedPayload)
        val aad = buildP2pSignalAad(keys.groupId, message.sessionId, message.senderId, message.targetDeviceId, message.seq)
        val plaintext = decryptAead(keys.encKey, nonce, cipher, aad)
        val payload = ProtocolJson.decode<P2pSignalPayload>(String(plaintext, StandardCharsets.UTF_8))
        if (payload.kind.isBlank()) throw GeneralSecurityException("Missing P2P signal payload kind.")
        return payload
    }

    private fun encryptAead(
        key: ByteArray,
        nonce: ByteArray,
        plaintext: ByteArray,
        offset: Int,
        length: Int,
        aad: ByteArray
    ): ByteArray {
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.ENCRYPT_MODE, SecretKeySpec(key, "AES"), GCMParameterSpec(128, nonce))
        cipher.updateAAD(aad)
        return cipher.doFinal(plaintext, offset, length)
    }

    private fun decryptAead(
        key: ByteArray,
        nonce: ByteArray,
        ciphertextAndTag: ByteArray,
        aad: ByteArray
    ): ByteArray {
        if (ciphertextAndTag.size < 16) throw GeneralSecurityException("Ciphertext too short.")
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.DECRYPT_MODE, SecretKeySpec(key, "AES"), GCMParameterSpec(128, nonce))
        cipher.updateAAD(aad)
        return cipher.doFinal(ciphertextAndTag)
    }

    fun encryptPayload(
        keys: DerivedKeys,
        payload: ClipboardPayload,
        deterministicNonce: ByteArray? = null
    ): EncryptedBlobEnvelope {
        val meta = PayloadMeta(
            eventId = payload.eventId,
            senderId = payload.senderId,
            senderName = payload.senderName,
            ts = payload.ts,
            kind = payload.kind,
            mime = payload.mime,
            sha256 = payload.sha256Hex,
            fileName = payload.fileName
        )
        val metaBytes = ProtocolJson.encode(meta).toByteArray(StandardCharsets.UTF_8)
        require(metaBytes.size <= 65535) { "Metadata JSON too long." }

        val plaintext = ByteArray(1 + 2 + metaBytes.size + payload.data.size)
        plaintext[0] = ProtocolConstants.PLAINTEXT_FORMAT_VERSION
        plaintext[1] = ((metaBytes.size ushr 8) and 0xFF).toByte()
        plaintext[2] = (metaBytes.size and 0xFF).toByte()
        System.arraycopy(metaBytes, 0, plaintext, 3, metaBytes.size)
        System.arraycopy(payload.data, 0, plaintext, 3 + metaBytes.size, payload.data.size)

        val nonce = if (deterministicNonce != null) {
            require(deterministicNonce.size == 12) { "Nonce must be 12 bytes." }
            deterministicNonce.copyOf()
        } else {
            ByteArray(12).also { rng.nextBytes(it) }
        }

        val aad = buildPayloadAad(keys.groupId, payload.eventId, payload.senderId, payload.kind)
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.ENCRYPT_MODE, SecretKeySpec(keys.encKey, "AES"), GCMParameterSpec(128, nonce))
        cipher.updateAAD(aad)
        val ciphertextAndTag = cipher.doFinal(plaintext)

        return EncryptedBlobEnvelope(
            eventId = payload.eventId,
            senderId = payload.senderId,
            ts = payload.ts,
            kind = payload.kind,
            nonce = nonce,
            ciphertextAndTag = ciphertextAndTag
        )
    }

    fun decryptEnvelope(keys: DerivedKeys, envelope: EncryptedBlobEnvelope): ClipboardPayload {
        if (envelope.nonce.size != 12) throw GeneralSecurityException("Invalid nonce length.")
        if (envelope.ciphertextAndTag.size < 19) throw GeneralSecurityException("Ciphertext too short.")

        val aad = buildPayloadAad(keys.groupId, envelope.eventId, envelope.senderId, envelope.kind)
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.DECRYPT_MODE, SecretKeySpec(keys.encKey, "AES"), GCMParameterSpec(128, envelope.nonce))
        cipher.updateAAD(aad)
        val plaintext = cipher.doFinal(envelope.ciphertextAndTag)

        if (plaintext.size < 3 || plaintext[0] != ProtocolConstants.PLAINTEXT_FORMAT_VERSION) {
            throw GeneralSecurityException("Unsupported payload format version.")
        }

        val metaLen = ((plaintext[1].toInt() and 0xFF) shl 8) or (plaintext[2].toInt() and 0xFF)
        if (3 + metaLen > plaintext.size) throw GeneralSecurityException("Corrupted metadata length.")

        val metaJson = String(plaintext, 3, metaLen, StandardCharsets.UTF_8)
        val meta = ProtocolJson.decode<PayloadMeta>(metaJson)
        if (meta.eventId != envelope.eventId || meta.senderId != envelope.senderId || meta.kind != envelope.kind) {
            throw GeneralSecurityException("Envelope header mismatch.")
        }

        val dataLen = plaintext.size - 3 - metaLen
        val data = ByteArray(dataLen)
        System.arraycopy(plaintext, 3 + metaLen, data, 0, dataLen)

        val actualSha = sha256Hex(data)
        if (!actualSha.equals(meta.sha256, ignoreCase = true)) {
            throw GeneralSecurityException("Payload SHA-256 verification failed.")
        }

        return ClipboardPayload(
            eventId = meta.eventId,
            senderId = meta.senderId,
            senderName = meta.senderName,
            ts = meta.ts,
            kind = meta.kind,
            mime = meta.mime,
            sha256Hex = actualSha,
            data = data,
            fileName = meta.fileName?.let { ClipboardPayload.sanitizeFileName(it) }
        )
    }

    fun sha256Hex(bytes: ByteArray): String =
        toHexLower(MessageDigest.getInstance("SHA-256").digest(bytes))

    fun sha256Hex(utf8Text: String): String =
        sha256Hex(utf8Text.toByteArray(StandardCharsets.UTF_8))

    fun createPairingKeyPair(): KeyPair {
        val kpg = KeyPairGenerator.getInstance("EC")
        kpg.initialize(ECGenParameterSpec("secp256r1"), rng)
        return kpg.generateKeyPair()
    }

    fun exportPairingPublicKey(keyPair: KeyPair): ByteArray = keyPair.public.encoded

    fun derivePairingSharedSecret(myKeyPair: KeyPair, peerPublicKeySpki: ByteArray): ByteArray {
        val peerPub = KeyFactory.getInstance("EC").generatePublic(X509EncodedKeySpec(peerPublicKeySpki))
        val ka = KeyAgreement.getInstance("ECDH")
        ka.init(myKeyPair.private)
        ka.doPhase(peerPub, true)
        return ka.generateSecret()
    }

    fun computePairingSasCode(
        sharedSecret: ByteArray,
        challengeNonce: String,
        clientPubSpki: ByteArray,
        serverPubSpki: ByteArray
    ): String {
        val transcript = buildPairTranscript(challengeNonce, clientPubSpki, serverPubSpki)
        val digest = MessageDigest.getInstance("SHA-256").apply {
            update(pairSasPrefix)
            update(sharedSecret)
            update(transcript)
        }.digest()
        val num = ((digest[0].toInt() and 0x7F) shl 24) or
            ((digest[1].toInt() and 0xFF) shl 16) or
            ((digest[2].toInt() and 0xFF) shl 8) or
            (digest[3].toInt() and 0xFF)
        return String.format(java.util.Locale.US, "%06d", num % 1_000_000)
    }

    fun encryptPairSecrets(
        sharedSecret: ByteArray,
        challengeNonce: String,
        clientPubSpki: ByteArray,
        serverPubSpki: ByteArray,
        clientDeviceId: String,
        serverDeviceId: String,
        secrets: PairSecretsPayload,
        deterministicNonce: ByteArray? = null
    ): Pair<ByteArray, ByteArray> {
        val key = derivePairEncryptionKey(sharedSecret, challengeNonce, clientPubSpki, serverPubSpki)
        val nonce = if (deterministicNonce != null) {
            require(deterministicNonce.size == 12) { "Nonce must be 12 bytes." }
            deterministicNonce.copyOf()
        } else {
            ByteArray(12).also { rng.nextBytes(it) }
        }
        val aad = "v1|pair|$challengeNonce|$clientDeviceId|$serverDeviceId".toByteArray(StandardCharsets.UTF_8)
        val plaintext = ProtocolJson.encode(secrets).toByteArray(StandardCharsets.UTF_8)
        val cipher = encryptAead(key, nonce, plaintext, 0, plaintext.size, aad)
        return Pair(nonce, cipher)
    }

    fun decryptPairSecrets(
        sharedSecret: ByteArray,
        challengeNonce: String,
        clientPubSpki: ByteArray,
        serverPubSpki: ByteArray,
        clientDeviceId: String,
        serverDeviceId: String,
        nonce: ByteArray,
        ciphertextAndTag: ByteArray
    ): PairSecretsPayload {
        if (nonce.size != 12) throw GeneralSecurityException("Invalid pairing nonce length.")
        val key = derivePairEncryptionKey(sharedSecret, challengeNonce, clientPubSpki, serverPubSpki)
        val aad = "v1|pair|$challengeNonce|$clientDeviceId|$serverDeviceId".toByteArray(StandardCharsets.UTF_8)
        val plaintext = decryptAead(key, nonce, ciphertextAndTag, aad)
        return ProtocolJson.decode(String(plaintext, StandardCharsets.UTF_8))
    }

    private fun derivePairEncryptionKey(
        sharedSecret: ByteArray,
        challengeNonce: String,
        clientPubSpki: ByteArray,
        serverPubSpki: ByteArray
    ): ByteArray {
        val transcriptSalt = MessageDigest.getInstance("SHA-256")
            .digest(buildPairTranscript(challengeNonce, clientPubSpki, serverPubSpki))
        return hkdfSha256(sharedSecret, transcriptSalt, infoPairEnc, 32)
    }

    private fun buildPairTranscript(
        challengeNonce: String,
        clientPubSpki: ByteArray,
        serverPubSpki: ByteArray
    ): ByteArray {
        val nonceBytes = challengeNonce.toByteArray(StandardCharsets.UTF_8)
        val out = ByteArray(nonceBytes.size + clientPubSpki.size + serverPubSpki.size)
        System.arraycopy(nonceBytes, 0, out, 0, nonceBytes.size)
        System.arraycopy(clientPubSpki, 0, out, nonceBytes.size, clientPubSpki.size)
        System.arraycopy(serverPubSpki, 0, out, nonceBytes.size + clientPubSpki.size, serverPubSpki.size)
        return out
    }

    private fun hkdfSha256(ikm: ByteArray, salt: ByteArray, info: ByteArray, length: Int): ByteArray {
        val prk = hmacSha256(salt, ikm)
        val okm = ByteArray(length)
        var t = ByteArray(0)
        var offset = 0
        var counter: Byte = 1
        while (offset < length) {
            val mac = Mac.getInstance("HmacSHA256")
            mac.init(SecretKeySpec(prk, "HmacSHA256"))
            mac.update(t)
            mac.update(info)
            mac.update(counter)
            t = mac.doFinal()
            val toCopy = minOf(t.size, length - offset)
            System.arraycopy(t, 0, okm, offset, toCopy)
            offset += toCopy
            counter = (counter + 1).toByte()
        }
        return okm
    }

    const val UPDATE_AUTH_HEADER = "X-ClipSync-Update-Auth"
    const val UPDATE_TS_HEADER = "X-ClipSync-Update-Ts"

    /**
     * 计算中转站 /updates/{fileName} 代理接口的 HMAC-SHA256 鉴权签名，避免在明文 HTTP 中暴露原门禁口令。
     */
    fun computeUpdateProxySignature(
        relayAccessToken: String,
        unixSeconds: Long,
        fileName: String
    ): String {
        val key = relayAccessToken.trim().toByteArray(StandardCharsets.UTF_8)
        val message = "v1|updates|$unixSeconds|$fileName"
        return computeHmacHex(key, message)
    }

    private fun computeHmacHex(key: ByteArray, message: String): String =
        toHexLower(hmacSha256(key, message.toByteArray(StandardCharsets.UTF_8)))

    private fun hmacSha256(key: ByteArray, data: ByteArray): ByteArray {
        val mac = Mac.getInstance("HmacSHA256")
        mac.init(SecretKeySpec(key, "HmacSHA256"))
        return mac.doFinal(data)
    }

    fun toHexLower(bytes: ByteArray): String {
        val chars = CharArray(bytes.size * 2)
        val hex = "0123456789abcdef"
        for (i in bytes.indices) {
            val v = bytes[i].toInt() and 0xFF
            chars[i * 2] = hex[v ushr 4]
            chars[i * 2 + 1] = hex[v and 0x0F]
        }
        return String(chars)
    }

    fun fromHex(hex: String): ByteArray {
        require(hex.length % 2 == 0) { "Odd hex length." }
        val out = ByteArray(hex.length / 2)
        for (i in out.indices) {
            val hi = Character.digit(hex[i * 2], 16)
            val lo = Character.digit(hex[i * 2 + 1], 16)
            require(hi >= 0 && lo >= 0) { "Invalid hex character." }
            out[i] = ((hi shl 4) or lo).toByte()
        }
        return out
    }
}
