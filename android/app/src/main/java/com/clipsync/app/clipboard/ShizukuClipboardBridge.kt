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
    private val tag = "ShizukuBridge"
    private val requestCode = 10042

    private val _status = MutableStateFlow(
        ShizukuStatus(false, false, false, "检测 Shizuku 状态中...")
    )
    val status: StateFlow<ShizukuStatus> = _status.asStateFlow()

    @Volatile
    private var monitorService: IClipboardMonitorService? = null
    private var started = false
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
            val cleanHtml = html?.takeIf { it.isNotBlank() }
            if (!text.isNullOrEmpty() || cleanHtml != null) {
                onTextCaptured(text.orEmpty(), cleanHtml, originEventId ?: "")
            }
        }

        override fun onImageChanged(mime: String?, pfd: ParcelFileDescriptor?, length: Int, originEventId: String?) {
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
                    if (bytes.isNotEmpty()) {
                        onImageCaptured(mime, bytes, originEventId ?: "")
                    }
                }
            } catch (t: Throwable) {
                AppLogger.warn(tag, "Failed reading image from Shizuku pipe", t)
            }
        }

        override fun onStatusChanged(active: Boolean, message: String?) {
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
            monitorService = iface
            bound = true
            runCatching { iface.startMonitoring(eventCallback) }
                .onSuccess { AppLogger.info(tag, "Shizuku clipboard monitor service connected and active.") }
                .onFailure {
                    AppLogger.error(tag, "Failed to start Shizuku monitoring", it)
                    _status.value = ShizukuStatus(true, true, false, "启动 Shizuku 监听异常: ${it.message}")
                }
        }

        override fun onServiceDisconnected(name: ComponentName?) {
            monitorService = null
            bound = false
            refreshAndBind()
        }
    }

    private val binderReceivedListener = Shizuku.OnBinderReceivedListener { refreshAndBind() }
    private val binderDeadListener = Shizuku.OnBinderDeadListener {
        monitorService = null
        bound = false
        _status.value = ShizukuStatus(
            binderAlive = false,
            permissionGranted = false,
            monitorActive = false,
            message = "Shizuku 未运行（电脑→手机仍自动同步；手机→电脑可用下拉磁贴或切回前台）"
        )
    }
    private val permissionListener = Shizuku.OnRequestPermissionResultListener { code, result ->
        if (code == requestCode) {
            if (result == PackageManager.PERMISSION_GRANTED) {
                refreshAndBind()
            } else {
                _status.value = ShizukuStatus(true, false, false, "未授予 Shizuku 权限，仅兜底模式可用")
            }
        }
    }

    fun start() {
        if (started) return
        started = true
        Shizuku.addBinderReceivedListenerSticky(binderReceivedListener)
        Shizuku.addBinderDeadListener(binderDeadListener)
        Shizuku.addRequestPermissionResultListener(permissionListener)
        refreshAndBind()
    }

    fun requestPermissionIfNeeded() {
        val alive = runCatching { Shizuku.pingBinder() }.getOrDefault(false)
        if (!alive) {
            _status.value = ShizukuStatus(false, false, false, "未检测到 Shizuku，请确认 Shizuku App 显示“正在运行”后重试")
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
        val alive = runCatching { Shizuku.pingBinder() }.getOrDefault(false)
        if (!alive) {
            _status.value = ShizukuStatus(
                binderAlive = false,
                permissionGranted = false,
                monitorActive = false,
                message = "Shizuku 未运行（电脑→手机全自动；手机→电脑请激活 Shizuku 或使用快捷磁贴）"
            )
            return
        }

        val granted = runCatching { Shizuku.checkSelfPermission() == PackageManager.PERMISSION_GRANTED }.getOrDefault(false)
        if (!granted) {
            _status.value = ShizukuStatus(
                binderAlive = true,
                permissionGranted = false,
                monitorActive = false,
                message = "Shizuku 已运行但未授权，点击右侧“授权 Shizuku”开启后台无感同步"
            )
            return
        }

        if (monitorService != null && bound) {
            runCatching { monitorService?.startMonitoring(eventCallback) }
            return
        }

        _status.value = ShizukuStatus(true, true, false, "正在绑定 Shizuku 剪贴板监听服务...")
        runCatching {
            Shizuku.bindUserService(userServiceArgs, serviceConnection)
        }.onFailure {
            _status.value = ShizukuStatus(true, true, false, "绑定 Shizuku 服务失败: ${it.message}")
        }
    }

    fun stop() {
        if (!started) return
        started = false
        runCatching { Shizuku.removeBinderReceivedListener(binderReceivedListener) }
        runCatching { Shizuku.removeBinderDeadListener(binderDeadListener) }
        runCatching { Shizuku.removeRequestPermissionResultListener(permissionListener) }
        runCatching { monitorService?.stopMonitoring() }
        if (bound) {
            runCatching { Shizuku.unbindUserService(userServiceArgs, serviceConnection, true) }
        }
        monitorService = null
        bound = false
    }
}
