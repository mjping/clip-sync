package com.clipsync.app.transport

import android.content.Context
import android.net.ConnectivityManager
import android.net.LinkProperties
import android.net.Network
import android.net.NetworkCapabilities
import com.clipsync.app.clipboard.AndroidClipboardController
import com.clipsync.app.clipboard.LocalCapturedClip
import com.clipsync.app.crypto.ClipboardPayload
import com.clipsync.app.crypto.DerivedKeys
import com.clipsync.app.crypto.SyncCrypto
import com.clipsync.app.data.AppConfig
import com.clipsync.app.data.AppConfigStore
import com.clipsync.app.data.AppLogger
import com.clipsync.app.data.FileTransferItem
import com.clipsync.app.data.FileTransferStore
import com.clipsync.app.data.HistoryStore
import com.clipsync.app.data.LocalFileSource
import com.clipsync.app.data.SavedRoom
import com.clipsync.app.data.SyncHistoryItem
import com.clipsync.app.protocol.AckMessage
import com.clipsync.app.protocol.AuthOkMessage
import com.clipsync.app.protocol.DeduplicationCache
import com.clipsync.app.protocol.DeleteItemMessage
import com.clipsync.app.protocol.DeleteItemsMessage
import com.clipsync.app.protocol.EncryptedBlobEnvelope
import com.clipsync.app.protocol.EventIdGenerator
import com.clipsync.app.protocol.LobbyRoomInfo
import com.clipsync.app.protocol.P2pDataChannelCodec
import com.clipsync.app.protocol.PairSecretsPayload
import com.clipsync.app.protocol.PeerInfo
import com.clipsync.app.protocol.ProtocolConstants
import com.clipsync.app.protocol.ProtocolJson
import com.clipsync.app.protocol.PullLatestMessage
import com.clipsync.app.protocol.RelayUrlNormalizer
import com.clipsync.app.protocol.RoomNameGenerator
import com.clipsync.app.service.FileTransferNotifier
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitAll
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.SharedFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asSharedFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.withTimeoutOrNull
import java.net.Inet4Address
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.atomic.AtomicLong

enum class StatusLevel {
    Unconfigured,
    LanDirect,
    RelayOnline,
    Connecting,
    Idle,
    Paused,
    Error
}

enum class RelayStatusLevel {
    Disabled,
    Connecting,
    Connected,
    Error
}

/**
 * 文件定向发送的可选在线目标设备（已合并局域网直连与中转在线通道并按设备去重）。
 */
data class FileTargetDevice(
    val deviceId: String,
    val deviceName: String,
    val platform: String,
    val hasLan: Boolean,
    val hasRelay: Boolean
) {
    val channelBadgeText: String
        get() = if (hasLan) "局域网" else "中转"
}

/**
 * 房间大厅展示项（聚合局域网公开房间与中转站公开房间，不包含 groupId）。
 */
data class LobbyRoomItem(
    val roomKey: String,
    val roomName: String,
    val publicRoomId: String?,
    val peerCount: Int,
    val hasLan: Boolean,
    val hasRelay: Boolean,
    val isCurrentRoom: Boolean,
    val lanHost: String? = null,
    val lanWsPort: Int = 0,
    val lanDeviceId: String? = null,
    val lanDeviceName: String? = null,
    val isLanConnected: Boolean = false,
    val isRememberedRoom: Boolean = false
) {
    val sourceBadgeText: String
        get() = when {
            hasLan && hasRelay -> "局域网 + 中转"
            hasLan -> "局域网"
            else -> "中转"
        }

    val subtitleText: String
        get() {
            val online = "${peerCount.coerceAtLeast(1)} 台在线"
            return when {
                isCurrentRoom && isLanConnected -> "$online · 当前所在房间（局域网已直连）"
                isCurrentRoom -> "$online · 当前所在房间"
                isRememberedRoom && hasLan && !lanDeviceName.isNullOrBlank() -> "$online · 房主 $lanDeviceName · 已记住"
                isRememberedRoom -> "$online · 已记住，点击直接进入"
                hasLan && !lanDeviceName.isNullOrBlank() -> "$online · 房主 $lanDeviceName"
                else -> "$online · 需输入房间密码进入"
            }
        }

    val canDirectConnectLan: Boolean
        get() = isCurrentRoom && hasLan && !isLanConnected && lanWsPort > 0 && !lanHost.isNullOrBlank()

    val canRequestLanPair: Boolean
        get() = !isCurrentRoom && hasLan && lanWsPort > 0 && !lanHost.isNullOrBlank()
}

data class SyncStatusSnapshot(
    val level: StatusLevel,
    val summaryText: String,
    val detailText: String,
    val groupId: String,
    val relayLevel: RelayStatusLevel = RelayStatusLevel.Disabled,
    val relayBadgeText: String = "未开启",
    val relayDetailText: String = "未开启跨网中转（仅局域网直连）",
    val relayPeers: List<PeerInfo> = emptyList(),
    val onlineFileTargets: List<FileTargetDevice> = emptyList()
)

class HybridSyncEngine(
    private val context: Context,
    private val configStore: AppConfigStore,
    private val historyStore: HistoryStore,
    private val fileTransferStore: FileTransferStore,
    private val clipboardController: AndroidClipboardController
) {
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private val lanDiscovery = LanDiscoveryClient(context)
    private val dedup = DeduplicationCache(256)
    private val pendingAcks = ConcurrentHashMap<String, CompletableDeferred<Boolean>>()
    private val lanClients = ConcurrentHashMap<String, ManagedWsClient>() // key = endpoint host:port
    private val fileNotifier = FileTransferNotifier(context)

    private val _userNotices = MutableSharedFlow<String>(extraBufferCapacity = 16)
    val userNotices: SharedFlow<String> = _userNotices.asSharedFlow()

    private val p2pManager: P2pTransportManager = P2pTransportManager(
        scope = scope,
        getKeys = { keys },
        getLocalDeviceId = { configStore.current.deviceId },
        isP2pEnabled = { configStore.current.p2pEnabled },
        getStunServers = { resolveActiveStunServers() },
        sendSignalViaRelay = { sig -> relayClient?.sendP2pSignal(sig) == true },
        onFileOfferReceived = { offer, ch -> fileStreamManager.handleIncomingOffer(offer, ch) },
        onFileChunkReceived = { frame -> fileStreamManager.handleIncomingChunk(frame) },
        onFileDoneReceived = { done -> fileStreamManager.handleIncomingDone(done) },
        onFileAckReceived = { ack, chId -> fileStreamManager.handleIncomingAck(ack, chId) },
        onFileCancelReceived = { cancel -> fileStreamManager.handleIncomingCancel(cancel) },
        onChannelDisconnected = { chId -> fileStreamManager.onChannelDisconnected(chId) }
    )

    private val fileStreamManager: FileStreamTransferManager = FileStreamTransferManager(
        scope = scope,
        fileTransferStore = fileTransferStore,
        notifier = fileNotifier,
        onUserNotice = { msg -> _userNotices.tryEmit(msg) },
        dedup = dedup,
        getKeys = { keys },
        getLocalDeviceInfo = {
            val cfg = configStore.current
            Pair(cfg.deviceId, cfg.deviceName)
        },
        getLanChannels = { getLanStreamChannels() },
        getRelayChannel = { getRelayStreamChannel() },
        getCachedP2pChannel = { peerId -> p2pManager.getCachedChannel(peerId) },
        canAttemptP2p = { peerId, fileBytes -> p2pManager.canAttemptP2p(peerId, fileBytes, relayPeerSupportsP2p(peerId)) },
        tryAcquireP2pChannel = { peerId, fileBytes -> p2pManager.tryAcquireChannel(peerId, fileBytes) }
    )

    private val latestGate = Any()
    private var latestEnvelope: EncryptedBlobEnvelope? = null

    @Volatile
    private var keys: DerivedKeys? = null

    @Volatile
    private var relayClient: ManagedWsClient? = null

    private var networkCallbackRegistered = false

    private val _status = MutableStateFlow(
        SyncStatusSnapshot(StatusLevel.Unconfigured, "尚未配对", "请扫码、输入配对口令或选择局域网设备", "")
    )
    val status: StateFlow<SyncStatusSnapshot> = _status.asStateFlow()

    private val _discoveredLanDevices = MutableStateFlow<List<ScannedLanDevice>>(emptyList())
    val discoveredLanDevices: StateFlow<List<ScannedLanDevice>> = _discoveredLanDevices.asStateFlow()

    private val _lobbyRooms = MutableStateFlow<List<LobbyRoomItem>>(emptyList())
    val lobbyRooms: StateFlow<List<LobbyRoomItem>> = _lobbyRooms.asStateFlow()

    private val _relayLobbyNotice = MutableStateFlow<String?>(null)
    val relayLobbyNotice: StateFlow<String?> = _relayLobbyNotice.asStateFlow()

    private val _isScanningLan = MutableStateFlow(false)
    val isScanningLan: StateFlow<Boolean> = _isScanningLan.asStateFlow()

    private val _switchingRoomLabel = MutableStateFlow<String?>(null)
    val switchingRoomLabel: StateFlow<String?> = _switchingRoomLabel.asStateFlow()
    val isSwitchingRoom: Boolean get() = _switchingRoomLabel.value != null

    private val roomSwitchMutex = Mutex()
    @Volatile
    private var initialConnectDeferred: CompletableDeferred<Unit>? = null

    private val rawScannedDevices = ConcurrentHashMap<String, ScannedLanDevice>()
    private val lobbyGate = Any()
    private val roomMetaGate = Any()
    private var relayLobbyRooms: List<LobbyRoomInfo> = emptyList()

    private val networkTracker = NetworkChangeTracker()
    private val networkCapsCache = ConcurrentHashMap<Long, NetworkCapabilities>()
    private val networkLinkCache = ConcurrentHashMap<Long, LinkProperties>()
    private val lanGeneration = AtomicLong(0L)
    private val refreshGate = Any()
    private var activeRefreshJob: Job? = null
    private var activeRefreshGen: Long = -1L
    private var networkRefreshDebounceJob: Job? = null

    @Volatile
    private var pendingLobbyRefresh: Boolean = false

    private val startLock = Any()

    @Volatile
    private var started: Boolean = false

    @Volatile
    private var activeGroupId: String? = null

    private val connectivityManager: ConnectivityManager
        get() = context.getSystemService(Context.CONNECTIVITY_SERVICE) as ConnectivityManager

    private val networkCallback = object : ConnectivityManager.NetworkCallback() {
        override fun onAvailable(network: Network) {
            val handle = network.networkHandle
            val caps = runCatching { connectivityManager.getNetworkCapabilities(network) }.getOrNull()
            val lp = runCatching { connectivityManager.getLinkProperties(network) }.getOrNull()
            if (caps != null) networkCapsCache[handle] = caps
            if (lp != null) networkLinkCache[handle] = lp
            val fp = buildNetworkFingerprint(handle, caps ?: networkCapsCache[handle], lp ?: networkLinkCache[handle])
            applyNetworkTransition(networkTracker.onNetworkUpdated(fp), reason = "onAvailable($handle)")
        }

        override fun onCapabilitiesChanged(network: Network, caps: NetworkCapabilities) {
            val handle = network.networkHandle
            val tracked = networkTracker.currentHandle
            if (tracked != null && tracked != handle) {
                val activeHandle = runCatching { connectivityManager.activeNetwork?.networkHandle }.getOrNull()
                if (activeHandle != handle) return
            }
            networkCapsCache[handle] = caps
            val lp = networkLinkCache[handle] ?: runCatching { connectivityManager.getLinkProperties(network) }.getOrNull()
                ?.also { networkLinkCache[handle] = it }
            val fp = buildNetworkFingerprint(handle, caps, lp)
            applyNetworkTransition(networkTracker.onNetworkUpdated(fp), reason = "onCapabilitiesChanged($handle)")
        }

        override fun onLinkPropertiesChanged(network: Network, linkProperties: LinkProperties) {
            val handle = network.networkHandle
            val tracked = networkTracker.currentHandle
            if (tracked != null && tracked != handle) {
                val activeHandle = runCatching { connectivityManager.activeNetwork?.networkHandle }.getOrNull()
                if (activeHandle != handle) return
            }
            networkLinkCache[handle] = linkProperties
            val caps = networkCapsCache[handle] ?: runCatching { connectivityManager.getNetworkCapabilities(network) }.getOrNull()
                ?.also { networkCapsCache[handle] = it }
            val fp = buildNetworkFingerprint(handle, caps, linkProperties)
            applyNetworkTransition(networkTracker.onNetworkUpdated(fp), reason = "onLinkPropertiesChanged($handle)")
        }

        override fun onLost(network: Network) {
            val handle = network.networkHandle
            networkCapsCache.remove(handle)
            networkLinkCache.remove(handle)
            applyNetworkTransition(networkTracker.onNetworkLost(handle), reason = "onLost($handle)")
        }
    }

    fun start() {
        ensureStarted()
    }

    /** 幂等确保同步引擎已初始化并启动（用于冷启动外部分享/快捷磁贴早于前台服务创建的场景）。 */
    fun ensureStarted() {
        synchronized(startLock) {
            if (started) return
            started = true
        }
        registerNetworkCallback()
        applyConfigAndRestart(configStore.current)
    }

    fun applyConfigAndRestart(config: AppConfig) {
        stopClientsOnly()

        val settled = CompletableDeferred<Unit>()
        initialConnectDeferred = settled

        if (config.syncKey.isBlank()) {
            keys = null
            activeGroupId = null
            synchronized(latestGate) { latestEnvelope = null }
            _status.value = SyncStatusSnapshot(StatusLevel.Unconfigured, "尚未配对", "请扫码、输入配对口令或选择局域网设备", "")
            settled.complete(Unit)
            return
        }

        val derived = runCatching { SyncCrypto.deriveKeys(config.syncKey) }.getOrNull()
        if (derived == null) {
            keys = null
            activeGroupId = null
            synchronized(latestGate) { latestEnvelope = null }
            _status.value = SyncStatusSnapshot(StatusLevel.Error, "配对口令无效", "请重新扫码或输入配对口令", "")
            settled.complete(Unit)
            return
        }
        if (activeGroupId != null && !activeGroupId.equals(derived.groupId, ignoreCase = true)) {
            synchronized(latestGate) { latestEnvelope = null }
        }
        activeGroupId = derived.groupId
        keys = derived

        startRelayIfEnabled(config, derived)
        if (relayClient == null) settled.complete(Unit)

        // Immediately try user's selected LAN endpoint if configured
        val preferredEndpoint = config.lanHint.trim().ifBlank { configStore.getLastLanEndpoint().orEmpty() }
        if (preferredEndpoint.isNotBlank()) {
            ensureLanClient(preferredEndpoint, derived, config)
        }

        emitStatus()
        emitDiscoveredDevices()
        refreshLobbyRooms()
    }

    private fun startRelayIfEnabled(config: AppConfig, derived: DerivedKeys) {
        val url = config.effectiveRelayUrl
        if (url.isBlank()) return
        val client = createManagedClient(url, derived, config, isLanDirect = false)
        relayClient = client
        client.start()
    }

    /** 仅切换中转通道，保留局域网会话和正在进行的局域网传输。 */
    fun applyRelaySwitch(config: AppConfig) {
        p2pManager.invalidateAll("relay_switch")
        val previous = relayClient
        relayClient = null
        if (previous != null) {
            previous.stop()
            fileStreamManager.onChannelDisconnected("relay")
        }
        if (!config.relayEnabled) {
            synchronized(lobbyGate) { relayLobbyRooms = emptyList() }
            _relayLobbyNotice.value = null
        }
        keys?.let { startRelayIfEnabled(config, it) }
        emitStatus()
        emitDiscoveredDevices()
        refreshLobbyRooms()
    }

    /** 仅切换 P2P 直连开关并即时刷新中转能力声明与 STUN 缓存，保留局域网连接。 */
    fun applyP2pSwitch(config: AppConfig) {
        if (!config.p2pEnabled) {
            p2pManager.invalidateAll("p2p_disabled")
        }
        if (relayClient != null && config.effectiveRelayUrl.isNotBlank()) {
            applyRelaySwitch(config)
        } else if (config.p2pEnabled) {
            p2pManager.prewarmStunServers()
        }
    }

    suspend fun awaitInitialConnectSettled(timeoutMs: Long = 4_000L) {
        val waiter = initialConnectDeferred ?: return
        withTimeoutOrNull(timeoutMs) { waiter.await() }
    }

    /**
     * 互斥执行房间切换或配置重连：执行期间锁定外部并发操作，并等待首轮中转认证/连接收敛（有界超时，避免断网死等）。
     */
    suspend fun runRoomSwitchExclusive(
        label: String,
        waitForConnect: Boolean = true,
        block: suspend () -> Unit
    ): Boolean {
        if (!roomSwitchMutex.tryLock()) return false
        _switchingRoomLabel.value = label
        try {
            block()
            if (waitForConnect) {
                awaitInitialConnectSettled()
            }
            return true
        } finally {
            _switchingRoomLabel.value = null
            roomSwitchMutex.unlock()
        }
    }

    fun updateSwitchingRoomLabel(label: String) {
        if (_switchingRoomLabel.value != null) {
            _switchingRoomLabel.value = label
        }
    }

    fun scanLanDevices() {
        refreshLobbyRooms()
    }

    /**
     * 前台恢复时主动核对当前系统默认网络，若后台期间漏收网络切换回调则立即清理旧局域网缓存并刷新房间信息。
     *
     * @return 是否检测到网络变化并已触发相应清理/刷新
     */
    fun reconcileActiveNetwork(): Boolean {
        val activeFp = captureActiveNetworkFingerprint()
        val action = networkTracker.reconcile(activeFp)
        if (action.isEmpty) return false
        applyNetworkTransition(action, reason = "reconcileActiveNetwork")
        return true
    }

    fun refreshLobbyRooms() {
        val targetGen = lanGeneration.get()
        var jobToCancel: Job? = null
        var newJobRef: Job? = null

        synchronized(refreshGate) {
            networkRefreshDebounceJob?.cancel()
            networkRefreshDebounceJob = null

            val existing = activeRefreshJob
            if (existing?.isActive == true) {
                if (activeRefreshGen != targetGen) {
                    jobToCancel = existing
                    pendingLobbyRefresh = false
                } else {
                    pendingLobbyRefresh = true
                    return
                }
            }

            _isScanningLan.value = true
            activeRefreshGen = targetGen
            val launched = scope.launch {
                try {
                    while (scope.isActive) {
                        val gen = synchronized(refreshGate) {
                            pendingLobbyRefresh = false
                            lanGeneration.get().also { activeRefreshGen = it }
                        }
                        val config = configStore.current
                        val localGroupId = keys?.groupId ?: ""
                        val lanJob = async {
                            val scanned = lanDiscovery.scanOpenLanDevices(
                                deviceId = config.deviceId,
                                deviceName = config.deviceName,
                                localGroupId = localGroupId,
                                udpPort = config.lanUdpPort,
                                keys = keys
                            )
                            if (isActive && lanGeneration.get() == gen) {
                                rawScannedDevices.clear()
                                for (d in scanned) {
                                    rawScannedDevices[d.deviceId] = d
                                    if (d.isSameGroup && d.wsPort > 0) {
                                        wakeInactiveLanClients(endpointFilter = d.endpoint)
                                    }
                                }
                                emitDiscoveredDevices()
                            }
                        }
                        val relayJob = async {
                            fetchRelayLobbyRoomsInternal(config)
                            if (isActive) {
                                emitLobbyRooms()
                            }
                        }

                        lanJob.await()
                        relayJob.await()

                        val shouldRepeat = synchronized(refreshGate) { pendingLobbyRefresh }
                        if (!shouldRepeat) break
                    }
                } finally {
                    var triggerPending = false
                    synchronized(refreshGate) {
                        if (activeRefreshJob === newJobRef) {
                            activeRefreshJob = null
                            activeRefreshGen = -1L
                            _isScanningLan.value = false
                            if (pendingLobbyRefresh) {
                                pendingLobbyRefresh = false
                                triggerPending = true
                            }
                        }
                    }
                    emitStatus()
                    if (triggerPending && scope.isActive) {
                        refreshLobbyRooms()
                    }
                }
            }
            newJobRef = launched
            activeRefreshJob = launched
        }

        jobToCancel?.cancel()
        emitStatus()
    }

    fun findMatchingSavedRoom(room: LobbyRoomItem): SavedRoom? {
        if (room.isCurrentRoom) return null
        val cur = configStore.current
        val currentGid = keys?.groupId ?: ""
        val candidates = cur.savedRooms.filter {
            it.syncKey.isNotBlank() && !it.groupId.equals(currentGid, ignoreCase = true)
        }
        if (candidates.isEmpty()) return null

        val targetPublicId = room.publicRoomId?.trim().orEmpty()
        if (targetPublicId.isNotBlank()) {
            val byPublicId = candidates.firstOrNull {
                !it.lastPublicRoomId.isNullOrBlank() &&
                    it.lastPublicRoomId.trim().equals(targetPublicId, ignoreCase = true)
            }
            if (byPublicId != null) return byPublicId
        }

        val targetName = room.roomName.trim()
        if (targetName.isNotBlank()) {
            val byName = candidates.firstOrNull {
                it.roomName.trim().equals(targetName, ignoreCase = true)
            }
            if (byName != null) return byName
        }

        return null
    }

    fun notifySavedRoomsChanged() {
        emitLobbyRooms()
    }

    private suspend fun fetchRelayLobbyRoomsInternal(config: AppConfig) {
        val effectiveUrl = config.effectiveRelayUrl
        if (effectiveUrl.isBlank() ||
            (!effectiveUrl.startsWith("ws://", true) && !effectiveUrl.startsWith("wss://", true))
        ) {
            synchronized(lobbyGate) { relayLobbyRooms = emptyList() }
            _relayLobbyNotice.value = null
            return
        }

        val activeRelay = relayClient
        if (activeRelay != null && activeRelay.isReady) {
            val viaConn = activeRelay.requestRoomsList()
            if (configStore.current.effectiveRelayUrl != effectiveUrl) return
            if (viaConn != null) {
                synchronized(lobbyGate) { relayLobbyRooms = viaConn }
                _relayLobbyNotice.value = null
                return
            }
        }

        val fetched = RoomLobbyClient.fetchRelayRooms(
            relayUrl = effectiveUrl,
            relayToken = config.effectiveRelayToken.ifBlank { null }
        )
        if (configStore.current.effectiveRelayUrl != effectiveUrl) return
        synchronized(lobbyGate) { relayLobbyRooms = fetched.rooms }
        _relayLobbyNotice.value = fetched.errorMessage
    }

    suspend fun checkNewRoomNameAvailable(rawName: String): Pair<Boolean, String?> {
        if (rawName.isBlank()) return Pair(false, "房间名不能为空")
        val cur = configStore.current
        val normalized = RoomNameGenerator.normalize(rawName)
        if (normalized.isBlank()) return Pair(false, "房间名不能为空")

        if (cur.roomName.trim().equals(normalized, ignoreCase = true)) {
            return Pair(false, "房间名「$normalized」已被当前房间使用，请换一个名称")
        }

        if (cur.savedRooms.any { it.roomName.trim().equals(normalized, ignoreCase = true) }) {
            return Pair(false, "「我的房间」中已存在同名房间「$normalized」，请换一个名称")
        }

        if (isRoomNameTakenInKnownOtherRooms(normalized)) {
            return Pair(false, "房间名「$normalized」已被其他房间占用，请换一个名称")
        }

        val activeRelay = relayClient
        if (activeRelay != null && activeRelay.isReady) {
            val res = activeRelay.checkRoomNameAvailable(normalized)
            if (res != null && !res.available) {
                return Pair(false, res.message ?: "房间名「$normalized」已被其他房间占用，请换一个名称")
            }
        } else if (cur.effectiveRelayUrl.isNotBlank()) {
            val fetched = RoomLobbyClient.fetchRelayRooms(cur.effectiveRelayUrl, cur.effectiveRelayToken.ifBlank { null })
            if (fetched.rooms.any { it.roomName.trim().equals(normalized, ignoreCase = true) }) {
                return Pair(false, "房间名「$normalized」已被其他房间占用，请换一个名称")
            }
        }

        return Pair(true, null)
    }

    fun pickUniqueRandomRoomName(): String {
        val used = collectUsedRoomNames(includeCurrent = true)
        repeat(32) {
            val candidate = RoomNameGenerator.generate()
            if (used.none { it.equals(candidate, ignoreCase = true) }) return candidate
        }
        return RoomNameGenerator.normalize("${RoomNameGenerator.generate()}-${(10..99).random()}")
    }

    private fun collectUsedRoomNames(includeCurrent: Boolean): Set<String> {
        val cur = configStore.current
        val used = HashSet<String>()
        if (includeCurrent && cur.roomName.isNotBlank()) used.add(cur.roomName.trim())
        if (includeCurrent) {
            for (r in cur.savedRooms) {
                if (r.roomName.isNotBlank()) used.add(r.roomName.trim())
            }
        }
        val currentRelayPublicId = relayClient?.publicRoomId
        synchronized(lobbyGate) {
            for (r in relayLobbyRooms) {
                if (!includeCurrent && !currentRelayPublicId.isNullOrBlank() &&
                    r.publicRoomId.equals(currentRelayPublicId, ignoreCase = true)
                ) continue
                if (r.roomName.isNotBlank()) used.add(r.roomName.trim())
            }
        }
        for (d in _discoveredLanDevices.value) {
            if (!includeCurrent && (d.isSameGroup || d.isConnected)) continue
            val rn = d.roomName?.trim()
            if (!rn.isNullOrBlank()) used.add(rn)
        }
        return used
    }

    private fun isRoomNameTakenInKnownOtherRooms(normalized: String): Boolean {
        return collectUsedRoomNames(includeCurrent = false).any { it.equals(normalized, ignoreCase = true) }
    }

    private fun syncAuthoritativeRoomMeta(syncedName: String, syncedVisible: Boolean?) {
        synchronized(roomMetaGate) {
            val cur = configStore.current
            val targetName = RoomNameGenerator.normalize(syncedName, cur.roomName)
            val targetVisible = syncedVisible ?: cur.roomVisibleInLobby
            if (cur.roomName == targetName && cur.roomVisibleInLobby == targetVisible) return
            configStore.save(cur.withRoomMeta(targetName, targetVisible))
        }
        emitLobbyRooms()
        refreshLobbyRooms()
    }

    fun setSyncEnabled(enabled: Boolean) {
        val cur = configStore.current
        if (cur.syncEnabled != enabled) {
            configStore.save(cur.copy(syncEnabled = enabled))
        }
        emitStatus()
    }

    suspend fun verifyLobbyRoomPassword(
        room: LobbyRoomItem,
        candidatePassword: String
    ): RoomLobbyClient.PasswordVerifyResult {
        val cfg = configStore.current
        if (room.hasRelay && !room.publicRoomId.isNullOrBlank() && cfg.effectiveRelayUrl.isNotBlank()) {
            return RoomLobbyClient.verifyRelayRoomPassword(
                relayUrl = cfg.effectiveRelayUrl,
                relayToken = cfg.effectiveRelayToken.ifBlank { null },
                expectedPublicRoomId = room.publicRoomId,
                candidatePassword = candidatePassword,
                deviceId = cfg.deviceId,
                deviceName = cfg.deviceName
            )
        }

        if (room.hasLan && !room.lanHost.isNullOrBlank() && room.lanWsPort > 0) {
            return RoomLobbyClient.verifyLanRoomPassword(
                host = room.lanHost,
                wsPort = room.lanWsPort,
                candidatePassword = candidatePassword,
                deviceId = cfg.deviceId,
                deviceName = cfg.deviceName
            )
        }

        return RoomLobbyClient.PasswordVerifyResult(false, "无法验证该房间的连接地址")
    }

    fun connectToLanDevice(device: ScannedLanDevice): String? {
        val derived = keys ?: return "请先在「配对」页连接设备"
        if (device.wsPort <= 0) return "目标设备不支持作为局域网服务端接入"
        val endpoint = device.endpoint
        val config = configStore.current

        // Switch cleanly to user's explicitly chosen LAN target
        for ((ep, client) in lanClients.entries.toList()) {
            if (ep != endpoint) {
                lanClients.remove(ep)
                client.stop()
            }
        }

        val updated = config.copy(lanHint = endpoint)
        configStore.save(updated)
        configStore.saveLastLanEndpoint(endpoint)

        val existing = lanClients[endpoint]
        if (existing != null) {
            existing.triggerImmediateReconnect()
        } else {
            ensureLanClient(endpoint, derived, updated)
        }

        emitStatus()
        emitDiscoveredDevices()
        return null
    }

    fun disconnectLanDevice(device: ScannedLanDevice) {
        val targets = lanClients.entries.filter { (ep, client) ->
            ep == device.endpoint || client.peers.any { it.deviceId == device.deviceId }
        }
        for ((ep, client) in targets) {
            lanClients.remove(ep)
            client.stop()
        }

        val cur = configStore.current
        if (cur.lanHint == device.endpoint) {
            configStore.save(cur.copy(lanHint = ""))
        }
        if (configStore.getLastLanEndpoint() == device.endpoint) {
            configStore.clearLastLanEndpoint()
        }

        emitStatus()
        emitDiscoveredDevices()
    }

    suspend fun pairWithLanDevice(
        device: ScannedLanDevice,
        onSasCodeReady: (sasCode: String, serverName: String) -> Unit
    ): Result<PairSecretsPayload> {
        if (device.wsPort <= 0) {
            return Result.failure(IllegalArgumentException("该设备不支持配对接入"))
        }
        val config = configStore.current
        return runCatching {
            val secrets = LanPairingClient.pairWithHost(
                host = device.host,
                wsPort = device.wsPort,
                localDeviceId = config.deviceId,
                localDeviceName = config.deviceName,
                onSasCodeReady = onSasCodeReady
            )
            val incomingRelayUrl = secrets.relayUrl.trim()
            val targetRoomName = secrets.roomName?.takeIf { it.isNotBlank() } ?: device.roomName
            val updated = config.withUpsertedCurrentRoom()
                .withPairingKey(
                    input = secrets.syncKey.trim(),
                    newRoomName = targetRoomName,
                    visibleInLobby = secrets.roomVisible
                )
                .copy(
                    relayEnabled = incomingRelayUrl.isNotBlank(),
                    relayUrl = incomingRelayUrl.ifBlank { config.relayUrl },
                    relayToken = secrets.relayToken.trim().ifBlank { config.relayToken },
                    lanHint = device.endpoint
                )
            val ran = runRoomSwitchExclusive("正在接入房间「${updated.roomName}」...") {
                configStore.save(updated)
                configStore.saveLastLanEndpoint(device.endpoint)
                applyConfigAndRestart(updated)
            }
            if (!ran) {
                throw IllegalStateException("正在切换房间，请稍候再试")
            }
            secrets
        }
    }

    fun startForegroundDiscoveryResponder() {
        val cfg = configStore.current
        lanDiscovery.startForegroundResponder(
            scope = scope,
            udpPort = cfg.lanUdpPort,
            getKeys = { keys },
            onSignedPeerAnnounced = { host, wsPort, _ ->
                wakeInactiveLanClients(endpointFilter = "$host:$wsPort")
            }
        ) {
            val cur = configStore.current
            LanDiscoveryClient.QuadIdentity(
                deviceId = cur.deviceId,
                deviceName = cur.deviceName,
                roomName = cur.roomName,
                roomVisibleInLobby = cur.roomVisibleInLobby
            )
        }
    }

    private fun wakeInactiveLanClients(endpointFilter: String? = null) {
        if (isSwitchingRoom) return
        if (!endpointFilter.isNullOrBlank()) {
            lanClients[endpointFilter]?.wakeIfNotReady()
            return
        }
        lanClients.values.forEach { it.wakeIfNotReady() }
    }

    fun stopForegroundDiscoveryResponder() {
        lanDiscovery.stopForegroundResponder()
    }

    fun triggerReconnectAndProbe(forceAbortPending: Boolean = true) {
        if (isSwitchingRoom) return
        relayClient?.triggerImmediateReconnect(abortInFlightHandshake = forceAbortPending)
        lanClients.values.forEach { it.triggerImmediateReconnect(abortInFlightHandshake = forceAbortPending) }
        emitStatus()
    }

    fun publishLocalCapture(captured: LocalCapturedClip, allowLocalOnlyWhenPaused: Boolean = true): Boolean {
        val config = configStore.current
        if (isSwitchingRoom) return false
        if (!config.syncEnabled) {
            if (!allowLocalOnlyWhenPaused) return false
            clipboardController.recordHandledClipSha(captured.sha256Hex)
            scope.launch { recordLocalOnlyCaptureSuspend(captured, config) }
            return true
        }
        if (keys == null) return false
        clipboardController.recordHandledClipSha(captured.sha256Hex)
        scope.launch { publishLocalCaptureSuspend(captured) }
        return true
    }

    /**
     * 清空本机未置顶剪贴板历史并清理本地最新补发缓存；按需分批向当前房间在线设备及中转站定向同步移除对应未置顶记录。
     */
    suspend fun clearUnpinnedHistorySuspend(syncToPeers: Boolean): Triple<Int, Int, Boolean> {
        val clearRes = historyStore.clearWithDeletedIds()
        val deletedIds = clearRes.deletedEventIds
        if (deletedIds.isNotEmpty()) {
            val deletedSet = deletedIds.toHashSet()
            synchronized(latestGate) {
                val curLatest = latestEnvelope
                if (curLatest != null && curLatest.eventId in deletedSet) {
                    latestEnvelope = null
                }
            }
        }

        var broadcasted = false
        if (syncToPeers && deletedIds.isNotEmpty()) {
            val deviceId = configStore.current.deviceId
            val nowMs = System.currentTimeMillis()
            for (chunk in deletedIds.chunked(ProtocolConstants.MAX_DELETE_ITEMS_BATCH_SIZE)) {
                val json = ProtocolJson.encode(
                    DeleteItemsMessage(
                        eventIds = chunk,
                        senderId = deviceId,
                        ts = nowMs
                    )
                )
                for (client in lanClients.values) {
                    if (client.isReady && client.sendControlJson(json)) {
                        broadcasted = true
                    }
                }
                val relay = relayClient
                if (relay != null && relay.isReady && relay.sendControlJson(json)) {
                    broadcasted = true
                }
            }
        }

        return Triple(deletedIds.size, clearRes.keptPinnedCount, broadcasted)
    }

    private fun handleRemoteDeleteItems(batch: DeleteItemsMessage) {
        if (batch.eventIds.isEmpty() || batch.senderId == configStore.current.deviceId) return
        scope.launch {
            val deletedIds = historyStore.deleteUnpinnedByEventIds(batch.eventIds)
            if (deletedIds.isNotEmpty()) {
                val deletedSet = deletedIds.toHashSet()
                synchronized(latestGate) {
                    val curLatest = latestEnvelope
                    if (curLatest != null && curLatest.eventId in deletedSet) {
                        latestEnvelope = null
                    }
                }
                _userNotices.tryEmit("已同步移除 ${deletedIds.size} 条被其他设备清空的记录")
            }
        }
    }

    /**
     * 删除本机指定剪贴板记录，清理未引用图片与最新补发缓存，并向当前房间内在线设备及中转站广播删除指令。
     */
    suspend fun deleteHistoryItemAndBroadcastSuspend(eventId: String): Pair<Boolean, Boolean> {
        if (eventId.isBlank()) return Pair(false, false)
        val deleted = deleteLocalHistoryByEventId(eventId)
        val msg = DeleteItemMessage(
            eventId = eventId,
            senderId = configStore.current.deviceId,
            ts = System.currentTimeMillis()
        )
        val json = ProtocolJson.encode(msg)
        var broadcasted = false
        for (client in lanClients.values) {
            if (client.isReady && client.sendControlJson(json)) {
                broadcasted = true
            }
        }
        val relay = relayClient
        if (relay != null && relay.isReady && relay.sendControlJson(json)) {
            broadcasted = true
        }
        return Pair(deleted, broadcasted)
    }

    private fun deleteLocalHistoryByEventId(eventId: String): Boolean {
        dedup.tryMarkSeen(eventId)
        synchronized(latestGate) {
            if (latestEnvelope?.eventId == eventId) {
                latestEnvelope = null
            }
        }
        return historyStore.deleteByEventId(eventId)
    }

    private fun handleRemoteDeleteItem(del: DeleteItemMessage) {
        if (del.eventId.isBlank() || del.senderId == configStore.current.deviceId) return
        scope.launch {
            if (deleteLocalHistoryByEventId(del.eventId)) {
                _userNotices.tryEmit("已同步移除 1 条被其他设备删除的记录")
            }
        }
    }

    fun getOnlineFileTargets(): List<FileTargetDevice> = buildOnlineFileTargets()

    fun sendLocalFile(
        source: LocalFileSource,
        targetDeviceId: String? = null,
        targetDeviceName: String? = null,
        onResult: ((String?) -> Unit)? = null
    ) {
        if (isSwitchingRoom) {
            onResult?.invoke("正在切换房间，请稍后再发送文件")
            return
        }
        scope.launch {
            val err = fileStreamManager.sendFile(source, targetDeviceId, targetDeviceName)
            onResult?.invoke(err)
        }
    }

    fun sendLocalFiles(
        sources: List<LocalFileSource>,
        targetDeviceId: String? = null,
        targetDeviceName: String? = null,
        onError: ((String) -> Unit)? = null
    ) {
        if (sources.isEmpty()) return
        if (isSwitchingRoom) {
            onError?.invoke("正在切换房间，请稍后再发送文件")
            return
        }
        scope.launch {
            for (source in sources) {
                if (isSwitchingRoom) {
                    onError?.invoke("正在切换房间，已中止后续文件发送")
                    break
                }
                val err = fileStreamManager.sendFile(source, targetDeviceId, targetDeviceName)
                if (err != null) onError?.invoke(err)
            }
        }
    }

    suspend fun sendLocalFileSuspend(
        source: LocalFileSource,
        targetDeviceId: String? = null,
        targetDeviceName: String? = null
    ): String? {
        if (isSwitchingRoom) return "正在切换房间，请稍后再发送文件"
        return fileStreamManager.sendFile(source, targetDeviceId, targetDeviceName)
    }

    private fun buildOnlineFileTargets(): List<FileTargetDevice> {
        val localDeviceId = configStore.current.deviceId
        val merged = LinkedHashMap<String, FileTargetDevice>()

        for ((ep, client) in lanClients) {
            if (!client.isReady) continue
            for (p in client.peers) {
                if (p.deviceId == localDeviceId) continue
                merged[p.deviceId] = FileTargetDevice(
                    deviceId = p.deviceId,
                    deviceName = p.deviceName.ifBlank { p.deviceId },
                    platform = p.platform.ifBlank { ProtocolConstants.PLATFORM_WINDOWS },
                    hasLan = true,
                    hasRelay = false
                )
            }
            if (client.peers.isEmpty()) {
                val matched = rawScannedDevices.values.firstOrNull { it.endpoint == ep && it.deviceId != localDeviceId }
                if (matched != null) {
                    merged[matched.deviceId] = FileTargetDevice(
                        deviceId = matched.deviceId,
                        deviceName = matched.deviceName.ifBlank { matched.deviceId },
                        platform = matched.platform.ifBlank { ProtocolConstants.PLATFORM_WINDOWS },
                        hasLan = true,
                        hasRelay = false
                    )
                }
            }
        }

        val relay = relayClient
        if (relay != null && relay.isReady) {
            for (p in relay.peers) {
                if (p.deviceId == localDeviceId) continue
                val name = p.deviceName.ifBlank { p.deviceId }
                val platform = p.platform.ifBlank { ProtocolConstants.PLATFORM_WINDOWS }
                val existing = merged[p.deviceId]
                if (existing != null) {
                    merged[p.deviceId] = existing.copy(
                        deviceName = if (existing.deviceName == existing.deviceId) name else existing.deviceName,
                        hasRelay = true
                    )
                } else {
                    merged[p.deviceId] = FileTargetDevice(
                        deviceId = p.deviceId,
                        deviceName = name,
                        platform = platform,
                        hasLan = false,
                        hasRelay = true
                    )
                }
            }
        }

        return merged.values.sortedWith(
            compareByDescending<FileTargetDevice> { it.hasLan }
                .thenBy { it.deviceName.lowercase() }
        )
    }

    fun pauseFileTransfer(transferId: String) {
        fileStreamManager.pauseTransfer(transferId)
    }

    suspend fun resumeFileTransfer(item: FileTransferItem): String? {
        return fileStreamManager.resumeTransfer(item)
    }

    fun cancelFileTransfer(transferId: String) {
        fileStreamManager.cancelTransfer(transferId)
    }

    fun deletePartialForFileTransfer(resumeKey: String?, uiEventId: String? = null) {
        fileStreamManager.deletePartialForRecord(resumeKey, uiEventId)
    }

    private data class DeliveryResult(
        val lanTargetCount: Int,
        val ackedLanCount: Int,
        val sentToRelay: Boolean,
        val relayPeerCount: Int
    )

    private suspend fun deliverEnvelope(envelope: EncryptedBlobEnvelope, kind: String): DeliveryResult {
        val eventId = envelope.eventId
        val readyLan = lanClients.values.filter { it.isReady }
        val lanPeerIds = linkedSetOf<String>()
        val ackWaiters = linkedMapOf<String, CompletableDeferred<Boolean>>()

        for (client in readyLan) {
            val targetIds = client.peers.map { it.deviceId }.ifEmpty { listOf("lan-host") }
            for (pid in targetIds) {
                lanPeerIds.add(pid)
                val deferred = CompletableDeferred<Boolean>()
                pendingAcks["$eventId|$pid"] = deferred
                ackWaiters[pid] = deferred
            }
            val ok = client.sendEnvelope(envelope, excludeDeviceIds = null, isBackfill = false)
            if (!ok) {
                for (pid in targetIds) {
                    pendingAcks.remove("$eventId|$pid")?.complete(false)
                }
            }
        }

        val relay = relayClient
        val relayReady = relay?.isReady == true
        val relayPeerIds = relay?.peers?.map { it.deviceId }?.toSet() ?: emptySet()
        val hasNonLanPeers = relayPeerIds.any { it !in lanPeerIds }
        var sentToRelay = false

        val shouldSendRelayNow = if (kind == ProtocolConstants.KIND_FILE) {
            relayReady && hasNonLanPeers
        } else {
            relayReady && (lanPeerIds.isEmpty() || hasNonLanPeers)
        }

        if (shouldSendRelayNow) {
            sentToRelay = relay!!.sendEnvelope(
                envelope,
                excludeDeviceIds = lanPeerIds.toList().takeIf { it.isNotEmpty() },
                isBackfill = false
            )
        }

        val ackedLanPeers = linkedSetOf<String>()
        if (ackWaiters.isNotEmpty()) {
            val timeoutMs = when (kind) {
                ProtocolConstants.KIND_FILE -> ProtocolConstants.LAN_ACK_FALLBACK_FILE_TIMEOUT_MS
                ProtocolConstants.KIND_IMAGE -> ProtocolConstants.LAN_ACK_FALLBACK_IMAGE_TIMEOUT_MS
                else -> ProtocolConstants.LAN_ACK_FALLBACK_TEXT_TIMEOUT_MS
            }
            withTimeoutOrNull(timeoutMs) {
                for ((_, waiter) in ackWaiters) {
                    waiter.await()
                }
            }
            for ((pid, waiter) in ackWaiters) {
                pendingAcks.remove("$eventId|$pid")
                if (waiter.isCompleted && runCatching { waiter.getCompleted() }.getOrDefault(false)) {
                    ackedLanPeers.add(pid)
                }
            }

            val failedLan = lanPeerIds.filter { it !in ackedLanPeers }
            if (failedLan.isNotEmpty() && relay?.isReady == true) {
                val fallbackOk = relay.sendEnvelope(
                    envelope,
                    excludeDeviceIds = ackedLanPeers.toList().takeIf { it.isNotEmpty() },
                    isBackfill = false
                )
                sentToRelay = sentToRelay || fallbackOk
            }
        }

        return DeliveryResult(readyLan.size, ackedLanPeers.size, sentToRelay, relayPeerIds.size)
    }

    /**
     * 暂停剪贴板同步时仅将本机复制内容记录到本地历史，不加密发网也不更新 latestEnvelope，避免恢复后补发外泄。
     */
    private fun recordLocalOnlyCaptureSuspend(captured: LocalCapturedClip, config: AppConfig) {
        val nowMs = System.currentTimeMillis()
        val eventId = EventIdGenerator.next(nowMs)
        val payload = if (captured.kind == ProtocolConstants.KIND_IMAGE) {
            ClipboardPayload.createImage(eventId, config.deviceId, config.deviceName, nowMs, captured.mime, captured.data)
        } else {
            ClipboardPayload.createRichText(
                eventId = eventId,
                senderId = config.deviceId,
                senderName = config.deviceName,
                ts = nowMs,
                plainText = captured.text ?: "",
                html = captured.html,
                rtf = captured.rtf
            )
        }

        dedup.tryMarkSeen(eventId)
        val savedFile = if (payload.kind == ProtocolConstants.KIND_IMAGE) {
            historyStore.saveImageFile(eventId, payload.mime, payload.data)
        } else null

        val rich = if (payload.kind == ProtocolConstants.KIND_TEXT) payload.getRichText() else null
        val preview = if (payload.kind == ProtocolConstants.KIND_IMAGE) {
            "[图片 ${payload.data.size / 1024} KB]"
        } else {
            collapsePreview(rich?.text.orEmpty())
        }
        val contentSha = if (payload.kind == ProtocolConstants.KIND_IMAGE) {
            payload.sha256Hex
        } else {
            SyncCrypto.sha256Hex(rich?.text.orEmpty())
        }

        historyStore.add(
            SyncHistoryItem(
                eventId = eventId,
                timeMillis = nowMs,
                isIncoming = false,
                kind = payload.kind,
                mime = payload.mime,
                senderName = config.deviceName,
                previewText = preview,
                fullText = rich?.text,
                imageFilePath = savedFile?.absolutePath,
                byteSize = payload.data.size,
                transportLabel = "本地",
                statusLabel = "仅本机",
                htmlContent = rich?.html,
                rtfContent = rich?.rtf,
                contentSha = contentSha
            )
        )
    }

    private suspend fun publishLocalCaptureSuspend(captured: LocalCapturedClip) {
        val config = configStore.current
        if (!config.syncEnabled) {
            recordLocalOnlyCaptureSuspend(captured, config)
            return
        }
        val derived = keys ?: return

        val nowMs = System.currentTimeMillis()
        val eventId = EventIdGenerator.next(nowMs)
        val payload = if (captured.kind == ProtocolConstants.KIND_IMAGE) {
            ClipboardPayload.createImage(eventId, config.deviceId, config.deviceName, nowMs, captured.mime, captured.data)
        } else {
            ClipboardPayload.createRichText(
                eventId = eventId,
                senderId = config.deviceId,
                senderName = config.deviceName,
                ts = nowMs,
                plainText = captured.text ?: "",
                html = captured.html,
                rtf = captured.rtf
            )
        }

        dedup.tryMarkSeen(eventId)
        val envelope = SyncCrypto.encryptPayload(derived, payload)
        updateLatestEnvelope(envelope)

        val savedFile = if (payload.kind == ProtocolConstants.KIND_IMAGE) {
            historyStore.saveImageFile(eventId, payload.mime, payload.data)
        } else null

        val rich = if (payload.kind == ProtocolConstants.KIND_TEXT) payload.getRichText() else null
        val preview = if (payload.kind == ProtocolConstants.KIND_IMAGE) {
            "[图片 ${payload.data.size / 1024} KB]"
        } else {
            collapsePreview(rich?.text.orEmpty())
        }
        val contentSha = if (payload.kind == ProtocolConstants.KIND_IMAGE) {
            payload.sha256Hex
        } else {
            SyncCrypto.sha256Hex(rich?.text.orEmpty())
        }

        historyStore.add(
            SyncHistoryItem(
                eventId = eventId,
                timeMillis = nowMs,
                isIncoming = false,
                kind = payload.kind,
                mime = payload.mime,
                senderName = config.deviceName,
                previewText = preview,
                fullText = rich?.text,
                imageFilePath = savedFile?.absolutePath,
                byteSize = payload.data.size,
                transportLabel = "发送中",
                statusLabel = "发送中",
                htmlContent = rich?.html,
                rtfContent = rich?.rtf,
                contentSha = contentSha
            )
        )

        val delivery = deliverEnvelope(envelope, payload.kind)
        val isStillLatest = synchronized(latestGate) { latestEnvelope?.eventId == eventId }
        when {
            delivery.ackedLanCount > 0 && delivery.sentToRelay ->
                historyStore.updateStatus(eventId, "局域网", "已同步")
            delivery.ackedLanCount > 0 ->
                historyStore.updateStatus(eventId, "局域网", "已同步")
            delivery.sentToRelay && delivery.relayPeerCount > 0 ->
                historyStore.updateStatus(eventId, "中转", "已同步")
            delivery.sentToRelay ->
                if (isStillLatest) {
                    historyStore.updateStatus(eventId, "中转", "待补发", isError = false, isPendingBackfill = true)
                } else {
                    historyStore.updateStatus(eventId, "中转", "未同步", isError = true)
                }
            else ->
                if (isStillLatest) {
                    historyStore.updateStatus(eventId, "离线", "待补发", isError = false, isPendingBackfill = true)
                } else {
                    historyStore.updateStatus(eventId, "离线", "未同步", isError = true)
                }
        }
    }

    private fun emitDiscoveredDevices() {
        val localGroupId = keys?.groupId ?: ""
        val relayPeerIds = relayClient?.peers?.mapTo(HashSet()) { it.deviceId }.orEmpty()
        val connectedByDeviceId = HashMap<String, Pair<String, PeerInfo>>()
        for ((ep, client) in lanClients) {
            if (!client.isReady) continue
            for (p in client.peers) {
                connectedByDeviceId[p.deviceId] = Pair(ep, p)
            }
        }

        val merged = LinkedHashMap<String, ScannedLanDevice>()
        for ((id, dev) in rawScannedDevices) {
            val isConnected = connectedByDeviceId.containsKey(id) ||
                lanClients[dev.endpoint]?.isReady == true
            val sameGroup = dev.isSameGroup ||
                relayPeerIds.contains(id) ||
                (localGroupId.isNotBlank() && dev.groupId.equals(localGroupId, ignoreCase = true))
            merged[id] = dev.copy(isSameGroup = sameGroup || isConnected, isConnected = isConnected)
        }

        for ((id, pair) in connectedByDeviceId) {
            val (ep, info) = pair
            if (!merged.containsKey(id)) {
                val hostPart = ep.substringBefore(':')
                val portPart = ep.substringAfter(':', "19527").toIntOrNull() ?: ProtocolConstants.DEFAULT_LAN_WS_PORT
                merged[id] = ScannedLanDevice(
                    deviceId = id,
                    deviceName = info.deviceName.ifBlank { id },
                    platform = info.platform,
                    host = hostPart,
                    wsPort = portPart,
                    groupId = localGroupId,
                    isSameGroup = true,
                    isConnected = true
                )
            }
        }

        _discoveredLanDevices.value = merged.values
            .filter { it.wsPort > 0 || it.isConnected }
            .sortedWith(
                compareByDescending<ScannedLanDevice> { it.isConnected }
                    .thenByDescending { it.isSameGroup }
                    .thenBy { it.deviceName.lowercase() }
            )
        emitLobbyRooms()
    }

    private fun emitLobbyRooms() {
        val currentRelayPublicId = relayClient?.publicRoomId
        val relayPeerIds = relayClient?.peers?.mapTo(HashSet()) { it.deviceId }.orEmpty()
        val relaySnapshot = synchronized(lobbyGate) { relayLobbyRooms.toList() }
        val lanSnapshot = _discoveredLanDevices.value
        val savedRooms = configStore.current.savedRooms
        val currentGid = keys?.groupId ?: ""

        fun isRemembered(publicRoomId: String?, roomName: String?): Boolean {
            for (s in savedRooms) {
                if (s.syncKey.isBlank() || s.groupId.equals(currentGid, ignoreCase = true)) continue
                if (!publicRoomId.isNullOrBlank() && !s.lastPublicRoomId.isNullOrBlank() &&
                    s.lastPublicRoomId.trim().equals(publicRoomId.trim(), ignoreCase = true)
                ) return true
                if (!roomName.isNullOrBlank() && s.roomName.trim().equals(roomName.trim(), ignoreCase = true)) {
                    return true
                }
            }
            return false
        }

        fun isSameRoomLanHost(d: ScannedLanDevice): Boolean =
            d.isConnected || d.isSameGroup || relayPeerIds.contains(d.deviceId)

        val result = ArrayList<LobbyRoomItem>()
        val mergedLanDeviceIds = HashSet<String>()
        for (r in relaySnapshot) {
            val isCurrent = !currentRelayPublicId.isNullOrBlank() &&
                r.publicRoomId.equals(currentRelayPublicId, ignoreCase = true)
            val displayName = r.roomName.ifBlank { "未命名房间" }

            val matchedLan = if (isCurrent) {
                lanSnapshot
                    .filter { it.wsPort > 0 && isSameRoomLanHost(it) }
                    .sortedByDescending { it.isConnected }
                    .firstOrNull()
            } else {
                lanSnapshot.firstOrNull {
                    it.wsPort > 0 &&
                        !isSameRoomLanHost(it) &&
                        !mergedLanDeviceIds.contains(it.deviceId) &&
                        !it.roomName.isNullOrBlank() &&
                        it.roomName.trim().equals(displayName.trim(), ignoreCase = true)
                }
            }
            if (matchedLan != null) {
                mergedLanDeviceIds.add(matchedLan.deviceId)
            }

            result.add(
                LobbyRoomItem(
                    roomKey = "relay:${r.publicRoomId}",
                    roomName = displayName,
                    publicRoomId = r.publicRoomId,
                    peerCount = r.peerCount.coerceAtLeast(1),
                    hasLan = matchedLan != null,
                    hasRelay = true,
                    isCurrentRoom = isCurrent,
                    lanHost = matchedLan?.host,
                    lanWsPort = matchedLan?.wsPort ?: 0,
                    lanDeviceId = matchedLan?.deviceId,
                    lanDeviceName = matchedLan?.deviceName,
                    isLanConnected = matchedLan?.isConnected == true,
                    isRememberedRoom = !isCurrent && isRemembered(r.publicRoomId, displayName)
                )
            )
        }

        val hasCurrentRelay = result.any { it.isCurrentRoom }
        for (host in lanSnapshot) {
            if (host.wsPort <= 0) continue
            if (mergedLanDeviceIds.contains(host.deviceId)) continue
            val isSameRoom = isSameRoomLanHost(host)
            if (isSameRoom && hasCurrentRelay) continue

            val name = host.roomName?.takeIf { it.isNotBlank() } ?: "${host.deviceName} 的房间"
            if (!isSameRoom && result.any { !it.isCurrentRoom && it.roomName.trim().equals(name.trim(), ignoreCase = true) }) {
                continue
            }
            result.add(
                LobbyRoomItem(
                    roomKey = "lan:${host.deviceId}",
                    roomName = name,
                    publicRoomId = host.publicRoomId,
                    peerCount = host.peerCount.coerceAtLeast(1),
                    hasLan = true,
                    hasRelay = false,
                    isCurrentRoom = isSameRoom,
                    lanHost = host.host,
                    lanWsPort = host.wsPort,
                    lanDeviceId = host.deviceId,
                    lanDeviceName = host.deviceName,
                    isLanConnected = host.isConnected,
                    isRememberedRoom = !isSameRoom && isRemembered(host.publicRoomId, name)
                )
            )
        }

        _lobbyRooms.value = result.sortedWith(
            compareByDescending<LobbyRoomItem> { it.isCurrentRoom }
                .thenByDescending { it.hasLan }
                .thenByDescending { it.peerCount }
                .thenBy { it.roomName.lowercase() }
        )
    }

    private fun ensureLanClient(hostPort: String, derived: DerivedKeys, config: AppConfig) {
        val trimmed = hostPort.trim()
        if (trimmed.isEmpty() || lanClients.containsKey(trimmed)) return
        val wsUrl = RelayUrlNormalizer.normalizeLanWsUrl(trimmed).getOrElse { err ->
            AppLogger.warn("SyncEngine", "Ignoring invalid LAN endpoint '$trimmed': ${err.message}")
            return
        }
        val client = createManagedClient(wsUrl, derived, config, isLanDirect = true)
        if (lanClients.putIfAbsent(trimmed, client) == null) {
            client.start()
        } else {
            client.stop()
        }
    }

    private fun createManagedClient(
        endpointUrl: String,
        derived: DerivedKeys,
        config: AppConfig,
        isLanDirect: Boolean
    ): ManagedWsClient {
        val channelId = if (isLanDirect) "lan:$endpointUrl" else "relay"
        val transportLabel = if (isLanDirect) "局域网" else "中转"
        lateinit var client: ManagedWsClient
        client = ManagedWsClient(
            endpointUrl = endpointUrl,
            keys = derived,
            deviceId = config.deviceId,
            deviceName = config.deviceName,
            isLanDirect = isLanDirect,
            relayToken = if (isLanDirect) null else config.effectiveRelayToken.ifBlank { null },
            getLatestLocalMeta = {
                synchronized(latestGate) { Pair(latestEnvelope?.eventId, latestEnvelope?.ts ?: 0L) }
            },
            onStateChanged = { state, _ ->
                if (!isLanDirect && (state == WsClientState.AuthFailed || state == WsClientState.Reconnecting)) {
                    initialConnectDeferred?.complete(Unit)
                }
                emitStatus()
                emitDiscoveredDevices()
            },
            onPeersChanged = { peers ->
                if (!isLanDirect) {
                    fileStreamManager.onRelayPeersUpdated(peers)
                    if (peers.isNotEmpty()) wakeInactiveLanClients()
                }
                emitStatus()
                emitDiscoveredDevices()
            },
            onAuthenticated = { authOk ->
                if (!isLanDirect) {
                    if (authOk.peers.isNotEmpty()) wakeInactiveLanClients()
                    if (!authOk.publicRoomId.isNullOrBlank()) {
                        val cur = configStore.current
                        val next = cur.withCurrentRoomPublicId(authOk.publicRoomId)
                        if (next !== cur) configStore.save(next)
                    }
                    if (!authOk.roomName.isNullOrBlank() || authOk.roomVisible != null) {
                        syncAuthoritativeRoomMeta(
                            authOk.roomName?.takeIf { it.isNotBlank() } ?: configStore.current.roomName,
                            authOk.roomVisible
                        )
                    }
                    initialConnectDeferred?.complete(Unit)
                    p2pManager.prewarmStunServers()
                    refreshLobbyRooms()
                }
                handleAuthenticated(client, authOk, config, isLanDirect, transportLabel)
            },
            onEnvelopeReceived = { env ->
                handleIncomingEnvelope(env, transportLabel) { ackJson ->
                    client.sendControlJson(ackJson)
                }
            },
            onAckReceived = { ack -> handleAck(ack, transportLabel) },
            onSessionDisconnected = { fileStreamManager.onChannelDisconnected(channelId) },
            onFileOfferReceived = { offer ->
                val ch = StreamTransportChannel(
                    channelId = channelId,
                    transportLabel = transportLabel,
                    kind = if (isLanDirect) StreamTransportKind.LAN else StreamTransportKind.RELAY,
                    peerIds = client.peers.map { it.deviceId },
                    sendText = { txt -> client.sendControlJson(txt) },
                    sendBinary = { bin -> client.sendBinaryWithBackpressure(bin) }
                )
                fileStreamManager.handleIncomingOffer(offer, ch)
            },
            onFileChunkReceived = { frame -> fileStreamManager.handleIncomingChunk(frame) },
            onFileDoneReceived = { done -> fileStreamManager.handleIncomingDone(done) },
            onFileAckReceived = { ack -> fileStreamManager.handleIncomingAck(ack, channelId) },
            onFileCancelReceived = { cancel -> fileStreamManager.handleIncomingCancel(cancel) },
            getRoomMeta = if (isLanDirect) null else {
                {
                    val cur = configStore.current
                    Pair(cur.roomName, cur.roomVisibleInLobby)
                }
            },
            onRoomMetaSynced = if (isLanDirect) { _, _ -> } else { syncedName, syncedVisible ->
                syncAuthoritativeRoomMeta(syncedName, syncedVisible)
            },
            onDeleteItemReceived = { del -> handleRemoteDeleteItem(del) },
            onDeleteItemsReceived = { batch -> handleRemoteDeleteItems(batch) },
            getCapabilities = if (isLanDirect) null else {
                {
                    if (p2pManager.canAdvertiseP2p) listOf(ProtocolConstants.CAPABILITY_P2P_V1) else null
                }
            },
            onP2pSignalReceived = if (isLanDirect) { _ -> } else { sig -> p2pManager.handleIncomingSignal(sig) }
        )
        return client
    }

    private fun resolveActiveStunServers(): List<String> {
        val cfg = configStore.current
        return P2pDataChannelCodec.resolveStunServers(
            customRaw = cfg.customStunServers,
            relayUrl = cfg.effectiveRelayUrl,
            relayStunPort = relayClient?.advertisedStunPort
        )
    }

    private fun relayPeerSupportsP2p(peerId: String): Boolean {
        val peers = relayClient?.peers ?: return false
        return peers.any { it.deviceId == peerId && it.supportsCapability(ProtocolConstants.CAPABILITY_P2P_V1) }
    }

    private fun getLanStreamChannels(): List<StreamTransportChannel> {
        val channels = ArrayList<StreamTransportChannel>()
        for ((ep, client) in lanClients) {
            if (!client.isReady) continue
            val wsUrl = RelayUrlNormalizer.normalizeLanWsUrl(ep).getOrElse {
                if (ep.startsWith("ws://") || ep.startsWith("wss://")) ep else "ws://$ep/ws"
            }
            val peerIds = client.peers.map { it.deviceId }.ifEmpty { listOf("lan-host") }
            channels.add(
                StreamTransportChannel(
                    channelId = "lan:$wsUrl",
                    transportLabel = "局域网",
                    kind = StreamTransportKind.LAN,
                    peerIds = peerIds,
                    sendText = { txt -> client.sendControlJson(txt) },
                    sendBinary = { bin -> client.sendBinaryWithBackpressure(bin) }
                )
            )
        }
        return channels
    }

    private fun getRelayStreamChannel(): StreamTransportChannel? {
        val relay = relayClient ?: return null
        if (!relay.isReady) return null
        return StreamTransportChannel(
            channelId = "relay",
            transportLabel = "中转",
            kind = StreamTransportKind.RELAY,
            peerIds = relay.peers.map { it.deviceId },
            sendText = { txt -> relay.sendControlJson(txt) },
            sendBinary = { bin -> relay.sendBinaryWithBackpressure(bin) }
        )
    }

    private fun handleAuthenticated(
        client: ManagedWsClient,
        authOk: AuthOkMessage,
        config: AppConfig,
        isLanDirect: Boolean,
        transportLabel: String
    ) {
        if (!configStore.current.syncEnabled) return

        val remoteLatest = authOk.latestMeta
        val localLatest = synchronized(latestGate) { latestEnvelope }

        // Latest-1 reconnect backfill rule
        if (remoteLatest != null &&
            remoteLatest.senderId != config.deviceId &&
            !dedup.hasSeen(remoteLatest.eventId) &&
            (localLatest == null || remoteLatest.ts > localLatest.ts)
        ) {
            client.sendControlJson(ProtocolJson.encode(PullLatestMessage(eventId = remoteLatest.eventId)))
            return
        }

        // Push local latest copy made while offline (within 30 min)
        if (configStore.current.syncEnabled &&
            localLatest != null &&
            localLatest.senderId == config.deviceId &&
            (remoteLatest == null || localLatest.ts > remoteLatest.ts)
        ) {
            if (System.currentTimeMillis() - localLatest.ts <= 30 * 60 * 1000L) {
                if (client.sendEnvelope(localLatest, excludeDeviceIds = null, isBackfill = false)) {
                    val hasOnlinePeer = isLanDirect || authOk.peers.isNotEmpty()
                    if (hasOnlinePeer) {
                        historyStore.resolvePendingBackfill(
                            eventId = localLatest.eventId,
                            transportLabel = transportLabel,
                            statusLabel = "已同步",
                            isError = false,
                            keepPendingBackfill = false
                        )
                    } else {
                        historyStore.resolvePendingBackfill(
                            eventId = localLatest.eventId,
                            transportLabel = "中转",
                            statusLabel = "待补发",
                            isError = false,
                            keepPendingBackfill = true
                        )
                    }
                }
            } else {
                historyStore.resolvePendingBackfill(
                    eventId = localLatest.eventId,
                    transportLabel = null,
                    statusLabel = "未同步",
                    isError = true,
                    keepPendingBackfill = false
                )
            }
        }
    }

    private fun handleIncomingEnvelope(
        envelope: EncryptedBlobEnvelope,
        transportLabel: String,
        sendAckJson: (String) -> Boolean
    ) {
        val config = configStore.current
        val derived = keys ?: return
        val isFile = envelope.kind == ProtocolConstants.KIND_FILE
        if (!isFile && !config.syncEnabled) return
        if (envelope.senderId == config.deviceId) return
        if (!dedup.tryMarkSeen(envelope.eventId)) return

        try {
            val payload = SyncCrypto.decryptEnvelope(derived, envelope)

            sendAckJson(
                ProtocolJson.encode(
                    AckMessage(eventId = payload.eventId, receiverId = config.deviceId, ts = System.currentTimeMillis())
                )
            )

            if (payload.kind == ProtocolConstants.KIND_FILE) {
                val (savedName, savedUri) = fileTransferStore.saveIncomingFile(payload.fileName, payload.mime, payload.data)
                fileTransferStore.add(
                    FileTransferItem(
                        eventId = payload.eventId,
                        timeMillis = System.currentTimeMillis(),
                        isIncoming = true,
                        fileName = savedName,
                        mime = payload.mime,
                        senderName = payload.senderName,
                        localUri = savedUri,
                        byteSize = payload.data.size.toLong(),
                        transportLabel = transportLabel,
                        statusLabel = "已存至 Download/ClipSync"
                    )
                )
                fileNotifier.showFileReceived(
                    transferId = payload.eventId,
                    fileName = savedName,
                    senderName = payload.senderName,
                    totalBytes = payload.data.size.toLong(),
                    mime = payload.mime,
                    localUri = savedUri
                )
                _userNotices.tryEmit("已收到文件：$savedName (${FileTransferStore.formatSize(payload.data.size.toLong())})")
                return
            }

            updateLatestEnvelope(envelope)
            val savedFile = clipboardController.applyRemotePayload(payload)
            val rich = if (payload.kind == ProtocolConstants.KIND_TEXT) payload.getRichText() else null
            val preview = if (payload.kind == ProtocolConstants.KIND_IMAGE) {
                "[图片 ${payload.data.size / 1024} KB]"
            } else {
                collapsePreview(rich?.text.orEmpty())
            }
            val contentSha = if (payload.kind == ProtocolConstants.KIND_IMAGE) {
                payload.sha256Hex
            } else {
                SyncCrypto.sha256Hex(rich?.text.orEmpty())
            }

            historyStore.add(
                SyncHistoryItem(
                    eventId = payload.eventId,
                    timeMillis = System.currentTimeMillis(),
                    isIncoming = true,
                    kind = payload.kind,
                    mime = payload.mime,
                    senderName = payload.senderName,
                    previewText = preview,
                    fullText = rich?.text,
                    imageFilePath = savedFile?.absolutePath,
                    byteSize = payload.data.size,
                    transportLabel = transportLabel,
                    statusLabel = "已同步",
                    htmlContent = rich?.html,
                    rtfContent = rich?.rtf,
                    contentSha = contentSha
                )
            )
        } catch (t: Throwable) {
            AppLogger.error("SyncEngine", "Incoming envelope failed (event=${envelope.eventId}, kind=${envelope.kind}, transport=$transportLabel)", t)
            if (isFile) {
                fileTransferStore.add(
                    FileTransferItem(
                        eventId = envelope.eventId,
                        timeMillis = System.currentTimeMillis(),
                        isIncoming = true,
                        fileName = "接收文件失败",
                        mime = "",
                        senderName = envelope.senderId,
                        localUri = "",
                        byteSize = envelope.ciphertextAndTag.size.toLong(),
                        transportLabel = transportLabel,
                        statusLabel = "失败: ${t.message}",
                        isError = true
                    )
                )
                return
            }

            historyStore.add(
                SyncHistoryItem(
                    eventId = envelope.eventId,
                    timeMillis = System.currentTimeMillis(),
                    isIncoming = true,
                    kind = envelope.kind,
                    mime = "",
                    senderName = envelope.senderId,
                    previewText = "解密/校验失败: ${t.message}",
                    fullText = null,
                    imageFilePath = null,
                    byteSize = envelope.ciphertextAndTag.size,
                    transportLabel = transportLabel,
                    statusLabel = "失败",
                    isError = true
                )
            )
        }
    }

    private fun handleAck(ack: AckMessage, transportLabel: String) {
        pendingAcks.remove("${ack.eventId}|${ack.receiverId}")?.complete(true)
        pendingAcks.remove("${ack.eventId}|lan-host")?.complete(true)
        historyStore.resolvePendingBackfill(
            eventId = ack.eventId,
            transportLabel = transportLabel,
            statusLabel = "已同步",
            isError = false,
            keepPendingBackfill = false
        )
    }

    private fun formatPeerNames(peers: List<PeerInfo>): String {
        if (peers.isEmpty()) return ""
        val names = peers.map { it.deviceName.ifBlank { it.deviceId } }
        return if (names.size <= 2) names.joinToString("、") else "${names[0]}、${names[1]} 等 ${names.size} 台"
    }

    private fun computeRelayStatus(
        relay: ManagedWsClient?,
        effectiveRelayUrl: String
    ): Triple<RelayStatusLevel, String, String> {
        if (relay == null) {
            return Triple(RelayStatusLevel.Disabled, "未开启", "未开启跨网中转（仅局域网直连）")
        }
        val err = relay.lastError.trim()
        val peers = relay.peers
        val peerCount = peers.size
        val names = formatPeerNames(peers)
        return when (relay.state) {
            WsClientState.Ready -> Triple(
                RelayStatusLevel.Connected,
                if (peerCount > 0) "已连接 · ${peerCount}台" else "已连接",
                if (peerCount > 0) "已连上中转服务（在线：$names）"
                else "已连接中转站，暂无同组设备在线。请在「配对」页确认各端配对口令一致。"
            )
            WsClientState.AuthFailed -> Triple(
                RelayStatusLevel.Error,
                "认证失败",
                if (err.isBlank()) "中转认证失败，请检查访问令牌或允许组配置" else "中转认证失败：$err"
            )
            WsClientState.Authenticating -> Triple(
                RelayStatusLevel.Connecting,
                "认证中...",
                "已连通中转端口，正在验证身份..."
            )
            WsClientState.Connecting -> if (err.isBlank()) {
                Triple(RelayStatusLevel.Connecting, "连接中...", "正在连接 $effectiveRelayUrl ...")
            } else {
                Triple(RelayStatusLevel.Error, "连接失败", "连接失败：$err（自动重连中）")
            }
            else -> Triple(
                RelayStatusLevel.Error,
                "连接失败",
                if (err.isBlank()) "中转连接断开，正在自动重连..." else "连接失败：$err（自动重连中）"
            )
        }
    }

    private fun emitStatus() {
        val config = configStore.current
        val derived = keys
        if (derived == null) {
            _status.value = SyncStatusSnapshot(StatusLevel.Unconfigured, "尚未配对", "请扫码、输入配对口令或选择局域网设备", "")
            return
        }

        val readyLan = lanClients.values.filter { it.isReady }
        val relay = relayClient
        val relayPeers = relay?.peers ?: emptyList()
        val onlineTargets = buildOnlineFileTargets()
        val (relayLevel, relayBadge, relayDetail) = computeRelayStatus(relay, config.effectiveRelayUrl)

        if (!config.syncEnabled) {
            _status.value = SyncStatusSnapshot(
                StatusLevel.Paused, "剪贴板已暂停", "仅传文件，点击恢复开启剪贴板", derived.groupId,
                relayLevel, relayBadge, relayDetail, relayPeers, onlineTargets
            )
            return
        }

        if (relay?.state == WsClientState.AuthFailed) {
            _status.value = SyncStatusSnapshot(
                StatusLevel.Error, "中转认证失败", relay.lastError, derived.groupId,
                relayLevel, relayBadge, relayDetail, relayPeers, onlineTargets
            )
            return
        }

        val remoteOnlineCount = if (onlineTargets.isNotEmpty()) {
            onlineTargets.size
        } else if (readyLan.isNotEmpty()) {
            1
        } else {
            0
        }
        val roomOnlineCount = 1 + remoteOnlineCount

        if (readyLan.isNotEmpty()) {
            val detail = when (relayLevel) {
                RelayStatusLevel.Connected -> "局域网直连中 · 中转已连接"
                RelayStatusLevel.Connecting -> "局域网直连中 · 中转连接中..."
                RelayStatusLevel.Error -> "局域网直连中 · 中转连接失败"
                RelayStatusLevel.Disabled -> "同局域网零外网流量直连中"
            }
            _status.value = SyncStatusSnapshot(
                StatusLevel.LanDirect,
                "房间在线 ${roomOnlineCount} 台",
                detail,
                derived.groupId,
                relayLevel,
                relayBadge,
                relayDetail,
                relayPeers,
                onlineTargets
            )
            return
        }

        if (relay != null) {
            if (relay.isReady) {
                val count = relayPeers.size
                val names = formatPeerNames(relayPeers)
                _status.value = SyncStatusSnapshot(
                    StatusLevel.RelayOnline,
                    "房间在线 ${roomOnlineCount} 台",
                    if (count > 0) "已通过中转连接：$names" else "已连接中转站，等待电脑端上线",
                    derived.groupId,
                    relayLevel,
                    relayBadge,
                    relayDetail,
                    relayPeers,
                    onlineTargets
                )
            } else {
                _status.value = SyncStatusSnapshot(
                    if (relayLevel == RelayStatusLevel.Error) StatusLevel.Error else StatusLevel.Connecting,
                    if (relayLevel == RelayStatusLevel.Error) "中转连接失败" else "中转连接中...",
                    relay.lastError.ifBlank { "正在连接中转服务..." },
                    derived.groupId,
                    relayLevel,
                    relayBadge,
                    relayDetail,
                    relayPeers,
                    onlineTargets
                )
            }
            return
        }

        if (_isScanningLan.value) {
            _status.value = SyncStatusSnapshot(
                StatusLevel.Connecting,
                "扫描局域网中...",
                "正在扫描同局域网设备",
                derived.groupId
            )
            return
        }

        if (lanClients.isNotEmpty()) {
            if (!isOnWifi()) {
                _status.value = SyncStatusSnapshot(
                    StatusLevel.Idle,
                    "未连接",
                    "当前未连接 Wi-Fi，可在设置中开启跨网中转",
                    derived.groupId
                )
            } else {
                _status.value = SyncStatusSnapshot(
                    StatusLevel.Connecting,
                    "重连中...",
                    "正在连接上次选择的电脑，也可到「配对」页切换设备",
                    derived.groupId
                )
            }
            return
        }

        if (!isOnWifi()) {
            _status.value = SyncStatusSnapshot(
                StatusLevel.Idle,
                "未连接",
                "当前未连接 Wi-Fi，可在设置中开启跨网中转",
                derived.groupId
            )
            return
        }

        val discoveredCount = rawScannedDevices.size
        _status.value = SyncStatusSnapshot(
            StatusLevel.Idle,
            if (discoveredCount > 0) "未连接" else "局域网待机",
            if (discoveredCount > 0) {
                "已发现 $discoveredCount 台局域网设备，请在「配对」页选择连接"
            } else {
                "当前未连接电脑，可在「配对」页扫描并选择设备"
            },
            derived.groupId
        )
    }

    private fun isOnWifi(): Boolean {
        return runCatching {
            val active = connectivityManager.activeNetwork ?: return false
            val caps = connectivityManager.getNetworkCapabilities(active) ?: return false
            caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI)
        }.getOrDefault(false)
    }

    private fun updateLatestEnvelope(env: EncryptedBlobEnvelope) {
        val updated = synchronized(latestGate) {
            if (latestEnvelope == null || env.ts >= latestEnvelope!!.ts) {
                latestEnvelope = env
                true
            } else {
                false
            }
        }
        if (updated) {
            historyStore.supersedePendingBackfill(exceptEventId = env.eventId)
        }
    }

    private fun buildNetworkFingerprint(
        handle: Long,
        caps: NetworkCapabilities?,
        lp: LinkProperties?
    ): NetworkFingerprint {
        val isWifi = caps?.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) == true
        val isEthernet = caps?.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET) == true
        val ipv4Cidrs = linkedSetOf<String>()
        if (lp != null) {
            for (la in lp.linkAddresses) {
                val addr = la.address
                if (addr is Inet4Address && !addr.isLoopbackAddress) {
                    val host = addr.hostAddress
                    if (!host.isNullOrBlank()) {
                        ipv4Cidrs.add("$host/${la.prefixLength}")
                    }
                }
            }
        }
        return NetworkFingerprint(
            networkHandle = handle,
            isWifi = isWifi,
            isEthernet = isEthernet,
            transportKnown = caps != null,
            interfaceName = lp?.interfaceName?.takeIf { it.isNotBlank() },
            ipv4Cidrs = ipv4Cidrs
        )
    }

    private fun captureActiveNetworkFingerprint(): NetworkFingerprint? {
        return runCatching {
            val active = connectivityManager.activeNetwork ?: return null
            val handle = active.networkHandle
            val caps = connectivityManager.getNetworkCapabilities(active)
            val lp = connectivityManager.getLinkProperties(active)
            if (caps != null) networkCapsCache[handle] = caps
            if (lp != null) networkLinkCache[handle] = lp
            buildNetworkFingerprint(handle, caps, lp)
        }.getOrNull()
    }

    private fun applyNetworkTransition(action: NetworkTransitionAction, reason: String) {
        if (action.isEmpty) return
        AppLogger.info(
            "SyncEngine",
            "Network transition [$reason]: clearLan=${action.clearLanDiscovery}, resetLan=${action.resetLanClients}, " +
                "resetRelay=${action.resetRelayClient}, wakeRelay=${action.wakeRelayClient}, " +
                "refresh=${action.scheduleLobbyRefresh}, cancelRefresh=${action.cancelScheduledRefresh}"
        )

        var staleJobToCancel: Job? = null
        if (action.clearLanDiscovery) {
            lanGeneration.incrementAndGet()
            rawScannedDevices.clear()
        }
        if (action.resetRelayClient || action.resetLanClients) {
            p2pManager.invalidateAll("network_transition:$reason")
        }
        if (action.cancelScheduledRefresh) {
            synchronized(refreshGate) {
                networkRefreshDebounceJob?.cancel()
                networkRefreshDebounceJob = null
                pendingLobbyRefresh = false
                if (activeRefreshGen != lanGeneration.get()) {
                    staleJobToCancel = activeRefreshJob
                }
            }
            staleJobToCancel?.cancel()
        }

        if (action.resetLanClients) {
            lanClients.values.forEach { it.forceResetConnection() }
        }
        if (action.resetRelayClient) {
            relayClient?.forceResetConnection()
        } else if (action.wakeRelayClient) {
            relayClient?.triggerImmediateReconnect(abortInFlightHandshake = false)
        }

        if (action.clearLanDiscovery || action.resetLanClients || action.resetRelayClient) {
            emitDiscoveredDevices()
            emitStatus()
        }

        if (action.scheduleLobbyRefresh) {
            scheduleNetworkLobbyRefresh()
        }
    }

    private fun scheduleNetworkLobbyRefresh() {
        val scheduledGen = lanGeneration.get()
        synchronized(refreshGate) {
            networkRefreshDebounceJob?.cancel()
            networkRefreshDebounceJob = scope.launch {
                delay(350L)
                if (!scope.isActive) return@launch
                if (lanGeneration.get() != scheduledGen) return@launch
                refreshLobbyRooms()
            }
        }
    }

    private fun registerNetworkCallback() {
        if (networkCallbackRegistered) return
        runCatching {
            networkTracker.seed(captureActiveNetworkFingerprint())
            connectivityManager.registerDefaultNetworkCallback(networkCallback)
            networkCallbackRegistered = true
        }
    }

    private fun stopClientsOnly() {
        initialConnectDeferred?.complete(Unit)
        fileStreamManager.cancelAllAndCleanup()
        p2pManager.invalidateAll("clients_stopped")
        relayClient?.stop()
        relayClient = null
        for (c in lanClients.values) c.stop()
        lanClients.clear()
    }

    fun stop() {
        synchronized(startLock) { started = false }
        stopForegroundDiscoveryResponder()
        if (networkCallbackRegistered) {
            runCatching { connectivityManager.unregisterNetworkCallback(networkCallback) }
            networkCallbackRegistered = false
        }
        synchronized(refreshGate) {
            networkRefreshDebounceJob?.cancel()
            networkRefreshDebounceJob = null
            activeRefreshJob?.cancel()
            activeRefreshJob = null
            pendingLobbyRefresh = false
        }
        networkCapsCache.clear()
        networkLinkCache.clear()
        stopClientsOnly()
        p2pManager.shutdown()
        scope.cancel()
    }

    private fun collapsePreview(text: String): String {
        val single = text.replace("\r\n", " ").replace('\n', ' ').replace('\r', ' ').trim()
        return if (single.length <= 80) single else single.substring(0, 80) + "…"
    }
}
