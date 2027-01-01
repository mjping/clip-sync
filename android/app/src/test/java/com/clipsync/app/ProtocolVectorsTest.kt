package com.clipsync.app

import com.clipsync.app.clipboard.AndroidClipboardController
import com.clipsync.app.crypto.ClipboardPayload
import com.clipsync.app.crypto.SyncCrypto
import com.clipsync.app.data.DailyFileLogger
import com.clipsync.app.data.HistoryFtsMode
import com.clipsync.app.data.HistoryQueryPlanner
import com.clipsync.app.data.HistoryStore
import com.clipsync.app.data.SyncHistoryItem
import com.clipsync.app.protocol.BinaryChunkCodec
import com.clipsync.app.protocol.ChunkReassembler
import com.clipsync.app.protocol.FileAckMessage
import com.clipsync.app.protocol.FileCancelMessage
import com.clipsync.app.protocol.FileChunkHeader
import com.clipsync.app.protocol.FileDoneMessage
import com.clipsync.app.protocol.FileOfferMessage
import com.clipsync.app.protocol.FileStreamCodec
import com.clipsync.app.protocol.FileStreamFinal
import com.clipsync.app.protocol.FileStreamMeta
import com.clipsync.app.protocol.LanDiscoveryPacket
import com.clipsync.app.protocol.LoopGuard
import com.clipsync.app.protocol.P2pDataChannelCodec
import com.clipsync.app.protocol.P2pFrameReassembler
import com.clipsync.app.protocol.P2pFrameType
import com.clipsync.app.protocol.P2pSignalPayload
import com.clipsync.app.protocol.PairSecretsPayload
import com.clipsync.app.protocol.PeerInfo
import com.clipsync.app.protocol.PairingUri
import com.clipsync.app.protocol.ProtocolConstants
import com.clipsync.app.protocol.ProtocolJson
import com.clipsync.app.protocol.RelayUrlNormalizer
import com.clipsync.app.transport.WsHeartbeatPolicy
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
import java.io.FileInputStream
import java.security.GeneralSecurityException
import java.security.MessageDigest
import java.security.SecureRandom
import java.time.LocalDate
import java.time.ZoneOffset
import java.util.Base64
import java.util.UUID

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
    fun fileStreamProtocolPerChunkEncryptDecodeAndTamperResistanceWorks() {
        val keys = SyncCrypto.deriveKeys("ClipSync-Test-Vector-Key-2026_v1")
        val wrongKeys = SyncCrypto.deriveKeys("wrong-stream-key-999999")
        val baseNonce = SyncCrypto.fromHex("000102030405060708090a0b")

        // Must match C# DeriveStreamNonce outputs byte-for-byte
        assertEquals(
            "000102020405060708090a0b",
            SyncCrypto.toHexLower(SyncCrypto.deriveStreamNonce(baseNonce, ProtocolConstants.FILE_STREAM_NONCE_DOMAIN_OFFER, 0L))
        )
        assertEquals(
            "000102010405060708090a0b",
            SyncCrypto.toHexLower(SyncCrypto.deriveStreamNonce(baseNonce, ProtocolConstants.FILE_STREAM_NONCE_DOMAIN_CHUNK, 0L))
        )
        assertEquals(
            "000102010405060708090a0a",
            SyncCrypto.toHexLower(SyncCrypto.deriveStreamNonce(baseNonce, ProtocolConstants.FILE_STREAM_NONCE_DOMAIN_CHUNK, 1L))
        )
        assertEquals(
            "000102000405060708090a09",
            SyncCrypto.toHexLower(SyncCrypto.deriveStreamNonce(baseNonce, ProtocolConstants.FILE_STREAM_NONCE_DOMAIN_DONE, 2L))
        )

        val transferId = "01948a12bc34-stream01"
        val senderId = "win-test-01"
        val chunk0Plain = ByteArray(ProtocolConstants.FILE_STREAM_CHUNK_SIZE_BYTES).also { SecureRandom().nextBytes(it) }
        val chunk1Plain = "ClipSync streaming chunk test! 流式分片".toByteArray(Charsets.UTF_8)
        val totalBytes = chunk0Plain.size.toLong() + chunk1Plain.size.toLong()

        val meta = FileStreamMeta(
            transferId = transferId,
            senderId = senderId,
            senderName = "WorkPC",
            ts = 1735100005000L,
            fileName = "../../secret/4k-demo.mp4",
            mime = "video/mp4",
            totalBytes = totalBytes,
            chunkSize = ProtocolConstants.FILE_STREAM_CHUNK_SIZE_BYTES,
            totalChunks = 2L
        )

        val offer = FileOfferMessage(
            transferId = transferId,
            senderId = senderId,
            ts = meta.ts,
            totalBytes = totalBytes,
            chunkSize = meta.chunkSize,
            totalChunks = meta.totalChunks,
            baseNonce = Base64.getEncoder().encodeToString(baseNonce),
            encryptedMeta = Base64.getEncoder().encodeToString(SyncCrypto.encryptFileMeta(keys, baseNonce, meta))
        )

        FileStreamCodec.validateOffer(offer)
        val decryptedMeta = SyncCrypto.decryptFileMeta(keys, offer)
        assertEquals("4k-demo.mp4", decryptedMeta.fileName)
        assertEquals(totalBytes, decryptedMeta.totalBytes)

        // Outer totalBytes tamper must fail
        var outerMismatchFailed = false
        try {
            SyncCrypto.decryptFileMeta(keys, offer.copy(totalBytes = totalBytes + 1))
        } catch (_: GeneralSecurityException) {
            outerMismatchFailed = true
        }
        assertTrue(outerMismatchFailed)

        val c0 = SyncCrypto.encryptFileChunk(keys, baseNonce, transferId, senderId, 0L, false, chunk0Plain)
        val c1 = SyncCrypto.encryptFileChunk(keys, baseNonce, transferId, senderId, 1L, true, chunk1Plain)

        // Cross-platform OpenSSL/.NET reference ciphertext check from spec/protocol-vectors.json
        val vecRoot = ProtocolJson.json.parseToJsonElement(findVectorFile().readText()).jsonObject
        val streamVec = vecRoot["fileStreamChunkVector"]!!.jsonObject
        assertEquals(streamVec["expectedCiphertextAndTagHex"]!!.jsonPrimitive.content, SyncCrypto.toHexLower(c1))

        val f0 = FileStreamCodec.encodeChunkFrame(FileChunkHeader(transferId, senderId, 0L, false), c0)
        val f1 = FileStreamCodec.encodeChunkFrame(FileChunkHeader(transferId, senderId, 1L, true), c1)

        assertEquals(ProtocolConstants.BINARY_FRAME_TYPE_FILE_CHUNK, f0[0])
        val d0 = FileStreamCodec.decodeChunkFrame(f0)
        val d1 = FileStreamCodec.decodeChunkFrame(f1)

        val p0 = SyncCrypto.decryptFileChunk(keys, baseNonce, transferId, senderId, d0.header.chunkIndex, d0.header.isFinal, d0.ciphertextAndTag)
        val p1 = SyncCrypto.decryptFileChunk(keys, baseNonce, transferId, senderId, d1.header.chunkIndex, d1.header.isFinal, d1.ciphertextAndTag)
        assertArrayEquals(chunk0Plain, p0)
        assertArrayEquals(chunk1Plain, p1)

        // Anti-reorder, anti-truncation, wrong key, and bit-flip must fail
        assertTrue(runCatching {
            SyncCrypto.decryptFileChunk(keys, baseNonce, transferId, senderId, 1L, false, d0.ciphertextAndTag)
        }.isFailure)
        assertTrue(runCatching {
            SyncCrypto.decryptFileChunk(keys, baseNonce, transferId, senderId, 0L, true, d0.ciphertextAndTag)
        }.isFailure)
        assertTrue(runCatching {
            SyncCrypto.decryptFileChunk(wrongKeys, baseNonce, transferId, senderId, 1L, true, d1.ciphertextAndTag)
        }.isFailure)

        val corrupted = d1.ciphertextAndTag.copyOf()
        corrupted[0] = (corrupted[0].toInt() xor 0x80).toByte()
        assertTrue(runCatching {
            SyncCrypto.decryptFileChunk(keys, baseNonce, transferId, senderId, 1L, true, corrupted)
        }.isFailure)

        val digest = MessageDigest.getInstance("SHA-256").apply {
            update(p0)
            update(p1)
        }
        val shaHex = SyncCrypto.toHexLower(digest.digest())
        val finalMeta = FileStreamFinal(transferId, totalBytes, 2L, shaHex)
        val doneMsg = FileDoneMessage(
            transferId = transferId,
            senderId = senderId,
            totalBytes = totalBytes,
            totalChunks = 2L,
            encryptedFinal = Base64.getEncoder().encodeToString(SyncCrypto.encryptFileFinal(keys, baseNonce, senderId, finalMeta))
        )
        val decryptedFinal = SyncCrypto.decryptFileFinal(keys, baseNonce, doneMsg)
        assertEquals(shaHex, decryptedFinal.sha256)
        assertEquals(totalBytes, decryptedFinal.totalBytes)
    }

    @Test
    fun relayUrlNormalizerAcceptsDomainsIpPortsHttpHttpsAndFullWsUrls() {
        val validCases = listOf(
            "clip.example.com" to "wss://clip.example.com/ws",
            "Clip.Example.COM/" to "wss://clip.example.com/ws",
            "clip.example.com:8443" to "wss://clip.example.com:8443/ws",
            "clip.example.com:443" to "wss://clip.example.com/ws",
            "clip.example.com:80" to "ws://clip.example.com/ws",
            "clip.example.com/custom/ws" to "wss://clip.example.com/custom/ws",
            "https://clip.example.com" to "wss://clip.example.com/ws",
            "http://104.168.46.27:19528" to "ws://104.168.46.27:19528/ws",
            "104.168.46.27:19528" to "ws://104.168.46.27:19528/ws",
            "104.168.46.27:19528/" to "ws://104.168.46.27:19528/ws",
            "104.168.46.27:443" to "wss://104.168.46.27/ws",
            "104.168.46.27" to "ws://104.168.46.27/ws",
            "localhost:5000" to "ws://localhost:5000/ws",
            "[::1]:5000" to "ws://[::1]:5000/ws",
            "wss://clip.example.com/ws" to "wss://clip.example.com/ws",
            "ws://1.2.3.4:19528" to "ws://1.2.3.4:19528/ws"
        )
        for ((input, expected) in validCases) {
            val res = RelayUrlNormalizer.normalize(input)
            assertTrue("Expected '$input' to succeed: ${res.exceptionOrNull()?.message}", res.isSuccess)
            assertEquals(expected, res.getOrThrow())
        }

        val invalidCases = listOf(
            "",
            "   ",
            "ftp://clip.example.com",
            "clip example.com",
            "104.168.46.27:99999",
            "999.1.2.3:19528",
            "1.2.3.4:",
            "https://"
        )
        for (bad in invalidCases) {
            assertTrue("Expected '$bad' to fail", RelayUrlNormalizer.normalize(bad).isFailure)
        }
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

        val openBytes = LanDiscoveryPacket.encodeOpenDiscovery(
            LanDiscoveryPacket.TYPE_DISCOVER_ANNOUNCE, keys.groupId, "win-1", "PC", "windows", 19527, 1735100000000L
        )
        val openPkt = LanDiscoveryPacket.decodeOpenDiscovery(openBytes, openBytes.size, 1735100003000L)
        assertNotNull(openPkt)
        assertEquals("PC", openPkt!!.deviceName)
        assertEquals(19527, openPkt.wsPort)
        assertNull(LanDiscoveryPacket.decodeOpenDiscovery(openBytes, openBytes.size, 1735100500000L))

        // ECDH P-256 LAN pairing agreement + secrets AEAD round-trip
        val clientKp = SyncCrypto.createPairingKeyPair()
        val serverKp = SyncCrypto.createPairingKeyPair()
        val clientPub = SyncCrypto.exportPairingPublicKey(clientKp)
        val serverPub = SyncCrypto.exportPairingPublicKey(serverKp)
        val challengeNonce = "MTIzNDU2Nzg5MDEyMzQ1Njc4OTAxMjM0NTY3ODkwMTI="

        val clientSecret = SyncCrypto.derivePairingSharedSecret(clientKp, serverPub)
        val serverSecret = SyncCrypto.derivePairingSharedSecret(serverKp, clientPub)
        assertArrayEquals(clientSecret, serverSecret)

        val clientSas = SyncCrypto.computePairingSasCode(clientSecret, challengeNonce, clientPub, serverPub)
        val serverSas = SyncCrypto.computePairingSasCode(serverSecret, challengeNonce, clientPub, serverPub)
        assertEquals(6, clientSas.length)
        assertEquals(clientSas, serverSas)

        val secrets = PairSecretsPayload("sync-key-secret-value-123", "wss://clip.example.com/ws", "tok-99")
        val (pNonce, pCipher) = SyncCrypto.encryptPairSecrets(
            serverSecret, challengeNonce, clientPub, serverPub, "and-1", "win-1", secrets
        )
        val decryptedSecrets = SyncCrypto.decryptPairSecrets(
            clientSecret, challengeNonce, clientPub, serverPub, "and-1", "win-1", pNonce, pCipher
        )
        assertEquals(secrets, decryptedSecrets)
        assertTrue(runCatching {
            SyncCrypto.decryptPairSecrets(clientSecret, challengeNonce, clientPub, serverPub, "and-1", "win-other", pNonce, pCipher)
        }.isFailure)

        val guard = LoopGuard(5_000)
        guard.recordRemoteApply("e1", "hash1", 1000L)
        assertTrue(guard.shouldSuppress("e1", null, 2000L))
        assertTrue(guard.shouldSuppress(null, "hash1", 3000L))
        assertFalse(guard.shouldSuppress("e1", "hash1", 7000L))

        // Foreground fallback dedup: permanently suppress ClipSync-origin clips and repeated same-hash clips
        assertTrue(AndroidClipboardController.shouldSkipForegroundClip("evt-from-pc", "hash-new", "hash-old"))
        assertTrue(AndroidClipboardController.shouldSkipForegroundClip(null, "ABCD1234", "abcd1234"))
        assertTrue(AndroidClipboardController.shouldSkipForegroundClip("", "abcd1234", "abcd1234"))
        assertFalse(AndroidClipboardController.shouldSkipForegroundClip(null, "hash-new", "hash-old"))
        assertFalse(AndroidClipboardController.shouldSkipForegroundClip(null, "hash-new", null))
    }

    @Test
    fun dailyFileLoggerCleansOldDaysOnStartupRolloverAndCapsSize() {
        val tempDir = File(System.getProperty("java.io.tmpdir"), "clipsync-and-log-${UUID.randomUUID()}")
        tempDir.mkdirs()
        try {
            val old1 = File(tempDir, "clipsync-2026-12-24.log").apply { writeText("old1") }
            val old2 = File(tempDir, "clipsync-2026-12-25.log").apply { writeText("old2") }

            var nowMs = LocalDate.of(2026, 12, 26).atTime(10, 0).toInstant(ZoneOffset.UTC).toEpochMilli()
            val logger = DailyFileLogger(
                logDirectory = tempDir,
                filePrefix = "clipsync",
                maxDailyBytes = 64L * 1024L,
                enablePeriodicCleanup = false,
                nowMillisProvider = { nowMs },
                zoneId = ZoneOffset.UTC
            )

            assertFalse(old1.exists())
            assertFalse(old2.exists())

            logger.info("App", "started ok")
            logger.error("Net", "connect failed", IllegalStateException("boom"))

            val day1File = logger.getLogFile(LocalDate.of(2026, 12, 26))
            assertTrue(day1File.exists())
            val content = day1File.readText()
            assertTrue(content.contains("[INFO] [App] started ok"))
            assertTrue(content.contains("IllegalStateException: boom"))

            val filler = "x".repeat(2000)
            for (i in 0 until 45) {
                logger.info("Stress", "line-$i $filler")
            }
            assertTrue(day1File.length() <= 64L * 1024L)

            // Rollover to next day deletes yesterday's log
            nowMs = LocalDate.of(2026, 12, 27).atTime(0, 1).toInstant(ZoneOffset.UTC).toEpochMilli()
            logger.info("App", "next day entry")

            val day2File = logger.getLogFile(LocalDate.of(2026, 12, 27))
            assertFalse(day1File.exists())
            assertTrue(day2File.exists())
            assertTrue(day2File.readText().contains("next day entry"))
            logger.close()
        } finally {
            tempDir.deleteRecursively()
        }
    }

    @Test
    fun historyStoreKeepsOnlyLatestPendingBackfillAndPrunesByRetention() {
        val tempDir = File(System.getProperty("java.io.tmpdir"), "clipsync-hist-${UUID.randomUUID()}")
        try {
            var nowMs = 1_800_000_000_000L
            val historyFile = File(tempDir, "clipboard_history.json")
            val imageDir = File(tempDir, "synced_images")
            val store = HistoryStore(
                imageDir = imageDir,
                historyFile = historyFile,
                initialRetentionHours = 168,
                nowMillisProvider = { nowMs }
            )
            fun makeItem(id: String, ts: Long = nowMs) = SyncHistoryItem(
                eventId = id,
                timeMillis = ts,
                isIncoming = false,
                kind = ProtocolConstants.KIND_TEXT,
                mime = ProtocolConstants.MIME_TEXT_PLAIN,
                senderName = "Phone",
                previewText = id,
                fullText = id,
                imageFilePath = null,
                byteSize = id.length,
                transportLabel = "发送中",
                statusLabel = "发送中..."
            )

            store.add(makeItem("e1"))
            store.updateStatus("e1", "离线", "待补发", isError = false, isPendingBackfill = true)

            store.add(makeItem("e2"))
            store.supersedePendingBackfill(exceptEventId = "e2")
            store.updateStatus("e2", "离线", "待补发", isError = false, isPendingBackfill = true)

            val afterSecond = store.items.value.associateBy { it.eventId }
            assertEquals("未同步", afterSecond["e1"]!!.statusLabel)
            assertTrue(afterSecond["e1"]!!.isError)
            assertFalse(afterSecond["e1"]!!.isPendingBackfill)
            assertEquals("待补发", afterSecond["e2"]!!.statusLabel)
            assertFalse(afterSecond["e2"]!!.isError)
            assertTrue(afterSecond["e2"]!!.isPendingBackfill)

            // Reconnect backfill succeeds for e2
            store.resolvePendingBackfill("e2", "局域网", "已同步", isError = false, keepPendingBackfill = false)
            val afterDeliver = store.items.value.associateBy { it.eventId }
            assertEquals("局域网", afterDeliver["e2"]!!.transportLabel)
            assertEquals("已同步", afterDeliver["e2"]!!.statusLabel)
            assertFalse(afterDeliver["e2"]!!.isError)
            assertFalse(afterDeliver["e2"]!!.isPendingBackfill)

            // Relay-cached item superseded by newer remote clip
            store.add(makeItem("e3"))
            store.updateStatus("e3", "中转", "待补发", isError = false, isPendingBackfill = true)
            store.supersedePendingBackfill(exceptEventId = "e4")
            val afterRemote = store.items.value.associateBy { it.eventId }
            assertEquals("未同步", afterRemote["e3"]!!.statusLabel)
            assertTrue(afterRemote["e3"]!!.isError)
            assertFalse(afterRemote["e3"]!!.isPendingBackfill)

            // Unlimited count within retention window (> 50 items)
            store.clear()
            for (i in 1..75) {
                store.add(makeItem("bulk-$i", ts = nowMs - (i * 60_000L)))
            }
            assertEquals(75, store.items.value.size)

            // Add an older item (48h ago) and switch retention to 24h -> prunes only older item
            store.add(makeItem("old-48h", ts = nowMs - 48L * 3_600_000L))
            assertEquals(76, store.items.value.size)
            store.setRetentionHours(24)
            assertEquals(75, store.items.value.size)
            assertFalse(store.items.value.any { it.eventId == "old-48h" })

            // Persistence & cold-reload normalizes stale pending backfill
            store.add(makeItem("stale-pending", ts = nowMs))
            store.updateStatus("stale-pending", "离线", "待补发", isError = false, isPendingBackfill = true)
            val reloaded = HistoryStore(
                imageDir = imageDir,
                historyFile = historyFile,
                initialRetentionHours = 24,
                nowMillisProvider = { nowMs }
            )
            assertEquals(76, reloaded.items.value.size)
            val reloadedPending = reloaded.items.value.first { it.eventId == "stale-pending" }
            assertFalse(reloadedPending.isPendingBackfill)
            assertTrue(reloadedPending.isError)
            assertEquals("未同步", reloadedPending.statusLabel)

            // Retention 0 (forever) retains ancient records
            nowMs += 365L * 24L * 3_600_000L
            reloaded.setRetentionHours(0)
            reloaded.pruneExpired()
            assertEquals(76, reloaded.items.value.size)

            // Rich text payload round-trip (HTML + RTF)
            val richKeys = SyncCrypto.deriveKeys(SyncCrypto.generateSyncKey())
            val richPayload = ClipboardPayload.createRichText(
                eventId = "evt-rich-and",
                senderId = "and-1",
                senderName = "Phone",
                ts = nowMs,
                plainText = "Hello 富文本",
                html = "<b>Hello</b> <i>富文本</i>",
                rtf = "{\\rtf1\\ansi Hello}"
            )
            assertEquals(ProtocolConstants.KIND_TEXT, richPayload.kind)
            assertEquals(ProtocolConstants.MIME_RICH_TEXT_BUNDLE, richPayload.mime)
            val decRich = SyncCrypto.decryptEnvelope(richKeys, SyncCrypto.encryptPayload(richKeys, richPayload)).getRichText()
            assertEquals("Hello 富文本", decRich.text)
            assertEquals("<b>Hello</b> <i>富文本</i>", decRich.html)
            assertEquals("{\\rtf1\\ansi Hello}", decRich.rtf)

            // Pinning keeps text and image at top and survives expiration + clear
            val pinStore = HistoryStore(
                imageDir = imageDir,
                historyFile = File(tempDir, "pin_history.json"),
                initialRetentionHours = 24,
                nowMillisProvider = { nowMs }
            )
            pinStore.add(makeItem("p1", ts = nowMs - 40L * 3_600_000L).copy(isPinned = true, pinnedAtMillis = nowMs - 10_000L))
            pinStore.add(makeItem("u1", ts = nowMs - 1_000L))
            pinStore.add(makeItem("u2", ts = nowMs))
            val imgFile = pinStore.saveImageFile("img-p1", ProtocolConstants.MIME_IMAGE_PNG, byteArrayOf(1, 2, 3, 4))
            pinStore.add(
                makeItem("img-p1", ts = nowMs - 500L).copy(
                    kind = ProtocolConstants.KIND_IMAGE,
                    mime = ProtocolConstants.MIME_IMAGE_PNG,
                    previewText = "[图片 4 B]",
                    fullText = null,
                    imageFilePath = imgFile.absolutePath,
                    byteSize = 4
                )
            )
            assertEquals("p1", pinStore.items.value.first().eventId)

            assertTrue(pinStore.togglePin("u1"))
            nowMs += 100L
            assertTrue(pinStore.togglePin("img-p1"))
            assertEquals("img-p1", pinStore.items.value[0].eventId)
            assertEquals("u1", pinStore.items.value[1].eventId)
            assertEquals("p1", pinStore.items.value[2].eventId)
            assertEquals("u2", pinStore.items.value[3].eventId)

            // Clear removes unpinned u2, keeps pinned img-p1, u1, p1 and keeps pinned image file on disk
            val kept = pinStore.clear()
            assertEquals(3, kept)
            assertEquals(listOf("img-p1", "u1", "p1"), pinStore.items.value.map { it.eventId })
            assertTrue(imgFile.exists())

            // Verify SQLite FTS5 trigram query planner vs short-token fallback (content-only search)
            val trigramPlan = HistoryQueryPlanner.buildQuery("订单9527 ClipSync", "text", 100, 0, HistoryFtsMode.TRIGRAM)
            assertTrue(trigramPlan.usesFtsTrigram)
            assertTrue(trigramPlan.sql.contains("clipboard_history_fts MATCH ?"))
            assertTrue(trigramPlan.args.contains("content_text : \"订单9527\" AND content_text : \"ClipSync\""))

            val shortPlan = HistoryQueryPlanner.buildQuery("密码", "all", 100, 0, HistoryFtsMode.TRIGRAM)
            val shortWhere = shortPlan.sql.substringAfter("WHERE ").substringBefore(" ORDER BY")
            assertFalse(shortPlan.usesFtsTrigram)
            assertTrue(shortPlan.sql.contains("LEFT JOIN clipboard_history_body b"))
            assertFalse(shortWhere.contains("transport_label"))
            assertFalse(shortWhere.contains("sender_name"))
            assertTrue(shortPlan.sql.contains("LIMIT ? OFFSET ?"))

            // Status / direction words must be searched as plain text only (never as metadata clauses in WHERE)
            val dirPlan = HistoryQueryPlanner.buildQuery("收", "all", 100, 0, HistoryFtsMode.TRIGRAM)
            val dirWhere = dirPlan.sql.substringAfter("WHERE ").substringBefore(" ORDER BY")
            assertFalse(dirWhere.contains("is_incoming"))
            assertFalse(dirWhere.contains("is_pinned"))

            val statusPlan = HistoryQueryPlanner.buildQuery("未同步", "all", 100, 0, HistoryFtsMode.TRIGRAM)
            val statusWhere = statusPlan.sql.substringAfter("WHERE ").substringBefore(" ORDER BY")
            assertTrue(statusPlan.usesFtsTrigram)
            assertFalse(statusWhere.contains("is_error"))
            assertFalse(statusWhere.contains("is_pending_backfill"))
        } finally {
            tempDir.deleteRecursively()
        }
    }

    @Test
    fun deduplicationCache_removeAllowsRelayFallbackReentry() {
        val cache = com.clipsync.app.protocol.DeduplicationCache(capacity = 16)
        assertTrue(cache.tryMarkSeen("tx-fallback"))
        assertFalse(cache.tryMarkSeen("tx-fallback"))
        assertTrue(cache.remove("tx-fallback"))
        assertFalse(cache.hasSeen("tx-fallback"))
        assertTrue(cache.tryMarkSeen("tx-fallback"))
    }

    @Test
    fun wsHeartbeatPolicy_adaptsQueueLimitAndPongTimeoutForWeakNetworkTransfer() {
        assertEquals(512L * 1024L, WsHeartbeatPolicy.maxBinaryQueueBytes(isLanDirect = false))
        assertEquals(1024L * 1024L, WsHeartbeatPolicy.maxBinaryQueueBytes(isLanDirect = true))

        // Idle connection uses strict 10s pong timeout and does not tolerate missed pongs
        val idleBusy = WsHeartbeatPolicy.isTransferBusy(
            queueSizeBytes = 0L,
            lastBinarySendAtMs = 0L,
            hasSentBinary = false,
            nowMs = 30_000L,
            intervalMs = ProtocolConstants.HEARTBEAT_INTERVAL_MS
        )
        assertFalse(idleBusy)
        assertEquals(ProtocolConstants.PONG_TIMEOUT_MS, WsHeartbeatPolicy.effectivePongTimeoutMs(idleBusy))
        assertFalse(WsHeartbeatPolicy.shouldTreatInboundAsAlive(idleBusy, pingSentAtMs = 30_000L, lastInboundActivityMs = 31_000L))

        // Active upload (queued bytes or recent binary send) extends pong timeout and respects live inbound traffic
        val queuedBusy = WsHeartbeatPolicy.isTransferBusy(
            queueSizeBytes = 256L * 1024L,
            lastBinarySendAtMs = 0L,
            hasSentBinary = false,
            nowMs = 30_000L,
            intervalMs = ProtocolConstants.HEARTBEAT_INTERVAL_MS
        )
        assertTrue(queuedBusy)
        assertEquals(WsHeartbeatPolicy.TRANSFER_PONG_TIMEOUT_MS, WsHeartbeatPolicy.effectivePongTimeoutMs(queuedBusy))

        val recentSendBusy = WsHeartbeatPolicy.isTransferBusy(
            queueSizeBytes = 0L,
            lastBinarySendAtMs = 20_000L,
            hasSentBinary = true,
            nowMs = 30_000L,
            intervalMs = ProtocolConstants.HEARTBEAT_INTERVAL_MS
        )
        assertTrue(recentSendBusy)
        assertTrue(WsHeartbeatPolicy.shouldTreatInboundAsAlive(recentSendBusy, pingSentAtMs = 30_000L, lastInboundActivityMs = 32_000L))
        // Truly dead connection with no inbound traffic after ping still fails
        assertFalse(WsHeartbeatPolicy.shouldTreatInboundAsAlive(recentSendBusy, pingSentAtMs = 30_000L, lastInboundActivityMs = 29_000L))
    }

    @Test
    fun historyQueryPlanner_detectsActualFtsTokenizerAndCountsCodePoints() {
        assertEquals(
            HistoryFtsMode.TRIGRAM,
            HistoryQueryPlanner.detectFtsModeFromCreateSql(
                "CREATE VIRTUAL TABLE clipboard_history_fts USING fts5(content_text, sender_name, tokenize='trigram')"
            )
        )
        assertEquals(
            HistoryFtsMode.UNICODE61,
            HistoryQueryPlanner.detectFtsModeFromCreateSql(
                "CREATE VIRTUAL TABLE clipboard_history_fts USING fts5(content_text, sender_name, tokenize='unicode61')"
            )
        )
        assertEquals(
            HistoryFtsMode.UNICODE61,
            HistoryQueryPlanner.detectFtsModeFromCreateSql(
                "CREATE VIRTUAL TABLE clipboard_history_fts USING fts5(content_text, sender_name)"
            )
        )
        assertEquals(HistoryFtsMode.NONE, HistoryQueryPlanner.detectFtsModeFromCreateSql(null))
        assertEquals(HistoryFtsMode.NONE, HistoryQueryPlanner.detectFtsModeFromCreateSql(""))

        // Two emojis = 4 UTF-16 chars but only 2 Unicode code points -> must fall back to LIKE instead of FTS5 trigram
        val twoEmojis = "\uD83D\uDE00\uD83D\uDE01"
        assertEquals(4, twoEmojis.length)
        assertEquals(2, twoEmojis.codePointCount(0, twoEmojis.length))
        val twoEmojiPlan = HistoryQueryPlanner.buildQuery(twoEmojis, "all", 50, 0, HistoryFtsMode.TRIGRAM)
        assertFalse(twoEmojiPlan.usesFtsTrigram)
        assertTrue(twoEmojiPlan.sql.contains("LIKE ?"))

        // Three emojis = 3 Unicode code points -> eligible for FTS5 trigram
        val threeEmojis = "\uD83D\uDE00\uD83D\uDE01\uD83D\uDE02"
        val threeEmojiPlan = HistoryQueryPlanner.buildQuery(threeEmojis, "all", 50, 0, HistoryFtsMode.TRIGRAM)
        assertTrue(threeEmojiPlan.usesFtsTrigram)
        assertTrue(threeEmojiPlan.sql.contains("clipboard_history_fts MATCH ?"))
    }

    @Test
    fun historyStore_cleansOrphanedImageOnDedupAndInForeverRetention() {
        val tempDir = File(System.getProperty("java.io.tmpdir"), "clipsync-img-dedup-${UUID.randomUUID()}")
        try {
            var nowMs = 1_800_000_000_000L
            val historyFile = File(tempDir, "clipboard_history.json")
            val imageDir = File(tempDir, "synced_images")
            val store = HistoryStore(
                imageDir = imageDir,
                historyFile = historyFile,
                initialRetentionHours = 0, // 永久保留模式
                nowMillisProvider = { nowMs }
            )

            val img1 = store.saveImageFile("evt-img-1", ProtocolConstants.MIME_IMAGE_PNG, byteArrayOf(1, 2, 3, 4))
            store.add(
                SyncHistoryItem(
                    eventId = "evt-img-1",
                    timeMillis = nowMs,
                    isIncoming = true,
                    kind = ProtocolConstants.KIND_IMAGE,
                    mime = ProtocolConstants.MIME_IMAGE_PNG,
                    senderName = "PC",
                    previewText = "[图片 4 B]",
                    fullText = null,
                    imageFilePath = img1.absolutePath,
                    byteSize = 4,
                    transportLabel = "局域网",
                    statusLabel = "已同步",
                    contentSha = "deadbeef01"
                )
            )
            assertTrue(img1.exists())

            // Duplicate unpinned image replaces evt-img-1 and immediately deletes orphaned img1 file even in forever retention
            nowMs += 1_000L
            val img2 = store.saveImageFile("evt-img-2", ProtocolConstants.MIME_IMAGE_PNG, byteArrayOf(1, 2, 3, 4))
            store.add(
                SyncHistoryItem(
                    eventId = "evt-img-2",
                    timeMillis = nowMs,
                    isIncoming = true,
                    kind = ProtocolConstants.KIND_IMAGE,
                    mime = ProtocolConstants.MIME_IMAGE_PNG,
                    senderName = "PC",
                    previewText = "[图片 4 B]",
                    fullText = null,
                    imageFilePath = img2.absolutePath,
                    byteSize = 4,
                    transportLabel = "局域网",
                    statusLabel = "已同步",
                    contentSha = "deadbeef01"
                )
            )
            assertFalse("Deduplicated unpinned image file should be deleted immediately", img1.exists())
            assertTrue(img2.exists())

            // Pin evt-img-2, then add another copy evt-img-3 -> pinned img2 survives alongside img3
            assertTrue(store.togglePin("evt-img-2"))
            nowMs += 1_000L
            val img3 = store.saveImageFile("evt-img-3", ProtocolConstants.MIME_IMAGE_PNG, byteArrayOf(1, 2, 3, 4))
            store.add(
                SyncHistoryItem(
                    eventId = "evt-img-3",
                    timeMillis = nowMs,
                    isIncoming = true,
                    kind = ProtocolConstants.KIND_IMAGE,
                    mime = ProtocolConstants.MIME_IMAGE_PNG,
                    senderName = "PC",
                    previewText = "[图片 4 B]",
                    fullText = null,
                    imageFilePath = img3.absolutePath,
                    byteSize = 4,
                    transportLabel = "局域网",
                    statusLabel = "已同步",
                    contentSha = "deadbeef01"
                )
            )
            assertTrue(img2.exists())
            assertTrue(img3.exists())

            // Stray unreferenced orphan file is reclaimed on startup even under forever retention (hours == 0)
            val strayOrphan = File(imageDir, "stray-orphan.png").apply { writeBytes(byteArrayOf(9, 9, 9)) }
            assertTrue(strayOrphan.exists())
            HistoryStore(
                imageDir = imageDir,
                historyFile = historyFile,
                initialRetentionHours = 0,
                nowMillisProvider = { nowMs }
            )
            assertFalse("Stray orphan image must be cleaned up even when retention is forever", strayOrphan.exists())
            assertTrue(img2.exists())
            assertTrue(img3.exists())
        } finally {
            tempDir.deleteRecursively()
        }
    }

    @Test
    fun p2pSignalCryptoAndSubFrameCodecWorks() {
        val keys = SyncCrypto.deriveKeys("ClipSync-Test-Vector-Key-2026_v1")
        val wrongKeys = SyncCrypto.deriveKeys("wrong-p2p-key-1234567890")
        val nonce = SyncCrypto.fromHex("000102030405060708090a0b")

        val payload = P2pSignalPayload(
            kind = P2pSignalPayload.KIND_CANDIDATE,
            candidate = "candidate:1 1 UDP 2130706431 2001:db8::1 54321 typ host",
            mid = "0"
        )
        val msg = SyncCrypto.encryptP2pSignal(
            keys = keys,
            sessionId = "p2p-sess-01",
            senderId = "win-test-01",
            targetDeviceId = "android-test-01",
            seq = 7L,
            payload = payload,
            deterministicNonce = nonce
        )

        assertEquals("p2p_signal", msg.t)
        val decrypted = SyncCrypto.decryptP2pSignal(keys, msg)
        assertEquals(P2pSignalPayload.KIND_CANDIDATE, decrypted.kind)
        assertEquals(payload.candidate, decrypted.candidate)
        assertEquals("0", decrypted.mid)

        // Wrong key or tampered AAD must fail
        var failedWrongKey = false
        try { SyncCrypto.decryptP2pSignal(wrongKeys, msg) } catch (_: GeneralSecurityException) { failedWrongKey = true }
        assertTrue(failedWrongKey)

        var failedTamperedTarget = false
        try { SyncCrypto.decryptP2pSignal(keys, msg.copy(targetDeviceId = "evil-peer")) } catch (_: GeneralSecurityException) { failedTamperedTarget = true }
        assertTrue(failedTamperedTarget)

        // Sub-framing 256 KiB + 128 B -> 9 sub-frames
        val bigPayload = ByteArray(ProtocolConstants.FILE_STREAM_CHUNK_SIZE_BYTES + 128).also { SecureRandom().nextBytes(it) }
        val parts = P2pDataChannelCodec.splitMessage(P2pFrameType.BINARY_FILE_CHUNK, 42L, bigPayload)
        assertEquals(9, parts.size)

        val reassembler = P2pFrameReassembler()
        for (i in parts.lastIndex downTo 1) {
            assertNull(reassembler.addSubFrame(parts[i]))
        }
        val done = reassembler.addSubFrame(parts[0])
        assertNotNull(done)
        assertEquals(P2pFrameType.BINARY_FILE_CHUNK, done!!.type)
        assertEquals(42L, done.messageId)
        assertArrayEquals(bigPayload, done.payload)

        // Keepalive ping/pong
        val ping = P2pDataChannelCodec.encodeKeepalive(P2pFrameType.KEEPALIVE_PING, 100L, 1735100099999L)
        val pingDone = reassembler.addSubFrame(ping)
        assertNotNull(pingDone)
        assertEquals(1735100099999L, P2pDataChannelCodec.decodeKeepaliveTimestamp(pingDone!!.payload))

        // STUN server resolution
        val defaults = P2pDataChannelCodec.resolveStunServers(null, "wss://clip.example.com/ws", 3478)
        assertEquals("stun:clip.example.com:3478", defaults[0])
        assertTrue("stun:stun.chat.bilibili.com:3478" in defaults)
        assertTrue("stun:stun.cloudflare.com:3478" in defaults)
        assertTrue("stun:stun.nextcloud.com:443" in defaults)
        assertFalse("stun:stun.hitv.com:3478" in defaults)

        assertEquals("clip.example.com" to 3478, P2pDataChannelCodec.parseStunHostPort("stun:clip.example.com:3478"))
        assertEquals("2001:db8::1" to 3479, P2pDataChannelCodec.parseStunHostPort("stun:[2001:db8::1]:3479"))

        val custom = P2pDataChannelCodec.resolveStunServers("my.stun.local, stun:[2001:db8::1]:3479, bad://ignore", "wss://clip.example.com/ws", 3478)
        assertEquals(listOf("stun:my.stun.local:3478", "stun:[2001:db8::1]:3479", "stun:clip.example.com:3478"), custom)

        // Legacy PeerInfo without capabilities
        val legacyPeer = ProtocolJson.decode<PeerInfo>("""{"deviceId":"old-1","deviceName":"OldPhone","platform":"android"}""")
        assertFalse(legacyPeer.supportsCapability(ProtocolConstants.CAPABILITY_P2P_V1))
    }

    @Test
    fun fileResumeFingerprintAndWireCompat_matchCrossPlatformVectors() {
        val tempDir = File(System.getProperty("java.io.tmpdir"), "clipsync-fp-test-${System.nanoTime()}").apply { mkdirs() }
        try {
            val smallFile = File(tempDir, "small.bin")
            val small = ByteArray(100_000) { i -> ((i * 31 + 17) and 0xFF).toByte() }
            smallFile.writeBytes(small)
            val smallFp = FileInputStream(smallFile).use { fis ->
                FileStreamCodec.computeFileFingerprint(fis.channel, small.size.toLong())
            }
            assertEquals("fbafec83259d936ed81433ea7a9cd5d16a59f43274af461da5f6c2f1943186af", smallFp)

            val largeFile = File(tempDir, "large.bin")
            val large = ByteArray(600_000) { i -> ((i * 131 + 7) and 0xFF).toByte() }
            largeFile.writeBytes(large)
            val largeFp = FileInputStream(largeFile).use { fis ->
                FileStreamCodec.computeFileFingerprint(fis.channel, large.size.toLong())
            }
            assertEquals("f02bb90072fdfdabc529bfa29506f59d211a0f6d996fef48a00b69dc02af2032", largeFp)

            val resumeKey = FileStreamCodec.computeResumeKey("win-dev-01", "archive.zip", 600_000L, 262_144, largeFp)
            assertEquals("dc2bfe928805d9ae150c4891b32a9f99", resumeKey)

            // Legacy JSON without optional resume/pause fields must decode cleanly
            val legacyMeta = ProtocolJson.decode<FileStreamMeta>(
                """{"transferId":"t1","senderId":"s1","senderName":"PC","ts":1,"fileName":"a.bin","mime":"application/octet-stream","totalBytes":10,"chunkSize":262144,"totalChunks":1}"""
            )
            assertNull(legacyMeta.fileFingerprint)

            val legacyAck = ProtocolJson.decode<FileAckMessage>(
                """{"t":"file_ack","transferId":"t1","senderId":"s1","receiverId":"r1","ackedChunk":3,"accepted":true,"completed":false}"""
            )
            assertFalse(legacyAck.resumeRequest)

            val legacyCancel = ProtocolJson.decode<FileCancelMessage>(
                """{"t":"file_cancel","transferId":"t1","senderId":"s1","actorId":"r1","reason":"cancelled"}"""
            )
            assertFalse(legacyCancel.pause)

            // New pause & resumeRequest fields round-trip cleanly
            val pauseJson = ProtocolJson.encode(
                FileCancelMessage(transferId = "t1", senderId = "s1", actorId = "r1", targetDeviceId = "s1", reason = "paused", pause = true)
            )
            assertTrue(ProtocolJson.decode<FileCancelMessage>(pauseJson).pause)

            val resumeReqJson = ProtocolJson.encode(
                FileAckMessage(transferId = "t1", senderId = "s1", receiverId = "r1", ackedChunk = 5L, accepted = true, completed = false, reason = resumeKey, resumeRequest = true)
            )
            val decodedReq = ProtocolJson.decode<FileAckMessage>(resumeReqJson)
            assertTrue(decodedReq.resumeRequest)
            assertEquals(resumeKey, decodedReq.reason)
        } finally {
            tempDir.deleteRecursively()
        }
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
