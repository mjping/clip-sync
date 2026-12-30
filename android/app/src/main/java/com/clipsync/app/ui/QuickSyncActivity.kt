package com.clipsync.app.ui

import android.app.Activity
import android.os.Bundle
import android.widget.Toast
import com.clipsync.app.ClipSyncApplication
import com.clipsync.app.service.SyncForegroundService
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import java.util.concurrent.atomic.AtomicBoolean

/**
 * Invisible zero-chrome activity launched from Quick Settings Tile or Notification action.
 * Gains temporary window focus so Android 10+ legally permits ClipboardManager.getPrimaryClip(),
 * pushes the clip to paired Windows peers, then finishes immediately.
 */
class QuickSyncActivity : Activity() {
    private val handled = AtomicBoolean(false)
    private val activityScope = CoroutineScope(SupervisorJob() + Dispatchers.Main.immediate)

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        (application as ClipSyncApplication).syncEngine.ensureStarted()
        SyncForegroundService.start(this)
    }

    override fun onDestroy() {
        activityScope.cancel()
        super.onDestroy()
    }

    override fun onWindowFocusChanged(hasFocus: Boolean) {
        super.onWindowFocusChanged(hasFocus)
        if (!hasFocus || !handled.compareAndSet(false, true)) return

        val app = application as ClipSyncApplication
        app.syncEngine.ensureStarted()
        if (app.configStore.current.syncKey.isBlank()) {
            Toast.makeText(this, "ClipSync 尚未配对，请先扫码配置", Toast.LENGTH_SHORT).show()
            finish()
            return
        }
        if (!app.configStore.current.syncEnabled) {
            Toast.makeText(this, "剪贴板同步已暂停（仅传文件模式），请先开启剪贴板同步", Toast.LENGTH_SHORT).show()
            finish()
            return
        }

        val snapshot = app.clipboardController.captureForegroundSnapshot()
        if (snapshot == null) {
            Toast.makeText(this, "当前剪贴板无新内容或超过 10MB", Toast.LENGTH_SHORT).show()
            finish()
            overridePendingTransition(0, 0)
            return
        }

        activityScope.launch {
            val captured = withContext(Dispatchers.IO) {
                app.clipboardController.resolveForegroundSnapshot(snapshot)
            }
            if (isFinishing || isDestroyed) return@launch
            if (captured != null) {
                val sent = app.syncEngine.publishLocalCapture(captured)
                Toast.makeText(
                    this@QuickSyncActivity,
                    if (sent) "已发送剪贴板到电脑" else "当前正在切换房间或同步未就绪，请稍后重试",
                    Toast.LENGTH_SHORT
                ).show()
            } else {
                Toast.makeText(this@QuickSyncActivity, "当前剪贴板无新内容或超过 10MB", Toast.LENGTH_SHORT).show()
            }
            finish()
            overridePendingTransition(0, 0)
        }
    }
}
