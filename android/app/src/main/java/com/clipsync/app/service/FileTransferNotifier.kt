package com.clipsync.app.service

import android.Manifest
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.net.Uri
import android.os.Build
import androidx.core.app.NotificationCompat
import androidx.core.content.ContextCompat
import com.clipsync.app.R
import com.clipsync.app.data.FileTransferStore
import com.clipsync.app.ui.MainActivity

class FileTransferNotifier(private val context: Context) {

    companion object {
        private const val CHANNEL_PROGRESS = "clipsync_file_progress"
        private const val CHANNEL_ALERT = "clipsync_file_alert"
    }

    private val nm: NotificationManager
        get() = context.getSystemService(Context.NOTIFICATION_SERVICE) as NotificationManager

    init {
        ensureChannels()
    }

    fun showReceivingProgress(
        transferId: String,
        fileName: String,
        senderName: String,
        transferredBytes: Long,
        totalBytes: Long,
        speedBytesPerSec: Double
    ) {
        if (!canPostNotifications()) return
        ensureChannels()

        val pct = if (totalBytes > 0L) ((transferredBytes * 100.0) / totalBytes).toInt().coerceIn(0, 100) else 0
        val sizePart = "${FileTransferStore.formatSize(transferredBytes)} / ${FileTransferStore.formatSize(totalBytes)}"
        val speedPart = if (speedBytesPerSec > 0.0) " · ${FileTransferStore.formatSize(speedBytesPerSec.toLong())}/s" else ""
        val content = "来自 $senderName · $sizePart$speedPart ($pct%)"

        val openFilesIntent = createOpenFilesTabIntent(transferId.hashCode())
        val cancelIntent = PendingIntent.getService(
            context,
            progressNotifId(transferId),
            Intent(context, SyncForegroundService::class.java).apply {
                action = SyncForegroundService.ACTION_CANCEL_FILE_TRANSFER
                putExtra(SyncForegroundService.EXTRA_TRANSFER_ID, transferId)
            },
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT
        )

        val notif = NotificationCompat.Builder(context, CHANNEL_PROGRESS)
            .setSmallIcon(R.drawable.ic_tile_clip)
            .setContentTitle("正在接收文件 · $fileName")
            .setContentText(content)
            .setProgress(100, pct, false)
            .setOngoing(true)
            .setOnlyAlertOnce(true)
            .setSilent(true)
            .setContentIntent(openFilesIntent)
            .addAction(0, "取消", cancelIntent)
            .build()

        runCatching { nm.notify(progressNotifId(transferId), notif) }
    }

    fun showFileReceived(
        transferId: String,
        fileName: String,
        senderName: String,
        totalBytes: Long,
        mime: String,
        localUri: String
    ) {
        runCatching { nm.cancel(progressNotifId(transferId)) }
        if (!canPostNotifications()) return
        ensureChannels()

        val sizeLabel = FileTransferStore.formatSize(totalBytes)
        val content = "来自 $senderName ($sizeLabel) · 已存至 Download/ClipSync，点击打开"
        val alertId = alertNotifId(transferId)

        val openFilePending = if (localUri.isNotBlank()) {
            val viewIntent = Intent(Intent.ACTION_VIEW).apply {
                setDataAndType(Uri.parse(localUri), mime.ifBlank { "*/*" })
                addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_GRANT_READ_URI_PERMISSION)
            }
            PendingIntent.getActivity(
                context,
                alertId,
                Intent.createChooser(viewIntent, "打开 $fileName").addFlags(Intent.FLAG_ACTIVITY_NEW_TASK),
                PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT
            )
        } else {
            createOpenFilesTabIntent(alertId)
        }

        val openFilesTabPending = createOpenFilesTabIntent(alertId + 1)

        val notif = NotificationCompat.Builder(context, CHANNEL_ALERT)
            .setSmallIcon(R.drawable.ic_tile_clip)
            .setContentTitle("收到文件 · $fileName")
            .setContentText(content)
            .setStyle(NotificationCompat.BigTextStyle().bigText(content))
            .setPriority(NotificationCompat.PRIORITY_HIGH)
            .setDefaults(NotificationCompat.DEFAULT_ALL)
            .setAutoCancel(true)
            .setContentIntent(openFilePending)
            .addAction(0, "查看传输列表", openFilesTabPending)
            .build()

        runCatching { nm.notify(alertId, notif) }
    }

    fun showTransferEnded(
        transferId: String,
        fileName: String,
        isError: Boolean,
        reason: String
    ) {
        runCatching { nm.cancel(progressNotifId(transferId)) }
        if (!canPostNotifications()) return
        ensureChannels()

        val alertId = alertNotifId(transferId)
        val title = if (isError) "文件接收失败 · $fileName" else "文件传输已取消 · $fileName"
        val notif = NotificationCompat.Builder(context, CHANNEL_ALERT)
            .setSmallIcon(R.drawable.ic_tile_clip)
            .setContentTitle(title)
            .setContentText(reason)
            .setPriority(NotificationCompat.PRIORITY_DEFAULT)
            .setAutoCancel(true)
            .setContentIntent(createOpenFilesTabIntent(alertId))
            .build()

        runCatching { nm.notify(alertId, notif) }
    }

    fun cancelProgress(transferId: String) {
        runCatching { nm.cancel(progressNotifId(transferId)) }
    }

    private fun createOpenFilesTabIntent(requestCode: Int): PendingIntent {
        val intent = Intent(context, MainActivity::class.java).apply {
            flags = Intent.FLAG_ACTIVITY_SINGLE_TOP or Intent.FLAG_ACTIVITY_CLEAR_TOP or Intent.FLAG_ACTIVITY_NEW_TASK
            putExtra(MainActivity.EXTRA_OPEN_TAB, MainActivity.TAB_FILES)
        }
        return PendingIntent.getActivity(
            context,
            requestCode,
            intent,
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT
        )
    }

    private fun ensureChannels() {
        val progressCh = NotificationChannel(
            CHANNEL_PROGRESS,
            "文件传输进度",
            NotificationManager.IMPORTANCE_LOW
        ).apply {
            description = "显示正在接收的大文件实时进度"
            setShowBadge(false)
        }
        val alertCh = NotificationChannel(
            CHANNEL_ALERT,
            "文件接收通知",
            NotificationManager.IMPORTANCE_HIGH
        ).apply {
            description = "电脑发送文件到达或传输异常时弹出横幅提醒"
            enableVibration(true)
            setShowBadge(true)
        }
        nm.createNotificationChannel(progressCh)
        nm.createNotificationChannel(alertCh)
    }

    private fun canPostNotifications(): Boolean {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            return ContextCompat.checkSelfPermission(context, Manifest.permission.POST_NOTIFICATIONS) ==
                PackageManager.PERMISSION_GRANTED
        }
        return true
    }

    private fun progressNotifId(transferId: String): Int =
        20_000 + ((transferId.hashCode() and 0x7FFFFFFF) % 10_000)

    private fun alertNotifId(transferId: String): Int =
        30_000 + ((transferId.hashCode() and 0x7FFFFFFF) % 10_000)
}
