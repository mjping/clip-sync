package com.clipsync.app.data

import android.content.Context
import android.os.Build
import com.clipsync.app.crypto.SyncCrypto
import com.clipsync.app.protocol.ProtocolConstants
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import java.io.File
import java.security.SecureRandom

data class AppConfig(
    val deviceId: String,
    val deviceName: String,
    val syncKey: String,
    val relayUrl: String,
    val relayToken: String,
    val lanHint: String,
    val lanUdpPort: Int,
    val autoStartOnBoot: Boolean,
    val syncEnabled: Boolean
)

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
        val relayToken = prefs.getString("relay_token", "") ?: ""
        val lanHint = prefs.getString("lan_hint", "") ?: ""
        val lanUdpPort = prefs.getInt("lan_udp_port", ProtocolConstants.DEFAULT_LAN_UDP_PORT)
        val autoStart = prefs.getBoolean("auto_start", true)
        val syncEnabled = prefs.getBoolean("sync_enabled", true)

        return AppConfig(
            deviceId = deviceId,
            deviceName = deviceName,
            syncKey = syncKey,
            relayUrl = relayUrl,
            relayToken = relayToken,
            lanHint = lanHint,
            lanUdpPort = lanUdpPort,
            autoStartOnBoot = autoStart,
            syncEnabled = syncEnabled
        )
    }

    fun save(updated: AppConfig) {
        prefs.edit()
            .putString("device_id", updated.deviceId)
            .putString("device_name", updated.deviceName.trim())
            .putString("sync_key", updated.syncKey.trim())
            .putString("relay_url", updated.relayUrl.trim())
            .putString("relay_token", updated.relayToken.trim())
            .putString("lan_hint", updated.lanHint.trim())
            .putInt("lan_udp_port", updated.lanUdpPort)
            .putBoolean("auto_start", updated.autoStartOnBoot)
            .putBoolean("sync_enabled", updated.syncEnabled)
            .apply()
        _config.value = updated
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
    val isPendingBackfill: Boolean = false
)

class HistoryStore internal constructor(private val imageDir: File) {
    constructor(context: Context) : this(File(context.filesDir, "synced_images"))

    companion object {
        internal fun supersededStatusFor(transportLabel: String): String =
            if (transportLabel == "中转") "未送达(已覆盖)" else "未发送(已覆盖)"
    }

    init {
        imageDir.mkdirs()
    }

    private val maxItems = 50
    private val _items = MutableStateFlow<List<SyncHistoryItem>>(emptyList())
    val items: StateFlow<List<SyncHistoryItem>> = _items.asStateFlow()

    fun add(item: SyncHistoryItem) {
        val current = _items.value.toMutableList()
        current.add(0, item)
        if (current.size > maxItems) {
            current.subList(maxItems, current.size).clear()
        }
        _items.value = current
    }

    fun updateStatus(
        eventId: String,
        transportLabel: String,
        statusLabel: String,
        isError: Boolean = false,
        isPendingBackfill: Boolean = false
    ) {
        _items.value = _items.value.map {
            when {
                it.eventId == eventId -> it.copy(
                    transportLabel = transportLabel,
                    statusLabel = statusLabel,
                    isError = isError,
                    isPendingBackfill = isPendingBackfill
                )
                isPendingBackfill && it.isPendingBackfill -> it.copy(
                    statusLabel = supersededStatusFor(it.transportLabel),
                    isPendingBackfill = false
                )
                else -> it
            }
        }
    }

    fun supersedePendingBackfill(exceptEventId: String? = null) {
        val list = _items.value
        if (list.none { it.isPendingBackfill && it.eventId != exceptEventId }) return
        _items.value = list.map {
            if (it.isPendingBackfill && it.eventId != exceptEventId) {
                it.copy(
                    statusLabel = supersededStatusFor(it.transportLabel),
                    isPendingBackfill = false
                )
            } else {
                it
            }
        }
    }

    fun resolvePendingBackfill(
        eventId: String,
        transportLabel: String?,
        statusLabel: String,
        isError: Boolean = false,
        keepPendingBackfill: Boolean = false
    ) {
        val list = _items.value
        if (list.none { it.eventId == eventId && it.isPendingBackfill }) return
        _items.value = list.map {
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
    }

    fun clear() {
        _items.value = emptyList()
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
        pruneImages()
        return file
    }

    private fun pruneImages() {
        runCatching {
            imageDir.listFiles()
                ?.sortedByDescending { it.lastModified() }
                ?.drop(maxItems)
                ?.forEach { it.delete() }
        }
    }
}
