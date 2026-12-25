package com.clipsync.app.transport

import android.content.Context
import android.net.wifi.WifiManager
import com.clipsync.app.crypto.DerivedKeys
import com.clipsync.app.protocol.LanDiscoveryPacket
import com.clipsync.app.protocol.ProtocolConstants
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.SocketTimeoutException

data class DiscoveredLanPeer(
    val host: String,
    val wsPort: Int,
    val deviceId: String,
    val deviceName: String
)

class LanDiscoveryClient(private val context: Context) {

    /**
     * Runs a short bounded UDP probe burst (acquiring MulticastLock only for the probe window
     * to protect battery) and returns discovered authenticated LAN Windows peers.
     */
    suspend fun probeOnce(
        keys: DerivedKeys,
        deviceId: String,
        deviceName: String,
        udpPort: Int,
        timeoutMs: Long = 2_500L
    ): List<DiscoveredLanPeer> = withContext(Dispatchers.IO) {
        val found = LinkedHashMap<String, DiscoveredLanPeer>()
        val wifiMgr = context.applicationContext.getSystemService(Context.WIFI_SERVICE) as? WifiManager
        val lock = runCatching { wifiMgr?.createMulticastLock("ClipSyncProbe")?.apply { setReferenceCounted(false); acquire() } }.getOrNull()

        try {
            DatagramSocket().use { socket ->
                socket.broadcast = true
                socket.soTimeout = 450

                val probeBytes = LanDiscoveryPacket.encodeSigned(
                    keys = keys,
                    type = LanDiscoveryPacket.TYPE_PROBE,
                    deviceId = deviceId,
                    deviceName = deviceName,
                    platform = ProtocolConstants.PLATFORM_ANDROID,
                    wsPort = 0
                )

                val targets = listOf(InetAddress.getByName("255.255.255.255"))
                for (t in targets) {
                    runCatching {
                        socket.send(DatagramPacket(probeBytes, probeBytes.size, t, udpPort))
                    }
                }

                val deadline = System.currentTimeMillis() + timeoutMs
                val buf = ByteArray(4096)
                while (System.currentTimeMillis() < deadline) {
                    val pkt = DatagramPacket(buf, buf.size)
                    try {
                        socket.receive(pkt)
                        val decoded = LanDiscoveryPacket.decodeAndVerify(pkt.data, pkt.length, keys) ?: continue
                        if (decoded.deviceId == deviceId) continue
                        if (decoded.t == LanDiscoveryPacket.TYPE_ANNOUNCE && decoded.wsPort > 0) {
                            val host = pkt.address.hostAddress ?: continue
                            found[decoded.deviceId] = DiscoveredLanPeer(host, decoded.wsPort, decoded.deviceId, decoded.deviceName)
                        }
                    } catch (_: SocketTimeoutException) {
                        // Send a second probe halfway through if nothing found yet
                        if (found.isEmpty() && System.currentTimeMillis() + 500 < deadline) {
                            runCatching {
                                socket.send(DatagramPacket(probeBytes, probeBytes.size, InetAddress.getByName("255.255.255.255"), udpPort))
                            }
                        }
                    }
                }
            }
        } catch (_: Exception) {
            // Network unreachable or not on Wi-Fi.
        } finally {
            runCatching { if (lock?.isHeld == true) lock.release() }
        }

        found.values.toList()
    }
}
