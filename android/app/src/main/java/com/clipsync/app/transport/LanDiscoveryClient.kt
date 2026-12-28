package com.clipsync.app.transport

import android.content.Context
import android.net.ConnectivityManager
import android.net.NetworkCapabilities
import android.net.wifi.WifiManager
import com.clipsync.app.crypto.DerivedKeys
import com.clipsync.app.protocol.LanDiscoveryPacket
import com.clipsync.app.protocol.ProtocolConstants
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.currentCoroutineContext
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
    val isConnected: Boolean,
    val roomName: String? = null,
    val publicRoomId: String? = null,
    val peerCount: Int = 1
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
        timeoutMs: Long = 2_200L,
        keys: DerivedKeys? = null
    ): List<ScannedLanDevice> = withContext(Dispatchers.IO) {
        val found = LinkedHashMap<String, ScannedLanDevice>()
        val verifiedSameGroupIds = HashSet<String>()
        val wifiMgr = context.applicationContext.getSystemService(Context.WIFI_SERVICE) as? WifiManager
        val lock = runCatching { wifiMgr?.createMulticastLock("ClipSyncOpenScan")?.apply { setReferenceCounted(false); acquire() } }.getOrNull()

        try {
            DatagramSocket().use { socket ->
                socket.broadcast = true
                socket.soTimeout = 420
                bindToActiveLanNetworkIfAvailable(socket)

                val probeBytes = LanDiscoveryPacket.encodeOpenDiscovery(
                    type = LanDiscoveryPacket.TYPE_DISCOVER_PROBE,
                    groupId = "",
                    deviceId = deviceId,
                    deviceName = deviceName,
                    platform = ProtocolConstants.PLATFORM_ANDROID,
                    wsPort = 0
                )
                val signedProbeBytes = keys?.let {
                    LanDiscoveryPacket.encodeSigned(
                        keys = it,
                        type = LanDiscoveryPacket.TYPE_PROBE,
                        deviceId = deviceId,
                        deviceName = deviceName,
                        platform = ProtocolConstants.PLATFORM_ANDROID,
                        wsPort = 0
                    )
                }

                fun sendBurst() {
                    val targets = collectActiveLanBroadcastTargets()
                    for (t in targets) {
                        runCatching {
                            socket.send(DatagramPacket(probeBytes, probeBytes.size, t, udpPort))
                        }
                        if (signedProbeBytes != null) {
                            runCatching {
                                socket.send(DatagramPacket(signedProbeBytes, signedProbeBytes.size, t, udpPort))
                            }
                        }
                    }
                }

                sendBurst()
                var sentSecondBurst = false
                val startMs = System.currentTimeMillis()
                val deadline = startMs + timeoutMs
                val buf = ByteArray(4096)

                while (currentCoroutineContext().isActive && System.currentTimeMillis() < deadline) {
                    val pkt = DatagramPacket(buf, buf.size)
                    try {
                        socket.receive(pkt)
                        val host = pkt.address.hostAddress ?: continue

                        if (keys != null) {
                            val signed = LanDiscoveryPacket.decodeAndVerify(pkt.data, pkt.length, keys)
                            if (signed != null && signed.deviceId != deviceId && signed.t == LanDiscoveryPacket.TYPE_ANNOUNCE) {
                                verifiedSameGroupIds.add(signed.deviceId)
                                val prev = found[signed.deviceId]
                                found[signed.deviceId] = ScannedLanDevice(
                                    deviceId = signed.deviceId,
                                    deviceName = signed.deviceName.ifBlank { signed.deviceId },
                                    platform = signed.platform.ifBlank { ProtocolConstants.PLATFORM_WINDOWS },
                                    host = host,
                                    wsPort = signed.wsPort,
                                    groupId = "",
                                    isSameGroup = true,
                                    isConnected = false,
                                    roomName = prev?.roomName,
                                    publicRoomId = prev?.publicRoomId,
                                    peerCount = prev?.peerCount ?: 1
                                )
                                continue
                            }
                        }

                        val decoded = LanDiscoveryPacket.decodeOpenDiscovery(pkt.data, pkt.length) ?: continue
                        if (decoded.deviceId == deviceId) continue
                        if (decoded.t != LanDiscoveryPacket.TYPE_DISCOVER_ANNOUNCE) continue
                        val prev = found[decoded.deviceId]
                        val legacySameGroup = localGroupId.isNotBlank() && decoded.groupId.equals(localGroupId, ignoreCase = true)
                        val sameGroup = legacySameGroup || verifiedSameGroupIds.contains(decoded.deviceId) || (prev?.isSameGroup == true)
                        found[decoded.deviceId] = ScannedLanDevice(
                            deviceId = decoded.deviceId,
                            deviceName = decoded.deviceName.ifBlank { decoded.deviceId },
                            platform = decoded.platform.ifBlank { ProtocolConstants.PLATFORM_WINDOWS },
                            host = host,
                            wsPort = decoded.wsPort,
                            groupId = decoded.groupId,
                            isSameGroup = sameGroup,
                            isConnected = false,
                            roomName = decoded.roomName?.takeIf { it.isNotBlank() } ?: prev?.roomName,
                            publicRoomId = decoded.publicRoomId?.takeIf { it.isNotBlank() } ?: prev?.publicRoomId,
                            peerCount = decoded.peerCount?.takeIf { it > 0 } ?: (prev?.peerCount ?: 1)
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
        getKeys: () -> DerivedKeys? = { null },
        onSignedPeerAnnounced: (host: String, wsPort: Int, deviceId: String) -> Unit = { _, _, _ -> },
        getIdentity: () -> QuadIdentity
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
                        val id = getIdentity()
                        val derived = getKeys()
                        if (derived != null) {
                            val signed = LanDiscoveryPacket.decodeAndVerify(pkt.data, pkt.length, derived)
                            if (signed != null &&
                                signed.deviceId != id.deviceId &&
                                signed.t == LanDiscoveryPacket.TYPE_ANNOUNCE &&
                                signed.wsPort > 0
                            ) {
                                val host = pkt.address.hostAddress
                                if (!host.isNullOrBlank()) {
                                    onSignedPeerAnnounced(host, signed.wsPort, signed.deviceId)
                                }
                                continue
                            }
                        }

                        val decoded = LanDiscoveryPacket.decodeOpenDiscovery(pkt.data, pkt.length) ?: continue
                        if (decoded.deviceId == id.deviceId) continue
                        if (decoded.t == LanDiscoveryPacket.TYPE_DISCOVER_PROBE && id.roomVisibleInLobby) {
                            val reply = LanDiscoveryPacket.encodeOpenDiscovery(
                                type = LanDiscoveryPacket.TYPE_DISCOVER_ANNOUNCE,
                                groupId = "",
                                deviceId = id.deviceId,
                                deviceName = id.deviceName,
                                platform = ProtocolConstants.PLATFORM_ANDROID,
                                wsPort = 0,
                                roomName = id.roomName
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

    data class QuadIdentity(
        val deviceId: String,
        val deviceName: String,
        val roomName: String,
        val roomVisibleInLobby: Boolean
    )

    fun stopForegroundResponder() {
        responderJob?.cancel()
        responderJob = null
        runCatching { responderSocket?.close() }
        responderSocket = null
    }

    private fun bindToActiveLanNetworkIfAvailable(socket: DatagramSocket) {
        runCatching {
            val cm = context.applicationContext.getSystemService(Context.CONNECTIVITY_SERVICE) as? ConnectivityManager
                ?: return
            val active = cm.activeNetwork ?: return
            val caps = cm.getNetworkCapabilities(active) ?: return
            val isLan = caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) ||
                caps.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET)
            if (isLan && !caps.hasTransport(NetworkCapabilities.TRANSPORT_VPN)) {
                active.bindSocket(socket)
            }
        }
    }

    private fun collectActiveLanBroadcastTargets(): List<InetAddress> {
        val targeted = runCatching {
            val cm = context.applicationContext.getSystemService(Context.CONNECTIVITY_SERVICE) as? ConnectivityManager
                ?: return@runCatching null
            val active = cm.activeNetwork ?: return@runCatching null
            val caps = cm.getNetworkCapabilities(active) ?: return@runCatching null
            val isLan = caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) ||
                caps.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET)
            if (!isLan || caps.hasTransport(NetworkCapabilities.TRANSPORT_VPN)) return@runCatching null
            val lp = cm.getLinkProperties(active) ?: return@runCatching null
            val result = linkedSetOf<InetAddress>()
            runCatching { result.add(InetAddress.getByName("255.255.255.255")) }
            var foundSubnetBroadcast = false
            for (linkAddr in lp.linkAddresses) {
                val addr = linkAddr.address
                if (addr is Inet4Address && !addr.isLoopbackAddress) {
                    computeIpv4Broadcast(addr, linkAddr.prefixLength)?.let {
                        result.add(it)
                        foundSubnetBroadcast = true
                    }
                }
            }
            if (foundSubnetBroadcast) result.toList() else null
        }.getOrNull()

        return targeted ?: collectBroadcastTargets()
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

    companion object {
        /** 根据 IPv4 地址和前缀长度计算有向子网广播地址；`/31`、`/32` 或非法前缀返回 `null`。 */
        internal fun computeIpv4Broadcast(address: Inet4Address, prefixLength: Int): InetAddress? {
            if (prefixLength !in 1..30) return null
            val raw = address.address
            if (raw.size != 4) return null
            val ipInt = ((raw[0].toInt() and 0xFF) shl 24) or
                ((raw[1].toInt() and 0xFF) shl 16) or
                ((raw[2].toInt() and 0xFF) shl 8) or
                (raw[3].toInt() and 0xFF)
            val hostMask = ((1L shl (32 - prefixLength)) - 1L).toInt()
            val bcast = ipInt or hostMask
            val out = byteArrayOf(
                ((bcast ushr 24) and 0xFF).toByte(),
                ((bcast ushr 16) and 0xFF).toByte(),
                ((bcast ushr 8) and 0xFF).toByte(),
                (bcast and 0xFF).toByte()
            )
            return runCatching { InetAddress.getByAddress(out) }.getOrNull()
        }
    }
}
