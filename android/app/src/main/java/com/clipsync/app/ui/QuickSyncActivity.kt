package com.clipsync.app.ui

import android.app.Activity
import android.os.Bundle
import android.widget.Toast
import com.clipsync.app.ClipSyncApplication
import com.clipsync.app.service.SyncForegroundService
import java.util.concurrent.atomic.AtomicBoolean

/**
 * Invisible zero-chrome activity launched from Quick Settings Tile or Notification action.
 * Gains temporary window focus so Android 10+ legally permits ClipboardManager.getPrimaryClip(),
 * pushes the clip to paired Windows peers, then finishes immediately.
 */
class QuickSyncActivity : Activity() {
    private val handled = AtomicBoolean(false)

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        SyncForegroundService.start(this)
    }

    override fun onWindowFocusChanged(hasFocus: Boolean) {
        super.onWindowFocusChanged(hasFocus)
        if (!hasFocus || !handled.compareAndSet(false, true)) return

        val app = application as ClipSyncApplication
        if (app.configStore.current.syncKey.isBlank()) {
            Toast.makeText(this, "ClipSync 尚未配对，请先扫码配置", Toast.LENGTH_SHORT).show()
            finish()
            return
        }

        val captured = app.clipboardController.readForegroundClipboard()
        if (captured != null) {
            app.syncEngine.publishLocalCapture(captured)
            Toast.makeText(this, "已发送剪贴板到电脑", Toast.LENGTH_SHORT).show()
        } else {
            Toast.makeText(this, "当前剪贴板无新内容或超过 10MB", Toast.LENGTH_SHORT).show()
        }

        finish()
        overridePendingTransition(0, 0)
    }
}
