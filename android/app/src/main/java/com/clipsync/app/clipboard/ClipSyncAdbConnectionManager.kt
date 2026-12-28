package com.clipsync.app.clipboard

import android.content.Context
import android.os.Build
import com.clipsync.app.data.AppLogger
import io.github.muntashirakon.adb.AbsAdbConnectionManager
import io.github.muntashirakon.adb.AdbPairingRequiredException
import io.github.muntashirakon.adb.android.AndroidUtils
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import java.io.ByteArrayOutputStream
import java.io.File
import java.security.PrivateKey
import java.security.cert.Certificate
import java.util.concurrent.TimeUnit

class WirelessAdbPairingRequiredException(message: String) : IllegalStateException(message)

/**
 * Manages on-device Android 11+ Wireless Debugging pairing (SPAKE2 + TLS 1.3) and
 * local loopback/LAN ADB shell execution via libadb-android without installing Shizuku.
 */
class ClipSyncAdbConnectionManager(
    private val context: Context
) : AbsAdbConnectionManager() {

    private val tag = "WirelessAdb"
    private val keyStore = AdbKeyStore(File(context.filesDir, "adb_identity"))
    private val opGate = Any()

    init {
        setApi(Build.VERSION.SDK_INT)
        setTimeout(10L, TimeUnit.SECONDS)
        setThrowOnUnauthorised(true)
    }

    override fun getPrivateKey(): PrivateKey = keyStore.getOrCreate().privateKey

    override fun getCertificate(): Certificate = keyStore.getOrCreate().certificate

    override fun getDeviceName(): String {
        val model = Build.MODEL?.trim().orEmpty().ifBlank { "Android" }
        return "ClipSync-$model"
    }

    suspend fun pairDevice(host: String, port: Int, pairingCode: String): Result<Unit> =
        withContext(Dispatchers.IO) {
            synchronized(opGate) {
                runCatching {
                    val cleanHost = host.trim().ifBlank { "127.0.0.1" }
                    val cleanCode = pairingCode.trim().filter { it.isDigit() }
                    AppLogger.info(tag, "Pairing Wireless ADB at $cleanHost:$port ...")
                    val ok = pair(cleanHost, port, cleanCode)
                    if (!ok) {
                        error("配对被系统拒绝，请确认 6 位配对码和端口正确且弹窗尚未关闭")
                    }
                    AppLogger.info(tag, "Wireless ADB pairing succeeded.")
                }.onFailure { err ->
                    AppLogger.warn(tag, "Wireless ADB pairing failed: ${err.message}", err)
                }
            }
        }

    /**
     * Connects to the device's local Wireless Debugging daemon (auto-discovered via mDNS or explicit port)
     * and spawns ClipSync's detached PrivilegedClipboardDaemon under UID 2000.
     */
    suspend fun connectAndLaunchDaemon(
        explicitHost: String? = null,
        explicitPort: Int? = null
    ): Result<String> = withContext(Dispatchers.IO) {
        synchronized(opGate) {
            try {
                runCatching { disconnect() }

                val connected = if (explicitPort != null && explicitPort in 1..65535) {
                    val targetHost = explicitHost?.trim()?.takeIf { it.isNotBlank() }
                        ?: runCatching { AndroidUtils.getHostIpAddress(context) }.getOrNull()
                            ?.takeIf { it.isNotBlank() }
                        ?: "127.0.0.1"
                    AppLogger.info(tag, "Connecting Wireless ADB explicitly to $targetHost:$explicitPort")
                    connect(targetHost, explicitPort)
                } else {
                    AppLogger.info(tag, "Auto-discovering local Wireless Debugging port via mDNS...")
                    autoConnect(context, 6_000L)
                }

                if (!connected || !isConnected) {
                    return@synchronized Result.failure(
                        IllegalStateException("未发现已开启的无线调试服务，请先在「开发者选项」中打开「无线调试」")
                    )
                }

                val apkPath = context.applicationInfo.sourceDir
                val cmd = AdbCommandBuilder.buildDeviceShellLaunchCommand(apkPath, "wireless_adb")
                AppLogger.info(tag, "Launching PrivilegedClipboardDaemon via Wireless ADB shell...")

                val output = executeShellCommandBounded(cmd, maxWaitMs = 5_000L)
                AppLogger.info(tag, "Wireless ADB launch shell output: ${output.trim().take(300)}")

                if (output.contains("CLIPSYNC_DAEMON_ERROR")) {
                    val reason = output.lineSequence()
                        .firstOrNull { it.contains("CLIPSYNC_DAEMON_ERROR") }
                        ?.substringAfter("CLIPSYNC_DAEMON_ERROR")
                        ?.trim()
                        .orEmpty()
                    return@synchronized Result.failure(
                        IllegalStateException("后台监听服务启动异常${if (reason.isNotBlank()) "：$reason" else ""}")
                    )
                }
                if (output.contains("inaccessible or not found", ignoreCase = true) ||
                    output.contains("Permission denied", ignoreCase = true)
                ) {
                    return@synchronized Result.failure(
                        IllegalStateException("ADB Shell 启动命令执行异常：${output.trim().take(120)}")
                    )
                }

                Result.success(output)
            } catch (e: AdbPairingRequiredException) {
                AppLogger.warn(tag, "Wireless ADB requires pairing first", e)
                Result.failure(
                    WirelessAdbPairingRequiredException("本机尚未完成无线调试配对，请先进行一次配对")
                )
            } catch (t: Throwable) {
                AppLogger.warn(tag, "Wireless ADB connect/launch failed: ${t.message}", t)
                val msg = when {
                    t.message?.contains("Connection refused", ignoreCase = true) == true ->
                        "连接被拒绝，请确认系统「无线调试」已开启且端口号正确"
                    t.message?.contains("timed out", ignoreCase = true) == true ->
                        "连接无线调试超时，请确认已开启「无线调试」并连接 Wi-Fi"
                    else -> t.message ?: "无线调试连接失败"
                }
                Result.failure(IllegalStateException(msg, t))
            } finally {
                runCatching { disconnect() }
            }
        }
    }

    private fun executeShellCommandBounded(command: String, maxWaitMs: Long): String {
        // Use raw "shell:<cmd>" destination; LocalServices.SHELL varargs quotes the entire string as one argv.
        val stream = openStream("shell:$command")
        val out = ByteArrayOutputStream()
        val readerThread = Thread {
            runCatching {
                stream.openInputStream().use { input ->
                    val buf = ByteArray(1024)
                    var total = 0
                    while (total < 8192) {
                        val n = input.read(buf)
                        if (n <= 0) break
                        out.write(buf, 0, n)
                        total += n
                    }
                }
            }
        }.apply {
            isDaemon = true
            start()
        }
        runCatching { readerThread.join(maxWaitMs) }
        runCatching { stream.close() }
        return out.toString(Charsets.UTF_8.name())
    }
}
