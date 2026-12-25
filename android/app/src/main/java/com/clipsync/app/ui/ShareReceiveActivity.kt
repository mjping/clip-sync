package com.clipsync.app.ui

import android.app.Activity
import android.content.Intent
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.widget.Toast
import com.clipsync.app.ClipSyncApplication
import com.clipsync.app.clipboard.LocalCapturedClip
import com.clipsync.app.crypto.SyncCrypto
import com.clipsync.app.protocol.ProtocolConstants
import com.clipsync.app.service.SyncForegroundService

class ShareReceiveActivity : Activity() {

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        SyncForegroundService.start(this)

        val app = application as ClipSyncApplication
        if (app.configStore.current.syncKey.isBlank()) {
            Toast.makeText(this, "ClipSync 尚未配对，请先扫码配置", Toast.LENGTH_SHORT).show()
            finish()
            return
        }

        if (intent?.action == Intent.ACTION_SEND) {
            val type = intent.type.orEmpty().lowercase()
            if (type.startsWith("text/")) {
                val text = intent.getStringExtra(Intent.EXTRA_TEXT)
                if (!text.isNullOrEmpty()) {
                    val bytes = text.toByteArray(Charsets.UTF_8)
                    if (bytes.size <= ProtocolConstants.MAX_TEXT_BYTES) {
                        val sha = SyncCrypto.sha256Hex(bytes)
                        app.syncEngine.publishLocalCapture(
                            LocalCapturedClip(ProtocolConstants.KIND_TEXT, ProtocolConstants.MIME_TEXT_PLAIN, bytes, sha, text)
                        )
                        Toast.makeText(this, "已通过 ClipSync 发送文本", Toast.LENGTH_SHORT).show()
                    }
                }
            } else if (type.startsWith("image/")) {
                val uri: Uri? = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                    intent.getParcelableExtra(Intent.EXTRA_STREAM, Uri::class.java)
                } else {
                    @Suppress("DEPRECATION")
                    intent.getParcelableExtra(Intent.EXTRA_STREAM)
                }
                val captured = uri?.let { app.clipboardController.readImageUri(it) }
                if (captured != null) {
                    app.syncEngine.publishLocalCapture(captured)
                    Toast.makeText(this, "已通过 ClipSync 发送图片", Toast.LENGTH_SHORT).show()
                } else {
                    Toast.makeText(this, "图片读取失败或超过 10MB 限制", Toast.LENGTH_SHORT).show()
                }
            }
        }

        finish()
    }
}
