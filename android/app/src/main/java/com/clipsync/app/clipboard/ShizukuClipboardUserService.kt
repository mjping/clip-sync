package com.clipsync.app.clipboard

import android.content.Context
import android.os.IBinder
import android.util.Log
import com.clipsync.app.IClipboardEventCallback
import com.clipsync.app.IClipboardMonitorService
import java.util.concurrent.atomic.AtomicBoolean
import kotlin.system.exitProcess

/**
 * Runs inside Shizuku's privileged process (UID 2000 / com.android.shell or root UID 0).
 * Delegates all IClipboard hidden API reflection and URI capture to PrivilegedClipboardCore.
 */
class ShizukuClipboardUserService(context: Context) : IClipboardMonitorService.Stub() {

    private val tag = "ClipSyncUserSvc"
    private val destroying = AtomicBoolean(false)
    private val callbackGate = Any()

    @Volatile
    private var callback: IClipboardEventCallback? = null

    @Volatile
    private var linkedCallbackBinder: IBinder? = null

    private val core = PrivilegedClipboardCore(
        context = context,
        tag = tag,
        modeDisplayName = "Shizuku",
        callbackProvider = { callback }
    )

    private val clientDeathRecipient = IBinder.DeathRecipient {
        Log.i(tag, "Host app process died; terminating Shizuku clipboard user service.")
        terminateProcess()
    }

    override fun startMonitoring(callback: IClipboardEventCallback?) {
        updateCallbackLink(callback)
        if (callback == null) return
        core.startMonitoring()
    }

    override fun stopMonitoring() {
        core.stopMonitoring()
    }

    override fun pullCurrentNow() {
        core.pullCurrentNow()
    }

    override fun destroy() {
        terminateProcess()
    }

    private fun updateCallbackLink(newCallback: IClipboardEventCallback?) {
        var alreadyDead = false
        synchronized(callbackGate) {
            linkedCallbackBinder?.let { old ->
                runCatching { old.unlinkToDeath(clientDeathRecipient, 0) }
            }
            linkedCallbackBinder = null
            callback = newCallback
            val newBinder = newCallback?.asBinder()
            if (newBinder != null) {
                try {
                    newBinder.linkToDeath(clientDeathRecipient, 0)
                    linkedCallbackBinder = newBinder
                } catch (_: Throwable) {
                    alreadyDead = true
                }
            }
        }
        if (alreadyDead) {
            terminateProcess()
        }
    }

    private fun terminateProcess() {
        if (!destroying.compareAndSet(false, true)) return
        synchronized(callbackGate) {
            linkedCallbackBinder?.let { old ->
                runCatching { old.unlinkToDeath(clientDeathRecipient, 0) }
            }
            linkedCallbackBinder = null
            callback = null
        }
        Thread {
            core.shutdownNow()
            exitProcess(0)
        }.apply {
            isDaemon = true
            start()
        }
    }
}
