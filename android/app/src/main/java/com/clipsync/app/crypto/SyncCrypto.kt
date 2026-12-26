package com.clipsync.app.crypto

import com.clipsync.app.protocol.EncryptedBlobEnvelope
import com.clipsync.app.protocol.ProtocolConstants
import com.clipsync.app.protocol.ProtocolJson
import kotlinx.serialization.Serializable
import java.nio.ByteBuffer
import java.nio.charset.StandardCharsets
import java.security.GeneralSecurityException
import java.security.MessageDigest
import java.security.SecureRandom
import java.util.Base64
import javax.crypto.Cipher
import javax.crypto.Mac
import javax.crypto.spec.GCMParameterSpec
import javax.crypto.spec.SecretKeySpec

data class DerivedKeys(
    val groupId: String,
    val authKey: ByteArray,
    val encKey: ByteArray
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
    fun getTextUtf8(): String = String(data, StandardCharsets.UTF_8)

    companion object {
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
