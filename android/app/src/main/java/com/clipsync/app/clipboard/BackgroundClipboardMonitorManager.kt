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
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.SharedFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asSharedFlow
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

/**
 * 后台无感同步接入方式切换成功事件。
 *
 * @property mode 切换后的生效接入方式
 * @property active 切换后该方式是否已处于后台运行状态
 */
data class ModeSwitchEvent(
    val mode: BackgroundSyncMode,
    val active: Boolean
)

/**
 * 切换后台无感同步接入方式时的决策结果。
 */
enum class ModeSwitchDecision {
    /** 立即切换并持久化（当前无活跃监听、同后端切换或目标后端已就绪） */
    SWITCH_NOW,
    /** 仅切换卡片视图预览目标方式，保持当前已激活的后台监听继续运行，不覆盖持久化模式 */
    PREVIEW_ONLY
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
    val activeUid: Int = -1,
    /** 当前真正在后台运行的监听模式（未激活时为 null）；浏览未就绪页签时可能与 [mode] 不同 */
    val activeMode: BackgroundSyncMode? = if (active) mode else null,
    /** 当前卡片选中的页签模式本身是否已处于激活状态 */
    val selectedModeActive: Boolean = active,
    /** 当前后台守护进程是否为旧版本 APK 启动（升级后尚未重新激活） */
    val daemonOutdated: Boolean = false
)

/**
 * 无线调试启动或更新流程正在进行中时拒绝并发重入的标记异常。
 */
class WirelessAdbActivationInProgressException :
    IllegalStateException("无线调试后台服务正在启动或更新中，请稍候")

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
    private val wirelessActionInFlight = AtomicBoolean(false)
    private val activatingWireless = MutableStateFlow(false)
    private val previewMode = MutableStateFlow<BackgroundSyncMode?>(null)
    private val pendingShizukuSwitch = AtomicBoolean(false)
    private val _modeSwitchedEvents = MutableSharedFlow<ModeSwitchEvent>(extraBufferCapacity = 4)

    /** 后台无感同步接入方式实际切换成功事件（不含启动初始化与未就绪页签预览）。 */
    val modeSwitchedEvents: SharedFlow<ModeSwitchEvent> = _modeSwitchedEvents.asSharedFlow()

    /** 当前是否正在执行无线调试配对/启动/更新流程（供 UI 同步防连点）。 */
    val isWirelessActivating: Boolean
        get() = wirelessActionInFlight.get() || activatingWireless.value

    companion object {
        /**
         * 判断点击目标接入方式时应立即切换后端，还是仅预览页签以保护正在运行的后台监听。
         */
        internal fun decideModeSwitch(
            currentPersistedMode: BackgroundSyncMode,
            targetMode: BackgroundSyncMode,
            daemonActive: Boolean,
            shizukuActive: Boolean,
            daemonBinderAlive: Boolean,
            shizukuRunning: Boolean,
            shizukuGranted: Boolean
        ): ModeSwitchDecision {
            if (targetMode == currentPersistedMode) return ModeSwitchDecision.SWITCH_NOW
            if (!daemonActive && !shizukuActive) return ModeSwitchDecision.SWITCH_NOW

            return when (targetMode) {
                BackgroundSyncMode.SHIZUKU -> {
                    if (shizukuRunning && shizukuGranted) {
                        ModeSwitchDecision.SWITCH_NOW
                    } else {
                        ModeSwitchDecision.PREVIEW_ONLY
                    }
                }
                BackgroundSyncMode.WIRELESS_ADB,
                BackgroundSyncMode.PC_ADB -> {
                    if (daemonActive || daemonBinderAlive) {
                        ModeSwitchDecision.SWITCH_NOW
                    } else {
                        ModeSwitchDecision.PREVIEW_ONLY
                    }
                }
            }
        }

        internal fun buildSingleModeStatus(
            mode: BackgroundSyncMode,
            sh: ShizukuStatus,
            daemon: AdbDaemonStatus,
            pairingSearching: Boolean,
            pairingStatusMsg: String,
            wirelessActivating: Boolean,
            wirelessSupported: Boolean = BackgroundSyncMode.isWirelessAdbSupported()
        ): BackgroundMonitorStatus {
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
                        daemonActive -> {
                            val updatingDaemon = daemon.isVersionOutdated && wirelessActivating
                            BackgroundMonitorStatus(
                                mode = mode,
                                active = true,
                                connecting = updatingDaemon,
                                badgeText = if (updatingDaemon) "更新中" else "已开启",
                                badgeLevel = if (updatingDaemon) MonitorBadgeLevel.WARNING else MonitorBadgeLevel.ACTIVE,
                                detailText = when {
                                    updatingDaemon -> "正在通过内置无线调试更新后台剪贴板服务..."
                                    daemon.isVersionOutdated -> "已通过内置无线调试运行中（后台服务版本较旧，点击下方按钮更新以生效最新修复）"
                                    else -> "已通过内置无线调试开启，手机在任何应用复制都会自动同步到电脑"
                                },
                                primaryActionText = when {
                                    updatingDaemon -> "更新中..."
                                    daemon.isVersionOutdated -> "更新后台服务"
                                    else -> null
                                },
                                shizukuInstalled = sh.installed,
                                shizukuRunning = sh.binderAlive,
                                shizukuGranted = sh.permissionGranted,
                                wirelessAdbSupported = true,
                                wirelessAdbPaired = true,
                                daemonAlive = true,
                                pairingSearching = false,
                                activeUid = daemon.daemonUid,
                                daemonOutdated = daemon.isVersionOutdated
                            )
                        }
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
                            detailText = if (daemon.isVersionOutdated) {
                                "已通过电脑 USB 运行中（后台服务版本较旧，建议在电脑端重新点击「USB 一键激活」以生效最新修复）"
                            } else {
                                "已通过电脑 USB 开启，手机在任何应用复制都会自动同步到电脑（现在可拔掉数据线）"
                            },
                            primaryActionText = if (daemon.isVersionOutdated) "查看重新激活步骤" else null,
                            shizukuInstalled = sh.installed,
                            shizukuRunning = sh.binderAlive,
                            shizukuGranted = sh.permissionGranted,
                            wirelessAdbSupported = wirelessSupported,
                            wirelessAdbPaired = daemon.wirelessAdbPaired,
                            daemonAlive = true,
                            pairingSearching = false,
                            activeUid = daemon.daemonUid,
                            daemonOutdated = daemon.isVersionOutdated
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
            persistedMode = configStore.current.backgroundSyncMode,
            previewedMode = null,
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
                    activatingWireless,
                    previewMode
                ) { searching, pairMsg, activating, preview ->
                    PreviewCombineState(searching, pairMsg, activating, preview)
                }
            ) { cfg, activeSh, passiveSh, daemon, ui ->
                if (pendingShizukuSwitch.get() && activeSh.monitorActive) {
                    pendingShizukuSwitch.set(false)
                    previewMode.value = null
                    val changed = cfg.backgroundSyncMode != BackgroundSyncMode.SHIZUKU
                    if (changed) {
                        configStore.saveBackgroundSyncMode(BackgroundSyncMode.SHIZUKU)
                    }
                    adbDaemonBridge.setMonitoringEnabled(false)
                    AppLogger.info(tag, "Shizuku activated; completed seamless switch from ADB daemon to SHIZUKU.")
                    if (changed) {
                        _modeSwitchedEvents.tryEmit(ModeSwitchEvent(BackgroundSyncMode.SHIZUKU, active = true))
                    }
                }

                val useActiveSh = cfg.backgroundSyncMode == BackgroundSyncMode.SHIZUKU || pendingShizukuSwitch.get()
                val effectiveSh = if (useActiveSh) activeSh else passiveSh
                buildSnapshot(
                    persistedMode = cfg.backgroundSyncMode,
                    previewedMode = ui.previewMode,
                    sh = effectiveSh,
                    daemon = daemon,
                    pairingSearching = ui.pairingSearching,
                    pairingStatusMsg = ui.pairingStatusMsg,
                    wirelessActivating = ui.wirelessActivating
                )
            }.collect { snap ->
                _status.value = snap
            }
        }
    }

    private data class PreviewCombineState(
        val pairingSearching: Boolean,
        val pairingStatusMsg: String,
        val wirelessActivating: Boolean,
        val previewMode: BackgroundSyncMode?
    )

    private fun emitSnapshotNow() {
        val persisted = configStore.current.backgroundSyncMode
        val useActiveSh = persisted == BackgroundSyncMode.SHIZUKU || pendingShizukuSwitch.get()
        val effectiveSh = if (useActiveSh) shizukuBridge.status.value else passiveShizukuProbe.value
        _status.value = buildSnapshot(
            persistedMode = persisted,
            previewedMode = previewMode.value,
            sh = effectiveSh,
            daemon = adbDaemonBridge.status.value,
            pairingSearching = AdbPairingService.isRunning.value,
            pairingStatusMsg = AdbPairingService.statusMessage.value,
            wirelessActivating = activatingWireless.value
        )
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
        val daemonStatus = adbDaemonBridge.status.value
        val daemonActive = daemonStatus.daemonAlive && daemonStatus.monitorActive
        val shizukuActive = currentMode == BackgroundSyncMode.SHIZUKU && shizukuBridge.status.value.monitorActive
        val shProbe = shizukuBridge.probePassiveStatus()
        passiveShizukuProbe.value = shProbe

        val decision = decideModeSwitch(
            currentPersistedMode = currentMode,
            targetMode = targetMode,
            daemonActive = daemonActive,
            shizukuActive = shizukuActive,
            daemonBinderAlive = adbDaemonBridge.isDaemonBinderAlive(),
            shizukuRunning = shProbe.binderAlive,
            shizukuGranted = shProbe.permissionGranted
        )

        if (decision == ModeSwitchDecision.PREVIEW_ONLY) {
            if (targetMode != BackgroundSyncMode.WIRELESS_ADB) {
                AdbPairingService.stop(context)
            }
            previewMode.value = targetMode
            AppLogger.info(
                tag,
                "Previewing unready mode $targetMode while keeping active backend ($currentMode) running."
            )
            emitSnapshotNow()
            return
        }

        pendingShizukuSwitch.set(false)
        previewMode.value = null
        configStore.saveBackgroundSyncMode(targetMode)
        if (targetMode != BackgroundSyncMode.WIRELESS_ADB) {
            AdbPairingService.stop(context)
        }
        val modeChanged = currentMode != targetMode
        if (modeChanged) {
            AppLogger.info(tag, "Switching background sync mode: $currentMode -> $targetMode")
        }
        applyActiveBackend(targetMode)
        emitSnapshotNow()
        if (modeChanged) {
            _modeSwitchedEvents.tryEmit(ModeSwitchEvent(targetMode, active = _status.value.selectedModeActive))
        }
    }

    fun requestShizukuPermission() {
        val daemonCurrentlyActive = adbDaemonBridge.status.value.let { it.daemonAlive && it.monitorActive }
        if (daemonCurrentlyActive) {
            // 保持已有 ADB 守护进程持续运行，直到 Shizuku 真正授权并绑定成功后再无缝交接
            previewMode.value = BackgroundSyncMode.SHIZUKU
            pendingShizukuSwitch.set(true)
            shizukuBridge.start()
            shizukuBridge.requestPermissionIfNeeded()
            emitSnapshotNow()
            return
        }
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
        val inferred = if (launchSource == "wireless_adb") {
            BackgroundSyncMode.WIRELESS_ADB
        } else {
            BackgroundSyncMode.PC_ADB
        }
        val userIntendsSwitchToAdb = activatingWireless.value ||
            previewMode.value == BackgroundSyncMode.WIRELESS_ADB ||
            previewMode.value == BackgroundSyncMode.PC_ADB

        // Sync active mode with the actual launch source whenever Shizuku is not actively monitoring,
        // or when the user explicitly activated Wireless/PC ADB while previewing it.
        var switchedToMode: BackgroundSyncMode? = null
        val shouldMonitorNow = if (shizukuCurrentlyActive && !userIntendsSwitchToAdb) {
            false
        } else {
            pendingShizukuSwitch.set(false)
            previewMode.value = null
            if (currentMode != inferred) {
                AppLogger.info(tag, "Daemon attached (source=$launchSource); aligning mode $currentMode -> $inferred")
                if (currentMode == BackgroundSyncMode.SHIZUKU || shizukuCurrentlyActive) {
                    shizukuBridge.stop()
                }
                configStore.saveBackgroundSyncMode(inferred)
                switchedToMode = inferred
            }
            true
        }

        if (launchSource == "wireless_adb") {
            adbDaemonBridge.setWirelessAdbPaired(true)
        }

        val token = adbDaemonBridge.onDaemonAttached(
            monitorBinder = monitorBinder,
            daemonUid = daemonUid,
            daemonPid = daemonPid,
            reattachPort = reattachPort,
            launchSource = launchSource,
            appVersionCode = appVersionCode,
            startMonitoringNow = shouldMonitorNow
        )
        if (switchedToMode != null) {
            emitSnapshotNow()
            _modeSwitchedEvents.tryEmit(ModeSwitchEvent(switchedToMode, active = shouldMonitorNow))
        }
        return token
    }

    suspend fun activateWirelessAdb(
        explicitHost: String? = null,
        explicitPort: Int? = null
    ): Result<Unit> {
        if (!BackgroundSyncMode.isWirelessAdbSupported()) {
            return Result.failure(IllegalStateException("Android 10 不支持内置无线调试，请切换为电脑 ADB 或 Shizuku"))
        }
        if (!wirelessActionInFlight.compareAndSet(false, true)) {
            return Result.failure(WirelessAdbActivationInProgressException())
        }

        if (configStore.current.backgroundSyncMode != BackgroundSyncMode.WIRELESS_ADB) {
            selectMode(BackgroundSyncMode.WIRELESS_ADB)
        }

        activatingWireless.value = true
        emitSnapshotNow()
        try {
            return activateWirelessAdbInternal(explicitHost, explicitPort)
        } finally {
            activatingWireless.value = false
            emitSnapshotNow()
            wirelessActionInFlight.set(false)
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
        if (!wirelessActionInFlight.compareAndSet(false, true)) {
            return Result.failure(WirelessAdbActivationInProgressException())
        }

        if (configStore.current.backgroundSyncMode != BackgroundSyncMode.WIRELESS_ADB) {
            selectMode(BackgroundSyncMode.WIRELESS_ADB)
        }

        activatingWireless.value = true
        emitSnapshotNow()
        try {
            val pairRes = adbConnectionManager.pairDevice(host, port, pairingCode)
            if (pairRes.isFailure) {
                return Result.failure(pairRes.exceptionOrNull() ?: IllegalStateException("无线调试配对失败"))
            }
            adbDaemonBridge.setWirelessAdbPaired(true)
            // Brief settle window so system adbd finishes transitioning after pairing
            delay(450L)
            return activateWirelessAdbInternal()
        } finally {
            activatingWireless.value = false
            emitSnapshotNow()
            wirelessActionInFlight.set(false)
        }
    }

    private suspend fun activateWirelessAdbInternal(
        explicitHost: String? = null,
        explicitPort: Int? = null
    ): Result<Unit> {
        val updatingOutdated = adbDaemonBridge.status.value.isVersionOutdated

        // Fast path: daemon still alive from before an app restart AND matches current app version
        if (!updatingOutdated &&
            adbDaemonBridge.trySilentReattach(timeoutMs = 1_500L) &&
            adbDaemonBridge.isDaemonVersionCurrent()
        ) {
            return Result.success(Unit)
        }

        val waiter = adbDaemonBridge.beginAwaitAttach(requireCurrentVersion = updatingOutdated)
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
        if (updatingOutdated) {
            if (adbDaemonBridge.isDaemonVersionCurrent()) {
                return Result.success(Unit)
            }
            return Result.failure(
                IllegalStateException("已执行更新命令但尚未切换到新版后台服务，请确认「允许后台运行」后重试")
            )
        }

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
        persistedMode: BackgroundSyncMode,
        previewedMode: BackgroundSyncMode?,
        sh: ShizukuStatus,
        daemon: AdbDaemonStatus,
        pairingSearching: Boolean,
        pairingStatusMsg: String,
        wirelessActivating: Boolean
    ): BackgroundMonitorStatus {
        val viewedMode = previewedMode ?: persistedMode
        val daemonActive = daemon.daemonAlive && daemon.monitorActive
        val runningMode: BackgroundSyncMode? = when {
            sh.monitorActive -> BackgroundSyncMode.SHIZUKU
            daemonActive -> when {
                persistedMode == BackgroundSyncMode.WIRELESS_ADB || persistedMode == BackgroundSyncMode.PC_ADB -> persistedMode
                daemon.launchSource == "wireless_adb" -> BackgroundSyncMode.WIRELESS_ADB
                else -> BackgroundSyncMode.PC_ADB
            }
            else -> null
        }

        val base = buildSingleModeStatus(
            mode = viewedMode,
            sh = sh,
            daemon = daemon,
            pairingSearching = pairingSearching,
            pairingStatusMsg = pairingStatusMsg,
            wirelessActivating = wirelessActivating,
            wirelessSupported = BackgroundSyncMode.isWirelessAdbSupported()
        )

        if (runningMode != null && !base.active) {
            val actionText = if (viewedMode == BackgroundSyncMode.SHIZUKU && sh.binderAlive && !sh.permissionGranted) {
                "授权并切换至 Shizuku"
            } else {
                base.primaryActionText
            }
            return base.copy(
                active = true,
                badgeText = "${runningMode.shortLabel} 运行中",
                badgeLevel = MonitorBadgeLevel.ACTIVE,
                detailText = "当前仍由「${runningMode.shortLabel}」后台自动同步中（未中断）。${base.detailText}",
                primaryActionText = actionText,
                activeUid = if (daemonActive) daemon.daemonUid else base.activeUid,
                activeMode = runningMode,
                selectedModeActive = false
            )
        }

        return base.copy(
            activeMode = if (base.active) (runningMode ?: viewedMode) else null,
            selectedModeActive = base.active,
            daemonOutdated = daemonActive && daemon.isVersionOutdated
        )
    }
}
