package com.clipsync.app

import com.clipsync.app.clipboard.AdbCommandBuilder
import com.clipsync.app.clipboard.AdbDaemonStatus
import com.clipsync.app.clipboard.BackgroundClipboardMonitorManager
import com.clipsync.app.clipboard.BackgroundSyncMode
import com.clipsync.app.clipboard.ModeSwitchDecision
import com.clipsync.app.clipboard.MonitorBadgeLevel
import com.clipsync.app.clipboard.ShizukuStatus
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test

class BackgroundSyncModeTest {

    @Test
    fun defaultsToWirelessAdbOnAndroid11PlusAndPcAdbOnAndroid10() {
        assertFalse(BackgroundSyncMode.isWirelessAdbSupported(29))
        assertEquals(BackgroundSyncMode.PC_ADB, BackgroundSyncMode.defaultForSdk(29))

        assertTrue(BackgroundSyncMode.isWirelessAdbSupported(30))
        assertEquals(BackgroundSyncMode.WIRELESS_ADB, BackgroundSyncMode.defaultForSdk(30))
        assertEquals(BackgroundSyncMode.WIRELESS_ADB, BackgroundSyncMode.defaultForSdk(35))
    }

    @Test
    fun storageValueRoundTripAndFallback() {
        assertEquals(BackgroundSyncMode.SHIZUKU, BackgroundSyncMode.fromStorageValue("shizuku", 34))
        assertEquals(BackgroundSyncMode.WIRELESS_ADB, BackgroundSyncMode.fromStorageValue("wireless_adb", 34))
        assertEquals(BackgroundSyncMode.PC_ADB, BackgroundSyncMode.fromStorageValue("pc_adb", 34))
        assertEquals(BackgroundSyncMode.WIRELESS_ADB, BackgroundSyncMode.fromStorageValue("unknown", 34))
        assertEquals(BackgroundSyncMode.PC_ADB, BackgroundSyncMode.fromStorageValue(null, 29))
    }

    @Test
    fun pcAdbOneLinerIsCrossShellSafeWithoutVariablesOrNestedQuotes() {
        val apkPath = "/data/app/~~abc123==/com.clipsync.app-xyz==/base.apk"
        val cmd = AdbCommandBuilder.buildPcAdbOneLiner(apkPath)

        assertTrue(cmd.startsWith("adb shell \""))
        assertTrue(cmd.endsWith("\""))
        assertTrue(cmd.contains("CLASSPATH=$apkPath"))
        assertTrue(cmd.contains(AdbCommandBuilder.DAEMON_MAIN_CLASS))
        assertTrue(cmd.contains("--source=pc_adb"))
        assertFalse("Must not contain shell variables so PowerShell/CMD/bash parse identically", cmd.contains('$'))
        // Only the outer pair of double quotes is allowed
        assertEquals(2, cmd.count { it == '"' })
    }

    @Test
    fun deviceShellLaunchCommandIncludesSourceAndRejectsUnsafeApkPath() {
        val apkPath = "/data/app/com.clipsync.app/base.apk"
        val cmd = AdbCommandBuilder.buildDeviceShellLaunchCommand(apkPath, "wireless_adb")
        assertTrue(cmd.contains("CLASSPATH=$apkPath"))
        assertTrue(cmd.contains("--source=wireless_adb"))
        assertTrue(cmd.contains("nohup app_process /system/bin"))

        assertThrows(IllegalArgumentException::class.java) {
            AdbCommandBuilder.buildPcAdbOneLiner("/data/app/bad;rm -rf /base.apk")
        }
        assertThrows(IllegalArgumentException::class.java) {
            AdbCommandBuilder.buildPcAdbOneLiner("   ")
        }
    }

    @Test
    fun validatesPairingAndConnectInputs() {
        val valid = AdbCommandBuilder.validatePairingInput("192.168.1.10", "192.168.1.10:37891", "123 456")
        assertTrue(valid.isSuccess)
        assertEquals("192.168.1.10", valid.getOrThrow().host)
        assertEquals(37891, valid.getOrThrow().port)
        assertEquals("123456", valid.getOrThrow().pairingCode)

        val defaultHost = AdbCommandBuilder.validatePairingInput("", "40123", "654321")
        assertTrue(defaultHost.isSuccess)
        assertEquals("127.0.0.1", defaultHost.getOrThrow().host)

        assertTrue(AdbCommandBuilder.validatePairingInput("127.0.0.1", "0", "123456").isFailure)
        assertTrue(AdbCommandBuilder.validatePairingInput("127.0.0.1", "70000", "123456").isFailure)
        assertTrue(AdbCommandBuilder.validatePairingInput("127.0.0.1", "37891", "12345").isFailure)

        assertEquals(41235, AdbCommandBuilder.parsePort("192.168.1.2:41235"))
        assertEquals(5555, AdbCommandBuilder.parsePort("5555"))
        assertNull(AdbCommandBuilder.parsePort("abc"))
        assertTrue(AdbCommandBuilder.validateConnectPort("41235").isSuccess)
        assertTrue(AdbCommandBuilder.validateConnectPort("99999").isFailure)
    }

    @Test
    fun decideModeSwitch_previewsUnreadyModeWithoutInterruptingActiveBackend() {
        // ADB 后台监听运行中，点击未安装/未运行/未授权的 Shizuku 应仅预览，不停止当前监听
        assertEquals(
            ModeSwitchDecision.PREVIEW_ONLY,
            BackgroundClipboardMonitorManager.decideModeSwitch(
                currentPersistedMode = BackgroundSyncMode.PC_ADB,
                targetMode = BackgroundSyncMode.SHIZUKU,
                daemonActive = true,
                shizukuActive = false,
                daemonBinderAlive = true,
                shizukuRunning = false,
                shizukuGranted = false
            )
        )
        assertEquals(
            ModeSwitchDecision.PREVIEW_ONLY,
            BackgroundClipboardMonitorManager.decideModeSwitch(
                currentPersistedMode = BackgroundSyncMode.WIRELESS_ADB,
                targetMode = BackgroundSyncMode.SHIZUKU,
                daemonActive = true,
                shizukuActive = false,
                daemonBinderAlive = true,
                shizukuRunning = true,
                shizukuGranted = false
            )
        )

        // Shizuku 已运行且已授权时，允许直接切换
        assertEquals(
            ModeSwitchDecision.SWITCH_NOW,
            BackgroundClipboardMonitorManager.decideModeSwitch(
                currentPersistedMode = BackgroundSyncMode.PC_ADB,
                targetMode = BackgroundSyncMode.SHIZUKU,
                daemonActive = true,
                shizukuActive = false,
                daemonBinderAlive = true,
                shizukuRunning = true,
                shizukuGranted = true
            )
        )

        // Shizuku 正在后台运行时，点击未启动守护进程的无线调试/电脑 USB 应仅预览，不停止 Shizuku
        assertEquals(
            ModeSwitchDecision.PREVIEW_ONLY,
            BackgroundClipboardMonitorManager.decideModeSwitch(
                currentPersistedMode = BackgroundSyncMode.SHIZUKU,
                targetMode = BackgroundSyncMode.WIRELESS_ADB,
                daemonActive = false,
                shizukuActive = true,
                daemonBinderAlive = false,
                shizukuRunning = true,
                shizukuGranted = true
            )
        )
        assertEquals(
            ModeSwitchDecision.PREVIEW_ONLY,
            BackgroundClipboardMonitorManager.decideModeSwitch(
                currentPersistedMode = BackgroundSyncMode.SHIZUKU,
                targetMode = BackgroundSyncMode.PC_ADB,
                daemonActive = false,
                shizukuActive = true,
                daemonBinderAlive = false,
                shizukuRunning = true,
                shizukuGranted = true
            )
        )

        // 当前无活跃后台监听，或切回原模式/同 ADB 后端时直接切换
        assertEquals(
            ModeSwitchDecision.SWITCH_NOW,
            BackgroundClipboardMonitorManager.decideModeSwitch(
                currentPersistedMode = BackgroundSyncMode.PC_ADB,
                targetMode = BackgroundSyncMode.SHIZUKU,
                daemonActive = false,
                shizukuActive = false,
                daemonBinderAlive = false,
                shizukuRunning = false,
                shizukuGranted = false
            )
        )
        assertEquals(
            ModeSwitchDecision.SWITCH_NOW,
            BackgroundClipboardMonitorManager.decideModeSwitch(
                currentPersistedMode = BackgroundSyncMode.PC_ADB,
                targetMode = BackgroundSyncMode.WIRELESS_ADB,
                daemonActive = true,
                shizukuActive = false,
                daemonBinderAlive = true,
                shizukuRunning = false,
                shizukuGranted = false
            )
        )
    }

    @Test
    fun wirelessOutdatedDaemonSnapshotDisablesButtonWhileUpdating() {
        val idleShizuku = ShizukuStatus(
            installed = false,
            binderAlive = false,
            permissionGranted = false,
            monitorActive = false,
            message = ""
        )
        val outdatedDaemon = AdbDaemonStatus(
            wirelessAdbPaired = true,
            daemonAlive = true,
            monitorActive = true,
            daemonUid = 2000,
            daemonPid = 1234,
            daemonVersionCode = BuildConfig.VERSION_CODE - 1,
            launchSource = "wireless_adb",
            message = "running"
        )

        val idleSnap = BackgroundClipboardMonitorManager.buildSingleModeStatus(
            mode = BackgroundSyncMode.WIRELESS_ADB,
            sh = idleShizuku,
            daemon = outdatedDaemon,
            pairingSearching = false,
            pairingStatusMsg = "",
            wirelessActivating = false,
            wirelessSupported = true
        )
        assertTrue(idleSnap.active)
        assertFalse(idleSnap.connecting)
        assertTrue(idleSnap.daemonOutdated)
        assertEquals("已开启", idleSnap.badgeText)
        assertEquals("更新后台服务", idleSnap.primaryActionText)

        val updatingSnap = BackgroundClipboardMonitorManager.buildSingleModeStatus(
            mode = BackgroundSyncMode.WIRELESS_ADB,
            sh = idleShizuku,
            daemon = outdatedDaemon,
            pairingSearching = false,
            pairingStatusMsg = "",
            wirelessActivating = true,
            wirelessSupported = true
        )
        assertTrue("更新期间应保持后台监听运行状态不中断", updatingSnap.active)
        assertTrue("更新期间必须置 connecting=true 以禁用主按钮防重复点击", updatingSnap.connecting)
        assertTrue(updatingSnap.daemonOutdated)
        assertEquals("更新中", updatingSnap.badgeText)
        assertEquals(MonitorBadgeLevel.WARNING, updatingSnap.badgeLevel)
        assertEquals("更新中...", updatingSnap.primaryActionText)
    }
}
