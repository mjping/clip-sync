package com.clipsync.app.transport

import android.content.Context
import android.net.wifi.WifiManager
import com.clipsync.app.crypto.DerivedKeys
import com.clipsync.app.protocol.LanDiscoveryPacket
import com.clipsync.app.protocol.ProtocolConstants
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.Inet4Address
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.NetworkInterface
import java.net.SocketTimeoutException

data class DiscoveredLanPeer(
    val host: String,
    val wsPort: Int,
    val deviceId: String,
    val deviceName: String
)

data class ScannedLanDevice(
    val deviceId: String,
    val deviceName: String,
    val platform: String,
    val host: String,
    val wsPort: Int,
    val groupId: String,
    val isSameGroup: Boolean,
    val isConnected: Boolean
) {
    val endpoint: String get() = if (wsPort > 0) "$host:$wsPort" else host
}

class LanDiscoveryClient(private val context: Context) {

    @Volatile
    private var responderSocket: DatagramSocket? = null
    private var responderJob: Job? = null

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

                val targets = collectBroadcastTargets()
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
                        if (found.isEmpty() && System.currentTimeMillis() + 500 < deadline) {
                            for (t in targets) {
                                runCatching {
                                    socket.send(DatagramPacket(probeBytes, probeBytes.size, t, udpPort))
                                }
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

    /**
     * Open LAN scan (works even before pairing / without shared syncKey).
     * Lists all ClipSync devices on the LAN so the user can manually choose which one to connect or pair with.
     */
    suspend fun scanOpenLanDevices(
        deviceId: String,
        deviceName: String,
        localGroupId: String,
        udpPort: Int,
        timeoutMs: Long = 2_200L
    ): List<ScannedLanDevice> = withContext(Dispatchers.IO) {
        val found = LinkedHashMap<String, ScannedLanDevice>()
        val wifiMgr = context.applicationContext.getSystemService(Context.WIFI_SERVICE) as? WifiManager
        val lock = runCatching { wifiMgr?.createMulticastLock("ClipSyncOpenScan")?.apply { setReferenceCounted(false); acquire() } }.getOrNull()

        try {
            DatagramSocket().use { socket ->
                socket.broadcast = true
                socket.soTimeout = 420

                val probeBytes = LanDiscoveryPacket.encodeOpenDiscovery(
                    type = LanDiscoveryPacket.TYPE_DISCOVER_PROBE,
                    groupId = localGroupId,
                    deviceId = deviceId,
                    deviceName = deviceName,
                    platform = ProtocolConstants.PLATFORM_ANDROID,
                    wsPort = 0
                )

                val targets = collectBroadcastTargets()
                fun sendBurst() {
                    for (t in targets) {
                        runCatching {
                            socket.send(DatagramPacket(probeBytes, probeBytes.size, t, udpPort))
                        }
                    }
                }

                sendBurst()
                var sentSecondBurst = false
                val startMs = System.currentTimeMillis()
                val deadline = startMs + timeoutMs
                val buf = ByteArray(4096)

                while (System.currentTimeMillis() < deadline) {
                    val pkt = DatagramPacket(buf, buf.size)
                    try {
                        socket.receive(pkt)
                        val decoded = LanDiscoveryPacket.decodeOpenDiscovery(pkt.data, pkt.length) ?: continue
                        if (decoded.deviceId == deviceId) continue
                        if (decoded.t != LanDiscoveryPacket.TYPE_DISCOVER_ANNOUNCE) continue
                        val host = pkt.address.hostAddress ?: continue
                        val sameGroup = localGroupId.isNotBlank() && decoded.groupId.equals(localGroupId, ignoreCase = true)
                        found[decoded.deviceId] = ScannedLanDevice(
                            deviceId = decoded.deviceId,
                            deviceName = decoded.deviceName.ifBlank { decoded.deviceId },
                            platform = decoded.platform.ifBlank { ProtocolConstants.PLATFORM_WINDOWS },
                            host = host,
                            wsPort = decoded.wsPort,
                            groupId = decoded.groupId,
                            isSameGroup = sameGroup,
                            isConnected = false
                        )
                    } catch (_: SocketTimeoutException) {
                        if (!sentSecondBurst && System.currentTimeMillis() - startMs >= 600L) {
                            sentSecondBurst = true
                            sendBurst()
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

    /**
     * Foreground-only lightweight responder so Windows PCs scanning the LAN can see this Android phone.
     */
    fun startForegroundResponder(
        scope: CoroutineScope,
        udpPort: Int,
        getIdentity: () -> Triple<String, String, String> // (deviceId, deviceName, groupId)
    ) {
        if (responderJob?.isActive == true) return
        responderJob = scope.launch(Dispatchers.IO) {
            val socket = runCatching {
                DatagramSocket(null).apply {
                    reuseAddress = true
                    broadcast = true
                    bind(InetSocketAddress(udpPort))
                    soTimeout = 1_500
                }
            }.getOrNull() ?: return@launch

            responderSocket = socket
            val buf = ByteArray(4096)
            try {
                while (isActive && !socket.isClosed) {
                    val pkt = DatagramPacket(buf, buf.size)
                    try {
                        socket.receive(pkt)
                        val decoded = LanDiscoveryPacket.decodeOpenDiscovery(pkt.data, pkt.length) ?: continue
                        val (myId, myName, myGroupId) = getIdentity()
                        if (decoded.deviceId == myId) continue
                        if (decoded.t == LanDiscoveryPacket.TYPE_DISCOVER_PROBE) {
                            val reply = LanDiscoveryPacket.encodeOpenDiscovery(
                                type = LanDiscoveryPacket.TYPE_DISCOVER_ANNOUNCE,
                                groupId = myGroupId,
                                deviceId = myId,
                                deviceName = myName,
                                platform = ProtocolConstants.PLATFORM_ANDROID,
                                wsPort = 0
                            )
                            runCatching {
                                socket.send(DatagramPacket(reply, reply.size, pkt.address, pkt.port))
                            }
                        }
                    } catch (_: SocketTimeoutException) {
                        // Keep checking coroutine cancellation.
                    }
                }
            } catch (_: Exception) {
                // Socket closed cleanly on stop.
            } finally {
                runCatching { socket.close() }
                if (responderSocket === socket) responderSocket = null
            }
        }
    }

    fun stopForegroundResponder() {
        responderJob?.cancel()
        responderJob = null
        runCatching { responderSocket?.close() }
        responderSocket = null
    }

    private fun collectBroadcastTargets(): List<InetAddress> {
        val result = linkedSetOf<InetAddress>()
        runCatching { result.add(InetAddress.getByName("255.255.255.255")) }
        runCatching {
            val interfaces = NetworkInterface.getNetworkInterfaces() ?: return@runCatching
            while (interfaces.hasMoreElements()) {
                val nif = interfaces.nextElement()
                if (!nif.isUp || nif.isLoopback) continue
                for (ifa in nif.interfaceAddresses) {
                    val addr = ifa.address
                    if (addr is Inet4Address && !addr.isLoopbackAddress) {
                        ifa.broadcast?.let { result.add(it) }
                    }
                }
            }
        }
        return result.toList()
    }
}
