package com.clipsync.app.protocol

import com.clipsync.app.crypto.DerivedKeys
import com.clipsync.app.crypto.SyncCrypto
import kotlinx.serialization.Serializable
import java.nio.charset.StandardCharsets
import kotlin.math.abs

@Serializable
data class LanDiscoveryPacket(
    val t: String,
    val v: Int = ProtocolConstants.PROTOCOL_VERSION,
    val groupId: String = "",
    val deviceId: String,
    val deviceName: String,
    val platform: String,
    val wsPort: Int,
    val ts: Long,
    val sig: String = "",
    val roomName: String? = null,
    val publicRoomId: String? = null,
    val peerCount: Int? = null
) {
    companion object {
        const val TYPE_ANNOUNCE = "announce"
        const val TYPE_PROBE = "probe"
        const val TYPE_DISCOVER_PROBE = "discover_probe"
        const val TYPE_DISCOVER_ANNOUNCE = "discover_announce"

        fun encodeOpenDiscovery(
            type: String,
            groupId: String,
            deviceId: String,
            deviceName: String,
            platform: String,
            wsPort: Int,
            tsMs: Long = System.currentTimeMillis(),
            roomName: String? = null,
            publicRoomId: String? = null,
            peerCount: Int? = null
        ): ByteArray {
            require(type == TYPE_DISCOVER_PROBE || type == TYPE_DISCOVER_ANNOUNCE) {
                "Unsupported open discovery type: $type"
            }
            val pkt = LanDiscoveryPacket(
                t = type,
                v = ProtocolConstants.PROTOCOL_VERSION,
                groupId = groupId,
                deviceId = deviceId,
                deviceName = deviceName,
                platform = platform,
                wsPort = wsPort,
                ts = tsMs,
                sig = "",
                roomName = roomName,
                publicRoomId = publicRoomId,
                peerCount = peerCount
            )
            return ProtocolJson.encode(pkt).toByteArray(StandardCharsets.UTF_8)
        }

        fun decodeOpenDiscovery(
            datagram: ByteArray,
            length: Int,
            nowMs: Long = System.currentTimeMillis()
        ): LanDiscoveryPacket? {
            if (length <= 0 || length > 4096) return null
            return try {
                val raw = String(datagram, 0, length, StandardCharsets.UTF_8)
                val pkt = ProtocolJson.decode<LanDiscoveryPacket>(raw)
                if (pkt.v != ProtocolConstants.PROTOCOL_VERSION) return null
                if (pkt.t != TYPE_DISCOVER_PROBE && pkt.t != TYPE_DISCOVER_ANNOUNCE) return null
                if (pkt.deviceId.isBlank()) return null
                if (pkt.wsPort !in 0..65535) return null
                if (abs(nowMs - pkt.ts) > ProtocolConstants.DISCOVERY_REPLAY_WINDOW_MS) return null
                pkt
            } catch (_: Exception) {
                null
            }
        }

        fun encodeSigned(
            keys: DerivedKeys,
            type: String,
            deviceId: String,
            deviceName: String,
            platform: String,
            wsPort: Int,
            tsMs: Long = System.currentTimeMillis()
        ): ByteArray {
            val sig = SyncCrypto.computeDiscoverySignature(keys.authKey, type, keys.groupId, deviceId, wsPort, tsMs)
            val pkt = LanDiscoveryPacket(
                t = type,
                v = ProtocolConstants.PROTOCOL_VERSION,
                groupId = keys.groupId,
                deviceId = deviceId,
                deviceName = deviceName,
                platform = platform,
                wsPort = wsPort,
                ts = tsMs,
                sig = sig
            )
            return ProtocolJson.encode(pkt).toByteArray(StandardCharsets.UTF_8)
        }

        fun decodeAndVerify(
            datagram: ByteArray,
            length: Int,
            keys: DerivedKeys,
            nowMs: Long = System.currentTimeMillis()
        ): LanDiscoveryPacket? {
            if (length <= 0 || length > 4096) return null
            return try {
                val raw = String(datagram, 0, length, StandardCharsets.UTF_8)
                val pkt = ProtocolJson.decode<LanDiscoveryPacket>(raw)
                if (pkt.v != ProtocolConstants.PROTOCOL_VERSION) return null
                if (pkt.t != TYPE_ANNOUNCE && pkt.t != TYPE_PROBE) return null
                if (!pkt.groupId.equals(keys.groupId, ignoreCase = true)) return null
                if (pkt.deviceId.isBlank()) return null
                if (abs(nowMs - pkt.ts) > ProtocolConstants.DISCOVERY_REPLAY_WINDOW_MS) return null

                val expected = SyncCrypto.computeDiscoverySignature(
                    keys.authKey,
                    pkt.t,
                    pkt.groupId,
                    pkt.deviceId,
                    pkt.wsPort,
                    pkt.ts
                )
                if (!SyncCrypto.verifyHexSignature(expected, pkt.sig)) return null
                pkt
            } catch (_: Exception) {
                null
            }
        }
    }
}
