package com.clipsync.app.clipboard

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.os.Build
import android.os.IBinder
import androidx.core.app.NotificationCompat
import androidx.core.app.RemoteInput
import androidx.core.content.ContextCompat
import com.clipsync.app.ClipSyncApplication
import com.clipsync.app.R
import com.clipsync.app.data.AppLogger
import io.github.muntashirakon.adb.android.AdbMdns
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.launch

/**
 * Short-lived foreground service for Android 11+ Wireless Debugging pairing via Notification RemoteInput.
 * Mirrors Shizuku's UX so users can enter the 6-digit pairing code directly in the notification shade
 * without leaving the system Wireless Debugging pairing dialog.
 */
class AdbPairingService : Service() {

    companion object {
        private const val TAG = "AdbPairingSvc"
        private const val CHANNEL_ID = "clipsync_adb_pairing"
        private const val ALERT_CHANNEL_ID = "clipsync_adb_pairing_alert"
        private const val NOTIFICATION_ID = 1042
        private const val KEY_PAIRING_CODE = "key_wireless_adb_pairing_code"
        private const val EXTRA_HOST = "extra_host"
        private const val EXTRA_PORT = "extra_port"

        const val ACTION_START = "com.clipsync.app.action.ADB_PAIRING_START"
        const val ACTION_STOP = "com.clipsync.app.action.ADB_PAIRING_STOP"
        const val ACTION_REPLY_CODE = "com.clipsync.app.action.ADB_PAIRING_REPLY"

        private val _isRunning = MutableStateFlow(false)
        val isRunning: StateFlow<Boolean> = _isRunning.asStateFlow()

        private val _statusMessage = MutableStateFlow("")
        val statusMessage: StateFlow<String> = _statusMessage.asStateFlow()

        private val _discoveredHost = MutableStateFlow("")
        val discoveredHost: StateFlow<String> = _discoveredHost.asStateFlow()

        private val _discoveredPort = MutableStateFlow(-1)
        val discoveredPort: StateFlow<Int> = _discoveredPort.asStateFlow()

        fun start(context: Context) {
            val intent = Intent(context, AdbPairingService::class.java).apply { action = ACTION_START }
            ContextCompat.startForegroundService(context, intent)
        }

        fun stop(context: Context) {
            if (!_isRunning.value) return
            val intent = Intent(context, AdbPairingService::class.java).apply { action = ACTION_STOP }
            runCatching { context.startService(intent) }
        }
    }

    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Main.immediate)
    private var mdns: AdbMdns? = null
    private var timeoutJob: Job? = null

    @Volatile
    private var latestHost: String = "127.0.0.1"

    @Volatile
    private var latestPort: Int = -1

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onCreate() {
        super.onCreate()
        createNotificationChannel()
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        when (intent?.action) {
            ACTION_STOP -> {
                stopAndCleanup()
                return START_NOT_STICKY
            }
            ACTION_REPLY_CODE -> {
                val inputCode = RemoteInput.getResultsFromIntent(intent)
                    ?.getCharSequence(KEY_PAIRING_CODE)
                    ?.toString()
                    .orEmpty()
                val host = intent.getStringExtra(EXTRA_HOST)?.takeIf { it.isNotBlank() } ?: latestHost
                val port = intent.getIntExtra(EXTRA_PORT, latestPort)
                handleReplyCode(host, port, inputCode)
                return START_NOT_STICKY
            }
            else -> {
                beginPairingDiscovery()
                return START_NOT_STICKY
            }
        }
    }

    private fun beginPairingDiscovery() {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.R) {
            _statusMessage.value = "Android 10 不支持无线调试，请使用电脑 ADB 或 Shizuku"
            stopSelf()
            return
        }

        _isRunning.value = true
        _discoveredHost.value = ""
        _discoveredPort.value = -1
        latestPort = -1
        _statusMessage.value = "正在搜索无线调试配对服务，请打开「无线调试 → 使用/输入配对码配对设备」"

        val searchingNotification = buildSearchingNotification()
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE) {
            startForeground(NOTIFICATION_ID, searchingNotification, ServiceInfo.FOREGROUND_SERVICE_TYPE_SPECIAL_USE)
        } else {
            startForeground(NOTIFICATION_ID, searchingNotification)
        }

        stopMdnsOnly()
        val discovery = AdbMdns(this, AdbMdns.SERVICE_TYPE_TLS_PAIRING) { hostAddress, port ->
            if (port <= 0) return@AdbMdns
            val host = hostAddress?.hostAddress?.takeIf { it.isNotBlank() } ?: "127.0.0.1"
            AppLogger.info(TAG, "Discovered Wireless ADB pairing service at $host:$port")
            latestHost = host
            latestPort = port
            _discoveredHost.value = host
            _discoveredPort.value = port
            _statusMessage.value = "已发现配对服务（$host:$port），请下滑展开顶部「填 6 位配对码」通知输入，或在分屏/小窗直接填写"
            promoteForegroundNotification(buildFoundNotification(host, port))
        }
        mdns = discovery
        runCatching { discovery.start() }.onFailure { err ->
            AppLogger.warn(TAG, "Failed starting AdbMdns pairing discovery", err)
            _statusMessage.value = "启动配对搜索失败：${err.message}"
        }

        timeoutJob?.cancel()
        timeoutJob = scope.launch {
            delay(5 * 60 * 1000L)
            AppLogger.info(TAG, "Pairing discovery timed out after 5 minutes; stopping service.")
            _statusMessage.value = "配对搜索已超时，需要时请重新开启"
            stopAndCleanup()
        }
    }

    private fun handleReplyCode(host: String, port: Int, rawCode: String) {
        val validated = AdbCommandBuilder.validatePairingInput(host, port.toString(), rawCode)
        if (validated.isFailure) {
            val msg = validated.exceptionOrNull()?.message ?: "配对码无效"
            _statusMessage.value = msg
            if (port > 0) {
                promoteForegroundNotification(buildFoundNotification(host, port, errorHint = msg))
            }
            return
        }

        val params = validated.getOrThrow()
        _statusMessage.value = "正在配对并启动后台同步服务..."
        promoteForegroundNotification(buildProgressNotification("正在配对并激活...", "端口 ${params.port}，请稍候"))

        val app = application as ClipSyncApplication
        scope.launch {
            val res = app.backgroundMonitor.pairAndActivateWirelessAdb(
                host = params.host,
                port = params.port,
                pairingCode = params.pairingCode
            )
            res.onSuccess {
                _statusMessage.value = "配对成功，后台无感同步已开启"
                stopAndCleanup()
            }.onFailure { err ->
                val msg = err.message ?: "配对失败，请核对 6 位配对码后重试"
                _statusMessage.value = msg
                if (latestPort > 0) {
                    promoteForegroundNotification(buildFoundNotification(latestHost, latestPort, errorHint = msg))
                } else {
                    promoteForegroundNotification(buildSearchingNotification(errorHint = msg))
                }
            }
        }
    }

    private fun stopMdnsOnly() {
        runCatching { mdns?.stop() }
        mdns = null
    }

    private fun stopAndCleanup() {
        timeoutJob?.cancel()
        stopMdnsOnly()
        _isRunning.value = false
        _discoveredHost.value = ""
        _discoveredPort.value = -1
        runCatching { stopForeground(STOP_FOREGROUND_REMOVE) }
        stopSelf()
    }

    override fun onDestroy() {
        timeoutJob?.cancel()
        stopMdnsOnly()
        _isRunning.value = false
        _discoveredHost.value = ""
        _discoveredPort.value = -1
        scope.cancel()
        super.onDestroy()
    }

    private fun createNotificationChannel() {
        val nm = getSystemService(Context.NOTIFICATION_SERVICE) as NotificationManager
        val channel = NotificationChannel(
            CHANNEL_ID,
            "无线调试配对搜索",
            NotificationManager.IMPORTANCE_LOW
        ).apply {
            description = "搜索系统无线调试配对服务时的后台状态提示"
            setShowBadge(false)
        }
        val alertChannel = NotificationChannel(
            ALERT_CHANNEL_ID,
            "无线调试配对提醒",
            NotificationManager.IMPORTANCE_HIGH
        ).apply {
            description = "发现系统无线调试配对码时置顶提醒与快捷输入框"
            enableVibration(true)
            setShowBadge(false)
        }
        nm.createNotificationChannel(channel)
        nm.createNotificationChannel(alertChannel)
    }

    private fun promoteForegroundNotification(notification: Notification) {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE) {
            runCatching {
                startForeground(NOTIFICATION_ID, notification, ServiceInfo.FOREGROUND_SERVICE_TYPE_SPECIAL_USE)
            }.onFailure {
                val nm = getSystemService(Context.NOTIFICATION_SERVICE) as NotificationManager
                nm.notify(NOTIFICATION_ID, notification)
            }
        } else {
            val nm = getSystemService(Context.NOTIFICATION_SERVICE) as NotificationManager
            nm.notify(NOTIFICATION_ID, notification)
        }
    }

    private fun stopActionPendingIntent(): PendingIntent {
        val intent = Intent(this, AdbPairingService::class.java).apply { action = ACTION_STOP }
        return PendingIntent.getService(
            this,
            201,
            intent,
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT
        )
    }

    private fun buildSearchingNotification(errorHint: String? = null): Notification {
        val content = errorHint
            ?: "请进入「开发者选项 → 无线调试 → 使用/输入配对码配对设备」"
        return NotificationCompat.Builder(this, CHANNEL_ID)
            .setSmallIcon(R.drawable.ic_bolt)
            .setColor(ContextCompat.getColor(this, R.color.accent_emerald))
            .setContentTitle("⚡ 等待无线调试配对码...")
            .setContentText(content)
            .setStyle(NotificationCompat.BigTextStyle().bigText(content))
            .setGroup("clipsync_adb_pairing")
            .setSortKey("0")
            .setOngoing(true)
            .setOnlyAlertOnce(true)
            .addAction(0, "停止搜索", stopActionPendingIntent())
            .build()
    }

    private fun buildFoundNotification(host: String, port: Int, errorHint: String? = null): Notification {
        val remoteInput = RemoteInput.Builder(KEY_PAIRING_CODE)
            .setLabel("输入 6 位配对码")
            .build()

        val replyIntent = Intent(this, AdbPairingService::class.java).apply {
            action = ACTION_REPLY_CODE
            putExtra(EXTRA_HOST, host)
            putExtra(EXTRA_PORT, port)
        }
        val replyFlags = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
            PendingIntent.FLAG_MUTABLE or PendingIntent.FLAG_UPDATE_CURRENT
        } else {
            PendingIntent.FLAG_UPDATE_CURRENT
        }
        val replyPi = PendingIntent.getService(this, 202, replyIntent, replyFlags)

        val replyAction = NotificationCompat.Action.Builder(
            0,
            "输入配对码",
            replyPi
        ).addRemoteInput(remoteInput).build()

        val text = errorHint ?: "下滑展开本条通知，点「输入配对码」填写 6 位数字即可自动激活"
        return NotificationCompat.Builder(this, ALERT_CHANNEL_ID)
            .setSmallIcon(R.drawable.ic_bolt)
            .setColor(ContextCompat.getColor(this, R.color.accent_emerald))
            .setContentTitle("⚡ 填 6 位配对码（端口 $port）")
            .setContentText(text)
            .setStyle(NotificationCompat.BigTextStyle().bigText(text))
            .setCategory(NotificationCompat.CATEGORY_MESSAGE)
            .setGroup("clipsync_adb_pairing")
            .setSortKey("0")
            .setOngoing(true)
            .setDefaults(NotificationCompat.DEFAULT_VIBRATE)
            .setPriority(NotificationCompat.PRIORITY_MAX)
            .addAction(replyAction)
            .addAction(0, "取消", stopActionPendingIntent())
            .build()
    }

    private fun buildProgressNotification(title: String, text: String): Notification {
        return NotificationCompat.Builder(this, CHANNEL_ID)
            .setSmallIcon(R.drawable.ic_bolt)
            .setColor(ContextCompat.getColor(this, R.color.accent_emerald))
            .setContentTitle("⚡ $title")
            .setContentText(text)
            .setGroup("clipsync_adb_pairing")
            .setSortKey("0")
            .setOngoing(true)
            .setProgress(0, 0, true)
            .build()
    }
}
