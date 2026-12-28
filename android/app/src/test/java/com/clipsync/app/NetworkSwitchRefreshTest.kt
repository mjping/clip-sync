package com.clipsync.app

import com.clipsync.app.crypto.SyncCrypto
import com.clipsync.app.protocol.LobbyRoomInfo
import com.clipsync.app.transport.LanDiscoveryClient
import com.clipsync.app.transport.ManagedWsClient
import com.clipsync.app.transport.NetworkChangeTracker
import com.clipsync.app.transport.NetworkFingerprint
import com.clipsync.app.transport.WsClientState
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.async
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.net.Inet4Address
import java.net.InetAddress

/**
 * Wi-Fi 切换与房间刷新状态机、子网广播计算及 WebSocket 同步断连单元测试。
 */
class NetworkSwitchRefreshTest {

    @Test
    fun wifiAToWifiB_makeBeforeBreak_clearsLanResetsConnectionsAndSchedulesRefresh() {
        val tracker = NetworkChangeTracker()
        val wifiA = NetworkFingerprint(
            networkHandle = 100L,
            isWifi = true,
            interfaceName = "wlan0",
            ipv4Cidrs = setOf("192.168.1.15/24")
        )
        tracker.seed(wifiA)

        // 启动后收到与基线完全相同的回调，不应重复触发断连/刷新
        assertTrue(tracker.onNetworkUpdated(wifiA).isEmpty)

        // Make-Before-Break：直接切换到 Wi-Fi B（全程 isWifi = true）
        val wifiB = NetworkFingerprint(
            networkHandle = 200L,
            isWifi = true,
            interfaceName = "wlan0",
            ipv4Cidrs = setOf("10.0.20.8/24")
        )
        val switchAction = tracker.onNetworkUpdated(wifiB)
        assertTrue(switchAction.clearLanDiscovery)
        assertTrue(switchAction.resetLanClients)
        assertTrue(switchAction.resetRelayClient)
        assertTrue(switchAction.scheduleLobbyRefresh)
        assertFalse(switchAction.cancelScheduledRefresh)

        // 同一 Wi-Fi B 后续 RSSI/能力抖动不应再次触发
        assertTrue(tracker.onNetworkUpdated(wifiB).isEmpty)

        // 迟到的旧 Wi-Fi A onLost 应被忽略
        assertTrue(tracker.onNetworkLost(100L).isEmpty)
        assertEquals(200L, tracker.currentHandle)
    }

    @Test
    fun delayedDhcpIpv4_andSameHandleSubnetChange_triggerRescanAppropriately() {
        val tracker = NetworkChangeTracker()
        val wifiNoIp = NetworkFingerprint(
            networkHandle = 200L,
            isWifi = true,
            interfaceName = "wlan0",
            ipv4Cidrs = emptySet()
        )
        tracker.seed(wifiNoIp)

        // DHCP 稍后下发 IPv4：清缓存并重扫新子网，但不中断可能已连上的中转连接，仅唤醒退避
        val dhcpReady = wifiNoIp.copy(ipv4Cidrs = setOf("192.168.50.8/24"))
        val dhcpAction = tracker.onNetworkUpdated(dhcpReady)
        assertTrue(dhcpAction.clearLanDiscovery)
        assertTrue(dhcpAction.resetLanClients)
        assertFalse(dhcpAction.resetRelayClient)
        assertTrue(dhcpAction.wakeRelayClient)
        assertTrue(dhcpAction.scheduleLobbyRefresh)

        // 同句柄子网变更（如 VLAN/漫游重分配网段）：全量清理、重置连接并刷新
        val subnetChanged = wifiNoIp.copy(ipv4Cidrs = setOf("10.1.0.9/24"))
        val subnetAction = tracker.onNetworkUpdated(subnetChanged)
        assertTrue(subnetAction.clearLanDiscovery)
        assertTrue(subnetAction.resetLanClients)
        assertTrue(subnetAction.resetRelayClient)
        assertTrue(subnetAction.scheduleLobbyRefresh)

        // Wi-Fi 丢失 IPv4：清理局域网状态并取消待执行刷新
        val lostIpAction = tracker.onNetworkUpdated(wifiNoIp)
        assertTrue(lostIpAction.clearLanDiscovery)
        assertTrue(lostIpAction.resetLanClients)
        assertTrue(lostIpAction.cancelScheduledRefresh)
        assertFalse(lostIpAction.scheduleLobbyRefresh)
    }

    @Test
    fun wifiToCellular_disconnect_andReconcileTransitions() {
        val tracker = NetworkChangeTracker()
        val wifi = NetworkFingerprint(100L, isWifi = true, interfaceName = "wlan0", ipv4Cidrs = setOf("192.168.1.9/24"))
        val cellular = NetworkFingerprint(300L, isWifi = false, interfaceName = "rmnet0", ipv4Cidrs = setOf("10.10.1.2/24"))
        tracker.seed(wifi)

        // Wi-Fi → 移动数据：立即清理旧 Wi-Fi 局域网设备并重建中转连接与大厅
        val toCell = tracker.onNetworkUpdated(cellular)
        assertTrue(toCell.clearLanDiscovery)
        assertTrue(toCell.resetLanClients)
        assertTrue(toCell.resetRelayClient)
        assertTrue(toCell.scheduleLobbyRefresh)

        // 蜂窝同句柄 IPv4/CLAT 变更不触发局域网刷新
        assertTrue(tracker.onNetworkUpdated(cellular.copy(ipv4Cidrs = setOf("10.10.2.3/24"))).isEmpty)

        // 断网：清理局域网并取消待执行刷新
        val lost = tracker.onNetworkLost(300L)
        assertTrue(lost.clearLanDiscovery)
        assertTrue(lost.resetLanClients)
        assertTrue(lost.resetRelayClient)
        assertTrue(lost.cancelScheduledRefresh)
        assertFalse(lost.scheduleLobbyRefresh)
        assertNull(tracker.currentHandle)

        // 离线状态下重复 reconcile(null) 为空操作
        assertTrue(tracker.reconcile(null).isEmpty)

        // 后台漏收回调后前台 reconcile 检测到新 Wi-Fi
        val recovered = tracker.reconcile(wifi.copy(networkHandle = 400L))
        assertTrue(recovered.clearLanDiscovery)
        assertTrue(recovered.resetLanClients)
        assertTrue(recovered.resetRelayClient)
        assertTrue(recovered.scheduleLobbyRefresh)
        assertEquals(400L, tracker.currentHandle)
    }

    @Test
    fun computeIpv4Broadcast_calculatesSubnetBroadcastAndRejectsPointToPoint() {
        val ip24 = InetAddress.getByName("192.168.3.42") as Inet4Address
        assertEquals("192.168.3.255", LanDiscoveryClient.computeIpv4Broadcast(ip24, 24)?.hostAddress)

        val ip16 = InetAddress.getByName("172.16.5.9") as Inet4Address
        assertEquals("172.16.255.255", LanDiscoveryClient.computeIpv4Broadcast(ip16, 16)?.hostAddress)

        val ip22 = InetAddress.getByName("10.0.5.12") as Inet4Address
        assertEquals("10.0.7.255", LanDiscoveryClient.computeIpv4Broadcast(ip22, 22)?.hostAddress)

        assertNull(LanDiscoveryClient.computeIpv4Broadcast(ip24, 31))
        assertNull(LanDiscoveryClient.computeIpv4Broadcast(ip24, 32))
        assertNull(LanDiscoveryClient.computeIpv4Broadcast(ip24, 0))
    }

    @Test
    fun managedWsClient_forceResetConnection_synchronouslyClearsReadyStateAndCancelsPendingRequests() = runBlocking {
        val keys = SyncCrypto.deriveKeys("test-network-reset-key-1234")
        var peersCallbackCount = 0
        val client = ManagedWsClient(
            endpointUrl = "ws://127.0.0.1:1/ws",
            keys = keys,
            deviceId = "and-test",
            deviceName = "TestPhone",
            isLanDirect = false,
            relayToken = null,
            getLatestLocalMeta = { Pair(null, 0L) },
            onStateChanged = { _, _ -> },
            onPeersChanged = { peersCallbackCount++ },
            onAuthenticated = {},
            onEnvelopeReceived = {},
            onAckReceived = {}
        )
        try {
            // 模拟已处于 Ready 且挂起中的 requestRoomsList
            val pendingField = ManagedWsClient::class.java.getDeclaredField("pendingRoomsList")
            pendingField.isAccessible = true
            val pending = CompletableDeferred<List<LobbyRoomInfo>?>()
            pendingField.set(client, pending)

            val stateField = ManagedWsClient::class.java.getDeclaredField("state")
            stateField.isAccessible = true
            stateField.set(client, WsClientState.Ready)

            val peersField = ManagedWsClient::class.java.getDeclaredField("peers")
            peersField.isAccessible = true
            peersField.set(client, listOf(com.clipsync.app.protocol.PeerInfo("win-old", "OldPC", "windows")))

            val waiter = async { pending.await() }
            client.forceResetConnection()

            assertFalse(client.isReady)
            assertEquals(WsClientState.Reconnecting, client.state)
            assertTrue(client.peers.isEmpty())
            assertEquals(1, peersCallbackCount)
            assertNull(waiter.await())
        } finally {
            client.stop()
        }
    }
}
