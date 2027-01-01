using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ClipSync.Protocol.Wire;

namespace ClipSync.Protocol.Crypto;

public sealed record DerivedKeys(string GroupId, byte[] AuthKey, byte[] EncKey);

public sealed record RichTextBundle(
    string Text,
    string? Html = null,
    string? Rtf = null);

public sealed record ClipboardPayload(
    string EventId,
    string SenderId,
    string SenderName,
    long Ts,
    string Kind,
    string Mime,
    string Sha256Hex,
    byte[] Data,
    string? FileName = null)
{
    public bool IsRichTextBundle =>
        string.Equals(Mime, ProtocolConstants.MimeRichTextBundle, StringComparison.OrdinalIgnoreCase);

    public RichTextBundle GetRichText()
    {
        if (IsRichTextBundle)
        {
            try
            {
                var bundle = JsonSerializer.Deserialize<RichTextBundle>(Data, ProtocolJson.Options);
                if (bundle is not null)
                {
                    return new RichTextBundle(
                        bundle.Text ?? string.Empty,
                        string.IsNullOrWhiteSpace(bundle.Html) ? null : bundle.Html,
                        string.IsNullOrWhiteSpace(bundle.Rtf) ? null : bundle.Rtf);
                }
            }
            catch
            {
                // Fallback to UTF-8 plain text if malformed.
            }
        }
        return new RichTextBundle(Encoding.UTF8.GetString(Data));
    }

    public string GetTextUtf8() => IsRichTextBundle ? GetRichText().Text : Encoding.UTF8.GetString(Data);

    public static (string Mime, byte[] Data, string? Html, string? Rtf) EncodeTextContent(
        string plainText,
        string? html = null,
        string? rtf = null)
    {
        var cleanHtml = string.IsNullOrWhiteSpace(html) ? null : html;
        var cleanRtf = string.IsNullOrWhiteSpace(rtf) ? null : rtf;

        if (cleanHtml is not null || cleanRtf is not null)
        {
            var fullBytes = JsonSerializer.SerializeToUtf8Bytes(new RichTextBundle(plainText, cleanHtml, cleanRtf), ProtocolJson.Options);
            if (fullBytes.Length <= ProtocolConstants.MaxTextBytes)
                return (ProtocolConstants.MimeRichTextBundle, fullBytes, cleanHtml, cleanRtf);

            // If full HTML+RTF exceeds limit, keep HTML-only before degrading to plain text
            if (cleanHtml is not null && cleanRtf is not null)
            {
                var htmlOnlyBytes = JsonSerializer.SerializeToUtf8Bytes(new RichTextBundle(plainText, cleanHtml, null), ProtocolJson.Options);
                if (htmlOnlyBytes.Length <= ProtocolConstants.MaxTextBytes)
                    return (ProtocolConstants.MimeRichTextBundle, htmlOnlyBytes, cleanHtml, null);
            }
        }

        var plainBytes = Encoding.UTF8.GetBytes(plainText);
        if (plainBytes.Length > ProtocolConstants.MaxTextBytes)
            throw new InvalidOperationException($"Text exceeds max size ({ProtocolConstants.MaxTextBytes} bytes).");

        return (ProtocolConstants.MimeTextPlain, plainBytes, null, null);
    }

    public static ClipboardPayload CreateText(
        string eventId,
        string senderId,
        string senderName,
        long ts,
        string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length > ProtocolConstants.MaxTextBytes)
            throw new InvalidOperationException($"Text exceeds max size ({ProtocolConstants.MaxTextBytes} bytes).");

        var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        return new ClipboardPayload(eventId, senderId, senderName, ts, ProtocolConstants.KindText, ProtocolConstants.MimeTextPlain, sha, bytes);
    }

    public static ClipboardPayload CreateRichText(
        string eventId,
        string senderId,
        string senderName,
        long ts,
        string plainText,
        string? html = null,
        string? rtf = null)
    {
        var (mime, bytes, _, _) = EncodeTextContent(plainText, html, rtf);
        var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        return new ClipboardPayload(eventId, senderId, senderName, ts, ProtocolConstants.KindText, mime, sha, bytes);
    }

    public static ClipboardPayload CreateImage(
        string eventId,
        string senderId,
        string senderName,
        long ts,
        string mime,
        byte[] imageBytes)
    {
        if (imageBytes.Length == 0 || imageBytes.Length > ProtocolConstants.MaxImageBytes)
            throw new InvalidOperationException($"Image size must be between 1 and {ProtocolConstants.MaxImageBytes} bytes.");

        var sha = Convert.ToHexString(SHA256.HashData(imageBytes)).ToLowerInvariant();
        return new ClipboardPayload(eventId, senderId, senderName, ts, ProtocolConstants.KindImage, mime, sha, imageBytes);
    }

    public static ClipboardPayload CreateFile(
        string eventId,
        string senderId,
        string senderName,
        long ts,
        string fileName,
        string mime,
        byte[] fileBytes)
    {
        if (fileBytes.Length == 0 || fileBytes.Length > ProtocolConstants.MaxFileBytes)
            throw new InvalidOperationException($"File size must be between 1 and {ProtocolConstants.MaxFileBytes} bytes.");

        var safeName = SanitizeFileName(fileName);
        var resolvedMime = string.IsNullOrWhiteSpace(mime) ? ProtocolConstants.MimeOctetStream : mime.Trim();
        var sha = Convert.ToHexString(SHA256.HashData(fileBytes)).ToLowerInvariant();
        return new ClipboardPayload(eventId, senderId, senderName, ts, ProtocolConstants.KindFile, resolvedMime, sha, fileBytes, safeName);
    }

    public static string SanitizeFileName(string? rawName)
    {
        var trimmed = (rawName ?? string.Empty).Replace('\\', '/').Trim();
        var idx = trimmed.LastIndexOf('/');
        var baseName = idx >= 0 ? trimmed[(idx + 1)..] : trimmed;
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(baseName.Length);
        foreach (var ch in baseName)
        {
            if (ch < 32 || Array.IndexOf(invalid, ch) >= 0) continue;
            sb.Append(ch);
        }
        var cleaned = sb.ToString().Trim().Trim('.');
        if (string.IsNullOrWhiteSpace(cleaned))
            return "file.bin";
        return cleaned.Length > 180 ? cleaned[..180] : cleaned;
    }
}

public static class SyncCrypto
{
    private static readonly byte[] Salt = Encoding.UTF8.GetBytes("clipsync-v1-salt");
    private static readonly byte[] InfoGroup = Encoding.UTF8.GetBytes("clipsync-v1-group");
    private static readonly byte[] InfoAuth = Encoding.UTF8.GetBytes("clipsync-v1-auth");
    private static readonly byte[] InfoEnc = Encoding.UTF8.GetBytes("clipsync-v1-enc");
    private static readonly byte[] InfoPairEnc = Encoding.UTF8.GetBytes("clipsync-v1-pair-enc");
    private static readonly byte[] PairSasPrefix = Encoding.UTF8.GetBytes("clipsync-pair-sas-v1|");

    public static string GenerateSyncKey()
    {
        var raw = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(raw).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }

    public static DerivedKeys DeriveKeys(string syncKey)
    {
        if (string.IsNullOrWhiteSpace(syncKey))
            throw new ArgumentException("SyncKey cannot be empty.", nameof(syncKey));

        var ikm = Encoding.UTF8.GetBytes(syncKey.Trim());
        var groupBytes = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 16, Salt, InfoGroup);
        var authKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 32, Salt, InfoAuth);
        var encKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 32, Salt, InfoEnc);

        return new DerivedKeys(
            Convert.ToHexString(groupBytes).ToLowerInvariant(),
            authKey,
            encKey);
    }

    public static string ComputeClientAuthSignature(byte[] authKey, string nonce, string groupId, string deviceId, string platform)
    {
        var input = $"{nonce}|{groupId}|{deviceId}|{platform}";
        return ComputeHmacHex(authKey, input);
    }

    public static string ComputeServerAuthSignature(byte[] authKey, string nonce, string groupId, string serverDeviceId)
    {
        var input = $"srv|{nonce}|{groupId}|{serverDeviceId}";
        return ComputeHmacHex(authKey, input);
    }

    public static string ComputeRelayAuthSignature(string relayToken, string nonce, string groupId, string deviceId, string platform)
    {
        var key = Encoding.UTF8.GetBytes(relayToken.Trim());
        var input = $"relay|{nonce}|{groupId}|{deviceId}|{platform}";
        return ComputeHmacHex(key, input);
    }

    public static string ComputeDiscoverySignature(byte[] authKey, string type, string groupId, string deviceId, int wsPort, long ts)
    {
        var input = $"lan|{type}|{groupId}|{deviceId}|{wsPort}|{ts}";
        return ComputeHmacHex(authKey, input);
    }

    public static bool VerifyHexSignature(string expectedHex, string? actualHex)
    {
        if (string.IsNullOrEmpty(actualHex) || expectedHex.Length != actualHex.Length)
            return false;

        try
        {
            var expectedBytes = Convert.FromHexString(expectedHex);
            var actualBytes = Convert.FromHexString(actualHex);
            return CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public static byte[] BuildPayloadAad(string groupId, string eventId, string senderId, string kind) =>
        Encoding.UTF8.GetBytes($"v1|{groupId}|{eventId}|{senderId}|{kind}");

    public static byte[] BuildFileOfferAad(string groupId, string transferId, string senderId) =>
        Encoding.UTF8.GetBytes($"v1|file-offer|{groupId}|{transferId}|{senderId}");

    public static byte[] BuildFileChunkAad(string groupId, string transferId, string senderId, long chunkIndex, bool isFinal) =>
        Encoding.UTF8.GetBytes($"v1|file-chunk|{groupId}|{transferId}|{senderId}|{chunkIndex}|{(isFinal ? 1 : 0)}");

    public static byte[] BuildFileDoneAad(string groupId, string transferId, string senderId, long totalBytes, long totalChunks) =>
        Encoding.UTF8.GetBytes($"v1|file-done|{groupId}|{transferId}|{senderId}|{totalBytes}|{totalChunks}");

    public static byte[] BuildP2pSignalAad(string groupId, string sessionId, string senderId, string targetDeviceId, long seq) =>
        Encoding.UTF8.GetBytes($"v1|p2p-signal|{groupId}|{sessionId}|{senderId}|{targetDeviceId}|{seq}");

    public static byte[] GenerateStreamBaseNonce() => RandomNumberGenerator.GetBytes(12);

    public static byte[] DeriveStreamNonce(ReadOnlySpan<byte> baseNonce, byte domain, long sequence)
    {
        if (baseNonce.Length != 12)
            throw new ArgumentException("Base nonce must be 12 bytes.", nameof(baseNonce));
        if (sequence < 0)
            throw new ArgumentOutOfRangeException(nameof(sequence));

        var nonce = baseNonce.ToArray();
        nonce[3] ^= domain;
        var u = (ulong)sequence;
        nonce[4] ^= (byte)(u >> 56);
        nonce[5] ^= (byte)(u >> 48);
        nonce[6] ^= (byte)(u >> 40);
        nonce[7] ^= (byte)(u >> 32);
        nonce[8] ^= (byte)(u >> 24);
        nonce[9] ^= (byte)(u >> 16);
        nonce[10] ^= (byte)(u >> 8);
        nonce[11] ^= (byte)u;
        return nonce;
    }

    public static byte[] EncryptFileMeta(DerivedKeys keys, ReadOnlySpan<byte> baseNonce, FileStreamMeta meta)
    {
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(meta, ProtocolJson.Options);
        var nonce = DeriveStreamNonce(baseNonce, ProtocolConstants.FileStreamNonceDomainOffer, 0);
        var aad = BuildFileOfferAad(keys.GroupId, meta.TransferId, meta.SenderId);
        return EncryptAead(keys.EncKey, nonce, plaintext, aad);
    }

    public static FileStreamMeta DecryptFileMeta(DerivedKeys keys, FileOfferMessage offer)
    {
        var baseNonce = DecodeStreamBaseNonce(offer.BaseNonce);
        var ciphertextAndTag = Convert.FromBase64String(offer.EncryptedMeta);
        var nonce = DeriveStreamNonce(baseNonce, ProtocolConstants.FileStreamNonceDomainOffer, 0);
        var aad = BuildFileOfferAad(keys.GroupId, offer.TransferId, offer.SenderId);
        var plaintext = DecryptAead(keys.EncKey, nonce, ciphertextAndTag, aad);

        var meta = JsonSerializer.Deserialize<FileStreamMeta>(plaintext, ProtocolJson.Options)
                   ?? throw new CryptographicException("Null file stream metadata.");

        if (!string.Equals(meta.TransferId, offer.TransferId, StringComparison.Ordinal) ||
            !string.Equals(meta.SenderId, offer.SenderId, StringComparison.Ordinal) ||
            meta.TotalBytes != offer.TotalBytes ||
            meta.ChunkSize != offer.ChunkSize ||
            meta.TotalChunks != offer.TotalChunks)
        {
            throw new CryptographicException("File offer envelope does not match authenticated metadata.");
        }

        return meta with
        {
            FileName = ClipboardPayload.SanitizeFileName(meta.FileName),
            Mime = string.IsNullOrWhiteSpace(meta.Mime) ? ProtocolConstants.MimeOctetStream : meta.Mime.Trim()
        };
    }

    public static byte[] EncryptFileChunk(
        DerivedKeys keys,
        ReadOnlySpan<byte> baseNonce,
        string transferId,
        string senderId,
        long chunkIndex,
        bool isFinal,
        ReadOnlySpan<byte> plaintextChunk)
    {
        if (plaintextChunk.Length == 0 || plaintextChunk.Length > ProtocolConstants.FileStreamChunkSizeBytes)
            throw new ArgumentOutOfRangeException(nameof(plaintextChunk));

        var nonce = DeriveStreamNonce(baseNonce, ProtocolConstants.FileStreamNonceDomainChunk, chunkIndex);
        var aad = BuildFileChunkAad(keys.GroupId, transferId, senderId, chunkIndex, isFinal);
        return EncryptAead(keys.EncKey, nonce, plaintextChunk, aad);
    }

    public static byte[] DecryptFileChunk(
        DerivedKeys keys,
        ReadOnlySpan<byte> baseNonce,
        string transferId,
        string senderId,
        long chunkIndex,
        bool isFinal,
        ReadOnlySpan<byte> ciphertextAndTag)
    {
        if (ciphertextAndTag.Length < 17)
            throw new CryptographicException("Encrypted file chunk too short.");

        var nonce = DeriveStreamNonce(baseNonce, ProtocolConstants.FileStreamNonceDomainChunk, chunkIndex);
        var aad = BuildFileChunkAad(keys.GroupId, transferId, senderId, chunkIndex, isFinal);
        return DecryptAead(keys.EncKey, nonce, ciphertextAndTag, aad);
    }

    public static byte[] EncryptFileFinal(
        DerivedKeys keys,
        ReadOnlySpan<byte> baseNonce,
        string senderId,
        FileStreamFinal finalMeta)
    {
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(finalMeta, ProtocolJson.Options);
        var nonce = DeriveStreamNonce(baseNonce, ProtocolConstants.FileStreamNonceDomainDone, finalMeta.TotalChunks);
        var aad = BuildFileDoneAad(keys.GroupId, finalMeta.TransferId, senderId, finalMeta.TotalBytes, finalMeta.TotalChunks);
        return EncryptAead(keys.EncKey, nonce, plaintext, aad);
    }

    public static FileStreamFinal DecryptFileFinal(
        DerivedKeys keys,
        ReadOnlySpan<byte> baseNonce,
        FileDoneMessage done)
    {
        var ciphertextAndTag = Convert.FromBase64String(done.EncryptedFinal);
        var nonce = DeriveStreamNonce(baseNonce, ProtocolConstants.FileStreamNonceDomainDone, done.TotalChunks);
        var aad = BuildFileDoneAad(keys.GroupId, done.TransferId, done.SenderId, done.TotalBytes, done.TotalChunks);
        var plaintext = DecryptAead(keys.EncKey, nonce, ciphertextAndTag, aad);

        var finalMeta = JsonSerializer.Deserialize<FileStreamFinal>(plaintext, ProtocolJson.Options)
                        ?? throw new CryptographicException("Null file final metadata.");

        if (!string.Equals(finalMeta.TransferId, done.TransferId, StringComparison.Ordinal) ||
            finalMeta.TotalBytes != done.TotalBytes ||
            finalMeta.TotalChunks != done.TotalChunks)
        {
            throw new CryptographicException("File done envelope does not match authenticated digest.");
        }

        return finalMeta;
    }

    public static byte[] DecodeStreamBaseNonce(string baseNonceB64)
    {
        var nonce = Convert.FromBase64String(baseNonceB64);
        if (nonce.Length != 12)
            throw new CryptographicException($"Invalid stream base nonce length: {nonce.Length}");
        return nonce;
    }

    /// <summary>
    /// 使用房间派生密钥加密 P2P 信令明文并封装为可经中转站定向转发的 P2pSignalMessage。
    /// </summary>
    public static P2pSignalMessage EncryptP2pSignal(
        DerivedKeys keys,
        string sessionId,
        string senderId,
        string targetDeviceId,
        long seq,
        P2pSignalPayload payload,
        byte[]? deterministicNonce = null)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(senderId) || string.IsNullOrWhiteSpace(targetDeviceId))
            throw new ArgumentException("P2P signal sessionId/senderId/targetDeviceId must be non-empty.");
        if (seq < 0)
            throw new ArgumentOutOfRangeException(nameof(seq));

        var nonce = deterministicNonce is not null
            ? (deterministicNonce.Length == 12 ? deterministicNonce.ToArray() : throw new ArgumentException("Nonce must be 12 bytes.", nameof(deterministicNonce)))
            : RandomNumberGenerator.GetBytes(12);

        var plaintext = JsonSerializer.SerializeToUtf8Bytes(payload, ProtocolJson.Options);
        var aad = BuildP2pSignalAad(keys.GroupId, sessionId, senderId, targetDeviceId, seq);
        var cipher = EncryptAead(keys.EncKey, nonce, plaintext, aad);
        return P2pSignalMessage.Create(
            sessionId,
            senderId,
            targetDeviceId,
            seq,
            Convert.ToBase64String(nonce),
            Convert.ToBase64String(cipher));
    }

    /// <summary>
    /// 校验 AAD 并解密收到的 P2P 加密信令载荷。
    /// </summary>
    public static P2pSignalPayload DecryptP2pSignal(DerivedKeys keys, P2pSignalMessage message)
    {
        if (string.IsNullOrWhiteSpace(message.SessionId) ||
            string.IsNullOrWhiteSpace(message.SenderId) ||
            string.IsNullOrWhiteSpace(message.TargetDeviceId) ||
            message.Seq < 0 ||
            string.IsNullOrWhiteSpace(message.Nonce) ||
            string.IsNullOrWhiteSpace(message.EncryptedPayload))
        {
            throw new CryptographicException("Incomplete P2P signal envelope.");
        }

        var nonce = Convert.FromBase64String(message.Nonce);
        if (nonce.Length != 12)
            throw new CryptographicException($"Invalid P2P signal nonce length: {nonce.Length}");

        var ciphertextAndTag = Convert.FromBase64String(message.EncryptedPayload);
        var aad = BuildP2pSignalAad(keys.GroupId, message.SessionId, message.SenderId, message.TargetDeviceId, message.Seq);
        var plaintext = DecryptAead(keys.EncKey, nonce, ciphertextAndTag, aad);
        var payload = JsonSerializer.Deserialize<P2pSignalPayload>(plaintext, ProtocolJson.Options)
                      ?? throw new CryptographicException("Null P2P signal payload.");
        if (string.IsNullOrWhiteSpace(payload.Kind))
            throw new CryptographicException("Missing P2P signal payload kind.");
        return payload;
    }

    private static byte[] EncryptAead(byte[] key, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> aad)
    {
        var ciphertextAndTag = new byte[plaintext.Length + 16];
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(nonce, plaintext, ciphertextAndTag.AsSpan(0, plaintext.Length), ciphertextAndTag.AsSpan(plaintext.Length, 16), aad);
        return ciphertextAndTag;
    }

    private static byte[] DecryptAead(byte[] key, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> ciphertextAndTag, ReadOnlySpan<byte> aad)
    {
        if (ciphertextAndTag.Length < 16)
            throw new CryptographicException("Ciphertext too short.");

        var plaintextLen = ciphertextAndTag.Length - 16;
        var plaintext = new byte[plaintextLen];
        using var aes = new AesGcm(key, 16);
        aes.Decrypt(nonce, ciphertextAndTag[..plaintextLen], ciphertextAndTag[plaintextLen..], plaintext, aad);
        return plaintext;
    }

    public static EncryptedBlobEnvelope EncryptPayload(
        DerivedKeys keys,
        ClipboardPayload payload,
        byte[]? deterministicNonce = null)
    {
        var meta = new PayloadMeta(
            payload.EventId,
            payload.SenderId,
            payload.SenderName,
            payload.Ts,
            payload.Kind,
            payload.Mime,
            payload.Sha256Hex,
            payload.FileName);

        var metaBytes = JsonSerializer.SerializeToUtf8Bytes(meta, ProtocolJson.Options);
        if (metaBytes.Length > ushort.MaxValue)
            throw new InvalidOperationException("Metadata JSON exceeds maximum length.");

        var plaintext = new byte[1 + 2 + metaBytes.Length + payload.Data.Length];
        plaintext[0] = ProtocolConstants.PlaintextFormatVersion;
        BinaryPrimitives.WriteUInt16BigEndian(plaintext.AsSpan(1, 2), (ushort)metaBytes.Length);
        metaBytes.CopyTo(plaintext, 3);
        payload.Data.CopyTo(plaintext, 3 + metaBytes.Length);

        var nonce = deterministicNonce is not null
            ? (deterministicNonce.Length == 12 ? deterministicNonce.ToArray() : throw new ArgumentException("Nonce must be 12 bytes.", nameof(deterministicNonce)))
            : RandomNumberGenerator.GetBytes(12);

        var aad = BuildPayloadAad(keys.GroupId, payload.EventId, payload.SenderId, payload.Kind);
        var ciphertextAndTag = new byte[plaintext.Length + 16];
        var ciphertextSpan = ciphertextAndTag.AsSpan(0, plaintext.Length);
        var tagSpan = ciphertextAndTag.AsSpan(plaintext.Length, 16);

        using var aes = new AesGcm(keys.EncKey, 16);
        aes.Encrypt(nonce, plaintext, ciphertextSpan, tagSpan, aad);

        return new EncryptedBlobEnvelope(
            payload.EventId,
            payload.SenderId,
            payload.Ts,
            payload.Kind,
            nonce,
            ciphertextAndTag);
    }

    public static ClipboardPayload DecryptEnvelope(DerivedKeys keys, EncryptedBlobEnvelope envelope)
    {
        if (envelope.Nonce.Length != 12)
            throw new CryptographicException("Invalid nonce length.");
        if (envelope.CiphertextAndTag.Length < 16 + 3)
            throw new CryptographicException("Ciphertext too short.");

        var plaintextLen = envelope.CiphertextAndTag.Length - 16;
        var plaintext = new byte[plaintextLen];
        var ciphertextSpan = envelope.CiphertextAndTag.AsSpan(0, plaintextLen);
        var tagSpan = envelope.CiphertextAndTag.AsSpan(plaintextLen, 16);
        var aad = BuildPayloadAad(keys.GroupId, envelope.EventId, envelope.SenderId, envelope.Kind);

        using var aes = new AesGcm(keys.EncKey, 16);
        aes.Decrypt(envelope.Nonce, ciphertextSpan, tagSpan, plaintext, aad);

        if (plaintext[0] != ProtocolConstants.PlaintextFormatVersion)
            throw new CryptographicException($"Unsupported payload format version: {plaintext[0]}");

        var metaLen = BinaryPrimitives.ReadUInt16BigEndian(plaintext.AsSpan(1, 2));
        if (3 + metaLen > plaintext.Length)
            throw new CryptographicException("Corrupted payload metadata length.");

        var meta = JsonSerializer.Deserialize<PayloadMeta>(plaintext.AsSpan(3, metaLen), ProtocolJson.Options)
                   ?? throw new CryptographicException("Null payload metadata.");

        if (!string.Equals(meta.EventId, envelope.EventId, StringComparison.Ordinal) ||
            !string.Equals(meta.SenderId, envelope.SenderId, StringComparison.Ordinal) ||
            !string.Equals(meta.Kind, envelope.Kind, StringComparison.Ordinal))
        {
            throw new CryptographicException("Envelope header does not match authenticated metadata.");
        }

        var dataLen = plaintext.Length - 3 - metaLen;
        var data = new byte[dataLen];
        Buffer.BlockCopy(plaintext, 3 + metaLen, data, 0, dataLen);

        var actualSha = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
        if (!string.Equals(actualSha, meta.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new CryptographicException("Payload SHA-256 verification failed.");

        return new ClipboardPayload(
            meta.EventId,
            meta.SenderId,
            meta.SenderName,
            meta.Ts,
            meta.Kind,
            meta.Mime,
            actualSha,
            data,
            meta.FileName is null ? null : ClipboardPayload.SanitizeFileName(meta.FileName));
    }

    public static string Sha256Hex(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    public static string Sha256Hex(string utf8Text) =>
        Sha256Hex(Encoding.UTF8.GetBytes(utf8Text));

    public static ECDiffieHellman CreatePairingKeyPair() =>
        ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);

    public static byte[] ExportPairingPublicKey(ECDiffieHellman ecdh) =>
        ecdh.PublicKey.ExportSubjectPublicKeyInfo();

    public static byte[] DerivePairingSharedSecret(ECDiffieHellman myKeyPair, byte[] peerPublicKeySpki)
    {
        using var peer = ECDiffieHellman.Create();
        peer.ImportSubjectPublicKeyInfo(peerPublicKeySpki, out _);
        return myKeyPair.DeriveRawSecretAgreement(peer.PublicKey);
    }

    public static string ComputePairingSasCode(
        byte[] sharedSecret,
        string challengeNonce,
        byte[] clientPubSpki,
        byte[] serverPubSpki)
    {
        var transcript = BuildPairTranscript(challengeNonce, clientPubSpki, serverPubSpki);
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hasher.AppendData(PairSasPrefix);
        hasher.AppendData(sharedSecret);
        hasher.AppendData(transcript);
        var hash = hasher.GetHashAndReset();
        var num = ((hash[0] & 0x7F) << 24) | (hash[1] << 16) | (hash[2] << 8) | hash[3];
        return (num % 1_000_000).ToString("D6");
    }

    public static (byte[] Nonce, byte[] CiphertextAndTag) EncryptPairSecrets(
        byte[] sharedSecret,
        string challengeNonce,
        byte[] clientPubSpki,
        byte[] serverPubSpki,
        string clientDeviceId,
        string serverDeviceId,
        PairSecretsPayload secrets,
        byte[]? deterministicNonce = null)
    {
        var key = DerivePairEncryptionKey(sharedSecret, challengeNonce, clientPubSpki, serverPubSpki);
        var nonce = deterministicNonce is not null
            ? (deterministicNonce.Length == 12 ? deterministicNonce.ToArray() : throw new ArgumentException("Nonce must be 12 bytes.", nameof(deterministicNonce)))
            : RandomNumberGenerator.GetBytes(12);
        var aad = Encoding.UTF8.GetBytes($"v1|pair|{challengeNonce}|{clientDeviceId}|{serverDeviceId}");
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(secrets, ProtocolJson.Options);
        var cipher = EncryptAead(key, nonce, plaintext, aad);
        return (nonce, cipher);
    }

    public static PairSecretsPayload DecryptPairSecrets(
        byte[] sharedSecret,
        string challengeNonce,
        byte[] clientPubSpki,
        byte[] serverPubSpki,
        string clientDeviceId,
        string serverDeviceId,
        byte[] nonce,
        byte[] ciphertextAndTag)
    {
        if (nonce.Length != 12)
            throw new CryptographicException("Invalid pairing nonce length.");
        var key = DerivePairEncryptionKey(sharedSecret, challengeNonce, clientPubSpki, serverPubSpki);
        var aad = Encoding.UTF8.GetBytes($"v1|pair|{challengeNonce}|{clientDeviceId}|{serverDeviceId}");
        var plaintext = DecryptAead(key, nonce, ciphertextAndTag, aad);
        return JsonSerializer.Deserialize<PairSecretsPayload>(plaintext, ProtocolJson.Options)
               ?? throw new CryptographicException("Null pairing secrets payload.");
    }

    private static byte[] DerivePairEncryptionKey(
        byte[] sharedSecret,
        string challengeNonce,
        byte[] clientPubSpki,
        byte[] serverPubSpki)
    {
        var transcriptSalt = SHA256.HashData(BuildPairTranscript(challengeNonce, clientPubSpki, serverPubSpki));
        return HKDF.DeriveKey(HashAlgorithmName.SHA256, sharedSecret, 32, transcriptSalt, InfoPairEnc);
    }

    private static byte[] BuildPairTranscript(string challengeNonce, byte[] clientPubSpki, byte[] serverPubSpki)
    {
        var nonceBytes = Encoding.UTF8.GetBytes(challengeNonce);
        var combined = new byte[nonceBytes.Length + clientPubSpki.Length + serverPubSpki.Length];
        Buffer.BlockCopy(nonceBytes, 0, combined, 0, nonceBytes.Length);
        Buffer.BlockCopy(clientPubSpki, 0, combined, nonceBytes.Length, clientPubSpki.Length);
        Buffer.BlockCopy(serverPubSpki, 0, combined, nonceBytes.Length + clientPubSpki.Length, serverPubSpki.Length);
        return combined;
    }

    public const string UpdateAuthHeader = "X-ClipSync-Update-Auth";
    public const string UpdateTsHeader = "X-ClipSync-Update-Ts";
    public const long UpdateAuthMaxSkewSeconds = 300;

    /// <summary>
    /// 计算中转站 /updates/{fileName} 代理接口的 HMAC-SHA256 鉴权签名，避免明文传递门禁口令。
    /// </summary>
    public static string ComputeUpdateProxySignature(string relayAccessToken, long unixSeconds, string fileName)
    {
        var key = Encoding.UTF8.GetBytes(relayAccessToken.Trim());
        var msg = $"v1|updates|{unixSeconds}|{fileName}";
        return ComputeHmacHex(key, msg);
    }

    /// <summary>
    /// 常量时间校验中转站 /updates/{fileName} 代理请求的时间戳与 HMAC 签名。
    /// </summary>
    public static bool VerifyUpdateProxySignature(
        string relayAccessToken,
        long unixSeconds,
        string fileName,
        string? providedHex,
        long? nowUnixSeconds = null)
    {
        if (string.IsNullOrWhiteSpace(relayAccessToken) || string.IsNullOrWhiteSpace(providedHex) || string.IsNullOrWhiteSpace(fileName))
            return false;

        var now = nowUnixSeconds ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (Math.Abs(now - unixSeconds) > UpdateAuthMaxSkewSeconds)
            return false;

        var expected = ComputeUpdateProxySignature(relayAccessToken, unixSeconds, fileName);
        var actual = providedHex.Trim().ToLowerInvariant();
        if (expected.Length != actual.Length)
            return false;

        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(expected),
            Encoding.UTF8.GetBytes(actual));
    }

    private static string ComputeHmacHex(byte[] key, string message)
    {
        var hash = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(message));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private sealed record PayloadMeta(
        string EventId,
        string SenderId,
        string SenderName,
        long Ts,
        string Kind,
        string Mime,
        string Sha256,
        string? FileName = null);
}
