package com.clipsync.app.service

import android.app.AlarmManager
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
import android.os.PowerManager
import android.os.SystemClock
import androidx.core.app.NotificationCompat
import androidx.core.content.ContextCompat
import com.clipsync.app.ClipSyncApplication
import com.clipsync.app.R
import com.clipsync.app.data.AppLogger
import com.clipsync.app.ui.MainActivity
import com.clipsync.app.ui.QuickSyncActivity
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.launch

class SyncForegroundService : Service() {

    companion object {
        private const val CHANNEL_ID = "clipsync_status"
        private const val NOTIFICATION_ID = 1001
        const val ACTION_START = "com.clipsync.app.ACTION_START"
        const val ACTION_RECONNECT = "com.clipsync.app.ACTION_RECONNECT"
        const val ACTION_STOP = "com.clipsync.app.ACTION_STOP"
        const val ACTION_CANCEL_FILE_TRANSFER = "com.clipsync.app.ACTION_CANCEL_FILE_TRANSFER"
        const val EXTRA_TRANSFER_ID = "transfer_id"

        fun start(context: Context) {
            val intent = Intent(context, SyncForegroundService::class.java).apply { action = ACTION_START }
            runCatching {
                ContextCompat.startForegroundService(context, intent)
            }.onFailure { err ->
                AppLogger.warn("Service", "Unable to start SyncForegroundService from background: ${err.message}")
            }
        }
    }

    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Main.immediate)
    private var startedEngine = false
    private var foregroundPromoted = false

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onCreate() {
        super.onCreate()
        createNotificationChannel()
        val notification = buildNotification("ClipSync 启动中", "正在连接同步通道...")
        val promoted = runCatching {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE) {
                startForeground(NOTIFICATION_ID, notification, ServiceInfo.FOREGROUND_SERVICE_TYPE_SPECIAL_USE)
            } else {
                startForeground(NOTIFICATION_ID, notification)
            }
        }.onFailure { err ->
            AppLogger.warn("Service", "startForeground blocked by OS background restrictions: ${err.message}")
        }.isSuccess

        if (!promoted) {
            foregroundPromoted = false
            stopSelf()
            return
        }
        foregroundPromoted = true

        val app = application as ClipSyncApplication
        if (!startedEngine) {
            startedEngine = true
            AppLogger.info("Service", "SyncForegroundService starting engine and background clipboard monitor.")
            app.syncEngine.ensureStarted()
            app.backgroundMonitor.start()
        }

        scope.launch {
            combine(app.syncEngine.status, app.backgroundMonitor.status) { net, monitor ->
                val title = "ClipSync · ${net.summaryText}"
                val activeMode = monitor.activeMode ?: monitor.mode
                val modeTag = if (monitor.active) {
                    "双向后台自动同步中（${activeMode.shortLabel}）"
                } else {
                    "电脑→手机自动同步"
                }
                Pair(title, "$modeTag · ${net.detailText}")
            }.collect { (title, content) ->
                val nm = getSystemService(Context.NOTIFICATION_SERVICE) as NotificationManager
                nm.notify(NOTIFICATION_ID, buildNotification(title, content))
            }
        }
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        if (!foregroundPromoted) {
            stopSelf()
            return START_NOT_STICKY
        }
        val app = application as ClipSyncApplication
        when (intent?.action) {
            ACTION_RECONNECT -> {
                app.syncEngine.triggerReconnectAndProbe()
                app.backgroundMonitor.refresh()
            }
            ACTION_CANCEL_FILE_TRANSFER -> {
                val transferId = intent.getStringExtra(EXTRA_TRANSFER_ID)
                if (!transferId.isNullOrBlank()) {
                    app.syncEngine.cancelFileTransfer(transferId)
                }
            }
            ACTION_STOP -> {
                cancelTaskRemovedAlarm()
                stopForeground(STOP_FOREGROUND_REMOVE)
                stopSelf()
                return START_NOT_STICKY
            }
        }
        return START_STICKY
    }

    override fun onTaskRemoved(rootIntent: Intent?) {
        val app = application as ClipSyncApplication
        val canRestartInBackground = Build.VERSION.SDK_INT < Build.VERSION_CODES.S || runCatching {
            val pm = getSystemService(Context.POWER_SERVICE) as PowerManager
            pm.isIgnoringBatteryOptimizations(packageName)
        }.getOrDefault(false)

        if (app.configStore.current.syncEnabled && canRestartInBackground) {
            AppLogger.info("Service", "App task swiped away; keeping SyncForegroundService alive and scheduling fallback restart.")
            runCatching {
                val restartIntent = Intent(applicationContext, SyncForegroundService::class.java).apply {
                    action = ACTION_START
                }
                val pi = PendingIntent.getForegroundService(
                    applicationContext,
                    1009,
                    restartIntent,
                    PendingIntent.FLAG_ONE_SHOT or PendingIntent.FLAG_IMMUTABLE
                )
                val am = getSystemService(Context.ALARM_SERVICE) as AlarmManager
                am.set(AlarmManager.ELAPSED_REALTIME, SystemClock.elapsedRealtime() + 1_200L, pi)
            }
        }
        super.onTaskRemoved(rootIntent)
    }

    private fun cancelTaskRemovedAlarm() {
        runCatching {
            val restartIntent = Intent(applicationContext, SyncForegroundService::class.java).apply {
                action = ACTION_START
            }
            val pi = PendingIntent.getForegroundService(
                applicationContext,
                1009,
                restartIntent,
                PendingIntent.FLAG_NO_CREATE or PendingIntent.FLAG_IMMUTABLE
            )
            if (pi != null) {
                val am = getSystemService(Context.ALARM_SERVICE) as AlarmManager
                am.cancel(pi)
                pi.cancel()
            }
        }
    }

    override fun onDestroy() {
        scope.cancel()
        super.onDestroy()
    }

    private fun createNotificationChannel() {
        val nm = getSystemService(Context.NOTIFICATION_SERVICE) as NotificationManager
        val channel = NotificationChannel(
            CHANNEL_ID,
            "ClipSync 同步状态",
            NotificationManager.IMPORTANCE_LOW
        ).apply {
            description = "显示局域网/中转连接与后台剪贴板监听状态"
            setShowBadge(false)
        }
        nm.createNotificationChannel(channel)
    }

    private fun buildNotification(title: String, content: String): Notification {
        val openPending = PendingIntent.getActivity(
            this,
            1,
            Intent(this, MainActivity::class.java).apply {
                flags = Intent.FLAG_ACTIVITY_SINGLE_TOP or Intent.FLAG_ACTIVITY_CLEAR_TOP
            },
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT
        )

        val quickSyncPending = PendingIntent.getActivity(
            this,
            2,
            Intent(this, QuickSyncActivity::class.java).apply {
                flags = Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_NO_ANIMATION
            },
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT
        )

        val reconnectPending = PendingIntent.getService(
            this,
            3,
            Intent(this, SyncForegroundService::class.java).apply { action = ACTION_RECONNECT },
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT
        )

        return NotificationCompat.Builder(this, CHANNEL_ID)
            .setSmallIcon(R.drawable.ic_tile_clip)
            .setContentTitle(title)
            .setContentText(content)
            .setStyle(NotificationCompat.BigTextStyle().bigText(content))
            .setGroup("clipsync_status")
            .setSortKey("9")
            .setOngoing(true)
            .setSilent(true)
            .setContentIntent(openPending)
            .addAction(0, "同步当前剪贴板", quickSyncPending)
            .addAction(0, "重连", reconnectPending)
            .build()
    }
}
