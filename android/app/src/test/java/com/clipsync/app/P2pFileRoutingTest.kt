package com.clipsync.app

import com.clipsync.app.crypto.SyncCrypto
import com.clipsync.app.protocol.FileChunkHeader
import com.clipsync.app.protocol.FileStreamCodec
import com.clipsync.app.protocol.P2pDataChannelCodec
import com.clipsync.app.protocol.P2pFrameReassembler
import com.clipsync.app.protocol.P2pFrameType
import com.clipsync.app.protocol.ProtocolConstants
import com.clipsync.app.transport.FileStreamTransferManager
import com.clipsync.app.transport.P2pTransportManager
import com.clipsync.app.transport.StreamTransportChannel
import com.clipsync.app.transport.StreamTransportKind
import com.clipsync.app.transport.StunServerSelector
import kotlinx.coroutines.delay
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.nio.ByteBuffer
import java.util.Random
import java.util.concurrent.CountDownLatch
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.atomic.AtomicReference

class P2pFileRoutingTest {

    @Test
    fun combinedTransportLabelsCoverAllSingleAndMixedCombinations() {
        assertEquals("离线", FileStreamTransferManager.formatCombinedTransportLabel(hasLan = false, hasP2p = false, hasRelay = false))
        assertEquals("局域网", FileStreamTransferManager.formatCombinedTransportLabel(hasLan = true, hasP2p = false, hasRelay = false))
        assertEquals("P2P 直连", FileStreamTransferManager.formatCombinedTransportLabel(hasLan = false, hasP2p = true, hasRelay = false))
        assertEquals("中转", FileStreamTransferManager.formatCombinedTransportLabel(hasLan = false, hasP2p = false, hasRelay = true))
        assertEquals("局域网+P2P", FileStreamTransferManager.formatCombinedTransportLabel(hasLan = true, hasP2p = true, hasRelay = false))
        assertEquals("局域网+中转", FileStreamTransferManager.formatCombinedTransportLabel(hasLan = true, hasP2p = false, hasRelay = true))
        assertEquals("P2P+中转", FileStreamTransferManager.formatCombinedTransportLabel(hasLan = false, hasP2p = true, hasRelay = true))
        assertEquals("局域网+P2P+中转", FileStreamTransferManager.formatCombinedTransportLabel(hasLan = true, hasP2p = true, hasRelay = true))
    }

    @Test
    fun streamTransportChannelThreeTierFlagsAreMutuallyExclusive() {
        val lan = StreamTransportChannel("lan:1", "局域网", StreamTransportKind.LAN, listOf("p1"), { true }, { true })
        val p2p = StreamTransportChannel("p2p:p1", "P2P 直连", StreamTransportKind.P2P, listOf("p1"), { true }, { true })
        val relay = StreamTransportChannel("relay", "中转", StreamTransportKind.RELAY, listOf("p1"), { true }, { true })

        assertTrue(lan.isLan && !lan.isP2p && !lan.isRelay)
        assertTrue(!p2p.isLan && p2p.isP2p && !p2p.isRelay)
        assertTrue(!relay.isLan && !relay.isP2p && relay.isRelay)
    }

    @Test
    fun candidateFilterDropsLoopbackAndLinkLocalButAllowsGlobalIpv6AndSrflx() {
        assertTrue(P2pTransportManager.shouldFilterCandidate("candidate:1 1 UDP 2130706431 127.0.0.1 54321 typ host"))
        assertTrue(P2pTransportManager.shouldFilterCandidate("candidate:2 1 UDP 2130706431 169.254.10.2 54321 typ host"))
        assertTrue(P2pTransportManager.shouldFilterCandidate("candidate:3 1 UDP 2130706431 fe80::1%wlan0 54321 typ host"))

        assertFalse(P2pTransportManager.shouldFilterCandidate("candidate:4 1 UDP 2130706431 240e:390:1234::56 54321 typ host"))
        assertFalse(P2pTransportManager.shouldFilterCandidate("candidate:5 1 UDP 1694498815 203.0.113.10 41234 typ srflx raddr 192.168.1.5 rport 54321"))
        assertFalse(P2pTransportManager.shouldFilterCandidate("candidate:6 1 UDP 2130706431 192.168.1.5 54321 typ host"))
    }

    @Test
    fun copyBinaryPayloadIsolatesCopiedBytesWhenDirectBufferIsImmediatelyReused() {
        assertNull(P2pTransportManager.copyBinaryPayload(ByteBuffer.allocateDirect(0)))

        val keys = SyncCrypto.deriveKeys("p2p-direct-buffer-copy-regression-key")
        val baseNonce = SyncCrypto.generateStreamBaseNonce()
        val transferId = "tx-uaf-regression"
        val senderId = "win-sender"
        val rng = Random(42L)
        val chunkCount = 4
        val chunkSize = ProtocolConstants.FILE_STREAM_CHUNK_SIZE_BYTES
        val expectedChunks = List(chunkCount) { ByteArray(chunkSize).also { rng.nextBytes(it) } }

        val reusableDirect = ByteBuffer.allocateDirect(ProtocolConstants.P2P_SUB_FRAME_PAYLOAD_BYTES + P2pDataChannelCodec.HEADER_BYTES)
        val reassembler = P2pFrameReassembler()
        val worker = Executors.newSingleThreadExecutor()
        val received = ArrayList<ByteArray>(chunkCount)
        val failure = AtomicReference<Throwable?>(null)
        val done = CountDownLatch(chunkCount)

        try {
            var msgId = 0L
            for (idx in 0 until chunkCount) {
                val isFinal = idx == chunkCount - 1
                val cipher = SyncCrypto.encryptFileChunk(
                    keys = keys,
                    baseNonce = baseNonce,
                    transferId = transferId,
                    senderId = senderId,
                    chunkIndex = idx.toLong(),
                    isFinal = isFinal,
                    plaintext = expectedChunks[idx]
                )
                val fileFrame = FileStreamCodec.encodeChunkFrame(
                    FileChunkHeader(transferId, senderId, idx.toLong(), isFinal),
                    cipher
                )
                val subFrames = P2pDataChannelCodec.splitMessage(P2pFrameType.BINARY_FILE_CHUNK, ++msgId, fileFrame)

                for (sf in subFrames) {
                    reusableDirect.clear()
                    reusableDirect.put(sf)
                    reusableDirect.flip()

                    val copied = P2pTransportManager.copyBinaryPayload(reusableDirect)!!

                    // Simulate native libdatachannel immediately freeing/overwriting buffer upon callback return.
                    reusableDirect.clear()
                    for (i in 0 until sf.size) {
                        reusableDirect.put(0xA5.toByte())
                    }

                    worker.execute {
                        try {
                            val completed = reassembler.addSubFrame(copied) ?: return@execute
                            val decoded = FileStreamCodec.decodeChunkFrame(completed.payload)
                            assertEquals(received.size.toLong(), decoded.header.chunkIndex)
                            val plain = SyncCrypto.decryptFileChunk(
                                keys = keys,
                                baseNonce = baseNonce,
                                transferId = transferId,
                                senderId = senderId,
                                chunkIndex = decoded.header.chunkIndex,
                                isFinal = decoded.header.isFinal,
                                ciphertextAndTag = decoded.ciphertextAndTag
                            )
                            received.add(plain)
                            done.countDown()
                        } catch (t: Throwable) {
                            failure.compareAndSet(null, t)
                            done.countDown()
                        }
                    }
                }
            }

            assertTrue("Timed out waiting for async reassembly", done.await(10, TimeUnit.SECONDS))
            failure.get()?.let { throw AssertionError("Unexpected decode/decrypt failure", it) }
            assertEquals(chunkCount, received.size)
            for (i in 0 until chunkCount) {
                assertArrayEquals("Chunk $i mismatch", expectedChunks[i], received[i])
            }
        } finally {
            worker.shutdownNow()
        }
    }

    @Test
    fun stunServerSelectorPrefersPrimaryWithinGraceAndFallsBackWhenBlocked() = runBlocking {
        // Verify Binding Request matches libjuice's 40B SOFTWARE("libjuice") + FINGERPRINT wire format.
        val knownTxId = SyncCrypto.fromHex("ccfbc10fd5bfdd21fad4ceee")
        val probePacket = StunServerSelector.buildBindingRequest(knownTxId)
        assertEquals(
            "000100142112a442ccfbc10fd5bfdd21fad4ceee802200086c69626a75696365802800049385ac4e",
            SyncCrypto.toHexLower(probePacket)
        )

        val candidates = listOf(
            "stun:relay.example.com:3478",
            "stun:stun.chat.bilibili.com:3478",
            "stun:stun.cloudflare.com:3478"
        )

        val probeCalls = AtomicInteger(0)
        val selector = StunServerSelector(
            probeFunc = { uri ->
                probeCalls.incrementAndGet()
                if (uri == candidates[0]) {
                    delay(80L)
                    true
                } else {
                    delay(15L)
                    true
                }
            },
            primaryGraceMs = 250L,
            probeTimeoutMs = 1_000L
        )

        val chosen = selector.select(candidates)
        assertEquals(listOf(candidates[0]), chosen)
        assertEquals(listOf(candidates[0]), selector.getCached(candidates))

        val callsAfterFirst = probeCalls.get()
        assertEquals(listOf(candidates[0]), selector.select(candidates))
        assertEquals(callsAfterFirst, probeCalls.get())

        val fallbackSelector = StunServerSelector(
            probeFunc = { uri ->
                when (uri) {
                    candidates[0] -> {
                        delay(5_000L)
                        false
                    }
                    candidates[1] -> false
                    else -> {
                        delay(20L)
                        true
                    }
                }
            },
            primaryGraceMs = 120L,
            probeTimeoutMs = 800L
        )

        val fallbackChosen = fallbackSelector.select(candidates)
        assertEquals(listOf(candidates[2]), fallbackChosen)
        assertEquals(listOf(candidates[2]), fallbackSelector.getCached(candidates))

        val allFailSelector = StunServerSelector(
            probeFunc = { false },
            primaryGraceMs = 80L,
            probeTimeoutMs = 400L
        )

        assertEquals(listOf(candidates[0]), allFailSelector.select(candidates))
        assertNull(allFailSelector.getCached(candidates))
    }
}
