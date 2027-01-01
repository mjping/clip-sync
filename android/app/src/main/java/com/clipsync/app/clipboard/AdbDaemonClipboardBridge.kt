package com.clipsync.app.clipboard

import android.content.Context
import android.os.IBinder
import android.os.ParcelFileDescriptor
import com.clipsync.app.BuildConfig
import com.clipsync.app.IClipboardEventCallback
import com.clipsync.app.IClipboardMonitorService
import com.clipsync.app.crypto.SyncCrypto
import com.clipsync.app.data.AppLogger
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull
import java.io.BufferedReader
import java.io.ByteArrayOutputStream
import java.io.InputStreamReader
import java.net.InetSocketAddress
import java.net.Socket
import java.security.SecureRandom

data class AdbDaemonStatus(
    val wirelessAdbPaired: Boolean,
    val daemonAlive: Boolean,
    val monitorActive: Boolean,
    val daemonUid: Int,
    val daemonPid: Int,
    val daemonVersionCode: Int,
    val launchSource: String,
    val message: String
) {
    /** 当前在线守护进程是否由旧版本 APK 启动（升级后未重新激活）。 */
    val isVersionOutdated: Boolean
        get() = daemonAlive && daemonVersionCode > 0 && daemonVersionCode != BuildConfig.VERSION_CODE
}

/**
 * Manages lifecycle, Binder callback, and authenticated loopback doorbell re-attach
 * for ClipSync's standalone PrivilegedClipboardDaemon (shared by Wireless ADB & PC ADB modes).
 */
class AdbDaemonClipboardBridge(
    private val context: Context,
    private val onTextCaptured: (text: String, html: String?, originEventId: String) -> Unit,
    private val onImageCaptured: (mime: String, bytes: ByteArray, originEventId: String) -> Unit
) {
    companion object {
        private const val TAG = "AdbDaemonBridge"
        private const val PREFS_NAME = "clipsync_adb_daemon"
        private const val KEY_WIRELESS_PAIRED = "wireless_adb_paired"
        private const val KEY_REATTACH_TOKEN = "reattach_token"
        private const val KEY_REATTACH_PORT = "reattach_port"
        private const val KEY_DAEMON_PID = "daemon_pid"
        private const val KEY_DAEMON_UID = "daemon_uid"
        private const val KEY_DAEMON_SOURCE = "daemon_source"
        private const val KEY_DAEMON_VERSION = "daemon_version"
    }

    private val prefs = context.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)
    private val gate = Any()

    @Volatile
    private var monitorService: IClipboardMonitorService? = null

    @Volatile
    private var linkedDaemonBinder: IBinder? = null

    @Volatile
    private var currentDaemonPid: Int = -1

    @Volatile
    private var currentDaemonVersionCode: Int = -1

    @Volatile
    private var monitoringEnabled: Boolean = false

    @Volatile
    private var pendingAttachDeferred: CompletableDeferred<Boolean>? = null

    @Volatile
    private var pendingAttachRequiresCurrentVersion: Boolean = false

    private val _status = MutableStateFlow(
        AdbDaemonStatus(
            wirelessAdbPaired = prefs.getBoolean(KEY_WIRELESS_PAIRED, false),
            daemonAlive = false,
            monitorActive = false,
            daemonUid = -1,
            daemonPid = -1,
            daemonVersionCode = -1,
            launchSource = prefs.getString(KEY_DAEMON_SOURCE, "").orEmpty(),
            message = "后台监听服务未启动"
        )
    )
    val status: StateFlow<AdbDaemonStatus> = _status.asStateFlow()

    private val daemonDeathRecipient = IBinder.DeathRecipient {
        AppLogger.warn(TAG, "PrivilegedClipboardDaemon binder died.")
        synchronized(gate) {
            monitorService = null
            linkedDaemonBinder = null
            currentDaemonPid = -1
            currentDaemonVersionCode = -1
        }
        _status.value = _status.value.copy(
            daemonAlive = false,
            monitorActive = false,
            daemonUid = -1,
            daemonPid = -1,
            daemonVersionCode = -1,
            message = "后台监听进程已退出，需重新激活"
        )
    }

    private val eventCallback = object : IClipboardEventCallback.Stub() {
        override fun onTextChanged(text: String?, html: String?, originEventId: String?) {
            if (!monitoringEnabled) return
            val cleanHtml = html?.takeIf { it.isNotBlank() }
            if (!text.isNullOrEmpty() || cleanHtml != null) {
                onTextCaptured(text.orEmpty(), cleanHtml, originEventId ?: "")
            }
        }

        override fun onImageChanged(
            mime: String?,
            pfd: ParcelFileDescriptor?,
            length: Int,
            originEventId: String?
        ) {
            if (!monitoringEnabled) {
                runCatching { pfd?.close() }
                return
            }
            if (mime.isNullOrBlank() || pfd == null || length <= 0) {
                runCatching { pfd?.close() }
                return
            }
            try {
                ParcelFileDescriptor.AutoCloseInputStream(pfd).use { input ->
                    val out = ByteArrayOutputStream(length.coerceAtMost(1024 * 1024))
                    val buf = ByteArray(16 * 1024)
                    while (true) {
                        val n = input.read(buf)
                        if (n <= 0) break
                        out.write(buf, 0, n)
                    }
                    val bytes = out.toByteArray()
                    if (bytes.isNotEmpty()) {
                        onImageCaptured(mime, bytes, originEventId ?: "")
                    }
                }
            } catch (t: Throwable) {
                AppLogger.warn(TAG, "Failed reading image from daemon pipe", t)
            }
        }

        override fun onStatusChanged(active: Boolean, message: String?) {
            if (!message.isNullOrBlank() &&
                (message.contains("失败") || message.contains("超过") || message.contains("异常"))
            ) {
                AppLogger.warn(TAG, "Privileged daemon status: $message")
            }
            val cur = _status.value
            val effectiveActive = active && monitoringEnabled && isDaemonBinderAlive()
            _status.value = cur.copy(
                daemonAlive = isDaemonBinderAlive(),
                monitorActive = effectiveActive,
                message = message ?: cur.message
            )
            if (effectiveActive && (!pendingAttachRequiresCurrentVersion || isDaemonVersionCurrent())) {
                pendingAttachDeferred?.complete(true)
            }
        }
    }

    fun isWirelessAdbPaired(): Boolean = prefs.getBoolean(KEY_WIRELESS_PAIRED, false)

    fun setWirelessAdbPaired(paired: Boolean) {
        prefs.edit().putBoolean(KEY_WIRELESS_PAIRED, paired).apply()
        _status.value = _status.value.copy(wirelessAdbPaired = paired)
    }

    fun isDaemonBinderAlive(): Boolean =
        runCatching { linkedDaemonBinder?.isBinderAlive == true }.getOrDefault(false)

    fun isDaemonVersionCurrent(): Boolean =
        isDaemonBinderAlive() && currentDaemonVersionCode == BuildConfig.VERSION_CODE

    fun getOrCreateReattachToken(): String {
        val existing = prefs.getString(KEY_REATTACH_TOKEN, null)?.takeIf { it.length >= 32 }
        if (existing != null) return existing
        val bytes = ByteArray(32).also { SecureRandom().nextBytes(it) }
        val generated = SyncCrypto.toHexLower(bytes)
        prefs.edit().putString(KEY_REATTACH_TOKEN, generated).apply()
        return generated
    }

    fun onDaemonAttached(
        monitorBinder: IBinder,
        daemonUid: Int,
        daemonPid: Int,
        reattachPort: Int,
        launchSource: String,
        appVersionCode: Int,
        startMonitoringNow: Boolean
    ): String {
        val iface = IClipboardMonitorService.Stub.asInterface(monitorBinder)
        val token = getOrCreateReattachToken()
        var staleOldService: IClipboardMonitorService? = null

        synchronized(gate) {
            val oldBinder = linkedDaemonBinder
            val oldService = monitorService
            val oldPid = currentDaemonPid
            if (oldBinder != null && oldBinder !== monitorBinder) {
                runCatching { oldBinder.unlinkToDeath(daemonDeathRecipient, 0) }
                if (oldService != null && oldPid > 0 && oldPid != daemonPid) {
                    staleOldService = oldService
                }
            }
            runCatching { monitorBinder.linkToDeath(daemonDeathRecipient, 0) }
            linkedDaemonBinder = monitorBinder
            monitorService = iface
            currentDaemonPid = daemonPid
            currentDaemonVersionCode = appVersionCode
            monitoringEnabled = startMonitoringNow
        }

        if (staleOldService != null) {
            Thread {
                AppLogger.info(TAG, "Shutting down previous daemon instance before switching to pid=$daemonPid")
                runCatching { staleOldService?.destroy() }
            }.start()
        }

        prefs.edit()
            .putInt(KEY_REATTACH_PORT, reattachPort)
            .putInt(KEY_DAEMON_PID, daemonPid)
            .putInt(KEY_DAEMON_UID, daemonUid)
            .putString(KEY_DAEMON_SOURCE, launchSource)
            .putInt(KEY_DAEMON_VERSION, appVersionCode)
            .apply()

        if (appVersionCode > 0 && appVersionCode != BuildConfig.VERSION_CODE) {
            AppLogger.warn(
                TAG,
                "Attached daemon version ($appVersionCode) differs from app version (${BuildConfig.VERSION_CODE})"
            )
        }

        val sourceLabel = if (launchSource == "wireless_adb") "内置无线调试" else "电脑 ADB"
        _status.value = _status.value.copy(
            daemonAlive = true,
            monitorActive = false,
            daemonUid = daemonUid,
            daemonPid = daemonPid,
            daemonVersionCode = appVersionCode,
            launchSource = launchSource,
            message = if (startMonitoringNow) "正在激活$sourceLabel 后台监听..." else "守护进程在线（当前未启用）"
        )

        if (startMonitoringNow) {
            runCatching { iface.startMonitoring(eventCallback) }
                .onSuccess {
                    AppLogger.info(TAG, "Privileged daemon attached and monitoring started (uid=$daemonUid, pid=$daemonPid, source=$launchSource).")
                }
                .onFailure { err ->
                    AppLogger.error(TAG, "Failed to start monitoring on attached daemon", err)
                    _status.value = _status.value.copy(
                        monitorActive = false,
                        message = "启动后台监听异常：${err.message}"
                    )
                }
        } else {
            runCatching { iface.stopMonitoring() }
        }

        if (!pendingAttachRequiresCurrentVersion || appVersionCode == BuildConfig.VERSION_CODE) {
            pendingAttachDeferred?.complete(true)
        }
        return token
    }

    fun setMonitoringEnabled(enabled: Boolean) {
        monitoringEnabled = enabled
        val svc = synchronized(gate) { monitorService }
        if (svc == null || !isDaemonBinderAlive()) {
            _status.value = _status.value.copy(
                daemonAlive = false,
                monitorActive = false,
                message = if (enabled) "后台监听服务未启动" else "已暂停"
            )
            return
        }
        if (enabled) {
            runCatching { svc.startMonitoring(eventCallback) }
                .onFailure { err ->
                    AppLogger.warn(TAG, "Failed resuming daemon monitoring: ${err.message}")
                    _status.value = _status.value.copy(monitorActive = false, message = "恢复监听失败：${err.message}")
                }
        } else {
            runCatching { svc.stopMonitoring() }
            _status.value = _status.value.copy(monitorActive = false, message = "已切换至其他接入方式")
        }
    }

    /**
     * Prepares a waiter before launching a new daemon via ADB so caller can await actual Binder attachment.
     *
     * @param requireCurrentVersion 更新旧版守护进程时传 true，避免仍在线的旧进程回调提前触发完成
     */
    fun beginAwaitAttach(requireCurrentVersion: Boolean = false): CompletableDeferred<Boolean> {
        val deferred = CompletableDeferred<Boolean>()
        pendingAttachRequiresCurrentVersion = requireCurrentVersion
        pendingAttachDeferred = deferred
        return deferred
    }

    /**
     * Attempts to silently reattach to an already-running PrivilegedClipboardDaemon after app restart
     * by knocking on its loopback-only doorbell with our persisted 256-bit token.
     */
    suspend fun trySilentReattach(timeoutMs: Long = 1_500L): Boolean = withContext(Dispatchers.IO) {
        if (isDaemonBinderAlive()) {
            setMonitoringEnabled(true)
            return@withContext true
        }

        val port = prefs.getInt(KEY_REATTACH_PORT, 0)
        val token = prefs.getString(KEY_REATTACH_TOKEN, null).orEmpty()
        if (port !in 1..65535 || token.isBlank()) {
            return@withContext false
        }

        val waiter = beginAwaitAttach()
        val knocked = runCatching {
            Socket().use { sock ->
                sock.connect(InetSocketAddress("127.0.0.1", port), 500)
                sock.soTimeout = 800
                sock.getOutputStream().write("REATTACH $token\n".toByteArray(Charsets.UTF_8))
                sock.getOutputStream().flush()
                val resp = BufferedReader(InputStreamReader(sock.getInputStream(), Charsets.UTF_8)).readLine()
                resp?.trim() == "OK"
            }
        }.getOrDefault(false)

        if (!knocked) {
            return@withContext false
        }

        val attached = withTimeoutOrNull(timeoutMs) { waiter.await() } == true
        if (attached && isDaemonBinderAlive()) {
            AppLogger.info(TAG, "Silently reattached to existing PrivilegedClipboardDaemon on port $port.")
            return@withContext true
        }
        false
    }

    fun shutdownDaemonIfRunning() {
        val svc = synchronized(gate) {
            monitoringEnabled = false
            val s = monitorService
            linkedDaemonBinder?.let { runCatching { it.unlinkToDeath(daemonDeathRecipient, 0) } }
            linkedDaemonBinder = null
            monitorService = null
            currentDaemonPid = -1
            currentDaemonVersionCode = -1
            s
        }
        _status.value = _status.value.copy(
            daemonAlive = false,
            monitorActive = false,
            daemonUid = -1,
            daemonPid = -1,
            daemonVersionCode = -1,
            message = "后台监听服务已停止"
        )
        if (svc != null) {
            Thread { runCatching { svc.destroy() } }.start()
        }
    }
}
