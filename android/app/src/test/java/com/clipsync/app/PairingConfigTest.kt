package com.clipsync.app

import com.clipsync.app.crypto.SyncCrypto
import com.clipsync.app.data.AppConfig
import com.clipsync.app.protocol.PairingInfo
import com.clipsync.app.protocol.RelayUrlNormalizer
import com.clipsync.app.transport.ManagedWsClient
import com.clipsync.app.transport.WsClientState
import com.clipsync.app.ui.ShareReceiveActivity
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit

class PairingConfigTest {
    private val current = AppConfig(
        deviceId = "phone", deviceName = "Phone", syncKey = "original",
        roomName = "薄荷工坊",
        relayEnabled = true, relayUrl = "relay.example.com", relayToken = "test",
        lanHint = "192.0.2.1:19527", lanUdpPort = 19528,
        autoStartOnBoot = true, syncEnabled = false, historyRetentionHours = 72
    )

    @Test
    fun disabledRelayKeepsSavedServerSettingsWhenSavingOtherInputs() {
        val off = current.copy(relayEnabled = false)
        assertEquals("", off.effectiveRelayUrl)
        assertEquals("", off.effectiveRelayToken)
        assertEquals(off, off.withSettingsInputs("Phone", "draft.example.com", "draft", off.lanHint))
        val edited = off.withSettingsInputs(" New name ", "draft.example.com", "draft", off.lanHint)
        assertEquals(off.copy(deviceName = "New name"), edited)
        assertEquals(current.effectiveRelayUrl, edited.copy(relayEnabled = true).effectiveRelayUrl)
    }

    @Test
    fun settingsInputsDetectChangesAndPreserveImmediatelySavedPreferences() {
        val saved = current.copy(syncEnabled = true, historyRetentionHours = 24, autoCheckUpdatesOnStartup = false)
        val edited = saved.withSettingsInputs("Phone", "new.example.com", "updated", "192.0.2.2:19527")
        assertEquals(saved.copy(relayUrl = "new.example.com", relayToken = "updated", lanHint = "192.0.2.2:19527"), edited)
        assertEquals(saved, saved.withSettingsInputs(" Phone ", current.relayUrl, current.relayToken, current.lanHint))
        assertEquals(saved, saved.withSettingsInputs("", current.relayUrl, current.relayToken, current.lanHint))
    }

    @Test
    fun enteringKeyOnlyChangesTheKey() {
        val updated = current.withPairingKey("  changed1  ")
        assertEquals(
            current.copy(syncKey = "changed1", savedRooms = updated.savedRooms),
            updated
        )
        assertEquals("changed1", updated.savedRooms.first().syncKey)
    }

    @Test
    fun scanningImportsNetworkFieldsAndPreservesLocalPreferences() {
        val info = PairingInfo("changed1", "clip.example.com", "abc", "192.0.2.2:19527", roomName = "星云驿站")
        val scanned = current.withScannedPairing(info)
        assertEquals(
            current.copy(
                syncKey = "changed1",
                roomName = "星云驿站",
                savedRooms = scanned.savedRooms,
                relayUrl = "clip.example.com",
                relayToken = "abc",
                lanHint = "192.0.2.2:19527"
            ),
            scanned
        )
        val lanOnly = current.withScannedPairing(PairingInfo("changed1", null, null, null))
        assertEquals(
            current.copy(
                syncKey = "changed1",
                savedRooms = lanOnly.savedRooms,
                relayEnabled = false,
                relayUrl = "",
                relayToken = "",
                lanHint = ""
            ),
            lanOnly
        )
    }

    @Test
    fun invalidInputIsRejectedBeforeSaving() {
        assertThrows(IllegalArgumentException::class.java) { current.withPairingKey(" 1234567 ") }
        assertThrows(IllegalArgumentException::class.java) {
            current.withScannedPairing(PairingInfo("short", null, null, null))
        }
        assertThrows(IllegalArgumentException::class.java) {
            current.withScannedPairing(PairingInfo("changed1", "invalid url", null, null))
        }
        assertThrows(IllegalArgumentException::class.java) {
            current.withScannedPairing(PairingInfo("changed1", null, null, "http://192.168.1.5:19527"))
        }
        assertThrows(IllegalArgumentException::class.java) {
            current.withScannedPairing(PairingInfo("changed1", null, null, "192.168.1.5:99999"))
        }
        assertThrows(IllegalArgumentException::class.java) {
            current.withScannedPairing(PairingInfo("changed1", null, null, "192.168.1.5 : 19527"))
        }
    }

    @Test
    fun normalizeLanWsUrl_validatesAndNormalizesLanEndpoints() {
        assertEquals("ws://192.168.1.10:19527/ws", RelayUrlNormalizer.normalizeLanWsUrl("192.168.1.10:19527").getOrThrow())
        assertEquals("ws://[::1]:19527/ws", RelayUrlNormalizer.normalizeLanWsUrl("[::1]:19527").getOrThrow())
        assertEquals("ws://0:0:0:0:0:ffff:192.168.1.1:19527/ws".replace("0:0:0:0:0:ffff:192.168.1.1", "[0:0:0:0:0:ffff:192.168.1.1]"),
            RelayUrlNormalizer.normalizeLanWsUrl("[0:0:0:0:0:ffff:192.168.1.1]:19527").getOrThrow())
        assertEquals("ws://my-pc.local:19527/ws", RelayUrlNormalizer.normalizeLanWsUrl("ws://my-pc.local:19527").getOrThrow())
        assertEquals("wss://192.168.1.10:19527/custom", RelayUrlNormalizer.normalizeLanWsUrl("wss://192.168.1.10:19527/custom").getOrThrow())

        assertTrue(RelayUrlNormalizer.normalizeLanWsUrl("").isFailure)
        assertTrue(RelayUrlNormalizer.normalizeLanWsUrl("192.168.1.10").isFailure)
        assertTrue(RelayUrlNormalizer.normalizeLanWsUrl("http://192.168.1.10:19527").isFailure)
        assertTrue(RelayUrlNormalizer.normalizeLanWsUrl("192.168.1.10:70000").isFailure)
        assertTrue(RelayUrlNormalizer.normalizeLanWsUrl("192.168.1.10 :19527").isFailure)
        assertTrue(RelayUrlNormalizer.normalizeLanWsUrl("[:1::2]:19527").isFailure)
        assertTrue(RelayUrlNormalizer.normalizeLanWsUrl("[1.2.3.4::1]:19527").isFailure)
    }

    @Test
    fun shareUriValidation_blocksFileSchemeAndOwnProviders() {
        val pkg = "com.clipsync.app"
        assertTrue(ShareReceiveActivity.isSafeShareUriParts("content", "com.android.providers.media.documents", pkg))
        assertTrue(ShareReceiveActivity.isSafeShareUriParts("content", "com.tencent.mm.external.fileprovider", pkg))
        assertTrue(ShareReceiveActivity.isSafeShareUriParts("content", "com.clipsync.appother.provider", pkg))

        assertFalse(ShareReceiveActivity.isSafeShareUriParts("file", "", pkg))
        assertFalse(ShareReceiveActivity.isSafeShareUriParts("file", null, pkg))
        assertFalse(ShareReceiveActivity.isSafeShareUriParts("android.resource", pkg, pkg))
        assertFalse(ShareReceiveActivity.isSafeShareUriParts("content", null, pkg))
        assertFalse(ShareReceiveActivity.isSafeShareUriParts("content", "", pkg))
        assertFalse(ShareReceiveActivity.isSafeShareUriParts("content", pkg, pkg))
        assertFalse(ShareReceiveActivity.isSafeShareUriParts("content", "$pkg.fileprovider", pkg))
        assertFalse(ShareReceiveActivity.isSafeShareUriParts("content", "COM.CLIPSYNC.APP.FILEPROVIDER", pkg))
        assertFalse(ShareReceiveActivity.isSafeShareUriParts("content", "0@$pkg.fileprovider", pkg))
        assertFalse(ShareReceiveActivity.isSafeShareUriParts("content", "10@$pkg.privileged", pkg))
        assertFalse(ShareReceiveActivity.isSafeShareUriParts("content", "$pkg.shizuku", pkg))
    }

    @Test
    fun managedWsClient_handlesInvalidEndpointUrlWithoutCrashing() {
        val disconnectedLatch = CountDownLatch(1)
        var capturedError = ""
        val client = ManagedWsClient(
            endpointUrl = "ws://192.168.1.5:99999/ws",
            keys = SyncCrypto.deriveKeys("12345678"),
            deviceId = "and-test0001",
            deviceName = "TestPhone",
            isLanDirect = true,
            relayToken = null,
            getLatestLocalMeta = { Pair(null, 0L) },
            onStateChanged = { state, err ->
                if (state == WsClientState.Disconnected && err.isNotBlank()) {
                    capturedError = err
                    disconnectedLatch.countDown()
                }
            },
            onPeersChanged = {},
            onAuthenticated = {},
            onEnvelopeReceived = {},
            onAckReceived = {}
        )
        try {
            client.start()
            assertTrue(disconnectedLatch.await(3, TimeUnit.SECONDS))
            assertEquals(WsClientState.Disconnected, client.state)
            assertTrue(capturedError.isNotBlank())
        } finally {
            client.stop()
        }
    }
}
