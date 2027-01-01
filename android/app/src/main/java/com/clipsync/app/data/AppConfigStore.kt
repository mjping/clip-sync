package com.clipsync.app.data

import android.content.Context
import android.os.Build
import com.clipsync.app.clipboard.BackgroundSyncMode
import com.clipsync.app.crypto.SyncCrypto
import com.clipsync.app.protocol.PairingInfo
import com.clipsync.app.protocol.ProtocolConstants
import com.clipsync.app.protocol.ProtocolJson
import com.clipsync.app.protocol.RelayUrlNormalizer
import com.clipsync.app.protocol.RoomNameGenerator
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.serialization.Serializable
import kotlinx.serialization.encodeToString
import java.io.File
import java.security.SecureRandom

/**
 * 本地记住的常用房间，支持一键切换而不覆盖原房间密码。
 */
@Serializable
data class SavedRoom(
    val roomName: String,
    val syncKey: String,
    val visibleInLobby: Boolean = true,
    val lastUsedMillis: Long = 0L,
    val lastPublicRoomId: String? = null
) {
    val groupId: String
        get() = if (syncKey.isBlank()) "" else runCatching { SyncCrypto.deriveKeys(syncKey).groupId }.getOrDefault("")
}

data class AppConfig(
    val deviceId: String,
    val deviceName: String,
    val syncKey: String,
    val roomName: String = "",
    val roomVisibleInLobby: Boolean = true,
    val savedRooms: List<SavedRoom> = emptyList(),
    val relayEnabled: Boolean = false,
    val relayUrl: String,
    val relayToken: String,
    val p2pEnabled: Boolean = true,
    val customStunServers: String = "",
    val lanHint: String,
    val lanUdpPort: Int,
    val autoStartOnBoot: Boolean,
    val syncEnabled: Boolean,
    val historyRetentionHours: Int = DEFAULT_HISTORY_RETENTION_HOURS,
    val excludeFromRecents: Boolean = false,
    val autoCheckUpdatesOnStartup: Boolean = true,
    val backgroundSyncMode: BackgroundSyncMode = BackgroundSyncMode.defaultForSdk()
) {
    val effectiveRelayUrl: String get() = if (relayEnabled) RelayUrlNormalizer.normalizeOrEmpty(relayUrl) else ""
    val effectiveRelayToken: String get() = if (relayEnabled) relayToken.trim() else ""

    /** 只提交可编辑字段。关闭中转时保留已保存的服务器信息，不提交收起的草稿。 */
    fun withSettingsInputs(
        name: String,
        url: String,
        token: String,
        lan: String,
        p2p: Boolean = p2pEnabled,
        stunServers: String = customStunServers
    ): AppConfig = copy(
        deviceName = name.trim().ifBlank { deviceName },
        relayUrl = if (relayEnabled) url.trim() else relayUrl,
        relayToken = if (relayEnabled) token.trim() else relayToken,
        p2pEnabled = if (relayEnabled) p2p else p2pEnabled,
        customStunServers = if (relayEnabled) stunServers.trim() else customStunServers,
        lanHint = lan.trim()
    )

    fun withPairingKey(
        input: String,
        newRoomName: String? = null,
        visibleInLobby: Boolean? = null
    ): AppConfig {
        val key = input.trim()
        require(key.length >= 8) { "房间密码至少需要 8 位" }
        val resolvedName = when {
            !newRoomName.isNullOrBlank() -> RoomNameGenerator.normalize(newRoomName)
            roomName.isNotBlank() -> RoomNameGenerator.normalize(roomName)
            else -> RoomNameGenerator.generate()
        }
        val resolvedVisible = visibleInLobby ?: roomVisibleInLobby
        return copy(
            syncKey = key,
            roomName = resolvedName,
            roomVisibleInLobby = resolvedVisible
        ).withUpsertedCurrentRoom()
    }

    fun withRoomMeta(newRoomName: String, visibleInLobby: Boolean): AppConfig {
        val resolvedName = RoomNameGenerator.normalize(newRoomName, roomName)
        return copy(
            roomName = resolvedName,
            roomVisibleInLobby = visibleInLobby
        ).withUpsertedCurrentRoom()
    }

    fun withNewRandomRoom(): AppConfig {
        val withOldSaved = withUpsertedCurrentRoom()
        val newKey = SyncCrypto.generateSyncKey()
        val newName = RoomNameGenerator.generate()
        return withOldSaved.withPairingKey(newKey, newName, visibleInLobby = true)
    }

    fun withSwitchedSavedRoom(target: SavedRoom): AppConfig {
        val withOldSaved = withUpsertedCurrentRoom()
        return withOldSaved.withPairingKey(target.syncKey, target.roomName, target.visibleInLobby)
    }

    fun withoutSavedRoom(groupId: String): AppConfig {
        if (groupId.isBlank()) return this
        return copy(savedRooms = savedRooms.filterNot { it.groupId.equals(groupId, ignoreCase = true) })
    }

    fun withUpsertedCurrentRoom(publicRoomId: String? = null): AppConfig {
        if (syncKey.isBlank()) return this
        val gid = runCatching { SyncCrypto.deriveKeys(syncKey).groupId }.getOrNull() ?: return this
        val resolvedName = RoomNameGenerator.normalize(roomName)
        val cleaned = savedRooms.filterNot { it.syncKey.isBlank() }.toMutableList()
        val existingIdx = cleaned.indexOfFirst { it.groupId.equals(gid, ignoreCase = true) }
        val existingPublicId = if (existingIdx >= 0) cleaned[existingIdx].lastPublicRoomId else null
        val resolvedPublicId = publicRoomId?.trim()?.takeIf { it.isNotBlank() } ?: existingPublicId
        val entry = SavedRoom(
            roomName = resolvedName,
            syncKey = syncKey.trim(),
            visibleInLobby = roomVisibleInLobby,
            lastUsedMillis = System.currentTimeMillis(),
            lastPublicRoomId = resolvedPublicId
        )
        if (existingIdx >= 0) {
            cleaned[existingIdx] = entry
            for (i in cleaned.lastIndex downTo existingIdx + 1) {
                if (cleaned[i].groupId.equals(gid, ignoreCase = true)) {
                    cleaned.removeAt(i)
                }
            }
        } else {
            cleaned.add(entry)
            while (cleaned.size > MAX_SAVED_ROOMS) {
                var evictIdx = 0
                var oldestTs = Long.MAX_VALUE
                for (i in 0 until cleaned.lastIndex) {
                    if (cleaned[i].lastUsedMillis < oldestTs) {
                        oldestTs = cleaned[i].lastUsedMillis
                        evictIdx = i
                    }
                }
                cleaned.removeAt(evictIdx)
            }
        }
        return copy(
            roomName = resolvedName,
            savedRooms = cleaned
        )
    }

    fun withCurrentRoomPublicId(publicRoomId: String?): AppConfig {
        val trimmed = publicRoomId?.trim().orEmpty()
        if (trimmed.isBlank() || syncKey.isBlank()) return this
        val gid = runCatching { SyncCrypto.deriveKeys(syncKey).groupId }.getOrNull() ?: return this
        val existing = savedRooms.firstOrNull { it.groupId.equals(gid, ignoreCase = true) }
        if (existing != null && existing.lastPublicRoomId.equals(trimmed, ignoreCase = true)) {
            return this
        }
        return withUpsertedCurrentRoom(publicRoomId = trimmed)
    }

    fun withScannedPairing(info: PairingInfo): AppConfig {
        val relay = info.relayUrl.orEmpty()
        if (relay.isNotBlank()) RelayUrlNormalizer.normalize(relay).getOrThrow()
        val lan = info.lanEndpoint?.trim().orEmpty()
        if (lan.isNotBlank()) RelayUrlNormalizer.normalizeLanWsUrl(lan).getOrThrow()
        return withUpsertedCurrentRoom().withPairingKey(
            input = info.syncKey,
            newRoomName = info.roomName,
            visibleInLobby = info.roomVisible
        ).copy(
            relayEnabled = relay.isNotBlank(),
            relayUrl = relay,
            relayToken = info.relayToken.orEmpty(),
            lanHint = lan
        )
    }

    companion object {
        const val DEFAULT_HISTORY_RETENTION_HOURS = 168 // 7 days; 0 = forever
        const val MAX_SAVED_ROOMS = 12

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
        var roomName = prefs.getString("room_name", "")?.trim().orEmpty()
        if (roomName.isBlank()) {
            roomName = RoomNameGenerator.generate()
            prefs.edit().putString("room_name", roomName).apply()
        }
        val roomVisibleInLobby = prefs.getBoolean("room_visible_in_lobby", true)
        val savedRoomsRaw = prefs.getString("saved_rooms_json", null)
        val parsedSavedRooms: List<SavedRoom> = if (!savedRoomsRaw.isNullOrBlank()) {
            runCatching { ProtocolJson.decode<List<SavedRoom>>(savedRoomsRaw) }.getOrDefault(emptyList())
        } else {
            emptyList()
        }
        val relayUrl = prefs.getString("relay_url", "") ?: ""
        val relayEnabled = if (prefs.contains("relay_enabled")) {
            prefs.getBoolean("relay_enabled", false)
        } else {
            relayUrl.isNotBlank()
        }
        val relayToken = prefs.getString("relay_token", "") ?: ""
        val p2pEnabled = prefs.getBoolean("p2p_enabled", true)
        val customStunServers = prefs.getString("custom_stun_servers", "") ?: ""
        val lanHint = prefs.getString("lan_hint", "") ?: ""
        val lanUdpPort = prefs.getInt("lan_udp_port", ProtocolConstants.DEFAULT_LAN_UDP_PORT)
        val autoStart = prefs.getBoolean("auto_start", true)
        val syncEnabled = prefs.getBoolean("sync_enabled", true)
        val retentionHours = AppConfig.normalizeRetentionHours(
            prefs.getInt("history_retention_hours", AppConfig.DEFAULT_HISTORY_RETENTION_HOURS)
        )
        val excludeFromRecents = prefs.getBoolean("exclude_from_recents", false)
        val autoCheckUpdatesOnStartup = prefs.getBoolean("auto_check_updates_on_startup", true)
        val backgroundSyncMode = BackgroundSyncMode.fromStorageValue(
            prefs.getString("background_sync_mode", null)
        )

        val base = AppConfig(
            deviceId = deviceId,
            deviceName = deviceName,
            syncKey = syncKey,
            roomName = roomName,
            roomVisibleInLobby = roomVisibleInLobby,
            savedRooms = parsedSavedRooms,
            relayEnabled = relayEnabled,
            relayUrl = relayUrl,
            relayToken = relayToken,
            p2pEnabled = p2pEnabled,
            customStunServers = customStunServers,
            lanHint = lanHint,
            lanUdpPort = lanUdpPort,
            autoStartOnBoot = autoStart,
            syncEnabled = syncEnabled,
            historyRetentionHours = retentionHours,
            excludeFromRecents = excludeFromRecents,
            autoCheckUpdatesOnStartup = autoCheckUpdatesOnStartup,
            backgroundSyncMode = backgroundSyncMode
        )
        val migrated = if (base.syncKey.isNotBlank() &&
            base.savedRooms.none { it.syncKey.trim() == base.syncKey.trim() }
        ) {
            base.withUpsertedCurrentRoom().also {
                prefs.edit().putString("saved_rooms_json", ProtocolJson.encode(it.savedRooms)).apply()
            }
        } else {
            base
        }
        return migrated
    }

    fun save(updated: AppConfig) {
        val normalizedRetention = AppConfig.normalizeRetentionHours(updated.historyRetentionHours)
        val normalized = updated.copy(
            roomName = RoomNameGenerator.normalize(updated.roomName),
            historyRetentionHours = normalizedRetention
        )
        prefs.edit()
            .putString("device_id", normalized.deviceId)
            .putString("device_name", normalized.deviceName.trim())
            .putString("sync_key", normalized.syncKey.trim())
            .putString("room_name", normalized.roomName)
            .putBoolean("room_visible_in_lobby", normalized.roomVisibleInLobby)
            .putString("saved_rooms_json", ProtocolJson.encode(normalized.savedRooms))
            .putBoolean("relay_enabled", normalized.relayEnabled)
            .putString("relay_url", normalized.relayUrl.trim())
            .putString("relay_token", normalized.relayToken.trim())
            .putBoolean("p2p_enabled", normalized.p2pEnabled)
            .putString("custom_stun_servers", normalized.customStunServers.trim())
            .putString("lan_hint", normalized.lanHint.trim())
            .putInt("lan_udp_port", normalized.lanUdpPort)
            .putBoolean("auto_start", normalized.autoStartOnBoot)
            .putBoolean("sync_enabled", normalized.syncEnabled)
            .putInt("history_retention_hours", normalized.historyRetentionHours)
            .putBoolean("exclude_from_recents", normalized.excludeFromRecents)
            .putBoolean("auto_check_updates_on_startup", normalized.autoCheckUpdatesOnStartup)
            .apply()
        _config.value = normalized
    }

    fun hasExplicitBackgroundSyncMode(): Boolean = prefs.contains("background_sync_mode")

    fun saveBackgroundSyncMode(mode: BackgroundSyncMode) {
        prefs.edit().putString("background_sync_mode", mode.storageValue).apply()
        val cur = _config.value
        if (cur.backgroundSyncMode != mode) {
            _config.value = cur.copy(backgroundSyncMode = mode)
        }
    }

    fun isAutoStartConfirmed(): Boolean = prefs.getBoolean("auto_start_confirmed", false)

    fun setAutoStartConfirmed(confirmed: Boolean) {
        prefs.edit().putBoolean("auto_start_confirmed", confirmed).apply()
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

    fun saveLastFileTargetDeviceId(deviceId: String) {
        if (deviceId.isBlank()) return
        prefs.edit().putString("last_file_target_device_id", deviceId.trim()).apply()
    }

    fun getLastFileTargetDeviceId(): String? =
        prefs.getString("last_file_target_device_id", null)?.takeIf { it.isNotBlank() }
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
    val pinnedAtMillis: Long = 0L,
    val hasHtmlFlag: Boolean = false,
    val hasRtfFlag: Boolean = false,
    val contentSha: String? = null
) {
    val hasHtml: Boolean get() = hasHtmlFlag || !htmlContent.isNullOrBlank()
    val hasRtf: Boolean get() = hasRtfFlag || !rtfContent.isNullOrBlank()
    val canPin: Boolean get() = true
}

class HistoryStore internal constructor(
    private val imageDir: File,
    private val historyFile: File? = null,
    private val sqliteDb: HistoryDatabaseHelper? = null,
    initialRetentionHours: Int = AppConfig.DEFAULT_HISTORY_RETENTION_HOURS,
    private val nowMillisProvider: () -> Long = { System.currentTimeMillis() }
) {
    constructor(
        context: Context,
        initialRetentionHours: Int = AppConfig.DEFAULT_HISTORY_RETENTION_HOURS
    ) : this(
        imageDir = File(context.filesDir, "synced_images"),
        historyFile = File(context.filesDir, "clipboard_history.json"),
        sqliteDb = HistoryDatabaseHelper(context),
        initialRetentionHours = initialRetentionHours
    )

    companion object {
        internal const val ORPHAN_IMAGE_GRACE_MS = 5L * 60_000L
        internal fun supersededStatusFor(transportLabel: String): String = "未同步"
    }

    private val gate = Any()
    @Volatile
    private var retentionHours: Int = AppConfig.normalizeRetentionHours(initialRetentionHours)
    private val _items = MutableStateFlow<List<SyncHistoryItem>>(emptyList())
    val items: StateFlow<List<SyncHistoryItem>> = _items.asStateFlow()

    private val _dataVersion = MutableStateFlow(0L)
    val dataVersion: StateFlow<Long> = _dataVersion.asStateFlow()

    init {
        imageDir.mkdirs()
        if (sqliteDb != null) {
            if (historyFile != null) {
                sqliteDb.migrateFromLegacyJsonIfNeeded(historyFile, retentionHours, nowMillisProvider())
            }
            val pruneRes = sqliteDb.pruneExpired(retentionHours, nowMillisProvider())
            deleteImageFiles(pruneRes.orphanedImagePaths)
            pruneImagesForActivePaths(sqliteDb.getAllActiveImagePaths(), ignoreGrace = true)
            bumpVersion()
        } else {
            val loaded = loadPersistedItems()
            val pruned = sortDisplayOrder(filterRetained(loaded))
            _items.value = pruned
            if (pruned != loaded) {
                persistSnapshot(pruned)
            }
            pruneImages(pruned, ignoreGrace = true)
        }
    }

    private fun bumpVersion() {
        _dataVersion.value = _dataVersion.value + 1L
    }

    fun queryPage(query: String?, kindFilter: String = "all", limit: Int = 100, offset: Int = 0): HistoryPage {
        if (sqliteDb != null) {
            return sqliteDb.queryPage(query, kindFilter, limit, offset)
        }
        val all = _items.value
        val tokens = query.orEmpty().trim().split(" ").filter { it.isNotBlank() }
        val filtered = all.filter { item ->
            val kindOk = when (kindFilter) {
                "text" -> item.kind == ProtocolConstants.KIND_TEXT
                "image" -> item.kind == ProtocolConstants.KIND_IMAGE
                else -> true
            }
            if (!kindOk) return@filter false
            if (tokens.isEmpty()) return@filter true
            tokens.all { tok ->
                (item.fullText?.contains(tok, ignoreCase = true) == true) ||
                    item.previewText.contains(tok, ignoreCase = true)
            }
        }
        val slice = filtered.drop(offset).take(limit)
        return HistoryPage(slice, offset + slice.size < filtered.size, all.size)
    }

    fun getBody(eventId: String): HistoryBody? {
        if (sqliteDb != null) return sqliteDb.getBody(eventId)
        val item = _items.value.firstOrNull { it.eventId == eventId } ?: return null
        return HistoryBody(item.fullText ?: item.previewText, item.htmlContent, item.rtfContent)
    }

    fun setRetentionHours(hours: Int) {
        val normalized = AppConfig.normalizeRetentionHours(hours)
        synchronized(gate) {
            retentionHours = normalized
            if (sqliteDb != null) {
                val pruneRes = sqliteDb.pruneExpired(normalized, nowMillisProvider())
                deleteImageFiles(pruneRes.orphanedImagePaths)
                pruneImagesForActivePaths(sqliteDb.getAllActiveImagePaths())
                bumpVersion()
                return
            }
            val current = _items.value
            val pruned = filterRetained(current)
            if (pruned.size != current.size) {
                _items.value = pruned
                persistSnapshot(pruned)
                deleteOrphanedFromRemoved(current, pruned)
            }
            pruneImages(pruned)
        }
    }

    fun pruneExpired() {
        synchronized(gate) {
            if (sqliteDb != null) {
                val pruneRes = sqliteDb.pruneExpired(retentionHours, nowMillisProvider())
                deleteImageFiles(pruneRes.orphanedImagePaths)
                pruneImagesForActivePaths(sqliteDb.getAllActiveImagePaths())
                if (pruneRes.deletedCount > 0) bumpVersion()
                return
            }
            val current = _items.value
            val pruned = filterRetained(current)
            if (pruned.size != current.size) {
                _items.value = pruned
                persistSnapshot(pruned)
                deleteOrphanedFromRemoved(current, pruned)
            }
            pruneImages(pruned)
        }
    }

    fun add(item: SyncHistoryItem) {
        synchronized(gate) {
            if (sqliteDb != null) {
                val dedupOrphans = sqliteDb.insert(item)
                deleteImageFiles(dedupOrphans)
                val pruneRes = sqliteDb.pruneExpired(retentionHours, nowMillisProvider())
                deleteImageFiles(pruneRes.orphanedImagePaths)
                if (pruneRes.deletedCount > 0) {
                    pruneImagesForActivePaths(sqliteDb.getAllActiveImagePaths())
                }
                bumpVersion()
                return
            }
            val resolvedSha = item.contentSha?.trim()?.lowercase()?.takeIf { it.isNotBlank() }
                ?: if (item.kind.equals("text", ignoreCase = true)) {
                    (item.fullText ?: item.previewText).takeIf { it.isNotEmpty() }?.let { SyncCrypto.sha256Hex(it) }
                } else null
            val enriched = if (resolvedSha != null && item.contentSha != resolvedSha) item.copy(contentSha = resolvedSha) else item
            val current = _items.value.toMutableList()
            val candidateRemovedImages = LinkedHashSet<String>()
            if (!enriched.isPinned && resolvedSha != null) {
                val iter = current.iterator()
                while (iter.hasNext()) {
                    val existing = iter.next()
                    if (existing.isPinned || existing.eventId == enriched.eventId) continue
                    if (!existing.kind.equals(enriched.kind, ignoreCase = true)) continue
                    val existingSha = existing.contentSha?.trim()?.lowercase()?.takeIf { it.isNotBlank() }
                        ?: if (existing.kind.equals("text", ignoreCase = true)) {
                            (existing.fullText ?: existing.previewText).takeIf { it.isNotEmpty() }?.let { SyncCrypto.sha256Hex(it) }
                        } else null
                    if (existingSha != null && existingSha.equals(resolvedSha, ignoreCase = true)) {
                        existing.imageFilePath?.takeIf { it.isNotBlank() }?.let { candidateRemovedImages.add(it) }
                        iter.remove()
                    }
                }
            }
            current.add(0, enriched)
            val pruned = sortDisplayOrder(filterRetained(current))
            _items.value = pruned
            persistSnapshot(pruned)
            val activePaths = pruned.mapNotNullTo(HashSet()) { it.imageFilePath?.takeIf { p -> p.isNotBlank() } }
            for (before in current) {
                val p = before.imageFilePath
                if (!p.isNullOrBlank() && p !in activePaths) {
                    candidateRemovedImages.add(p)
                }
            }
            deleteImageFiles(candidateRemovedImages.filter { it !in activePaths })
            if (pruned.size != current.size) {
                pruneImages(pruned)
            }
        }
    }

    fun touchToTop(eventId: String): Boolean {
        synchronized(gate) {
            val now = nowMillisProvider()
            if (sqliteDb != null) {
                val updated = sqliteDb.touchToTop(eventId, now)
                if (updated) bumpVersion()
                return updated
            }
            var changed = false
            val updated = _items.value.map { item ->
                if (item.eventId == eventId && !item.isPinned) {
                    changed = true
                    item.copy(timeMillis = now)
                } else {
                    item
                }
            }
            if (!changed) return false
            val sorted = sortDisplayOrder(updated)
            _items.value = sorted
            persistSnapshot(sorted)
            return true
        }
    }

    fun togglePin(eventId: String): Boolean {
        synchronized(gate) {
            if (sqliteDb != null) {
                val nowPinned = sqliteDb.togglePin(eventId, nowMillisProvider())
                bumpVersion()
                return nowPinned
            }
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
            if (sqliteDb != null) {
                sqliteDb.updateStatus(eventId, transportLabel, statusLabel, isError, isPendingBackfill)
                bumpVersion()
                return
            }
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
            if (sqliteDb != null) {
                sqliteDb.supersedePendingBackfill(exceptEventId)
                bumpVersion()
                return
            }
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
            if (sqliteDb != null) {
                sqliteDb.resolvePendingBackfill(eventId, transportLabel, statusLabel, isError, keepPendingBackfill)
                bumpVersion()
                return
            }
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
     * 按 eventId 删除单条剪贴板历史，并清理无其他记录引用的本地缓存图片。
     */
    fun deleteByEventId(eventId: String): Boolean {
        if (eventId.isBlank()) return false
        synchronized(gate) {
            if (sqliteDb != null) {
                val res = sqliteDb.deleteByEventId(eventId)
                if (!res.deleted) return false
                if (!res.imageStillReferenced && !res.imageFilePath.isNullOrBlank()) {
                    runCatching { File(res.imageFilePath).delete() }
                }
                bumpVersion()
                return true
            }
            val current = _items.value
            val target = current.firstOrNull { it.eventId == eventId } ?: return false
            val remaining = current.filterNot { it.eventId == eventId }
            _items.value = remaining
            persistSnapshot(remaining)
            val targetImg = target.imageFilePath
            if (!targetImg.isNullOrBlank() && remaining.none { it.imageFilePath == targetImg }) {
                runCatching { File(targetImg).delete() }
            }
            return true
        }
    }

    /**
     * 查询当前剪贴板历史总条数。
     */
    fun getTotalCount(): Int {
        synchronized(gate) {
            if (sqliteDb != null) return sqliteDb.getTotalCount()
            return _items.value.size
        }
    }

    /**
     * 查询当前未置顶剪贴板历史条数。
     */
    fun getUnpinnedCount(): Int {
        synchronized(gate) {
            if (sqliteDb != null) return sqliteDb.getUnpinnedCount()
            return _items.value.count { !it.isPinned }
        }
    }

    /**
     * 按 eventId 集合批量删除命中的未置顶历史记录（严格保留本机置顶项），并清理不再被引用的本地缓存图片。
     */
    fun deleteUnpinnedByEventIds(eventIds: Collection<String>): List<String> {
        if (eventIds.isEmpty()) return emptyList()
        synchronized(gate) {
            if (sqliteDb != null) {
                val res = sqliteDb.deleteUnpinnedByEventIds(eventIds)
                if (res.deletedEventIds.isEmpty()) return emptyList()
                deleteImageFiles(res.orphanedImagePaths)
                bumpVersion()
                return res.deletedEventIds
            }
            val targetSet = eventIds.asSequence().map { it.trim() }.filter { it.isNotEmpty() }.toHashSet()
            if (targetSet.isEmpty()) return emptyList()
            val current = _items.value
            val removed = current.filter { !it.isPinned && it.eventId in targetSet }
            if (removed.isEmpty()) return emptyList()
            val remaining = current.filterNot { !it.isPinned && it.eventId in targetSet }
            _items.value = remaining
            persistSnapshot(remaining)
            val activeImages = remaining.mapNotNullTo(HashSet()) { it.imageFilePath }
            for (item in removed) {
                val img = item.imageFilePath
                if (!img.isNullOrBlank() && img !in activeImages) {
                    runCatching { File(img).delete() }
                }
            }
            return removed.map { it.eventId }
        }
    }

    /**
     * Clears non-pinned records; pinned texts survive clearing.
     * Returns the count of retained pinned items.
     */
    fun clear(): Int = clearWithDeletedIds().keptPinnedCount

    /**
     * 清空未置顶剪贴板历史，清理孤立缓存图片，并返回被清空的 eventId 列表与保留置顶条数。
     */
    fun clearWithDeletedIds(): HistoryClearResult {
        synchronized(gate) {
            if (sqliteDb != null) {
                val res = sqliteDb.clearUnpinnedWithIds()
                val keptImages = sqliteDb.getAllActiveImagePaths()
                runCatching {
                    imageDir.listFiles()?.forEach { file ->
                        if (file.absolutePath !in keptImages) file.delete()
                    }
                }
                bumpVersion()
                return res
            }
            val current = _items.value
            val removedIds = current.filterNot { it.isPinned }.map { it.eventId }
            val keptPinned = current.filter { it.isPinned }
            _items.value = keptPinned
            persistSnapshot(keptPinned)
            val keptImages = keptPinned.mapNotNullTo(HashSet()) { it.imageFilePath }
            runCatching {
                imageDir.listFiles()?.forEach { file ->
                    if (file.absolutePath !in keptImages) file.delete()
                }
            }
            return HistoryClearResult(removedIds, keptPinned.size)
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
        if (sqliteDb != null) {
            pruneImagesForActivePaths(sqliteDb.getAllActiveImagePaths(), keepPath = file.absolutePath)
        } else {
            pruneImages(_items.value, keepPath = file.absolutePath)
        }
        return file
    }

    private fun deleteImageFiles(paths: Collection<String>) {
        for (path in paths) {
            if (path.isBlank()) continue
            runCatching { File(path).delete() }
        }
    }

    private fun deleteOrphanedFromRemoved(before: List<SyncHistoryItem>, after: List<SyncHistoryItem>) {
        val activePaths = after.mapNotNullTo(HashSet()) { it.imageFilePath?.takeIf { p -> p.isNotBlank() } }
        val orphans = before.mapNotNull { it.imageFilePath?.takeIf { p -> p.isNotBlank() && p !in activePaths } }.distinct()
        deleteImageFiles(orphans)
    }

    private fun pruneImagesForActivePaths(
        activePaths: Set<String>,
        keepPath: String? = null,
        ignoreGrace: Boolean = false
    ) {
        val graceMs = if (ignoreGrace) {
            0L
        } else {
            val hours = retentionHours
            if (hours > 0) minOf(ORPHAN_IMAGE_GRACE_MS, hours.toLong() * 3_600_000L) else ORPHAN_IMAGE_GRACE_MS
        }
        val cutoffMs = nowMillisProvider() - graceMs
        runCatching {
            imageDir.listFiles()?.forEach { file ->
                val path = file.absolutePath
                if (path != keepPath && path !in activePaths && (ignoreGrace || file.lastModified() < cutoffMs)) {
                    file.delete()
                }
            }
        }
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

    private fun pruneImages(
        retainedItems: List<SyncHistoryItem>,
        keepPath: String? = null,
        ignoreGrace: Boolean = false
    ) {
        val activePaths = retainedItems.mapNotNullTo(HashSet()) { it.imageFilePath?.takeIf { p -> p.isNotBlank() } }
        pruneImagesForActivePaths(activePaths, keepPath = keepPath, ignoreGrace = ignoreGrace)
    }
}
