namespace ClipSync.Protocol.Wire;

public static class ProtocolConstants
{
    public const int ProtocolVersion = 1;
    public const byte PlaintextFormatVersion = 1;
    public const byte BinaryFrameTypeClipChunk = 0x01;

    public const int DefaultLanWsPort = 19527;
    public const int DefaultLanUdpPort = 19528;

    public const int MaxTextBytes = 2 * 1024 * 1024;          // 2 MiB
    public const int MaxImageBytes = 10 * 1024 * 1024;        // 10 MiB
    public const int MaxFileBytes = 50 * 1024 * 1024;         // 50 MiB
    public const int MaxEncryptedBlobBytes = MaxFileBytes + 64 * 1024;
    public const int ChunkSizeBytes = 256 * 1024;             // 256 KiB
    public const int MaxTotalChunks = 256;
    public const int MaxWsFrameBytes = 512 * 1024;            // 512 KiB

    public const int HeartbeatIntervalMs = 20_000;
    public const int PongTimeoutMs = 10_000;
    public const int ReadIdleTimeoutMs = 60_000;
    public const int ConnectTimeoutMs = 8_000;
    public const int LanAckFallbackTextTimeoutMs = 2_000;
    public const int LanAckFallbackImageTimeoutMs = 8_000;
    public const int LanAckFallbackFileTimeoutMs = 20_000;
    public const int DiscoveryReplayWindowMs = 300_000;       // 5 min clock skew tolerance
    public const int ReassemblyTimeoutMs = 60_000;

    public const string KindText = "text";
    public const string KindImage = "image";
    public const string KindFile = "file";

    public const string PlatformWindows = "windows";
    public const string PlatformAndroid = "android";

    public const string MimeTextPlain = "text/plain;charset=utf-8";
    public const string MimeImagePng = "image/png";
    public const string MimeImageJpeg = "image/jpeg";
    public const string MimeImageWebp = "image/webp";
    public const string MimeOctetStream = "application/octet-stream";

    public static bool IsSupportedKind(string? kind) =>
        kind is KindText or KindImage or KindFile;
}
