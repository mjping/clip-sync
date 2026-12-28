package com.clipsync.app.transport

/**
 * 当前系统默认网络的不可变指纹，用于识别 Wi-Fi 切换、网段变化及跨网络切换。
 *
 * @property networkHandle Android `Network.getNetworkHandle()` 唯一句柄
 * @property isWifi 当前默认网络是否具备 Wi-Fi 传输能力
 * @property isEthernet 当前默认网络是否具备以太网传输能力
 * @property transportKnown 传输能力是否已获知（`onAvailable` 早于 `onCapabilitiesChanged` 到达时可能暂为 `false`）
 * @property interfaceName 网卡接口名（如 `wlan0`），未知时为空
 * @property ipv4Cidrs 当前网络已分配的 IPv4 地址及掩码集合（如 `192.168.1.10/24`）
 */
internal data class NetworkFingerprint(
    val networkHandle: Long,
    val isWifi: Boolean,
    val isEthernet: Boolean = false,
    val transportKnown: Boolean = true,
    val interfaceName: String? = null,
    val ipv4Cidrs: Set<String> = emptySet()
) {
    /** 当前网络是否属于可进行局域网广播发现与直连的本地网络。 */
    val hasLocalLanTransport: Boolean
        get() = isWifi || isEthernet
}

/**
 * 网络状态迁移后需要同步引擎执行的动作集合。
 *
 * @property clearLanDiscovery 立即清空旧局域网扫描缓存并推进扫描代次
 * @property resetLanClients 立即重置所有局域网直连 WebSocket，避免半开连接残留
 * @property resetRelayClient 立即重置跨网中转 WebSocket，避免旧接口半开连接阻塞
 * @property wakeRelayClient 仅唤醒处于退避等待中的中转连接，不中断已就绪会话
 * @property scheduleLobbyRefresh 防抖调度一次房间大厅与局域网设备刷新
 * @property cancelScheduledRefresh 取消尚未执行的旧网络刷新与在途旧扫描
 */
internal data class NetworkTransitionAction(
    val clearLanDiscovery: Boolean = false,
    val resetLanClients: Boolean = false,
    val resetRelayClient: Boolean = false,
    val wakeRelayClient: Boolean = false,
    val scheduleLobbyRefresh: Boolean = false,
    val cancelScheduledRefresh: Boolean = false
) {
    /** 是否为空动作（无需做任何状态变更）。 */
    val isEmpty: Boolean
        get() = !clearLanDiscovery &&
            !resetLanClients &&
            !resetRelayClient &&
            !wakeRelayClient &&
            !scheduleLobbyRefresh &&
            !cancelScheduledRefresh
}

/**
 * 默认网络切换状态机：过滤 RSSI/DNS/IPv6 等无关抖动，精确识别 Wi-Fi A → Wi-Fi B（含 Make-Before-Break）、
 * DHCP IPv4 延迟到达、同句柄子网变更、Wi-Fi ↔ 移动数据切换及断网恢复。
 */
internal class NetworkChangeTracker {
    private val lock = Any()
    private var current: NetworkFingerprint? = null

    /** 当前已跟踪的默认网络句柄，断网或未初始化时返回 `null`。 */
    val currentHandle: Long?
        get() = synchronized(lock) { current?.networkHandle }

    /** 注册默认网络回调前用系统当前活跃网络初始化基线，避免启动首次回调重复断连。 */
    fun seed(initial: NetworkFingerprint?) {
        synchronized(lock) {
            current = initial
        }
    }

    /** 处理默认网络可用、能力更新或链路属性（IPv4/网卡）变化。 */
    fun onNetworkUpdated(next: NetworkFingerprint): NetworkTransitionAction = synchronized(lock) {
        val previous = current
        if (previous == next) {
            return NetworkTransitionAction()
        }
        current = next

        if (previous == null) {
            return NetworkTransitionAction(
                clearLanDiscovery = true,
                resetLanClients = true,
                resetRelayClient = true,
                scheduleLobbyRefresh = true
            )
        }

        if (previous.networkHandle != next.networkHandle) {
            return NetworkTransitionAction(
                clearLanDiscovery = true,
                resetLanClients = true,
                resetRelayClient = true,
                scheduleLobbyRefresh = true
            )
        }

        if (!previous.transportKnown && next.transportKnown) {
            return if (next.hasLocalLanTransport) {
                NetworkTransitionAction(scheduleLobbyRefresh = true)
            } else {
                NetworkTransitionAction()
            }
        }

        if (previous.hasLocalLanTransport != next.hasLocalLanTransport) {
            return NetworkTransitionAction(
                clearLanDiscovery = true,
                resetLanClients = true,
                resetRelayClient = true,
                scheduleLobbyRefresh = true
            )
        }

        if (next.hasLocalLanTransport) {
            val ipv4Changed = previous.ipv4Cidrs != next.ipv4Cidrs
            val ifaceChanged = previous.interfaceName != next.interfaceName
            if (!ipv4Changed && !ifaceChanged) {
                return NetworkTransitionAction()
            }
            if (previous.ipv4Cidrs.isEmpty() && next.ipv4Cidrs.isNotEmpty()) {
                return NetworkTransitionAction(
                    clearLanDiscovery = true,
                    resetLanClients = true,
                    wakeRelayClient = true,
                    scheduleLobbyRefresh = true
                )
            }
            if (previous.ipv4Cidrs.isNotEmpty() && next.ipv4Cidrs.isEmpty()) {
                return NetworkTransitionAction(
                    clearLanDiscovery = true,
                    resetLanClients = true,
                    cancelScheduledRefresh = true
                )
            }
            return NetworkTransitionAction(
                clearLanDiscovery = true,
                resetLanClients = true,
                resetRelayClient = true,
                scheduleLobbyRefresh = true
            )
        }

        NetworkTransitionAction()
    }

    /** 处理默认网络断开事件；忽略已过期的旧句柄乱序回调。 */
    fun onNetworkLost(lostHandle: Long): NetworkTransitionAction = synchronized(lock) {
        if (current?.networkHandle != lostHandle) {
            return NetworkTransitionAction()
        }
        current = null
        NetworkTransitionAction(
            clearLanDiscovery = true,
            resetLanClients = true,
            resetRelayClient = true,
            cancelScheduledRefresh = true
        )
    }

    /** 前台恢复时与系统当前默认网络主动对账，兜底后台漏收回调的场景。 */
    fun reconcile(active: NetworkFingerprint?): NetworkTransitionAction {
        if (active == null) {
            synchronized(lock) {
                val previous = current ?: return NetworkTransitionAction()
                return onNetworkLost(previous.networkHandle)
            }
        }
        return onNetworkUpdated(active)
    }
}
