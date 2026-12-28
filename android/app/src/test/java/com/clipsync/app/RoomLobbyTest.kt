package com.clipsync.app

import com.clipsync.app.data.AppConfig
import com.clipsync.app.protocol.LanDiscoveryPacket
import com.clipsync.app.protocol.PairingUri
import com.clipsync.app.protocol.ProtocolConstants
import com.clipsync.app.protocol.RoomNameGenerator
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Test

class RoomLobbyTest {

    @Test
    fun roomNameGenerator_generatesAndNormalizesCleanNames() {
        val generated = RoomNameGenerator.generate()
        assertTrue(generated.length in 2..RoomNameGenerator.MAX_LENGTH)

        val trimmed = RoomNameGenerator.normalize("  办公室\n桌面  ")
        assertEquals("办公室 桌面", trimmed)

        val clamped = RoomNameGenerator.normalize("一二三四五六七八九十一二三四五六七八九十一二三四五六七八九十")
        assertEquals(RoomNameGenerator.MAX_LENGTH, clamped.length)
    }

    @Test
    fun pairingUri_roundTripsOptionalRoomNameAndVisibility() {
        val uri = PairingUri.encode(
            syncKey = "secret-room-pass-1234",
            relayUrl = "wss://clip.example.com/ws",
            lanEndpoint = "192.168.1.10:19527",
            roomName = "薄荷工坊",
            roomVisible = false
        )
        val parsed = PairingUri.parse(uri).getOrThrow()
        assertEquals("secret-room-pass-1234", parsed.syncKey)
        assertEquals("薄荷工坊", parsed.roomName)
        assertEquals(false, parsed.roomVisible)

        val base = AppConfig(
            deviceId = "and-1",
            deviceName = "Xiaomi",
            syncKey = "old-key-12345678",
            roomName = "旧房间",
            roomVisibleInLobby = true,
            relayEnabled = false,
            relayUrl = "",
            relayToken = "",
            lanHint = "",
            lanUdpPort = 19528,
            autoStartOnBoot = true,
            syncEnabled = true
        )
        val scanned = base.withScannedPairing(parsed)
        assertEquals("薄荷工坊", scanned.roomName)
        assertFalse(scanned.roomVisibleInLobby)
    }

    @Test
    fun openDiscoveryPacket_preservesRoomMetadataWithoutGroupId() {
        val bytes = LanDiscoveryPacket.encodeOpenDiscovery(
            type = LanDiscoveryPacket.TYPE_DISCOVER_ANNOUNCE,
            groupId = "",
            deviceId = "win-01",
            deviceName = "OfficePC",
            platform = ProtocolConstants.PLATFORM_WINDOWS,
            wsPort = 19527,
            roomName = "星云驿站",
            publicRoomId = "abcdef123456",
            peerCount = 3
        )
        val decoded = LanDiscoveryPacket.decodeOpenDiscovery(bytes, bytes.size)
        assertNotNull(decoded)
        assertEquals("", decoded!!.groupId)
        assertEquals("星云驿站", decoded.roomName)
        assertEquals("abcdef123456", decoded.publicRoomId)
        assertEquals(3, decoded.peerCount)
    }

    @Test
    fun appConfig_savedRoomsSupportCreateSwitchAndRemove() {
        val base = AppConfig(
            deviceId = "and-1",
            deviceName = "Xiaomi",
            syncKey = "primary-room-password-111",
            roomName = "主力房间",
            roomVisibleInLobby = true,
            relayEnabled = false,
            relayUrl = "",
            relayToken = "",
            lanHint = "",
            lanUdpPort = 19528,
            autoStartOnBoot = true,
            syncEnabled = true
        ).withUpsertedCurrentRoom()

        assertEquals(1, base.savedRooms.size)

        val created = base.withNewRandomRoom()
        assertNotEquals(base.syncKey, created.syncKey)
        assertEquals(2, created.savedRooms.size)
        assertEquals(listOf(base.syncKey, created.syncKey), created.savedRooms.map { it.syncKey })

        val primarySaved = created.savedRooms.first { it.syncKey == base.syncKey }
        val switchedBack = created.withSwitchedSavedRoom(primarySaved)
        assertEquals(base.syncKey, switchedBack.syncKey)
        assertEquals("主力房间", switchedBack.roomName)
        assertEquals(listOf(base.syncKey, created.syncKey), switchedBack.savedRooms.map { it.syncKey })

        val secondSaved = switchedBack.savedRooms.first { it.syncKey == created.syncKey }
        val switchedSecond = switchedBack.withSwitchedSavedRoom(secondSaved).withCurrentRoomPublicId("pub-room-2")
        assertEquals(created.syncKey, switchedSecond.syncKey)
        assertEquals(listOf(base.syncKey, created.syncKey), switchedSecond.savedRooms.map { it.syncKey })
        assertEquals("pub-room-2", switchedSecond.savedRooms[1].lastPublicRoomId)

        val otherSaved = switchedBack.savedRooms.first { it.syncKey == created.syncKey }
        val removed = switchedBack.withoutSavedRoom(otherSaved.groupId)
        assertEquals(1, removed.savedRooms.size)
        assertFalse(removed.savedRooms.any { it.syncKey == created.syncKey })
    }

    @Test
    fun historyStore_deleteByEventId_removesSingleRowAndCleansUnreferencedImage() {
        val tempDir = java.io.File(System.getProperty("java.io.tmpdir"), "clipsync-hist-del-${System.nanoTime()}")
        val imgDir = java.io.File(tempDir, "imgs").apply { mkdirs() }
        val histFile = java.io.File(tempDir, "history.json")
        try {
            val now = System.currentTimeMillis()
            val store = com.clipsync.app.data.HistoryStore(imgDir, histFile, sqliteDb = null, nowMillisProvider = { now })
            val imgFile = store.saveImageFile("evt-img-1", ProtocolConstants.MIME_IMAGE_PNG, byteArrayOf(1, 2, 3, 4))
            assertTrue(imgFile.exists())

            store.add(
                com.clipsync.app.data.SyncHistoryItem(
                    eventId = "evt-txt-1",
                    timeMillis = now - 2000L,
                    isIncoming = false,
                    kind = ProtocolConstants.KIND_TEXT,
                    mime = ProtocolConstants.MIME_TEXT_PLAIN,
                    senderName = "Phone",
                    previewText = "hello",
                    fullText = "hello",
                    imageFilePath = null,
                    byteSize = 5,
                    transportLabel = "局域网",
                    statusLabel = "已同步"
                )
            )
            store.add(
                com.clipsync.app.data.SyncHistoryItem(
                    eventId = "evt-img-1",
                    timeMillis = now - 1000L,
                    isIncoming = true,
                    kind = ProtocolConstants.KIND_IMAGE,
                    mime = ProtocolConstants.MIME_IMAGE_PNG,
                    senderName = "PC",
                    previewText = "[图片]",
                    fullText = null,
                    imageFilePath = imgFile.absolutePath,
                    byteSize = 4,
                    transportLabel = "局域网",
                    statusLabel = "已同步"
                )
            )

            assertTrue(store.deleteByEventId("evt-img-1"))
            assertFalse(imgFile.exists())
            assertFalse(store.deleteByEventId("evt-img-1"))
            assertEquals(1, store.items.value.size)
            assertEquals("evt-txt-1", store.items.value.first().eventId)
        } finally {
            tempDir.deleteRecursively()
        }
    }
}
