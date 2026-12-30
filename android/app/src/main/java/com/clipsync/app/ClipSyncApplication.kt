package com.clipsync.app

import android.app.Application
import android.os.Build
import com.clipsync.app.clipboard.AndroidClipboardController
import com.clipsync.app.clipboard.BackgroundClipboardMonitorManager
import com.clipsync.app.clipboard.LocalCapturedClip
import com.clipsync.app.crypto.ClipboardPayload
import com.clipsync.app.crypto.SyncCrypto
import com.clipsync.app.data.AppConfigStore
import com.clipsync.app.data.AppLogger
import com.clipsync.app.data.FileTransferStore
import com.clipsync.app.data.HistoryStore
import com.clipsync.app.protocol.LoopGuard
import com.clipsync.app.protocol.ProtocolConstants
import com.clipsync.app.transport.HybridSyncEngine
import org.lsposed.hiddenapibypass.HiddenApiBypass

class ClipSyncApplication : Application() {
    lateinit var configStore: AppConfigStore
        private set
    lateinit var historyStore: HistoryStore
        private set
    lateinit var fileTransferStore: FileTransferStore
        private set
    lateinit var loopGuard: LoopGuard
        private set
    lateinit var clipboardController: AndroidClipboardController
        private set
    lateinit var syncEngine: HybridSyncEngine
        private set
    lateinit var backgroundMonitor: BackgroundClipboardMonitorManager
        private set

    private val coreInitLock = Any()

    @Volatile
    private var coreInitialized: Boolean = false

    override fun onCreate() {
        super.onCreate()
        ensureCoreInitialized()
    }

    /**
     * 幂等、线程安全地完成核心单例初始化。
     * Android 进程冷启动时 ContentProvider 可能早于 Application.onCreate() 收到 Binder 调用，
     * 通过该方法可防止 PrivilegedBridgeProvider 竞态访问未初始化的 lateinit 属性。
     */
    fun ensureCoreInitialized() {
        if (coreInitialized) return
        synchronized(coreInitLock) {
            if (coreInitialized) return
            AppLogger.init(this)
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) {
                runCatching { HiddenApiBypass.addHiddenApiExemptions("") }
            }

            configStore = AppConfigStore(this)
            historyStore = HistoryStore(this, configStore.current.historyRetentionHours)
            fileTransferStore = FileTransferStore(this)
            loopGuard = LoopGuard(windowMs = 1_500L)
            clipboardController = AndroidClipboardController(this, loopGuard, historyStore)
            syncEngine = HybridSyncEngine(this, configStore, historyStore, fileTransferStore, clipboardController)

            backgroundMonitor = BackgroundClipboardMonitorManager(
                context = this,
                configStore = configStore,
                onTextCaptured = { text, html, originEventId ->
                    val plainBytes = text.toByteArray(Charsets.UTF_8)
                    if (plainBytes.size > ProtocolConstants.MAX_TEXT_BYTES) return@BackgroundClipboardMonitorManager
                    val encoded = ClipboardPayload.encodeTextContent(text, html, null)
                    val sha = SyncCrypto.sha256Hex(encoded.data)
                    if (originEventId.isNotBlank() || loopGuard.shouldSuppress(originEventId, sha)) {
                        return@BackgroundClipboardMonitorManager
                    }
                    syncEngine.publishLocalCapture(
                        LocalCapturedClip(
                            kind = ProtocolConstants.KIND_TEXT,
                            mime = encoded.mime,
                            data = encoded.data,
                            sha256Hex = sha,
                            text = text,
                            html = encoded.html,
                            rtf = encoded.rtf
                        )
                    )
                },
                onImageCaptured = { mime, bytes, originEventId ->
                    if (bytes.isEmpty() || bytes.size > ProtocolConstants.MAX_IMAGE_BYTES) {
                        return@BackgroundClipboardMonitorManager
                    }
                    val sha = SyncCrypto.sha256Hex(bytes)
                    if (originEventId.isNotBlank() || loopGuard.shouldSuppress(originEventId, sha)) {
                        return@BackgroundClipboardMonitorManager
                    }
                    syncEngine.publishLocalCapture(
                        LocalCapturedClip(ProtocolConstants.KIND_IMAGE, mime, bytes, sha, null)
                    )
                }
            )
            coreInitialized = true
        }
    }
}
