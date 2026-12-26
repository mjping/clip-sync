package com.clipsync.app.data

import android.content.Context
import android.os.Build
import com.clipsync.app.crypto.SyncCrypto
import com.clipsync.app.protocol.ProtocolConstants
import com.clipsync.app.protocol.ProtocolJson
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.serialization.Serializable
import kotlinx.serialization.encodeToString
import java.io.File
import java.security.SecureRandom

data class AppConfig(
    val deviceId: String,
    val deviceName: String,
    val syncKey: String,
    val relayEnabled: Boolean = false,
    val relayUrl: String,
    val relayToken: String,
    val lanHint: String,
    val lanUdpPort: Int,
    val autoStartOnBoot: Boolean,
    val syncEnabled: Boolean,
    val historyRetentionHours: Int = DEFAULT_HISTORY_RETENTION_HOURS
) {
    val effectiveRelayUrl: String get() = if (relayEnabled) relayUrl.trim() else ""
    val effectiveRelayToken: String get() = if (relayEnabled) relayToken.trim() else ""

    companion object {
        const val DEFAULT_HISTORY_RETENTION_HOURS = 168 // 7 days; 0 = forever

        fun normalizeRetentionHours(hours: Int): Int = when {
            hours < 0 -> DEFAULT_HISTORY_RETENTION_HOURS
            else -> hours
        }

        fun formatRetentionLabel(hours: Int): String = when {
            hours <= 0 -> "永久"
            hours == 24 -> "24 小时"
            hours % 24 == 0 -> "${hours / 24} 天"
            else -> "$hours 小时"
        }
    }
}

class AppConfigStore(context: Context) {
    private val prefs = context.getSharedPreferences("clipsync_config", Context.MODE_PRIVATE)
    private val _config = MutableStateFlow(loadOrCreate())
    val config: StateFlow<AppConfig> = _config.asStateFlow()

    val current: AppConfig get() = _config.value

    private fun loadOrCreate(): AppConfig {
        var deviceId = prefs.getString("device_id", null)
        if (deviceId.isNullOrBlank()) {
            val bytes = ByteArray(4).also { SecureRandom().nextBytes(it) }
            deviceId = "and-${SyncCrypto.toHexLower(bytes)}"
            prefs.edit().putString("device_id", deviceId).apply()
        }

        val defaultName = "${Build.MANUFACTURER} ${Build.MODEL}".trim().ifBlank { "Android" }
        val deviceName = prefs.getString("device_name", null)?.takeIf { it.isNotBlank() } ?: defaultName
        val syncKey = prefs.getString("sync_key", "") ?: ""
        val relayUrl = prefs.getString("relay_url", "") ?: ""
        val relayEnabled = if (prefs.contains("relay_enabled")) {
            prefs.getBoolean("relay_enabled", false)
        } else {
            relayUrl.isNotBlank()
        }
        val relayToken = prefs.getString("relay_token", "") ?: ""
        val lanHint = prefs.getString("lan_hint", "") ?: ""
        val lanUdpPort = prefs.getInt("lan_udp_port", ProtocolConstants.DEFAULT_LAN_UDP_PORT)
        val autoStart = prefs.getBoolean("auto_start", true)
        val syncEnabled = prefs.getBoolean("sync_enabled", true)
        val retentionHours = AppConfig.normalizeRetentionHours(
            prefs.getInt("history_retention_hours", AppConfig.DEFAULT_HISTORY_RETENTION_HOURS)
        )

        return AppConfig(
            deviceId = deviceId,
            deviceName = deviceName,
            syncKey = syncKey,
            relayEnabled = relayEnabled,
            relayUrl = relayUrl,
            relayToken = relayToken,
            lanHint = lanHint,
            lanUdpPort = lanUdpPort,
            autoStartOnBoot = autoStart,
            syncEnabled = syncEnabled,
            historyRetentionHours = retentionHours
        )
    }

    fun save(updated: AppConfig) {
        val normalizedRetention = AppConfig.normalizeRetentionHours(updated.historyRetentionHours)
        val normalized = updated.copy(historyRetentionHours = normalizedRetention)
        prefs.edit()
            .putString("device_id", normalized.deviceId)
            .putString("device_name", normalized.deviceName.trim())
            .putString("sync_key", normalized.syncKey.trim())
            .putBoolean("relay_enabled", normalized.relayEnabled)
            .putString("relay_url", normalized.relayUrl.trim())
            .putString("relay_token", normalized.relayToken.trim())
            .putString("lan_hint", normalized.lanHint.trim())
            .putInt("lan_udp_port", normalized.lanUdpPort)
            .putBoolean("auto_start", normalized.autoStartOnBoot)
            .putBoolean("sync_enabled", normalized.syncEnabled)
            .putInt("history_retention_hours", normalized.historyRetentionHours)
            .apply()
        _config.value = normalized
    }

    fun saveLastLanEndpoint(endpoint: String) {
        if (endpoint.isBlank()) return
        prefs.edit().putString("last_lan_endpoint", endpoint).apply()
    }

    fun clearLastLanEndpoint() {
        prefs.edit().remove("last_lan_endpoint").apply()
    }

    fun getLastLanEndpoint(): String? =
        prefs.getString("last_lan_endpoint", null)?.takeIf { it.isNotBlank() }
}

@Serializable
data class SyncHistoryItem(
    val eventId: String,
    val timeMillis: Long,
    val isIncoming: Boolean,
    val kind: String,
    val mime: String,
    val senderName: String,
    val previewText: String,
    val fullText: String?,
    val imageFilePath: String?,
    val byteSize: Int,
    val transportLabel: String,
    val statusLabel: String,
    val isError: Boolean = false,
    val isPendingBackfill: Boolean = false,
    val htmlContent: String? = null,
    val rtfContent: String? = null,
    val isPinned: Boolean = false,
    val pinnedAtMillis: Long = 0L
) {
    val hasHtml: Boolean get() = !htmlContent.isNullOrBlank()
    val hasRtf: Boolean get() = !rtfContent.isNullOrBlank()
    val canPin: Boolean get() = kind == ProtocolConstants.KIND_TEXT
}

class HistoryStore internal constructor(
    private val imageDir: File,
    private val historyFile: File? = null,
    initialRetentionHours: Int = AppConfig.DEFAULT_HISTORY_RETENTION_HOURS,
    private val nowMillisProvider: () -> Long = { System.currentTimeMillis() }
) {
    constructor(
        context: Context,
        initialRetentionHours: Int = AppConfig.DEFAULT_HISTORY_RETENTION_HOURS
    ) : this(
        imageDir = File(context.filesDir, "synced_images"),
        historyFile = File(context.filesDir, "clipboard_history.json"),
        initialRetentionHours = initialRetentionHours
    )

    companion object {
        internal fun supersededStatusFor(transportLabel: String): String = "未同步"
    }

    private val gate = Any()
    @Volatile
    private var retentionHours: Int = AppConfig.normalizeRetentionHours(initialRetentionHours)
    private val _items = MutableStateFlow<List<SyncHistoryItem>>(emptyList())
    val items: StateFlow<List<SyncHistoryItem>> = _items.asStateFlow()

    init {
        imageDir.mkdirs()
        val loaded = loadPersistedItems()
        val pruned = sortDisplayOrder(filterRetained(loaded))
        _items.value = pruned
        if (pruned != loaded) {
            persistSnapshot(pruned)
        }
        pruneImages(pruned)
    }

    fun setRetentionHours(hours: Int) {
        val normalized = AppConfig.normalizeRetentionHours(hours)
        synchronized(gate) {
            retentionHours = normalized
            val current = _items.value
            val pruned = filterRetained(current)
            if (pruned.size != current.size) {
                _items.value = pruned
                persistSnapshot(pruned)
            }
            pruneImages(pruned)
        }
    }

    fun pruneExpired() {
        synchronized(gate) {
            val current = _items.value
            val pruned = filterRetained(current)
            if (pruned.size != current.size) {
                _items.value = pruned
                persistSnapshot(pruned)
            }
            pruneImages(pruned)
        }
    }

    fun add(item: SyncHistoryItem) {
        synchronized(gate) {
            val current = _items.value.toMutableList()
            current.add(0, item)
            val pruned = sortDisplayOrder(filterRetained(current))
            _items.value = pruned
            persistSnapshot(pruned)
            if (pruned.size != current.size) {
                pruneImages(pruned)
            }
        }
    }

    fun togglePin(eventId: String): Boolean {
        synchronized(gate) {
            val now = nowMillisProvider()
            var nowPinned = false
            var changed = false
            val updated = _items.value.map { item ->
                if (item.eventId == eventId && item.canPin) {
                    changed = true
                    nowPinned = !item.isPinned
                    item.copy(
                        isPinned = nowPinned,
                        pinnedAtMillis = if (nowPinned) now else 0L
                    )
                } else {
                    item
                }
            }
            if (!changed) return false
            val sorted = sortDisplayOrder(updated)
            _items.value = sorted
            persistSnapshot(sorted)
            return nowPinned
        }
    }

    fun updateStatus(
        eventId: String,
        transportLabel: String,
        statusLabel: String,
        isError: Boolean = false,
        isPendingBackfill: Boolean = false
    ) {
        synchronized(gate) {
            val updated = _items.value.map {
                when {
                    it.eventId == eventId -> it.copy(
                        transportLabel = transportLabel,
                        statusLabel = statusLabel,
                        isError = isError,
                        isPendingBackfill = isPendingBackfill
                    )
                    isPendingBackfill && it.isPendingBackfill -> it.copy(
                        statusLabel = supersededStatusFor(it.transportLabel),
                        isError = true,
                        isPendingBackfill = false
                    )
                    else -> it
                }
            }
            _items.value = updated
            persistSnapshot(updated)
        }
    }

    fun supersedePendingBackfill(exceptEventId: String? = null) {
        synchronized(gate) {
            val list = _items.value
            if (list.none { it.isPendingBackfill && it.eventId != exceptEventId }) return
            val updated = list.map {
                if (it.isPendingBackfill && it.eventId != exceptEventId) {
                    it.copy(
                        statusLabel = supersededStatusFor(it.transportLabel),
                        isError = true,
                        isPendingBackfill = false
                    )
                } else {
                    it
                }
            }
            _items.value = updated
            persistSnapshot(updated)
        }
    }

    fun resolvePendingBackfill(
        eventId: String,
        transportLabel: String?,
        statusLabel: String,
        isError: Boolean = false,
        keepPendingBackfill: Boolean = false
    ) {
        synchronized(gate) {
            val list = _items.value
            if (list.none { it.eventId == eventId && it.isPendingBackfill }) return
            val updated = list.map {
                if (it.eventId == eventId && it.isPendingBackfill) {
                    it.copy(
                        transportLabel = transportLabel ?: it.transportLabel,
                        statusLabel = statusLabel,
                        isError = isError,
                        isPendingBackfill = keepPendingBackfill
                    )
                } else {
                    it
                }
            }
            _items.value = updated
            persistSnapshot(updated)
        }
    }

    /**
     * Clears non-pinned records; pinned texts survive clearing.
     * Returns the count of retained pinned items.
     */
    fun clear(): Int {
        synchronized(gate) {
            val keptPinned = _items.value.filter { it.isPinned }
            _items.value = keptPinned
            persistSnapshot(keptPinned)
            val keptImages = keptPinned.mapNotNullTo(HashSet()) { it.imageFilePath }
            runCatching {
                imageDir.listFiles()?.forEach { file ->
                    if (file.absolutePath !in keptImages) file.delete()
                }
            }
            return keptPinned.size
        }
    }

    fun saveImageFile(eventId: String, mime: String, bytes: ByteArray): File {
        val ext = when (mime) {
            ProtocolConstants.MIME_IMAGE_JPEG -> ".jpg"
            ProtocolConstants.MIME_IMAGE_WEBP -> ".webp"
            else -> ".png"
        }
        val safe = eventId.filter { it.isLetterOrDigit() || it == '-' || it == '_' }
        val file = File(imageDir, "$safe$ext")
        file.writeBytes(bytes)
        pruneImages(_items.value, keepPath = file.absolutePath)
        return file
    }

    private fun sortDisplayOrder(list: List<SyncHistoryItem>): List<SyncHistoryItem> =
        list.sortedWith(
            compareByDescending<SyncHistoryItem> { it.isPinned }
                .thenByDescending { if (it.isPinned) it.pinnedAtMillis else 0L }
                .thenByDescending { it.timeMillis }
        )

    private fun filterRetained(list: List<SyncHistoryItem>): List<SyncHistoryItem> {
        val hours = retentionHours
        if (hours <= 0) return list
        val cutoffMs = nowMillisProvider() - hours.toLong() * 3_600_000L
        return list.filter { it.isPinned || it.timeMillis >= cutoffMs }
    }

    private fun loadPersistedItems(): List<SyncHistoryItem> {
        val file = historyFile ?: return emptyList()
        if (!file.exists()) return emptyList()
        return runCatching {
            val raw = file.readText()
            if (raw.isBlank()) return emptyList()
            ProtocolJson.json.decodeFromString<List<SyncHistoryItem>>(raw).map { item ->
                if (item.isPendingBackfill || item.statusLabel == "发送中..." || item.statusLabel == "发送中") {
                    item.copy(
                        statusLabel = "未同步",
                        isError = true,
                        isPendingBackfill = false
                    )
                } else {
                    item
                }
            }
        }.getOrDefault(emptyList())
    }

    private fun persistSnapshot(items: List<SyncHistoryItem>) {
        val file = historyFile ?: return
        runCatching {
            file.parentFile?.mkdirs()
            val tmp = File(file.parentFile, "${file.name}.tmp")
            tmp.writeText(ProtocolJson.json.encodeToString(items))
            if (!tmp.renameTo(file)) {
                tmp.copyTo(file, overwrite = true)
                tmp.delete()
            }
        }
    }

    private fun pruneImages(retainedItems: List<SyncHistoryItem>, keepPath: String? = null) {
        val hours = retentionHours
        if (hours <= 0) return
        val cutoffMs = nowMillisProvider() - hours.toLong() * 3_600_000L
        val activePaths = retainedItems.mapNotNullTo(HashSet()) { it.imageFilePath }
        if (!keepPath.isNullOrBlank()) activePaths.add(keepPath)

        runCatching {
            imageDir.listFiles()?.forEach { file ->
                if (file.absolutePath !in activePaths && file.lastModified() < cutoffMs) {
                    file.delete()
                }
            }
        }
    }
}
