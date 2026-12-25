package com.clipsync.app.ui

import android.Manifest
import android.content.Intent
import android.content.pm.PackageManager
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.os.PowerManager
import android.provider.Settings
import android.view.View
import android.widget.Toast
import androidx.activity.result.contract.ActivityResultContracts
import androidx.appcompat.app.AppCompatActivity
import androidx.core.content.ContextCompat
import androidx.lifecycle.lifecycleScope
import androidx.recyclerview.widget.LinearLayoutManager
import com.clipsync.app.ClipSyncApplication
import com.clipsync.app.data.AppConfig
import com.clipsync.app.databinding.ActivityMainBinding
import com.clipsync.app.protocol.PairingUri
import com.clipsync.app.protocol.ProtocolConstants
import com.clipsync.app.service.SyncForegroundService
import com.clipsync.app.transport.StatusLevel
import com.google.android.material.tabs.TabLayout
import com.journeyapps.barcodescanner.ScanContract
import com.journeyapps.barcodescanner.ScanOptions
import kotlinx.coroutines.launch

class MainActivity : AppCompatActivity() {

    private lateinit var binding: ActivityMainBinding
    private lateinit var app: ClipSyncApplication
    private lateinit var adapter: HistoryAdapter

    private val notifPermissionLauncher = registerForActivityResult(
        ActivityResultContracts.RequestPermission()
    ) { /* optional notification permission */ }

    private val qrScanLauncher = registerForActivityResult(ScanContract()) { result ->
        val raw = result.contents ?: return@registerForActivityResult
        PairingUri.parse(raw).onSuccess { info ->
            binding.etSyncKey.setText(info.syncKey)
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
        super.onCreate(savedInstanceState)
        app = application as ClipSyncApplication
        binding = ActivityMainBinding.inflate(layoutInflater)
        setContentView(binding.root)

        requestNotificationPermissionIfNeeded()
        SyncForegroundService.start(this)

        setupTabs()
        setupHistoryList()
        loadConfigIntoUi(app.configStore.current)
        setupButtons()
        observeState()
    }

    override fun onWindowFocusChanged(hasFocus: Boolean) {
        super.onWindowFocusChanged(hasFocus)
        if (!hasFocus) return
        // Foreground fallback: if Shizuku is not active, check clipboard once when returning to app
        if (!app.shizukuBridge.status.value.monitorActive && app.configStore.current.syncKey.isNotBlank()) {
            app.clipboardController.readForegroundClipboard()?.let { captured ->
                app.syncEngine.publishLocalCapture(captured)
            }
        }
    }

    private fun setupTabs() {
        binding.tabLayout.addTab(binding.tabLayout.newTab().setText("状态与记录"))
        binding.tabLayout.addTab(binding.tabLayout.newTab().setText("配对与设置"))
        binding.tabLayout.addOnTabSelectedListener(object : TabLayout.OnTabSelectedListener {
            override fun onTabSelected(tab: TabLayout.Tab) {
                val showHistory = tab.position == 0
                binding.panelHistory.visibility = if (showHistory) View.VISIBLE else View.GONE
                binding.panelSettings.visibility = if (showHistory) View.GONE else View.VISIBLE
            }
            override fun onTabUnselected(tab: TabLayout.Tab) {}
            override fun onTabReselected(tab: TabLayout.Tab) {}
        })
    }

    private fun setupHistoryList() {
        adapter = HistoryAdapter { item ->
            app.clipboardController.copyFromHistoryLocally(item.kind, item.mime, item.fullText, item.imageFilePath)
            Toast.makeText(this, "已重新复制到本机剪贴板", Toast.LENGTH_SHORT).show()
        }
        binding.rvHistory.layoutManager = LinearLayoutManager(this)
        binding.rvHistory.adapter = adapter
    }

    private fun setupButtons() {
        binding.btnReconnect.setOnClickListener {
            app.syncEngine.triggerReconnectAndProbe()
            app.shizukuBridge.refreshAndBind()
            Toast.makeText(this, "已触发立即重连与局域网探测", Toast.LENGTH_SHORT).show()
        }

        binding.btnPushNow.setOnClickListener {
            if (app.configStore.current.syncKey.isBlank()) {
                Toast.makeText(this, "请先到“配对与设置”扫码配对", Toast.LENGTH_SHORT).show()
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

        binding.btnShizukuAuth.setOnClickListener {
            app.shizukuBridge.requestPermissionIfNeeded()
        }

        binding.btnClearHistory.setOnClickListener {
            app.historyStore.clear()
        }

        binding.btnScanQr.setOnClickListener {
            val opts = ScanOptions().apply {
                setPrompt("扫描 Windows 端 ClipSync 配对二维码")
                setBeepEnabled(false)
                setOrientationLocked(true)
            }
            qrScanLauncher.launch(opts)
        }

        binding.btnSaveSettings.setOnClickListener {
            saveSettingsFromUi()
        }

        binding.btnBatteryWhitelist.setOnClickListener {
            requestBatteryOptimizationWhitelist()
        }
    }

    private fun observeState() {
        lifecycleScope.launch {
            app.syncEngine.status.collect { snap ->
                binding.tvStatusTitle.text = snap.summaryText
                binding.tvStatusDetail.text = snap.detailText
                val color = when (snap.level) {
                    StatusLevel.LanDirect -> 0xFF10B981.toInt()
                    StatusLevel.RelayOnline -> 0xFF2563EB.toInt()
                    StatusLevel.Connecting -> 0xFFF59E0B.toInt()
                    StatusLevel.Error -> 0xFFEF4444.toInt()
                    else -> 0xFF64748B.toInt()
                }
                binding.viewStatusDot.setBackgroundColor(color)
                binding.tvGroupId.text = if (snap.groupId.isBlank()) "组 ID: 未配置" else "组 ID: ${snap.groupId}"
            }
        }

        lifecycleScope.launch {
            app.shizukuBridge.status.collect { sh ->
                binding.tvShizukuStatus.text = sh.message
                binding.btnShizukuAuth.visibility = if (sh.monitorActive) View.GONE else View.VISIBLE
                binding.btnShizukuAuth.text = when {
                    !sh.binderAlive -> "重试检测 Shizuku"
                    !sh.permissionGranted -> "授权 Shizuku"
                    else -> "重新绑定 Shizuku"
                }
            }
        }

        lifecycleScope.launch {
            app.historyStore.items.collect { list ->
                adapter.submitList(list)
                binding.tvEmptyHint.visibility = if (list.isEmpty()) View.VISIBLE else View.GONE
            }
        }
    }

    private fun loadConfigIntoUi(config: AppConfig) {
        binding.etDeviceName.setText(config.deviceName)
        binding.etSyncKey.setText(config.syncKey)
        binding.etRelayUrl.setText(config.relayUrl)
        binding.etRelayToken.setText(config.relayToken)
        binding.etLanHint.setText(config.lanHint)
        binding.switchAutoStart.isChecked = config.autoStartOnBoot
        binding.switchSyncEnabled.isChecked = config.syncEnabled
    }

    private fun saveSettingsFromUi() {
        val syncKey = binding.etSyncKey.text.toString().trim()
        if (syncKey.length < 8) {
            Toast.makeText(this, "同步密钥至少 8 位（推荐直接扫码导入）", Toast.LENGTH_SHORT).show()
            return
        }

        val relayUrl = binding.etRelayUrl.text.toString().trim()
        if (relayUrl.isNotEmpty() &&
            !relayUrl.startsWith("ws://", ignoreCase = true) &&
            !relayUrl.startsWith("wss://", ignoreCase = true)
        ) {
            Toast.makeText(this, "中转地址需以 ws:// 或 wss:// 开头（或留空）", Toast.LENGTH_SHORT).show()
            return
        }

        val cur = app.configStore.current
        val updated = cur.copy(
            deviceName = binding.etDeviceName.text.toString().trim().ifBlank { cur.deviceName },
            syncKey = syncKey,
            relayUrl = relayUrl,
            relayToken = binding.etRelayToken.text.toString().trim(),
            lanHint = binding.etLanHint.text.toString().trim(),
            lanUdpPort = ProtocolConstants.DEFAULT_LAN_UDP_PORT,
            autoStartOnBoot = binding.switchAutoStart.isChecked,
            syncEnabled = binding.switchSyncEnabled.isChecked
        )
        app.configStore.save(updated)
        app.syncEngine.applyConfigAndRestart(updated)
        Toast.makeText(this, "设置已保存并重新连接", Toast.LENGTH_SHORT).show()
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
