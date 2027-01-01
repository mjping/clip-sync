package com.clipsync.app.protocol

object ProtocolConstants {
    const val PROTOCOL_VERSION = 1
    const val PLAINTEXT_FORMAT_VERSION: Byte = 1
    const val BINARY_FRAME_TYPE_CLIP_CHUNK: Byte = 0x01
    const val BINARY_FRAME_TYPE_FILE_CHUNK: Byte = 0x02

    const val FILE_STREAM_NONCE_DOMAIN_OFFER: Byte = 0x01
    const val FILE_STREAM_NONCE_DOMAIN_CHUNK: Byte = 0x02
    const val FILE_STREAM_NONCE_DOMAIN_DONE: Byte = 0x03

    const val DEFAULT_LAN_WS_PORT = 19527
    const val DEFAULT_LAN_UDP_PORT = 19528

    const val MAX_TEXT_BYTES = 2 * 1024 * 1024
    const val MAX_IMAGE_BYTES = 10 * 1024 * 1024
    const val MAX_FILE_BYTES = 50 * 1024 * 1024 // Legacy 0x01 compatibility ceiling
    const val MAX_ENCRYPTED_BLOB_BYTES = MAX_FILE_BYTES + 64 * 1024
    const val CHUNK_SIZE_BYTES = 256 * 1024
    const val FILE_STREAM_CHUNK_SIZE_BYTES = 256 * 1024
    const val FILE_STREAM_WINDOW_CHUNKS = 8
    const val FILE_STREAM_ACK_STRIDE = 4
    const val MAX_TOTAL_CHUNKS = 256
    const val MAX_WS_FRAME_BYTES = 512 * 1024
    const val MAX_DELETE_ITEMS_BATCH_SIZE = 500

    const val HEARTBEAT_INTERVAL_MS = 25_000L
    const val LAN_HEARTBEAT_INTERVAL_MS = 15_000L
    const val LAN_AUTH_RETRY_INTERVAL_MS = 30_000L
    const val PONG_TIMEOUT_MS = 10_000L
    const val READ_IDLE_TIMEOUT_MS = 60_000L
    const val CONNECT_TIMEOUT_MS = 8_000L
    const val LAN_ACK_FALLBACK_TEXT_TIMEOUT_MS = 2_000L
    const val LAN_ACK_FALLBACK_IMAGE_TIMEOUT_MS = 8_000L
    const val LAN_ACK_FALLBACK_FILE_TIMEOUT_MS = 20_000L
    const val FILE_OFFER_LAN_TIMEOUT_MS = 5_000L
    const val FILE_OFFER_RELAY_TIMEOUT_MS = 15_000L
    const val FILE_STREAM_ACK_TIMEOUT_MS = 30_000L
    const val FILE_STREAM_RECEIVE_IDLE_TIMEOUT_MS = 45_000L
    const val FILE_RESUME_PART_TTL_MS = 24L * 60L * 60L * 1000L     // 24h partial file retention
    const val FILE_RESUME_FINGERPRINT_SAMPLE_BYTES = 64 * 1024      // 64 KiB head/mid/tail sample
    const val FILE_AUTO_RESUME_MAX_RETRIES = 2                      // Auto-retry mid-transfer drops
    const val DISCOVERY_REPLAY_WINDOW_MS = 300_000L
    const val REASSEMBLY_TIMEOUT_MS = 60_000L

    // P2P WebRTC DataChannel (libdatachannel) constants
    const val CAPABILITY_P2P_V1 = "p2p_v1"
    const val P2P_DATA_CHANNEL_LABEL = "clipsync-file-v1"
    const val P2P_MIN_FILE_SIZE_BYTES = 1L * 1024L * 1024L // 1 MiB threshold for on-demand hole punch
    const val P2P_CONNECT_TIMEOUT_MS = 8_000L
    const val P2P_OFFER_TIMEOUT_MS = 5_000L
    const val P2P_IDLE_TIMEOUT_MS = 180_000L               // 3 min cached channel idle TTL
    const val P2P_KEEPALIVE_INTERVAL_MS = 15_000L          // 15s NAT keepalive while cached
    const val P2P_SUB_FRAME_PAYLOAD_BYTES = 32 * 1024      // 32 KiB per SCTP DataChannel message
    const val P2P_BUFFERED_AMOUNT_HIGH_WATER_BYTES = 1024 * 1024
    const val P2P_BUFFERED_AMOUNT_LOW_WATER_BYTES = 256 * 1024
    const val MAX_P2P_SIGNAL_BYTES = 32 * 1024
    const val DEFAULT_STUN_PORT = 3478

    val DEFAULT_STUN_SERVERS: List<String> = listOf(
        "stun:stun.chat.bilibili.com:3478",
        "stun:stun.cloudflare.com:3478",
        "stun:stun.nextcloud.com:443"
    )

    const val KIND_TEXT = "text"
    const val KIND_IMAGE = "image"
    const val KIND_FILE = "file"

    const val PLATFORM_WINDOWS = "windows"
    const val PLATFORM_ANDROID = "android"

    const val MIME_TEXT_PLAIN = "text/plain;charset=utf-8"
    const val MIME_RICH_TEXT_BUNDLE = "application/vnd.clipsync.richtext+json"
    const val MIME_IMAGE_PNG = "image/png"
    const val MIME_IMAGE_JPEG = "image/jpeg"
    const val MIME_IMAGE_WEBP = "image/webp"
    const val MIME_OCTET_STREAM = "application/octet-stream"

    fun isSupportedKind(kind: String?): Boolean =
        kind == KIND_TEXT || kind == KIND_IMAGE || kind == KIND_FILE
}
