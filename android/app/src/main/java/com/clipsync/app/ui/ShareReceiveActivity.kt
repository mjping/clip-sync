package com.clipsync.app.ui

import android.content.Intent
import android.graphics.Color
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.view.View
import android.widget.Toast
import androidx.appcompat.app.AppCompatActivity
import com.clipsync.app.ClipSyncApplication
import com.clipsync.app.clipboard.LocalCapturedClip
import com.clipsync.app.crypto.SyncCrypto
import com.clipsync.app.data.AppLogger
import com.clipsync.app.data.FileTransferStore
import com.clipsync.app.data.LocalFileSource
import com.clipsync.app.databinding.BottomSheetShareTargetPickerBinding
import com.clipsync.app.databinding.ItemShareTargetDeviceBinding
import com.clipsync.app.protocol.ProtocolConstants
import com.clipsync.app.service.SyncForegroundService
import com.clipsync.app.transport.FileTargetDevice
import com.google.android.material.bottomsheet.BottomSheetBehavior
import com.google.android.material.bottomsheet.BottomSheetDialog

class ShareReceiveActivity : AppCompatActivity() {

    private var activePickerDialog: BottomSheetDialog? = null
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

        val incoming = runCatching {
            if (intent?.action != Intent.ACTION_SEND) {
                null
            } else {
                val type = intent.type.orEmpty().lowercase()
                val streamUri: Uri? = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                    intent.getParcelableExtra(Intent.EXTRA_STREAM, Uri::class.java)
                } else {
                    @Suppress("DEPRECATION")
                    intent.getParcelableExtra<android.os.Parcelable>(Intent.EXTRA_STREAM) as? Uri
                }
                val text = intent.getStringExtra(Intent.EXTRA_TEXT)
                Triple(type, streamUri, text)
            }
        }.onFailure { err ->
            AppLogger.warn("ShareReceive", "Rejected malformed share intent: ${err.message}", err)
            Toast.makeText(this, "无效的分享内容", Toast.LENGTH_SHORT).show()
        }.getOrNull()

        if (incoming != null) {
            val (type, streamUri, text) = incoming
            if (streamUri != null && !validateIncomingShareUri(streamUri, packageName)) {
                AppLogger.warn(
                    "ShareReceive",
                    "Blocked unsafe share URI: scheme=${streamUri.scheme}, authority=${streamUri.authority}"
                )
                Toast.makeText(this, "不支持该来源的文件分享", Toast.LENGTH_SHORT).show()
                finish()
                return
            }

            if (streamUri == null && type.startsWith("text/")) {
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
     * Returns true when a multi-device target chooser bottom sheet is kept open and will finish the activity itself.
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
            "正在发给 ${singleTarget.deviceName}：${source.fileName}"
        } else {
            "正在通过 ClipSync 发送：${source.fileName}"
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

        val sheetBinding = BottomSheetShareTargetPickerBinding.inflate(layoutInflater)
        val sizeText = if (source.byteSize > 0L) "（${FileTransferStore.formatSize(source.byteSize)}）" else ""
        sheetBinding.tvShareTargetFileInfo.text = "${source.fileName}$sizeText"

        pendingSourceForPicker = source
        var dispatched = false

        val dialog = BottomSheetDialog(this)
        dialog.setContentView(sheetBinding.root)
        dialog.setOnShowListener {
            val sheet = dialog.findViewById<View>(com.google.android.material.R.id.design_bottom_sheet)
            sheet?.setBackgroundColor(Color.TRANSPARENT)
            if (sheet != null) {
                val behavior = BottomSheetBehavior.from(sheet)
                behavior.state = BottomSheetBehavior.STATE_EXPANDED
                behavior.skipCollapsed = true
            }
        }

        for (dev in ordered) {
            val itemBinding = ItemShareTargetDeviceBinding.inflate(
                layoutInflater,
                sheetBinding.layoutShareTargetsContainer,
                false
            )
            itemBinding.tvTargetDeviceName.text = dev.deviceName
            itemBinding.tvTargetLastBadge.visibility = if (dev.deviceId == lastId) View.VISIBLE else View.GONE
            itemBinding.tvTargetChannelMeta.text = dev.channelBadgeText
            itemBinding.root.setOnClickListener {
                if (dispatched) return@setOnClickListener
                dispatched = true
                pendingSourceForPicker = null
                app.configStore.saveLastFileTargetDeviceId(dev.deviceId)
                app.syncEngine.sendLocalFile(source, dev.deviceId, dev.deviceName)
                Toast.makeText(this, "正在发给 ${dev.deviceName}：${source.fileName}", Toast.LENGTH_SHORT).show()
                dialog.dismiss()
            }
            sheetBinding.layoutShareTargetsContainer.addView(itemBinding.root)
        }

        sheetBinding.btnShareTargetCancel.setOnClickListener { dialog.dismiss() }
        dialog.setOnDismissListener {
            if (!dispatched) {
                pendingSourceForPicker?.closeQuietly()
                pendingSourceForPicker = null
            }
            if (!isFinishing) finish()
        }

        activePickerDialog = dialog
        dialog.show()
    }

    override fun onDestroy() {
        activePickerDialog?.setOnDismissListener(null)
        activePickerDialog?.dismiss()
        activePickerDialog = null
        pendingSourceForPicker?.closeQuietly()
        pendingSourceForPicker = null
        super.onDestroy()
    }

    companion object {
        /**
         * 校验外部分享传入的 URI，仅接受第三方 `content://` 来源，
         * 阻止 `file://` 私有路径访问以及指向本应用自身 Provider（含 `userId@authority` 形式）的反射读取。
         */
        fun validateIncomingShareUri(uri: Uri, ownPackageName: String): Boolean =
            isSafeShareUriParts(uri.scheme, uri.authority, ownPackageName)

        internal fun isSafeShareUriParts(scheme: String?, authority: String?, ownPackageName: String): Boolean {
            if (!"content".equals(scheme?.trim(), ignoreCase = true)) return false
            val rawAuthority = authority?.trim().orEmpty()
            if (rawAuthority.isEmpty()) return false
            val hostAuthority = rawAuthority.substringAfterLast('@').trim()
            if (hostAuthority.isEmpty()) return false
            val pkg = ownPackageName.trim()
            if (pkg.isEmpty()) return false
            if (hostAuthority.equals(pkg, ignoreCase = true)) return false
            if (hostAuthority.startsWith("$pkg.", ignoreCase = true)) return false
            return true
        }
    }
}
