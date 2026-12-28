package com.clipsync.app.clipboard

import android.content.Context
import android.content.pm.PackageManager
import android.os.IBinder
import com.clipsync.app.data.AppConfigStore
import com.clipsync.app.data.AppLogger
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.launch
import kotlinx.coroutines.withTimeoutOrNull
import rikka.shizuku.Shizuku
import java.util.concurrent.atomic.AtomicBoolean

enum class MonitorBadgeLevel {
    ACTIVE,
    WARNING,
    NEUTRAL
}

data class BackgroundMonitorStatus(
    val mode: BackgroundSyncMode,
    val active: Boolean,
    val connecting: Boolean,
    val badgeText: String,
    val badgeLevel: MonitorBadgeLevel,
    val detailText: String,
    val primaryActionText: String?,
    val shizukuInstalled: Boolean,
    val shizukuRunning: Boolean,
    val shizukuGranted: Boolean,
    val wirelessAdbSupported: Boolean,
    val wirelessAdbPaired: Boolean,
    val daemonAlive: Boolean,
    val pairingSearching: Boolean,
    val activeUid: Int = -1
)

/**
 * Single orchestrator for all Android background clipboard sync backends:
 * - WIRELESS_ADB (default recommended on Android 11+, zero Shizuku dependency)
 * - PC_ADB (compatible with Android 10-15, shares standalone PrivilegedClipboardDaemon)
 * - SHIZUKU (preserved for users with Shizuku installed; auto-migrated for active legacy users)
 */
class BackgroundClipboardMonitorManager(
    private val context: Context,
    private val configStore: AppConfigStore,
    onTextCaptured: (text: String, html: String?, originEventId: String) -> Unit,
    onImageCaptured: (mime: String, bytes: ByteArray, originEventId: String) -> Unit
) {
    private val tag = "BgMonitorMgr"
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private val started = AtomicBoolean(false)
    private val activatingWireless = MutableStateFlow(false)

    val shizukuBridge = ShizukuClipboardBridge(
        context = context,
        onTextCaptured = onTextCaptured,
        onImageCaptured = onImageCaptured
    )

    val adbDaemonBridge = AdbDaemonClipboardBridge(
        context = context,
        onTextCaptured = onTextCaptured,
        onImageCaptured = onImageCaptured
    )

    private val adbConnectionManager by lazy { ClipSyncAdbConnectionManager(context) }

    private val passiveShizukuProbe = MutableStateFlow(shizukuBridge.probePassiveStatus())

    private val passiveBinderReceivedListener = Shizuku.OnBinderReceivedListener {
        refreshPassiveShizukuAndAutoMigrateIfNeeded()
    }
    private val passiveBinderDeadListener = Shizuku.OnBinderDeadListener {
        passiveShizukuProbe.value = shizukuBridge.probePassiveStatus()
    }

    private val _status = MutableStateFlow(
        buildSnapshot(
            mode = configStore.current.backgroundSyncMode,
            sh = passiveShizukuProbe.value,
            daemon = adbDaemonBridge.status.value,
            pairingSearching = AdbPairingService.isRunning.value,
            pairingStatusMsg = AdbPairingService.statusMessage.value,
            wirelessActivating = false
        )
    )
    val status: StateFlow<BackgroundMonitorStatus> = _status.asStateFlow()

    init {
        scope.launch {
            combine(
                configStore.config,
                shizukuBridge.status,
                passiveShizukuProbe,
                adbDaemonBridge.status,
                combine(
                    AdbPairingService.isRunning,
                    AdbPairingService.statusMessage,
                    activatingWireless
                ) { searching, pairMsg, activating -> Triple(searching, pairMsg, activating) }
            ) { cfg, activeSh, passiveSh, daemon, triple ->
                val effectiveSh = if (cfg.backgroundSyncMode == BackgroundSyncMode.SHIZUKU) {
                    activeSh
                } else {
                    passiveSh
                }
                buildSnapshot(
                    mode = cfg.backgroundSyncMode,
                    sh = effectiveSh,
                    daemon = daemon,
                    pairingSearching = triple.first,
                    pairingStatusMsg = triple.second,
                    wirelessActivating = triple.third
                )
            }.collect { snap ->
                _status.value = snap
            }
        }
    }

    fun start() {
        if (!started.compareAndSet(false, true)) {
            refresh()
            return
        }
        AppLogger.info(tag, "Starting BackgroundClipboardMonitorManager (mode=${configStore.current.backgroundSyncMode})")
        runCatching { Shizuku.addBinderReceivedListenerSticky(passiveBinderReceivedListener) }
        runCatching { Shizuku.addBinderDeadListener(passiveBinderDeadListener) }
        refreshPassiveShizukuAndAutoMigrateIfNeeded()
        applyActiveBackend(configStore.current.backgroundSyncMode)
    }

    fun refresh() {
        refreshPassiveShizukuAndAutoMigrateIfNeeded()
        when (configStore.current.backgroundSyncMode) {
            BackgroundSyncMode.SHIZUKU -> {
                shizukuBridge.refreshAndBind()
            }
            BackgroundSyncMode.WIRELESS_ADB,
            BackgroundSyncMode.PC_ADB -> {
                if (!adbDaemonBridge.isDaemonBinderAlive()) {
                    scope.launch { adbDaemonBridge.trySilentReattach() }
                } else {
                    adbDaemonBridge.setMonitoringEnabled(true)
                }
            }
        }
    }

    fun selectMode(targetMode: BackgroundSyncMode) {
        val currentMode = configStore.current.backgroundSyncMode
        configStore.saveBackgroundSyncMode(targetMode)
        if (targetMode != BackgroundSyncMode.WIRELESS_ADB) {
            AdbPairingService.stop(context)
        }
        if (currentMode != targetMode) {
            AppLogger.info(tag, "Switching background sync mode: $currentMode -> $targetMode")
        }
        applyActiveBackend(targetMode)
    }

    fun requestShizukuPermission() {
        if (configStore.current.backgroundSyncMode != BackgroundSyncMode.SHIZUKU) {
            selectMode(BackgroundSyncMode.SHIZUKU)
        }
        shizukuBridge.requestPermissionIfNeeded()
    }

    fun onPrivilegedDaemonAttached(
        monitorBinder: IBinder,
        daemonUid: Int,
        daemonPid: Int,
        reattachPort: Int,
        launchSource: String,
        appVersionCode: Int
    ): String {
        val currentMode = configStore.current.backgroundSyncMode
        val shizukuCurrentlyActive = currentMode == BackgroundSyncMode.SHIZUKU && shizukuBridge.status.value.monitorActive

        // Sync active mode with the actual launch source whenever Shizuku is not actively monitoring
        val shouldMonitorNow = if (shizukuCurrentlyActive) {
            false
        } else {
            val inferred = if (launchSource == "wireless_adb") {
                BackgroundSyncMode.WIRELESS_ADB
            } else {
                BackgroundSyncMode.PC_ADB
            }
            if (currentMode != inferred) {
                AppLogger.info(tag, "Daemon attached (source=$launchSource); aligning mode $currentMode -> $inferred")
                if (currentMode == BackgroundSyncMode.SHIZUKU) {
                    shizukuBridge.stop()
                }
                configStore.saveBackgroundSyncMode(inferred)
            }
            true
        }

        if (launchSource == "wireless_adb") {
            adbDaemonBridge.setWirelessAdbPaired(true)
        }

        return adbDaemonBridge.onDaemonAttached(
            monitorBinder = monitorBinder,
            daemonUid = daemonUid,
            daemonPid = daemonPid,
            reattachPort = reattachPort,
            launchSource = launchSource,
            appVersionCode = appVersionCode,
            startMonitoringNow = shouldMonitorNow
        )
    }

    suspend fun activateWirelessAdb(
        explicitHost: String? = null,
        explicitPort: Int? = null
    ): Result<Unit> {
        if (!BackgroundSyncMode.isWirelessAdbSupported()) {
            return Result.failure(IllegalStateException("Android 10 不支持内置无线调试，请切换为电脑 ADB 或 Shizuku"))
        }

        if (configStore.current.backgroundSyncMode != BackgroundSyncMode.WIRELESS_ADB) {
            selectMode(BackgroundSyncMode.WIRELESS_ADB)
        }

        activatingWireless.value = true
        try {
            // Fast path: daemon still alive from before an app restart
            if (adbDaemonBridge.trySilentReattach(timeoutMs = 1_500L)) {
                return Result.success(Unit)
            }

            val waiter = adbDaemonBridge.beginAwaitAttach()
            val launchRes = adbConnectionManager.connectAndLaunchDaemon(
                explicitHost = explicitHost,
                explicitPort = explicitPort
            )
            if (launchRes.isFailure) {
                val err = launchRes.exceptionOrNull()
                if (err is WirelessAdbPairingRequiredException) {
                    adbDaemonBridge.setWirelessAdbPaired(false)
                }
                return Result.failure(err ?: IllegalStateException("无线调试连接失败"))
            }

            adbDaemonBridge.setWirelessAdbPaired(true)
            val attached = withTimeoutOrNull(4_000L) { waiter.await() } == true
            if (attached || adbDaemonBridge.isDaemonBinderAlive()) {
                return Result.success(Unit)
            }

            // One extra doorbell recheck in case Binder arrived just after command finished
            if (adbDaemonBridge.trySilentReattach(timeoutMs = 1_500L)) {
                return Result.success(Unit)
            }

            return Result.failure(
                IllegalStateException("已执行启动命令但未收到后台服务回报，请确认「允许后台运行」后重试")
            )
        } finally {
            activatingWireless.value = false
        }
    }

    suspend fun pairAndActivateWirelessAdb(
        host: String,
        port: Int,
        pairingCode: String
    ): Result<Unit> {
        if (!BackgroundSyncMode.isWirelessAdbSupported()) {
            return Result.failure(IllegalStateException("Android 10 不支持内置无线调试"))
        }

        if (configStore.current.backgroundSyncMode != BackgroundSyncMode.WIRELESS_ADB) {
            selectMode(BackgroundSyncMode.WIRELESS_ADB)
        }

        activatingWireless.value = true
        try {
            val pairRes = adbConnectionManager.pairDevice(host, port, pairingCode)
            if (pairRes.isFailure) {
                return Result.failure(pairRes.exceptionOrNull() ?: IllegalStateException("无线调试配对失败"))
            }
            adbDaemonBridge.setWirelessAdbPaired(true)
            // Brief settle window so system adbd finishes transitioning after pairing
            delay(450L)
        } finally {
            activatingWireless.value = false
        }

        return activateWirelessAdb()
    }

    fun getPcAdbCommand(): String =
        AdbCommandBuilder.buildPcAdbOneLiner(context.applicationInfo.sourceDir)

    fun resetWirelessAdbPairedFlag() {
        adbDaemonBridge.setWirelessAdbPaired(false)
    }

    private fun applyActiveBackend(mode: BackgroundSyncMode) {
        when (mode) {
            BackgroundSyncMode.SHIZUKU -> {
                adbDaemonBridge.setMonitoringEnabled(false)
                shizukuBridge.start()
                shizukuBridge.refreshAndBind()
            }
            BackgroundSyncMode.WIRELESS_ADB,
            BackgroundSyncMode.PC_ADB -> {
                shizukuBridge.stop()
                passiveShizukuProbe.value = shizukuBridge.probePassiveStatus()
                if (adbDaemonBridge.isDaemonBinderAlive()) {
                    adbDaemonBridge.setMonitoringEnabled(true)
                } else {
                    scope.launch { adbDaemonBridge.trySilentReattach() }
                }
            }
        }
    }

    private fun refreshPassiveShizukuAndAutoMigrateIfNeeded() {
        val probe = shizukuBridge.probePassiveStatus()
        passiveShizukuProbe.value = probe

        // Seamless upgrade migration: if an existing user already has Shizuku running & granted
        // and has never explicitly selected a mode, preserve SHIZUKU automatically.
        if (!configStore.hasExplicitBackgroundSyncMode() &&
            probe.binderAlive &&
            probe.permissionGranted &&
            configStore.current.backgroundSyncMode != BackgroundSyncMode.SHIZUKU
        ) {
            AppLogger.info(tag, "Detected active pre-authorized Shizuku on upgrade; preserving SHIZUKU mode.")
            configStore.saveBackgroundSyncMode(BackgroundSyncMode.SHIZUKU)
            applyActiveBackend(BackgroundSyncMode.SHIZUKU)
        }
    }

    private fun buildSnapshot(
        mode: BackgroundSyncMode,
        sh: ShizukuStatus,
        daemon: AdbDaemonStatus,
        pairingSearching: Boolean,
        pairingStatusMsg: String,
        wirelessActivating: Boolean
    ): BackgroundMonitorStatus {
        val wirelessSupported = BackgroundSyncMode.isWirelessAdbSupported()
        val daemonActive = daemon.daemonAlive && daemon.monitorActive

        return when (mode) {
            BackgroundSyncMode.WIRELESS_ADB -> {
                when {
                    !wirelessSupported -> BackgroundMonitorStatus(
                        mode = mode,
                        active = false,
                        connecting = false,
                        badgeText = "不支持",
                        badgeLevel = MonitorBadgeLevel.NEUTRAL,
                        detailText = "当前系统为 Android 10，不支持系统无线调试；请在上方选择「电脑 USB」或「Shizuku」",
                        primaryActionText = "切换至电脑 USB",
                        shizukuInstalled = sh.installed,
                        shizukuRunning = sh.binderAlive,
                        shizukuGranted = sh.permissionGranted,
                        wirelessAdbSupported = false,
                        wirelessAdbPaired = daemon.wirelessAdbPaired,
                        daemonAlive = daemon.daemonAlive,
                        pairingSearching = false
                    )
                    daemonActive -> BackgroundMonitorStatus(
                        mode = mode,
                        active = true,
                        connecting = false,
                        badgeText = "已开启",
                        badgeLevel = MonitorBadgeLevel.ACTIVE,
                        detailText = "已通过内置无线调试开启，手机在任何应用复制都会自动同步到电脑",
                        primaryActionText = null,
                        shizukuInstalled = sh.installed,
                        shizukuRunning = sh.binderAlive,
                        shizukuGranted = sh.permissionGranted,
                        wirelessAdbSupported = true,
                        wirelessAdbPaired = true,
                        daemonAlive = true,
                        pairingSearching = false,
                        activeUid = daemon.daemonUid
                    )
                    wirelessActivating -> BackgroundMonitorStatus(
                        mode = mode,
                        active = false,
                        connecting = true,
                        badgeText = "连接中",
                        badgeLevel = MonitorBadgeLevel.WARNING,
                        detailText = "正在通过内置无线调试启动后台剪贴板服务...",
                        primaryActionText = "启动中...",
                        shizukuInstalled = sh.installed,
                        shizukuRunning = sh.binderAlive,
                        shizukuGranted = sh.permissionGranted,
                        wirelessAdbSupported = true,
                        wirelessAdbPaired = daemon.wirelessAdbPaired,
                        daemonAlive = daemon.daemonAlive,
                        pairingSearching = pairingSearching
                    )
                    pairingSearching -> BackgroundMonitorStatus(
                        mode = mode,
                        active = false,
                        connecting = true,
                        badgeText = "配对中",
                        badgeLevel = MonitorBadgeLevel.WARNING,
                        detailText = pairingStatusMsg.ifBlank { "正在搜索无线调试配对服务，请打开系统「无线调试 → 使用配对码配对设备」" },
                        primaryActionText = "查看配对步骤",
                        shizukuInstalled = sh.installed,
                        shizukuRunning = sh.binderAlive,
                        shizukuGranted = sh.permissionGranted,
                        wirelessAdbSupported = true,
                        wirelessAdbPaired = daemon.wirelessAdbPaired,
                        daemonAlive = daemon.daemonAlive,
                        pairingSearching = true
                    )
                    daemon.wirelessAdbPaired -> BackgroundMonitorStatus(
                        mode = mode,
                        active = false,
                        connecting = false,
                        badgeText = "待启动",
                        badgeLevel = MonitorBadgeLevel.WARNING,
                        detailText = "已完成配对（免装 Shizuku），开启系统「无线调试」后点下方按钮即可一键恢复后台自动同步",
                        primaryActionText = "一键启动后台同步",
                        shizukuInstalled = sh.installed,
                        shizukuRunning = sh.binderAlive,
                        shizukuGranted = sh.permissionGranted,
                        wirelessAdbSupported = true,
                        wirelessAdbPaired = true,
                        daemonAlive = false,
                        pairingSearching = false
                    )
                    else -> BackgroundMonitorStatus(
                        mode = mode,
                        active = false,
                        connecting = false,
                        badgeText = "未开启",
                        badgeLevel = MonitorBadgeLevel.NEUTRAL,
                        detailText = "无需安装 Shizuku，使用手机自带「无线调试」配对一次即可实现后台无感自动同步",
                        primaryActionText = "配对并开启",
                        shizukuInstalled = sh.installed,
                        shizukuRunning = sh.binderAlive,
                        shizukuGranted = sh.permissionGranted,
                        wirelessAdbSupported = true,
                        wirelessAdbPaired = false,
                        daemonAlive = false,
                        pairingSearching = false
                    )
                }
            }

            BackgroundSyncMode.PC_ADB -> {
                if (daemonActive) {
                    BackgroundMonitorStatus(
                        mode = mode,
                        active = true,
                        connecting = false,
                        badgeText = "已开启",
                        badgeLevel = MonitorBadgeLevel.ACTIVE,
                        detailText = "已通过电脑 USB 开启，手机在任何应用复制都会自动同步到电脑（现在可拔掉数据线）",
                        primaryActionText = null,
                        shizukuInstalled = sh.installed,
                        shizukuRunning = sh.binderAlive,
                        shizukuGranted = sh.permissionGranted,
                        wirelessAdbSupported = wirelessSupported,
                        wirelessAdbPaired = daemon.wirelessAdbPaired,
                        daemonAlive = true,
                        pairingSearching = false,
                        activeUid = daemon.daemonUid
                    )
                } else {
                    BackgroundMonitorStatus(
                        mode = mode,
                        active = false,
                        connecting = false,
                        badgeText = "待激活",
                        badgeLevel = MonitorBadgeLevel.NEUTRAL,
                        detailText = "免装 Shizuku，兼容 Android 10~15；用数据线连电脑，在电脑端 ClipSync 点「USB 一键激活」即可开启",
                        primaryActionText = "查看电脑 USB 激活步骤",
                        shizukuInstalled = sh.installed,
                        shizukuRunning = sh.binderAlive,
                        shizukuGranted = sh.permissionGranted,
                        wirelessAdbSupported = wirelessSupported,
                        wirelessAdbPaired = daemon.wirelessAdbPaired,
                        daemonAlive = false,
                        pairingSearching = false
                    )
                }
            }

            BackgroundSyncMode.SHIZUKU -> {
                val (badgeText, badgeLevel) = when {
                    sh.monitorActive -> "已开启" to MonitorBadgeLevel.ACTIVE
                    sh.binderAlive && !sh.permissionGranted -> "待授权" to MonitorBadgeLevel.WARNING
                    sh.binderAlive -> "连接中" to MonitorBadgeLevel.WARNING
                    sh.installed -> "未启动" to MonitorBadgeLevel.WARNING
                    else -> "未安装" to MonitorBadgeLevel.NEUTRAL
                }
                val detail = when {
                    sh.monitorActive -> "已通过 Shizuku 开启，手机在任何应用复制都会自动同步到电脑"
                    sh.binderAlive && !sh.permissionGranted -> "Shizuku 已运行，点击下方按钮授权即可开启手机后台自动同步"
                    sh.binderAlive -> sh.message
                    sh.installed -> "已安装 Shizuku，启动服务后即可开启手机后台自动同步"
                    else -> "暂未检测到 Shizuku，可下载安装或点击下方切换为「内置无线调试」免装使用"
                }
                val actionText = when {
                    sh.monitorActive -> null
                    !sh.installed -> "安装或切换方式"
                    !sh.binderAlive -> "启动 Shizuku 并开启"
                    !sh.permissionGranted -> "授权开启后台无感同步"
                    else -> "重新连接"
                }
                BackgroundMonitorStatus(
                    mode = mode,
                    active = sh.monitorActive,
                    connecting = sh.binderAlive && sh.permissionGranted && !sh.monitorActive,
                    badgeText = badgeText,
                    badgeLevel = badgeLevel,
                    detailText = detail,
                    primaryActionText = actionText,
                    shizukuInstalled = sh.installed,
                    shizukuRunning = sh.binderAlive,
                    shizukuGranted = sh.permissionGranted,
                    wirelessAdbSupported = wirelessSupported,
                    wirelessAdbPaired = daemon.wirelessAdbPaired,
                    daemonAlive = daemon.daemonAlive,
                    pairingSearching = false
                )
            }
        }
    }
}
