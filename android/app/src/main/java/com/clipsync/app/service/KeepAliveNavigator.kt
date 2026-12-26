package com.clipsync.app.service

import android.app.AppOpsManager
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.net.Uri
import android.os.Build
import android.os.PowerManager
import android.os.Process
import android.provider.Settings
import com.clipsync.app.data.AppLogger

enum class AutoStartState {
    ENABLED,
    DISABLED,
    UNKNOWN
}

/**
 * Helper for checking/requesting battery optimization exemption, real-time OEM Auto-Start detection,
 * and opening OEM Auto-Start settings (Xiaomi/HyperOS, Huawei/Honor, OPPO/ColorOS/OnePlus, vivo/OriginOS, etc.).
 */
object KeepAliveNavigator {

    private const val MIUI_OP_AUTO_START = 10008

    fun isIgnoringBatteryOptimizations(context: Context): Boolean {
        val pm = context.getSystemService(Context.POWER_SERVICE) as PowerManager
        return pm.isIgnoringBatteryOptimizations(context.packageName)
    }

    /**
     * Real-time check for OEM Auto-Start permission where supported:
     * - Xiaomi / Redmi / POCO (MIUI / HyperOS): AppOpsManager.checkOpNoThrow(10008, uid, pkg)
     * - vivo / iQOO (OriginOS / FuntouchOS): bg_start_up_apps content provider
     * - Other vendors without queryable API: returns AutoStartState.UNKNOWN
     */
    fun checkAutoStartState(context: Context): AutoStartState {
        val brand = "${Build.MANUFACTURER} ${Build.BRAND}".lowercase()

        if ("xiaomi" in brand || "redmi" in brand || "poco" in brand) {
            val miui = checkMiuiAutoStart(context)
            if (miui != AutoStartState.UNKNOWN) return miui
        }

        if ("vivo" in brand || "iqoo" in brand) {
            val vivo = checkVivoAutoStart(context)
            if (vivo != AutoStartState.UNKNOWN) return vivo
        }

        return AutoStartState.UNKNOWN
    }

    private fun checkMiuiAutoStart(context: Context): AutoStartState {
        return runCatching {
            val appOps = context.getSystemService(Context.APP_OPS_SERVICE) as AppOpsManager
            val method = AppOpsManager::class.java.getMethod(
                "checkOpNoThrow",
                Int::class.javaPrimitiveType,
                Int::class.javaPrimitiveType,
                String::class.java
            )
            val mode = method.invoke(appOps, MIUI_OP_AUTO_START, Process.myUid(), context.packageName) as Int
            AppLogger.info("KeepAlive", "MIUI OP_AUTO_START(10008) checkOpNoThrow mode=$mode")
            when (mode) {
                AppOpsManager.MODE_ALLOWED -> AutoStartState.ENABLED
                AppOpsManager.MODE_IGNORED,
                AppOpsManager.MODE_ERRORED,
                AppOpsManager.MODE_DEFAULT -> AutoStartState.DISABLED
                else -> AutoStartState.UNKNOWN
            }
        }.onFailure { err ->
            AppLogger.warn("KeepAlive", "MIUI OP_AUTO_START(10008) check failed: ${err.message}")
        }.getOrDefault(AutoStartState.UNKNOWN)
    }

    private fun checkVivoAutoStart(context: Context): AutoStartState {
        return runCatching {
            val uri = Uri.parse("content://com.vivo.permissionmanager.provider.permission/bg_start_up_apps")
            context.contentResolver.query(
                uri,
                arrayOf("currentstate"),
                "pkgname = ?",
                arrayOf(context.packageName),
                null
            )?.use { cursor ->
                if (cursor.moveToFirst()) {
                    val state = cursor.getInt(0)
                    // On vivo OriginOS/FuntouchOS: 0 = allowed, 1 = denied
                    if (state == 0) AutoStartState.ENABLED else AutoStartState.DISABLED
                } else {
                    AutoStartState.UNKNOWN
                }
            } ?: AutoStartState.UNKNOWN
        }.getOrDefault(AutoStartState.UNKNOWN)
    }

    fun requestIgnoreBatteryOptimizations(context: Context): Boolean {
        val direct = Intent(
            Settings.ACTION_REQUEST_IGNORE_BATTERY_OPTIMIZATIONS,
            Uri.parse("package:${context.packageName}")
        ).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
        if (tryStart(context, direct)) return true

        val listIntent = Intent(Settings.ACTION_IGNORE_BATTERY_OPTIMIZATION_SETTINGS)
            .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
        if (tryStart(context, listIntent)) return true

        return openAppDetailsSettings(context)
    }

    /**
     * Opens the manufacturer's Auto-Start / Background Launch management screen when available,
     * falling back to the standard Android App Info screen.
     * Returns true if a vendor-specific Auto-Start page was opened, false if fell back to App Info.
     */
    fun openAutoStartSettings(context: Context): Boolean {
        val brand = "${Build.MANUFACTURER} ${Build.BRAND}".lowercase()
        val candidates = ArrayList<Intent>()

        if ("xiaomi" in brand || "redmi" in brand || "poco" in brand) {
            candidates.add(
                Intent().setComponent(
                    ComponentName(
                        "com.miui.securitycenter",
                        "com.miui.permcenter.autostart.AutoStartManagementActivity"
                    )
                )
            )
            candidates.add(Intent("miui.intent.action.OP_AUTO_START"))
        }

        if ("huawei" in brand || "honor" in brand) {
            candidates.add(
                Intent().setComponent(
                    ComponentName(
                        "com.hihonor.systemmanager",
                        "com.hihonor.systemmanager.startupmgr.ui.StartupNormalAppListActivity"
                    )
                )
            )
            candidates.add(
                Intent().setComponent(
                    ComponentName(
                        "com.huawei.systemmanager",
                        "com.huawei.systemmanager.startupmgr.ui.StartupNormalAppListActivity"
                    )
                )
            )
            candidates.add(
                Intent().setComponent(
                    ComponentName(
                        "com.huawei.systemmanager",
                        "com.huawei.systemmanager.optimize.process.ProtectActivity"
                    )
                )
            )
        }

        if ("oppo" in brand || "realme" in brand || "oneplus" in brand) {
            candidates.add(
                Intent().setComponent(
                    ComponentName(
                        "com.oplus.safecenter",
                        "com.oplus.safecenter.permission.startup.StartupAppListActivity"
                    )
                )
            )
            candidates.add(
                Intent().setComponent(
                    ComponentName(
                        "com.coloros.safecenter",
                        "com.coloros.safecenter.permission.startup.StartupAppListActivity"
                    )
                )
            )
            candidates.add(
                Intent().setComponent(
                    ComponentName(
                        "com.oppo.safe",
                        "com.oppo.safe.permission.startup.StartupAppListActivity"
                    )
                )
            )
        }

        if ("vivo" in brand || "iqoo" in brand) {
            candidates.add(
                Intent().setComponent(
                    ComponentName(
                        "com.iqoo.secure",
                        "com.iqoo.secure.ui.phoneoptimize.AddWhiteListActivity"
                    )
                )
            )
            candidates.add(
                Intent().setComponent(
                    ComponentName(
                        "com.vivo.permissionmanager",
                        "com.vivo.permissionmanager.activity.BgStartUpManagerActivity"
                    )
                )
            )
        }

        if ("samsung" in brand) {
            candidates.add(
                Intent().setComponent(
                    ComponentName(
                        "com.samsung.android.lool",
                        "com.samsung.android.sm.battery.ui.BatteryActivity"
                    )
                )
            )
        }

        if ("meizu" in brand) {
            candidates.add(
                Intent().setComponent(
                    ComponentName(
                        "com.meizu.safe",
                        "com.meizu.safe.permission.SmartBGActivity"
                    )
                )
            )
        }

        for (intent in candidates) {
            intent.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
            if (tryStart(context, intent)) return true
        }

        openAppDetailsSettings(context)
        return false
    }

    fun openAppDetailsSettings(context: Context): Boolean {
        val intent = Intent(
            Settings.ACTION_APPLICATION_DETAILS_SETTINGS,
            Uri.parse("package:${context.packageName}")
        ).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
        return tryStart(context, intent)
    }

    private fun tryStart(context: Context, intent: Intent): Boolean =
        runCatching {
            context.startActivity(intent)
            true
        }.getOrDefault(false)
}
