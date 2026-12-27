package com.clipsync.app

import com.clipsync.app.update.AppUpdateManager
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * Android 应用内更新工具单元测试：验证中转站更新地址派生、源优先级排序与版本号比较逻辑。
 */
class AppUpdateManagerTest {

    @Test
    fun deriveRelayUpdatesBaseUrl_convertsWsAndWssCleanly() {
        assertEquals(
            "https://clip.example.com/updates/",
            AppUpdateManager.deriveRelayUpdatesBaseUrl("wss://clip.example.com/ws")
        )
        assertEquals(
            "http://1.2.3.4:19528/updates/",
            AppUpdateManager.deriveRelayUpdatesBaseUrl("ws://1.2.3.4:19528/ws")
        )
        assertEquals(
            "https://clip.example.com:8443/sub/updates/",
            AppUpdateManager.deriveRelayUpdatesBaseUrl("wss://clip.example.com:8443/sub/ws")
        )
        assertEquals(
            "https://clip.example.com/updates/",
            AppUpdateManager.deriveRelayUpdatesBaseUrl("wss://clip.example.com:443/ws")
        )
        assertNull(AppUpdateManager.deriveRelayUpdatesBaseUrl(""))
        assertNull(AppUpdateManager.deriveRelayUpdatesBaseUrl("ftp://invalid.host/ws"))
    }

    @Test
    fun buildCandidateSources_prefersRelayAndFallsBackToGithub() {
        val withRelay = AppUpdateManager.buildCandidateSources("wss://clip.example.com/ws")
        assertEquals(2, withRelay.size)
        assertTrue(withRelay[0].viaRelay)
        assertEquals("https://clip.example.com/updates/", withRelay[0].baseUrl)
        assertFalse(withRelay[1].viaRelay)
        assertEquals(AppUpdateManager.DEFAULT_GITHUB_DOWNLOAD_BASE, withRelay[1].baseUrl)

        val withoutRelay = AppUpdateManager.buildCandidateSources(null)
        assertEquals(1, withoutRelay.size)
        assertFalse(withoutRelay[0].viaRelay)
    }

    @Test
    fun compareSemVer_andIsRemoteVersionNewer_handleVersionsAndVersionCodes() {
        assertTrue(AppUpdateManager.compareSemVer("2.1.0", "2.0.0") > 0)
        assertTrue(AppUpdateManager.compareSemVer("v2.0.10", "2.0.2") > 0)
        assertEquals(0, AppUpdateManager.compareSemVer("v2.0.0", "2.0.0"))
        assertTrue(AppUpdateManager.compareSemVer("2.0.0", "2.0.0-beta.1") > 0)
        assertTrue(AppUpdateManager.compareSemVer("1.9.9", "2.0.0") < 0)

        assertTrue(AppUpdateManager.isRemoteVersionNewer("2.1.0", 6, "2.0.0", 6))
        assertTrue(AppUpdateManager.isRemoteVersionNewer("2.0.0", 7, "2.0.0", 6))
        assertFalse(AppUpdateManager.isRemoteVersionNewer("2.0.0", 6, "2.0.0", 6))
        assertFalse(AppUpdateManager.isRemoteVersionNewer("1.9.9", 99, "2.0.0", 6))
    }

    @Test
    fun formatFriendlyErrors_returnsClearChineseMessages() {
        assertEquals("暂未检测到线上发布版本", AppUpdateManager.formatFriendlyHttpError(404))
        assertEquals("更新服务暂时不可用，请稍后再试", AppUpdateManager.formatFriendlyHttpError(503))
        assertEquals("更新源访问受限，请稍后再试", AppUpdateManager.formatFriendlyHttpError(429))
        assertEquals(
            "连接更新源超时，请检查网络",
            AppUpdateManager.formatFriendlyException(java.net.SocketTimeoutException("timeout"))
        )
        assertEquals(
            "无法连接更新源，请检查网络",
            AppUpdateManager.formatFriendlyException(java.io.IOException("connection refused"))
        )
    }

    @Test
    fun updateProxySignature_isDeterministicAndMatchesProtocolFormat() {
        val sig1 = com.clipsync.app.crypto.SyncCrypto.computeUpdateProxySignature(
            "relay-secret-token",
            1_700_000_000L,
            "latest.json"
        )
        val sig2 = com.clipsync.app.crypto.SyncCrypto.computeUpdateProxySignature(
            "  relay-secret-token  ",
            1_700_000_000L,
            "latest.json"
        )
        assertEquals(sig1, sig2)
        assertEquals(64, sig1.length)
        assertTrue(sig1.all { it in '0'..'9' || it in 'a'..'f' })
    }
}
