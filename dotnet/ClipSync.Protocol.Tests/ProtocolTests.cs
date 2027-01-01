using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ClipSync.Protocol.Crypto;
using ClipSync.Protocol.Diagnostics;
using ClipSync.Protocol.Discovery;
using ClipSync.Protocol.Sync;
using ClipSync.Protocol.Wire;
using ClipSync.Windows.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace ClipSync.Protocol.Tests;

public class ProtocolTests
{
    [Fact]
    public void KeyDerivationAndCrypto_MatchesProtocolVectors()
    {
        var vectorPath = FindRepoFile(Path.Combine("spec", "protocol-vectors.json"));
        var json = File.ReadAllText(vectorPath);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var syncKey = root.GetProperty("syncKey").GetString()!;
        var keys = SyncCrypto.DeriveKeys(syncKey);

        Assert.Equal(root.GetProperty("expectedGroupId").GetString(), keys.GroupId);
        Assert.Equal(root.GetProperty("expectedAuthKeyHex").GetString(), Convert.ToHexString(keys.AuthKey).ToLowerInvariant());
        Assert.Equal(root.GetProperty("expectedEncKeyHex").GetString(), Convert.ToHexString(keys.EncKey).ToLowerInvariant());

        var auth = root.GetProperty("authVector");
        var clientSig = SyncCrypto.ComputeClientAuthSignature(
            keys.AuthKey,
            auth.GetProperty("nonce").GetString()!,
            keys.GroupId,
            auth.GetProperty("deviceId").GetString()!,
            auth.GetProperty("platform").GetString()!);
        Assert.Equal(auth.GetProperty("expectedClientSig").GetString(), clientSig);

        var serverSig = SyncCrypto.ComputeServerAuthSignature(
            keys.AuthKey,
            auth.GetProperty("nonce").GetString()!,
            keys.GroupId,
            auth.GetProperty("serverDeviceId").GetString()!);
        Assert.Equal(auth.GetProperty("expectedServerSig").GetString(), serverSig);

        var relaySig = SyncCrypto.ComputeRelayAuthSignature(
            auth.GetProperty("relayToken").GetString()!,
            auth.GetProperty("nonce").GetString()!,
            keys.GroupId,
            auth.GetProperty("deviceId").GetString()!,
            auth.GetProperty("platform").GetString()!);
        Assert.Equal(auth.GetProperty("expectedRelaySig").GetString(), relaySig);

        var disc = root.GetProperty("discoveryVector");
        var discSig = SyncCrypto.ComputeDiscoverySignature(
            keys.AuthKey,
            disc.GetProperty("type").GetString()!,
            keys.GroupId,
            disc.GetProperty("deviceId").GetString()!,
            disc.GetProperty("wsPort").GetInt32(),
            disc.GetProperty("ts").GetInt64());
        Assert.Equal(disc.GetProperty("expectedSig").GetString(), discSig);

        var enc = root.GetProperty("encryptTextVector");
        var nonce = Convert.FromHexString(enc.GetProperty("nonceHex").GetString()!);
        var payload = ClipboardPayload.CreateText(
            enc.GetProperty("eventId").GetString()!,
            enc.GetProperty("senderId").GetString()!,
            enc.GetProperty("senderName").GetString()!,
            enc.GetProperty("ts").GetInt64(),
            enc.GetProperty("text").GetString()!);

        Assert.Equal(enc.GetProperty("expectedSha256Hex").GetString(), payload.Sha256Hex);

        var envelope = SyncCrypto.EncryptPayload(keys, payload, nonce);
        Assert.Equal(
            enc.GetProperty("expectedCiphertextAndTagHex").GetString(),
            Convert.ToHexString(envelope.CiphertextAndTag).ToLowerInvariant());

        var decrypted = SyncCrypto.DecryptEnvelope(keys, envelope);
        Assert.Equal(payload.EventId, decrypted.EventId);
        Assert.Equal(payload.SenderName, decrypted.SenderName);
        Assert.Equal(payload.GetTextUtf8(), decrypted.GetTextUtf8());
    }

    [Fact]
    public void EncryptDecrypt_WrongKeyOrTamperedCiphertext_Fails()
    {
        var keys1 = SyncCrypto.DeriveKeys("correct-secret-key-1234567890");
        var keys2 = SyncCrypto.DeriveKeys("wrong-secret-key-0987654321");

        var payload = ClipboardPayload.CreateText("evt-1", "dev-1", "PC", 1735100000000L, "Hello ClipSync 你好世界");
        var envelope = SyncCrypto.EncryptPayload(keys1, payload);

        Assert.ThrowsAny<CryptographicException>(() => SyncCrypto.DecryptEnvelope(keys2, envelope));

        var tamperedBytes = envelope.CiphertextAndTag.ToArray();
        tamperedBytes[0] ^= 0xFF;
        var tampered = envelope with { CiphertextAndTag = tamperedBytes };
        Assert.ThrowsAny<CryptographicException>(() => SyncCrypto.DecryptEnvelope(keys1, tampered));
    }

    [Fact]
    public void BinaryChunkCodec_LargeImage_OutOfOrderAndDuplicateChunks_ReassemblesCleanly()
    {
        var keys = SyncCrypto.DeriveKeys(SyncCrypto.GenerateSyncKey());
        var imageBytes = RandomNumberGenerator.GetBytes(700 * 1024); // 700 KiB -> 3 chunks
        var payload = ClipboardPayload.CreateImage("evt-img-1", "android-1", "Pixel", 1735100001000L, ProtocolConstants.MimeImagePng, imageBytes);
        var envelope = SyncCrypto.EncryptPayload(keys, payload);

        var frames = BinaryChunkCodec.SplitIntoFrames(envelope, excludeDeviceIds: ["win-1"]);
        Assert.Equal(3, frames.Count);

        var reassembler = new ChunkReassembler();
        // Deliver out of order + duplicate chunk 1
        Assert.Null(reassembler.AddFrame(frames[2]));
        Assert.Null(reassembler.AddFrame(frames[0]));
        Assert.Null(reassembler.AddFrame(frames[0])); // duplicate ignored
        var done = reassembler.AddFrame(frames[1]);

        Assert.NotNull(done);
        Assert.Equal(envelope.EventId, done!.Envelope.EventId);
        var decrypted = SyncCrypto.DecryptEnvelope(keys, done.Envelope);
        Assert.Equal(imageBytes, decrypted.Data);
        Assert.Equal(ProtocolConstants.MimeImagePng, decrypted.Mime);
    }

    [Fact]
    public void FilePayload_EncryptChunkDecryptAndSanitizeFileName_Works()
    {
        var keys = SyncCrypto.DeriveKeys(SyncCrypto.GenerateSyncKey());
        var fileBytes = RandomNumberGenerator.GetBytes(600 * 1024);
        var payload = ClipboardPayload.CreateFile(
            "evt-file-1",
            "win-1",
            "WorkPC",
            1735100002000L,
            @"..\..\evil\季度报告 2026.pdf",
            "application/pdf",
            fileBytes);

        Assert.Equal("季度报告 2026.pdf", payload.FileName);
        Assert.Equal(ProtocolConstants.KindFile, payload.Kind);

        var envelope = SyncCrypto.EncryptPayload(keys, payload);
        var frames = BinaryChunkCodec.SplitIntoFrames(envelope);
        Assert.Equal(3, frames.Count);

        var reassembler = new ChunkReassembler();
        ReassembledTransfer? done = null;
        foreach (var f in frames)
            done = reassembler.AddFrame(f);

        Assert.NotNull(done);
        var decrypted = SyncCrypto.DecryptEnvelope(keys, done!.Envelope);
        Assert.Equal(ProtocolConstants.KindFile, decrypted.Kind);
        Assert.Equal("季度报告 2026.pdf", decrypted.FileName);
        Assert.Equal("application/pdf", decrypted.Mime);
        Assert.Equal(fileBytes, decrypted.Data);
    }

    [Fact]
    public void FileStreamProtocol_PerChunkEncryptDecodeAndTamperResistance_Works()
    {
        var keys = SyncCrypto.DeriveKeys("ClipSync-Test-Vector-Key-2026_v1");
        var wrongKeys = SyncCrypto.DeriveKeys("wrong-stream-key-999999");
        var baseNonce = Convert.FromHexString("000102030405060708090a0b");

        // Deterministic cross-platform nonce derivation checks
        Assert.Equal("000102020405060708090a0b",
            Convert.ToHexString(SyncCrypto.DeriveStreamNonce(baseNonce, ProtocolConstants.FileStreamNonceDomainOffer, 0)).ToLowerInvariant());
        Assert.Equal("000102010405060708090a0b",
            Convert.ToHexString(SyncCrypto.DeriveStreamNonce(baseNonce, ProtocolConstants.FileStreamNonceDomainChunk, 0)).ToLowerInvariant());
        Assert.Equal("000102010405060708090a0a",
            Convert.ToHexString(SyncCrypto.DeriveStreamNonce(baseNonce, ProtocolConstants.FileStreamNonceDomainChunk, 1)).ToLowerInvariant());
        Assert.Equal("000102000405060708090a09",
            Convert.ToHexString(SyncCrypto.DeriveStreamNonce(baseNonce, ProtocolConstants.FileStreamNonceDomainDone, 2)).ToLowerInvariant());

        var transferId = "01948a12bc34-stream01";
        var senderId = "win-test-01";
        var chunk0Plain = RandomNumberGenerator.GetBytes(ProtocolConstants.FileStreamChunkSizeBytes);
        var chunk1Plain = Encoding.UTF8.GetBytes("ClipSync streaming chunk test! 流式分片");
        var totalBytes = (long)chunk0Plain.Length + chunk1Plain.Length;

        var meta = new FileStreamMeta(
            transferId, senderId, "WorkPC", 1735100005000L,
            @"..\..\secret\4k-demo.mp4", "video/mp4", totalBytes, ProtocolConstants.FileStreamChunkSizeBytes, 2);

        var offer = FileOfferMessage.Create(
            transferId, senderId, meta.Ts, totalBytes, meta.ChunkSize, meta.TotalChunks,
            Convert.ToBase64String(baseNonce),
            Convert.ToBase64String(SyncCrypto.EncryptFileMeta(keys, baseNonce, meta)));

        FileStreamCodec.ValidateOffer(offer);
        var decryptedMeta = SyncCrypto.DecryptFileMeta(keys, offer);
        Assert.Equal("4k-demo.mp4", decryptedMeta.FileName);
        Assert.Equal(totalBytes, decryptedMeta.TotalBytes);

        // Tampered outer totalBytes must fail authenticated metadata match
        var tamperedOffer = offer with { TotalBytes = totalBytes + 1 };
        Assert.ThrowsAny<CryptographicException>(() => SyncCrypto.DecryptFileMeta(keys, tamperedOffer));

        // Encode & decode binary 0x02 frames
        var c0 = SyncCrypto.EncryptFileChunk(keys, baseNonce, transferId, senderId, 0, isFinal: false, chunk0Plain);
        var c1 = SyncCrypto.EncryptFileChunk(keys, baseNonce, transferId, senderId, 1, isFinal: true, chunk1Plain);

        // Cross-platform OpenSSL/Kotlin reference ciphertext check from spec/protocol-vectors.json
        var vectorDoc = JsonDocument.Parse(File.ReadAllText(FindRepoFile(Path.Combine("spec", "protocol-vectors.json"))));
        var streamVec = vectorDoc.RootElement.GetProperty("fileStreamChunkVector");
        Assert.Equal(streamVec.GetProperty("expectedCiphertextAndTagHex").GetString(), Convert.ToHexString(c1).ToLowerInvariant());

        var f0 = FileStreamCodec.EncodeChunkFrame(new FileChunkHeader(transferId, senderId, 0, false), c0);
        var f1 = FileStreamCodec.EncodeChunkFrame(new FileChunkHeader(transferId, senderId, 1, true), c1);

        Assert.Equal(ProtocolConstants.BinaryFrameTypeFileChunk, f0[0]);
        var d0 = FileStreamCodec.DecodeChunkFrame(f0);
        var d1 = FileStreamCodec.DecodeChunkFrame(f1);

        var p0 = SyncCrypto.DecryptFileChunk(keys, baseNonce, transferId, senderId, d0.Header.ChunkIndex, d0.Header.IsFinal, d0.CiphertextAndTag);
        var p1 = SyncCrypto.DecryptFileChunk(keys, baseNonce, transferId, senderId, d1.Header.ChunkIndex, d1.Header.IsFinal, d1.CiphertextAndTag);
        Assert.Equal(chunk0Plain, p0);
        Assert.Equal(chunk1Plain, p1);

        // Anti-reorder (wrong chunkIndex), anti-truncation (flipped isFinal), wrong key, and bit flip must all fail
        Assert.ThrowsAny<CryptographicException>(() =>
            SyncCrypto.DecryptFileChunk(keys, baseNonce, transferId, senderId, 1, isFinal: false, d0.CiphertextAndTag));
        Assert.ThrowsAny<CryptographicException>(() =>
            SyncCrypto.DecryptFileChunk(keys, baseNonce, transferId, senderId, 0, isFinal: true, d0.CiphertextAndTag));
        Assert.ThrowsAny<CryptographicException>(() =>
            SyncCrypto.DecryptFileChunk(wrongKeys, baseNonce, transferId, senderId, 1, isFinal: true, d1.CiphertextAndTag));

        var corrupted = d1.CiphertextAndTag.ToArray();
        corrupted[0] ^= 0x80;
        Assert.ThrowsAny<CryptographicException>(() =>
            SyncCrypto.DecryptFileChunk(keys, baseNonce, transferId, senderId, 1, isFinal: true, corrupted));

        // Final digest verification
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hasher.AppendData(p0);
        hasher.AppendData(p1);
        var shaHex = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();

        var finalMeta = new FileStreamFinal(transferId, totalBytes, 2, shaHex);
        var doneMsg = FileDoneMessage.Create(
            transferId, senderId, totalBytes, 2,
            Convert.ToBase64String(SyncCrypto.EncryptFileFinal(keys, baseNonce, senderId, finalMeta)));

        var decryptedFinal = SyncCrypto.DecryptFileFinal(keys, baseNonce, doneMsg);
        Assert.Equal(shaHex, decryptedFinal.Sha256);
        Assert.Equal(totalBytes, decryptedFinal.TotalBytes);
    }

    [Fact]
    public void RelayUrlNormalizer_AcceptsDomainsIpPortsHttpHttpsAndFullWsUrls()
    {
        var validCases = new (string Input, string Expected)[]
        {
            ("clip.example.com", "wss://clip.example.com/ws"),
            ("Clip.Example.COM/", "wss://clip.example.com/ws"),
            ("clip.example.com:8443", "wss://clip.example.com:8443/ws"),
            ("clip.example.com:443", "wss://clip.example.com/ws"),
            ("clip.example.com:80", "ws://clip.example.com/ws"),
            ("clip.example.com/custom/ws", "wss://clip.example.com/custom/ws"),
            ("https://clip.example.com", "wss://clip.example.com/ws"),
            ("http://104.168.46.27:19528", "ws://104.168.46.27:19528/ws"),
            ("104.168.46.27:19528", "ws://104.168.46.27:19528/ws"),
            ("104.168.46.27:19528/", "ws://104.168.46.27:19528/ws"),
            ("104.168.46.27:443", "wss://104.168.46.27/ws"),
            ("104.168.46.27", "ws://104.168.46.27/ws"),
            ("localhost:5000", "ws://localhost:5000/ws"),
            ("[::1]:5000", "ws://[::1]:5000/ws"),
            ("wss://clip.example.com/ws", "wss://clip.example.com/ws"),
            ("ws://1.2.3.4:19528", "ws://1.2.3.4:19528/ws")
        };

        foreach (var (input, expected) in validCases)
        {
            Assert.True(RelayUrlNormalizer.TryNormalize(input, out var actual, out var error), $"Expected '{input}' to succeed, got: {error}");
            Assert.Null(error);
            Assert.Equal(expected, actual);
        }

        var invalidCases = new[]
        {
            "",
            "   ",
            "ftp://clip.example.com",
            "clip example.com",
            "104.168.46.27:99999",
            "999.1.2.3:19528",
            "1.2.3.4:",
            "https://"
        };

        foreach (var bad in invalidCases)
        {
            Assert.False(RelayUrlNormalizer.TryNormalize(bad, out _, out var error), $"Expected '{bad}' to fail");
            Assert.False(string.IsNullOrWhiteSpace(error));
        }
    }

    [Fact]
    public void PairingUri_RoundTrip_PreservesFields()
    {
        var uri = PairingUri.Encode("myKey_123-abc", "wss://relay.example.com/ws", "tok+123", "192.168.1.10:19527", "隐秘书房", false);
        Assert.True(PairingUri.TryParse(uri, out var info, out var error));
        Assert.Null(error);
        Assert.NotNull(info);
        Assert.Equal("myKey_123-abc", info!.SyncKey);
        Assert.Equal("wss://relay.example.com/ws", info.RelayUrl);
        Assert.Equal("tok+123", info.RelayToken);
        Assert.Equal("192.168.1.10:19527", info.LanEndpoint);
        Assert.Equal("隐秘书房", info.RoomName);
        Assert.False(info.RoomVisible);

        var legacyUri = PairingUri.Encode("myKey_123-abc", "wss://relay.example.com/ws");
        Assert.True(PairingUri.TryParse(legacyUri, out var legacyInfo, out _));
        Assert.Null(legacyInfo!.RoomVisible);
    }

    [Fact]
    public void LanDiscoveryPacket_SignVerifyAndReplayCheck()
    {
        var keys = SyncCrypto.DeriveKeys("lan-discovery-test-key");
        var otherKeys = SyncCrypto.DeriveKeys("other-group-key");
        var now = 1735100000000L;

        var bytes = LanDiscoveryPacket.EncodeSigned(keys, LanDiscoveryPacket.TypeAnnounce, "win-1", "WorkPC", "windows", 19527, now);

        Assert.True(LanDiscoveryPacket.TryDecodeAndVerify(bytes, keys, out var pkt, now + 5000));
        Assert.Equal("WorkPC", pkt!.DeviceName);
        Assert.False(LanDiscoveryPacket.TryDecodeAndVerify(bytes, otherKeys, out _, now + 5000));
        Assert.False(LanDiscoveryPacket.TryDecodeAndVerify(bytes, keys, out _, now + 600_000)); // replay expired

        // Open discovery packet works without shared key
        var openBytes = LanDiscoveryPacket.EncodeOpenDiscovery(
            LanDiscoveryPacket.TypeDiscoverAnnounce, keys.GroupId, "win-1", "WorkPC", "windows", 19527, now);
        Assert.True(LanDiscoveryPacket.TryDecodeOpenDiscovery(openBytes, out var openPkt, now + 5000));
        Assert.Equal("WorkPC", openPkt!.DeviceName);
        Assert.Equal(19527, openPkt.WsPort);
        Assert.False(LanDiscoveryPacket.TryDecodeOpenDiscovery(openBytes, out _, now + 600_000));
    }

    [Fact]
    public void EcdhLanPairing_SasAgreementAndSecretsEncryptDecrypt_Works()
    {
        using var clientKp = SyncCrypto.CreatePairingKeyPair();
        using var serverKp = SyncCrypto.CreatePairingKeyPair();
        var clientPub = SyncCrypto.ExportPairingPublicKey(clientKp);
        var serverPub = SyncCrypto.ExportPairingPublicKey(serverKp);
        var challengeNonce = "MTIzNDU2Nzg5MDEyMzQ1Njc4OTAxMjM0NTY3ODkwMTI=";

        var clientSecret = SyncCrypto.DerivePairingSharedSecret(clientKp, serverPub);
        var serverSecret = SyncCrypto.DerivePairingSharedSecret(serverKp, clientPub);
        Assert.Equal(clientSecret, serverSecret);

        var clientSas = SyncCrypto.ComputePairingSasCode(clientSecret, challengeNonce, clientPub, serverPub);
        var serverSas = SyncCrypto.ComputePairingSasCode(serverSecret, challengeNonce, clientPub, serverPub);
        Assert.Equal(6, clientSas.Length);
        Assert.Equal(clientSas, serverSas);

        var secrets = new PairSecretsPayload("sync-key-secret-value-123", "wss://clip.example.com/ws", "tok-99", "私密房", false);
        var (nonce, cipher) = SyncCrypto.EncryptPairSecrets(
            serverSecret, challengeNonce, clientPub, serverPub, "and-1", "win-1", secrets);
        var decrypted = SyncCrypto.DecryptPairSecrets(
            clientSecret, challengeNonce, clientPub, serverPub, "and-1", "win-1", nonce, cipher);

        Assert.Equal(secrets.SyncKey, decrypted.SyncKey);
        Assert.Equal(secrets.RelayUrl, decrypted.RelayUrl);
        Assert.Equal(secrets.RelayToken, decrypted.RelayToken);
        Assert.Equal("私密房", decrypted.RoomName);
        Assert.False(decrypted.RoomVisible);

        // Wrong serverDeviceId in AAD must fail
        Assert.ThrowsAny<CryptographicException>(() =>
            SyncCrypto.DecryptPairSecrets(clientSecret, challengeNonce, clientPub, serverPub, "and-1", "win-other", nonce, cipher));
    }

    [Fact]
    public void LoopGuardAndDeduplicationCache_PreventEchoes()
    {
        var dedup = new DeduplicationCache(16);
        Assert.True(dedup.TryMarkSeen("e1"));
        Assert.False(dedup.TryMarkSeen("e1"));
        Assert.True(dedup.HasSeen("e1"));

        var guard = new LoopGuard(windowMs: 5_000);
        var t0 = DateTimeOffset.UtcNow;
        guard.RecordRemoteApply("e1", "abc123", t0);

        Assert.True(guard.ShouldSuppress("e1", null, t0.AddSeconds(1)));
        Assert.True(guard.ShouldSuppress(null, "abc123", t0.AddSeconds(2)));
        Assert.False(guard.ShouldSuppress("e2", "other", t0.AddSeconds(2)));
        Assert.False(guard.ShouldSuppress("e1", "abc123", t0.AddSeconds(10))); // expired
    }

    [Fact]
    public void DailyFileLogger_WritesTodayDeletesPreviousDaysOnRolloverAndEnforcesSizeCap()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "clipsync-log-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var oldLog1 = Path.Combine(tempDir, "clipsync-2026-12-24.log");
            var oldLog2 = Path.Combine(tempDir, "clipsync-2026-12-25.log");
            File.WriteAllText(oldLog1, "old day 1");
            File.WriteAllText(oldLog2, "old day 2");

            var now = new DateTime(2026, 12, 26, 10, 0, 0);
            using var logger = new DailyFileLogger(
                tempDir,
                filePrefix: "clipsync",
                maxDailyBytes: 64 * 1024,
                enablePeriodicCleanup: false,
                nowProvider: () => now);

            // Startup cleanup removes previous days' logs
            Assert.False(File.Exists(oldLog1));
            Assert.False(File.Exists(oldLog2));

            logger.Info("App", "started ok");
            logger.Error("Net", "connect failed", new InvalidOperationException("boom"));

            var day1File = logger.GetLogFilePath(new DateOnly(2026, 12, 26));
            Assert.True(File.Exists(day1File));
            var content = File.ReadAllText(day1File);
            Assert.Contains("[INFO] [App] started ok", content);
            Assert.Contains("[ERROR] [Net] connect failed | InvalidOperationException: boom", content);

            // Exceed 64 KiB cap -> file should be trimmed cleanly
            var filler = new string('x', 2000);
            for (var i = 0; i < 45; i++)
                logger.Info("Stress", $"line-{i} {filler}");
            Assert.True(new FileInfo(day1File).Length <= 64 * 1024);

            // Rollover to next day -> automatically deletes 2026-12-26 log and creates 2026-12-27 log
            now = new DateTime(2026, 12, 27, 0, 1, 0);
            logger.Info("App", "new day log");

            var day2File = logger.GetLogFilePath(new DateOnly(2026, 12, 27));
            Assert.False(File.Exists(day1File));
            Assert.True(File.Exists(day2File));
            Assert.Contains("new day log", File.ReadAllText(day2File));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void RichTextBundleAndCfHtmlCodec_RoundTripPreservesHtmlAndRtf()
    {
        var keys = SyncCrypto.DeriveKeys(SyncCrypto.GenerateSyncKey());
        const string plain = "你好 ClipSync 表格";
        const string fragment = "<p><strong>你好</strong> <em>ClipSync</em> 表格</p>";
        const string rtf = @"{\rtf1\ansi {\b Hello} ClipSync}";

        var cfHtml = HtmlClipboardCodec.BuildCfHtml(fragment);
        Assert.StartsWith("Version:0.9\r\nStartHTML:", cfHtml);
        Assert.Equal(fragment, HtmlClipboardCodec.ExtractHtmlFragment(cfHtml));
        Assert.Equal("你好 ClipSync 表格", HtmlClipboardCodec.StripHtmlToPlainText(fragment));

        var payload = ClipboardPayload.CreateRichText("evt-rich-1", "win-1", "PC", 1735100008000L, plain, fragment, rtf);
        Assert.Equal(ProtocolConstants.KindText, payload.Kind);
        Assert.Equal(ProtocolConstants.MimeRichTextBundle, payload.Mime);
        Assert.Equal(plain, payload.GetTextUtf8());

        var envelope = SyncCrypto.EncryptPayload(keys, payload);
        var decrypted = SyncCrypto.DecryptEnvelope(keys, envelope);
        var rich = decrypted.GetRichText();
        Assert.Equal(plain, rich.Text);
        Assert.Equal(fragment, rich.Html);
        Assert.Equal(rtf, rich.Rtf);

        // Plain text without html/rtf stays MimeTextPlain
        var plainOnly = ClipboardPayload.CreateRichText("evt-plain-1", "win-1", "PC", 1735100009000L, plain, null, null);
        Assert.Equal(ProtocolConstants.MimeTextPlain, plainOnly.Mime);
        Assert.Equal(plain, plainOnly.GetTextUtf8());
    }

    [Fact]
    public void HistoryDatabase_WalFts5TrigramSplitBodyPagingPinAndMigration_Works()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"clipsync-db-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "history.db");
        var legacyPath = Path.Combine(tempDir, "history.json");

        try
        {
            var nowMs = 1_800_000_000_000L;

            // Prepare legacy history.json with 1 pinned + 1 normal + 1 expired item
            var legacyJson = $$"""
                [
                  {"EventId":"leg-pin","UnixTimeMs":{{nowMs - 48L * 3_600_000L}},"IsIncoming":false,"Kind":"text","Mime":"application/vnd.clipsync.richtext+json","SenderName":"PC","PreviewText":"常用SQL模板","FullText":"SELECT * FROM orders WHERE status = 'PAID'","ImageFilePath":null,"ByteSize":42,"TransportLabel":"局域网","StatusLabel":"已同步","IsError":false,"IsPendingBackfill":false,"HtmlContent":"<b>SELECT</b>","RtfContent":null,"IsPinned":true,"PinnedAtUnixMs":{{nowMs - 10_000L}}},
                  {"EventId":"leg-ok","UnixTimeMs":{{nowMs - 1_000L}},"IsIncoming":true,"Kind":"text","Mime":"text/plain;charset=utf-8","SenderName":"Phone","PreviewText":"微信支付单号 998877","FullText":"微信支付单号 998877","ImageFilePath":null,"ByteSize":24,"TransportLabel":"局域网","StatusLabel":"发送中...","IsError":false,"IsPendingBackfill":true,"IsPinned":false,"PinnedAtUnixMs":0},
                  {"EventId":"leg-old","UnixTimeMs":{{nowMs - 200L * 3_600_000L}},"IsIncoming":false,"Kind":"text","Mime":"text/plain;charset=utf-8","SenderName":"PC","PreviewText":"expired","FullText":"expired","ImageFilePath":null,"ByteSize":7,"TransportLabel":"局域网","StatusLabel":"已同步","IsError":false,"IsPendingBackfill":false,"IsPinned":false,"PinnedAtUnixMs":0}
                ]
                """;
            File.WriteAllText(legacyPath, legacyJson);

            using var db = new HistoryDatabase(dbPath);
            Assert.Equal(HistoryFtsMode.Trigram, db.FtsMode);

            // 1. Lossless migration skips expired unpinned, preserves pinned & normalizes stale pending
            var migrated = db.MigrateFromLegacyJsonIfNeeded(legacyPath, retentionHours: 168, nowUnixMs: nowMs);
            Assert.Equal(2, migrated);
            Assert.False(File.Exists(legacyPath));
            Assert.True(File.Exists(legacyPath + ".migrated.bak"));

            var initial = db.QueryPage(null, "all", limit: 100, offset: 0);
            Assert.Equal(2, initial.TotalCount);
            Assert.Equal("leg-pin", initial.Items[0].EventId);
            Assert.True(initial.Items[0].IsPinned);
            Assert.True(initial.Items[0].HasHtml);
            Assert.Equal("leg-ok", initial.Items[1].EventId);
            Assert.Equal("未同步", initial.Items[1].StatusLabel);
            Assert.True(initial.Items[1].IsError);

            // 2. Large body split storage: preview truncated <= 201 chars, full body & RTF retrieved lazily
            var hugeBody = new string('A', 60_000) + " ClipSyncFtsNeedle_订单9527 " + new string('B', 40_000);
            db.Insert("evt-huge", nowMs + 1000, false, "text", ProtocolConstants.MimeRichTextBundle,
                "WorkPC", hugeBody, hugeBody, "<p>html</p>", @"{\rtf1 rtf}", null, hugeBody.Length,
                "局域网", "已同步");

            var pageHuge = db.QueryPage("ClipSyncFtsNeedle", "text", limit: 50, offset: 0);
            Assert.Single(pageHuge.Items);
            Assert.Equal("evt-huge", pageHuge.Items[0].EventId);
            Assert.True(pageHuge.Items[0].PreviewText.Length <= HistoryDatabase.MaxPreviewChars + 1);
            Assert.True(pageHuge.Items[0].HasHtml);
            Assert.True(pageHuge.Items[0].HasRtf);

            var lazyBody = db.GetBody("evt-huge");
            Assert.NotNull(lazyBody);
            Assert.Equal(hugeBody, lazyBody!.FullText);
            Assert.Equal("<p>html</p>", lazyBody.HtmlContent);
            Assert.Equal(@"{\rtf1 rtf}", lazyBody.RtfContent);

            // 3. CJK trigram search (>=3 chars) + short 2-char query (<3 chars); status/direction aliases must NOT match unrelated items
            var cjkHit = db.QueryPage("订单9527", "all", limit: 50, offset: 0);
            Assert.Single(cjkHit.Items);
            Assert.Equal("evt-huge", cjkHit.Items[0].EventId);

            var shortHit = db.QueryPage("单号", "all", limit: 50, offset: 0);
            Assert.Single(shortHit.Items);
            Assert.Equal("leg-ok", shortHit.Items[0].EventId);

            Assert.Empty(db.QueryPage("收", "all", limit: 50, offset: 0).Items);
            Assert.Empty(db.QueryPage("发", "all", limit: 50, offset: 0).Items);
            Assert.Empty(db.QueryPage("未同步", "all", limit: 50, offset: 0).Items);
            Assert.Empty(db.QueryPage("局域网", "all", limit: 50, offset: 0).Items);
            Assert.Empty(db.QueryPage("置顶", "all", limit: 50, offset: 0).Items);
            Assert.Empty(db.QueryPage("WorkPC", "all", limit: 50, offset: 0).Items);
            Assert.Empty(db.QueryPage("Phone", "all", limit: 50, offset: 0).Items);
            Assert.Empty(db.QueryPage("PC", "all", limit: 50, offset: 0).Items);

            // 4. Pagination over 150 rows (page 1 = 100 with HasMore=true, page 2 = rest with HasMore=false)
            for (var i = 0; i < 150; i++)
            {
                db.Insert($"bulk-{i}", nowMs + 2000 + i, false, "text", ProtocolConstants.MimeTextPlain,
                    "PC", $"item-{i}", $"item-{i}", null, null, null, 8, "局域网", "已同步");
            }

            var p1 = db.QueryPage(null, "all", limit: 100, offset: 0);
            Assert.Equal(100, p1.Items.Count);
            Assert.True(p1.HasMore);
            Assert.Equal(153, p1.TotalCount);
            Assert.Equal("leg-pin", p1.Items[0].EventId); // pinned stays #1

            var p2 = db.QueryPage(null, "all", limit: 100, offset: 100);
            Assert.Equal(53, p2.Items.Count);
            Assert.False(p2.HasMore);

            // 5. Image pinning: pin an image, verify kindFilter="image" & top order & ClearUnpinned preserves both pinned text and pinned image
            db.Insert("img-pin", nowMs - 500_000, false, ProtocolConstants.KindImage, ProtocolConstants.MimeImagePng,
                "PC", "[图片 12 KB]", null, null, null, @"C:\cache\img-pin.png", 12_288, "局域网", "已同步");
            db.UpdatePin("img-pin", true, nowMs + 50_000);

            var imgPage = db.QueryPage(null, ProtocolConstants.KindImage, limit: 50, offset: 0);
            Assert.Single(imgPage.Items);
            Assert.Equal("img-pin", imgPage.Items[0].EventId);
            Assert.True(imgPage.Items[0].IsPinned);

            var allTop = db.QueryPage(null, "all", limit: 5, offset: 0);
            Assert.Equal("img-pin", allTop.Items[0].EventId); // newer pinnedAtMs sits first
            Assert.Equal("leg-pin", allTop.Items[1].EventId);

            // ClearUnpinned preserves both pinned text and pinned image + active image path
            var keptPinned = db.ClearUnpinned();
            Assert.Equal(2, keptPinned);
            Assert.Equal(2, db.GetTotalCount());
            Assert.Contains(@"C:\cache\img-pin.png", db.GetAllActiveImagePaths());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void HistoryDatabase_DeduplicatesConsecutiveCopies_PromotesRecopiedItems_AndPreservesPinned()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"clipsync-dedup-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "history.db");

        try
        {
            var t0 = 1_800_000_000_000L;
            using var db = new HistoryDatabase(dbPath);

            // 1. Copy "alpha" 3 times consecutively -> only 1 row exists with latest eventId & time
            var r1 = db.InsertOrPromote("evt-a1", t0 + 1000, false, "text", ProtocolConstants.MimeTextPlain, "PC", "alpha", "alpha", null, null, null, 5, "局域网", "已同步");
            Assert.Empty(r1.ReplacedEventIds);

            var r2 = db.InsertOrPromote("evt-a2", t0 + 2000, false, "text", ProtocolConstants.MimeTextPlain, "PC", "alpha", "alpha", null, null, null, 5, "局域网", "已同步");
            Assert.Equal(["evt-a1"], r2.ReplacedEventIds);

            var r3 = db.InsertOrPromote("evt-a3", t0 + 3000, false, "text", ProtocolConstants.MimeTextPlain, "PC", "alpha", "alpha", null, null, null, 5, "局域网", "已同步");
            Assert.Equal(["evt-a2"], r3.ReplacedEventIds);

            var afterConsecutive = db.QueryPage(null, "all", 20, 0);
            Assert.Equal(1, afterConsecutive.TotalCount);
            Assert.Equal("evt-a3", afterConsecutive.Items[0].EventId);

            // 2. Copy "beta", then re-copy "alpha" -> "alpha" jumps back to top #1 without leaving duplicates
            db.InsertOrPromote("evt-b1", t0 + 4000, false, "text", ProtocolConstants.MimeTextPlain, "PC", "beta", "beta", null, null, null, 4, "局域网", "已同步");
            var rAlphaAgain = db.InsertOrPromote("evt-a4", t0 + 5000, false, "text", ProtocolConstants.MimeTextPlain, "PC", "alpha", "alpha", null, null, null, 5, "局域网", "已同步");
            Assert.Equal(["evt-a3"], rAlphaAgain.ReplacedEventIds);

            var afterPromote = db.QueryPage(null, "all", 20, 0);
            Assert.Equal(2, afterPromote.TotalCount);
            Assert.Equal("evt-a4", afterPromote.Items[0].EventId);
            Assert.Equal("evt-b1", afterPromote.Items[1].EventId);

            // 3. TouchToTop promotes an older unpinned item to #1 without affecting pinned items
            db.UpdatePin("evt-a4", true, t0 + 6000);
            db.InsertOrPromote("evt-c1", t0 + 7000, false, "text", ProtocolConstants.MimeTextPlain, "PC", "gamma", "gamma", null, null, null, 5, "局域网", "已同步");
            Assert.True(db.TouchToTop("evt-b1", t0 + 8000));

            var afterTouch = db.QueryPage(null, "all", 20, 0);
            Assert.Equal(3, afterTouch.TotalCount);
            Assert.Equal("evt-a4", afterTouch.Items[0].EventId); // pinned stays #1
            Assert.Equal("evt-b1", afterTouch.Items[1].EventId); // touched unpinned jumps above gamma
            Assert.Equal("evt-c1", afterTouch.Items[2].EventId);

            // 4. Re-copying a pinned text never deletes the pinned row
            db.InsertOrPromote("evt-a5", t0 + 9000, false, "text", ProtocolConstants.MimeTextPlain, "PC", "alpha", "alpha", null, null, null, 5, "局域网", "已同步");
            var afterPinnedRecopy = db.QueryPage(null, "all", 20, 0);
            Assert.True(afterPinnedRecopy.Items[0].IsPinned);
            Assert.Equal("evt-a4", afterPinnedRecopy.Items[0].EventId);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void HistoryDatabase_DeleteByEventId_RemovesRowFtsAndChecksImageRefs()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "clipsync-delete-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "history.db");

        try
        {
            using var db = new HistoryDatabase(dbPath);
            var t0 = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var sharedImg = Path.Combine(tempDir, "shared.png");
            var soloImg = Path.Combine(tempDir, "solo.png");

            db.InsertOrPromote("evt-txt-1", t0 + 1000, false, "text", ProtocolConstants.MimeTextPlain, "PC", "secret-token-xyz", "secret-token-xyz", null, null, null, 16, "局域网", "已同步");
            db.InsertOrPromote("evt-img-shared-1", t0 + 2000, false, "image", ProtocolConstants.MimeImagePng, "PC", "[图片]", null, null, null, sharedImg, 100, "局域网", "已同步", isPinned: true, pinnedAtMs: t0 + 2000);
            db.InsertOrPromote("evt-img-shared-2", t0 + 3000, false, "image", ProtocolConstants.MimeImagePng, "PC", "[图片]", null, null, null, sharedImg, 100, "局域网", "已同步", deduplicateUnpinned: false);
            db.InsertOrPromote("evt-img-solo", t0 + 4000, false, "image", ProtocolConstants.MimeImagePng, "PC", "[图片]", null, null, null, soloImg, 100, "局域网", "已同步", deduplicateUnpinned: false);

            // Deleting text removes main row, body, and FTS entry
            var delTxt = db.DeleteByEventId("evt-txt-1");
            Assert.True(delTxt.Deleted);
            Assert.Null(db.GetBody("evt-txt-1"));
            Assert.Empty(db.QueryPage("secret-token-xyz", "all", 20, 0).Items);

            // Re-deleting is a clean no-op
            Assert.False(db.DeleteByEventId("evt-txt-1").Deleted);

            // Deleting one of two rows referencing sharedImg reports ImageStillReferenced=true
            var delShared1 = db.DeleteByEventId("evt-img-shared-2");
            Assert.True(delShared1.Deleted);
            Assert.Equal(sharedImg, delShared1.ImageFilePath);
            Assert.True(delShared1.ImageStillReferenced);

            // Deleting soloImg reports ImageStillReferenced=false so caller can unlink cached file
            var delSolo = db.DeleteByEventId("evt-img-solo");
            Assert.True(delSolo.Deleted);
            Assert.Equal(soloImg, delSolo.ImageFilePath);
            Assert.False(delSolo.ImageStillReferenced);

            Assert.Equal(1, db.GetTotalCount());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void DeduplicationCache_RemoveAllowsReacceptingTransferAndPreservesCapacity()
    {
        var cache = new DeduplicationCache(capacity: 16);
        Assert.True(cache.TryMarkSeen("tx-1"));
        Assert.False(cache.TryMarkSeen("tx-1"));
        Assert.True(cache.HasSeen("tx-1"));

        Assert.True(cache.Remove("tx-1"));
        Assert.False(cache.HasSeen("tx-1"));
        Assert.False(cache.Remove("tx-1"));
        Assert.True(cache.TryMarkSeen("tx-1"));

        for (var i = 0; i < 20; i++)
            Assert.True(cache.TryMarkSeen($"tx-fill-{i}"));

        // Oldest entry ("tx-1") should have been evicted after exceeding capacity 16
        Assert.False(cache.HasSeen("tx-1"));
        Assert.True(cache.HasSeen("tx-fill-19"));
    }

    [Fact]
    public async Task HistoryDatabase_ConcurrentWritesAndCancelledQueriesDoNotFail()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"clipsync-conc-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "history.db");

        try
        {
            var t0 = 1_800_000_000_000L;
            using var db = new HistoryDatabase(dbPath);
            for (var i = 0; i < 120; i++)
            {
                db.Insert($"seed-{i}", t0 + i, false, ProtocolConstants.KindText, ProtocolConstants.MimeTextPlain,
                    "PC", $"clip-item-{i} 并发检索文本", $"clip-item-{i} 并发检索文本", null, null, null, 24, "局域网", "已同步");
            }

            using var writerCts = new CancellationTokenSource();
            var writer = Task.Run(() =>
            {
                var idx = 0;
                while (!writerCts.IsCancellationRequested && idx < 80)
                {
                    db.Insert($"live-{idx}", t0 + 1000 + idx, true, ProtocolConstants.KindText, ProtocolConstants.MimeTextPlain,
                        "Phone", $"live-item-{idx} 实时写入", $"live-item-{idx} 实时写入", null, null, null, 24, "中转", "已同步");
                    idx++;
                }
            });

            var readers = Enumerable.Range(0, 6).Select(r => Task.Run(async () =>
            {
                for (var i = 0; i < 25; i++)
                {
                    using var qCts = new CancellationTokenSource();
                    if (i % 3 == 0)
                        qCts.CancelAfter(1);
                    try
                    {
                        var page = db.QueryPage(i % 2 == 0 ? "并发检索" : "live", "all", 50, 0, qCts.Token);
                        Assert.True(page.TotalCount >= 120);
                    }
                    catch (OperationCanceledException)
                    {
                        // Expected clean cancellation via sqlite3_interrupt / token check
                    }
                    await Task.Yield();
                }
            })).ToArray();

            await Task.WhenAll(readers);
            writerCts.Cancel();
            await writer;

            var finalPage = db.QueryPage("并发检索", "all", 200, 0);
            Assert.Equal(120, finalPage.Items.Count);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void DeleteItemsMessage_AndHistoryBatchDelete_PreservesPinnedAndUnmatchedItems()
    {
        var wire = DeleteItemsMessage.Create(["evt-1", "evt-2"], "win-sender", 1_800_000_000_123L);
        var json = ControlMessageParser.Serialize(wire);
        Assert.Equal("delete_items", ControlMessageParser.PeekType(json));
        var roundTrip = ControlMessageParser.Deserialize<DeleteItemsMessage>(json);
        Assert.Equal(["evt-1", "evt-2"], roundTrip.EventIds);
        Assert.Equal("win-sender", roundTrip.SenderId);

        var tempDir = Path.Combine(Path.GetTempPath(), $"clipsync-batch-del-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "history.db");

        try
        {
            using var db = new HistoryDatabase(dbPath);
            var nowMs = 1_800_000_000_000L;
            db.Insert("evt-shared-1", nowMs, true, "text", "text/plain", "Phone", "共享记录1", "共享记录1", null, null, null, 12, "局域网", "已同步");
            db.Insert("evt-shared-img", nowMs + 1, true, "image", "image/png", "Phone", "[图片]", null, null, null, "/tmp/img-orphan.png", 100, "局域网", "已同步");
            db.Insert("evt-pinned-here", nowMs + 2, true, "text", "text/plain", "Phone", "本机已置顶", "本机已置顶", null, null, null, 15, "局域网", "已同步", isPinned: true, pinnedAtMs: nowMs + 2);
            db.Insert("evt-other-room", nowMs + 3, false, "text", "text/plain", "PC", "另一房间的私密记录", "另一房间的私密记录", null, null, null, 24, "本地", "仅本机");

            Assert.Equal(3, db.GetUnpinnedCount());

            // Batch delete targeting shared items + an item that is pinned locally:
            // Must delete only matching unpinned items, preserve local pinned item & other-room item
            var batchRes = db.DeleteUnpinnedByEventIds(["evt-shared-1", "evt-shared-img", "evt-pinned-here", "evt-nonexistent"]);
            Assert.Equal(2, batchRes.DeletedEventIds.Count);
            Assert.Contains("evt-shared-1", batchRes.DeletedEventIds);
            Assert.Contains("evt-shared-img", batchRes.DeletedEventIds);
            Assert.Single(batchRes.OrphanedImagePaths);
            Assert.Equal("/tmp/img-orphan.png", batchRes.OrphanedImagePaths[0]);

            Assert.Equal(1, db.GetUnpinnedCount());
            Assert.Equal(2, db.GetTotalCount());

            // ClearUnpinnedWithIds returns remaining unpinned IDs and preserves pinned item
            var clearRes = db.ClearUnpinnedWithIds();
            Assert.Equal(["evt-other-room"], clearRes.DeletedEventIds);
            Assert.Equal(1, clearRes.KeptPinnedCount);
            Assert.Equal(0, db.GetUnpinnedCount());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void P2pSignalCrypto_EncryptDecryptAndTamperRejection_Works()
    {
        var keys = SyncCrypto.DeriveKeys("ClipSync-Test-Vector-Key-2026_v1");
        var wrongKeys = SyncCrypto.DeriveKeys("wrong-p2p-key-1234567890");
        var nonce = Convert.FromHexString("000102030405060708090a0b");

        var payload = new P2pSignalPayload(
            Kind: P2pSignalPayload.KindCandidate,
            Candidate: "candidate:1 1 UDP 2130706431 2001:db8::1 54321 typ host",
            Mid: "0");

        var msg = SyncCrypto.EncryptP2pSignal(
            keys,
            sessionId: "p2p-sess-01",
            senderId: "win-test-01",
            targetDeviceId: "android-test-01",
            seq: 7,
            payload: payload,
            deterministicNonce: nonce);

        Assert.Equal("p2p_signal", msg.T);
        var decrypted = SyncCrypto.DecryptP2pSignal(keys, msg);
        Assert.Equal(P2pSignalPayload.KindCandidate, decrypted.Kind);
        Assert.Equal(payload.Candidate, decrypted.Candidate);
        Assert.Equal("0", decrypted.Mid);

        // Wrong key or tampered AAD fields must fail
        Assert.ThrowsAny<CryptographicException>(() => SyncCrypto.DecryptP2pSignal(wrongKeys, msg));
        Assert.ThrowsAny<CryptographicException>(() => SyncCrypto.DecryptP2pSignal(keys, msg with { TargetDeviceId = "evil-peer" }));
        Assert.ThrowsAny<CryptographicException>(() => SyncCrypto.DecryptP2pSignal(keys, msg with { Seq = 8 }));
        Assert.ThrowsAny<CryptographicException>(() => SyncCrypto.DecryptP2pSignal(keys, msg with { SessionId = "other-sess" }));
    }

    [Fact]
    public void P2pDataChannelCodec_SplitReassembleStunResolveAndBackCompat_Works()
    {
        // 1. 256 KiB + 128 B binary chunk -> splits into 9 sub-frames of <= 32 KiB
        var bigPayload = RandomNumberGenerator.GetBytes(ProtocolConstants.FileStreamChunkSizeBytes + 128);
        var parts = P2pDataChannelCodec.SplitMessage(P2pFrameType.BinaryFileChunk, 42, bigPayload);
        Assert.Equal(9, parts.Count);
        Assert.All(parts, p => Assert.True(p.Length <= P2pDataChannelCodec.HeaderBytes + P2pDataChannelCodec.MaxPartPayloadBytes));

        var reassembler = new P2pFrameReassembler();
        // Deliver out-of-order + duplicate part 0
        for (var i = parts.Count - 1; i >= 1; i--)
            Assert.Null(reassembler.AddSubFrame(parts[i]));
        Assert.Null(reassembler.AddSubFrame(parts[parts.Count - 1])); // duplicate ignored
        var done = reassembler.AddSubFrame(parts[0]);
        Assert.NotNull(done);
        Assert.Equal(P2pFrameType.BinaryFileChunk, done!.Type);
        Assert.Equal(42u, done.MessageId);
        Assert.Equal(bigPayload, done.Payload);

        // 2. Single-frame control text & keepalive
        var textFrames = P2pDataChannelCodec.SplitText(99, "{\"t\":\"file_ack\",\"ackedChunk\":-1}");
        Assert.Single(textFrames);
        var textDone = reassembler.AddSubFrame(textFrames[0]);
        Assert.NotNull(textDone);
        Assert.Equal("{\"t\":\"file_ack\",\"ackedChunk\":-1}", textDone!.AsUtf8Text());

        var pingFrame = P2pDataChannelCodec.EncodeKeepalive(P2pFrameType.KeepalivePing, 100, 1735100099999L);
        var pingDone = reassembler.AddSubFrame(pingFrame);
        Assert.NotNull(pingDone);
        Assert.Equal(P2pFrameType.KeepalivePing, pingDone!.Type);
        Assert.Equal(1735100099999L, P2pDataChannelCodec.DecodeKeepaliveTimestamp(pingDone.Payload));

        // 3. STUN normalization & priority resolution
        var defaults = P2pDataChannelCodec.ResolveStunServers(null, new Uri("wss://clip.example.com/ws"), 3478);
        Assert.Equal("stun:clip.example.com:3478", defaults[0]);
        Assert.Contains("stun:stun.chat.bilibili.com:3478", defaults);
        Assert.Contains("stun:stun.cloudflare.com:3478", defaults);
        Assert.Contains("stun:stun.nextcloud.com:443", defaults);
        Assert.DoesNotContain("stun:stun.hitv.com:3478", defaults);

        Assert.True(P2pDataChannelCodec.TryParseStunHostPort("stun:clip.example.com:3478", out var parsedHost, out var parsedPort));
        Assert.Equal("clip.example.com", parsedHost);
        Assert.Equal(3478, parsedPort);
        Assert.True(P2pDataChannelCodec.TryParseStunHostPort("stun:[2001:db8::1]:3479", out var ipv6Host, out var ipv6Port));
        Assert.Equal("2001:db8::1", ipv6Host);
        Assert.Equal(3479, ipv6Port);

        var custom = P2pDataChannelCodec.ResolveStunServers("my.stun.local, stun:[2001:db8::1]:3479, bad://ignore", new Uri("wss://clip.example.com/ws"), 3478);
        Assert.Equal(["stun:my.stun.local:3478", "stun:[2001:db8::1]:3479", "stun:clip.example.com:3478"], custom);

        // 4. Backward compatibility: legacy PeerInfo / AuthOkMessage JSON without capabilities or stunPort
        var legacyPeer = ControlMessageParser.Deserialize<PeerInfo>("{\"deviceId\":\"old-1\",\"deviceName\":\"OldPhone\",\"platform\":\"android\"}");
        Assert.False(legacyPeer.SupportsCapability(ProtocolConstants.CapabilityP2pV1));
        var legacyAuthOk = ControlMessageParser.Deserialize<AuthOkMessage>("{\"t\":\"auth_ok\",\"v\":1,\"sessionId\":\"s1\",\"peers\":[]}");
        Assert.Null(legacyAuthOk.StunPort);
    }

    [Fact]
    public async Task StunServerSelector_PrefersRelayPrimaryWithinGraceAndFallsBackWhenBlocked()
    {
        // Verify Binding Request matches libjuice's 40B SOFTWARE("libjuice") + FINGERPRINT wire format.
        var knownTxId = Convert.FromHexString("ccfbc10fd5bfdd21fad4ceee");
        var probePacket = StunServerSelector.BuildBindingRequest(knownTxId);
        Assert.Equal(
            "000100142112a442ccfbc10fd5bfdd21fad4ceee802200086c69626a75696365802800049385ac4e",
            Convert.ToHexString(probePacket).ToLowerInvariant());

        var candidates = new[] { "stun:relay.example.com:3478", "stun:stun.chat.bilibili.com:3478", "stun:stun.cloudflare.com:3478" };

        // 1. Primary (relay) succeeds slightly slower than fallback but within grace -> primary still wins & gets cached.
        var probeCalls = 0;
        var selector = new StunServerSelector(
            probeFunc: async (uri, ct) =>
            {
                Interlocked.Increment(ref probeCalls);
                if (uri == candidates[0])
                {
                    await Task.Delay(80, ct);
                    return true;
                }
                await Task.Delay(15, ct);
                return true;
            },
            primaryGraceMs: 250,
            probeTimeoutMs: 1_000);

        var chosen = await selector.SelectAsync(candidates);
        Assert.Equal([candidates[0]], chosen);
        Assert.Equal([candidates[0]], selector.GetCached(candidates));

        var callsAfterFirst = Volatile.Read(ref probeCalls);
        var cachedAgain = await selector.SelectAsync(candidates);
        Assert.Equal([candidates[0]], cachedAgain);
        Assert.Equal(callsAfterFirst, Volatile.Read(ref probeCalls));

        // 2. Primary firewalled (times out), second dead, third alive -> returns only third after grace window.
        var fallbackSelector = new StunServerSelector(
            probeFunc: async (uri, ct) =>
            {
                if (uri == candidates[0])
                {
                    await Task.Delay(5_000, ct);
                    return false;
                }
                if (uri == candidates[1])
                {
                    return false;
                }
                await Task.Delay(20, ct);
                return true;
            },
            primaryGraceMs: 120,
            probeTimeoutMs: 800);

        var fallbackChosen = await fallbackSelector.SelectAsync(candidates);
        Assert.Equal([candidates[2]], fallbackChosen);
        Assert.Equal([candidates[2]], fallbackSelector.GetCached(candidates));

        // 3. All probes fail -> returns primary deterministically without caching failure.
        var allFailSelector = new StunServerSelector(
            probeFunc: (_, _) => Task.FromResult(false),
            primaryGraceMs: 80,
            probeTimeoutMs: 400);

        var failChosen = await allFailSelector.SelectAsync(candidates);
        Assert.Equal([candidates[0]], failChosen);
        Assert.Null(allFailSelector.GetCached(candidates));
    }

    [Fact]
    public void FileResumeFingerprintAndWireCompat_MatchCrossPlatformVectors()
    {
        var small = new byte[100_000];
        for (var i = 0; i < small.Length; i++) small[i] = (byte)((i * 31 + 17) & 0xFF);
        using var smallMs = new MemoryStream(small);
        var smallFp = FileStreamCodec.ComputeFileFingerprint(smallMs, small.Length);
        Assert.Equal("fbafec83259d936ed81433ea7a9cd5d16a59f43274af461da5f6c2f1943186af", smallFp);

        var large = new byte[600_000];
        for (var i = 0; i < large.Length; i++) large[i] = (byte)((i * 131 + 7) & 0xFF);
        using var largeMs = new MemoryStream(large);
        var largeFp = FileStreamCodec.ComputeFileFingerprint(largeMs, large.Length);
        Assert.Equal("f02bb90072fdfdabc529bfa29506f59d211a0f6d996fef48a00b69dc02af2032", largeFp);

        var resumeKey = FileStreamCodec.ComputeResumeKey("win-dev-01", "archive.zip", 600_000L, 262_144, largeFp);
        Assert.Equal("dc2bfe928805d9ae150c4891b32a9f99", resumeKey);

        // Legacy wire messages without new optional fields deserialize cleanly
        var legacyMeta = ControlMessageParser.Deserialize<FileStreamMeta>(
            """{"transferId":"t1","senderId":"s1","senderName":"PC","ts":1,"fileName":"a.bin","mime":"application/octet-stream","totalBytes":10,"chunkSize":262144,"totalChunks":1}""");
        Assert.Null(legacyMeta.FileFingerprint);

        var legacyAck = ControlMessageParser.Deserialize<FileAckMessage>(
            """{"t":"file_ack","transferId":"t1","senderId":"s1","receiverId":"r1","ackedChunk":3,"accepted":true,"completed":false}""");
        Assert.False(legacyAck.ResumeRequest);

        var legacyCancel = ControlMessageParser.Deserialize<FileCancelMessage>(
            """{"t":"file_cancel","transferId":"t1","senderId":"s1","actorId":"r1","reason":"cancelled"}""");
        Assert.False(legacyCancel.Pause);

        // New pause & resumeRequest fields round-trip cleanly
        var pauseJson = ControlMessageParser.Serialize(FileCancelMessage.Create("t1", "s1", "r1", "s1", "paused", pause: true));
        var parsedPause = ControlMessageParser.Deserialize<FileCancelMessage>(pauseJson);
        Assert.True(parsedPause.Pause);

        var resumeReqJson = ControlMessageParser.Serialize(FileAckMessage.Create("t1", "s1", "r1", 5, accepted: true, completed: false, reason: resumeKey, resumeRequest: true));
        var parsedResumeReq = ControlMessageParser.Deserialize<FileAckMessage>(resumeReqJson);
        Assert.True(parsedResumeReq.ResumeRequest);
        Assert.Equal(resumeKey, parsedResumeReq.Reason);

        // Encrypted FileStreamMeta with fileFingerprint + fresh-nonce resumed chunk stream round-trip
        var keys = SyncCrypto.DeriveKeys("clipsync-resume-e2e-test-key");
        var chunkSize = ProtocolConstants.FileStreamChunkSizeBytes;
        var totalChunks = (large.Length + chunkSize - 1L) / chunkSize;
        var expectedSha = Convert.ToHexString(SHA256.HashData(large)).ToLowerInvariant();

        // Attempt 1 delivers chunks 0 and 1 with wireId1/nonce1
        var nonce1 = SyncCrypto.GenerateStreamBaseNonce();
        var meta1 = new FileStreamMeta("wire-1", "win-dev-01", "PC", 1_700_000_000_000L, "archive.zip", "application/zip", large.Length, chunkSize, totalChunks, largeFp);
        var offer1 = FileOfferMessage.Create("wire-1", "win-dev-01", 1_700_000_000_000L, large.Length, chunkSize, totalChunks,
            Convert.ToBase64String(nonce1), Convert.ToBase64String(SyncCrypto.EncryptFileMeta(keys, nonce1, meta1)));
        var decMeta1 = SyncCrypto.DecryptFileMeta(keys, offer1);
        Assert.Equal(largeFp, decMeta1.FileFingerprint);

        using var partialDisk = new MemoryStream();
        for (long idx = 0; idx < 2; idx++)
        {
            var slice = large.AsSpan((int)(idx * chunkSize), chunkSize);
            var ct = SyncCrypto.EncryptFileChunk(keys, nonce1, "wire-1", "win-dev-01", idx, isFinal: false, slice);
            var pt = SyncCrypto.DecryptFileChunk(keys, nonce1, "wire-1", "win-dev-01", idx, isFinal: false, ct);
            partialDisk.Write(pt);
        }

        // Attempt 2 resumes from chunk 2 with brand-new wireId2/nonce2 and verifies full SHA-256 over prefix + resumed tail
        var nonce2 = SyncCrypto.GenerateStreamBaseNonce();
        Assert.NotEqual(nonce1, nonce2);
        var tailOffset = (int)(2 * chunkSize);
        var tailLen = large.Length - tailOffset;
        var ctTail = SyncCrypto.EncryptFileChunk(keys, nonce2, "wire-2", "win-dev-01", 2, isFinal: true, large.AsSpan(tailOffset, tailLen));
        var ptTail = SyncCrypto.DecryptFileChunk(keys, nonce2, "wire-2", "win-dev-01", 2, isFinal: true, ctTail);
        partialDisk.Write(ptTail);

        var finalBytes = partialDisk.ToArray();
        Assert.Equal(large, finalBytes);
        var actualSha = Convert.ToHexString(SHA256.HashData(finalBytes)).ToLowerInvariant();
        Assert.Equal(expectedSha, actualSha);
    }

    private static string FindRepoFile(string relativePath)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, relativePath);
            if (File.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException($"Could not find {relativePath} above {AppContext.BaseDirectory}");
    }
}
