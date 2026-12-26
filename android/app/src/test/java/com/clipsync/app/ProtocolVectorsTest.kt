package com.clipsync.app

import com.clipsync.app.crypto.ClipboardPayload
import com.clipsync.app.crypto.SyncCrypto
import com.clipsync.app.protocol.BinaryChunkCodec
import com.clipsync.app.protocol.ChunkReassembler
import com.clipsync.app.protocol.LanDiscoveryPacket
import com.clipsync.app.protocol.LoopGuard
import com.clipsync.app.protocol.PairingUri
import com.clipsync.app.protocol.ProtocolConstants
import com.clipsync.app.protocol.ProtocolJson
import kotlinx.serialization.json.int
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import kotlinx.serialization.json.long
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.File
import java.security.SecureRandom

class ProtocolVectorsTest {

    @Test
    fun matchesSharedCrossPlatformProtocolVectors() {
        val vectorFile = findVectorFile()
        val root = ProtocolJson.json.parseToJsonElement(vectorFile.readText()).jsonObject

        val syncKey = root["syncKey"]!!.jsonPrimitive.content
        val keys = SyncCrypto.deriveKeys(syncKey)

        assertEquals(root["expectedGroupId"]!!.jsonPrimitive.content, keys.groupId)
        assertEquals(root["expectedAuthKeyHex"]!!.jsonPrimitive.content, SyncCrypto.toHexLower(keys.authKey))
        assertEquals(root["expectedEncKeyHex"]!!.jsonPrimitive.content, SyncCrypto.toHexLower(keys.encKey))

        val auth = root["authVector"]!!.jsonObject
        val nonce = auth["nonce"]!!.jsonPrimitive.content
        val deviceId = auth["deviceId"]!!.jsonPrimitive.content
        val platform = auth["platform"]!!.jsonPrimitive.content
        val serverDeviceId = auth["serverDeviceId"]!!.jsonPrimitive.content
        val relayToken = auth["relayToken"]!!.jsonPrimitive.content

        assertEquals(
            auth["expectedClientSig"]!!.jsonPrimitive.content,
            SyncCrypto.computeClientAuthSignature(keys.authKey, nonce, keys.groupId, deviceId, platform)
        )
        assertEquals(
            auth["expectedServerSig"]!!.jsonPrimitive.content,
            SyncCrypto.computeServerAuthSignature(keys.authKey, nonce, keys.groupId, serverDeviceId)
        )
        assertEquals(
            auth["expectedRelaySig"]!!.jsonPrimitive.content,
            SyncCrypto.computeRelayAuthSignature(relayToken, nonce, keys.groupId, deviceId, platform)
        )

        val disc = root["discoveryVector"]!!.jsonObject
        assertEquals(
            disc["expectedSig"]!!.jsonPrimitive.content,
            SyncCrypto.computeDiscoverySignature(
                keys.authKey,
                disc["type"]!!.jsonPrimitive.content,
                keys.groupId,
                disc["deviceId"]!!.jsonPrimitive.content,
                disc["wsPort"]!!.jsonPrimitive.int,
                disc["ts"]!!.jsonPrimitive.long
            )
        )

        val enc = root["encryptTextVector"]!!.jsonObject
        val payload = ClipboardPayload.createText(
            eventId = enc["eventId"]!!.jsonPrimitive.content,
            senderId = enc["senderId"]!!.jsonPrimitive.content,
            senderName = enc["senderName"]!!.jsonPrimitive.content,
            ts = enc["ts"]!!.jsonPrimitive.long,
            text = enc["text"]!!.jsonPrimitive.content
        )
        assertEquals(enc["expectedSha256Hex"]!!.jsonPrimitive.content, payload.sha256Hex)

        val encNonce = SyncCrypto.fromHex(enc["nonceHex"]!!.jsonPrimitive.content)
        val envelope = SyncCrypto.encryptPayload(keys, payload, encNonce)
        assertEquals(
            enc["expectedCiphertextAndTagHex"]!!.jsonPrimitive.content,
            SyncCrypto.toHexLower(envelope.ciphertextAndTag)
        )

        val decrypted = SyncCrypto.decryptEnvelope(keys, envelope)
        assertEquals(payload.getTextUtf8(), decrypted.getTextUtf8())
    }

    @Test
    fun chunkReassemblyOutOfOrderAndDuplicateWorks() {
        val keys = SyncCrypto.deriveKeys(SyncCrypto.generateSyncKey())
        val rawImg = ByteArray(680 * 1024).also { SecureRandom().nextBytes(it) }
        val payload = ClipboardPayload.createImage("evt-img", "android-1", "Phone", 1735100000000L, ProtocolConstants.MIME_IMAGE_PNG, rawImg)
        val env = SyncCrypto.encryptPayload(keys, payload)

        val frames = BinaryChunkCodec.splitIntoFrames(env)
        assertEquals(3, frames.size)

        val reassembler = ChunkReassembler()
        assertNull(reassembler.addFrame(frames[2]))
        assertNull(reassembler.addFrame(frames[0]))
        assertNull(reassembler.addFrame(frames[0]))
        val completed = reassembler.addFrame(frames[1])
        assertNotNull(completed)

        val decrypted = SyncCrypto.decryptEnvelope(keys, completed!!.envelope)
        assertArrayEquals(rawImg, decrypted.data)
    }

    @Test
    fun filePayloadEncryptChunkDecryptAndSanitizeWorks() {
        val keys = SyncCrypto.deriveKeys(SyncCrypto.generateSyncKey())
        val rawFile = ByteArray(600 * 1024).also { SecureRandom().nextBytes(it) }
        val payload = ClipboardPayload.createFile(
            eventId = "evt-file-1",
            senderId = "and-1",
            senderName = "Xiaomi 14",
            ts = 1735100002000L,
            fileName = "../../evil/季度报告 2026.pdf",
            mime = "application/pdf",
            fileBytes = rawFile
        )
        assertEquals("季度报告 2026.pdf", payload.fileName)
        assertEquals(ProtocolConstants.KIND_FILE, payload.kind)

        val env = SyncCrypto.encryptPayload(keys, payload)
        val frames = BinaryChunkCodec.splitIntoFrames(env)
        assertEquals(3, frames.size)

        val reassembler = ChunkReassembler()
        var completed = reassembler.addFrame(frames[0])
        assertNull(completed)
        completed = reassembler.addFrame(frames[1])
        assertNull(completed)
        completed = reassembler.addFrame(frames[2])
        assertNotNull(completed)

        val decrypted = SyncCrypto.decryptEnvelope(keys, completed!!.envelope)
        assertEquals(ProtocolConstants.KIND_FILE, decrypted.kind)
        assertEquals("季度报告 2026.pdf", decrypted.fileName)
        assertEquals("application/pdf", decrypted.mime)
        assertArrayEquals(rawFile, decrypted.data)
    }

    @Test
    fun pairingUriAndDiscoveryAndLoopGuardWork() {
        val uri = PairingUri.encode("abc_123-XYZ", "wss://clip.example.com/ws", "rt-1", "192.168.1.5:19527")
        val parsed = PairingUri.parse(uri).getOrThrow()
        assertEquals("abc_123-XYZ", parsed.syncKey)
        assertEquals("wss://clip.example.com/ws", parsed.relayUrl)
        assertEquals("rt-1", parsed.relayToken)
        assertEquals("192.168.1.5:19527", parsed.lanEndpoint)

        val keys = SyncCrypto.deriveKeys("lan-key-test")
        val bytes = LanDiscoveryPacket.encodeSigned(keys, LanDiscoveryPacket.TYPE_ANNOUNCE, "win-1", "PC", "windows", 19527, 1735100000000L)
        assertNotNull(LanDiscoveryPacket.decodeAndVerify(bytes, bytes.size, keys, 1735100003000L))
        assertNull(LanDiscoveryPacket.decodeAndVerify(bytes, bytes.size, keys, 1735100500000L))

        val guard = LoopGuard(5_000)
        guard.recordRemoteApply("e1", "hash1", 1000L)
        assertTrue(guard.shouldSuppress("e1", null, 2000L))
        assertTrue(guard.shouldSuppress(null, "hash1", 3000L))
        assertFalse(guard.shouldSuppress("e1", "hash1", 7000L))
    }

    private fun findVectorFile(): File {
        var dir: File? = File(System.getProperty("user.dir") ?: ".")
        while (dir != null) {
            val f = File(dir, "spec/protocol-vectors.json")
            if (f.exists()) return f
            dir = dir.parentFile
        }
        throw IllegalStateException("Could not locate spec/protocol-vectors.json")
    }
}
