package com.clipsync.app.ui

import android.Manifest
import android.app.ActivityManager
import android.content.Intent
import android.content.pm.PackageManager
import android.content.res.ColorStateList
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.Paint
import android.graphics.RectF
import android.graphics.Typeface
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.provider.Settings
import android.view.View
import android.view.WindowManager
import android.view.inputmethod.EditorInfo
import android.widget.FrameLayout
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.TextView
import android.widget.Toast
import androidx.activity.SystemBarStyle
import androidx.activity.enableEdgeToEdge
import androidx.activity.result.contract.ActivityResultContracts
import androidx.appcompat.app.AppCompatActivity
import androidx.core.content.ContextCompat
import androidx.core.content.FileProvider
import androidx.core.view.ViewCompat
import androidx.core.view.WindowCompat
import androidx.core.view.WindowInsetsCompat
import androidx.core.widget.doAfterTextChanged
import androidx.lifecycle.lifecycleScope
import androidx.recyclerview.widget.ItemTouchHelper
import androidx.recyclerview.widget.LinearLayoutManager
import androidx.recyclerview.widget.RecyclerView
import com.clipsync.app.ClipSyncApplication
import com.clipsync.app.R
import com.clipsync.app.clipboard.AdbCommandBuilder
import com.clipsync.app.clipboard.AdbPairingService
import com.clipsync.app.clipboard.BackgroundMonitorStatus
import com.clipsync.app.clipboard.BackgroundSyncMode
import com.clipsync.app.clipboard.LocalCapturedClip
import com.clipsync.app.clipboard.MonitorBadgeLevel
import com.clipsync.app.clipboard.ShizukuClipboardBridge
import com.clipsync.app.clipboard.WirelessAdbActivationInProgressException
import com.clipsync.app.clipboard.WirelessAdbPairingRequiredException
import com.clipsync.app.crypto.ClipboardPayload
import com.clipsync.app.crypto.SyncCrypto
import com.clipsync.app.data.AppConfig
import com.clipsync.app.data.AppLogger
import com.clipsync.app.data.FileTransferItem
import com.clipsync.app.data.SavedRoom
import com.clipsync.app.data.SyncHistoryItem
import com.clipsync.app.databinding.ActivityMainBinding
import com.clipsync.app.databinding.BottomSheetClearFilesBinding
import com.clipsync.app.databinding.BottomSheetClearHistoryBinding
import com.clipsync.app.databinding.BottomSheetConfirmBinding
import com.clipsync.app.databinding.BottomSheetCreateRoomBinding
import com.clipsync.app.databinding.BottomSheetDeleteFileTransferBinding
import com.clipsync.app.databinding.BottomSheetDirectJoinRoomBinding
import com.clipsync.app.databinding.BottomSheetHistoryActionsBinding
import com.clipsync.app.databinding.BottomSheetJoinLobbyRoomBinding
import com.clipsync.app.databinding.BottomSheetLanPairingBinding
import com.clipsync.app.databinding.BottomSheetPcUsbGuideBinding
import com.clipsync.app.databinding.BottomSheetShizukuGuideBinding
import com.clipsync.app.databinding.BottomSheetUpdateAvailableBinding
import com.clipsync.app.databinding.BottomSheetWirelessAdbBinding
import com.clipsync.app.databinding.BottomSheetWirelessManualPortBinding
import com.google.android.material.bottomsheet.BottomSheetBehavior
import com.google.android.material.bottomsheet.BottomSheetDialog
import com.clipsync.app.protocol.PairingUri
import com.clipsync.app.protocol.ProtocolConstants
import com.clipsync.app.protocol.RelayUrlNormalizer
import com.clipsync.app.protocol.RoomNameGenerator
import com.clipsync.app.service.AutoStartState
import com.clipsync.app.service.KeepAliveNavigator
import com.clipsync.app.service.SyncForegroundService
import com.clipsync.app.transport.FileTargetDevice
import com.clipsync.app.transport.LobbyRoomItem
import com.clipsync.app.transport.RelayStatusLevel
import com.clipsync.app.transport.ScannedLanDevice
import com.clipsync.app.transport.StatusLevel
import com.clipsync.app.update.AppUpdateManager
import com.clipsync.app.update.UpdateCheckResult
import com.journeyapps.barcodescanner.ScanContract
import com.journeyapps.barcodescanner.ScanOptions
import java.io.File
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.collectLatest
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext

class MainActivity : AppCompatActivity() {

    companion object {
        const val EXTRA_OPEN_TAB = "open_tab"
        const val TAB_FILES = "files"
    }

    private enum class MainTab { CLIPBOARD, FILES, PAIRING, SETTINGS }
    private enum class HistoryFilter { ALL, TEXT, IMAGE }

    private lateinit var binding: ActivityMainBinding
    private lateinit var app: ClipSyncApplication
    private lateinit var historyAdapter: HistoryAdapter
    private lateinit var fileAdapter: FileTransferAdapter
    private lateinit var lanDeviceAdapter: LanDeviceAdapter
    private lateinit var lobbyRoomAdapter: LobbyRoomAdapter
    private var currentTab: MainTab = MainTab.CLIPBOARD
    private var activePairJob: Job? = null
    private var foregroundClipReadJob: Job? = null
    private var pushNowJob: Job? = null
    private var relaySettingsExpanded: Boolean = false
    private var advancedSettingsExpanded: Boolean = false
    private var loadingSettingsUi: Boolean = false
    private var autoJoiningLobbyRoom: Boolean = false
    private val historySearchQuery = MutableStateFlow("")
    private val historyFilter = MutableStateFlow(HistoryFilter.ALL)
    private val historyPageSize = 100
    private var loadedHistoryItems: List<SyncHistoryItem> = emptyList()
    private var historyTotalCount: Int = 0
    private var historyHasMore: Boolean = false
    private var historyLoadingMore: Boolean = false
    private var activeQueryText: String = ""
    private var activeQueryKind: String = "all"
    private var activeRetentionHours: Int = AppConfig.DEFAULT_HISTORY_RETENTION_HOURS
    private var onlineFileTargets: List<FileTargetDevice> = emptyList()
    private var selectedFileTargetId: String = ""
    private val appUpdateManager = AppUpdateManager()
    private var latestUpdateCheck: UpdateCheckResult? = null
    private var downloadedUpdateApk: File? = null
    private var updateInProgress: Boolean = false
    private var pendingInstallAfterPermission: Boolean = false
    private var updateJob: Job? = null
    private var activeUpdateSheet: BottomSheetDialog? = null
    private var activeUpdateSheetBinding: BottomSheetUpdateAvailableBinding? = null
    private var startupPromptedUpdateVersion: String? = null
    private var pendingStartPairingAfterNotifPermission: Boolean = false
    private var activeWirelessSheet: BottomSheetDialog? = null
    private var activeWirelessSheetBinding: BottomSheetWirelessAdbBinding? = null
    private var manualPairingExpanded: Boolean = false

    private val installPermissionLauncher = registerForActivityResult(
        ActivityResultContracts.StartActivityForResult()
    ) {
        if (!pendingInstallAfterPermission) return@registerForActivityResult
        pendingInstallAfterPermission = false
        val apk = downloadedUpdateApk
        if (apk != null && apk.exists() && appUpdateManager.canInstallPackages(this)) {
            launchApkInstaller(apk)
        } else if (apk != null && apk.exists()) {
            Toast.makeText(this, "尚未授予安装未知应用权限，可再次点击按钮授权", Toast.LENGTH_LONG).show()
        }
    }

    private val notifPermissionLauncher = registerForActivityResult(
        ActivityResultContracts.RequestPermission()
    ) { granted ->
        if (!pendingStartPairingAfterNotifPermission) return@registerForActivityResult
        pendingStartPairingAfterNotifPermission = false
        if (granted) {
            AdbPairingService.start(this)
            Toast.makeText(this, "已开始搜索配对服务，请打开无线调试并查看通知栏", Toast.LENGTH_LONG).show()
        } else {
            Toast.makeText(this, "未授予通知权限，可在下方展开「手动输入配对码」完成配对", Toast.LENGTH_LONG).show()
            activeWirelessSheetBinding?.let { sb ->
                manualPairingExpanded = true
                sb.layoutManualPairing.visibility = View.VISIBLE
                sb.ivManualPairingChevron.rotation = 180f
            }
        }
    }

    private val filePickerLauncher = registerForActivityResult(
        ActivityResultContracts.OpenMultipleDocuments()
    ) { uris ->
        if (uris.isNullOrEmpty()) return@registerForActivityResult
        for (uri in uris) {
            runCatching {
                contentResolver.takePersistableUriPermission(uri, Intent.FLAG_GRANT_READ_URI_PERMISSION)
            }
        }
        sendSelectedUris(uris)
    }

    private val qrScanLauncher = registerForActivityResult(ScanContract()) { result ->
        val raw = result.contents ?: return@registerForActivityResult
        PairingUri.parse(raw).mapCatching { info ->
            app.configStore.current.withScannedPairing(info)
        }.onSuccess { updated ->
            switchRoomAndNotify(
                updated = updated,
                switchingLabel = "正在扫码进入房间「${updated.roomName}」...",
                successToast = { cfg -> "已进入房间「${cfg.roomName}」" }
            )
        }.onFailure { err ->
            Toast.makeText(this, err.message ?: "无效的二维码", Toast.LENGTH_LONG).show()
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        enableEdgeToEdge(
            statusBarStyle = SystemBarStyle.light(Color.TRANSPARENT, Color.TRANSPARENT),
            navigationBarStyle = SystemBarStyle.light(Color.TRANSPARENT, Color.TRANSPARENT)
        )
        super.onCreate(savedInstanceState)
        app = application as ClipSyncApplication
        selectedFileTargetId = app.configStore.getLastFileTargetDeviceId().orEmpty()
        binding = ActivityMainBinding.inflate(layoutInflater)
        setContentView(binding.root)

        applyEdgeToEdgeInsets()
        applyExcludeFromRecents(app.configStore.current.excludeFromRecents)
        requestNotificationPermissionIfNeeded()
        SyncForegroundService.start(this)

        setupBottomNav()
        handleIntentTab(intent)
        setupLists()
        loadConfigIntoUi(app.configStore.current)
        setupButtons()
        refreshKeepAliveUi()
        renderIdleUpdateUi()
        observeState()
        lifecycleScope.launch {
            if (!app.configStore.current.autoCheckUpdatesOnStartup) return@launch
            delay(3_500L)
            if (app.configStore.current.autoCheckUpdatesOnStartup) {
                checkAppUpdate(manual = false)
            }
        }
    }

    override fun onResume() {
        super.onResume()
        applyExcludeFromRecents(app.configStore.current.excludeFromRecents)
        app.backgroundMonitor.refresh()
        refreshKeepAliveUi()
        val networkChanged = app.syncEngine.reconcileActiveNetwork()
        if (currentTab == MainTab.PAIRING &&
            !networkChanged &&
            !app.syncEngine.isSwitchingRoom &&
            !app.syncEngine.isScanningLan.value
        ) {
            app.syncEngine.refreshLobbyRooms()
        }
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        handleIntentTab(intent)
    }

    private fun handleIntentTab(intent: Intent?) {
        if (intent?.getStringExtra(EXTRA_OPEN_TAB) == TAB_FILES) {
            selectTab(MainTab.FILES)
        }
    }

    override fun onStart() {
        super.onStart()
        lifecycleScope.launch(Dispatchers.IO) {
            app.historyStore.pruneExpired()
        }
        app.syncEngine.startForegroundDiscoveryResponder()
    }

    override fun onStop() {
        super.onStop()
        app.syncEngine.stopForegroundDiscoveryResponder()
    }

    override fun onWindowFocusChanged(hasFocus: Boolean) {
        super.onWindowFocusChanged(hasFocus)
        if (!hasFocus) return
        // Foreground fallback: if background clipboard monitor is not active, check clipboard once when returning to app
        // Even when sync is paused, capture locally so local clipboard history continues working.
        val cfg = app.configStore.current
        if (!app.backgroundMonitor.status.value.active && cfg.syncKey.isNotBlank()) {
            val snapshot = app.clipboardController.captureForegroundSnapshot() ?: return
            foregroundClipReadJob?.cancel()
            foregroundClipReadJob = lifecycleScope.launch {
                val captured = withContext(Dispatchers.IO) {
                    app.clipboardController.resolveForegroundSnapshot(snapshot)
                }
                if (captured != null) {
                    app.syncEngine.publishLocalCapture(captured)
                }
            }
        }
    }

    private fun applyEdgeToEdgeInsets() {
        val headerBaseTop = binding.topHeaderBar.paddingTop
        val headerBaseLeft = binding.topHeaderBar.paddingLeft
        val headerBaseRight = binding.topHeaderBar.paddingRight
        val headerBaseBottom = binding.topHeaderBar.paddingBottom

        ViewCompat.setOnApplyWindowInsetsListener(binding.rootContainer) { _, insets ->
            val bars = insets.getInsets(WindowInsetsCompat.Type.systemBars())
            binding.topHeaderBar.setPadding(
                headerBaseLeft + bars.left,
                headerBaseTop + bars.top,
                headerBaseRight + bars.right,
                headerBaseBottom
            )
            binding.bottomNavContainer.setPadding(bars.left, 0, bars.right, bars.bottom)
            insets
        }
    }

    private fun setupBottomNav() {
        selectTab(MainTab.CLIPBOARD)
        binding.navTabClipboard.setOnClickListener { selectTab(MainTab.CLIPBOARD) }
        binding.navTabFiles.setOnClickListener { selectTab(MainTab.FILES) }
        binding.navTabPairing.setOnClickListener { selectTab(MainTab.PAIRING) }
        binding.navTabSettings.setOnClickListener { selectTab(MainTab.SETTINGS) }
        binding.statusPill.setOnClickListener { selectTab(MainTab.PAIRING) }
    }

    private fun selectTab(tab: MainTab) {
        currentTab = tab
        binding.panelHistory.visibility = if (tab == MainTab.CLIPBOARD) View.VISIBLE else View.GONE
        binding.panelFiles.visibility = if (tab == MainTab.FILES) View.VISIBLE else View.GONE
        binding.panelPairing.visibility = if (tab == MainTab.PAIRING) View.VISIBLE else View.GONE
        binding.panelSettings.visibility = if (tab == MainTab.SETTINGS) View.VISIBLE else View.GONE
        refreshSettingsSaveButton()

        binding.tvTopPageTitle.text = when (tab) {
            MainTab.CLIPBOARD -> "剪贴板"
            MainTab.FILES -> "传文件"
            MainTab.PAIRING -> "房间"
            MainTab.SETTINGS -> "设置"
        }

        applyNavItemStyle(binding.navPillClipboard, binding.navIconClipboard, binding.navLabelClipboard, tab == MainTab.CLIPBOARD)
        applyNavItemStyle(binding.navPillFiles, binding.navIconFiles, binding.navLabelFiles, tab == MainTab.FILES)
        applyNavItemStyle(binding.navPillPairing, binding.navIconPairing, binding.navLabelPairing, tab == MainTab.PAIRING)
        applyNavItemStyle(binding.navPillSettings, binding.navIconSettings, binding.navLabelSettings, tab == MainTab.SETTINGS)

        if (tab == MainTab.PAIRING) {
            app.syncEngine.refreshLobbyRooms()
        }
    }

    private fun applyNavItemStyle(pill: FrameLayout, icon: ImageView, label: TextView, active: Boolean) {
        val pillBg = if (active) ContextCompat.getColor(this, R.color.accent_emerald_soft) else Color.TRANSPARENT
        val iconColor = ContextCompat.getColor(this, if (active) R.color.accent_emerald else R.color.text_muted)
        val labelColor = ContextCompat.getColor(this, if (active) R.color.accent_emerald_text else R.color.text_muted)

        pill.backgroundTintList = ColorStateList.valueOf(pillBg)
        icon.imageTintList = ColorStateList.valueOf(iconColor)
        label.setTextColor(labelColor)
        label.setTypeface(null, if (active) Typeface.BOLD else Typeface.NORMAL)
    }

    private fun setupLists() {
        historyAdapter = HistoryAdapter(
            onClick = { item -> copyHistoryItemLocally(item) },
            onPinClick = { item -> togglePinHistoryItem(item) },
            onLongClick = { item -> showHistoryItemActionMenu(item) },
            thumbnailScope = lifecycleScope
        )
        val historyLm = LinearLayoutManager(this)
        binding.rvHistory.layoutManager = historyLm
        binding.rvHistory.adapter = historyAdapter
        attachHistorySwipeToDelete()
        binding.rvHistory.addOnScrollListener(object : RecyclerView.OnScrollListener() {
            override fun onScrolled(recyclerView: RecyclerView, dx: Int, dy: Int) {
                if (dy <= 0 || !historyHasMore || historyLoadingMore) return
                val lastVisible = historyLm.findLastVisibleItemPosition()
                val totalLoaded = historyLm.itemCount
                if (totalLoaded > 0 && lastVisible >= totalLoaded - 15) {
                    loadMoreHistoryPage()
                }
            }
        })

        fileAdapter = FileTransferAdapter(
            onClick = { item -> openTransferredFile(item) },
            onPause = { item ->
                app.syncEngine.pauseFileTransfer(item.eventId)
                Toast.makeText(this, "正在暂停传输 ${item.fileName}...", Toast.LENGTH_SHORT).show()
            },
            onResume = { item ->
                lifecycleScope.launch {
                    val err = app.syncEngine.resumeFileTransfer(item)
                    if (!err.isNullOrBlank() && !isFinishing && !isDestroyed) {
                        Toast.makeText(this@MainActivity, err, Toast.LENGTH_LONG).show()
                    }
                }
            },
            onCancel = { item ->
                app.syncEngine.cancelFileTransfer(item.eventId)
                Toast.makeText(this, "正在取消传输 ${item.fileName}...", Toast.LENGTH_SHORT).show()
            },
            onDelete = { item -> showDeleteFileTransferSheet(item) }
        )
        binding.rvFiles.layoutManager = LinearLayoutManager(this)
        binding.rvFiles.adapter = fileAdapter
        attachFileTransferSwipeToDelete()

        lanDeviceAdapter = LanDeviceAdapter { device -> onLanDeviceActionClicked(device) }
        binding.rvLanDevices.layoutManager = LinearLayoutManager(this)
        binding.rvLanDevices.adapter = lanDeviceAdapter

        lobbyRoomAdapter = LobbyRoomAdapter { room -> onLobbyRoomActionClicked(room) }
        binding.rvLobbyRooms.layoutManager = LinearLayoutManager(this)
        binding.rvLobbyRooms.adapter = lobbyRoomAdapter
    }

    private fun copyHistoryItemLocally(item: SyncHistoryItem) {
        lifecycleScope.launch {
            val body = withContext(Dispatchers.IO) { app.historyStore.getBody(item.eventId) }
            val ok = app.clipboardController.copyFromHistoryLocallySuspend(
                item.kind,
                item.mime,
                body?.fullText ?: item.fullText ?: item.previewText,
                body?.htmlContent ?: item.htmlContent,
                item.imageFilePath
            )
            if (ok && !item.isPinned) {
                withContext(Dispatchers.IO) { app.historyStore.touchToTop(item.eventId) }
            }
            Toast.makeText(
                this@MainActivity,
                if (ok) "已复制到本机剪贴板" else "复制失败，缓存文件可能已失效",
                Toast.LENGTH_SHORT
            ).show()
        }
    }

    private fun togglePinHistoryItem(item: SyncHistoryItem) {
        lifecycleScope.launch {
            val pinned = withContext(Dispatchers.IO) { app.historyStore.togglePin(item.eventId) }
            Toast.makeText(
                this@MainActivity,
                if (pinned) "已置顶（不受过期与清空影响）" else "已取消置顶",
                Toast.LENGTH_SHORT
            ).show()
        }
    }

    private fun showHistoryItemActionMenu(item: SyncHistoryItem) {
        val sheetBinding = BottomSheetHistoryActionsBinding.inflate(layoutInflater)
        val dialog = BottomSheetDialog(this)
        dialog.setContentView(sheetBinding.root)
        dialog.setOnShowListener {
            dialog.findViewById<View>(com.google.android.material.R.id.design_bottom_sheet)
                ?.setBackgroundColor(Color.TRANSPARENT)
        }

        val isImage = item.kind == ProtocolConstants.KIND_IMAGE
        val (kindLabel, kindBgRes, kindFgRes) = when {
            isImage -> Triple("图片", R.color.violet_soft, R.color.violet_text)
            item.hasRtf -> Triple("富文本", R.color.blue_soft, R.color.blue_text)
            item.hasHtml -> Triple("HTML", R.color.blue_soft, R.color.blue_text)
            else -> Triple("文本", R.color.slate_soft, R.color.slate_text)
        }
        sheetBinding.tvSheetKind.text = kindLabel
        sheetBinding.tvSheetKind.backgroundTintList = ColorStateList.valueOf(ContextCompat.getColor(this, kindBgRes))
        sheetBinding.tvSheetKind.setTextColor(ContextCompat.getColor(this, kindFgRes))
        sheetBinding.tvSheetPinned.visibility = if (item.isPinned) View.VISIBLE else View.GONE

        val timeStr = java.text.SimpleDateFormat("MM-dd HH:mm", java.util.Locale.getDefault())
            .format(java.util.Date(item.timeMillis))
        sheetBinding.tvSheetMeta.text = "${item.senderName} · $timeStr"
        sheetBinding.tvSheetPreview.text = if (isImage) {
            "图片（${com.clipsync.app.data.FileTransferStore.formatSize(item.byteSize.toLong())}）"
        } else {
            item.previewText.trim().ifBlank { "空文本" }
        }

        if (item.isPinned) {
            sheetBinding.tvSheetPinTitle.text = "取消置顶"
            sheetBinding.tvSheetPinSubtitle.text = "恢复按复制时间排序与自动过期"
            sheetBinding.iconSheetPinBg.backgroundTintList = ColorStateList.valueOf(ContextCompat.getColor(this, R.color.accent_emerald_soft))
            sheetBinding.ivSheetPinIcon.imageTintList = ColorStateList.valueOf(ContextCompat.getColor(this, R.color.accent_emerald_text))
        } else {
            sheetBinding.tvSheetPinTitle.text = "置顶此记录"
            sheetBinding.tvSheetPinSubtitle.text = "不受自动过期与清空历史影响"
            sheetBinding.iconSheetPinBg.backgroundTintList = ColorStateList.valueOf(ContextCompat.getColor(this, R.color.slate_soft))
            sheetBinding.ivSheetPinIcon.imageTintList = ColorStateList.valueOf(ContextCompat.getColor(this, R.color.slate_text))
        }

        sheetBinding.btnSheetCopy.setOnClickListener {
            dialog.dismiss()
            copyHistoryItemLocally(item)
        }
        sheetBinding.btnSheetPin.setOnClickListener {
            dialog.dismiss()
            togglePinHistoryItem(item)
        }
        sheetBinding.btnSheetDelete.setOnClickListener {
            dialog.dismiss()
            requestDeleteHistoryItem(item)
        }
        sheetBinding.btnSheetCancel.setOnClickListener {
            dialog.dismiss()
        }
        dialog.show()
    }

    private fun requestDeleteHistoryItem(item: SyncHistoryItem) {
        if (item.isPinned) {
            confirmAndDeleteHistoryItem(item)
        } else {
            performDeleteHistoryItem(item)
        }
    }

    private fun confirmAndDeleteHistoryItem(item: SyncHistoryItem) {
        showCeramicConfirmSheet(
            tone = ConfirmSheetTone.DANGER,
            iconRes = R.drawable.ic_delete,
            title = "确认删除置顶记录",
            subtitle = "该记录已置顶，请确认是否删除",
            message = "删除后将同时从当前房间内其他在线设备移除，无法撤销。",
            positiveText = "删除",
            negativeText = "取消",
            onPositive = { performDeleteHistoryItem(item) }
        )
    }

    private fun performDeleteHistoryItem(item: SyncHistoryItem) {
        lifecycleScope.launch {
            val (_, broadcasted) = withContext(Dispatchers.IO) {
                app.syncEngine.deleteHistoryItemAndBroadcastSuspend(item.eventId)
            }
            Toast.makeText(
                this@MainActivity,
                if (broadcasted) "已删除记录并同步至当前房间在线设备" else "已删除记录",
                Toast.LENGTH_SHORT
            ).show()
        }
    }

    private fun showDeleteFileTransferSheet(item: FileTransferItem) {
        if (item.isInProgress || item.isPaused) return
        lifecycleScope.launch {
            val canDeleteLocal = withContext(Dispatchers.IO) {
                app.fileTransferStore.canDeleteLocalFile(item)
            }
            if (isFinishing || isDestroyed) return@launch

            val sheetBinding = BottomSheetDeleteFileTransferBinding.inflate(layoutInflater)
            val dialog = createCeramicBottomSheet(sheetBinding.root)

            val dirBg = ContextCompat.getColor(
                this@MainActivity,
                if (item.isIncoming) R.color.blue_soft else R.color.accent_emerald_soft
            )
            val dirFg = ContextCompat.getColor(
                this@MainActivity,
                if (item.isIncoming) R.color.blue_text else R.color.accent_emerald_text
            )
            sheetBinding.tvDeleteFileDir.text = if (item.isIncoming) "收" else "发"
            sheetBinding.tvDeleteFileDir.backgroundTintList = ColorStateList.valueOf(dirBg)
            sheetBinding.tvDeleteFileDir.setTextColor(dirFg)
            sheetBinding.tvDeleteFileName.text = item.fileName
            val timeStr = java.text.SimpleDateFormat("MM-dd HH:mm", java.util.Locale.getDefault())
                .format(java.util.Date(item.timeMillis))
            sheetBinding.tvDeleteFileMeta.text =
                "${com.clipsync.app.data.FileTransferStore.formatSize(item.byteSize)} · ${item.senderName} · $timeStr"

            sheetBinding.cbDeleteLocalFile.isChecked = false
            if (canDeleteLocal) {
                sheetBinding.layoutDeleteLocalFileOption.visibility = View.VISIBLE
                sheetBinding.tvDeleteRecordOnlyHint.visibility = View.GONE
                sheetBinding.layoutDeleteLocalFileOption.setOnClickListener {
                    sheetBinding.cbDeleteLocalFile.isChecked = !sheetBinding.cbDeleteLocalFile.isChecked
                }
            } else {
                sheetBinding.layoutDeleteLocalFileOption.visibility = View.GONE
                sheetBinding.tvDeleteRecordOnlyHint.visibility = View.VISIBLE
                sheetBinding.tvDeleteRecordOnlyHint.text =
                    if (!item.isIncoming && item.localUri.isNotBlank() && !item.isError && !item.isCancelled) {
                        "仅删除此条发送记录，不会影响手机中的原文件"
                    } else {
                        "仅删除此条传输记录"
                    }
            }

            sheetBinding.btnDeleteFileCancel.setOnClickListener { dialog.dismiss() }
            sheetBinding.btnDeleteFileConfirm.setOnClickListener {
                val deleteLocal = canDeleteLocal && sheetBinding.cbDeleteLocalFile.isChecked
                dialog.dismiss()
                performDeleteFileTransferItem(item, deleteLocal)
            }
            dialog.show()
        }
    }

    private fun performDeleteFileTransferItem(item: FileTransferItem, deleteLocalFile: Boolean) {
        if (item.isInProgress || item.isPaused) return
        lifecycleScope.launch {
            val res = withContext(Dispatchers.IO) {
                app.syncEngine.deletePartialForFileTransfer(item.resumeKey, item.eventId)
                app.fileTransferStore.deleteRecord(item.eventId, deleteLocalFile)
            }
            if (!res.removedRecord) return@launch
            val msg = when {
                res.deletedLocalFile -> "已删除传输记录并移除本地文件"
                res.localFileDeleteFailed -> "已删除传输记录，但本地文件删除失败"
                else -> "已删除传输记录"
            }
            Toast.makeText(this@MainActivity, msg, Toast.LENGTH_SHORT).show()
        }
    }

    private enum class ConfirmSheetTone {
        DANGER,
        INFO,
        WARNING
    }

    private fun showCeramicConfirmSheet(
        tone: ConfirmSheetTone,
        iconRes: Int,
        title: String,
        subtitle: String? = null,
        message: String,
        positiveText: String,
        negativeText: String = "取消",
        neutralText: String? = null,
        onPositive: () -> Unit,
        onNegative: (() -> Unit)? = null,
        onNeutral: (() -> Unit)? = null
    ) {
        if (isFinishing || isDestroyed) return
        val sheetBinding = BottomSheetConfirmBinding.inflate(layoutInflater)
        val dialog = createCeramicBottomSheet(sheetBinding.root)

        val (iconBgRes, iconFgRes, positiveBgRes) = when (tone) {
            ConfirmSheetTone.DANGER -> Triple(R.color.rose_soft, R.color.rose_text, R.color.rose_text)
            ConfirmSheetTone.WARNING -> Triple(R.color.amber_soft, R.color.amber_text, R.color.accent_emerald)
            ConfirmSheetTone.INFO -> Triple(R.color.accent_emerald_soft, R.color.accent_emerald, R.color.accent_emerald)
        }
        sheetBinding.iconConfirmBg.backgroundTintList = ColorStateList.valueOf(ContextCompat.getColor(this, iconBgRes))
        sheetBinding.ivConfirmIcon.setImageResource(iconRes)
        sheetBinding.ivConfirmIcon.imageTintList = ColorStateList.valueOf(ContextCompat.getColor(this, iconFgRes))

        sheetBinding.tvConfirmTitle.text = title
        if (!subtitle.isNullOrBlank()) {
            sheetBinding.tvConfirmSubtitle.text = subtitle
            sheetBinding.tvConfirmSubtitle.visibility = View.VISIBLE
        } else {
            sheetBinding.tvConfirmSubtitle.visibility = View.GONE
        }
        sheetBinding.tvConfirmMessage.text = message

        if (!neutralText.isNullOrBlank() && onNeutral != null) {
            sheetBinding.btnConfirmNeutral.text = neutralText
            sheetBinding.btnConfirmNeutral.visibility = View.VISIBLE
            sheetBinding.btnConfirmNeutral.setOnClickListener {
                dialog.dismiss()
                onNeutral()
            }
        } else {
            sheetBinding.btnConfirmNeutral.visibility = View.GONE
        }

        sheetBinding.btnConfirmCancel.text = negativeText
        sheetBinding.btnConfirmCancel.setOnClickListener {
            dialog.dismiss()
            onNegative?.invoke()
        }

        sheetBinding.btnConfirmPositive.text = positiveText
        sheetBinding.btnConfirmPositive.backgroundTintList =
            ColorStateList.valueOf(ContextCompat.getColor(this, positiveBgRes))
        sheetBinding.btnConfirmPositive.setOnClickListener {
            dialog.dismiss()
            onPositive()
        }

        dialog.show()
    }

    @Suppress("DEPRECATION")
    private fun createCeramicBottomSheet(contentView: View): BottomSheetDialog {
        val dialog = BottomSheetDialog(this)
        dialog.setContentView(contentView)
        dialog.window?.setSoftInputMode(WindowManager.LayoutParams.SOFT_INPUT_ADJUST_RESIZE)
        dialog.setOnShowListener {
            val sheet = dialog.findViewById<View>(com.google.android.material.R.id.design_bottom_sheet)
            sheet?.setBackgroundColor(Color.TRANSPARENT)
            if (sheet != null) {
                val behavior = BottomSheetBehavior.from(sheet)
                behavior.state = BottomSheetBehavior.STATE_EXPANDED
                behavior.skipCollapsed = true
            }
        }
        return dialog
    }

    private fun attachLeftSwipeDelete(
        recyclerView: RecyclerView,
        canSwipe: (Int) -> Boolean = { true },
        onSwipedAt: (Int) -> Unit
    ) {
        val dp = resources.displayMetrics.density
        val bgPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply { color = Color.parseColor("#EF4444") }
        val textPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
            color = Color.WHITE
            textSize = 12.5f * dp
            typeface = Typeface.DEFAULT_BOLD
            textAlign = Paint.Align.RIGHT
        }
        val deleteIcon = ContextCompat.getDrawable(this, R.drawable.ic_delete)
        val cornerRadius = 15f * dp
        val iconSize = (20 * dp).toInt()
        val endPadding = (18 * dp).toInt()
        val iconTextGap = (6 * dp).toInt()

        val callback = object : ItemTouchHelper.SimpleCallback(0, ItemTouchHelper.LEFT) {
            override fun getSwipeDirs(recyclerView: RecyclerView, viewHolder: RecyclerView.ViewHolder): Int {
                val pos = viewHolder.bindingAdapterPosition
                return if (pos != RecyclerView.NO_POSITION && canSwipe(pos)) {
                    super.getSwipeDirs(recyclerView, viewHolder)
                } else {
                    0
                }
            }

            override fun onMove(
                recyclerView: RecyclerView,
                viewHolder: RecyclerView.ViewHolder,
                target: RecyclerView.ViewHolder
            ): Boolean = false

            override fun onSwiped(viewHolder: RecyclerView.ViewHolder, direction: Int) {
                onSwipedAt(viewHolder.bindingAdapterPosition)
            }

            override fun onChildDraw(
                c: Canvas,
                recyclerView: RecyclerView,
                viewHolder: RecyclerView.ViewHolder,
                dX: Float,
                dY: Float,
                actionState: Int,
                isCurrentlyActive: Boolean
            ) {
                val itemView = viewHolder.itemView
                if (actionState == ItemTouchHelper.ACTION_STATE_SWIPE && dX < -4f) {
                    val left = (itemView.right + dX).coerceAtLeast(itemView.left.toFloat())
                    val rect = RectF(left, itemView.top.toFloat(), itemView.right.toFloat(), itemView.bottom.toFloat())
                    c.save()
                    c.clipRect(rect)
                    c.drawRoundRect(
                        RectF(itemView.left.toFloat(), itemView.top.toFloat(), itemView.right.toFloat(), itemView.bottom.toFloat()),
                        cornerRadius,
                        cornerRadius,
                        bgPaint
                    )

                    val centerY = (itemView.top + itemView.bottom) / 2f
                    val textX = itemView.right - endPadding.toFloat()
                    val fm = textPaint.fontMetrics
                    val textBaseline = centerY - (fm.ascent + fm.descent) / 2f
                    c.drawText("删除", textX, textBaseline, textPaint)

                    val textWidth = textPaint.measureText("删除")
                    if (deleteIcon != null) {
                        val iconRight = (textX - textWidth - iconTextGap).toInt()
                        val iconLeft = iconRight - iconSize
                        val iconTop = (centerY - iconSize / 2f).toInt()
                        deleteIcon.setBounds(iconLeft, iconTop, iconRight, iconTop + iconSize)
                        deleteIcon.draw(c)
                    }
                    c.restore()
                }
                super.onChildDraw(c, recyclerView, viewHolder, dX, dY, actionState, isCurrentlyActive)
            }
        }

        ItemTouchHelper(callback).attachToRecyclerView(recyclerView)
    }

    private fun attachHistorySwipeToDelete() {
        attachLeftSwipeDelete(binding.rvHistory) { pos ->
            val item = historyAdapter.getItemAt(pos)
            if (item == null) {
                if (pos != RecyclerView.NO_POSITION) historyAdapter.notifyItemChanged(pos)
                return@attachLeftSwipeDelete
            }
            if (item.isPinned) {
                historyAdapter.notifyItemChanged(pos)
                confirmAndDeleteHistoryItem(item)
            } else {
                performDeleteHistoryItem(item)
            }
        }
    }

    private fun attachFileTransferSwipeToDelete() {
        attachLeftSwipeDelete(
            recyclerView = binding.rvFiles,
            canSwipe = { pos -> fileAdapter.getItemAt(pos)?.let { !it.isInProgress && !it.isPaused } == true }
        ) { pos ->
            val item = fileAdapter.getItemAt(pos)
            if (pos != RecyclerView.NO_POSITION) fileAdapter.notifyItemChanged(pos)
            if (item == null || item.isInProgress || item.isPaused) return@attachLeftSwipeDelete
            showDeleteFileTransferSheet(item)
        }
    }

    private fun setupButtons() {
        binding.btnReconnect.setOnClickListener {
            if (!guardNotSwitchingRoom()) return@setOnClickListener
            app.syncEngine.triggerReconnectAndProbe()
            app.backgroundMonitor.refresh()
            Toast.makeText(this, "正在重新连接...", Toast.LENGTH_SHORT).show()
        }

        binding.btnPushNow.setOnClickListener {
            if (!guardNotSwitchingRoom("正在切换房间，请稍后再发送剪贴板")) return@setOnClickListener
            if (app.configStore.current.syncKey.isBlank()) {
                selectTab(MainTab.PAIRING)
                Toast.makeText(this, "请先扫码、输入配对口令或选择局域网设备", Toast.LENGTH_SHORT).show()
                return@setOnClickListener
            }
            if (!app.configStore.current.syncEnabled) {
                Toast.makeText(this, "剪贴板同步已暂停（仅传文件模式），请先开启剪贴板同步", Toast.LENGTH_SHORT).show()
                return@setOnClickListener
            }
            if (pushNowJob?.isActive == true) return@setOnClickListener
            val snapshot = app.clipboardController.captureForegroundSnapshot()
            if (snapshot == null) {
                Toast.makeText(this, "剪贴板为空、已同步过或超过 10MB", Toast.LENGTH_SHORT).show()
                return@setOnClickListener
            }
            pushNowJob = lifecycleScope.launch {
                val captured = withContext(Dispatchers.IO) {
                    app.clipboardController.resolveForegroundSnapshot(snapshot)
                }
                if (isFinishing || isDestroyed) return@launch
                if (captured != null) {
                    val sent = app.syncEngine.publishLocalCapture(captured)
                    Toast.makeText(
                        this@MainActivity,
                        if (sent) "正在发送当前剪贴板到电脑" else "同步服务尚未就绪，请稍后重试",
                        Toast.LENGTH_SHORT
                    ).show()
                } else {
                    Toast.makeText(this@MainActivity, "剪贴板为空、已同步过或超过 10MB", Toast.LENGTH_SHORT).show()
                }
            }
        }

        binding.btnPickFiles.setOnClickListener {
            if (!guardNotSwitchingRoom("正在切换房间，请稍后再发送文件")) return@setOnClickListener
            if (app.configStore.current.syncKey.isBlank()) {
                selectTab(MainTab.PAIRING)
                Toast.makeText(this, "请先扫码、输入配对口令或选择局域网设备", Toast.LENGTH_SHORT).show()
                return@setOnClickListener
            }
            filePickerLauncher.launch(arrayOf("*/*"))
        }

        binding.btnClearFiles.setOnClickListener {
            lifecycleScope.launch {
                val (finishedCount, activeOrPausedCount, deletableReceivedCount) = withContext(Dispatchers.IO) {
                    val items = app.fileTransferStore.items.value
                    val active = items.count { it.isInProgress || it.isPaused }
                    val finished = items.size - active
                    val deletable = if (finished > 0) app.fileTransferStore.countDeletableFinishedReceivedFiles() else 0
                    Triple(finished, active, deletable)
                }
                if (isFinishing || isDestroyed) return@launch
                if (finishedCount <= 0) {
                    val msg = if (activeOrPausedCount > 0) {
                        "当前暂无可清空的已完成记录（进行中或已暂停的传输不受影响）"
                    } else {
                        "文件传输记录已经是空的"
                    }
                    Toast.makeText(this@MainActivity, msg, Toast.LENGTH_SHORT).show()
                    return@launch
                }
                showClearFilesBottomSheet(finishedCount, activeOrPausedCount, deletableReceivedCount)
            }
        }

        binding.btnMonitorAction.setOnClickListener {
            handleMonitorPrimaryActionClick()
        }

        binding.chipModeWireless.setOnClickListener {
            if (!BackgroundSyncMode.isWirelessAdbSupported()) {
                Toast.makeText(this, "当前系统为 Android 10，不支持无线调试，请选择「电脑 USB」或「Shizuku」", Toast.LENGTH_LONG).show()
                return@setOnClickListener
            }
            app.backgroundMonitor.selectMode(BackgroundSyncMode.WIRELESS_ADB)
        }

        binding.chipModePcUsb.setOnClickListener {
            app.backgroundMonitor.selectMode(BackgroundSyncMode.PC_ADB)
        }

        binding.chipModeShizuku.setOnClickListener {
            app.backgroundMonitor.selectMode(BackgroundSyncMode.SHIZUKU)
            val latest = app.backgroundMonitor.status.value
            if (!latest.active && latest.shizukuRunning && !latest.shizukuGranted) {
                app.backgroundMonitor.requestShizukuPermission()
            }
        }

        binding.btnClearHistory.setOnClickListener {
            lifecycleScope.launch {
                val (unpinnedCount, totalCount) = withContext(Dispatchers.IO) {
                    Pair(app.historyStore.getUnpinnedCount(), app.historyStore.getTotalCount())
                }
                if (isFinishing || isDestroyed) return@launch
                if (unpinnedCount <= 0) {
                    val emptyMsg = if (totalCount > 0) {
                        "当前没有可清空的未置顶记录（共有 $totalCount 条置顶）"
                    } else {
                        "剪贴板历史已经是空的"
                    }
                    Toast.makeText(this@MainActivity, emptyMsg, Toast.LENGTH_SHORT).show()
                    return@launch
                }
                showClearHistoryBottomSheet(unpinnedCount, (totalCount - unpinnedCount).coerceAtLeast(0))
            }
        }

        binding.etHistorySearch.doAfterTextChanged { editable ->
            val raw = editable?.toString().orEmpty()
            binding.btnClearHistorySearch.visibility = if (raw.isEmpty()) View.GONE else View.VISIBLE
            historySearchQuery.value = raw.trim()
        }
        binding.btnClearHistorySearch.setOnClickListener {
            binding.etHistorySearch.text?.clear()
        }
        binding.chipFilterAll.setOnClickListener { selectHistoryFilter(HistoryFilter.ALL) }
        binding.chipFilterText.setOnClickListener { selectHistoryFilter(HistoryFilter.TEXT) }
        binding.chipFilterImage.setOnClickListener { selectHistoryFilter(HistoryFilter.IMAGE) }
        selectHistoryFilter(HistoryFilter.ALL)

        binding.chipRetention24h.setOnClickListener { saveRetentionHours(24) }
        binding.chipRetention3d.setOnClickListener { saveRetentionHours(72) }
        binding.chipRetention7d.setOnClickListener { saveRetentionHours(168) }
        binding.chipRetention30d.setOnClickListener { saveRetentionHours(720) }
        binding.chipRetentionForever.setOnClickListener { saveRetentionHours(0) }

        binding.btnScanLanDevices.setOnClickListener {
            if (!guardNotSwitchingRoom()) return@setOnClickListener
            app.syncEngine.refreshLobbyRooms()
        }

        binding.btnResumeClipboardSync.setOnClickListener {
            if (!guardNotSwitchingRoom()) return@setOnClickListener
            setClipboardSyncEnabled(true)
        }

        binding.btnCreateNewRoom.setOnClickListener {
            if (!guardNotSwitchingRoom()) return@setOnClickListener
            showCreateRoomDialog()
        }

        binding.btnDirectJoinRoom.setOnClickListener {
            if (!guardNotSwitchingRoom()) return@setOnClickListener
            showDirectJoinRoomDialog()
        }

        val syncListener = android.widget.CompoundButton.OnCheckedChangeListener { button, isChecked ->
            if (loadingSettingsUi) return@OnCheckedChangeListener
            if (!guardNotSwitchingRoom()) {
                loadingSettingsUi = true
                button.isChecked = app.configStore.current.syncEnabled
                loadingSettingsUi = false
                return@OnCheckedChangeListener
            }
            setClipboardSyncEnabled(isChecked)
        }
        binding.switchRoomClipboardSync.setOnCheckedChangeListener(syncListener)
        binding.switchSyncEnabled.setOnCheckedChangeListener(syncListener)

        binding.btnCopyGroupId.setOnClickListener {
            val gid = app.syncEngine.status.value.groupId
            if (gid.isNotBlank()) {
                app.clipboardController.copyFromHistoryLocally(
                    ProtocolConstants.KIND_TEXT,
                    ProtocolConstants.MIME_TEXT_PLAIN,
                    gid,
                    null,
                    null
                )
                Toast.makeText(this, "已复制组 ID", Toast.LENGTH_SHORT).show()
            }
        }

        binding.btnScanQr.setOnClickListener {
            if (!guardNotSwitchingRoom()) return@setOnClickListener
            val opts = ScanOptions().apply {
                setCaptureActivity(PortraitCaptureActivity::class.java)
                setDesiredBarcodeFormats(ScanOptions.QR_CODE)
                setPrompt("将 Windows 端配对二维码放入框内")
                setBeepEnabled(false)
                setOrientationLocked(true)
            }
            qrScanLauncher.launch(opts)
        }

        binding.btnSaveSettings.setOnClickListener {
            if (!guardNotSwitchingRoom("正在切换房间，请稍后再保存设置")) return@setOnClickListener
            saveSettingsFromUi()
        }

        binding.switchRelayEnabled.setOnCheckedChangeListener { _, isChecked ->
            binding.layoutRelayFields.visibility = if (isChecked) View.VISIBLE else View.GONE
            updateRelayUrlPreview(binding.etRelayUrl.text?.toString().orEmpty())
            if (loadingSettingsUi || isChecked == app.configStore.current.relayEnabled) return@setOnCheckedChangeListener
            applyRelaySwitch(isChecked)
        }

        binding.switchP2pEnabled.setOnCheckedChangeListener { _, isChecked ->
            if (loadingSettingsUi || isChecked == app.configStore.current.p2pEnabled) return@setOnCheckedChangeListener
            applyP2pSwitch(isChecked)
        }

        listOf(binding.etDeviceName, binding.etRelayUrl, binding.etRelayToken, binding.etCustomStunServers, binding.etLanHint).forEach { field ->
            field.doAfterTextChanged {
                if (field === binding.etRelayUrl) updateRelayUrlPreview(it?.toString().orEmpty())
                refreshSettingsSaveButton()
            }
        }

        binding.headerRelaySettings.setOnClickListener {
            setRelaySettingsExpanded(!relaySettingsExpanded)
        }

        binding.headerAdvancedSettings.setOnClickListener {
            advancedSettingsExpanded = !advancedSettingsExpanded
            binding.layoutAdvancedSettings.visibility = if (advancedSettingsExpanded) View.VISIBLE else View.GONE
            binding.ivAdvancedChevron.animate()
                .rotation(if (advancedSettingsExpanded) 180f else 0f)
                .setDuration(150L)
                .start()
        }

        binding.btnGuideBattery.setOnClickListener {
            requestBatteryOptimizationWhitelist()
        }
        binding.btnSettingsBattery.setOnClickListener {
            requestBatteryOptimizationWhitelist()
        }
        binding.btnGuideAutoStart.setOnClickListener {
            openAutoStartSettingsPage()
        }
        binding.btnSettingsAutoStart.setOnClickListener {
            openAutoStartSettingsPage()
        }
        binding.btnAppUpdateAction.setOnClickListener {
            handleAppUpdateActionClick()
        }
        binding.btnOpenProjectRepo.setOnClickListener {
            openProjectRepository()
        }
        binding.switchAutoCheckUpdates.setOnCheckedChangeListener { _, isChecked ->
            if (loadingSettingsUi) return@setOnCheckedChangeListener
            val cur = app.configStore.current
            if (cur.autoCheckUpdatesOnStartup != isChecked) {
                app.configStore.save(cur.copy(autoCheckUpdatesOnStartup = isChecked))
            }
            Toast.makeText(
                this,
                if (isChecked) "已开启启动自动检查更新" else "已关闭启动自动检查更新",
                Toast.LENGTH_SHORT
            ).show()
        }
        binding.btnGuideAutoStartConfirm.setOnClickListener {
            app.configStore.setAutoStartConfirmed(true)
            refreshKeepAliveUi()
            Toast.makeText(this, "已确认开启系统自启动", Toast.LENGTH_SHORT).show()
        }
        binding.switchExcludeFromRecents.setOnCheckedChangeListener { _, isChecked ->
            if (loadingSettingsUi) return@setOnCheckedChangeListener
            val cur = app.configStore.current
            if (cur.excludeFromRecents != isChecked) {
                app.configStore.save(cur.copy(excludeFromRecents = isChecked))
            }
            applyExcludeFromRecents(isChecked)
            Toast.makeText(
                this,
                if (isChecked) "已从最近任务隐藏（切回桌面后生效）" else "已恢复在最近任务显示",
                Toast.LENGTH_SHORT
            ).show()
        }

        binding.btnCopySyncKey.setOnClickListener {
            if (!guardNotSwitchingRoom()) return@setOnClickListener
            val key = app.configStore.current.syncKey
            if (key.isBlank()) return@setOnClickListener
            app.clipboardController.copyFromHistoryLocally(
                ProtocolConstants.KIND_TEXT,
                ProtocolConstants.MIME_TEXT_PLAIN,
                key,
                null,
                null
            )
            Toast.makeText(this, "已复制房间密码", Toast.LENGTH_SHORT).show()
        }

        binding.btnShareTodayLog.setOnClickListener {
            shareTodayLogFile()
        }
    }

    private fun shareTodayLogFile() {
        val logFile = AppLogger.getTodayLogFile()
        if (logFile == null || !logFile.exists()) {
            Toast.makeText(this, "今日暂无日志文件", Toast.LENGTH_SHORT).show()
            return
        }
        runCatching {
            val uri = FileProvider.getUriForFile(this, "$packageName.fileprovider", logFile)
            val shareIntent = Intent(Intent.ACTION_SEND).apply {
                type = "text/plain"
                putExtra(Intent.EXTRA_STREAM, uri)
                putExtra(Intent.EXTRA_SUBJECT, logFile.name)
                addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
            }
            startActivity(Intent.createChooser(shareIntent, "导出或查看 ${logFile.name}"))
        }.onFailure {
            Toast.makeText(this, "无法导出日志：${it.message}", Toast.LENGTH_LONG).show()
        }
    }

    private fun resolveSelectedFileTarget(): FileTargetDevice? {
        if (onlineFileTargets.isEmpty()) return null
        if (onlineFileTargets.size == 1) return onlineFileTargets[0]
        return onlineFileTargets.firstOrNull { it.deviceId == selectedFileTargetId } ?: onlineFileTargets[0]
    }

    private fun updateOnlineFileTargets(targets: List<FileTargetDevice>) {
        onlineFileTargets = targets
        if (targets.isNotEmpty() && targets.none { it.deviceId == selectedFileTargetId }) {
            selectedFileTargetId = targets[0].deviceId
        }
        rebuildFileTargetSelector()
    }

    private fun rebuildFileTargetSelector() {
        if (onlineFileTargets.size == 1) {
            val only = onlineFileTargets[0]
            binding.layoutFileTargetSelector.visibility = View.GONE
            binding.tvFilesHeroSubtitle.text = if (only.hasLan) {
                "当前将经局域网发给 ${only.deviceName}"
            } else {
                "当前将经中转发给 ${only.deviceName}"
            }
            return
        }

        if (onlineFileTargets.isEmpty()) {
            binding.layoutFileTargetSelector.visibility = View.GONE
            binding.tvFilesHeroSubtitle.text = "支持多选，接收文件保存在 Download/ClipSync"
            return
        }

        binding.layoutFileTargetSelector.visibility = View.VISIBLE
        binding.tvFilesHeroSubtitle.text = "选择下方目标设备发送"
        binding.layoutFileTargetChips.removeAllViews()

        val dp = resources.displayMetrics.density
        for (device in onlineFileTargets) {
            val isSelected = device.deviceId == selectedFileTargetId
            val chip = TextView(this).apply {
                text = "${device.deviceName} · ${device.channelBadgeText}"
                setBackgroundResource(R.drawable.bg_pill_badge)
                backgroundTintList = ColorStateList.valueOf(
                    ContextCompat.getColor(
                        this@MainActivity,
                        if (isSelected) R.color.accent_emerald_soft else R.color.surface_card
                    )
                )
                setTextColor(
                    ContextCompat.getColor(
                        this@MainActivity,
                        if (isSelected) R.color.accent_emerald_text else R.color.text_secondary
                    )
                )
                textSize = 11.5f
                setTypeface(null, if (isSelected) Typeface.BOLD else Typeface.NORMAL)
                setPadding((10 * dp).toInt(), (5 * dp).toInt(), (10 * dp).toInt(), (5 * dp).toInt())
                isClickable = true
                isFocusable = true
                layoutParams = android.widget.LinearLayout.LayoutParams(
                    android.widget.LinearLayout.LayoutParams.WRAP_CONTENT,
                    android.widget.LinearLayout.LayoutParams.WRAP_CONTENT
                ).apply { marginEnd = (6 * dp).toInt() }
                setOnClickListener {
                    selectedFileTargetId = device.deviceId
                    app.configStore.saveLastFileTargetDeviceId(device.deviceId)
                    rebuildFileTargetSelector()
                }
            }
            binding.layoutFileTargetChips.addView(chip)
        }
    }

    private fun sendSelectedUris(uris: List<Uri>) {
        if (!guardNotSwitchingRoom("正在切换房间，请稍后再发送文件")) return
        val target = resolveSelectedFileTarget()
        val targetHint = target?.let { "给 ${it.deviceName} " }.orEmpty()
        Toast.makeText(
            this,
            if (uris.size == 1) "正在发送${targetHint}文件..." else "正在发送${targetHint}${uris.size} 个文件...",
            Toast.LENGTH_SHORT
        ).show()

        lifecycleScope.launch {
            val sources = withContext(Dispatchers.IO) {
                uris.mapNotNull { uri ->
                    val res = app.fileTransferStore.inspectFileUri(uri, preopenFd = false)
                    res.onFailure { err ->
                        runOnUiThread {
                            Toast.makeText(this@MainActivity, err.message ?: "读取文件失败", Toast.LENGTH_LONG).show()
                        }
                    }.getOrNull()
                }
            }
            if (sources.isNotEmpty()) {
                app.syncEngine.sendLocalFiles(
                    sources = sources,
                    targetDeviceId = target?.deviceId,
                    targetDeviceName = target?.deviceName
                ) { err ->
                    runOnUiThread { Toast.makeText(this@MainActivity, err, Toast.LENGTH_LONG).show() }
                }
            }
        }
    }

    private fun onLanDeviceActionClicked(device: ScannedLanDevice) {
        if (!guardNotSwitchingRoom()) return
        when {
            device.isConnected -> {
                app.syncEngine.disconnectLanDevice(device)
                Toast.makeText(this, "已断开 ${device.deviceName}", Toast.LENGTH_SHORT).show()
            }
            device.isSameGroup -> {
                val err = app.syncEngine.connectToLanDevice(device)
                if (err != null) {
                    Toast.makeText(this, err, Toast.LENGTH_LONG).show()
                } else {
                    loadConfigIntoUi(app.configStore.current)
                    Toast.makeText(this, "正在直连 ${device.deviceName} (${device.endpoint})...", Toast.LENGTH_SHORT).show()
                }
            }
            else -> {
                startInteractiveLanPairing(device)
            }
        }
    }

    private fun startInteractiveLanPairing(device: ScannedLanDevice) {
        if (!guardNotSwitchingRoom()) return
        activePairJob?.cancel()

        val sheetBinding = BottomSheetLanPairingBinding.inflate(layoutInflater)
        val dialog = createCeramicBottomSheet(sheetBinding.root)
        dialog.setCancelable(false)
        dialog.setCanceledOnTouchOutside(false)

        sheetBinding.tvLanPairTitle.text = "正在请求配对 ${device.deviceName}"
        sheetBinding.tvLanPairSubtitle.text = device.endpoint
        sheetBinding.tvLanPairWaitingMsg.text = "正在与 ${device.endpoint} 建立安全密钥交换通道..."
        sheetBinding.layoutLanPairWaiting.visibility = View.VISIBLE
        sheetBinding.layoutLanPairSas.visibility = View.GONE
        sheetBinding.btnLanPairCancel.setOnClickListener {
            activePairJob?.cancel()
            dialog.dismiss()
        }
        dialog.show()

        activePairJob = lifecycleScope.launch {
            val res = app.syncEngine.pairWithLanDevice(device) { sasCode, serverName ->
                val formatted = if (sasCode.length == 6) "${sasCode.substring(0, 3)} ${sasCode.substring(3)}" else sasCode
                runOnUiThread {
                    if (dialog.isShowing) {
                        sheetBinding.tvLanPairTitle.text = "请在电脑端确认配对"
                        sheetBinding.tvLanPairSubtitle.text = "$serverName · ${device.endpoint}"
                        sheetBinding.tvLanPairSasCode.text = formatted
                        sheetBinding.layoutLanPairWaiting.visibility = View.GONE
                        sheetBinding.layoutLanPairSas.visibility = View.VISIBLE
                    }
                }
            }
            if (dialog.isShowing) dialog.dismiss()
            res.onSuccess {
                loadConfigIntoUi(app.configStore.current)
                Toast.makeText(this@MainActivity, "已与 ${device.deviceName} 配对成功并开始连接", Toast.LENGTH_LONG).show()
            }.onFailure { err ->
                if (err !is kotlinx.coroutines.CancellationException) {
                    Toast.makeText(this@MainActivity, "配对失败：${err.message}", Toast.LENGTH_LONG).show()
                }
            }
        }
    }

    private fun openTransferredFile(item: FileTransferItem) {
        if (item.localUri.isBlank()) {
            Toast.makeText(this, "文件路径无效", Toast.LENGTH_SHORT).show()
            return
        }
        val uri = runCatching { Uri.parse(item.localUri) }.getOrNull()
        if (uri == null) {
            Toast.makeText(this, "文件路径无效", Toast.LENGTH_SHORT).show()
            return
        }

        lifecycleScope.launch {
            val precheckError = withContext(Dispatchers.IO) {
                try {
                    contentResolver.openAssetFileDescriptor(uri, "r")?.close()
                    null
                } catch (_: SecurityException) {
                    if (item.isIncoming) {
                        "无权访问该文件，请到 Download/ClipSync 目录中查看"
                    } else {
                        "原文件访问权限已失效，请在系统文件管理器或原应用中查看"
                    }
                } catch (_: java.io.FileNotFoundException) {
                    if (item.isIncoming) {
                        "文件已被移动或删除（原保存位置：Download/ClipSync）"
                    } else {
                        "原文件已被移动或删除"
                    }
                } catch (_: Throwable) {
                    // 部分虚拟文档提供方不支持 openAssetFileDescriptor，交由系统应用尝试打开
                    null
                }
            }
            if (isFinishing || isDestroyed) return@launch
            if (precheckError != null) {
                Toast.makeText(this@MainActivity, precheckError, Toast.LENGTH_LONG).show()
                return@launch
            }
            runCatching {
                val viewIntent = Intent(Intent.ACTION_VIEW).apply {
                    setDataAndType(uri, item.mime.ifBlank { "*/*" })
                    addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
                }
                startActivity(Intent.createChooser(viewIntent, "打开 ${item.fileName}"))
            }.onFailure {
                val fallbackMsg = if (item.isIncoming) {
                    "未找到可打开该文件的应用，文件位于 Download/ClipSync"
                } else {
                    "未找到可打开该文件的应用"
                }
                Toast.makeText(this@MainActivity, fallbackMsg, Toast.LENGTH_LONG).show()
            }
        }
    }

    private fun observeState() {
        lifecycleScope.launch {
            app.syncEngine.status.collect { snap ->
                binding.tvStatusTitle.text = snap.summaryText
                binding.tvStatusDetail.text = snap.detailText.ifBlank { "等待设备连接" }
                val (dotColor, haloColor) = when (snap.level) {
                    StatusLevel.LanDirect -> 0xFF00B386.toInt() to 0xFFCCF3E8.toInt()
                    StatusLevel.RelayOnline -> 0xFF2563EB.toInt() to 0xFFDBEAFE.toInt()
                    StatusLevel.Connecting -> 0xFFF59E0B.toInt() to 0xFFFEF3C7.toInt()
                    StatusLevel.Error -> 0xFFEF4444.toInt() to 0xFFFEE2E2.toInt()
                    else -> 0xFF64748B.toInt() to 0xFFE2E8F0.toInt()
                }
                binding.viewStatusDot.backgroundTintList = ColorStateList.valueOf(dotColor)
                binding.viewStatusHalo.backgroundTintList = ColorStateList.valueOf(haloColor)
                binding.tvGroupId.text = snap.groupId.ifBlank { "尚未配对" }
                binding.btnCopyGroupId.visibility = if (snap.groupId.isBlank()) View.GONE else View.VISIBLE

                val showReconnect = snap.level == StatusLevel.Connecting ||
                    snap.level == StatusLevel.Error ||
                    snap.relayLevel == RelayStatusLevel.Error
                binding.btnReconnect.visibility = if (showReconnect) View.VISIBLE else View.GONE

                val (relayBgRes, relayFgRes) = when (snap.relayLevel) {
                    RelayStatusLevel.Connected -> R.color.accent_emerald_soft to R.color.accent_emerald_text
                    RelayStatusLevel.Connecting -> R.color.amber_soft to R.color.amber_text
                    RelayStatusLevel.Error -> R.color.rose_soft to R.color.rose_text
                    RelayStatusLevel.Disabled -> R.color.slate_soft to R.color.slate_text
                }
                val relayBg = ContextCompat.getColor(this@MainActivity, relayBgRes)
                val relayFg = ContextCompat.getColor(this@MainActivity, relayFgRes)
                updateRelayBadge()
                binding.tvRelayStatusBadge.backgroundTintList = ColorStateList.valueOf(relayBg)
                binding.tvRelayStatusBadge.setTextColor(relayFg)

                val showRelayBanner = snap.relayLevel != RelayStatusLevel.Disabled
                binding.tvRelayLiveStatus.visibility = if (showRelayBanner) View.VISIBLE else View.GONE
                if (showRelayBanner) {
                    binding.tvRelayLiveStatus.text = snap.relayDetailText
                    binding.tvRelayLiveStatus.backgroundTintList = ColorStateList.valueOf(relayBg)
                    binding.tvRelayLiveStatus.setTextColor(relayFg)
                }

                // Pairing page: Relay Online Devices card
                binding.cardRelayPeers.visibility = if (showRelayBanner) View.VISIBLE else View.GONE
                if (showRelayBanner) {
                    binding.tvRelayPeersBadge.text = snap.relayBadgeText
                    binding.tvRelayPeersBadge.backgroundTintList = ColorStateList.valueOf(relayBg)
                    binding.tvRelayPeersBadge.setTextColor(relayFg)
                    binding.tvRelayPeersSubtitle.text = snap.relayDetailText

                    val peers = snap.relayPeers
                    if (peers.isEmpty()) {
                        binding.tvEmptyRelayPeers.visibility = View.VISIBLE
                        binding.layoutRelayPeersList.visibility = View.GONE
                        binding.tvEmptyRelayPeers.text = if (snap.relayLevel == RelayStatusLevel.Connected) {
                            "请确认其他设备已上线，并使用相同的中转地址和配对口令。"
                        } else {
                            snap.relayDetailText
                        }
                    } else {
                        binding.tvEmptyRelayPeers.visibility = View.GONE
                        binding.layoutRelayPeersList.visibility = View.VISIBLE
                        binding.layoutRelayPeersList.removeAllViews()
                        val dp = resources.displayMetrics.density
                        for (peer in peers) {
                            val row = android.widget.LinearLayout(this@MainActivity).apply {
                                orientation = android.widget.LinearLayout.HORIZONTAL
                                gravity = android.view.Gravity.CENTER_VERTICAL
                                setBackgroundResource(R.drawable.bg_soft_container)
                                backgroundTintList = ColorStateList.valueOf(
                                    ContextCompat.getColor(this@MainActivity, R.color.canvas_bg)
                                )
                                setPadding((12 * dp).toInt(), (10 * dp).toInt(), (12 * dp).toInt(), (10 * dp).toInt())
                                layoutParams = android.widget.LinearLayout.LayoutParams(
                                    android.widget.LinearLayout.LayoutParams.MATCH_PARENT,
                                    android.widget.LinearLayout.LayoutParams.WRAP_CONTENT
                                ).apply { bottomMargin = (8 * dp).toInt() }
                            }
                            val textCol = android.widget.LinearLayout(this@MainActivity).apply {
                                orientation = android.widget.LinearLayout.VERTICAL
                                layoutParams = android.widget.LinearLayout.LayoutParams(
                                    0,
                                    android.widget.LinearLayout.LayoutParams.WRAP_CONTENT,
                                    1f
                                ).apply { marginEnd = (8 * dp).toInt() }
                            }
                            val tvName = TextView(this@MainActivity).apply {
                                text = peer.deviceName.ifBlank { peer.deviceId }
                                setTextColor(ContextCompat.getColor(this@MainActivity, R.color.text_primary))
                                textSize = 13.5f
                                setTypeface(null, Typeface.BOLD)
                            }
                            val platformLabel = if (peer.platform.equals(ProtocolConstants.PLATFORM_ANDROID, true)) "Android" else "Windows"
                            val tvMeta = TextView(this@MainActivity).apply {
                                text = "$platformLabel · 中转在线"
                                setTextColor(ContextCompat.getColor(this@MainActivity, R.color.text_muted))
                                textSize = 11.5f
                            }
                            textCol.addView(tvName)
                            textCol.addView(tvMeta)

                            val tvPill = TextView(this@MainActivity).apply {
                                text = "中转在线"
                                setBackgroundResource(R.drawable.bg_pill_badge)
                                backgroundTintList = ColorStateList.valueOf(
                                    ContextCompat.getColor(this@MainActivity, R.color.blue_soft)
                                )
                                setTextColor(ContextCompat.getColor(this@MainActivity, R.color.blue_text))
                                textSize = 10.5f
                                setTypeface(null, Typeface.BOLD)
                                setPadding((8 * dp).toInt(), (3 * dp).toInt(), (8 * dp).toInt(), (3 * dp).toInt())
                            }
                            row.addView(textCol)
                            row.addView(tvPill)
                            binding.layoutRelayPeersList.addView(row)
                        }
                    }
                }
                updateOnlineFileTargets(snap.onlineFileTargets)
                val pillLp = binding.statusPill.layoutParams as? android.view.ViewGroup.MarginLayoutParams
                if (pillLp != null) {
                    val endMarginPx = if (showReconnect) (8 * resources.displayMetrics.density).toInt() else 0
                    if (pillLp.marginEnd != endMarginPx) {
                        pillLp.marginEnd = endMarginPx
                        binding.statusPill.layoutParams = pillLp
                    }
                }
            }
        }

        lifecycleScope.launch {
            app.backgroundMonitor.status.collect { mon ->
                val (badgeBgRes, badgeFgRes, iconTintRes) = when (mon.badgeLevel) {
                    MonitorBadgeLevel.ACTIVE -> Triple(
                        R.color.accent_emerald_soft,
                        R.color.accent_emerald_text,
                        R.color.accent_emerald_text
                    )
                    MonitorBadgeLevel.WARNING -> Triple(
                        R.color.amber_soft,
                        R.color.amber_text,
                        R.color.amber_text
                    )
                    MonitorBadgeLevel.NEUTRAL -> Triple(
                        R.color.slate_soft,
                        R.color.slate_text,
                        R.color.text_muted
                    )
                }

                binding.tvMonitorStatusBadge.text = mon.badgeText
                binding.tvMonitorStatusBadge.backgroundTintList =
                    ColorStateList.valueOf(ContextCompat.getColor(this@MainActivity, badgeBgRes))
                binding.tvMonitorStatusBadge.setTextColor(ContextCompat.getColor(this@MainActivity, badgeFgRes))
                binding.ivMonitorIcon.imageTintList =
                    ColorStateList.valueOf(ContextCompat.getColor(this@MainActivity, iconTintRes))

                applyFilterChipStyle(binding.chipModeWireless, mon.mode == BackgroundSyncMode.WIRELESS_ADB)
                applyFilterChipStyle(binding.chipModePcUsb, mon.mode == BackgroundSyncMode.PC_ADB)
                applyFilterChipStyle(binding.chipModeShizuku, mon.mode == BackgroundSyncMode.SHIZUKU)
                binding.chipModeWireless.alpha = if (mon.wirelessAdbSupported) 1f else 0.45f
                binding.chipModeShizuku.text = when {
                    mon.shizukuRunning -> "Shizuku · 运行"
                    mon.shizukuInstalled -> "Shizuku · 已装"
                    else -> "Shizuku"
                }

                binding.tvMonitorDetail.text = mon.detailText

                val actionText = mon.primaryActionText
                binding.btnMonitorAction.visibility = if (actionText.isNullOrBlank()) View.GONE else View.VISIBLE
                if (!actionText.isNullOrBlank()) {
                    binding.btnMonitorAction.text = actionText
                    binding.btnMonitorAction.isEnabled = !mon.connecting || mon.pairingSearching
                    binding.btnMonitorAction.alpha = if (!mon.connecting || mon.pairingSearching) 1f else 0.55f
                }

                binding.layoutManualPush.visibility = if (mon.active) View.GONE else View.VISIBLE

                if (mon.selectedModeActive && mon.mode == BackgroundSyncMode.WIRELESS_ADB && activeWirelessSheet?.isShowing == true) {
                    activeWirelessSheet?.dismiss()
                    Toast.makeText(this@MainActivity, "内置无线调试已激活，后台自动同步已开启", Toast.LENGTH_SHORT).show()
                }
            }
        }

        lifecycleScope.launch {
            app.backgroundMonitor.modeSwitchedEvents.collect { event ->
                if (!lifecycle.currentState.isAtLeast(androidx.lifecycle.Lifecycle.State.STARTED)) return@collect
                val msg = if (event.active) {
                    "已切换为「${event.mode.shortLabel}」，后台自动同步运行中"
                } else {
                    "已切换为「${event.mode.shortLabel}」"
                }
                Toast.makeText(this@MainActivity, msg, Toast.LENGTH_SHORT).show()
            }
        }

        lifecycleScope.launch {
            combine(
                AdbPairingService.isRunning,
                AdbPairingService.statusMessage,
                AdbPairingService.discoveredHost,
                AdbPairingService.discoveredPort
            ) { running, msg, host, port ->
                Quad(running, msg, host, port)
            }.collect { (running, msg, host, port) ->
                activeWirelessSheetBinding?.let { sb ->
                    renderWirelessPairingSheetState(sb, running, msg, host, port)
                }
            }
        }

        lifecycleScope.launch {
            var lastQuery = ""
            combine(
                app.historyStore.dataVersion,
                historySearchQuery,
                historyFilter,
                app.configStore.config
            ) { ver, query, filter, cfg ->
                Triple(ver, Pair(query, filter), cfg.historyRetentionHours)
            }.collectLatest { (_, queryAndFilter, retentionHours) ->
                val (query, filter) = queryAndFilter
                val kindStr = when (filter) {
                    HistoryFilter.TEXT -> ProtocolConstants.KIND_TEXT
                    HistoryFilter.IMAGE -> ProtocolConstants.KIND_IMAGE
                    HistoryFilter.ALL -> "all"
                }

                // Debounce only when user is actively typing search text
                if (query != lastQuery) {
                    lastQuery = query
                    if (query.isNotEmpty()) delay(180L)
                }

                val page = withContext(Dispatchers.IO) {
                    app.historyStore.queryPage(query, kindStr, historyPageSize, 0)
                }

                activeQueryText = query
                activeQueryKind = kindStr
                activeRetentionHours = retentionHours
                loadedHistoryItems = page.items
                historyTotalCount = page.totalCount
                historyHasMore = page.hasMore
                historyLoadingMore = false
                renderHistoryUi()
            }
        }

        lifecycleScope.launch {
            app.fileTransferStore.items.collect { list ->
                fileAdapter.submitList(list)
                val hasItems = list.isNotEmpty()
                binding.rvFiles.visibility = if (hasItems) View.VISIBLE else View.GONE
                binding.emptyFilesCard.visibility = if (hasItems) View.GONE else View.VISIBLE
            }
        }

        lifecycleScope.launch {
            app.syncEngine.discoveredLanDevices.collect { devices ->
                val sameRoomOnly = devices.filter { it.isConnected || it.isSameGroup }
                lanDeviceAdapter.submitList(sameRoomOnly)
                val hasDevices = sameRoomOnly.isNotEmpty()
                binding.cardLanDevices.visibility = if (hasDevices) View.VISIBLE else View.GONE
                binding.rvLanDevices.visibility = if (hasDevices) View.VISIBLE else View.GONE
                binding.tvEmptyLanDevices.visibility = View.GONE
            }
        }

        lifecycleScope.launch {
            app.syncEngine.lobbyRooms.collect { rooms ->
                lobbyRoomAdapter.submitList(rooms)
                val hasRooms = rooms.isNotEmpty()
                binding.rvLobbyRooms.visibility = if (hasRooms) View.VISIBLE else View.GONE
                binding.tvEmptyLobbyRooms.visibility = if (hasRooms) View.GONE else View.VISIBLE
            }
        }

        lifecycleScope.launch {
            app.syncEngine.relayLobbyNotice.collect { notice ->
                if (notice.isNullOrBlank()) {
                    binding.tvLobbyRelayNotice.visibility = View.GONE
                } else {
                    binding.tvLobbyRelayNotice.text = notice
                    binding.tvLobbyRelayNotice.visibility = View.VISIBLE
                }
            }
        }

        lifecycleScope.launch {
            app.syncEngine.isScanningLan.collect { scanning ->
                val enabled = !scanning && !app.syncEngine.isSwitchingRoom
                binding.btnScanLanDevices.isEnabled = enabled
                binding.btnScanLanDevices.alpha = if (enabled) 1f else 0.45f
                binding.btnScanLanDevices.text = if (scanning) "刷新中..." else "刷新"
            }
        }

        lifecycleScope.launch {
            app.syncEngine.switchingRoomLabel.collect { label ->
                applyRoomSwitchingUi(label)
            }
        }

        lifecycleScope.launch {
            app.syncEngine.userNotices.collect { msg ->
                Toast.makeText(this@MainActivity, msg, Toast.LENGTH_SHORT).show()
            }
        }

        lifecycleScope.launch {
            app.configStore.config.collect { cfg ->
                loadRoomUi(cfg)
            }
        }
    }

    private fun loadMoreHistoryPage() {
        if (historyLoadingMore || !historyHasMore) return
        val q = activeQueryText
        val k = activeQueryKind
        val offset = loadedHistoryItems.size
        historyLoadingMore = true

        lifecycleScope.launch {
            try {
                val page = withContext(Dispatchers.IO) {
                    app.historyStore.queryPage(q, k, historyPageSize, offset)
                }
                if (q != activeQueryText || k != activeQueryKind) return@launch
                val seen = loadedHistoryItems.mapTo(HashSet()) { it.eventId }
                val merged = loadedHistoryItems + page.items.filter { seen.add(it.eventId) }
                loadedHistoryItems = merged
                historyTotalCount = page.totalCount
                historyHasMore = page.hasMore
                renderHistoryUi()
            } finally {
                historyLoadingMore = false
            }
        }
    }

    private fun renderHistoryUi() {
        val isFiltering = activeQueryText.isNotBlank() || activeQueryKind != "all"
        val retentionLabel = AppConfig.formatRetentionLabel(activeRetentionHours)
        historyAdapter.submitList(loadedHistoryItems)
        val hasItems = loadedHistoryItems.isNotEmpty()
        binding.historyActionRow.visibility = if (historyTotalCount > 0) View.VISIBLE else View.GONE
        val moreMark = if (historyHasMore) "+" else ""
        binding.tvHistorySummary.text = if (isFiltering) {
            "匹配 ${loadedHistoryItems.size}$moreMark / 共 $historyTotalCount 条"
        } else {
            val loadedNote = if (historyHasMore) "（已加载 ${loadedHistoryItems.size}）" else ""
            "共 $historyTotalCount 条$loadedNote · 保留 $retentionLabel"
        }
        binding.rvHistory.visibility = if (hasItems) View.VISIBLE else View.GONE
        binding.emptyStateCard.visibility = if (hasItems) View.GONE else View.VISIBLE
        if (!hasItems && isFiltering && historyTotalCount > 0) {
            binding.tvEmptyHistoryTitle.text = "未找到匹配记录"
            binding.tvEmptyHistorySubtitle.text = "试试更换关键词或切换类型筛选"
        } else {
            binding.tvEmptyHistoryTitle.text = "暂无剪贴板记录"
            binding.tvEmptyHistorySubtitle.text = "复制文本或图片后会自动同步到这里"
        }
    }

    private fun selectHistoryFilter(filter: HistoryFilter) {
        historyFilter.value = filter
        applyFilterChipStyle(binding.chipFilterAll, filter == HistoryFilter.ALL)
        applyFilterChipStyle(binding.chipFilterText, filter == HistoryFilter.TEXT)
        applyFilterChipStyle(binding.chipFilterImage, filter == HistoryFilter.IMAGE)
    }

    private fun applyFilterChipStyle(view: TextView, active: Boolean) {
        view.setBackgroundResource(if (active) R.drawable.bg_segmented_active else 0)
        view.setTextColor(ContextCompat.getColor(this, if (active) R.color.text_primary else R.color.text_muted))
        view.setTypeface(null, if (active) Typeface.BOLD else Typeface.NORMAL)
    }

    private fun saveRetentionHours(hours: Int) {
        val current = app.configStore.current
        if (hours == current.historyRetentionHours) return
        app.configStore.save(current.copy(historyRetentionHours = hours))
        selectRetentionHours(hours)
        lifecycleScope.launch(Dispatchers.IO) {
            app.historyStore.setRetentionHours(app.configStore.current.historyRetentionHours)
        }
    }

    private fun selectRetentionHours(hours: Int) {
        val selectedRetentionHours = AppConfig.normalizeRetentionHours(hours)
        applyFilterChipStyle(binding.chipRetention24h, selectedRetentionHours == 24)
        applyFilterChipStyle(binding.chipRetention3d, selectedRetentionHours == 72)
        applyFilterChipStyle(binding.chipRetention7d, selectedRetentionHours == 168)
        applyFilterChipStyle(binding.chipRetention30d, selectedRetentionHours == 720)
        applyFilterChipStyle(binding.chipRetentionForever, selectedRetentionHours == 0)
    }

    private fun showClearFilesBottomSheet(
        finishedCount: Int,
        inProgressCount: Int,
        deletableReceivedCount: Int
    ) {
        val sheetBinding = BottomSheetClearFilesBinding.inflate(layoutInflater)
        val dialog = createCeramicBottomSheet(sheetBinding.root)

        sheetBinding.tvClearFilesSubtitle.text = if (inProgressCount > 0) {
            "将清空本机 $finishedCount 条已完成记录（保留 $inProgressCount 个进行中/已暂停任务）"
        } else {
            "将清空本机 $finishedCount 条已完成的文件传输记录"
        }

        if (deletableReceivedCount > 0) {
            sheetBinding.layoutClearFilesDeleteLocalOption.visibility = View.VISIBLE
            sheetBinding.tvClearFilesRecordOnlyHint.visibility = View.GONE
            sheetBinding.tvClearFilesDeleteLocalTitle.text = "同时删除手机中已收到的 $deletableReceivedCount 个文件"
            sheetBinding.cbClearFilesDeleteLocal.isChecked = false
            sheetBinding.layoutClearFilesDeleteLocalOption.setOnClickListener {
                sheetBinding.cbClearFilesDeleteLocal.isChecked = !sheetBinding.cbClearFilesDeleteLocal.isChecked
            }
        } else {
            sheetBinding.layoutClearFilesDeleteLocalOption.visibility = View.GONE
            sheetBinding.tvClearFilesRecordOnlyHint.visibility = View.VISIBLE
            sheetBinding.cbClearFilesDeleteLocal.isChecked = false
        }

        sheetBinding.btnClearFilesCancel.setOnClickListener { dialog.dismiss() }
        sheetBinding.btnClearFilesConfirm.setOnClickListener {
            val deleteLocalFiles = deletableReceivedCount > 0 && sheetBinding.cbClearFilesDeleteLocal.isChecked
            dialog.dismiss()
            lifecycleScope.launch {
                val res = withContext(Dispatchers.IO) {
                    val toClear = app.fileTransferStore.items.value.filter { !it.isInProgress && !it.isPaused }
                    for (item in toClear) {
                        if (item.canResume || !item.resumeKey.isNullOrBlank()) {
                            app.syncEngine.deletePartialForFileTransfer(item.resumeKey, item.eventId)
                        }
                    }
                    app.fileTransferStore.clearFinishedWithResult(deleteLocalFiles)
                }
                if (isFinishing || isDestroyed) return@launch
                val msg = when {
                    !deleteLocalFiles -> "已清空 ${res.removedRecordCount} 条已完成的文件记录"
                    res.failedLocalFileCount > 0 && res.deletedLocalFileCount > 0 ->
                        "已清空 ${res.removedRecordCount} 条记录，删除 ${res.deletedLocalFileCount} 个文件，${res.failedLocalFileCount} 个删除失败"
                    res.failedLocalFileCount > 0 ->
                        "已清空 ${res.removedRecordCount} 条记录，但 ${res.failedLocalFileCount} 个本地文件删除失败"
                    res.deletedLocalFileCount > 0 ->
                        "已清空 ${res.removedRecordCount} 条记录并删除 ${res.deletedLocalFileCount} 个已收到文件"
                    else -> "已清空 ${res.removedRecordCount} 条已完成的文件记录"
                }
                Toast.makeText(this@MainActivity, msg, Toast.LENGTH_SHORT).show()
            }
        }

        dialog.show()
    }

    private fun showClearHistoryBottomSheet(unpinnedCount: Int, pinnedCount: Int) {
        val sheetBinding = BottomSheetClearHistoryBinding.inflate(layoutInflater)
        val dialog = createCeramicBottomSheet(sheetBinding.root)

        sheetBinding.tvClearHistorySubtitle.text = if (pinnedCount > 0) {
            "将清空本机 $unpinnedCount 条未置顶记录（保留 $pinnedCount 条已置顶）"
        } else {
            "将清空本机 $unpinnedCount 条剪贴板记录及关联缓存图片"
        }
        sheetBinding.cbClearHistorySyncPeers.isChecked = true
        sheetBinding.layoutClearHistorySyncOption.setOnClickListener {
            sheetBinding.cbClearHistorySyncPeers.isChecked = !sheetBinding.cbClearHistorySyncPeers.isChecked
        }
        sheetBinding.btnClearHistoryCancel.setOnClickListener { dialog.dismiss() }
        sheetBinding.btnClearHistoryConfirm.setOnClickListener {
            val syncToPeers = sheetBinding.cbClearHistorySyncPeers.isChecked
            dialog.dismiss()
            lifecycleScope.launch {
                val (_, keptPinned, broadcasted) = withContext(Dispatchers.IO) {
                    app.syncEngine.clearUnpinnedHistorySuspend(syncToPeers)
                }
                if (isFinishing || isDestroyed) return@launch
                val msg = when {
                    broadcasted && keptPinned > 0 -> "已清空未置顶记录并同步至同房在线设备（保留 $keptPinned 条置顶）"
                    broadcasted -> "已清空剪贴板历史并同步移除同房在线设备对应记录"
                    keptPinned > 0 -> "已清空未置顶记录（保留 $keptPinned 条置顶）"
                    else -> "已清空剪贴板历史与缓存图片"
                }
                Toast.makeText(this@MainActivity, msg, Toast.LENGTH_SHORT).show()
            }
        }

        dialog.show()
    }

    private fun showCreateRoomDialog() {
        val sheetBinding = BottomSheetCreateRoomBinding.inflate(layoutInflater)
        val dialog = createCeramicBottomSheet(sheetBinding.root)

        sheetBinding.etCreateRoomName.filters = arrayOf(
            android.text.InputFilter.LengthFilter(RoomNameGenerator.MAX_LENGTH)
        )
        sheetBinding.etCreateRoomName.setText(app.syncEngine.pickUniqueRandomRoomName())
        sheetBinding.etCreateRoomPassword.setText(SyncCrypto.generateSyncKey())
        sheetBinding.cbCreateRoomVisible.isChecked = true

        sheetBinding.btnCreateRoomRandomName.setOnClickListener {
            sheetBinding.etCreateRoomName.setText(app.syncEngine.pickUniqueRandomRoomName())
            sheetBinding.tvCreateRoomError.visibility = View.GONE
        }
        sheetBinding.btnCreateRoomRandomPassword.setOnClickListener {
            sheetBinding.etCreateRoomPassword.setText(SyncCrypto.generateSyncKey())
            sheetBinding.tvCreateRoomError.visibility = View.GONE
        }
        sheetBinding.layoutCreateRoomVisibleOption.setOnClickListener {
            sheetBinding.cbCreateRoomVisible.isChecked = !sheetBinding.cbCreateRoomVisible.isChecked
        }

        sheetBinding.etCreateRoomName.doAfterTextChanged {
            sheetBinding.tvCreateRoomError.visibility = View.GONE
        }
        sheetBinding.etCreateRoomPassword.doAfterTextChanged {
            sheetBinding.tvCreateRoomError.visibility = View.GONE
        }
        sheetBinding.etCreateRoomPassword.setOnEditorActionListener { _, actionId, _ ->
            if (actionId == EditorInfo.IME_ACTION_DONE) {
                sheetBinding.btnCreateRoomConfirm.performClick()
                true
            } else {
                false
            }
        }

        fun setCheckingState(checking: Boolean) {
            sheetBinding.btnCreateRoomConfirm.isEnabled = !checking
            sheetBinding.btnCreateRoomConfirm.text = if (checking) "检查名称中..." else "创建并进入"
            sheetBinding.tilCreateRoomName.isEnabled = !checking
            sheetBinding.tilCreateRoomPassword.isEnabled = !checking
            sheetBinding.etCreateRoomName.isEnabled = !checking
            sheetBinding.etCreateRoomPassword.isEnabled = !checking
            sheetBinding.btnCreateRoomRandomName.isEnabled = !checking
            sheetBinding.btnCreateRoomRandomName.alpha = if (checking) 0.5f else 1f
            sheetBinding.btnCreateRoomRandomPassword.isEnabled = !checking
            sheetBinding.btnCreateRoomRandomPassword.alpha = if (checking) 0.5f else 1f
            sheetBinding.cbCreateRoomVisible.isEnabled = !checking
            sheetBinding.layoutCreateRoomVisibleOption.isEnabled = !checking
        }

        sheetBinding.btnCreateRoomCancel.setOnClickListener { dialog.dismiss() }
        sheetBinding.btnCreateRoomConfirm.setOnClickListener {
            val name = RoomNameGenerator.normalize(sheetBinding.etCreateRoomName.text?.toString(), "")
            val pwd = sheetBinding.etCreateRoomPassword.text?.toString()?.trim().orEmpty()
            if (name.isBlank()) {
                sheetBinding.tvCreateRoomError.text = "请输入房间名"
                sheetBinding.tvCreateRoomError.visibility = View.VISIBLE
                return@setOnClickListener
            }
            if (pwd.length < 8) {
                sheetBinding.tvCreateRoomError.text = "房间密码至少需要 8 位"
                sheetBinding.tvCreateRoomError.visibility = View.VISIBLE
                return@setOnClickListener
            }

            setCheckingState(true)
            sheetBinding.tvCreateRoomError.visibility = View.GONE

            lifecycleScope.launch {
                val (available, errMsg) = app.syncEngine.checkNewRoomNameAvailable(name)
                if (!dialog.isShowing) return@launch
                if (!available) {
                    setCheckingState(false)
                    sheetBinding.tvCreateRoomError.text = errMsg ?: "房间名「$name」已被占用"
                    sheetBinding.tvCreateRoomError.visibility = View.VISIBLE
                    return@launch
                }
                val visible = sheetBinding.cbCreateRoomVisible.isChecked
                dialog.dismiss()
                val updated = app.configStore.current
                    .withUpsertedCurrentRoom()
                    .withPairingKey(pwd, newRoomName = name, visibleInLobby = visible)
                switchRoomAndNotify(
                    updated = updated,
                    switchingLabel = "正在创建并进入房间「${updated.roomName}」...",
                    successToast = { cfg -> "已新建并进入房间「${cfg.roomName}」" }
                )
            }
        }

        dialog.show()
    }

    private fun showDirectJoinRoomDialog() {
        val sheetBinding = BottomSheetDirectJoinRoomBinding.inflate(layoutInflater)
        val dialog = createCeramicBottomSheet(sheetBinding.root)

        sheetBinding.cbDirectJoinFilesOnly.isChecked = false
        sheetBinding.layoutDirectJoinFilesOnlyOption.setOnClickListener {
            sheetBinding.cbDirectJoinFilesOnly.isChecked = !sheetBinding.cbDirectJoinFilesOnly.isChecked
        }
        sheetBinding.etDirectJoinPassword.doAfterTextChanged {
            sheetBinding.tvDirectJoinError.visibility = View.GONE
        }
        sheetBinding.etDirectJoinPassword.setOnEditorActionListener { _, actionId, _ ->
            if (actionId == EditorInfo.IME_ACTION_DONE) {
                sheetBinding.btnDirectJoinConfirm.performClick()
                true
            } else {
                false
            }
        }

        sheetBinding.btnDirectJoinCancel.setOnClickListener { dialog.dismiss() }
        sheetBinding.btnDirectJoinConfirm.setOnClickListener {
            val pwd = sheetBinding.etDirectJoinPassword.text?.toString()?.trim().orEmpty()
            if (pwd.length < 8) {
                sheetBinding.tvDirectJoinError.text = "房间密码至少需要 8 位"
                sheetBinding.tvDirectJoinError.visibility = View.VISIBLE
                return@setOnClickListener
            }

            val filesOnly = sheetBinding.cbDirectJoinFilesOnly.isChecked
            dialog.dismiss()
            val cur = app.configStore.current
            val targetGid = runCatching { SyncCrypto.deriveKeys(pwd).groupId }.getOrDefault("")
            val existingSaved = cur.savedRooms.firstOrNull { it.groupId.equals(targetGid, ignoreCase = true) }
            val initialName = existingSaved?.roomName?.takeIf { it.isNotBlank() }
                ?: app.syncEngine.pickUniqueRandomRoomName()
            val visible = existingSaved?.visibleInLobby ?: false

            val updated = cur.withUpsertedCurrentRoom()
                .withPairingKey(pwd, newRoomName = initialName, visibleInLobby = visible)
                .copy(syncEnabled = !filesOnly)
            switchRoomAndNotify(
                updated = updated,
                switchingLabel = "正在切换并连接目标房间...",
                successToast = { cfg ->
                    if (filesOnly) "已进入房间「${cfg.roomName}」（仅传文件）" else "已进入房间「${cfg.roomName}」"
                }
            )
        }

        dialog.show()
    }

    private fun setClipboardSyncEnabled(enabled: Boolean) {
        app.syncEngine.setSyncEnabled(enabled)
        loadingSettingsUi = true
        try {
            binding.switchSyncEnabled.isChecked = enabled
            binding.switchRoomClipboardSync.isChecked = enabled
            binding.cardClipboardPausedBanner.visibility = if (enabled) View.GONE else View.VISIBLE
        } finally {
            loadingSettingsUi = false
        }
        Toast.makeText(
            this,
            if (enabled) "已恢复剪贴板自动同步" else "已临时关闭剪贴板同步（传文件不受影响）",
            Toast.LENGTH_SHORT
        ).show()
    }

    private fun onLobbyRoomActionClicked(room: LobbyRoomItem) {
        if (!guardNotSwitchingRoom()) return
        if (room.canDirectConnectLan && !room.lanHost.isNullOrBlank() && room.lanWsPort > 0 && !room.lanDeviceId.isNullOrBlank()) {
            val dev = ScannedLanDevice(
                deviceId = room.lanDeviceId,
                deviceName = room.lanDeviceName ?: room.roomName,
                platform = ProtocolConstants.PLATFORM_WINDOWS,
                host = room.lanHost,
                wsPort = room.lanWsPort,
                groupId = "",
                isSameGroup = true,
                isConnected = false,
                roomName = room.roomName,
                publicRoomId = room.publicRoomId,
                peerCount = room.peerCount
            )
            onLanDeviceActionClicked(dev)
            return
        }

        val remembered = app.syncEngine.findMatchingSavedRoom(room)
        if (remembered != null && remembered.syncKey.trim().length >= 8) {
            if (autoJoiningLobbyRoom || !guardNotSwitchingRoom()) return
            autoJoiningLobbyRoom = true
            lifecycleScope.launch {
                var fallbackToDialogError: String? = null
                var finalToast: String? = null
                try {
                    val ran = app.syncEngine.runRoomSwitchExclusive(
                        label = "正在验证并进入房间「${room.roomName}」...",
                        waitForConnect = false
                    ) {
                        val res = app.syncEngine.verifyLobbyRoomPassword(room, remembered.syncKey)
                        if (res.success) {
                            app.syncEngine.updateSwitchingRoomLabel("正在切换到房间「${room.roomName}」...")
                            val cur = app.configStore.current
                            val lanEndpoint = if (room.hasLan && !room.lanHost.isNullOrBlank() && room.lanWsPort > 0) {
                                "${room.lanHost}:${room.lanWsPort}"
                            } else cur.lanHint

                            val updated = cur.withUpsertedCurrentRoom()
                                .withPairingKey(
                                    remembered.syncKey,
                                    newRoomName = room.roomName,
                                    visibleInLobby = remembered.visibleInLobby
                                )
                                .withCurrentRoomPublicId(room.publicRoomId)
                                .copy(lanHint = lanEndpoint)
                            if (lanEndpoint.isNotBlank()) app.configStore.saveLastLanEndpoint(lanEndpoint)
                            applyPairingWithoutToast(updated)
                            app.syncEngine.awaitInitialConnectSettled()
                            finalToast = "已直接进入房间「${app.configStore.current.roomName}」"
                        } else {
                            val err = res.errorMessage ?: "房间密码错误"
                            if (err.contains("密码错误") || err.contains("不匹配")) {
                                fallbackToDialogError = "本地记住的密码已不匹配，请输入新密码"
                            } else if (err.contains("已关闭") || err.contains("无人在线")) {
                                app.syncEngine.updateSwitchingRoomLabel("正在切换到房间「${remembered.roomName}」...")
                                val switched = app.configStore.current.withSwitchedSavedRoom(remembered)
                                applyPairingWithoutToast(switched)
                                app.syncEngine.awaitInitialConnectSettled()
                                finalToast = "已直接进入房间「${app.configStore.current.roomName}」"
                            } else {
                                finalToast = "直接进入「${room.roomName}」失败：$err"
                            }
                        }
                    }
                    if (!ran) {
                        Toast.makeText(this@MainActivity, "正在切换房间，请稍候...", Toast.LENGTH_SHORT).show()
                        return@launch
                    }
                    fallbackToDialogError?.let { showJoinLobbyRoomDialog(room, initialError = it) }
                    finalToast?.let { Toast.makeText(this@MainActivity, it, Toast.LENGTH_LONG).show() }
                } finally {
                    autoJoiningLobbyRoom = false
                }
            }
            return
        }

        showJoinLobbyRoomDialog(room)
    }

    private fun showJoinLobbyRoomDialog(room: LobbyRoomItem, initialError: String? = null) {
        val sheetBinding = BottomSheetJoinLobbyRoomBinding.inflate(layoutInflater)
        val dialog = createCeramicBottomSheet(sheetBinding.root)

        sheetBinding.tvJoinLobbyTitle.text = "进入房间「${room.roomName}」"
        sheetBinding.tvJoinLobbySourceBadge.text = room.sourceBadgeText
        val (badgeBgRes, badgeFgRes) = if (room.hasLan) {
            R.color.accent_emerald_soft to R.color.accent_emerald_text
        } else {
            R.color.blue_soft to R.color.blue_text
        }
        sheetBinding.tvJoinLobbySourceBadge.backgroundTintList =
            ColorStateList.valueOf(ContextCompat.getColor(this, badgeBgRes))
        sheetBinding.tvJoinLobbySourceBadge.setTextColor(ContextCompat.getColor(this, badgeFgRes))
        sheetBinding.tvJoinLobbyMeta.text = "${room.peerCount.coerceAtLeast(1)} 台在线 · 输入该房间密码即可加入"

        if (!initialError.isNullOrBlank()) {
            sheetBinding.tvJoinLobbyError.text = initialError
            sheetBinding.tvJoinLobbyError.visibility = View.VISIBLE
        } else {
            sheetBinding.tvJoinLobbyError.visibility = View.GONE
        }

        sheetBinding.cbJoinLobbyFilesOnly.isChecked = false
        sheetBinding.layoutJoinLobbyFilesOnlyOption.setOnClickListener {
            sheetBinding.cbJoinLobbyFilesOnly.isChecked = !sheetBinding.cbJoinLobbyFilesOnly.isChecked
        }
        sheetBinding.etJoinLobbyPassword.doAfterTextChanged {
            sheetBinding.tvJoinLobbyError.visibility = View.GONE
        }
        sheetBinding.etJoinLobbyPassword.setOnEditorActionListener { _, actionId, _ ->
            if (actionId == EditorInfo.IME_ACTION_DONE) {
                sheetBinding.btnJoinLobbyConfirm.performClick()
                true
            } else {
                false
            }
        }

        if (room.canRequestLanPair && !room.lanHost.isNullOrBlank() && !room.lanDeviceId.isNullOrBlank()) {
            sheetBinding.btnJoinLobbyLanPair.visibility = View.VISIBLE
            sheetBinding.btnJoinLobbyLanPair.setOnClickListener {
                dialog.dismiss()
                val dev = ScannedLanDevice(
                    deviceId = room.lanDeviceId,
                    deviceName = room.lanDeviceName ?: room.roomName,
                    platform = ProtocolConstants.PLATFORM_WINDOWS,
                    host = room.lanHost,
                    wsPort = room.lanWsPort,
                    groupId = "",
                    isSameGroup = false,
                    isConnected = false,
                    roomName = room.roomName,
                    publicRoomId = room.publicRoomId,
                    peerCount = room.peerCount
                )
                startInteractiveLanPairing(dev)
            }
        } else {
            sheetBinding.btnJoinLobbyLanPair.visibility = View.GONE
        }

        fun setVerifyingState(verifying: Boolean) {
            sheetBinding.btnJoinLobbyConfirm.isEnabled = !verifying
            sheetBinding.btnJoinLobbyConfirm.text = if (verifying) "校验中..." else "进入房间"
            sheetBinding.tilJoinLobbyPassword.isEnabled = !verifying
            sheetBinding.etJoinLobbyPassword.isEnabled = !verifying
            sheetBinding.cbJoinLobbyFilesOnly.isEnabled = !verifying
            sheetBinding.layoutJoinLobbyFilesOnlyOption.isEnabled = !verifying
            sheetBinding.btnJoinLobbyLanPair.isEnabled = !verifying
        }

        sheetBinding.btnJoinLobbyCancel.setOnClickListener { dialog.dismiss() }
        sheetBinding.btnJoinLobbyConfirm.setOnClickListener {
            val pwd = sheetBinding.etJoinLobbyPassword.text?.toString()?.trim().orEmpty()
            if (pwd.length < 8) {
                sheetBinding.tvJoinLobbyError.text = "房间密码至少需要 8 位"
                sheetBinding.tvJoinLobbyError.visibility = View.VISIBLE
                return@setOnClickListener
            }

            sheetBinding.tvJoinLobbyError.visibility = View.GONE
            setVerifyingState(true)

            lifecycleScope.launch {
                val res = app.syncEngine.verifyLobbyRoomPassword(room, pwd)
                if (!dialog.isShowing) return@launch
                if (res.success) {
                    val filesOnly = sheetBinding.cbJoinLobbyFilesOnly.isChecked
                    dialog.dismiss()
                    val cur = app.configStore.current
                    val lanEndpoint = if (room.hasLan && !room.lanHost.isNullOrBlank() && room.lanWsPort > 0) {
                        "${room.lanHost}:${room.lanWsPort}"
                    } else cur.lanHint

                    val targetGid = runCatching { SyncCrypto.deriveKeys(pwd).groupId }.getOrDefault("")
                    val existingSaved = cur.savedRooms.firstOrNull {
                        targetGid.isNotBlank() && it.groupId.equals(targetGid, ignoreCase = true)
                    }
                    val visible = existingSaved?.visibleInLobby ?: true
                    val updated = cur.withUpsertedCurrentRoom()
                        .withPairingKey(pwd, newRoomName = room.roomName, visibleInLobby = visible)
                        .withCurrentRoomPublicId(room.publicRoomId)
                        .copy(
                            syncEnabled = !filesOnly,
                            lanHint = lanEndpoint
                        )
                    if (lanEndpoint.isNotBlank()) app.configStore.saveLastLanEndpoint(lanEndpoint)
                    switchRoomAndNotify(
                        updated = updated,
                        switchingLabel = "正在进入房间「${room.roomName}」...",
                        successToast = { cfg ->
                            if (filesOnly) "已进入「${cfg.roomName}」（仅传文件）" else "已进入房间「${cfg.roomName}」"
                        }
                    )
                } else {
                    setVerifyingState(false)
                    sheetBinding.tvJoinLobbyError.text = res.errorMessage ?: "房间密码错误"
                    sheetBinding.tvJoinLobbyError.visibility = View.VISIBLE
                }
            }
        }

        dialog.show()
    }

    private fun rebuildSavedRoomsChips(config: AppConfig) {
        val rooms = config.savedRooms
        if (rooms.size < 2) {
            binding.layoutSavedRoomsSection.visibility = View.GONE
            return
        }
        binding.layoutSavedRoomsSection.visibility = View.VISIBLE
        binding.layoutSavedRoomsChips.removeAllViews()

        val currentGid = if (config.syncKey.isBlank()) "" else {
            runCatching { SyncCrypto.deriveKeys(config.syncKey).groupId }.getOrDefault("")
        }
        val dp = resources.displayMetrics.density
        for (saved in rooms) {
            val isCurrent = currentGid.isNotBlank() && saved.groupId.equals(currentGid, ignoreCase = true)
            val chip = TextView(this).apply {
                text = if (isCurrent) "✓ ${saved.roomName}" else saved.roomName
                setBackgroundResource(R.drawable.bg_pill_badge)
                backgroundTintList = ColorStateList.valueOf(
                    ContextCompat.getColor(
                        this@MainActivity,
                        if (isCurrent) R.color.accent_emerald_soft else R.color.canvas_bg
                    )
                )
                setTextColor(
                    ContextCompat.getColor(
                        this@MainActivity,
                        if (isCurrent) R.color.accent_emerald_text else R.color.text_secondary
                    )
                )
                textSize = 12f
                setTypeface(null, if (isCurrent) Typeface.BOLD else Typeface.NORMAL)
                setPadding((11 * dp).toInt(), (6 * dp).toInt(), (11 * dp).toInt(), (6 * dp).toInt())
                isClickable = !isCurrent
                isFocusable = !isCurrent
                layoutParams = LinearLayout.LayoutParams(
                    LinearLayout.LayoutParams.WRAP_CONTENT,
                    LinearLayout.LayoutParams.WRAP_CONTENT
                ).apply { marginEnd = (6 * dp).toInt() }

                if (!isCurrent) {
                    val switchingNow = app.syncEngine.isSwitchingRoom
                    isEnabled = !switchingNow
                    alpha = if (switchingNow) 0.5f else 1f
                    setOnClickListener {
                        if (!guardNotSwitchingRoom()) return@setOnClickListener
                        val switched = app.configStore.current.withSwitchedSavedRoom(saved)
                        switchRoomAndNotify(
                            updated = switched,
                            switchingLabel = "正在切换到房间「${switched.roomName}」...",
                            successToast = { cfg -> "已切换到房间「${cfg.roomName}」" }
                        )
                    }
                    setOnLongClickListener {
                        if (!guardNotSwitchingRoom()) return@setOnLongClickListener true
                        showCeramicConfirmSheet(
                            tone = ConfirmSheetTone.DANGER,
                            iconRes = R.drawable.ic_delete,
                            title = "移除常用房间",
                            subtitle = "房间「${saved.roomName}」",
                            message = "确定从「我的房间」移除该房间记录吗？（不影响其他设备，后续仍可通过密码或扫码重新进入）",
                            positiveText = "移除",
                            negativeText = "取消",
                            onPositive = {
                                if (!guardNotSwitchingRoom()) return@showCeramicConfirmSheet
                                val next = app.configStore.current.withoutSavedRoom(saved.groupId)
                                app.configStore.save(next)
                                loadRoomUi(next)
                                app.syncEngine.notifySavedRoomsChanged()
                                Toast.makeText(this@MainActivity, "已移除", Toast.LENGTH_SHORT).show()
                            }
                        )
                        true
                    }
                }
            }
            binding.layoutSavedRoomsChips.addView(chip)
        }
    }

    private fun loadRoomUi(config: AppConfig) {
        loadingSettingsUi = true
        try {
            binding.tvRoomNameValue.text = config.roomName.ifBlank { "未命名房间" }
            if (config.roomVisibleInLobby) {
                binding.tvRoomVisibilityBadge.text = "大厅公开"
                binding.tvRoomVisibilityBadge.backgroundTintList = ColorStateList.valueOf(
                    ContextCompat.getColor(this, R.color.accent_emerald_soft)
                )
                binding.tvRoomVisibilityBadge.setTextColor(ContextCompat.getColor(this, R.color.accent_emerald_text))
                binding.tvRoomMetaHint.text = "其他设备可在大厅看到房间名（仍需密码进入）· 创建后不可修改"
            } else {
                binding.tvRoomVisibilityBadge.text = "隐藏房间"
                binding.tvRoomVisibilityBadge.backgroundTintList = ColorStateList.valueOf(
                    ContextCompat.getColor(this, R.color.slate_soft)
                )
                binding.tvRoomVisibilityBadge.setTextColor(ContextCompat.getColor(this, R.color.slate_text))
                binding.tvRoomMetaHint.text = "仅可扫码或密码进房 · 创建后不可修改"
            }
            binding.tvSyncKeyValue.text = config.syncKey.ifBlank { "尚未进入房间" }
            binding.btnCopySyncKey.visibility = if (config.syncKey.isNotBlank()) View.VISIBLE else View.GONE
            binding.switchRoomClipboardSync.isChecked = config.syncEnabled
            binding.switchSyncEnabled.isChecked = config.syncEnabled
            binding.cardClipboardPausedBanner.visibility = if (config.syncEnabled) View.GONE else View.VISIBLE
        } finally {
            loadingSettingsUi = false
        }
        rebuildSavedRoomsChips(config)
    }

    private fun finishEditingKey() {
        currentFocus?.clearFocus()
        WindowCompat.getInsetsController(window, binding.root).hide(WindowInsetsCompat.Type.ime())
    }

    private fun guardNotSwitchingRoom(msg: String = "正在切换房间，请稍候..."): Boolean {
        if (!app.syncEngine.isSwitchingRoom) return true
        Toast.makeText(this, msg, Toast.LENGTH_SHORT).show()
        return false
    }

    private fun applyRoomSwitchingUi(label: String?) {
        val switching = !label.isNullOrBlank()
        if (switching) {
            binding.tvRoomSwitchingMessage.text = label
            binding.bannerRoomSwitching.visibility = View.VISIBLE
        } else {
            binding.bannerRoomSwitching.visibility = View.GONE
        }

        val interactiveAlpha = if (switching) 0.45f else 1f
        binding.btnDirectJoinRoom.isEnabled = !switching
        binding.btnDirectJoinRoom.alpha = interactiveAlpha
        binding.btnCreateNewRoom.isEnabled = !switching
        binding.btnCreateNewRoom.alpha = interactiveAlpha
        binding.btnCopySyncKey.isEnabled = !switching
        binding.btnCopySyncKey.alpha = interactiveAlpha
        binding.switchRoomClipboardSync.isEnabled = !switching
        binding.switchRoomClipboardSync.alpha = interactiveAlpha
        binding.switchSyncEnabled.isEnabled = !switching
        binding.switchSyncEnabled.alpha = interactiveAlpha
        binding.switchRelayEnabled.isEnabled = !switching
        binding.btnResumeClipboardSync.isEnabled = !switching
        binding.btnResumeClipboardSync.alpha = interactiveAlpha
        binding.btnScanQr.isEnabled = !switching
        binding.btnScanQr.alpha = interactiveAlpha
        val scanEnabled = !switching && !app.syncEngine.isScanningLan.value
        binding.btnScanLanDevices.isEnabled = scanEnabled
        binding.btnScanLanDevices.alpha = if (scanEnabled) 1f else 0.45f
        binding.btnReconnect.isEnabled = !switching
        binding.btnReconnect.alpha = interactiveAlpha
        binding.btnPushNow.isEnabled = !switching
        binding.btnPushNow.alpha = interactiveAlpha
        binding.btnPickFiles.isEnabled = !switching
        binding.btnPickFiles.alpha = interactiveAlpha
        binding.btnSaveSettings.isEnabled = !switching
        binding.btnSaveSettings.alpha = interactiveAlpha
        lobbyRoomAdapter.actionsEnabled = !switching

        for (i in 0 until binding.layoutSavedRoomsChips.childCount) {
            val child = binding.layoutSavedRoomsChips.getChildAt(i)
            child.isEnabled = !switching
            child.alpha = if (switching) 0.5f else 1f
        }
    }

    private fun applyPairingWithoutToast(updated: AppConfig) {
        val previous = app.configStore.current
        app.configStore.save(updated)
        if (previous.relayEnabled != updated.relayEnabled || previous.relayUrl != updated.relayUrl ||
            previous.relayToken != updated.relayToken || previous.lanHint != updated.lanHint) {
            loadConnectionFields(updated)
        }
        loadRoomUi(updated)
        finishEditingKey()
        app.syncEngine.applyConfigAndRestart(updated)
    }

    private fun switchRoomAndNotify(
        updated: AppConfig,
        switchingLabel: String,
        successToast: (AppConfig) -> String
    ) {
        lifecycleScope.launch {
            val ran = app.syncEngine.runRoomSwitchExclusive(switchingLabel) {
                applyPairingWithoutToast(updated)
            }
            if (!ran) {
                Toast.makeText(this@MainActivity, "正在切换房间，请稍候...", Toast.LENGTH_SHORT).show()
                return@launch
            }
            Toast.makeText(this@MainActivity, successToast(app.configStore.current), Toast.LENGTH_SHORT).show()
        }
    }

    private fun loadConnectionFields(config: AppConfig) {
        binding.switchRelayEnabled.isChecked = config.relayEnabled
        binding.layoutRelayFields.visibility = if (config.relayEnabled) View.VISIBLE else View.GONE
        binding.etRelayUrl.setText(config.relayUrl)
        updateRelayUrlPreview(config.relayUrl)
        binding.etRelayToken.setText(config.relayToken)
        binding.switchP2pEnabled.isChecked = config.p2pEnabled
        binding.etCustomStunServers.setText(config.customStunServers)
        binding.etLanHint.setText(config.lanHint)
        refreshSettingsSaveButton()
    }

    private fun loadConfigIntoUi(config: AppConfig) {
        loadingSettingsUi = true
        try {
            binding.etDeviceName.setText(config.deviceName)
            loadConnectionFields(config)
            binding.switchExcludeFromRecents.isChecked = config.excludeFromRecents
            binding.switchAutoCheckUpdates.isChecked = config.autoCheckUpdatesOnStartup
            selectRetentionHours(config.historyRetentionHours)
        } finally {
            loadingSettingsUi = false
        }
        loadRoomUi(config)
        refreshSettingsSaveButton()
    }

    private fun applyRelaySwitch(enabled: Boolean) {
        lifecycleScope.launch {
            val ran = app.syncEngine.runRoomSwitchExclusive("正在切换中转连接...", waitForConnect = false) {
                // 开关立即生效，连接只使用上次保存过的地址和口令。
                val updated = app.configStore.current.copy(relayEnabled = enabled)
                app.configStore.save(updated)
                app.syncEngine.applyRelaySwitch(updated)
                updateRelayBadge()
                if (enabled && updated.effectiveRelayUrl.isBlank()) {
                    binding.etRelayUrl.requestFocus()
                    binding.tilRelayUrl.helperText = "填写中转地址后，点右上角「保存」连接"
                }
            }
            if (!ran) {
                binding.switchRelayEnabled.isChecked = app.configStore.current.relayEnabled
                binding.layoutRelayFields.visibility = if (binding.switchRelayEnabled.isChecked) View.VISIBLE else View.GONE
            }
            refreshSettingsSaveButton()
        }
    }

    private fun applyP2pSwitch(enabled: Boolean) {
        lifecycleScope.launch {
            val ran = app.syncEngine.runRoomSwitchExclusive("正在应用 P2P 设置...", waitForConnect = false) {
                val cur = app.configStore.current
                if (cur.p2pEnabled != enabled) {
                    val updated = cur.copy(p2pEnabled = enabled)
                    app.configStore.save(updated)
                    app.syncEngine.applyP2pSwitch(updated)
                }
            }
            if (!ran) {
                loadingSettingsUi = true
                try {
                    binding.switchP2pEnabled.isChecked = app.configStore.current.p2pEnabled
                } finally {
                    loadingSettingsUi = false
                }
            } else {
                Toast.makeText(
                    this@MainActivity,
                    if (enabled) "已开启优先 P2P 文件直连" else "已关闭 P2P 文件直连（将走中转传输）",
                    Toast.LENGTH_SHORT
                ).show()
            }
            refreshSettingsSaveButton()
        }
    }

    private fun readSettingsInputs(current: AppConfig) = current.withSettingsInputs(
        name = binding.etDeviceName.text.toString(),
        url = binding.etRelayUrl.text.toString(),
        token = binding.etRelayToken.text.toString(),
        lan = binding.etLanHint.text.toString(),
        stunServers = binding.etCustomStunServers.text.toString()
    )

    private fun refreshSettingsSaveButton() {
        if (loadingSettingsUi) return
        val current = app.configStore.current
        val show = currentTab == MainTab.SETTINGS && readSettingsInputs(current) != current
        binding.btnSaveSettings.visibility = if (show) View.VISIBLE else View.GONE
        binding.statusPill.visibility = if (show) View.GONE else View.VISIBLE
    }

    private fun updateRelayBadge() {
        val saved = app.configStore.current
        binding.tvRelayStatusBadge.text = if (saved.relayEnabled && saved.effectiveRelayUrl.isBlank()) {
            "待配置"
        } else {
            app.syncEngine.status.value.relayBadgeText
        }
    }

    private fun saveSettingsFromUi() {
        val current = app.configStore.current
        val updated = readSettingsInputs(current)
        if (updated.relayEnabled && (updated.relayUrl != current.relayUrl || updated.relayToken != current.relayToken)) {
            val normalized = RelayUrlNormalizer.normalize(updated.relayUrl)
            if (normalized.isFailure) {
                val msg = normalized.exceptionOrNull()?.message ?: "已开启中转服务，请填写有效的域名或 IP:端口"
                setRelaySettingsExpanded(true)
                binding.etRelayUrl.requestFocus()
                Toast.makeText(this, msg, Toast.LENGTH_SHORT).show()
                return
            }
        }
        if (updated.lanHint.isNotBlank()) {
            val normalizedLan = RelayUrlNormalizer.normalizeLanWsUrl(updated.lanHint)
            if (normalizedLan.isFailure) {
                val msg = normalizedLan.exceptionOrNull()?.message ?: "局域网地址格式不正确，请填写 IP:端口"
                if (!advancedSettingsExpanded) {
                    advancedSettingsExpanded = true
                    binding.layoutAdvancedSettings.visibility = View.VISIBLE
                    binding.ivAdvancedChevron.rotation = 180f
                }
                binding.etLanHint.requestFocus()
                Toast.makeText(this, msg, Toast.LENGTH_SHORT).show()
                return
            }
        }

        lifecycleScope.launch {
            val ran = app.syncEngine.runRoomSwitchExclusive("正在保存设置并重新连接...") {
                app.configStore.save(updated)
                finishEditingKey()
                refreshSettingsSaveButton()
                app.syncEngine.applyConfigAndRestart(updated)
                updateRelayBadge()
            }
            if (!ran) {
                Toast.makeText(this@MainActivity, "正在切换房间，请稍候...", Toast.LENGTH_SHORT).show()
                return@launch
            }
            val notice = if (updated.syncKey.isBlank()) "设置已保存，请到「房间」页连接设备" else "设置已保存并重新连接"
            Toast.makeText(this@MainActivity, notice, Toast.LENGTH_SHORT).show()
        }
    }

    private fun updateRelayUrlPreview(rawInput: String) {
        val raw = rawInput.trim()
        if (raw.isEmpty()) {
            binding.tilRelayUrl.error = null
            binding.tilRelayUrl.helperText = "填域名或 IP:端口即可"
            return
        }
        val res = RelayUrlNormalizer.normalize(raw)
        res.onSuccess { normalized ->
            binding.tilRelayUrl.error = null
            binding.tilRelayUrl.helperText = "实际连接：$normalized"
        }.onFailure { err ->
            binding.tilRelayUrl.error = err.message ?: "中转地址格式不正确"
        }
    }

    private fun applyExcludeFromRecents(exclude: Boolean) {
        runCatching {
            val am = getSystemService(ACTIVITY_SERVICE) as ActivityManager
            am.appTasks.forEach { it.setExcludeFromRecents(exclude) }
        }
    }

    private fun refreshKeepAliveUi() {
        val batteryIgnored = KeepAliveNavigator.isIgnoringBatteryOptimizations(this)
        val detectedAutoStart = KeepAliveNavigator.checkAutoStartState(this)
        val autoStartDetectable = detectedAutoStart != AutoStartState.UNKNOWN
        val autoStartEnabled = when (detectedAutoStart) {
            AutoStartState.ENABLED -> {
                if (!app.configStore.isAutoStartConfirmed()) app.configStore.setAutoStartConfirmed(true)
                true
            }
            AutoStartState.DISABLED -> {
                if (app.configStore.isAutoStartConfirmed()) app.configStore.setAutoStartConfirmed(false)
                false
            }
            AutoStartState.UNKNOWN -> app.configStore.isAutoStartConfirmed()
        }
        val pendingCount = (if (batteryIgnored) 0 else 1) + (if (autoStartEnabled) 0 else 1)

        // Home screen prominent onboarding card (auto-hides once both are enabled; reappears immediately if turned off)
        binding.cardKeepAliveGuide.visibility = if (pendingCount > 0) View.VISIBLE else View.GONE
        if (pendingCount > 0) {
            binding.tvKeepAlivePendingCount.text = "待设 $pendingCount 项"
            binding.tvGuideBatteryDone.visibility = if (batteryIgnored) View.VISIBLE else View.GONE
            binding.btnGuideBattery.visibility = if (batteryIgnored) View.GONE else View.VISIBLE

            binding.tvGuideAutoStartDone.visibility = if (autoStartEnabled) View.VISIBLE else View.GONE
            binding.btnGuideAutoStart.visibility = if (autoStartEnabled) View.GONE else View.VISIBLE
            // Only show manual "已开" button on ROMs where system auto-start state cannot be queried automatically
            binding.btnGuideAutoStartConfirm.visibility =
                if (!autoStartEnabled && !autoStartDetectable) View.VISIBLE else View.GONE
        }

        // Permanent Settings keep-alive indicators
        if (batteryIgnored) {
            binding.tvSettingsBatteryStatus.text = "已开启 · 不会因省电断连"
            binding.tvSettingsBatteryStatus.setTextColor(ContextCompat.getColor(this, R.color.accent_emerald_text))
            binding.btnSettingsBattery.text = "查看"
        } else {
            binding.tvSettingsBatteryStatus.text = "未开启 · 建议开启以防熄屏断连"
            binding.tvSettingsBatteryStatus.setTextColor(ContextCompat.getColor(this, R.color.amber_text))
            binding.btnSettingsBattery.text = "去开启"
        }

        if (autoStartEnabled) {
            binding.tvSettingsAutoStartStatus.text = if (autoStartDetectable) {
                "已开启 · 后台同步可保活"
            } else {
                "已确认开启"
            }
            binding.tvSettingsAutoStartStatus.setTextColor(ContextCompat.getColor(this, R.color.accent_emerald_text))
            binding.btnSettingsAutoStart.text = "去检查"
        } else {
            binding.tvSettingsAutoStartStatus.text = "未开启 · 防止划掉后台后停止同步"
            binding.tvSettingsAutoStartStatus.setTextColor(ContextCompat.getColor(this, R.color.amber_text))
            binding.btnSettingsAutoStart.text = "去开启"
        }
    }

    private fun requestNotificationPermissionIfNeeded() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            if (ContextCompat.checkSelfPermission(this, Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED) {
                notifPermissionLauncher.launch(Manifest.permission.POST_NOTIFICATIONS)
            }
        }
    }

    private fun requestBatteryOptimizationWhitelist() {
        if (KeepAliveNavigator.isIgnoringBatteryOptimizations(this)) {
            Toast.makeText(this, "已开启无限制省电（忽略电池优化）", Toast.LENGTH_SHORT).show()
            KeepAliveNavigator.openAppDetailsSettings(this)
            return
        }
        KeepAliveNavigator.requestIgnoreBatteryOptimizations(this)
    }

    private fun openAutoStartSettingsPage() {
        val detectable = KeepAliveNavigator.checkAutoStartState(this) != AutoStartState.UNKNOWN
        val openedVendorPage = KeepAliveNavigator.openAutoStartSettings(this)
        Toast.makeText(
            this,
            when {
                openedVendorPage && detectable -> "请找到 ClipSync 打开「自启动」开关，返回后将自动检测"
                openedVendorPage -> "请找到 ClipSync 打开「自启动」开关，返回后点「已开」"
                else -> "请在应用信息页打开「自启动」或「允许后台运行」权限"
            },
            Toast.LENGTH_LONG
        ).show()
    }

    private data class Quad<A, B, C, D>(val first: A, val second: B, val third: C, val fourth: D)

    private fun resolveEffectiveRelayUrlForUpdate(): String? {
        val cfg = app.configStore.current
        if (!cfg.relayEnabled || cfg.relayUrl.isBlank()) return null
        return RelayUrlNormalizer.normalize(cfg.relayUrl).getOrNull()
    }

    private fun resolveEffectiveRelayTokenForUpdate(): String? {
        val cfg = app.configStore.current
        if (!cfg.relayEnabled) return null
        return cfg.relayToken.trim().takeIf { it.isNotBlank() }
    }

    private fun renderIdleUpdateUi() {
        binding.tvAppVersionBadge.text = "v${appUpdateManager.currentVersion}"
        binding.tvUpdateStatus.text = "支持应用内检查与安全校验升级（优先经中转站加速）"
        binding.progressAppUpdate.visibility = View.GONE
        applyUpdateButtonStyle(text = "检查更新", enabled = true, emphasized = false)
    }

    private fun applyUpdateButtonStyle(text: String, enabled: Boolean, emphasized: Boolean) {
        binding.btnAppUpdateAction.text = text
        binding.btnAppUpdateAction.isEnabled = enabled
        binding.btnAppUpdateAction.alpha = if (enabled) 1f else 0.55f
        val bgColor = ContextCompat.getColor(
            this,
            if (emphasized) R.color.accent_emerald else R.color.accent_emerald_soft
        )
        val textColor = if (emphasized) Color.WHITE else ContextCompat.getColor(this, R.color.accent_emerald_text)
        binding.btnAppUpdateAction.backgroundTintList = ColorStateList.valueOf(bgColor)
        binding.btnAppUpdateAction.setTextColor(textColor)
    }

    private fun handleAppUpdateActionClick() {
        if (updateInProgress) return
        val downloaded = downloadedUpdateApk
        if (downloaded != null && downloaded.exists()) {
            triggerApkInstall(downloaded)
            return
        }
        val available = latestUpdateCheck?.takeIf { it.isAvailable }
        if (available != null) {
            showUpdateAvailableBottomSheet(available)
            return
        }
        checkAppUpdate(manual = true)
    }

    private fun openProjectRepository() {
        runCatching {
            startActivity(Intent(Intent.ACTION_VIEW, Uri.parse(AppUpdateManager.REPOSITORY_URL)))
        }.onFailure {
            Toast.makeText(this, "无法打开浏览器，请手动访问 ${AppUpdateManager.REPOSITORY_URL}", Toast.LENGTH_LONG).show()
        }
    }

    private fun showUpdateAvailableBottomSheet(check: UpdateCheckResult) {
        if (isFinishing || isDestroyed) return
        val targetVer = check.latestVersion?.takeIf { it.isNotBlank() } ?: return
        activeUpdateSheet?.dismiss()

        val dialog = BottomSheetDialog(this)
        val sheetBinding = BottomSheetUpdateAvailableBinding.inflate(layoutInflater)
        dialog.setContentView(sheetBinding.root)
        dialog.setOnShowListener {
            dialog.behavior.state = BottomSheetBehavior.STATE_EXPANDED
            dialog.findViewById<View>(com.google.android.material.R.id.design_bottom_sheet)
                ?.setBackgroundColor(Color.TRANSPARENT)
        }
        dialog.setOnDismissListener {
            if (activeUpdateSheet === dialog) {
                activeUpdateSheet = null
                activeUpdateSheetBinding = null
            }
        }

        sheetBinding.tvUpdateSheetSubtitle.text = "已通过${check.sourceLabel}检测到新版本"
        sheetBinding.tvUpdateSheetCurrentVer.text = "v${check.currentVersion}"
        sheetBinding.tvUpdateSheetTargetVer.text = "v$targetVer"
        val sizePart = if (check.sizeBytes > 0L) formatCompactBytes(check.sizeBytes) else ""
        sheetBinding.tvUpdateSheetSizeBadge.text = when {
            sizePart.isNotBlank() && check.viaRelay -> "中转加速 · $sizePart"
            sizePart.isNotBlank() -> sizePart
            check.viaRelay -> "中转加速"
            else -> "GitHub"
        }
        sheetBinding.tvUpdateSheetNotes.text = check.releaseNotes.orEmpty()
        sheetBinding.updateSheetNotesPanel.visibility = if (check.releaseNotes.isNullOrBlank()) View.GONE else View.VISIBLE

        val readyApk = downloadedUpdateApk?.takeIf { it.exists() }
        if (readyApk != null) {
            sheetBinding.layoutUpdateSheetProgress.visibility = View.VISIBLE
            sheetBinding.tvUpdateSheetProgressLabel.text = "v$targetVer 已下载并通过 SHA-256 校验"
            sheetBinding.tvUpdateSheetProgressPct.text = "100%"
            sheetBinding.progressUpdateSheet.progress = 100
            sheetBinding.btnUpdateSheetLater.text = "稍后安装"
            sheetBinding.btnUpdateSheetAction.text = "立即安装"
        } else {
            sheetBinding.layoutUpdateSheetProgress.visibility = View.GONE
            sheetBinding.btnUpdateSheetLater.text = "稍后再说"
            sheetBinding.btnUpdateSheetAction.text = "立即更新"
        }
        sheetBinding.tvUpdateSheetError.visibility = View.GONE

        sheetBinding.btnUpdateSheetLater.setOnClickListener {
            dialog.dismiss()
        }
        sheetBinding.btnUpdateSheetAction.setOnClickListener {
            if (updateInProgress) return@setOnClickListener
            val apk = downloadedUpdateApk?.takeIf { it.exists() }
            if (apk != null) {
                dialog.dismiss()
                triggerApkInstall(apk)
            } else {
                startDownloadUpdate(check)
            }
        }

        activeUpdateSheet = dialog
        activeUpdateSheetBinding = sheetBinding
        dialog.show()
    }

    private fun checkAppUpdate(manual: Boolean) {
        if (updateInProgress) return
        updateInProgress = true
        binding.tvAppVersionBadge.text = "v${appUpdateManager.currentVersion}"
        val relayUrl = resolveEffectiveRelayUrlForUpdate()
        val relayToken = resolveEffectiveRelayTokenForUpdate()
        if (manual) {
            binding.tvUpdateStatus.text = AppUpdateManager.formatCheckingStatus(relayUrl)
            binding.progressAppUpdate.visibility = View.GONE
            applyUpdateButtonStyle(text = "检查中...", enabled = false, emphasized = false)
        }

        updateJob?.cancel()
        updateJob = lifecycleScope.launch {
            try {
                val res = appUpdateManager.checkForUpdate(relayUrl, relayToken)
                if (res.errorMessage != null) {
                    latestUpdateCheck = null
                    if (manual) {
                        binding.tvUpdateStatus.text = res.errorMessage
                        applyUpdateButtonStyle(text = "重试检查", enabled = true, emphasized = false)
                        Toast.makeText(this@MainActivity, res.errorMessage, Toast.LENGTH_LONG).show()
                    }
                    return@launch
                }

                if (res.isAvailable && !res.latestVersion.isNullOrBlank()) {
                    latestUpdateCheck = res
                    downloadedUpdateApk = null
                    val sizeHint = if (res.sizeBytes > 0L) " · ${formatCompactBytes(res.sizeBytes)}" else ""
                    binding.tvUpdateStatus.text = "发现新版本 v${res.latestVersion}$sizeHint（通过${res.sourceLabel}检查），下载后将校验 SHA-256 并覆盖安装"
                    binding.progressAppUpdate.visibility = View.GONE
                    applyUpdateButtonStyle(text = "下载 v${res.latestVersion}", enabled = true, emphasized = true)
                    if (manual) {
                        showUpdateAvailableBottomSheet(res)
                    } else if (!res.latestVersion.equals(startupPromptedUpdateVersion, ignoreCase = true)) {
                        startupPromptedUpdateVersion = res.latestVersion
                        showUpdateAvailableBottomSheet(res)
                    }
                } else {
                    latestUpdateCheck = null
                    downloadedUpdateApk = null
                    if (manual) {
                        binding.tvUpdateStatus.text = AppUpdateManager.formatUpToDateStatus(res)
                        binding.progressAppUpdate.visibility = View.GONE
                        applyUpdateButtonStyle(text = "检查更新", enabled = true, emphasized = false)
                        Toast.makeText(
                            this@MainActivity,
                            "当前已是最新版本（通过${res.sourceLabel}检查）",
                            Toast.LENGTH_SHORT
                        ).show()
                    }
                }
            } finally {
                updateInProgress = false
            }
        }
    }

    private fun startDownloadUpdate(check: UpdateCheckResult) {
        if (updateInProgress) return
        updateInProgress = true
        val ver = check.latestVersion.orEmpty()
        val initialDownloadHint = "正在通过${check.sourceLabel}下载 v$ver 安装包..."
        binding.tvUpdateStatus.text = initialDownloadHint
        binding.progressAppUpdate.visibility = View.VISIBLE
        binding.progressAppUpdate.progress = 0
        applyUpdateButtonStyle(text = "下载中 0%", enabled = false, emphasized = true)

        activeUpdateSheetBinding?.let { sb ->
            sb.tvUpdateSheetError.visibility = View.GONE
            sb.layoutUpdateSheetProgress.visibility = View.VISIBLE
            sb.tvUpdateSheetProgressLabel.text = initialDownloadHint
            sb.tvUpdateSheetProgressPct.text = "0%"
            sb.progressUpdateSheet.progress = 0
            sb.btnUpdateSheetAction.isEnabled = false
            sb.btnUpdateSheetAction.text = "下载中 0%"
            sb.btnUpdateSheetLater.text = "后台下载"
        }

        val relayUrl = resolveEffectiveRelayUrlForUpdate()
        val relayToken = resolveEffectiveRelayTokenForUpdate()
        updateJob?.cancel()
        updateJob = lifecycleScope.launch {
            try {
                val res = appUpdateManager.downloadAndVerifyApk(
                    context = this@MainActivity,
                    check = check,
                    effectiveRelayUrl = relayUrl,
                    effectiveRelayToken = relayToken
                ) { pct, downloaded, total, viaRelay ->
                    runOnUiThread {
                        binding.progressAppUpdate.progress = pct
                        val sourceLabel = AppUpdateManager.formatSourceLabel(viaRelay)
                        val progressText = if (downloaded > 0L) {
                            val sizePart = if (total > 0L) {
                                "${formatCompactBytes(downloaded)} / ${formatCompactBytes(total)}"
                            } else {
                                formatCompactBytes(downloaded)
                            }
                            "正在通过${sourceLabel}下载 v$ver（$sizePart）..."
                        } else {
                            "正在通过${sourceLabel}下载 v$ver 安装包..."
                        }
                        binding.tvUpdateStatus.text = progressText
                        applyUpdateButtonStyle(text = "下载中 $pct%", enabled = false, emphasized = true)
                        activeUpdateSheetBinding?.let { sb ->
                            sb.layoutUpdateSheetProgress.visibility = View.VISIBLE
                            sb.tvUpdateSheetProgressLabel.text = progressText
                            sb.tvUpdateSheetProgressPct.text = "$pct%"
                            sb.progressUpdateSheet.progress = pct
                            sb.btnUpdateSheetAction.text = "下载中 $pct%"
                        }
                    }
                }

                res.onSuccess { apkFile ->
                    downloadedUpdateApk = apkFile
                    binding.progressAppUpdate.visibility = View.GONE
                    binding.tvUpdateStatus.text = "v$ver 已下载并通过完整性与签名校验，点击下方按钮立即安装"
                    applyUpdateButtonStyle(text = "立即安装 v$ver", enabled = true, emphasized = true)
                    activeUpdateSheetBinding?.let { sb ->
                        sb.layoutUpdateSheetProgress.visibility = View.VISIBLE
                        sb.tvUpdateSheetProgressLabel.text = "v$ver 已下载并通过完整性与签名校验"
                        sb.tvUpdateSheetProgressPct.text = "100%"
                        sb.progressUpdateSheet.progress = 100
                        sb.btnUpdateSheetAction.isEnabled = true
                        sb.btnUpdateSheetAction.text = "立即安装"
                        sb.btnUpdateSheetLater.text = "稍后安装"
                    }
                    activeUpdateSheet?.dismiss()
                    triggerApkInstall(apkFile)
                }.onFailure { err ->
                    downloadedUpdateApk = null
                    binding.progressAppUpdate.visibility = View.GONE
                    val msg = err.message ?: "下载失败"
                    binding.tvUpdateStatus.text = "下载更新失败：$msg"
                    applyUpdateButtonStyle(text = "重新下载 v$ver", enabled = true, emphasized = true)
                    activeUpdateSheetBinding?.let { sb ->
                        sb.layoutUpdateSheetProgress.visibility = View.GONE
                        sb.tvUpdateSheetError.visibility = View.VISIBLE
                        sb.tvUpdateSheetError.text = "下载更新失败：$msg"
                        sb.btnUpdateSheetAction.isEnabled = true
                        sb.btnUpdateSheetAction.text = "重试下载"
                        sb.btnUpdateSheetLater.text = "稍后再说"
                    }
                    Toast.makeText(this@MainActivity, "下载更新失败：$msg", Toast.LENGTH_LONG).show()
                }
            } finally {
                updateInProgress = false
            }
        }
    }

    private fun triggerApkInstall(apkFile: File) {
        if (!apkFile.exists()) {
            downloadedUpdateApk = null
            binding.tvUpdateStatus.text = "安装包缓存已失效，请重新下载"
            val ver = latestUpdateCheck?.latestVersion
            applyUpdateButtonStyle(
                text = if (!ver.isNullOrBlank()) "下载 v$ver" else "检查更新",
                enabled = true,
                emphasized = !ver.isNullOrBlank()
            )
            return
        }
        if (!appUpdateManager.canInstallPackages(this)) {
            showCeramicConfirmSheet(
                tone = ConfirmSheetTone.INFO,
                iconRes = R.drawable.ic_refresh,
                title = "需要允许安装应用",
                subtitle = "系统应用安装权限引导",
                message = "系统要求先在设置中允许 ClipSync「安装未知应用」，授权返回后将自动打开安装界面。",
                positiveText = "去授权",
                negativeText = "稍后",
                onPositive = {
                    pendingInstallAfterPermission = true
                    runCatching {
                        installPermissionLauncher.launch(appUpdateManager.buildUnknownSourcesSettingsIntent(this))
                    }.onFailure {
                        pendingInstallAfterPermission = false
                        Toast.makeText(this, "无法打开权限设置页，请在系统设置中开启安装未知应用权限", Toast.LENGTH_LONG).show()
                    }
                }
            )
            return
        }
        launchApkInstaller(apkFile)
    }

    private fun launchApkInstaller(apkFile: File) {
        runCatching {
            startActivity(appUpdateManager.buildInstallIntent(this, apkFile))
        }.onFailure { err ->
            if (err is SecurityException || !apkFile.exists()) {
                downloadedUpdateApk = null
                val ver = latestUpdateCheck?.latestVersion
                binding.tvUpdateStatus.text = err.message ?: "安装包校验未通过，请重新下载"
                applyUpdateButtonStyle(
                    text = if (!ver.isNullOrBlank()) "重新下载 v$ver" else "检查更新",
                    enabled = true,
                    emphasized = !ver.isNullOrBlank()
                )
            }
            Toast.makeText(this, "无法拉起系统安装器：${err.message}", Toast.LENGTH_LONG).show()
        }
    }

    private fun formatCompactBytes(bytes: Long): String {
        if (bytes < 1024L) return "${bytes}B"
        val kb = bytes / 1024.0
        if (kb < 1024.0) return String.format(java.util.Locale.US, "%.1fKB", kb)
        val mb = kb / 1024.0
        return String.format(java.util.Locale.US, "%.1fMB", mb)
    }

    private fun setRelaySettingsExpanded(expanded: Boolean) {
        relaySettingsExpanded = expanded
        binding.layoutRelayBody.visibility = if (expanded) View.VISIBLE else View.GONE
        binding.ivRelayChevron.animate()
            .rotation(if (expanded) 180f else 0f)
            .setDuration(150L)
            .start()
    }

    private fun handleMonitorPrimaryActionClick() {
        val mon = app.backgroundMonitor.status.value
        if (mon.connecting && !mon.pairingSearching) {
            return
        }
        if (mon.selectedModeActive && !mon.daemonOutdated) {
            Toast.makeText(this, "后台无感同步已开启（${mon.mode.displayName}）", Toast.LENGTH_SHORT).show()
            return
        }

        when (mon.mode) {
            BackgroundSyncMode.WIRELESS_ADB -> {
                if (!mon.wirelessAdbSupported) {
                    app.backgroundMonitor.selectMode(BackgroundSyncMode.PC_ADB)
                    showPcAdbGuideDialog()
                    return
                }
                if (mon.pairingSearching) {
                    showWirelessAdbGuideBottomSheet()
                    return
                }
                if (mon.wirelessAdbPaired) {
                    activateWirelessAdbWithFeedback()
                } else {
                    showWirelessAdbGuideBottomSheet()
                }
            }
            BackgroundSyncMode.PC_ADB -> {
                showPcAdbGuideDialog()
            }
            BackgroundSyncMode.SHIZUKU -> {
                handleShizukuActionClick()
            }
        }
    }

    private fun showWirelessAdbGuideBottomSheet() {
        activeWirelessSheet?.dismiss()
        manualPairingExpanded = false

        val sheetBinding = BottomSheetWirelessAdbBinding.inflate(layoutInflater)
        val dialog = BottomSheetDialog(this)
        dialog.setContentView(sheetBinding.root)
        dialog.setOnShowListener {
            dialog.findViewById<View>(com.google.android.material.R.id.design_bottom_sheet)
                ?.setBackgroundColor(Color.TRANSPARENT)
        }
        dialog.setOnDismissListener {
            if (activeWirelessSheet === dialog) {
                activeWirelessSheet = null
                activeWirelessSheetBinding = null
            }
        }

        val brand = "${Build.MANUFACTURER} ${Build.BRAND}".lowercase()
        val isXiaomiFamily = "xiaomi" in brand || "redmi" in brand || "poco" in brand
        sheetBinding.tvHyperOsPairingTip.visibility = if (isXiaomiFamily) View.VISIBLE else View.GONE

        renderWirelessPairingSheetState(
            sheetBinding,
            AdbPairingService.isRunning.value,
            AdbPairingService.statusMessage.value,
            AdbPairingService.discoveredHost.value,
            AdbPairingService.discoveredPort.value
        )

        sheetBinding.btnOpenDevOptions.setOnClickListener {
            openDeveloperOptions()
        }

        sheetBinding.btnTogglePairingSearch.setOnClickListener {
            if (AdbPairingService.isRunning.value) {
                AdbPairingService.stop(this)
                Toast.makeText(this, "已停止搜索无线调试配对服务", Toast.LENGTH_SHORT).show()
                return@setOnClickListener
            }
            startWirelessPairingSearchWithPermissionCheck()
        }

        sheetBinding.headerManualPairing.setOnClickListener {
            manualPairingExpanded = !manualPairingExpanded
            sheetBinding.layoutManualPairing.visibility = if (manualPairingExpanded) View.VISIBLE else View.GONE
            sheetBinding.ivManualPairingChevron.animate()
                .rotation(if (manualPairingExpanded) 180f else 0f)
                .setDuration(150L)
                .start()
        }

        sheetBinding.etManualPairingPort.doAfterTextChanged {
            sheetBinding.tvManualPairingError.visibility = View.GONE
        }
        sheetBinding.etManualPairingCode.doAfterTextChanged {
            sheetBinding.tvManualPairingError.visibility = View.GONE
        }

        sheetBinding.btnSubmitManualPairing.setOnClickListener {
            val rawPort = sheetBinding.etManualPairingPort.text?.toString().orEmpty().trim()
            val host = if (rawPort.contains(':')) rawPort.substringBeforeLast(':').trim() else "127.0.0.1"
            val validated = AdbCommandBuilder.validatePairingInput(
                hostRaw = host,
                portRaw = rawPort,
                codeRaw = sheetBinding.etManualPairingCode.text?.toString().orEmpty()
            )
            if (validated.isFailure) {
                sheetBinding.tvManualPairingError.text = validated.exceptionOrNull()?.message ?: "参数无效"
                sheetBinding.tvManualPairingError.visibility = View.VISIBLE
                return@setOnClickListener
            }

            val params = validated.getOrThrow()
            sheetBinding.tvManualPairingError.visibility = View.GONE
            sheetBinding.btnSubmitManualPairing.isEnabled = false
            sheetBinding.btnSubmitManualPairing.text = "配对并激活中..."
            AdbPairingService.stop(this)

            lifecycleScope.launch {
                val res = app.backgroundMonitor.pairAndActivateWirelessAdb(
                    host = params.host,
                    port = params.port,
                    pairingCode = params.pairingCode
                )
                if (!dialog.isShowing) return@launch
                sheetBinding.btnSubmitManualPairing.isEnabled = true
                sheetBinding.btnSubmitManualPairing.text = "配对并激活"
                res.onSuccess {
                    dialog.dismiss()
                    Toast.makeText(this@MainActivity, "配对成功，后台无感同步已开启", Toast.LENGTH_SHORT).show()
                }.onFailure { err ->
                    sheetBinding.tvManualPairingError.text = err.message ?: "配对失败，请确认端口和配对码正确"
                    sheetBinding.tvManualPairingError.visibility = View.VISIBLE
                }
            }
        }

        sheetBinding.btnWirelessSheetClose.setOnClickListener { dialog.dismiss() }

        activeWirelessSheet = dialog
        activeWirelessSheetBinding = sheetBinding
        dialog.show()
    }

    private fun renderWirelessPairingSheetState(
        sb: BottomSheetWirelessAdbBinding,
        searching: Boolean,
        statusMsg: String,
        discoveredHost: String = "",
        discoveredPort: Int = -1
    ) {
        if (discoveredPort in 1..65535) {
            val endpoint = if (discoveredHost.isNotBlank()) "$discoveredHost:$discoveredPort" else discoveredPort.toString()
            if (sb.etManualPairingPort.text?.toString().orEmpty().trim() != endpoint) {
                sb.etManualPairingPort.setText(endpoint)
            }
            if (!manualPairingExpanded) {
                manualPairingExpanded = true
                sb.layoutManualPairing.visibility = View.VISIBLE
                sb.ivManualPairingChevron.rotation = 180f
            }
        }
        if (searching) {
            sb.tvPairingLiveStatus.visibility = View.VISIBLE
            sb.tvPairingLiveStatus.text = statusMsg.ifBlank {
                "正在搜索配对服务，请打开「无线调试 → 使用配对码配对设备」"
            }
            sb.tvPairingLiveStatus.backgroundTintList =
                ColorStateList.valueOf(ContextCompat.getColor(this, R.color.amber_soft))
            sb.tvPairingLiveStatus.setTextColor(ContextCompat.getColor(this, R.color.amber_text))
            sb.btnTogglePairingSearch.text = "停止搜索"
            sb.btnTogglePairingSearch.backgroundTintList =
                ColorStateList.valueOf(ContextCompat.getColor(this, R.color.amber_text))
        } else {
            if (statusMsg.isNotBlank()) {
                sb.tvPairingLiveStatus.visibility = View.VISIBLE
                sb.tvPairingLiveStatus.text = statusMsg
                sb.tvPairingLiveStatus.backgroundTintList =
                    ColorStateList.valueOf(ContextCompat.getColor(this, R.color.slate_soft))
                sb.tvPairingLiveStatus.setTextColor(ContextCompat.getColor(this, R.color.slate_text))
            } else {
                sb.tvPairingLiveStatus.visibility = View.GONE
            }
            sb.btnTogglePairingSearch.text = "开始搜索配对"
            sb.btnTogglePairingSearch.backgroundTintList =
                ColorStateList.valueOf(ContextCompat.getColor(this, R.color.accent_emerald))
        }
    }

    private fun startWirelessPairingSearchWithPermissionCheck() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU &&
            ContextCompat.checkSelfPermission(this, Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED
        ) {
            pendingStartPairingAfterNotifPermission = true
            notifPermissionLauncher.launch(Manifest.permission.POST_NOTIFICATIONS)
            return
        }
        AdbPairingService.start(this)
        Toast.makeText(this, "已开始搜索配对服务，请打开「无线调试 → 使用配对码配对设备」", Toast.LENGTH_LONG).show()
    }

    private fun activateWirelessAdbWithFeedback(explicitHost: String? = null, explicitPort: Int? = null) {
        if (app.backgroundMonitor.isWirelessActivating) {
            return
        }
        val wasUpdatingOutdated = app.backgroundMonitor.status.value.daemonOutdated
        binding.btnMonitorAction.isEnabled = false
        binding.btnMonitorAction.alpha = 0.55f
        lifecycleScope.launch {
            val res = app.backgroundMonitor.activateWirelessAdb(
                explicitHost = explicitHost,
                explicitPort = explicitPort
            )
            res.onSuccess {
                val msg = if (wasUpdatingOutdated) {
                    "后台无感同步服务已更新"
                } else {
                    "后台无感同步已开启（内置无线调试）"
                }
                Toast.makeText(this@MainActivity, msg, Toast.LENGTH_SHORT).show()
            }.onFailure { err ->
                if (err is WirelessAdbActivationInProgressException) {
                    return@onFailure
                }
                if (err is WirelessAdbPairingRequiredException) {
                    Toast.makeText(this@MainActivity, err.message ?: "需要重新配对无线调试", Toast.LENGTH_LONG).show()
                    showWirelessAdbGuideBottomSheet()
                } else {
                    showWirelessAdbRetryDialog(err.message ?: "未能自动连上无线调试服务")
                }
            }
        }
    }

    private fun showWirelessAdbRetryDialog(errorMsg: String) {
        if (isFinishing || isDestroyed) return
        showCeramicConfirmSheet(
            tone = ConfirmSheetTone.WARNING,
            iconRes = R.drawable.ic_bolt,
            title = "请确认已开启「无线调试」",
            subtitle = "未能自动连上无线调试服务",
            message = "$errorMsg\n\n请检查：\n1. 手机已连接 Wi-Fi\n2. 「开发者选项 → 无线调试」开关已打开\n\n开启后返回点击「重试启动」即可。",
            positiveText = "打开开发者选项",
            negativeText = "重试启动",
            neutralText = "手动输入端口 / 重新配对",
            onPositive = { openDeveloperOptions() },
            onNegative = { activateWirelessAdbWithFeedback() },
            onNeutral = { showWirelessAdbManualConnectDialog() }
        )
    }

    private fun showWirelessAdbManualConnectDialog() {
        val sheetBinding = BottomSheetWirelessManualPortBinding.inflate(layoutInflater)
        val dialog = createCeramicBottomSheet(sheetBinding.root)

        sheetBinding.etManualConnectPort.doAfterTextChanged {
            sheetBinding.tvManualConnectError.visibility = View.GONE
        }
        sheetBinding.etManualConnectPort.setOnEditorActionListener { _, actionId, _ ->
            if (actionId == EditorInfo.IME_ACTION_DONE) {
                sheetBinding.btnManualConnectConfirm.performClick()
                true
            } else {
                false
            }
        }
        sheetBinding.btnManualConnectRepair.setOnClickListener {
            dialog.dismiss()
            app.backgroundMonitor.resetWirelessAdbPairedFlag()
            showWirelessAdbGuideBottomSheet()
        }
        sheetBinding.btnManualConnectCancel.setOnClickListener { dialog.dismiss() }
        sheetBinding.btnManualConnectConfirm.setOnClickListener {
            val raw = sheetBinding.etManualConnectPort.text?.toString().orEmpty().trim()
            val portRes = AdbCommandBuilder.validateConnectPort(raw)
            if (portRes.isFailure) {
                sheetBinding.tvManualConnectError.text = portRes.exceptionOrNull()?.message ?: "端口无效"
                sheetBinding.tvManualConnectError.visibility = View.VISIBLE
                return@setOnClickListener
            }
            val explicitHost = if (raw.contains(':')) raw.substringBeforeLast(':').trim() else null
            val port = portRes.getOrThrow()
            dialog.dismiss()
            activateWirelessAdbWithFeedback(explicitHost = explicitHost, explicitPort = port)
        }

        dialog.show()
    }

    private fun showPcAdbGuideDialog() {
        val cmd = app.backgroundMonitor.getPcAdbCommand()
        val sheetBinding = BottomSheetPcUsbGuideBinding.inflate(layoutInflater)
        val dialog = createCeramicBottomSheet(sheetBinding.root)

        sheetBinding.tvPcUsbCommand.text = cmd
        sheetBinding.btnPcUsbCopyCmd.setOnClickListener {
            lifecycleScope.launch {
                val copied = app.clipboardController.copyFromHistoryLocallySuspend(
                    ProtocolConstants.KIND_TEXT,
                    ProtocolConstants.MIME_TEXT_PLAIN,
                    cmd,
                    null,
                    null
                )
                val captured = withContext(Dispatchers.IO) {
                    val encoded = ClipboardPayload.encodeTextContent(cmd, null, null)
                    LocalCapturedClip(
                        kind = ProtocolConstants.KIND_TEXT,
                        mime = encoded.mime,
                        data = encoded.data,
                        sha256Hex = SyncCrypto.sha256Hex(encoded.data),
                        text = cmd
                    )
                }
                val published = app.syncEngine.publishLocalCapture(captured)
                val msg = when {
                    published && app.configStore.current.syncEnabled -> "已复制手动 ADB 激活命令并同步到电脑"
                    copied -> "已复制手动 ADB 激活命令"
                    else -> "复制失败，请长按上方命令手动复制"
                }
                Toast.makeText(this@MainActivity, msg, Toast.LENGTH_SHORT).show()
            }
        }
        sheetBinding.btnPcUsbOpenDev.setOnClickListener {
            dialog.dismiss()
            openDeveloperOptions()
        }
        sheetBinding.btnPcUsbClose.setOnClickListener { dialog.dismiss() }
        dialog.show()
    }

    private fun openDeveloperOptions() {
        val devIntent = Intent(Settings.ACTION_APPLICATION_DEVELOPMENT_SETTINGS).apply {
            addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
        }
        val opened = runCatching {
            startActivity(devIntent)
            true
        }.getOrDefault(false)
        if (!opened) {
            runCatching {
                startActivity(Intent(Settings.ACTION_SETTINGS).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK))
            }
            Toast.makeText(
                this,
                "请先在「系统设置 → 关于手机」连续点击版本号开启开发者选项，再进入「无线调试」",
                Toast.LENGTH_LONG
            ).show()
        }
    }

    private fun handleShizukuActionClick() {
        app.backgroundMonitor.refresh()
        val mon = app.backgroundMonitor.status.value
        when {
            mon.selectedModeActive -> {
                Toast.makeText(this, "后台无感同步已开启", Toast.LENGTH_SHORT).show()
            }
            !mon.shizukuInstalled -> {
                showShizukuInstallGuideDialog()
            }
            !mon.shizukuRunning -> {
                showShizukuStartGuideDialog()
            }
            !mon.shizukuGranted -> {
                app.backgroundMonitor.requestShizukuPermission()
            }
            else -> {
                Toast.makeText(this, "正在连接后台监听服务...", Toast.LENGTH_SHORT).show()
            }
        }
    }

    private fun showShizukuInstallGuideDialog() {
        val sheetBinding = BottomSheetShizukuGuideBinding.inflate(layoutInflater)
        val dialog = createCeramicBottomSheet(sheetBinding.root)

        sheetBinding.tvShizukuSheetTitle.text = "未检测到 Shizuku"
        sheetBinding.tvShizukuSheetSubtitle.text = "当前接入方式为 Shizuku，手机尚未安装该应用"
        sheetBinding.tvShizukuSheetSectionTitle.text = "你可以选择以下任一方式"
        sheetBinding.tvShizukuSheetBody.text =
            "• 直接切换为「内置无线调试」或「电脑 USB」，无需安装 Shizuku 也能获得同等后台自动同步效果\n" +
            "• 或前往下载安装 Shizuku，启动服务后返回 ClipSync 授权开启"

        sheetBinding.btnShizukuSheetPrimary.text = "去下载 Shizuku"
        sheetBinding.btnShizukuSheetPrimary.setOnClickListener {
            dialog.dismiss()
            runCatching {
                val intent = Intent(Intent.ACTION_VIEW, Uri.parse("https://shizuku.rikka.app/zh-hans/download/"))
                startActivity(intent)
            }.onFailure {
                Toast.makeText(this, "无法打开浏览器，请自行搜索下载 Shizuku", Toast.LENGTH_LONG).show()
            }
        }

        if (BackgroundSyncMode.isWirelessAdbSupported()) {
            sheetBinding.btnShizukuSheetSecondary.text = "改用内置无线调试"
            sheetBinding.btnShizukuSheetSecondary.setOnClickListener {
                dialog.dismiss()
                app.backgroundMonitor.selectMode(BackgroundSyncMode.WIRELESS_ADB)
                if (!app.backgroundMonitor.status.value.selectedModeActive) {
                    showWirelessAdbGuideBottomSheet()
                }
            }
        } else {
            sheetBinding.btnShizukuSheetSecondary.text = "改用电脑 USB"
            sheetBinding.btnShizukuSheetSecondary.setOnClickListener {
                dialog.dismiss()
                app.backgroundMonitor.selectMode(BackgroundSyncMode.PC_ADB)
                if (!app.backgroundMonitor.status.value.selectedModeActive) {
                    showPcAdbGuideDialog()
                }
            }
        }

        sheetBinding.btnShizukuSheetClose.setOnClickListener { dialog.dismiss() }
        dialog.show()
    }

    private fun showShizukuStartGuideDialog() {
        val sheetBinding = BottomSheetShizukuGuideBinding.inflate(layoutInflater)
        val dialog = createCeramicBottomSheet(sheetBinding.root)

        sheetBinding.tvShizukuSheetTitle.text = "请先启动 Shizuku"
        sheetBinding.tvShizukuSheetSubtitle.text = "检测到已安装 Shizuku，但后台服务尚未运行"
        sheetBinding.tvShizukuSheetSectionTitle.text = "启动步骤"
        sheetBinding.tvShizukuSheetBody.text =
            "1. 点击下方「打开 Shizuku」，按页面提示通过「无线调试」启动服务\n" +
            "2. 看到 Shizuku 显示「正在运行」后返回 ClipSync\n" +
            "3. 点击「重新检测」并允许授权即可开启后台无感同步"

        sheetBinding.btnShizukuSheetPrimary.text = "打开 Shizuku"
        sheetBinding.btnShizukuSheetPrimary.setOnClickListener {
            dialog.dismiss()
            val launchIntent = packageManager.getLaunchIntentForPackage(ShizukuClipboardBridge.SHIZUKU_PACKAGE_NAME)
            if (launchIntent != null) {
                runCatching { startActivity(launchIntent) }
                    .onFailure { Toast.makeText(this, "无法打开 Shizuku，请从桌面手动打开", Toast.LENGTH_SHORT).show() }
            } else {
                Toast.makeText(this, "请从手机桌面打开 Shizuku", Toast.LENGTH_SHORT).show()
            }
        }

        sheetBinding.btnShizukuSheetSecondary.text = "重新检测"
        sheetBinding.btnShizukuSheetSecondary.setOnClickListener {
            dialog.dismiss()
            app.backgroundMonitor.refresh()
            val latest = app.backgroundMonitor.status.value
            when {
                latest.selectedModeActive -> Toast.makeText(this, "后台无感同步已开启", Toast.LENGTH_SHORT).show()
                latest.shizukuRunning && !latest.shizukuGranted -> app.backgroundMonitor.requestShizukuPermission()
                latest.shizukuRunning && latest.shizukuGranted -> app.backgroundMonitor.selectMode(BackgroundSyncMode.SHIZUKU)
                !latest.shizukuRunning -> Toast.makeText(this, "Shizuku 仍未启动，请先在 Shizuku 中开启服务", Toast.LENGTH_SHORT).show()
            }
        }

        sheetBinding.btnShizukuSheetClose.setOnClickListener { dialog.dismiss() }
        dialog.show()
    }
}
