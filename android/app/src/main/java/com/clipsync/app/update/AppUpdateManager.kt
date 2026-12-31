package com.clipsync.app.update

import android.content.Context
import android.content.Intent
import android.content.pm.PackageInfo
import android.content.pm.PackageManager
import android.content.pm.SigningInfo
import android.net.Uri
import android.os.Build
import android.provider.Settings
import androidx.core.content.FileProvider
import com.clipsync.app.BuildConfig
import com.clipsync.app.crypto.SyncCrypto
import com.clipsync.app.data.AppLogger
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.Json
import okhttp3.OkHttpClient
import okhttp3.Request
import java.io.File
import java.io.FileOutputStream
import java.io.IOException
import java.net.Proxy
import java.net.SocketTimeoutException
import java.net.URI
import java.security.MessageDigest
import java.util.concurrent.TimeUnit

/**
 * 统一发布清单（latest.json）顶层结构。
 *
 * @property version 目标语义化版本号（不含 v 前缀）
 * @property tag Git 标签名称
 * @property publishedAt 发布时间（UTC ISO-8601）
 * @property notes 简要更新说明
 * @property android Android 安装包元信息
 */
@Serializable
data class ReleaseManifest(
    val version: String = "",
    val tag: String = "",
    val publishedAt: String = "",
    val notes: String = "",
    val android: AndroidReleaseAsset? = null
)

/**
 * 清单中的 Android 安装包元信息。
 *
 * @property versionCode 目标 Android versionCode
 * @property fileName APK 文件名
 * @property sha256 APK 文件 SHA-256 十六进制摘要
 * @property sizeBytes APK 文件字节大小
 */
@Serializable
data class AndroidReleaseAsset(
    val versionCode: Int = 0,
    val fileName: String = AppUpdateManager.DEFAULT_APK_FILE_NAME,
    val sha256: String = "",
    val sizeBytes: Long = 0L
)

/**
 * Android 端更新检查结果。
 *
 * @property isAvailable 是否存在更高版本可供更新
 * @property currentVersion 当前已安装版本名
 * @property currentVersionCode 当前已安装 versionCode
 * @property latestVersion 远端最新版本号
 * @property latestVersionCode 远端最新 versionCode
 * @property releaseNotes 远端更新说明
 * @property apkFileName 待下载 APK 文件名
 * @property expectedSha256 期望的 SHA-256 校验值
 * @property sizeBytes 预期 APK 大小
 * @property sourceBaseUrl 命中清单的下载源前缀
 * @property viaRelay 是否命中中转站更新代理
 * @property errorMessage 全部源失败时的提示信息
 */
data class UpdateCheckResult(
    val isAvailable: Boolean,
    val currentVersion: String,
    val currentVersionCode: Int,
    val latestVersion: String? = null,
    val latestVersionCode: Int? = null,
    val releaseNotes: String? = null,
    val apkFileName: String = AppUpdateManager.DEFAULT_APK_FILE_NAME,
    val expectedSha256: String? = null,
    val sizeBytes: Long = 0L,
    val sourceBaseUrl: String? = null,
    val viaRelay: Boolean = false,
    val errorMessage: String? = null
) {
    /** 更新源展示标签（与 Windows 端保持一致：`中转站加速` 或 `GitHub`）。 */
    val sourceLabel: String
        get() = AppUpdateManager.formatSourceLabel(viaRelay)
}

/**
 * 更新下载源候选条目。
 *
 * @property baseUrl 以 `/` 结尾的下载目录基地址
 * @property viaRelay 是否为中转站代理加速源
 */
data class UpdateSourceCandidate(
    val baseUrl: String,
    val viaRelay: Boolean
)

/**
 * Android 端应用内更新管理器。
 *
 * 优先请求已配置中转站的 `/updates/` 代理缓存接口，失败时自动回退至 GitHub Releases；
 * 下载完成后执行 SHA-256 完整性校验，再通过 FileProvider 调起系统安装器完成覆盖升级。
 */
class AppUpdateManager(
    private val githubDownloadBase: String = DEFAULT_GITHUB_DOWNLOAD_BASE,
    private val apkIntegrityVerifier: ((Context, File) -> Result<Unit>)? = null
) {
    private val json = Json { ignoreUnknownKeys = true }

    private val manifestClient: OkHttpClient = OkHttpClient.Builder()
        .connectTimeout(8, TimeUnit.SECONDS)
        .readTimeout(15, TimeUnit.SECONDS)
        .followRedirects(true)
        .build()

    private val relayManifestClient: OkHttpClient = manifestClient.newBuilder()
        .proxy(Proxy.NO_PROXY)
        .build()

    private val downloadClient: OkHttpClient = OkHttpClient.Builder()
        .connectTimeout(DOWNLOAD_CONNECT_TIMEOUT_SECONDS, TimeUnit.SECONDS)
        .readTimeout(DOWNLOAD_READ_TIMEOUT_SECONDS, TimeUnit.SECONDS)
        .followRedirects(true)
        .build()

    private val relayDownloadClient: OkHttpClient = downloadClient.newBuilder()
        .proxy(Proxy.NO_PROXY)
        .build()

    val currentVersion: String
        get() = BuildConfig.VERSION_NAME

    val currentVersionCode: Int
        get() = BuildConfig.VERSION_CODE

    /**
     * 检查远端是否有可用的新版本。
     *
     * @param effectiveRelayUrl 当前生效的规范化中转 WebSocket 地址（为空时直接访问 GitHub）
     * @param effectiveRelayToken 当前中转站门禁口令（非空时自动附带 HMAC-SHA256 签名请求头）
     */
    suspend fun checkForUpdate(
        effectiveRelayUrl: String?,
        effectiveRelayToken: String? = null
    ): UpdateCheckResult = withContext(Dispatchers.IO) {
        val candidates = buildCandidateSources(effectiveRelayUrl, githubDownloadBase)
        var lastError: String? = null

        for (candidate in candidates) {
            val manifestUrl = "${candidate.baseUrl}latest.json"
            val req = Request.Builder()
                .url(manifestUrl)
                .header("Cache-Control", "no-cache")
                .header("Pragma", "no-cache")
                .header("User-Agent", "ClipSync-Android/$currentVersion")
                .applyRelayUpdateAuth(candidate.viaRelay, effectiveRelayToken, "latest.json")
                .get()
                .build()
            try {
                val client = if (candidate.viaRelay) relayManifestClient else manifestClient
                client.newCall(req).execute().use { resp ->
                    if (!resp.isSuccessful) {
                        lastError = formatFriendlyHttpError(resp.code)
                        AppLogger.warn("AppUpdate", "check HTTP ${resp.code} from ${candidate.baseUrl}")
                        return@use
                    }
                    val body = resp.body?.string().orEmpty()
                    if (body.isBlank()) {
                        lastError = "线上更新清单为空"
                        return@use
                    }
                    val manifest = json.decodeFromString(ReleaseManifest.serializer(), body)
                    val remoteVersion = manifest.version.trim().trimStart('v', 'V')
                    if (remoteVersion.isBlank()) {
                        lastError = "线上更新清单缺少版本号"
                        return@use
                    }
                    val androidAsset = manifest.android
                    val remoteCode = androidAsset?.versionCode ?: 0
                    val expectedSha = androidAsset?.sha256?.trim()?.lowercase()?.ifBlank { null }
                    val available = isRemoteVersionNewer(
                        remoteVersion = remoteVersion,
                        remoteVersionCode = remoteCode,
                        localVersion = currentVersion,
                        localVersionCode = currentVersionCode
                    )
                    if (candidate.viaRelay && available && !isValidSha256Hex(expectedSha)) {
                        lastError = "中转更新清单缺少有效的 SHA-256 校验值"
                        AppLogger.warn("AppUpdate", "Relay manifest missing valid sha256; falling back to next source")
                        return@use
                    }
                    AppLogger.info(
                        "AppUpdate",
                        "check ok via ${if (candidate.viaRelay) "relay" else "github"}: latest=$remoteVersion available=$available"
                    )
                    return@withContext UpdateCheckResult(
                        isAvailable = available,
                        currentVersion = currentVersion,
                        currentVersionCode = currentVersionCode,
                        latestVersion = remoteVersion,
                        latestVersionCode = remoteCode.takeIf { it > 0 },
                        releaseNotes = manifest.notes.trim().ifBlank { null },
                        apkFileName = androidAsset?.fileName?.trim()?.ifBlank { DEFAULT_APK_FILE_NAME }
                            ?: DEFAULT_APK_FILE_NAME,
                        expectedSha256 = expectedSha,
                        sizeBytes = androidAsset?.sizeBytes ?: 0L,
                        sourceBaseUrl = candidate.baseUrl,
                        viaRelay = candidate.viaRelay
                    )
                }
            } catch (ex: Exception) {
                lastError = formatFriendlyException(ex)
                AppLogger.warn("AppUpdate", "check failed from ${candidate.baseUrl}: ${ex.message ?: ex.javaClass.simpleName}")
            }
        }

        UpdateCheckResult(
            isAvailable = false,
            currentVersion = currentVersion,
            currentVersionCode = currentVersionCode,
            errorMessage = lastError ?: "无法连接更新源，请检查网络"
        )
    }

    /**
     * 下载目标 APK 并执行 SHA-256、体积及包名/签名证书校验，成功后返回本地缓存文件。
     */
    suspend fun downloadAndVerifyApk(
        context: Context,
        check: UpdateCheckResult,
        effectiveRelayUrl: String?,
        effectiveRelayToken: String? = null,
        onProgress: (percent: Int, downloadedBytes: Long, totalBytes: Long, viaRelay: Boolean) -> Unit
    ): Result<File> = withContext(Dispatchers.IO) {
        val expectedSha = check.expectedSha256?.trim()?.lowercase()
        if (!isValidSha256Hex(expectedSha)) {
            AppLogger.warn("AppUpdate", "Refused update download: missing or invalid expectedSha256")
            return@withContext Result.failure(IllegalStateException("更新清单缺少有效的 SHA-256 校验值，已拒绝下载"))
        }

        val fileName = sanitizeApkFileName(check.apkFileName)
        val candidates = buildOrderedDownloadSources(check.sourceBaseUrl, effectiveRelayUrl, githubDownloadBase)

        val updatesDir = File(context.cacheDir, "updates").apply { mkdirs() }
        cleanupOldUpdates(updatesDir)

        val safeVersion = (check.latestVersion ?: "latest").replace(Regex("[^0-9A-Za-z._-]"), "_")
        val targetFile = File(updatesDir, "ClipSync-$safeVersion.apk")
        val partFile = File(updatesDir, "ClipSync-$safeVersion.apk.part")
        var lastErr = "下载失败"

        for (candidate in candidates) {
            val downloadUrl = "${candidate.baseUrl}$fileName"
            val req = Request.Builder()
                .url(downloadUrl)
                .header("User-Agent", "ClipSync-Android/$currentVersion")
                .applyRelayUpdateAuth(candidate.viaRelay, effectiveRelayToken, fileName)
                .get()
                .build()
            try {
                val client = if (candidate.viaRelay) relayDownloadClient else downloadClient
                client.newCall(req).execute().use { resp ->
                    if (!resp.isSuccessful) {
                        lastErr = formatFriendlyHttpError(resp.code)
                        AppLogger.warn("AppUpdate", "download HTTP ${resp.code} from $downloadUrl")
                        return@use
                    }
                    val body = resp.body ?: run {
                        lastErr = "响应体为空"
                        return@use
                    }
                    val headerContentLength = body.contentLength()
                    val totalBytes = headerContentLength.takeIf { it > 0L } ?: check.sizeBytes
                    val digest = MessageDigest.getInstance("SHA-256")
                    var downloaded = 0L
                    var lastReportedPct = -1
                    var lastReportTimeMs = 0L

                    if (partFile.exists()) partFile.delete()
                    onProgress(0, 0L, totalBytes, candidate.viaRelay)
                    FileOutputStream(partFile).use { fos ->
                        body.byteStream().use { input ->
                            val buf = ByteArray(32 * 1024)
                            while (true) {
                                val read = input.read(buf)
                                if (read <= 0) break
                                fos.write(buf, 0, read)
                                digest.update(buf, 0, read)
                                downloaded += read
                                val now = System.currentTimeMillis()
                                val pct = if (totalBytes > 0L) {
                                    ((downloaded * 100L) / totalBytes).toInt().coerceIn(0, 100)
                                } else {
                                    0
                                }
                                if (pct != lastReportedPct && (now - lastReportTimeMs >= 120L || pct == 100)) {
                                    lastReportedPct = pct
                                    lastReportTimeMs = now
                                    onProgress(pct, downloaded, totalBytes, candidate.viaRelay)
                                }
                            }
                            fos.flush()
                        }
                    }

                    if (downloaded <= 0L) {
                        partFile.delete()
                        lastErr = "下载文件为空"
                        return@use
                    }

                    if (headerContentLength > 0L && downloaded != headerContentLength) {
                        partFile.delete()
                        lastErr = "安装包下载不完整"
                        AppLogger.warn(
                            "AppUpdate",
                            "content-length mismatch from $downloadUrl: downloaded=$downloaded header=$headerContentLength"
                        )
                        return@use
                    }

                    if (check.sizeBytes > 0L && downloaded != check.sizeBytes) {
                        partFile.delete()
                        lastErr = "安装包大小与更新清单不一致"
                        AppLogger.warn(
                            "AppUpdate",
                            "size mismatch from $downloadUrl: downloaded=$downloaded expected=${check.sizeBytes}"
                        )
                        return@use
                    }

                    val actualSha = digest.digest().joinToString("") { "%02x".format(it) }
                    if (actualSha != expectedSha) {
                        partFile.delete()
                        lastErr = "安装包 SHA-256 校验不一致"
                        AppLogger.warn("AppUpdate", "sha mismatch from $downloadUrl: actual=$actualSha expected=$expectedSha")
                        return@use
                    }

                    if (targetFile.exists()) targetFile.delete()
                    if (!partFile.renameTo(targetFile)) {
                        partFile.copyTo(targetFile, overwrite = true)
                        partFile.delete()
                    }

                    val verifyRes = verifyApkPackageAndSignature(context, targetFile)
                    if (verifyRes.isFailure) {
                        targetFile.delete()
                        val verifyMsg = verifyRes.exceptionOrNull()?.message ?: "安装包签名校验失败，已阻止安装"
                        lastErr = verifyMsg
                        AppLogger.warn("AppUpdate", "APK package/signature verification failed from $downloadUrl: $verifyMsg")
                        return@use
                    }

                    onProgress(100, downloaded, totalBytes.coerceAtLeast(downloaded), candidate.viaRelay)
                    return@withContext Result.success(targetFile)
                }
            } catch (ex: Exception) {
                partFile.delete()
                lastErr = formatFriendlyException(ex)
                AppLogger.warn("AppUpdate", "download failed from $downloadUrl: ${ex.message ?: ex.javaClass.simpleName}")
            }
        }

        Result.failure(IllegalStateException(lastErr))
    }

    /** 检查当前应用是否已获得“安装未知应用”系统权限。 */
    fun canInstallPackages(context: Context): Boolean = context.packageManager.canRequestPackageInstalls()

    /** 构造跳转系统“允许安装未知应用”设置页的 Intent。 */
    fun buildUnknownSourcesSettingsIntent(context: Context): Intent =
        Intent(Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES, Uri.parse("package:${context.packageName}"))

    /** 校验待安装 APK 的包名、版本号（防降级）及签名证书与当前应用一致。 */
    fun verifyApkPackageAndSignature(context: Context, apkFile: File): Result<Unit> {
        apkIntegrityVerifier?.let { return it(context, apkFile) }
        return verifyDownloadedApkPackageAndSignature(context, apkFile)
    }

    /** 复核 APK 包名与签名后，通过 FileProvider 构造调起系统 APK 安装器的 Intent。 */
    fun buildInstallIntent(context: Context, apkFile: File): Intent {
        val verifyRes = verifyApkPackageAndSignature(context, apkFile)
        if (verifyRes.isFailure) {
            runCatching { apkFile.delete() }
            throw SecurityException(verifyRes.exceptionOrNull()?.message ?: "安装包签名校验失败，已阻止安装")
        }
        val uri = FileProvider.getUriForFile(context, "${context.packageName}.fileprovider", apkFile)
        return Intent(Intent.ACTION_VIEW).apply {
            setDataAndType(uri, "application/vnd.android.package-archive")
            addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
            addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
        }
    }

    private fun Request.Builder.applyRelayUpdateAuth(
        viaRelay: Boolean,
        relayToken: String?,
        fileName: String
    ): Request.Builder {
        val trimmed = relayToken?.trim().orEmpty()
        if (!viaRelay || trimmed.isBlank()) return this
        val ts = System.currentTimeMillis() / 1000L
        val sig = SyncCrypto.computeUpdateProxySignature(trimmed, ts, fileName)
        return header(SyncCrypto.UPDATE_TS_HEADER, ts.toString())
            .header(SyncCrypto.UPDATE_AUTH_HEADER, sig)
    }

    private fun cleanupOldUpdates(updatesDir: File) {
        updatesDir.listFiles()?.forEach { file ->
            runCatching { file.delete() }
        }
    }

    companion object {
        const val REPOSITORY_URL = "https://github.com/mjping/clip-sync"
        const val DEFAULT_APK_FILE_NAME = "ClipSync-Android.apk"
        const val DEFAULT_GITHUB_DOWNLOAD_BASE = "https://github.com/mjping/clip-sync/releases/latest/download/"
        const val DOWNLOAD_CONNECT_TIMEOUT_SECONDS = 15L
        const val DOWNLOAD_READ_TIMEOUT_SECONDS = 180L

        /**
         * 将规范化后的中转 WebSocket 地址（`ws://` / `wss://`）转换为对应的 HTTP 更新代理基地址 `/updates/`。
         */
        fun deriveRelayUpdatesBaseUrl(effectiveRelayUrl: String?): String? {
            val raw = effectiveRelayUrl?.trim().orEmpty()
            if (raw.isBlank()) return null
            val uri = runCatching { URI(raw) }.getOrNull() ?: return null
            val httpScheme = when (uri.scheme?.lowercase()) {
                "ws", "http" -> "http"
                "wss", "https" -> "https"
                else -> return null
            }
            val host = uri.host?.takeIf { it.isNotBlank() } ?: return null
            val portPart = if (uri.port > 0 &&
                !((httpScheme == "http" && uri.port == 80) || (httpScheme == "https" && uri.port == 443))
            ) {
                ":${uri.port}"
            } else {
                ""
            }
            val rawPath = uri.path.orEmpty().trimEnd('/')
            val prefixPath = when {
                rawPath.equals("/ws", ignoreCase = true) -> ""
                rawPath.endsWith("/ws", ignoreCase = true) -> rawPath.dropLast(3)
                else -> rawPath
            }
            return "$httpScheme://$host$portPart$prefixPath/updates/"
        }

        /** 构建有序的更新源列表：优先中转站代理，其次 GitHub Releases。 */
        fun buildCandidateSources(
            effectiveRelayUrl: String?,
            githubDownloadBase: String = DEFAULT_GITHUB_DOWNLOAD_BASE
        ): List<UpdateSourceCandidate> {
            val list = mutableListOf<UpdateSourceCandidate>()
            deriveRelayUpdatesBaseUrl(effectiveRelayUrl)?.let { relayBase ->
                list += UpdateSourceCandidate(relayBase, viaRelay = true)
            }
            val normalizedGithub = if (githubDownloadBase.endsWith("/")) githubDownloadBase else "$githubDownloadBase/"
            if (list.none { it.baseUrl.equals(normalizedGithub, ignoreCase = true) }) {
                list += UpdateSourceCandidate(normalizedGithub, viaRelay = false)
            }
            return list
        }

        internal fun buildOrderedDownloadSources(
            preferredBaseUrl: String?,
            effectiveRelayUrl: String?,
            githubDownloadBase: String = DEFAULT_GITHUB_DOWNLOAD_BASE
        ): List<UpdateSourceCandidate> {
            val defaults = buildCandidateSources(effectiveRelayUrl, githubDownloadBase)
            val preferred = preferredBaseUrl?.trim()?.takeIf { it.isNotBlank() } ?: return defaults
            val hit = defaults.firstOrNull { it.baseUrl.equals(preferred, ignoreCase = true) }
                ?: UpdateSourceCandidate(
                    if (preferred.endsWith("/")) preferred else "$preferred/",
                    viaRelay = !preferred.contains("github.com", ignoreCase = true)
                )
            return listOf(hit) + defaults.filterNot { it.baseUrl.equals(hit.baseUrl, ignoreCase = true) }
        }

        /** 判断远端发布版本是否高于本地已安装版本。 */
        fun isRemoteVersionNewer(
            remoteVersion: String,
            remoteVersionCode: Int,
            localVersion: String,
            localVersionCode: Int
        ): Boolean {
            val semVerCmp = compareSemVer(remoteVersion, localVersion)
            if (semVerCmp > 0) return true
            if (semVerCmp < 0) return false
            return remoteVersionCode > 0 && localVersionCode > 0 && remoteVersionCode > localVersionCode
        }

        /** 比较两个语义化版本号（如 `2.1.0` 与 `2.0.0`），返回值 `> 0` 表示 `left` 更新。 */
        fun compareSemVer(left: String, right: String): Int {
            val a = parseSemVerParts(left)
            val b = parseSemVerParts(right)
            for (i in 0 until 3) {
                if (a[i] != b[i]) return a[i].compareTo(b[i])
            }
            val aPre = left.substringAfter('-', "")
            val bPre = right.substringAfter('-', "")
            if (aPre.isEmpty() && bPre.isNotEmpty()) return 1
            if (aPre.isNotEmpty() && bPre.isEmpty()) return -1
            return aPre.compareTo(bPre, ignoreCase = true)
        }

        private fun parseSemVerParts(raw: String): IntArray {
            val core = raw.trim().trimStart('v', 'V').substringBefore('-').substringBefore('+')
            val parts = core.split('.')
            return IntArray(3) { idx ->
                parts.getOrNull(idx)?.toIntOrNull() ?: 0
            }
        }

        private fun sanitizeApkFileName(name: String): String {
            val cleaned = name.trim().substringAfterLast('/').substringAfterLast('\\')
            return if (cleaned.endsWith(".apk", ignoreCase = true) && cleaned.matches(Regex("[A-Za-z0-9._-]+"))) {
                cleaned
            } else {
                DEFAULT_APK_FILE_NAME
            }
        }

        /** 校验是否为合法的 64 位十六进制 SHA-256 摘要。 */
        fun isValidSha256Hex(raw: String?): Boolean {
            val s = raw?.trim().orEmpty()
            return s.length == 64 && s.all { it in '0'..'9' || it in 'a'..'f' || it in 'A'..'F' }
        }

        /** 校验待安装 APK 签名证书集合与当前已安装应用签名集合是否完全一致且非空。 */
        internal fun areSignerDigestsTrusted(
            apkSignerDigests: Set<String>,
            installedSignerDigests: Set<String>
        ): Boolean = apkSignerDigests.isNotEmpty() &&
            installedSignerDigests.isNotEmpty() &&
            apkSignerDigests == installedSignerDigests

        internal fun verifyDownloadedApkPackageAndSignature(context: Context, apkFile: File): Result<Unit> {
            if (!apkFile.isFile || apkFile.length() <= 0L) {
                return Result.failure(IllegalStateException("安装包文件不存在或为空"))
            }
            val pm = context.packageManager
            val archiveInfo = getPackageArchiveInfoWithSigning(pm, apkFile.absolutePath)
                ?: return Result.failure(IllegalStateException("安装包解析失败，文件可能已损坏"))

            if (archiveInfo.packageName != context.packageName) {
                return Result.failure(IllegalStateException("安装包应用标识不匹配，已阻止安装"))
            }

            val installedInfo = getInstalledPackageInfoWithSigning(pm, context.packageName)
                ?: return Result.failure(IllegalStateException("无法读取当前应用签名信息，已阻止安装"))

            if (archiveInfo.longVersionCode < installedInfo.longVersionCode) {
                return Result.failure(IllegalStateException("安装包版本低于当前已安装版本，已阻止安装"))
            }

            val apkDigests = extractSigningCertSha256Set(archiveInfo.signingInfo)
            val installedDigests = extractSigningCertSha256Set(installedInfo.signingInfo)
            if (!areSignerDigestsTrusted(apkDigests, installedDigests)) {
                return Result.failure(IllegalStateException("安装包签名校验失败，已阻止安装"))
            }
            return Result.success(Unit)
        }

        private fun getPackageArchiveInfoWithSigning(pm: PackageManager, apkPath: String): PackageInfo? {
            return runCatching {
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                    pm.getPackageArchiveInfo(
                        apkPath,
                        PackageManager.PackageInfoFlags.of(PackageManager.GET_SIGNING_CERTIFICATES.toLong())
                    )
                } else {
                    @Suppress("DEPRECATION")
                    pm.getPackageArchiveInfo(apkPath, PackageManager.GET_SIGNING_CERTIFICATES)
                }
            }.getOrNull()
        }

        private fun getInstalledPackageInfoWithSigning(pm: PackageManager, packageName: String): PackageInfo? {
            return runCatching {
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                    pm.getPackageInfo(
                        packageName,
                        PackageManager.PackageInfoFlags.of(PackageManager.GET_SIGNING_CERTIFICATES.toLong())
                    )
                } else {
                    @Suppress("DEPRECATION")
                    pm.getPackageInfo(packageName, PackageManager.GET_SIGNING_CERTIFICATES)
                }
            }.getOrNull()
        }

        private fun extractSigningCertSha256Set(signingInfo: SigningInfo?): Set<String> {
            val signers = signingInfo?.apkContentsSigners ?: return emptySet()
            if (signers.isEmpty()) return emptySet()
            val md = MessageDigest.getInstance("SHA-256")
            return signers.mapTo(LinkedHashSet(signers.size)) { sig ->
                md.reset()
                md.digest(sig.toByteArray()).joinToString("") { "%02x".format(it) }
            }
        }

        /** 格式化更新源展示标签（与 Windows 端保持一致）。 */
        fun formatSourceLabel(viaRelay: Boolean): String = if (viaRelay) "中转站加速" else "GitHub"

        /** 格式化“正在检查更新”状态文案。 */
        fun formatCheckingStatus(effectiveRelayUrl: String?): String =
            if (deriveRelayUpdatesBaseUrl(effectiveRelayUrl) != null) {
                "正在通过中转站加速检查更新..."
            } else {
                "正在检查新版本..."
            }

        /** 格式化“当前已是最新版本”状态文案，明确展示实际命中的检查通道。 */
        fun formatUpToDateStatus(result: UpdateCheckResult): String =
            "当前已是最新版本 v${result.currentVersion}（通过${result.sourceLabel}检查）"

        /** 将 HTTP 状态码转换为用户友好的中文提示。 */
        fun formatFriendlyHttpError(statusCode: Int): String = when (statusCode) {
            404 -> "暂未检测到线上发布版本"
            403, 429 -> "更新源访问受限，请稍后再试"
            502, 503, 504 -> "更新服务暂时不可用，请稍后再试"
            else -> "更新源返回异常状态（$statusCode）"
        }

        /** 将网络或解析异常转换为用户友好的中文提示。 */
        fun formatFriendlyException(ex: Exception): String = when (ex) {
            is SocketTimeoutException -> "连接更新源超时，请检查网络"
            is IOException -> "无法连接更新源，请检查网络"
            else -> "检查更新失败，请检查网络后重试"
        }
    }
}
