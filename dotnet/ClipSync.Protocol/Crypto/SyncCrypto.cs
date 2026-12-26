using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ClipSync.Protocol.Wire;

namespace ClipSync.Protocol.Crypto;

public sealed record DerivedKeys(string GroupId, byte[] AuthKey, byte[] EncKey);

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
    public string GetTextUtf8() => Encoding.UTF8.GetString(Data);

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
