package com.clipsync.app.protocol

import kotlinx.serialization.ExperimentalSerializationApi
import kotlinx.serialization.Serializable
import kotlinx.serialization.encodeToString
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.jsonPrimitive
import java.util.Base64

@OptIn(ExperimentalSerializationApi::class)
object ProtocolJson {
    val json = Json {
        ignoreUnknownKeys = true
        encodeDefaults = true
        explicitNulls = false
    }

    fun peekType(raw: String): String? {
        return try {
            val obj = json.parseToJsonElement(raw) as? JsonObject ?: return null
            obj["t"]?.jsonPrimitive?.content
        } catch (_: Exception) {
            null
        }
    }

    inline fun <reified T> encode(value: T): String = json.encodeToString(value)
    inline fun <reified T> decode(raw: String): T = json.decodeFromString(raw)
}

@Serializable
data class PeerInfo(
    val deviceId: String,
    val deviceName: String,
    val platform: String,
    val capabilities: List<String>? = null
) {
    fun supportsCapability(capability: String): Boolean =
        capabilities != null && capability in capabilities
}

@Serializable
data class LatestItemMeta(
    val eventId: String,
    val senderId: String,
    val ts: Long,
    val kind: String,
    val totalSize: Int,
    val nonce: String
)

@Serializable
data class ChallengeMessage(
    val t: String = "challenge",
    val v: Int = ProtocolConstants.PROTOCOL_VERSION,
    val nonce: String,
    val serverTime: Long,
    val serverDeviceId: String? = null,
    val requireRelayAuth: Boolean = false
)

@Serializable
data class AuthMessage(
    val t: String = "auth",
    val v: Int = ProtocolConstants.PROTOCOL_VERSION,
    val groupId: String,
    val deviceId: String,
    val deviceName: String,
    val platform: String,
    val latestEventId: String? = null,
    val latestTs: Long = 0,
    val sig: String,
    val relaySig: String? = null,
    val roomName: String? = null,
    val roomVisible: Boolean? = null,
    val expectedPublicRoomId: String? = null,
    val capabilities: List<String>? = null
)

@Serializable
data class AuthOkMessage(
    val t: String = "auth_ok",
    val v: Int = ProtocolConstants.PROTOCOL_VERSION,
    val sessionId: String,
    val serverDeviceId: String? = null,
    val serverSig: String? = null,
    val peers: List<PeerInfo> = emptyList(),
    val latestMeta: LatestItemMeta? = null,
    val publicRoomId: String? = null,
    val roomName: String? = null,
    val roomVisible: Boolean? = null,
    val stunPort: Int? = null
)

/**
 * 房间大厅中对外展示的公开房间摘要（不包含 groupId）。
 */
@Serializable
data class LobbyRoomInfo(
    val publicRoomId: String,
    val roomName: String,
    val peerCount: Int
)

/**
 * 请求中转站返回公开房间列表。
 */
@Serializable
data class ListRoomsMessage(
    val t: String = "list_rooms",
    val v: Int = ProtocolConstants.PROTOCOL_VERSION,
    val relaySig: String? = null
)

/**
 * 中转站返回的公开房间列表响应。
 */
@Serializable
data class RoomsListMessage(
    val t: String = "rooms_list",
    val rooms: List<LobbyRoomInfo> = emptyList()
)

/**
 * 在线更新当前房间的显示名称与大厅公开可见性。
 */
@Serializable
data class RoomMetaMessage(
    val t: String = "room_meta",
    val roomName: String,
    val roomVisible: Boolean
)

/**
 * 中转站对在线更新房间元信息的校验结果。
 */
@Serializable
data class RoomMetaResultMessage(
    val t: String = "room_meta_res",
    val ok: Boolean,
    val roomName: String,
    val roomVisible: Boolean,
    val code: String? = null,
    val message: String? = null
)

/**
 * 新建房间前检查中转站内该房间名是否可用。
 */
@Serializable
data class CheckRoomNameMessage(
    val t: String = "check_room_name",
    val roomName: String
)

/**
 * 中转站对房间名可用性的检查结果。
 */
@Serializable
data class CheckRoomNameResultMessage(
    val t: String = "check_room_name_res",
    val available: Boolean,
    val message: String? = null
)

@Serializable
data class AuthErrorMessage(
    val t: String = "auth_err",
    val v: Int = ProtocolConstants.PROTOCOL_VERSION,
    val code: String,
    val message: String
)

@Serializable
data class PeersMessage(
    val t: String = "peers",
    val peers: List<PeerInfo> = emptyList()
)

@Serializable
data class PingMessage(
    val t: String = "ping",
    val seq: Long,
    val ts: Long
)

@Serializable
data class PongMessage(
    val t: String = "pong",
    val seq: Long,
    val ts: Long
)

@Serializable
data class AckMessage(
    val t: String = "ack",
    val eventId: String,
    val receiverId: String,
    val ts: Long
)

@Serializable
data class PullLatestMessage(
    val t: String = "pull_latest",
    val eventId: String
)

/**
 * 同步删除指定 eventId 的单条剪贴板历史记录（同房间在线设备同步移除并清理中转最新缓存）。
 */
@Serializable
data class DeleteItemMessage(
    val t: String = "delete_item",
    val eventId: String,
    val senderId: String,
    val ts: Long
)

/**
 * 批量同步删除指定 eventId 列表的未置顶剪贴板历史记录（仅定向移除同房间在线设备共有的未置顶记录并清理匹配的中转最新缓存）。
 */
@Serializable
data class DeleteItemsMessage(
    val t: String = "delete_items",
    val eventIds: List<String>,
    val senderId: String,
    val ts: Long
)

@Serializable
data class PairRequestMessage(
    val t: String = "pair_req",
    val v: Int = ProtocolConstants.PROTOCOL_VERSION,
    val deviceId: String,
    val deviceName: String,
    val platform: String,
    val pubKey: String
)

@Serializable
data class PairVerifyMessage(
    val t: String = "pair_verify",
    val v: Int = ProtocolConstants.PROTOCOL_VERSION,
    val serverDeviceId: String,
    val serverDeviceName: String,
    val pubKey: String
)

@Serializable
data class PairOkMessage(
    val t: String = "pair_ok",
    val v: Int = ProtocolConstants.PROTOCOL_VERSION,
    val nonce: String,
    val encryptedPayload: String
)

@Serializable
data class PairErrorMessage(
    val t: String = "pair_err",
    val v: Int = ProtocolConstants.PROTOCOL_VERSION,
    val code: String,
    val message: String
)

@Serializable
data class PairSecretsPayload(
    val syncKey: String,
    val relayUrl: String = "",
    val relayToken: String = "",
    val roomName: String? = null,
    val roomVisible: Boolean? = null
)

@Serializable
data class FileStreamMeta(
    val transferId: String,
    val senderId: String,
    val senderName: String,
    val ts: Long,
    val fileName: String,
    val mime: String,
    val totalBytes: Long,
    val chunkSize: Int,
    val totalChunks: Long,
    val fileFingerprint: String? = null
)

@Serializable
data class FileStreamFinal(
    val transferId: String,
    val totalBytes: Long,
    val totalChunks: Long,
    val sha256: String
)

@Serializable
data class FileOfferMessage(
    val t: String = "file_offer",
    val transferId: String,
    val senderId: String,
    val ts: Long,
    val totalBytes: Long,
    val chunkSize: Int,
    val totalChunks: Long,
    val baseNonce: String,
    val encryptedMeta: String,
    val excludeDeviceIds: List<String>? = null,
    val targetDeviceIds: List<String>? = null
)

@Serializable
data class FileAckMessage(
    val t: String = "file_ack",
    val transferId: String,
    val senderId: String,
    val receiverId: String,
    val ackedChunk: Long,
    val accepted: Boolean = true,
    val completed: Boolean = false,
    val reason: String? = null,
    val resumeRequest: Boolean = false
)

@Serializable
data class FileDoneMessage(
    val t: String = "file_done",
    val transferId: String,
    val senderId: String,
    val totalBytes: Long,
    val totalChunks: Long,
    val encryptedFinal: String
)

@Serializable
data class FileCancelMessage(
    val t: String = "file_cancel",
    val transferId: String,
    val senderId: String,
    val actorId: String,
    val targetDeviceId: String? = null,
    val reason: String? = null,
    val pause: Boolean = false
)

/**
 * 端到端加密的 P2P 打洞信令外壳（由中转站仅在同房间内定向转发，不解密载荷）。
 */
@Serializable
data class P2pSignalMessage(
    val t: String = "p2p_signal",
    val sessionId: String,
    val senderId: String,
    val targetDeviceId: String,
    val seq: Long,
    val nonce: String,
    val encryptedPayload: String
)

/**
 * P2P 信令加密明文载荷（SDP Offer/Answer、Trickle ICE 候选、拒绝或关闭通知）。
 */
@Serializable
data class P2pSignalPayload(
    val kind: String,
    val sdp: String? = null,
    val candidate: String? = null,
    val mid: String? = null,
    val reason: String? = null
) {
    companion object {
        const val KIND_OFFER = "offer"
        const val KIND_ANSWER = "answer"
        const val KIND_CANDIDATE = "candidate"
        const val KIND_REJECT = "reject"
        const val KIND_CLOSE = "close"
    }
}

@Serializable
data class FileChunkHeader(
    val transferId: String,
    val senderId: String,
    val chunkIndex: Long,
    val isFinal: Boolean
)

@Serializable
data class ChunkHeader(
    val eventId: String,
    val senderId: String,
    val ts: Long,
    val kind: String,
    val totalSize: Int,
    val chunkIndex: Int,
    val totalChunks: Int,
    val nonce: String,
    val excludeDeviceIds: List<String>? = null,
    val isBackfill: Boolean = false
)

data class EncryptedBlobEnvelope(
    val eventId: String,
    val senderId: String,
    val ts: Long,
    val kind: String,
    val nonce: ByteArray,
    val ciphertextAndTag: ByteArray
) {
    fun toLatestMeta(): LatestItemMeta = LatestItemMeta(
        eventId = eventId,
        senderId = senderId,
        ts = ts,
        kind = kind,
        totalSize = ciphertextAndTag.size,
        nonce = Base64.getEncoder().encodeToString(nonce)
    )
}
