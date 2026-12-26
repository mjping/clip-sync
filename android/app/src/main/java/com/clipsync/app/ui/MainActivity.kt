package com.clipsync.app.ui

import android.Manifest
import android.content.Intent
import android.content.pm.PackageManager
import android.content.res.ColorStateList
import android.graphics.Color
import android.graphics.Typeface
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.os.PowerManager
import android.provider.Settings
import android.view.View
import android.widget.FrameLayout
import android.widget.ImageView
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
import androidx.core.view.WindowInsetsCompat
import androidx.core.widget.doAfterTextChanged
import androidx.lifecycle.lifecycleScope
import androidx.recyclerview.widget.LinearLayoutManager
import com.clipsync.app.ClipSyncApplication
import com.clipsync.app.R
import com.clipsync.app.data.AppConfig
import com.clipsync.app.data.AppLogger
import com.clipsync.app.data.FileTransferItem
import com.clipsync.app.databinding.ActivityMainBinding
import com.clipsync.app.protocol.PairingUri
import com.clipsync.app.protocol.ProtocolConstants
import com.clipsync.app.service.SyncForegroundService
import com.clipsync.app.transport.ScannedLanDevice
import com.clipsync.app.transport.StatusLevel
import com.journeyapps.barcodescanner.ScanContract
import com.journeyapps.barcodescanner.ScanOptions
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.flow.MutableStateFlow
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
    private var currentTab: MainTab = MainTab.CLIPBOARD
    private var activePairJob: Job? = null
    private var selectedRetentionHours: Int = AppConfig.DEFAULT_HISTORY_RETENTION_HOURS
    private var advancedSettingsExpanded: Boolean = false
    private val historySearchQuery = MutableStateFlow("")
    private val historyFilter = MutableStateFlow(HistoryFilter.ALL)

    private val notifPermissionLauncher = registerForActivityResult(
        ActivityResultContracts.RequestPermission()
    ) { /* optional notification permission */ }

    private val filePickerLauncher = registerForActivityResult(
        ActivityResultContracts.OpenMultipleDocuments()
    ) { uris ->
        if (uris.isNullOrEmpty()) return@registerForActivityResult
        sendSelectedUris(uris)
    }

    private val qrScanLauncher = registerForActivityResult(ScanContract()) { result ->
        val raw = result.contents ?: return@registerForActivityResult
        PairingUri.parse(raw).onSuccess { info ->
            val hasRelay = !info.relayUrl.isNullOrBlank()
            binding.etSyncKey.setText(info.syncKey)
            binding.switchRelayEnabled.isChecked = hasRelay
            binding.layoutRelayFields.visibility = if (hasRelay) View.VISIBLE else View.GONE
            binding.etRelayUrl.setText(info.relayUrl.orEmpty())
            binding.etRelayToken.setText(info.relayToken.orEmpty())
            binding.etLanHint.setText(info.lanEndpoint.orEmpty())
            saveSettingsFromUi()
            Toast.makeText(this, "扫码配对成功，正在连接...", Toast.LENGTH_SHORT).show()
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
        binding = ActivityMainBinding.inflate(layoutInflater)
        setContentView(binding.root)

        applyEdgeToEdgeInsets()
        requestNotificationPermissionIfNeeded()
        SyncForegroundService.start(this)

        setupBottomNav()
        handleIntentTab(intent)
        setupLists()
        loadConfigIntoUi(app.configStore.current)
        setupButtons()
        refreshBatteryWhitelistVisibility()
        observeState()
    }

    override fun onResume() {
        super.onResume()
        refreshBatteryWhitelistVisibility()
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
        app.historyStore.pruneExpired()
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
            MainTab.PAIRING -> "设备配对"
            MainTab.SETTINGS -> "系统设置"
        }

        applyNavItemStyle(binding.navPillClipboard, binding.navIconClipboard, binding.navLabelClipboard, tab == MainTab.CLIPBOARD)
        applyNavItemStyle(binding.navPillFiles, binding.navIconFiles, binding.navLabelFiles, tab == MainTab.FILES)
        applyNavItemStyle(binding.navPillPairing, binding.navIconPairing, binding.navLabelPairing, tab == MainTab.PAIRING)
        applyNavItemStyle(binding.navPillSettings, binding.navIconSettings, binding.navLabelSettings, tab == MainTab.SETTINGS)

        if (tab == MainTab.PAIRING) {
            app.syncEngine.scanLanDevices()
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
            onClick = { item ->
                app.clipboardController.copyFromHistoryLocally(
                    item.kind,
                    item.mime,
                    item.fullText,
                    item.htmlContent,
                    item.imageFilePath
                )
                Toast.makeText(this, "已重新复制到本机剪贴板", Toast.LENGTH_SHORT).show()
            },
            onPinClick = { item ->
                val pinned = app.historyStore.togglePin(item.eventId)
                Toast.makeText(this, if (pinned) "已置顶（不受过期与清空影响）" else "已取消置顶", Toast.LENGTH_SHORT).show()
            }
        )
        binding.rvHistory.layoutManager = LinearLayoutManager(this)
        binding.rvHistory.adapter = historyAdapter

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
    }

    private fun setupButtons() {
        binding.btnReconnect.setOnClickListener {
            app.syncEngine.triggerReconnectAndProbe()
            app.shizukuBridge.refreshAndBind()
            Toast.makeText(this, "已触发立即重连与局域网探测", Toast.LENGTH_SHORT).show()
        }

        binding.btnPushNow.setOnClickListener {
            if (app.configStore.current.syncKey.isBlank()) {
                selectTab(MainTab.PAIRING)
                Toast.makeText(this, "请先在“配对”页扫描二维码配对", Toast.LENGTH_SHORT).show()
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
            if (app.configStore.current.syncKey.isBlank()) {
                selectTab(MainTab.PAIRING)
                Toast.makeText(this, "请先在“配对”页扫描二维码连接电脑", Toast.LENGTH_SHORT).show()
                return@setOnClickListener
            }
            filePickerLauncher.launch(arrayOf("*/*"))
        }

        binding.btnClearFiles.setOnClickListener {
            app.fileTransferStore.clearFinished()
            Toast.makeText(this, "已清空已完成的文件记录", Toast.LENGTH_SHORT).show()
        }

        val shizukuClick = View.OnClickListener {
            app.shizukuBridge.requestPermissionIfNeeded()
        }
        binding.btnShizukuAuth.setOnClickListener(shizukuClick)
        binding.btnPairingShizuku.setOnClickListener(shizukuClick)

        binding.btnClearHistory.setOnClickListener {
            val keptPinned = app.historyStore.clear()
            if (keptPinned > 0) {
                Toast.makeText(this, "已清空未置顶记录（保留 $keptPinned 条置顶）", Toast.LENGTH_SHORT).show()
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
            app.syncEngine.scanLanDevices()
        }

        binding.btnScanQr.setOnClickListener {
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
            saveSettingsFromUi()
        }

        binding.switchRelayEnabled.setOnCheckedChangeListener { _, isChecked ->
            binding.layoutRelayFields.visibility = if (isChecked) View.VISIBLE else View.GONE
        }

        binding.headerAdvancedSettings.setOnClickListener {
            advancedSettingsExpanded = !advancedSettingsExpanded
            binding.layoutAdvancedSettings.visibility = if (advancedSettingsExpanded) View.VISIBLE else View.GONE
            binding.ivAdvancedChevron.animate()
                .rotation(if (advancedSettingsExpanded) 180f else 0f)
                .setDuration(150L)
                .start()
        }

        binding.btnBatteryWhitelist.setOnClickListener {
            requestBatteryOptimizationWhitelist()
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

    private fun sendSelectedUris(uris: List<Uri>) {
        Toast.makeText(
            this,
            if (uris.size == 1) "开始流式加密发送文件..." else "开始依次流式发送 ${uris.size} 个文件...",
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
                app.syncEngine.sendLocalFiles(sources) { err ->
                    runOnUiThread { Toast.makeText(this@MainActivity, err, Toast.LENGTH_LONG).show() }
                }
            }
        }
    }

    private fun onLanDeviceActionClicked(device: ScannedLanDevice) {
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
        runCatching {
            val uri = Uri.parse(item.localUri)
            val viewIntent = Intent(Intent.ACTION_VIEW).apply {
                setDataAndType(uri, item.mime.ifBlank { "*/*" })
                addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
            }
            startActivity(Intent.createChooser(viewIntent, "打开 ${item.fileName}"))
        }.onFailure {
            Toast.makeText(this, "未找到可打开该文件的应用，文件位于 Download/ClipSync", Toast.LENGTH_LONG).show()
        }
    }

    private fun observeState() {
        lifecycleScope.launch {
            app.syncEngine.status.collect { snap ->
                binding.tvStatusTitle.text = snap.summaryText
                binding.tvStatusDetail.text = snap.detailText.ifBlank { "等待设备连接或剪贴板变化" }
                val (dotColor, haloColor) = when (snap.level) {
                    StatusLevel.LanDirect -> 0xFF00B386.toInt() to 0xFFCCF3E8.toInt()
                    StatusLevel.RelayOnline -> 0xFF2563EB.toInt() to 0xFFDBEAFE.toInt()
                    StatusLevel.Connecting -> 0xFFF59E0B.toInt() to 0xFFFEF3C7.toInt()
                    StatusLevel.Error -> 0xFFEF4444.toInt() to 0xFFFEE2E2.toInt()
                    else -> 0xFF64748B.toInt() to 0xFFE2E8F0.toInt()
                }
                binding.viewStatusDot.backgroundTintList = ColorStateList.valueOf(dotColor)
                binding.viewStatusHalo.backgroundTintList = ColorStateList.valueOf(haloColor)
                binding.tvGroupId.text = if (snap.groupId.isBlank()) "组 ID: 未配置" else "组 ID: ${snap.groupId}"

                val showReconnect = snap.level == StatusLevel.Connecting ||
                    snap.level == StatusLevel.Error
                binding.btnReconnect.visibility = if (showReconnect) View.VISIBLE else View.GONE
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
                binding.tvShizukuStatus.text = sh.message
                binding.tvPairingShizukuDetail.text = sh.message

                val actionText = when {
                    !sh.binderAlive -> "重试检测"
                    !sh.permissionGranted -> "授权 Shizuku"
                    else -> "重新绑定"
                }
                binding.btnShizukuAuth.visibility = if (sh.monitorActive) View.GONE else View.VISIBLE
                binding.btnShizukuAuth.text = actionText
                binding.btnPairingShizuku.visibility = if (sh.monitorActive) View.GONE else View.VISIBLE
                binding.btnPairingShizuku.text = actionText
                binding.btnPushNow.visibility = if (sh.monitorActive) View.GONE else View.VISIBLE

                val bannerBg = if (sh.monitorActive) 0xFFE6F8F3.toInt() else 0xFFFFFFFF.toInt()
                val accentTint = if (sh.monitorActive) 0xFF047857.toInt() else 0xFF4B5563.toInt()
                binding.shizukuBanner.backgroundTintList = ColorStateList.valueOf(bannerBg)
                binding.ivShizukuIcon.imageTintList = ColorStateList.valueOf(accentTint)
                binding.tvShizukuStatus.setTextColor(accentTint)
            }
        }

        lifecycleScope.launch {
            combine(
                app.historyStore.items,
                historySearchQuery,
                historyFilter,
                app.configStore.config
            ) { allItems, query, filter, cfg ->
                val tokens = query.split(" ").filter { it.isNotBlank() }
                val filtered = allItems.filter { item ->
                    val kindMatch = when (filter) {
                        HistoryFilter.ALL -> true
                        HistoryFilter.TEXT -> item.kind == ProtocolConstants.KIND_TEXT
                        HistoryFilter.IMAGE -> item.kind == ProtocolConstants.KIND_IMAGE
                    }
                    if (!kindMatch) return@filter false
                    if (tokens.isEmpty()) return@filter true

                    val kindLabel = when {
                        item.kind == ProtocolConstants.KIND_IMAGE -> "图片"
                        item.hasRtf -> "富文本"
                        item.hasHtml -> "HTML"
                        else -> "文本"
                    }
                    val dirLabel = if (item.isIncoming) "收" else "发"
                    tokens.all { tok ->
                        (item.fullText?.contains(tok, ignoreCase = true) == true) ||
                            item.previewText.contains(tok, ignoreCase = true) ||
                            item.senderName.contains(tok, ignoreCase = true) ||
                            item.transportLabel.contains(tok, ignoreCase = true) ||
                            kindLabel.contains(tok, ignoreCase = true) ||
                            dirLabel.contains(tok, ignoreCase = true) ||
                            (item.isPinned && "置顶".contains(tok, ignoreCase = true))
                    }
                }
                Triple(
                    Pair(allItems.size, cfg.historyRetentionHours),
                    filtered,
                    query.isNotBlank() || filter != HistoryFilter.ALL
                )
            }.collect { (meta, filtered, isFiltering) ->
                val (totalCount, retentionHours) = meta
                val retentionLabel = AppConfig.formatRetentionLabel(retentionHours)
                historyAdapter.submitList(filtered)
                val hasItems = filtered.isNotEmpty()
                binding.historyActionRow.visibility = if (totalCount > 0) View.VISIBLE else View.GONE
                binding.tvHistorySummary.text = if (isFiltering) {
                    "匹配 ${filtered.size} / 共 $totalCount 条"
                } else {
                    "共 $totalCount 条 · 保留$retentionLabel · 点击复制"
                }
                binding.rvHistory.visibility = if (hasItems) View.VISIBLE else View.GONE
                binding.emptyStateCard.visibility = if (hasItems) View.GONE else View.VISIBLE
                if (!hasItems && isFiltering && totalCount > 0) {
                    binding.tvEmptyHistoryTitle.text = "未找到匹配的剪贴板记录"
                    binding.tvEmptyHistorySubtitle.text = "试试更换关键词或切换筛选类型。"
                } else {
                    binding.tvEmptyHistoryTitle.text = "暂无剪贴板同步记录"
                    binding.tvEmptyHistorySubtitle.text = "在电脑或手机复制文本 / 图片后，将自动加密同步并显示在这里。"
                }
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
                lanDeviceAdapter.submitList(devices)
                val hasDevices = devices.isNotEmpty()
                binding.rvLanDevices.visibility = if (hasDevices) View.VISIBLE else View.GONE
                binding.tvEmptyLanDevices.visibility = if (hasDevices) View.GONE else View.VISIBLE
            }
        }

        lifecycleScope.launch {
            app.syncEngine.isScanningLan.collect { scanning ->
                binding.btnScanLanDevices.isEnabled = !scanning
                binding.btnScanLanDevices.text = if (scanning) "扫描中..." else "扫描"
            }
        }

        lifecycleScope.launch {
            app.syncEngine.userNotices.collect { msg ->
                Toast.makeText(this@MainActivity, msg, Toast.LENGTH_SHORT).show()
            }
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

    private fun loadConfigIntoUi(config: AppConfig) {
        binding.etDeviceName.setText(config.deviceName)
        binding.etSyncKey.setText(config.syncKey)
        binding.switchRelayEnabled.isChecked = config.relayEnabled
        binding.layoutRelayFields.visibility = if (config.relayEnabled) View.VISIBLE else View.GONE
        binding.etRelayUrl.setText(config.relayUrl)
        binding.etRelayToken.setText(config.relayToken)
        binding.etLanHint.setText(config.lanHint)
        binding.switchAutoStart.isChecked = config.autoStartOnBoot
        binding.switchSyncEnabled.isChecked = config.syncEnabled
        selectRetentionHours(config.historyRetentionHours)
    }

    private fun saveSettingsFromUi() {
        val syncKey = binding.etSyncKey.text.toString().trim()
        if (syncKey.length < 8) {
            Toast.makeText(this, "同步密钥至少 8 位（推荐直接扫码导入）", Toast.LENGTH_SHORT).show()
            return
        }

        val relayEnabled = binding.switchRelayEnabled.isChecked
        val relayUrl = binding.etRelayUrl.text.toString().trim()
        if (relayEnabled &&
            !relayUrl.startsWith("ws://", ignoreCase = true) &&
            !relayUrl.startsWith("wss://", ignoreCase = true)
        ) {
            Toast.makeText(this, "已开启中转服务，请填写以 ws:// 或 wss:// 开头的中转地址", Toast.LENGTH_SHORT).show()
            return
        }

        val cur = app.configStore.current
        val updated = cur.copy(
            deviceName = binding.etDeviceName.text.toString().trim().ifBlank { cur.deviceName },
            syncKey = syncKey,
            relayEnabled = relayEnabled,
            relayUrl = relayUrl,
            relayToken = binding.etRelayToken.text.toString().trim(),
            lanHint = binding.etLanHint.text.toString().trim(),
            lanUdpPort = ProtocolConstants.DEFAULT_LAN_UDP_PORT,
            autoStartOnBoot = binding.switchAutoStart.isChecked,
            syncEnabled = binding.switchSyncEnabled.isChecked,
            historyRetentionHours = selectedRetentionHours
        )
        app.configStore.save(updated)
        app.historyStore.setRetentionHours(updated.historyRetentionHours)
        app.syncEngine.applyConfigAndRestart(updated)
        Toast.makeText(this, "设置已保存并重新连接", Toast.LENGTH_SHORT).show()
    }

    private fun refreshBatteryWhitelistVisibility() {
        val pm = getSystemService(POWER_SERVICE) as PowerManager
        val ignoring = pm.isIgnoringBatteryOptimizations(packageName)
        binding.cardBatteryWhitelist.visibility = if (ignoring) View.GONE else View.VISIBLE
    }

    private fun requestNotificationPermissionIfNeeded() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            if (ContextCompat.checkSelfPermission(this, Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED) {
                notifPermissionLauncher.launch(Manifest.permission.POST_NOTIFICATIONS)
            }
        }
    }

    private fun requestBatteryOptimizationWhitelist() {
        val pm = getSystemService(POWER_SERVICE) as PowerManager
        if (pm.isIgnoringBatteryOptimizations(packageName)) {
            Toast.makeText(this, "已在电池优化白名单中", Toast.LENGTH_SHORT).show()
            return
        }
        runCatching {
            startActivity(Intent(Settings.ACTION_REQUEST_IGNORE_BATTERY_OPTIMIZATIONS).apply {
                data = Uri.parse("package:$packageName")
            })
        }.onFailure {
            startActivity(Intent(Settings.ACTION_IGNORE_BATTERY_OPTIMIZATION_SETTINGS))
        }
    }
}
