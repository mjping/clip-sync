package com.clipsync.app.ui

import android.app.Activity
import android.app.AlertDialog
import android.content.Intent
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.widget.Toast
import com.clipsync.app.ClipSyncApplication
import com.clipsync.app.clipboard.LocalCapturedClip
import com.clipsync.app.crypto.SyncCrypto
import com.clipsync.app.data.LocalFileSource
import com.clipsync.app.protocol.ProtocolConstants
import com.clipsync.app.service.SyncForegroundService
import com.clipsync.app.transport.FileTargetDevice

class ShareReceiveActivity : Activity() {

    private var activePickerDialog: AlertDialog? = null
    private var pendingSourceForPicker: LocalFileSource? = null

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
                    if (sendAsFile(app, streamUri)) return
                }
            } else if (streamUri != null) {
                if (sendAsFile(app, streamUri)) return
            }
        }

        finish()
    }

    /**
     * Returns true when a multi-device target chooser dialog is kept open and will finish the activity itself.
     */
    private fun sendAsFile(app: ClipSyncApplication, uri: Uri): Boolean {
        val inspected = app.fileTransferStore.inspectFileUri(uri, preopenFd = true)
        val source = inspected.getOrElse { err ->
            Toast.makeText(this, err.message ?: "无法读取所选文件", Toast.LENGTH_LONG).show()
            return false
        }

        val onlineTargets = app.syncEngine.getOnlineFileTargets()
        if (onlineTargets.size >= 2) {
            showTargetChooserDialog(app, source, onlineTargets)
            return true
        }

        val singleTarget = onlineTargets.firstOrNull()
        app.syncEngine.sendLocalFile(
            source = source,
            targetDeviceId = singleTarget?.deviceId,
            targetDeviceName = singleTarget?.deviceName
        )
        val toastText = if (singleTarget != null) {
            "开始发给 ${singleTarget.deviceName}：${source.fileName}"
        } else {
            "开始通过 ClipSync 流式发送：${source.fileName}"
        }
        Toast.makeText(this, toastText, Toast.LENGTH_SHORT).show()
        return false
    }

    private fun showTargetChooserDialog(
        app: ClipSyncApplication,
        source: LocalFileSource,
        targets: List<FileTargetDevice>
    ) {
        val lastId = app.configStore.getLastFileTargetDeviceId()
        val ordered = targets.sortedWith(
            compareByDescending<FileTargetDevice> { it.deviceId == lastId }
                .thenByDescending { it.hasLan }
                .thenBy { it.deviceName.lowercase() }
        )
        val labels = ordered.map { dev ->
            val suffix = if (dev.deviceId == lastId) "${dev.channelBadgeText} · 上次" else dev.channelBadgeText
            "${dev.deviceName}（$suffix）"
        }.toTypedArray()

        pendingSourceForPicker = source
        var dispatched = false

        activePickerDialog = AlertDialog.Builder(this, android.R.style.Theme_DeviceDefault_Light_Dialog_Alert)
            .setTitle("选择接收「${source.fileName}」的设备")
            .setItems(labels) { _, which ->
                val chosen = ordered[which]
                dispatched = true
                pendingSourceForPicker = null
                app.configStore.saveLastFileTargetDeviceId(chosen.deviceId)
                app.syncEngine.sendLocalFile(source, chosen.deviceId, chosen.deviceName)
                Toast.makeText(this, "开始发给 ${chosen.deviceName}：${source.fileName}", Toast.LENGTH_SHORT).show()
                finish()
            }
            .setNegativeButton("取消") { _, _ ->
                finish()
            }
            .setOnDismissListener {
                if (!dispatched) {
                    pendingSourceForPicker?.closeQuietly()
                    pendingSourceForPicker = null
                }
                if (!isFinishing) finish()
            }
            .show()
    }

    override fun onDestroy() {
        activePickerDialog?.setOnDismissListener(null)
        activePickerDialog?.dismiss()
        activePickerDialog = null
        pendingSourceForPicker?.closeQuietly()
        pendingSourceForPicker = null
        super.onDestroy()
    }
}
