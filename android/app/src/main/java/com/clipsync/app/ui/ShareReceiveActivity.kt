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
            val streamUri: Uri? = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                intent.getParcelableExtra(Intent.EXTRA_STREAM, Uri::class.java)
            } else {
                @Suppress("DEPRECATION")
                intent.getParcelableExtra(Intent.EXTRA_STREAM)
            }

            if (streamUri == null && type.startsWith("text/")) {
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
            } else if (streamUri != null && type.startsWith("image/")) {
                val captured = app.clipboardController.readImageUri(streamUri)
                if (captured != null) {
                    app.syncEngine.publishLocalCapture(captured)
                    Toast.makeText(this, "已通过 ClipSync 发送图片到剪贴板", Toast.LENGTH_SHORT).show()
                } else {
                    sendAsFile(app, streamUri)
                }
            } else if (streamUri != null) {
                sendAsFile(app, streamUri)
            }
        }

        finish()
    }

    private fun sendAsFile(app: ClipSyncApplication, uri: Uri) {
        app.fileTransferStore.inspectFileUri(uri, preopenFd = true).onSuccess { source ->
            app.syncEngine.sendLocalFile(source)
            Toast.makeText(this, "开始通过 ClipSync 流式发送：${source.fileName}", Toast.LENGTH_SHORT).show()
        }.onFailure { err ->
            Toast.makeText(this, err.message ?: "无法读取所选文件", Toast.LENGTH_LONG).show()
        }
    }
}
