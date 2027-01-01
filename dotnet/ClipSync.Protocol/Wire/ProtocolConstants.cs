namespace ClipSync.Protocol.Wire;

public static class ProtocolConstants
{
    public const int ProtocolVersion = 1;
    public const byte PlaintextFormatVersion = 1;
    public const byte BinaryFrameTypeClipChunk = 0x01;
    public const byte BinaryFrameTypeFileChunk = 0x02;

    public const byte FileStreamNonceDomainOffer = 0x01;
    public const byte FileStreamNonceDomainChunk = 0x02;
    public const byte FileStreamNonceDomainDone = 0x03;

    public const int DefaultLanWsPort = 19527;
    public const int DefaultLanUdpPort = 19528;

    public const int MaxTextBytes = 2 * 1024 * 1024;          // 2 MiB
    public const int MaxImageBytes = 10 * 1024 * 1024;        // 10 MiB
    public const int MaxFileBytes = 50 * 1024 * 1024;         // Legacy 0x01 compatibility ceiling
    public const int MaxEncryptedBlobBytes = MaxFileBytes + 64 * 1024;
    public const int ChunkSizeBytes = 256 * 1024;             // 256 KiB
    public const int FileStreamChunkSizeBytes = 256 * 1024;   // 256 KiB plaintext per streaming chunk
    public const int FileStreamWindowChunks = 8;              // 2 MiB max in-flight window
    public const int FileStreamAckStride = 4;                 // ACK every 4 chunks (1 MiB) + final
    public const int MaxTotalChunks = 256;
    public const int MaxWsFrameBytes = 512 * 1024;            // 512 KiB
    public const int MaxDeleteItemsBatchSize = 500;           // Max eventIds per delete_items control frame

    public const int HeartbeatIntervalMs = 20_000;
    public const int PongTimeoutMs = 10_000;
    public const int ReadIdleTimeoutMs = 60_000;
    public const int ConnectTimeoutMs = 8_000;
    public const int LanAckFallbackTextTimeoutMs = 2_000;
    public const int LanAckFallbackImageTimeoutMs = 8_000;
    public const int LanAckFallbackFileTimeoutMs = 20_000;
    public const int FileOfferLanTimeoutMs = 5_000;
    public const int FileOfferRelayTimeoutMs = 15_000;
    public const int FileStreamAckTimeoutMs = 30_000;
    public const int FileStreamReceiveIdleTimeoutMs = 45_000;
    public const long FileResumePartTtlMs = 24L * 60L * 60L * 1000L; // 24h partial file retention
    public const int FileResumeFingerprintSampleBytes = 64 * 1024;   // 64 KiB head/mid/tail sample
    public const int FileAutoResumeMaxRetries = 2;                   // Auto-retry mid-transfer drops
    public const int DiscoveryReplayWindowMs = 300_000;       // 5 min clock skew tolerance
    public const int ReassemblyTimeoutMs = 60_000;

    // P2P WebRTC DataChannel (libdatachannel) constants
    public const string CapabilityP2pV1 = "p2p_v1";
    public const string P2pDataChannelLabel = "clipsync-file-v1";
    public const long P2pMinFileSizeBytes = 1L * 1024 * 1024; // 1 MiB threshold for on-demand hole punch
    public const int P2pConnectTimeoutMs = 8_000;
    public const int P2pOfferTimeoutMs = 5_000;
    public const int P2pIdleTimeoutMs = 180_000;              // 3 min cached channel idle TTL
    public const int P2pKeepaliveIntervalMs = 15_000;         // 15s NAT keepalive while cached
    public const int P2pSubFramePayloadBytes = 32 * 1024;     // 32 KiB per SCTP DataChannel message
    public const int P2pBufferedAmountHighWaterBytes = 1024 * 1024; // 1 MiB send backpressure high water
    public const int P2pBufferedAmountLowWaterBytes = 256 * 1024;   // 256 KiB send backpressure low water
    public const int MaxP2pSignalBytes = 32 * 1024;           // 32 KiB relay signaling frame cap
    public const int DefaultStunPort = 3478;

    public static readonly IReadOnlyList<string> DefaultStunServers =
    [
        "stun:stun.chat.bilibili.com:3478",
        "stun:stun.cloudflare.com:3478",
        "stun:stun.nextcloud.com:443"
    ];

    public const string KindText = "text";
    public const string KindImage = "image";
    public const string KindFile = "file";

    public const string PlatformWindows = "windows";
    public const string PlatformAndroid = "android";

    public const string MimeTextPlain = "text/plain;charset=utf-8";
    public const string MimeRichTextBundle = "application/vnd.clipsync.richtext+json";
    public const string MimeImagePng = "image/png";
    public const string MimeImageJpeg = "image/jpeg";
    public const string MimeImageWebp = "image/webp";
    public const string MimeOctetStream = "application/octet-stream";

    public static bool IsSupportedKind(string? kind) =>
        kind is KindText or KindImage or KindFile;
}
