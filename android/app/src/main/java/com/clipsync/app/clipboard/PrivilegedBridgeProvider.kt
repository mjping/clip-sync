package com.clipsync.app.clipboard

import android.content.ContentProvider
import android.content.ContentValues
import android.database.Cursor
import android.net.Uri
import android.os.Binder
import android.os.Bundle
import android.os.Process
import com.clipsync.app.ClipSyncApplication
import com.clipsync.app.data.AppLogger
import com.clipsync.app.service.SyncForegroundService

/**
 * Secure Binder handoff endpoint for ClipSync's standalone privileged clipboard daemon.
 * Strictly enforces Binder.getCallingUid() == SHELL_UID (2000) or ROOT_UID (0) so no ordinary
 * third-party app can attach or inject clipboard events.
 */
class PrivilegedBridgeProvider : ContentProvider() {

    override fun onCreate(): Boolean = true

    override fun call(method: String, arg: String?, extras: Bundle?): Bundle? {
        val callingUid = Binder.getCallingUid()
        if (callingUid != Process.SHELL_UID && callingUid != Process.ROOT_UID) {
            AppLogger.warn("PrivProvider", "Rejected unauthorized provider call from UID $callingUid")
            throw SecurityException("Only ADB shell (UID 2000) or root (UID 0) may attach ClipSync daemon")
        }

        if (method != PrivilegedClipboardDaemon.METHOD_REGISTER_DAEMON) {
            return null
        }

        val bundle = extras ?: return null
        val monitorBinder = bundle.getBinder(PrivilegedClipboardDaemon.EXTRA_MONITOR_BINDER) ?: return null
        val daemonUid = bundle.getInt(PrivilegedClipboardDaemon.EXTRA_DAEMON_UID, callingUid)
        val daemonPid = bundle.getInt(PrivilegedClipboardDaemon.EXTRA_DAEMON_PID, -1)
        val reattachPort = bundle.getInt(PrivilegedClipboardDaemon.EXTRA_REATTACH_PORT, 0)
        val launchSource = bundle.getString(PrivilegedClipboardDaemon.EXTRA_LAUNCH_SOURCE) ?: "pc_adb"
        val appVersionCode = bundle.getInt(PrivilegedClipboardDaemon.EXTRA_APP_VERSION_CODE, 0)

        val app = context?.applicationContext as? ClipSyncApplication ?: return null
        app.ensureCoreInitialized()
        val reattachToken = app.backgroundMonitor.onPrivilegedDaemonAttached(
            monitorBinder = monitorBinder,
            daemonUid = daemonUid,
            daemonPid = daemonPid,
            reattachPort = reattachPort,
            launchSource = launchSource,
            appVersionCode = appVersionCode
        )

        // Best-effort wake up foreground service when user activated via PC ADB while app wasn't open
        val cfg = app.configStore.current
        if (cfg.syncEnabled && cfg.syncKey.isNotBlank()) {
            runCatching { SyncForegroundService.start(app) }
        }

        return Bundle().apply {
            putString(PrivilegedClipboardDaemon.EXTRA_REATTACH_TOKEN, reattachToken)
        }
    }

    override fun query(
        uri: Uri,
        projection: Array<out String>?,
        selection: String?,
        selectionArgs: Array<out String>?,
        sortOrder: String?
    ): Cursor? = null

    override fun getType(uri: Uri): String? = null

    override fun insert(uri: Uri, values: ContentValues?): Uri? = null

    override fun delete(uri: Uri, selection: String?, selectionArgs: Array<out String>?): Int = 0

    override fun update(uri: Uri, values: ContentValues?, selection: String?, selectionArgs: Array<out String>?): Int = 0
}
