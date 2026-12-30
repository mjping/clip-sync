package com.clipsync.app.clipboard

import android.content.ComponentName
import android.content.Context
import android.content.ServiceConnection
import android.content.pm.PackageManager
import android.os.IBinder
import android.os.ParcelFileDescriptor
import android.util.Log
import com.clipsync.app.BuildConfig
import com.clipsync.app.IClipboardEventCallback
import com.clipsync.app.IClipboardMonitorService
import com.clipsync.app.data.AppLogger
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import rikka.shizuku.Shizuku
import java.io.ByteArrayOutputStream

data class ShizukuStatus(
    val installed: Boolean,
    val binderAlive: Boolean,
    val permissionGranted: Boolean,
    val monitorActive: Boolean,
    val message: String
)

class ShizukuClipboardBridge(
    private val context: Context,
    private val onTextCaptured: (text: String, html: String?, originEventId: String) -> Unit,
    private val onImageCaptured: (mime: String, bytes: ByteArray, originEventId: String) -> Unit
) {
    companion object {
        const val SHIZUKU_PACKAGE_NAME = "moe.shizuku.privileged.api"
    }

    private val tag = "ShizukuBridge"
    private val requestCode = 10042

    private val _status = MutableStateFlow(
        ShizukuStatus(
            installed = isShizukuInstalled(),
            binderAlive = false,
            permissionGranted = false,
            monitorActive = false,
            message = "检测 Shizuku 状态中..."
        )
    )
    val status: StateFlow<ShizukuStatus> = _status.asStateFlow()

    fun isShizukuInstalled(): Boolean = runCatching {
        if (android.os.Build.VERSION.SDK_INT >= android.os.Build.VERSION_CODES.TIRAMISU) {
            context.packageManager.getPackageInfo(
                SHIZUKU_PACKAGE_NAME,
                PackageManager.PackageInfoFlags.of(0)
            )
        } else {
            @Suppress("DEPRECATION")
            context.packageManager.getPackageInfo(SHIZUKU_PACKAGE_NAME, 0)
        }
        true
    }.getOrDefault(false)

    private val stateLock = Any()

    @Volatile
    private var monitorService: IClipboardMonitorService? = null

    @Volatile
    private var started = false

    @Volatile
    private var bound = false

    private val userServiceArgs: Shizuku.UserServiceArgs by lazy {
        Shizuku.UserServiceArgs(ComponentName(context.packageName, ShizukuClipboardUserService::class.java.name))
            .daemon(false)
            .processNameSuffix("shizuku_clip")
            .debuggable(BuildConfig.DEBUG)
            .version(BuildConfig.VERSION_CODE)
    }

    private val eventCallback = object : IClipboardEventCallback.Stub() {
        override fun onTextChanged(text: String?, html: String?, originEventId: String?) {
            if (!started) return
            val cleanHtml = html?.takeIf { it.isNotBlank() }
            if (!text.isNullOrEmpty() || cleanHtml != null) {
                onTextCaptured(text.orEmpty(), cleanHtml, originEventId ?: "")
            }
        }

        override fun onImageChanged(mime: String?, pfd: ParcelFileDescriptor?, length: Int, originEventId: String?) {
            if (!started) {
                runCatching { pfd?.close() }
                return
            }
            if (mime.isNullOrBlank() || pfd == null || length <= 0) return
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
                    if (bytes.isNotEmpty() && started) {
                        onImageCaptured(mime, bytes, originEventId ?: "")
                    }
                }
            } catch (t: Throwable) {
                AppLogger.warn(tag, "Failed reading image from Shizuku pipe", t)
            }
        }

        override fun onStatusChanged(active: Boolean, message: String?) {
            if (!started) return
            if (!message.isNullOrBlank() &&
                (message.contains("失败") || message.contains("超过") || message.contains("异常"))
            ) {
                AppLogger.warn(tag, "Shizuku monitor status: $message")
            }
            val cur = _status.value
            _status.value = cur.copy(
                monitorActive = active,
                message = message ?: cur.message
            )
        }
    }

    private val serviceConnection = object : ServiceConnection {
        override fun onServiceConnected(name: ComponentName?, service: IBinder?) {
            if (service == null || !service.pingBinder()) return
            val iface = IClipboardMonitorService.Stub.asInterface(service)
            val shouldStart = synchronized(stateLock) {
                if (!started) {
                    monitorService = null
                    bound = false
                    false
                } else {
                    monitorService = iface
                    bound = true
                    true
                }
            }
            if (!shouldStart) {
                AppLogger.info(tag, "Shizuku service connected after stop(); unbinding stale user service.")
                runCatching { iface.stopMonitoring() }
                runCatching { Shizuku.unbindUserService(userServiceArgs, this, true) }
                return
            }
            runCatching { iface.startMonitoring(eventCallback) }
                .onSuccess { AppLogger.info(tag, "Shizuku clipboard monitor service connected and active.") }
                .onFailure {
                    AppLogger.error(tag, "Failed to start Shizuku monitoring", it)
                    if (started) {
                        _status.value = ShizukuStatus(true, true, true, false, "启动后台监听异常：${it.message}")
                    }
                }
        }

        override fun onServiceDisconnected(name: ComponentName?) {
            val shouldRebind = synchronized(stateLock) {
                monitorService = null
                bound = false
                started
            }
            if (!shouldRebind) return
            refreshAndBind()
        }
    }

    private val binderReceivedListener = Shizuku.OnBinderReceivedListener {
        if (started) refreshAndBind()
    }
    private val binderDeadListener = Shizuku.OnBinderDeadListener {
        val active = synchronized(stateLock) {
            monitorService = null
            bound = false
            started
        }
        if (!active) return@OnBinderDeadListener
        val installed = isShizukuInstalled()
        _status.value = ShizukuStatus(
            installed = installed,
            binderAlive = false,
            permissionGranted = false,
            monitorActive = false,
            message = if (installed) "Shizuku 服务未启动" else "未安装 Shizuku"
        )
    }
    private val permissionListener = Shizuku.OnRequestPermissionResultListener { code, result ->
        if (!started) return@OnRequestPermissionResultListener
        if (code == requestCode) {
            if (result == PackageManager.PERMISSION_GRANTED) {
                refreshAndBind()
            } else {
                _status.value = ShizukuStatus(true, true, false, false, "未授予 Shizuku 权限")
            }
        }
    }

    fun probePassiveStatus(): ShizukuStatus {
        val installed = isShizukuInstalled()
        val alive = runCatching { Shizuku.pingBinder() }.getOrDefault(false)
        val granted = alive && runCatching {
            Shizuku.checkSelfPermission() == PackageManager.PERMISSION_GRANTED
        }.getOrDefault(false)
        val cur = _status.value
        val active = started && bound && alive && granted && cur.monitorActive
        val msg = when {
            active -> cur.message
            !alive -> if (installed) "Shizuku 服务未启动" else "未安装 Shizuku"
            !granted -> "Shizuku 已运行，待授权"
            else -> "Shizuku 已就绪"
        }
        return ShizukuStatus(
            installed = installed,
            binderAlive = alive,
            permissionGranted = granted,
            monitorActive = active,
            message = msg
        )
    }

    fun start() {
        synchronized(stateLock) {
            if (started) return
            started = true
        }
        Shizuku.addBinderReceivedListenerSticky(binderReceivedListener)
        Shizuku.addBinderDeadListener(binderDeadListener)
        Shizuku.addRequestPermissionResultListener(permissionListener)
        refreshAndBind()
    }

    fun requestPermissionIfNeeded() {
        val installed = isShizukuInstalled()
        val alive = runCatching { Shizuku.pingBinder() }.getOrDefault(false)
        if (!alive) {
            _status.value = ShizukuStatus(
                installed = installed,
                binderAlive = false,
                permissionGranted = false,
                monitorActive = false,
                message = if (installed) "Shizuku 服务未启动" else "未安装 Shizuku"
            )
            return
        }
        val granted = runCatching { Shizuku.checkSelfPermission() == PackageManager.PERMISSION_GRANTED }.getOrDefault(false)
        if (granted) {
            refreshAndBind()
        } else {
            Shizuku.requestPermission(requestCode)
        }
    }

    fun refreshAndBind() {
        if (!started) return
        val installed = isShizukuInstalled()
        val alive = runCatching { Shizuku.pingBinder() }.getOrDefault(false)
        if (!alive) {
            _status.value = ShizukuStatus(
                installed = installed,
                binderAlive = false,
                permissionGranted = false,
                monitorActive = false,
                message = if (installed) "Shizuku 服务未启动" else "未安装 Shizuku"
            )
            return
        }

        val granted = runCatching { Shizuku.checkSelfPermission() == PackageManager.PERMISSION_GRANTED }.getOrDefault(false)
        if (!granted) {
            _status.value = ShizukuStatus(
                installed = true,
                binderAlive = true,
                permissionGranted = false,
                monitorActive = false,
                message = "Shizuku 已运行，待授权"
            )
            return
        }

        if (monitorService != null && bound) {
            runCatching { monitorService?.startMonitoring(eventCallback) }
            return
        }

        _status.value = ShizukuStatus(true, true, true, false, "正在连接后台监听服务...")
        runCatching {
            Shizuku.bindUserService(userServiceArgs, serviceConnection)
        }.onFailure {
            _status.value = ShizukuStatus(true, true, true, false, "连接后台监听服务失败：${it.message}")
        }
    }

    fun stop() {
        val oldService: IClipboardMonitorService?
        synchronized(stateLock) {
            if (!started) return
            started = false
            oldService = monitorService
            monitorService = null
            bound = false
        }
        runCatching { Shizuku.removeBinderReceivedListener(binderReceivedListener) }
        runCatching { Shizuku.removeBinderDeadListener(binderDeadListener) }
        runCatching { Shizuku.removeRequestPermissionResultListener(permissionListener) }
        runCatching { oldService?.stopMonitoring() }
        // 无论 bound 是否已完成均执行 unbind，拦截仍在进行中的异步绑定请求
        runCatching { Shizuku.unbindUserService(userServiceArgs, serviceConnection, true) }
        _status.value = probePassiveStatus().copy(monitorActive = false)
    }
}
