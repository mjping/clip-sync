package com.clipsync.app

import com.clipsync.app.transport.FileStreamTransferManager
import com.clipsync.app.transport.P2pTransportManager
import com.clipsync.app.transport.StreamTransportChannel
import com.clipsync.app.transport.StreamTransportKind
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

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
}
