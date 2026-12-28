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
import android.view.View
import android.widget.CheckBox
import android.widget.EditText
import android.widget.FrameLayout
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.TextView
import android.widget.Toast
import androidx.activity.SystemBarStyle
import androidx.activity.enableEdgeToEdge
import androidx.activity.result.contract.ActivityResultContracts
import androidx.appcompat.app.AlertDialog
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
import com.clipsync.app.clipboard.ShizukuClipboardBridge
import com.clipsync.app.crypto.SyncCrypto
import com.clipsync.app.data.AppConfig
import com.clipsync.app.data.AppLogger
import com.clipsync.app.data.FileTransferItem
import com.clipsync.app.data.SavedRoom
import com.clipsync.app.data.SyncHistoryItem
import com.clipsync.app.databinding.ActivityMainBinding
import com.clipsync.app.databinding.BottomSheetHistoryActionsBinding
import com.clipsync.app.databinding.BottomSheetUpdateAvailableBinding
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
    private var selectedRetentionHours: Int = AppConfig.DEFAULT_HISTORY_RETENTION_HOURS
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
    ) { /* optional notification permission */ }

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
            loadConnectionFields(updated)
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
        app.shizukuBridge.refreshAndBind()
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
        // Foreground fallback: if Shizuku is not active, check clipboard once when returning to app
        val cfg = app.configStore.current
        if (!app.shizukuBridge.status.value.monitorActive && cfg.syncEnabled && cfg.syncKey.isNotBlank()) {
            app.clipboardController.readForegroundClipboard()?.let { captured ->
                app.syncEngine.publishLocalCapture(captured)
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

        binding.tvTopPageTitle.text = when (tab) {
            MainTab.CLIPBOARD -> "剪贴板"
            MainTab.FILES -> "传文件"
            MainTab.PAIRING -> "房间"
            MainTab.SETTINGS -> "系统设置"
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
            onLongClick = { item -> showHistoryItemActionMenu(item) }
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
            onCancel = { item ->
                app.syncEngine.cancelFileTransfer(item.eventId)
                Toast.makeText(this, "正在取消传输 ${item.fileName}...", Toast.LENGTH_SHORT).show()
            }
        )
        binding.rvFiles.layoutManager = LinearLayoutManager(this)
        binding.rvFiles.adapter = fileAdapter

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
            app.clipboardController.copyFromHistoryLocally(
                item.kind,
                item.mime,
                body?.fullText ?: item.fullText ?: item.previewText,
                body?.htmlContent ?: item.htmlContent,
                item.imageFilePath
            )
            if (!item.isPinned) {
                withContext(Dispatchers.IO) { app.historyStore.touchToTop(item.eventId) }
            }
            Toast.makeText(this@MainActivity, "已复制到本机剪贴板", Toast.LENGTH_SHORT).show()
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
        AlertDialog.Builder(this)
            .setTitle("确认删除置顶记录")
            .setMessage("该记录已置顶，确定删除吗？\n删除后将同时从当前房间内其他在线设备移除。")
            .setPositiveButton("删除") { _, _ -> performDeleteHistoryItem(item) }
            .setNegativeButton("取消", null)
            .show()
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

    private fun attachHistorySwipeToDelete() {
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
            override fun onMove(
                recyclerView: RecyclerView,
                viewHolder: RecyclerView.ViewHolder,
                target: RecyclerView.ViewHolder
            ): Boolean = false

            override fun onSwiped(viewHolder: RecyclerView.ViewHolder, direction: Int) {
                val pos = viewHolder.bindingAdapterPosition
                val item = historyAdapter.getItemAt(pos)
                if (item == null) {
                    if (pos != RecyclerView.NO_POSITION) historyAdapter.notifyItemChanged(pos)
                    return
                }
                if (item.isPinned) {
                    historyAdapter.notifyItemChanged(pos)
                    confirmAndDeleteHistoryItem(item)
                } else {
                    performDeleteHistoryItem(item)
                }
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

        ItemTouchHelper(callback).attachToRecyclerView(binding.rvHistory)
    }

    private fun setupButtons() {
        binding.btnReconnect.setOnClickListener {
            if (!guardNotSwitchingRoom()) return@setOnClickListener
            app.syncEngine.triggerReconnectAndProbe()
            app.shizukuBridge.refreshAndBind()
            Toast.makeText(this, "正在重新连接...", Toast.LENGTH_SHORT).show()
        }

        binding.btnPushNow.setOnClickListener {
            if (!guardNotSwitchingRoom("正在切换房间，请稍后再发送剪贴板")) return@setOnClickListener
            if (app.configStore.current.syncKey.isBlank()) {
                selectTab(MainTab.PAIRING)
                Toast.makeText(this, "请先扫码、输入配对口令或选择局域网设备", Toast.LENGTH_SHORT).show()
                return@setOnClickListener
            }
            val captured = app.clipboardController.readForegroundClipboard()
            if (captured != null) {
                app.syncEngine.publishLocalCapture(captured)
                Toast.makeText(this, "正在发送当前剪贴板到电脑", Toast.LENGTH_SHORT).show()
            } else {
                Toast.makeText(this, "剪贴板为空、已同步过或超过 10MB", Toast.LENGTH_SHORT).show()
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
                withContext(Dispatchers.IO) { app.fileTransferStore.clearFinished() }
                Toast.makeText(this@MainActivity, "已清空已完成的文件记录", Toast.LENGTH_SHORT).show()
            }
        }

        binding.btnShizukuAction.setOnClickListener {
            handleShizukuActionClick()
        }

        binding.btnClearHistory.setOnClickListener {
            lifecycleScope.launch {
                val keptPinned = withContext(Dispatchers.IO) { app.historyStore.clear() }
                if (keptPinned > 0) {
                    Toast.makeText(this@MainActivity, "已清空未置顶记录（保留 $keptPinned 条置顶）", Toast.LENGTH_SHORT).show()
                }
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

        binding.chipRetention24h.setOnClickListener { selectRetentionHours(24) }
        binding.chipRetention3d.setOnClickListener { selectRetentionHours(72) }
        binding.chipRetention7d.setOnClickListener { selectRetentionHours(168) }
        binding.chipRetention30d.setOnClickListener { selectRetentionHours(720) }
        binding.chipRetentionForever.setOnClickListener { selectRetentionHours(0) }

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

        binding.switchRoomClipboardSync.setOnCheckedChangeListener { _, isChecked ->
            if (loadingSettingsUi) return@setOnCheckedChangeListener
            if (!guardNotSwitchingRoom()) {
                loadingSettingsUi = true
                binding.switchRoomClipboardSync.isChecked = app.configStore.current.syncEnabled
                loadingSettingsUi = false
                return@setOnCheckedChangeListener
            }
            setClipboardSyncEnabled(isChecked)
        }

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
        }

        binding.etRelayUrl.doAfterTextChanged { editable ->
            updateRelayUrlPreview(editable?.toString().orEmpty())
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
        val dialog = AlertDialog.Builder(this)
            .setTitle("正在请求配对 ${device.deviceName}")
            .setMessage("正在与 ${device.endpoint} 建立安全密钥交换通道...")
            .setCancelable(false)
            .setNegativeButton("取消") { d, _ ->
                activePairJob?.cancel()
                d.dismiss()
            }
            .create()
        dialog.show()

        activePairJob = lifecycleScope.launch {
            val res = app.syncEngine.pairWithLanDevice(device) { sasCode, serverName ->
                val formatted = if (sasCode.length == 6) "${sasCode.substring(0, 3)} ${sasCode.substring(3)}" else sasCode
                runOnUiThread {
                    if (dialog.isShowing) {
                        dialog.setTitle("请在电脑端确认配对")
                        dialog.setMessage("目标设备：$serverName (${device.endpoint})\n\n安全核对码：$formatted\n\n请在电脑弹窗核对数字无误后点击「允许配对」。")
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
                binding.tvRelayStatusBadge.text = snap.relayBadgeText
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
            app.shizukuBridge.status.collect { sh ->
                val (badgeText, badgeBgRes, badgeFgRes, iconTintRes) = when {
                    sh.monitorActive -> Quad("已开启", R.color.accent_emerald_soft, R.color.accent_emerald_text, R.color.accent_emerald_text)
                    sh.binderAlive && !sh.permissionGranted -> Quad("待授权", R.color.amber_soft, R.color.amber_text, R.color.amber_text)
                    sh.binderAlive -> Quad("连接中", R.color.amber_soft, R.color.amber_text, R.color.amber_text)
                    sh.installed -> Quad("未启动", R.color.amber_soft, R.color.amber_text, R.color.amber_text)
                    else -> Quad("未开启", R.color.slate_soft, R.color.slate_text, R.color.text_muted)
                }

                binding.tvShizukuStatusBadge.text = badgeText
                binding.tvShizukuStatusBadge.backgroundTintList = ColorStateList.valueOf(ContextCompat.getColor(this@MainActivity, badgeBgRes))
                binding.tvShizukuStatusBadge.setTextColor(ContextCompat.getColor(this@MainActivity, badgeFgRes))
                binding.ivShizukuIcon.imageTintList = ColorStateList.valueOf(ContextCompat.getColor(this@MainActivity, iconTintRes))

                binding.tvShizukuDetail.text = when {
                    sh.monitorActive -> "已开启，手机在任何应用复制都会自动同步到电脑"
                    sh.binderAlive && !sh.permissionGranted -> "Shizuku 已运行，点击下方按钮授权即可开启手机后台自动同步"
                    sh.binderAlive -> sh.message
                    sh.installed -> "已安装 Shizuku，启动服务后即可开启手机后台自动同步"
                    else -> "开启后，手机在后台复制也能自动同步到电脑（需配合 Shizuku 使用）"
                }

                val actionText = when {
                    !sh.installed -> "开启后台无感同步"
                    !sh.binderAlive -> "启动 Shizuku 并开启"
                    !sh.permissionGranted -> "授权开启后台无感同步"
                    else -> "重新连接"
                }
                binding.btnShizukuAction.visibility = if (sh.monitorActive) View.GONE else View.VISIBLE
                binding.btnShizukuAction.text = actionText
                binding.layoutManualPush.visibility = if (sh.monitorActive) View.GONE else View.VISIBLE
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

    private fun selectRetentionHours(hours: Int) {
        selectedRetentionHours = AppConfig.normalizeRetentionHours(hours)
        applyFilterChipStyle(binding.chipRetention24h, selectedRetentionHours == 24)
        applyFilterChipStyle(binding.chipRetention3d, selectedRetentionHours == 72)
        applyFilterChipStyle(binding.chipRetention7d, selectedRetentionHours == 168)
        applyFilterChipStyle(binding.chipRetention30d, selectedRetentionHours == 720)
        applyFilterChipStyle(binding.chipRetentionForever, selectedRetentionHours == 0)
    }

    private fun showCreateRoomDialog() {
        val dp = resources.displayMetrics.density
        val container = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding((20 * dp).toInt(), (12 * dp).toInt(), (20 * dp).toInt(), (4 * dp).toInt())
        }

        val immutableHint = TextView(this).apply {
            text = "房间名、密码及大厅可见性创建后不可修改"
            setTextColor(ContextCompat.getColor(this@MainActivity, R.color.text_muted))
            textSize = 11.5f
            layoutParams = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT
            ).apply { bottomMargin = (8 * dp).toInt() }
        }
        val nameLabel = TextView(this).apply {
            text = "房间名（同一中转内不可重复）"
            setTextColor(ContextCompat.getColor(this@MainActivity, R.color.text_secondary))
            textSize = 12f
        }
        val nameRow = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = android.view.Gravity.CENTER_VERTICAL
            layoutParams = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT
            ).apply { topMargin = (4 * dp).toInt() }
        }
        val etName = EditText(this).apply {
            setText(app.syncEngine.pickUniqueRandomRoomName())
            hint = "最多 24 字"
            isSingleLine = true
            textSize = 14f
            filters = arrayOf(android.text.InputFilter.LengthFilter(RoomNameGenerator.MAX_LENGTH))
            layoutParams = LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f)
        }
        val btnRandName = TextView(this).apply {
            text = "随机"
            setBackgroundResource(R.drawable.bg_pill_badge)
            backgroundTintList = ColorStateList.valueOf(ContextCompat.getColor(this@MainActivity, R.color.canvas_bg))
            setTextColor(ContextCompat.getColor(this@MainActivity, R.color.text_secondary))
            textSize = 12f
            setTypeface(null, Typeface.BOLD)
            setPadding((10 * dp).toInt(), (6 * dp).toInt(), (10 * dp).toInt(), (6 * dp).toInt())
            layoutParams = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.WRAP_CONTENT,
                LinearLayout.LayoutParams.WRAP_CONTENT
            ).apply { marginStart = (8 * dp).toInt() }
            setOnClickListener { etName.setText(app.syncEngine.pickUniqueRandomRoomName()) }
        }
        nameRow.addView(etName)
        nameRow.addView(btnRandName)

        val pwdLabel = TextView(this).apply {
            text = "房间密码（至少 8 位）"
            setTextColor(ContextCompat.getColor(this@MainActivity, R.color.text_secondary))
            textSize = 12f
            layoutParams = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT
            ).apply { topMargin = (10 * dp).toInt() }
        }
        val pwdRow = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = android.view.Gravity.CENTER_VERTICAL
            layoutParams = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT
            ).apply { topMargin = (4 * dp).toInt() }
        }
        val etPwd = EditText(this).apply {
            setText(SyncCrypto.generateSyncKey())
            hint = "至少 8 位"
            isSingleLine = true
            typeface = Typeface.MONOSPACE
            textSize = 13.5f
            layoutParams = LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f)
        }
        val btnRandPwd = TextView(this).apply {
            text = "随机"
            setBackgroundResource(R.drawable.bg_pill_badge)
            backgroundTintList = ColorStateList.valueOf(ContextCompat.getColor(this@MainActivity, R.color.canvas_bg))
            setTextColor(ContextCompat.getColor(this@MainActivity, R.color.text_secondary))
            textSize = 12f
            setTypeface(null, Typeface.BOLD)
            setPadding((10 * dp).toInt(), (6 * dp).toInt(), (10 * dp).toInt(), (6 * dp).toInt())
            layoutParams = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.WRAP_CONTENT,
                LinearLayout.LayoutParams.WRAP_CONTENT
            ).apply { marginStart = (8 * dp).toInt() }
            setOnClickListener { etPwd.setText(SyncCrypto.generateSyncKey()) }
        }
        pwdRow.addView(etPwd)
        pwdRow.addView(btnRandPwd)

        val cbVisible = CheckBox(this).apply {
            text = "在大厅公开显示"
            isChecked = true
            textSize = 13f
            layoutParams = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT
            ).apply { topMargin = (8 * dp).toInt() }
        }
        val tvErr = TextView(this).apply {
            setTextColor(ContextCompat.getColor(this@MainActivity, R.color.rose_text))
            textSize = 12f
            visibility = View.GONE
            layoutParams = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT
            ).apply { topMargin = (4 * dp).toInt() }
        }

        etName.doAfterTextChanged { tvErr.visibility = View.GONE }
        etPwd.doAfterTextChanged { tvErr.visibility = View.GONE }

        container.addView(immutableHint)
        container.addView(nameLabel)
        container.addView(nameRow)
        container.addView(pwdLabel)
        container.addView(pwdRow)
        container.addView(cbVisible)
        container.addView(tvErr)

        val dialog = AlertDialog.Builder(this)
            .setTitle("新建房间")
            .setView(container)
            .setPositiveButton("创建并进入", null)
            .setNegativeButton("取消", null)
            .create()
        dialog.show()

        val posBtn = dialog.getButton(AlertDialog.BUTTON_POSITIVE)
        posBtn.setOnClickListener {
            val name = RoomNameGenerator.normalize(etName.text?.toString(), "")
            val pwd = etPwd.text?.toString()?.trim().orEmpty()
            if (name.isBlank()) {
                tvErr.text = "请输入房间名"
                tvErr.visibility = View.VISIBLE
                return@setOnClickListener
            }
            if (pwd.length < 8) {
                tvErr.text = "房间密码至少需要 8 位"
                tvErr.visibility = View.VISIBLE
                return@setOnClickListener
            }

            posBtn.isEnabled = false
            posBtn.text = "检查名称中..."
            etName.isEnabled = false
            etPwd.isEnabled = false
            cbVisible.isEnabled = false
            tvErr.visibility = View.GONE

            lifecycleScope.launch {
                val (available, errMsg) = app.syncEngine.checkNewRoomNameAvailable(name)
                if (!dialog.isShowing) return@launch
                if (!available) {
                    posBtn.isEnabled = true
                    posBtn.text = "创建并进入"
                    etName.isEnabled = true
                    etPwd.isEnabled = true
                    cbVisible.isEnabled = true
                    tvErr.text = errMsg ?: "房间名「$name」已被占用"
                    tvErr.visibility = View.VISIBLE
                    return@launch
                }
                val visible = cbVisible.isChecked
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
    }

    private fun showDirectJoinRoomDialog() {
        val dp = resources.displayMetrics.density
        val container = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding((20 * dp).toInt(), (12 * dp).toInt(), (20 * dp).toInt(), (4 * dp).toInt())
        }

        val tvHint = TextView(this).apply {
            text = "用于加入未在大厅公开的隐藏房间，连上后自动同步房间名与可见性"
            setTextColor(ContextCompat.getColor(this@MainActivity, R.color.text_muted))
            textSize = 12f
        }
        val etPassword = EditText(this).apply {
            hint = "输入对方分享的房间密码（至少 8 位）"
            isSingleLine = true
            typeface = Typeface.MONOSPACE
            textSize = 14f
            layoutParams = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT
            ).apply { topMargin = (10 * dp).toInt() }
        }
        val tvError = TextView(this).apply {
            setTextColor(ContextCompat.getColor(this@MainActivity, R.color.rose_text))
            textSize = 12f
            visibility = View.GONE
            layoutParams = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT
            ).apply { topMargin = (4 * dp).toInt() }
        }
        val cbFilesOnly = CheckBox(this).apply {
            text = "暂不同步剪贴板（仅传文件）"
            isChecked = false
            textSize = 13f
            layoutParams = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT
            ).apply { topMargin = (8 * dp).toInt() }
        }

        etPassword.doAfterTextChanged { tvError.visibility = View.GONE }
        container.addView(tvHint)
        container.addView(etPassword)
        container.addView(tvError)
        container.addView(cbFilesOnly)

        val dialog = AlertDialog.Builder(this)
            .setTitle("密码进房")
            .setView(container)
            .setPositiveButton("进入房间", null)
            .setNegativeButton("取消", null)
            .create()
        dialog.show()

        dialog.getButton(AlertDialog.BUTTON_POSITIVE).setOnClickListener {
            val pwd = etPassword.text?.toString()?.trim().orEmpty()
            if (pwd.length < 8) {
                tvError.text = "房间密码至少需要 8 位"
                tvError.visibility = View.VISIBLE
                return@setOnClickListener
            }

            val filesOnly = cbFilesOnly.isChecked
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
        val dp = resources.displayMetrics.density
        val container = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding((20 * dp).toInt(), (12 * dp).toInt(), (20 * dp).toInt(), (4 * dp).toInt())
        }

        val tvMeta = TextView(this).apply {
            text = "${room.sourceBadgeText} · ${room.peerCount.coerceAtLeast(1)} 台在线"
            setTextColor(ContextCompat.getColor(this@MainActivity, R.color.text_muted))
            textSize = 12f
        }
        val etPassword = EditText(this).apply {
            hint = "输入房间密码（至少 8 位）"
            isSingleLine = true
            typeface = Typeface.MONOSPACE
            textSize = 14f
            layoutParams = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT
            ).apply { topMargin = (10 * dp).toInt() }
        }
        val tvError = TextView(this).apply {
            setTextColor(ContextCompat.getColor(this@MainActivity, R.color.rose_text))
            textSize = 12f
            text = initialError.orEmpty()
            visibility = if (initialError.isNullOrBlank()) View.GONE else View.VISIBLE
            layoutParams = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT
            ).apply { topMargin = (4 * dp).toInt() }
        }
        val cbFilesOnly = CheckBox(this).apply {
            text = "暂不同步剪贴板（仅传文件）"
            isChecked = false
            textSize = 13f
            layoutParams = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT
            ).apply { topMargin = (8 * dp).toInt() }
        }

        container.addView(tvMeta)
        container.addView(etPassword)
        container.addView(tvError)
        container.addView(cbFilesOnly)

        val builder = AlertDialog.Builder(this)
            .setTitle("进入房间「${room.roomName}」")
            .setView(container)
            .setPositiveButton("进入房间", null)
            .setNegativeButton("取消", null)

        if (room.canRequestLanPair && !room.lanHost.isNullOrBlank() && !room.lanDeviceId.isNullOrBlank()) {
            builder.setNeutralButton("核对码申请") { d, _ ->
                d.dismiss()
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
        }

        val dialog = builder.create()
        dialog.show()

        val positiveBtn = dialog.getButton(AlertDialog.BUTTON_POSITIVE)
        positiveBtn.setOnClickListener {
            val pwd = etPassword.text?.toString()?.trim().orEmpty()
            if (pwd.length < 8) {
                tvError.text = "房间密码至少需要 8 位"
                tvError.visibility = View.VISIBLE
                return@setOnClickListener
            }

            tvError.visibility = View.GONE
            positiveBtn.isEnabled = false
            positiveBtn.text = "校验中..."
            etPassword.isEnabled = false
            cbFilesOnly.isEnabled = false

            lifecycleScope.launch {
                val res = app.syncEngine.verifyLobbyRoomPassword(room, pwd)
                if (!dialog.isShowing) return@launch
                if (res.success) {
                    val filesOnly = cbFilesOnly.isChecked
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
                    positiveBtn.isEnabled = true
                    positiveBtn.text = "进入房间"
                    etPassword.isEnabled = true
                    cbFilesOnly.isEnabled = true
                    tvError.text = res.errorMessage ?: "房间密码错误"
                    tvError.visibility = View.VISIBLE
                }
            }
        }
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
                        AlertDialog.Builder(this@MainActivity)
                            .setTitle("移除常用房间")
                            .setMessage("确定从「我的房间」移除「${saved.roomName}」？")
                            .setPositiveButton("移除") { _, _ ->
                                if (!guardNotSwitchingRoom()) return@setPositiveButton
                                val next = app.configStore.current.withoutSavedRoom(saved.groupId)
                                app.configStore.save(next)
                                loadRoomUi(next)
                                app.syncEngine.notifySavedRoomsChanged()
                                Toast.makeText(this@MainActivity, "已移除", Toast.LENGTH_SHORT).show()
                            }
                            .setNegativeButton("取消", null)
                            .show()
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
        app.configStore.save(updated)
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
        binding.etLanHint.setText(config.lanHint)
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
    }

    private fun saveSettingsFromUi() {
        val relayEnabled = binding.switchRelayEnabled.isChecked
        val relayUrl = binding.etRelayUrl.text.toString().trim()
        if (relayEnabled) {
            val normalized = RelayUrlNormalizer.normalize(relayUrl)
            if (normalized.isFailure) {
                val msg = normalized.exceptionOrNull()?.message ?: "已开启中转服务，请填写有效的域名或 IP:端口"
                Toast.makeText(this, msg, Toast.LENGTH_SHORT).show()
                return
            }
        }

        val cur = app.configStore.current
        val updated = cur.copy(
            deviceName = binding.etDeviceName.text.toString().trim().ifBlank { cur.deviceName },
            relayEnabled = relayEnabled,
            relayUrl = relayUrl,
            relayToken = binding.etRelayToken.text.toString().trim(),
            lanHint = binding.etLanHint.text.toString().trim(),
            lanUdpPort = ProtocolConstants.DEFAULT_LAN_UDP_PORT,
            autoStartOnBoot = true,
            syncEnabled = binding.switchSyncEnabled.isChecked,
            historyRetentionHours = selectedRetentionHours,
            excludeFromRecents = binding.switchExcludeFromRecents.isChecked,
            autoCheckUpdatesOnStartup = binding.switchAutoCheckUpdates.isChecked
        )
        lifecycleScope.launch {
            val ran = app.syncEngine.runRoomSwitchExclusive("正在保存设置并重新连接...") {
                app.configStore.save(updated)
                loadRoomUi(updated)
                applyExcludeFromRecents(updated.excludeFromRecents)
                withContext(Dispatchers.IO) {
                    app.historyStore.setRetentionHours(updated.historyRetentionHours)
                }
                app.syncEngine.applyConfigAndRestart(updated)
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

    private fun showUpdateAvailableBottomSheet(check: UpdateCheckResult) {
        if (isFinishing || isDestroyed) return
        val targetVer = check.latestVersion?.takeIf { it.isNotBlank() } ?: return
        activeUpdateSheet?.dismiss()

        val dialog = BottomSheetDialog(this)
        val sheetBinding = BottomSheetUpdateAvailableBinding.inflate(layoutInflater)
        dialog.setContentView(sheetBinding.root)
        dialog.setOnShowListener {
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
        sheetBinding.tvUpdateSheetNotes.text = check.releaseNotes?.takeIf { it.isNotBlank() }
            ?: "ClipSync v$targetVer 包含功能增强与体验优化，推荐更新。"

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
                    binding.tvUpdateStatus.text = "v$ver 已下载并通过 SHA-256 校验，点击下方按钮立即安装"
                    applyUpdateButtonStyle(text = "立即安装 v$ver", enabled = true, emphasized = true)
                    activeUpdateSheetBinding?.let { sb ->
                        sb.layoutUpdateSheetProgress.visibility = View.VISIBLE
                        sb.tvUpdateSheetProgressLabel.text = "v$ver 已下载并通过 SHA-256 校验"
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
            AlertDialog.Builder(this)
                .setTitle("需要允许安装应用")
                .setMessage("系统要求先在设置中允许 ClipSync「安装未知应用」，授权返回后将自动打开安装界面。")
                .setPositiveButton("去授权") { _, _ ->
                    pendingInstallAfterPermission = true
                    runCatching {
                        installPermissionLauncher.launch(appUpdateManager.buildUnknownSourcesSettingsIntent(this))
                    }.onFailure {
                        pendingInstallAfterPermission = false
                        Toast.makeText(this, "无法打开权限设置页，请在系统设置中开启安装未知应用权限", Toast.LENGTH_LONG).show()
                    }
                }
                .setNegativeButton("稍后", null)
                .show()
            return
        }
        launchApkInstaller(apkFile)
    }

    private fun launchApkInstaller(apkFile: File) {
        runCatching {
            startActivity(appUpdateManager.buildInstallIntent(this, apkFile))
        }.onFailure { err ->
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

    private fun handleShizukuActionClick() {
        app.shizukuBridge.refreshAndBind()
        val sh = app.shizukuBridge.status.value
        when {
            sh.monitorActive -> {
                Toast.makeText(this, "后台无感同步已开启", Toast.LENGTH_SHORT).show()
            }
            !sh.installed -> {
                showShizukuInstallGuideDialog()
            }
            !sh.binderAlive -> {
                showShizukuStartGuideDialog()
            }
            !sh.permissionGranted -> {
                app.shizukuBridge.requestPermissionIfNeeded()
            }
            else -> {
                Toast.makeText(this, "正在连接后台监听服务...", Toast.LENGTH_SHORT).show()
            }
        }
    }

    private fun showShizukuInstallGuideDialog() {
        AlertDialog.Builder(this)
            .setTitle("需要安装 Shizuku")
            .setMessage(
                "受 Android 系统限制，应用无法直接在后台读取剪贴板。ClipSync 需要配合免费开源工具「Shizuku」才能实现手机后台无感同步。\n\n" +
                    "开启步骤：\n" +
                    "1. 下载并安装 Shizuku\n" +
                    "2. 打开 Shizuku，按指引通过「无线调试」启动服务\n" +
                    "3. 返回 ClipSync 点击授权即可\n\n" +
                    "不安装也可正常使用：电脑→手机仍全自动同步，手机→电脑可用按钮、下拉磁贴或系统分享。"
            )
            .setPositiveButton("去下载 Shizuku") { _, _ ->
                runCatching {
                    val intent = Intent(Intent.ACTION_VIEW, Uri.parse("https://shizuku.rikka.app/zh-hans/download/"))
                    startActivity(intent)
                }.onFailure {
                    Toast.makeText(this, "无法打开浏览器，请自行搜索下载 Shizuku", Toast.LENGTH_LONG).show()
                }
            }
            .setNeutralButton("我已安装") { _, _ ->
                app.shizukuBridge.refreshAndBind()
                val latest = app.shizukuBridge.status.value
                when {
                    !latest.installed -> Toast.makeText(this, "暂未检测到 Shizuku，请先完成安装", Toast.LENGTH_SHORT).show()
                    !latest.binderAlive -> showShizukuStartGuideDialog()
                    !latest.permissionGranted -> app.shizukuBridge.requestPermissionIfNeeded()
                }
            }
            .setNegativeButton("暂不开启", null)
            .show()
    }

    private fun showShizukuStartGuideDialog() {
        AlertDialog.Builder(this)
            .setTitle("请先启动 Shizuku")
            .setMessage(
                "检测到手机已安装 Shizuku，但服务尚未启动。\n\n" +
                    "请打开 Shizuku，按页面提示通过「无线调试」启动服务，显示「正在运行」后返回 ClipSync 即可授权开启。"
            )
            .setPositiveButton("打开 Shizuku") { _, _ ->
                val launchIntent = packageManager.getLaunchIntentForPackage(ShizukuClipboardBridge.SHIZUKU_PACKAGE_NAME)
                if (launchIntent != null) {
                    runCatching { startActivity(launchIntent) }
                        .onFailure { Toast.makeText(this, "无法打开 Shizuku，请从桌面手动打开", Toast.LENGTH_SHORT).show() }
                } else {
                    Toast.makeText(this, "请从手机桌面打开 Shizuku", Toast.LENGTH_SHORT).show()
                }
            }
            .setNeutralButton("重新检测") { _, _ ->
                app.shizukuBridge.refreshAndBind()
                val latest = app.shizukuBridge.status.value
                when {
                    latest.monitorActive -> Toast.makeText(this, "后台无感同步已开启", Toast.LENGTH_SHORT).show()
                    latest.binderAlive && !latest.permissionGranted -> app.shizukuBridge.requestPermissionIfNeeded()
                    !latest.binderAlive -> Toast.makeText(this, "Shizuku 仍未启动，请先在 Shizuku 中开启服务", Toast.LENGTH_SHORT).show()
                }
            }
            .setNegativeButton("取消", null)
            .show()
    }
}
