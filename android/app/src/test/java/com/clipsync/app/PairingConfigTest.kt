package com.clipsync.app

import com.clipsync.app.data.AppConfig
import com.clipsync.app.protocol.PairingInfo
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertThrows
import org.junit.Test

class PairingConfigTest {
    private val current = AppConfig(
        deviceId = "phone", deviceName = "Phone", syncKey = "original",
        roomName = "薄荷工坊",
        relayEnabled = true, relayUrl = "relay.example.com", relayToken = "test",
        lanHint = "192.0.2.1:19527", lanUdpPort = 19528,
        autoStartOnBoot = true, syncEnabled = false, historyRetentionHours = 72
    )

    @Test
    fun relaySwitchPreservesLanAndOnlyUsesSavedServerSettings() {
        val off = requireNotNull(current.withRelaySwitch(false, "unsaved.example.com", "unsaved"))
        assertEquals(current.copy(relayEnabled = false), off)
        assertEquals("", off.effectiveRelayUrl)
        assertEquals("", off.effectiveRelayToken)
        assertEquals(current, off.withRelaySwitch(true, current.relayUrl, current.relayToken))
        assertNull(off.withRelaySwitch(true, "unsaved.example.com", current.relayToken))
        assertNull(off.withRelaySwitch(true, current.relayUrl, "unsaved"))
        assertNull(off.copy(relayUrl = "").withRelaySwitch(true, "", current.relayToken))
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
    }
}
