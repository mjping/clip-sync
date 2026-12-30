package com.clipsync.app

import android.content.ContextWrapper
import com.clipsync.app.crypto.SyncCrypto
import com.clipsync.app.update.AppUpdateManager
import com.clipsync.app.update.UpdateCheckResult
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.BufferedReader
import java.io.File
import java.io.InputStreamReader
import java.net.InetAddress
import java.net.ServerSocket
import java.nio.file.Files
import java.util.Locale
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.atomic.AtomicReference
import kotlin.concurrent.thread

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
        assertEquals(
            "https://clip.example.com/updates/",
            AppUpdateManager.deriveRelayUpdatesBaseUrl("wss://clip.example.com/WS/")
        )
        assertEquals(
            "https://clip.example.com/updates/",
            AppUpdateManager.deriveRelayUpdatesBaseUrl("wss://clip.example.com/ws?k=v")
        )
        assertEquals(
            "http://[::1]:19528/updates/",
            AppUpdateManager.deriveRelayUpdatesBaseUrl("ws://[::1]:19528/ws")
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

    private fun withStubHttpServer(
        handler: (path: String, headers: Map<String, String>) -> Pair<Int, String>,
        block: (port: Int) -> Unit
    ) {
        val server = ServerSocket(0, 8, InetAddress.getByName("127.0.0.1"))
        val worker = thread(isDaemon = true) {
            while (!server.isClosed) {
                val socket = runCatching { server.accept() }.getOrNull() ?: break
                runCatching {
                    socket.use { s ->
                        val reader = BufferedReader(InputStreamReader(s.getInputStream(), Charsets.UTF_8))
                        val requestLine = reader.readLine() ?: return@use
                        val path = requestLine.split(' ').getOrNull(1) ?: "/"
                        val headers = HashMap<String, String>()
                        while (true) {
                            val line = reader.readLine() ?: break
                            if (line.isEmpty()) break
                            val colon = line.indexOf(':')
                            if (colon > 0) {
                                headers[line.substring(0, colon).trim().lowercase(Locale.ROOT)] =
                                    line.substring(colon + 1).trim()
                            }
                        }
                        val (status, body) = handler(path, headers)
                        val bodyBytes = body.toByteArray(Charsets.UTF_8)
                        val statusText = if (status == 200) "OK" else "Error"
                        val resp = buildString {
                            append("HTTP/1.1 $status $statusText\r\n")
                            append("Content-Type: application/json\r\n")
                            append("Content-Length: ${bodyBytes.size}\r\n")
                            append("Connection: close\r\n\r\n")
                        }
                        val out = s.getOutputStream()
                        out.write(resp.toByteArray(Charsets.UTF_8))
                        if (bodyBytes.isNotEmpty()) out.write(bodyBytes)
                        out.flush()
                    }
                }
            }
        }
        try {
            block(server.localPort)
        } finally {
            runCatching { server.close() }
            worker.join(1_000L)
        }
    }

    @Test
    fun updateDialogReceivesMultilineReleaseNotes() {
        val manifest = """{"version":"99.0.0","notes":"  改进扫码进房\n优化中转开关  ","android":{"versionCode":990000}}"""
        withStubHttpServer({ _, _ -> 200 to manifest }) { port ->
            val manager = AppUpdateManager(githubDownloadBase = "http://127.0.0.1:$port/")
            val result = runBlocking { manager.checkForUpdate(null, null) }
            assertTrue(result.isAvailable)
            assertEquals("改进扫码进房\n优化中转开关", result.releaseNotes)
        }
    }

    @Test
    fun formatCheckingAndUpToDateStatus_showsRelayAccelerationLabel() = runBlocking {
        assertEquals("正在通过中转站加速检查更新...", AppUpdateManager.formatCheckingStatus("wss://clip.example.com/ws"))
        assertEquals("正在检查新版本...", AppUpdateManager.formatCheckingStatus(null))

        val capturedPath = AtomicReference<String>()
        val capturedTs = AtomicReference<String?>()
        val capturedAuth = AtomicReference<String?>()
        val manifestBody = """{"version":"${BuildConfig.VERSION_NAME}","android":{"versionCode":${BuildConfig.VERSION_CODE}}}"""

        withStubHttpServer({ path, headers ->
            capturedPath.set(path)
            capturedTs.set(headers[SyncCrypto.UPDATE_TS_HEADER.lowercase(Locale.ROOT)])
            capturedAuth.set(headers[SyncCrypto.UPDATE_AUTH_HEADER.lowercase(Locale.ROOT)])
            Pair(200, manifestBody)
        }) { port ->
            val token = "my-relay-token"
            val manager = AppUpdateManager(githubDownloadBase = "http://127.0.0.1:1/unreachable/")
            val res = runBlocking { manager.checkForUpdate("ws://127.0.0.1:$port/ws", token) }

            assertNull(res.errorMessage)
            assertFalse(res.isAvailable)
            assertTrue(res.viaRelay)
            assertEquals("中转站加速", res.sourceLabel)
            assertEquals("/updates/latest.json", capturedPath.get())
            val ts = capturedTs.get()?.toLongOrNull()
            assertNotNull(ts)
            assertEquals(
                SyncCrypto.computeUpdateProxySignature(token, ts!!, "latest.json"),
                capturedAuth.get()
            )
            assertEquals(
                "当前已是最新版本 v${BuildConfig.VERSION_NAME}（通过中转站加速检查）",
                AppUpdateManager.formatUpToDateStatus(res)
            )
        }
    }

    @Test
    fun checkForUpdate_fallsBackToGithubWithoutRelayAuthHeadersWhenRelayFails() = runBlocking {
        val fallbackAuthHeader = AtomicReference<String?>("sentinel")
        val fallbackTsHeader = AtomicReference<String?>("sentinel")
        val manifestBody = """{"version":"${BuildConfig.VERSION_NAME}","android":{"versionCode":${BuildConfig.VERSION_CODE}}}"""

        withStubHttpServer({ path, headers ->
            if (path == "/updates/latest.json") {
                Pair(502, "")
            } else {
                fallbackTsHeader.set(headers[SyncCrypto.UPDATE_TS_HEADER.lowercase(Locale.ROOT)])
                fallbackAuthHeader.set(headers[SyncCrypto.UPDATE_AUTH_HEADER.lowercase(Locale.ROOT)])
                Pair(200, manifestBody)
            }
        }) { port ->
            val manager = AppUpdateManager(githubDownloadBase = "http://127.0.0.1:$port/github/")
            val res = runBlocking { manager.checkForUpdate("ws://127.0.0.1:$port/ws", "relay-secret") }

            assertNull(res.errorMessage)
            assertFalse(res.isAvailable)
            assertFalse(res.viaRelay)
            assertEquals("GitHub", res.sourceLabel)
            assertNull(fallbackTsHeader.get())
            assertNull(fallbackAuthHeader.get())
            assertEquals(
                "当前已是最新版本 v${BuildConfig.VERSION_NAME}（通过GitHub检查）",
                AppUpdateManager.formatUpToDateStatus(res)
            )
        }
    }

    @Test
    fun downloadTimeouts_accommodateRelayColdCacheFetch() {
        assertTrue(AppUpdateManager.DOWNLOAD_READ_TIMEOUT_SECONDS >= 180L)
        assertTrue(AppUpdateManager.DOWNLOAD_CONNECT_TIMEOUT_SECONDS >= 12L)
    }

    @Test
    fun sha256AndSignerDigestHelpers_enforceStrictChecks() {
        val validSha = SyncCrypto.sha256Hex("apk-bytes".toByteArray())
        assertTrue(AppUpdateManager.isValidSha256Hex(validSha))
        assertFalse(AppUpdateManager.isValidSha256Hex(null))
        assertFalse(AppUpdateManager.isValidSha256Hex(""))
        assertFalse(AppUpdateManager.isValidSha256Hex("abcd"))
        assertFalse(AppUpdateManager.isValidSha256Hex("g".repeat(64)))

        assertTrue(AppUpdateManager.areSignerDigestsTrusted(setOf(validSha), setOf(validSha)))
        assertFalse(AppUpdateManager.areSignerDigestsTrusted(emptySet(), setOf(validSha)))
        assertFalse(AppUpdateManager.areSignerDigestsTrusted(setOf(validSha), emptySet()))
        assertFalse(AppUpdateManager.areSignerDigestsTrusted(setOf(validSha), setOf("0".repeat(64))))
    }

    @Test
    fun checkForUpdate_fallsBackToGithubWhenRelayManifestMissingSha256() = runBlocking {
        val validSha = SyncCrypto.sha256Hex("official-apk".toByteArray())
        val relayBadManifest = """{"version":"99.0.0","notes":"tampered","android":{"versionCode":990000,"sha256":""}}"""
        val githubGoodManifest = """{"version":"99.0.0","notes":"official","android":{"versionCode":990000,"sha256":"$validSha","sizeBytes":12}}"""

        withStubHttpServer({ path, _ ->
            if (path == "/updates/latest.json") Pair(200, relayBadManifest)
            else Pair(200, githubGoodManifest)
        }) { port ->
            val manager = AppUpdateManager(githubDownloadBase = "http://127.0.0.1:$port/github/")
            val res = runBlocking { manager.checkForUpdate("ws://127.0.0.1:$port/ws", null) }
            assertTrue(res.isAvailable)
            assertFalse(res.viaRelay)
            assertEquals(validSha, res.expectedSha256)
            assertEquals("official", res.releaseNotes)
        }
    }

    @Test
    fun downloadAndVerifyApk_rejectsMissingSha256AndFallsBackOnMismatchOrBadSignature() = runBlocking {
        val tempDir = Files.createTempDirectory("clipsync-update-test").toFile()
        val fakeContext = object : ContextWrapper(null) {
            override fun getCacheDir(): File = tempDir
        }
        try {
            val goodBytes = "valid-signed-apk-content".toByteArray()
            val goodSha = SyncCrypto.sha256Hex(goodBytes)

            // 1. 缺失 expectedSha256 必须直接拒绝，不发起下载
            val missingShaManager = AppUpdateManager(
                githubDownloadBase = "http://127.0.0.1:1/",
                apkIntegrityVerifier = { _, _ -> Result.success(Unit) }
            )
            val missingShaRes = missingShaManager.downloadAndVerifyApk(
                context = fakeContext,
                check = UpdateCheckResult(
                    isAvailable = true,
                    currentVersion = "2.2.11",
                    currentVersionCode = 20211,
                    latestVersion = "2.2.12",
                    expectedSha256 = null,
                    sizeBytes = goodBytes.size.toLong()
                ),
                effectiveRelayUrl = null
            ) { _, _, _, _ -> }
            assertTrue(missingShaRes.isFailure)

            // 2. 中转源返回篡改包时拦截并自动回退 GitHub；同时测试签名校验拦截并清理恶意文件
            val verifyCalls = AtomicInteger(0)
            withStubHttpServer({ path, _ ->
                if (path == "/updates/ClipSync-Android.apk") {
                    Pair(200, "tampered-relay-payload!!")
                } else {
                    Pair(200, String(goodBytes, Charsets.UTF_8))
                }
            }) { port ->
                val fallbackManager = AppUpdateManager(
                    githubDownloadBase = "http://127.0.0.1:$port/github/",
                    apkIntegrityVerifier = { _, _ ->
                        verifyCalls.incrementAndGet()
                        Result.success(Unit)
                    }
                )
                val check = UpdateCheckResult(
                    isAvailable = true,
                    currentVersion = "2.2.11",
                    currentVersionCode = 20211,
                    latestVersion = "2.2.12",
                    expectedSha256 = goodSha,
                    sizeBytes = goodBytes.size.toLong(),
                    sourceBaseUrl = "http://127.0.0.1:$port/updates/",
                    viaRelay = true
                )
                val okRes = runBlocking {
                    fallbackManager.downloadAndVerifyApk(
                        context = fakeContext,
                        check = check,
                        effectiveRelayUrl = "ws://127.0.0.1:$port/ws"
                    ) { _, _, _, _ -> }
                }
                assertTrue(okRes.isSuccess)
                assertEquals(1, verifyCalls.get())
                assertTrue(okRes.getOrThrow().exists())

                // 3. 即使 SHA-256 匹配，签名校验失败也必须拒绝并删除下载文件
                val badSigManager = AppUpdateManager(
                    githubDownloadBase = "http://127.0.0.1:$port/github/",
                    apkIntegrityVerifier = { _, _ -> Result.failure(IllegalStateException("安装包签名校验失败，已阻止安装")) }
                )
                val badSigRes = runBlocking {
                    badSigManager.downloadAndVerifyApk(
                        context = fakeContext,
                        check = check,
                        effectiveRelayUrl = "ws://127.0.0.1:$port/ws"
                    ) { _, _, _, _ -> }
                }
                assertTrue(badSigRes.isFailure)
                assertTrue(badSigRes.exceptionOrNull()?.message?.contains("签名校验失败") == true)
                val remainingApks = File(tempDir, "updates").listFiles()?.filter { it.extension == "apk" }.orEmpty()
                assertTrue(remainingApks.isEmpty())

                // 4. 下载字节数与清单 sizeBytes 不一致时必须拒绝
                val wrongSizeCheck = check.copy(sizeBytes = goodBytes.size.toLong() + 10L)
                val wrongSizeRes = runBlocking {
                    fallbackManager.downloadAndVerifyApk(
                        context = fakeContext,
                        check = wrongSizeCheck,
                        effectiveRelayUrl = null
                    ) { _, _, _, _ -> }
                }
                assertTrue(wrongSizeRes.isFailure)
            }
        } finally {
            tempDir.deleteRecursively()
        }
    }
}
