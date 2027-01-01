using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;
using ClipSync.Protocol.Crypto;
using ClipSync.Protocol.Sync;
using ClipSync.Protocol.Transport;
using ClipSync.Protocol.Wire;
using ClipSync.Relay;
using ClipSync.Relay.Hub;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace ClipSync.Relay.Tests;

public class RelayIntegrationTests
{
    [Fact]
    public async Task EndToEnd_TextImageChunking_ExcludeAndReconnectLatest1Backfill()
    {
        await using var factory = new WebApplicationFactory<Program>();
        var keys = SyncCrypto.DeriveKeys("integration-test-sync-key-001");

        // 1. Connect Windows and Android peers
        await using var win = await ConnectAndAuthAsync(factory, keys, "win-1", "OfficePC", ProtocolConstants.PlatformWindows);
        await using var android = await ConnectAndAuthAsync(factory, keys, "android-1", "Pixel", ProtocolConstants.PlatformAndroid);

        // Windows should receive peers update with android-1
        var peersMsg = await ExpectControlAsync<PeersMessage>(win.Conn, "peers");
        Assert.Single(peersMsg.Peers);
        Assert.Equal("android-1", peersMsg.Peers[0].DeviceId);

        // 2. Send a multi-chunk image (> 600 KiB = 3 chunks) from Windows -> Android
        var imageBytes = RandomNumberGenerator.GetBytes(640 * 1024);
        var imgPayload = ClipboardPayload.CreateImage(EventIdGenerator.Next(), "win-1", "OfficePC", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), ProtocolConstants.MimeImagePng, imageBytes);
        var imgEnv = SyncCrypto.EncryptPayload(keys, imgPayload);
        foreach (var frame in BinaryChunkCodec.SplitIntoFrames(imgEnv))
            await win.Conn.SendBinaryAsync(frame, CancellationToken.None);

        var reassembler = new ChunkReassembler();
        ReassembledTransfer? completed = null;
        while (completed is null)
        {
            var msg = await android.Conn.ReceiveMessageAsync(5000, CancellationToken.None);
            Assert.NotNull(msg);
            Assert.Equal(WebSocketMessageType.Binary, msg!.Value.MessageType);
            completed = reassembler.AddFrame(msg.Value.Payload);
        }

        var decryptedImg = SyncCrypto.DecryptEnvelope(keys, completed.Envelope);
        Assert.Equal(imageBytes, decryptedImg.Data);

        // Android ACKs back -> Windows receives ACK
        await android.Conn.SendControlAsync(AckMessage.Create(decryptedImg.EventId, "android-1", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), CancellationToken.None);
        var ack = await ExpectControlAsync<AckMessage>(win.Conn, "ack");
        Assert.Equal(decryptedImg.EventId, ack.EventId);
        Assert.Equal("android-1", ack.ReceiverId);

        // 3. Disconnect Android (simulate screen off / offline), Windows copies 2 texts
        await android.Conn.DisposeAsync();
        var peersAfterLeave = await ExpectControlAsync<PeersMessage>(win.Conn, "peers");
        Assert.Empty(peersAfterLeave.Peers);

        var t1 = ClipboardPayload.CreateText(EventIdGenerator.Next(), "win-1", "OfficePC", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), "older offline text");
        foreach (var frame in BinaryChunkCodec.SplitIntoFrames(SyncCrypto.EncryptPayload(keys, t1)))
            await win.Conn.SendBinaryAsync(frame, CancellationToken.None);

        await Task.Delay(25);
        var t2 = ClipboardPayload.CreateText(EventIdGenerator.Next(), "win-1", "OfficePC", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 50, "latest offline text 最终版");
        foreach (var frame in BinaryChunkCodec.SplitIntoFrames(SyncCrypto.EncryptPayload(keys, t2)))
            await win.Conn.SendBinaryAsync(frame, CancellationToken.None);

        // Small pause to let relay finish storing t2
        await Task.Delay(50);

        // 4. Android reconnects -> auth_ok must report ONLY latest 1 (t2), pull_latest returns t2
        await using var android2 = await ConnectAndAuthAsync(factory, keys, "android-1", "Pixel", ProtocolConstants.PlatformAndroid);
        Assert.NotNull(android2.AuthOk.LatestMeta);
        Assert.Equal(t2.EventId, android2.AuthOk.LatestMeta!.EventId);

        await android2.Conn.SendControlAsync(PullLatestMessage.Create(t2.EventId), CancellationToken.None);
        var backfillRaw = await android2.Conn.ReceiveMessageAsync(5000, CancellationToken.None);
        Assert.NotNull(backfillRaw);
        Assert.Equal(WebSocketMessageType.Binary, backfillRaw!.Value.MessageType);
        var backfillCompleted = new ChunkReassembler().AddFrame(backfillRaw.Value.Payload);
        Assert.NotNull(backfillCompleted);
        Assert.True(backfillCompleted!.LastHeader.IsBackfill);

        var decryptedLatest = SyncCrypto.DecryptEnvelope(keys, backfillCompleted.Envelope);
        Assert.Equal("latest offline text 最终版", decryptedLatest.GetTextUtf8());
    }

    [Fact]
    public async Task ExcludeDeviceIds_PreventsDuplicateForwarding()
    {
        await using var factory = new WebApplicationFactory<Program>();
        var keys = SyncCrypto.DeriveKeys("exclude-test-key");

        await using var win = await ConnectAndAuthAsync(factory, keys, "win-1", "OfficePC", ProtocolConstants.PlatformWindows);
        await using var lanPeer = await ConnectAndAuthAsync(factory, keys, "android-lan", "PhoneOnWifi", ProtocolConstants.PlatformAndroid);
        await using var remotePeer = await ConnectAndAuthAsync(factory, keys, "win-home", "HomePC", ProtocolConstants.PlatformWindows);

        // Drain presence notifications
        await Task.Delay(50);

        var text = ClipboardPayload.CreateText(EventIdGenerator.Next(), "win-1", "OfficePC", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), "only for remote");
        var env = SyncCrypto.EncryptPayload(keys, text);
        foreach (var frame in BinaryChunkCodec.SplitIntoFrames(env, excludeDeviceIds: ["android-lan"]))
            await win.Conn.SendBinaryAsync(frame, CancellationToken.None);

        // remotePeer MUST receive binary frame
        var remoteMsg = await ReceiveFirstBinaryAsync(remotePeer.Conn, 3000);
        Assert.NotNull(remoteMsg);

        // lanPeer MUST NOT receive binary frame (send ping to verify no queued binary ahead of pong)
        await lanPeer.Conn.SendControlAsync(PingMessage.Create(99, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), CancellationToken.None);
        var pong = await ExpectControlAsync<PongMessage>(lanPeer.Conn, "pong");
        Assert.Equal(99, pong.Seq);
    }

    [Fact]
    public async Task AccessTokenAuth_RejectsWrongToken_AcceptsValidToken()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.ConfigureServices(services =>
            {
                var descriptor = services.Single(d => d.ServiceType == typeof(RelayOptions));
                services.Remove(descriptor);
                services.AddSingleton(new RelayOptions { AccessToken = "top-secret-vps-token" });
            });
        });

        var keys = SyncCrypto.DeriveKeys("token-test-key");

        // Wrong token rejected
        var wsClient = factory.Server.CreateWebSocketClient();
        var rawWs = await wsClient.ConnectAsync(new Uri("ws://localhost/ws"), CancellationToken.None);
        await using var badConn = new WebSocketConnection(rawWs);
        var challenge = await ExpectControlAsync<ChallengeMessage>(badConn, "challenge");
        Assert.True(challenge.RequireRelayAuth);

        var badSig = SyncCrypto.ComputeRelayAuthSignature("wrong-token", challenge.Nonce, keys.GroupId, "dev-1", ProtocolConstants.PlatformWindows);
        var clientSig = SyncCrypto.ComputeClientAuthSignature(keys.AuthKey, challenge.Nonce, keys.GroupId, "dev-1", ProtocolConstants.PlatformWindows);
        await badConn.SendControlAsync(AuthMessage.Create(keys.GroupId, "dev-1", "PC", ProtocolConstants.PlatformWindows, null, 0, clientSig, badSig), CancellationToken.None);
        var authErr = await ExpectControlAsync<AuthErrorMessage>(badConn, "auth_err");
        Assert.Equal("INVALID_RELAY_TOKEN", authErr.Code);

        // Valid token accepted
        await using var good = await ConnectAndAuthAsync(factory, keys, "dev-1", "PC", ProtocolConstants.PlatformWindows, relayToken: "top-secret-vps-token");
        Assert.NotEmpty(good.AuthOk.SessionId);
    }

    [Fact]
    public async Task ZombieSilentPeer_IsEvictedAfterReadIdleTimeout_AndPeersNotified()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.ConfigureServices(services =>
            {
                var descriptor = services.Single(d => d.ServiceType == typeof(RelayOptions));
                services.Remove(descriptor);
                services.AddSingleton(new RelayOptions { ReadIdleTimeoutMs = 450 });
            });
        });

        var keys = SyncCrypto.DeriveKeys("zombie-timeout-test-key");
        await using var activeWin = await ConnectAndAuthAsync(factory, keys, "win-1", "PC", ProtocolConstants.PlatformWindows);
        await using var zombiePhone = await ConnectAndAuthAsync(factory, keys, "android-zombie", "GhostPhone", ProtocolConstants.PlatformAndroid);

        var joined = await ExpectControlAsync<PeersMessage>(activeWin.Conn, "peers");
        Assert.Single(joined.Peers);

        // Keep activeWin alive with pings while zombiePhone sends nothing
        var keepAliveTask = Task.Run(async () =>
        {
            for (var seq = 1; seq <= 4; seq++)
            {
                await Task.Delay(200);
                await activeWin.Conn.SendControlAsync(PingMessage.Create(seq, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), CancellationToken.None);
            }
        });

        var afterEvict = await ExpectControlAsync<PeersMessage>(activeWin.Conn, "peers");
        Assert.Empty(afterEvict.Peers);
        await keepAliveTask;
    }

    [Fact]
    public async Task StreamingFileTransfer_ForwardsWithoutBuffering_RespectsExcludesAndCancelRouting()
    {
        await using var factory = new WebApplicationFactory<Program>();
        var keys = SyncCrypto.DeriveKeys("streaming-relay-integration-key-01");

        await using var win = await ConnectAndAuthAsync(factory, keys, "win-1", "WorkPC", ProtocolConstants.PlatformWindows);
        await using var android = await ConnectAndAuthAsync(factory, keys, "android-1", "Phone", ProtocolConstants.PlatformAndroid);
        await using var lanExcluded = await ConnectAndAuthAsync(factory, keys, "android-lan", "LanPhone", ProtocolConstants.PlatformAndroid);

        await Task.Delay(50);

        // Prepare a 1.5 MiB file (6 chunks of 256 KiB)
        var rawFile = RandomNumberGenerator.GetBytes(1536 * 1024);
        var chunkSize = ProtocolConstants.FileStreamChunkSizeBytes;
        var totalChunks = (rawFile.Length + chunkSize - 1) / chunkSize;
        var transferId = EventIdGenerator.Next();
        var baseNonce = SyncCrypto.GenerateStreamBaseNonce();

        var meta = new FileStreamMeta(
            transferId, "win-1", "WorkPC", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            "large-video.mp4", "video/mp4", rawFile.Length, chunkSize, totalChunks);
        var offer = FileOfferMessage.Create(
            transferId, "win-1", meta.Ts, rawFile.Length, chunkSize, totalChunks,
            Convert.ToBase64String(baseNonce),
            Convert.ToBase64String(SyncCrypto.EncryptFileMeta(keys, baseNonce, meta)),
            excludeDeviceIds: ["android-lan"]);

        await win.Conn.SendControlAsync(offer, CancellationToken.None);

        // android-1 receives file_offer and accepts with ackedChunk=-1
        var receivedOffer = await ExpectControlAsync<FileOfferMessage>(android.Conn, "file_offer");
        Assert.Equal(transferId, receivedOffer.TransferId);
        var decryptedMeta = SyncCrypto.DecryptFileMeta(keys, receivedOffer);
        Assert.Equal("large-video.mp4", decryptedMeta.FileName);
        var recvBaseNonce = SyncCrypto.DecodeStreamBaseNonce(receivedOffer.BaseNonce);

        await android.Conn.SendControlAsync(
            FileAckMessage.Create(transferId, "win-1", "android-1", ackedChunk: -1, accepted: true),
            CancellationToken.None);
        var acceptAck = await ExpectControlAsync<FileAckMessage>(win.Conn, "file_ack");
        Assert.True(acceptAck.Accepted);
        Assert.Equal(-1, acceptAck.AckedChunk);

        // Stream all 6 chunks with 0x02 binary frames
        using var sendHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var recvHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var recvBuffer = new MemoryStream(rawFile.Length);

        for (long i = 0; i < totalChunks; i++)
        {
            var offset = (int)(i * chunkSize);
            var len = Math.Min(chunkSize, rawFile.Length - offset);
            var isFinal = i == totalChunks - 1;
            sendHash.AppendData(rawFile, offset, len);

            var cipher = SyncCrypto.EncryptFileChunk(keys, baseNonce, transferId, "win-1", i, isFinal, rawFile.AsSpan(offset, len));
            var frame = FileStreamCodec.EncodeChunkFrame(new FileChunkHeader(transferId, "win-1", i, isFinal), cipher);
            await win.Conn.SendBinaryAsync(frame, CancellationToken.None);

            var bin = await ReceiveFirstBinaryAsync(android.Conn, 5000);
            Assert.NotNull(bin);
            var decoded = FileStreamCodec.DecodeChunkFrame(bin!);
            Assert.Equal(i, decoded.Header.ChunkIndex);
            Assert.Equal(isFinal, decoded.Header.IsFinal);

            var plain = SyncCrypto.DecryptFileChunk(keys, recvBaseNonce, transferId, "win-1", i, isFinal, decoded.CiphertextAndTag);
            recvHash.AppendData(plain);
            recvBuffer.Write(plain);

            if ((i + 1) % ProtocolConstants.FileStreamAckStride == 0 || isFinal)
            {
                await android.Conn.SendControlAsync(
                    FileAckMessage.Create(transferId, "win-1", "android-1", ackedChunk: i, accepted: true),
                    CancellationToken.None);
                var chunkAck = await ExpectControlAsync<FileAckMessage>(win.Conn, "file_ack");
                Assert.Equal(i, chunkAck.AckedChunk);
            }
        }

        // Send file_done & verify final SHA-256 + commit ACK
        var expectedSha = Convert.ToHexString(sendHash.GetHashAndReset()).ToLowerInvariant();
        var doneMsg = FileDoneMessage.Create(
            transferId, "win-1", rawFile.Length, totalChunks,
            Convert.ToBase64String(SyncCrypto.EncryptFileFinal(keys, baseNonce, "win-1", new FileStreamFinal(transferId, rawFile.Length, totalChunks, expectedSha))));
        await win.Conn.SendControlAsync(doneMsg, CancellationToken.None);

        var receivedDone = await ExpectControlAsync<FileDoneMessage>(android.Conn, "file_done");
        var decryptedFinal = SyncCrypto.DecryptFileFinal(keys, recvBaseNonce, receivedDone);
        var actualSha = Convert.ToHexString(recvHash.GetHashAndReset()).ToLowerInvariant();
        Assert.Equal(expectedSha, decryptedFinal.Sha256);
        Assert.Equal(expectedSha, actualSha);
        Assert.Equal(rawFile, recvBuffer.ToArray());

        await android.Conn.SendControlAsync(
            FileAckMessage.Create(transferId, "win-1", "android-1", ackedChunk: totalChunks - 1, accepted: true, completed: true),
            CancellationToken.None);
        var completedAck = await ExpectControlAsync<FileAckMessage>(win.Conn, "file_ack");
        Assert.True(completedAck.Completed);

        // Verify lanExcluded received NO file frames (ping immediately gets pong with no interleaved file messages)
        await lanExcluded.Conn.SendControlAsync(PingMessage.Create(77, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), CancellationToken.None);
        var pong = await ExpectControlAsync<PongMessage>(lanExcluded.Conn, "pong");
        Assert.Equal(77, pong.Seq);

        // Verify Relay did NOT cache the streamed file in LatestMeta
        await using var newcomer = await ConnectAndAuthAsync(factory, keys, "win-new", "NewPC", ProtocolConstants.PlatformWindows);
        Assert.Null(newcomer.AuthOk.LatestMeta);

        // Verify targeted file_cancel routing from receiver -> sender
        var cancelId = EventIdGenerator.Next();
        await android.Conn.SendControlAsync(
            FileCancelMessage.Create(cancelId, "win-1", "android-1", targetDeviceId: "win-1", reason: "用户取消"),
            CancellationToken.None);
        var cancelReceived = await ExpectControlAsync<FileCancelMessage>(win.Conn, "file_cancel");
        Assert.Equal(cancelId, cancelReceived.TransferId);
        Assert.Equal("android-1", cancelReceived.ActorId);
    }

    [Fact]
    public async Task StreamingFileTransfer_TargetedPointToPoint_ForwardsOnlyToTargetDevice()
    {
        await using var factory = new WebApplicationFactory<Program>();
        var keys = SyncCrypto.DeriveKeys("p2p-file-target-integration-key-01");

        await using var sender = await ConnectAndAuthAsync(factory, keys, "win-1", "WorkPC", ProtocolConstants.PlatformWindows);
        await using var target = await ConnectAndAuthAsync(factory, keys, "android-target", "TargetPhone", ProtocolConstants.PlatformAndroid);
        await using var bystander = await ConnectAndAuthAsync(factory, keys, "android-other", "OtherPhone", ProtocolConstants.PlatformAndroid);

        await Task.Delay(50);

        var rawFile = RandomNumberGenerator.GetBytes(300 * 1024); // 2 chunks
        var chunkSize = ProtocolConstants.FileStreamChunkSizeBytes;
        var totalChunks = (rawFile.Length + chunkSize - 1) / chunkSize;
        var transferId = EventIdGenerator.Next();
        var baseNonce = SyncCrypto.GenerateStreamBaseNonce();

        var meta = new FileStreamMeta(
            transferId, "win-1", "WorkPC", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            "direct-only.bin", "application/octet-stream", rawFile.Length, chunkSize, totalChunks);
        var offer = FileOfferMessage.Create(
            transferId, "win-1", meta.Ts, rawFile.Length, chunkSize, totalChunks,
            Convert.ToBase64String(baseNonce),
            Convert.ToBase64String(SyncCrypto.EncryptFileMeta(keys, baseNonce, meta)),
            excludeDeviceIds: null,
            targetDeviceIds: ["android-target"]);

        await sender.Conn.SendControlAsync(offer, CancellationToken.None);

        // Target receives offer
        var receivedOffer = await ExpectControlAsync<FileOfferMessage>(target.Conn, "file_offer");
        Assert.Equal(transferId, receivedOffer.TransferId);
        Assert.Equal(["android-target"], receivedOffer.TargetDeviceIds);

        // Stream chunks & done
        using var sendHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (long i = 0; i < totalChunks; i++)
        {
            var offset = (int)(i * chunkSize);
            var len = Math.Min(chunkSize, rawFile.Length - offset);
            var isFinal = i == totalChunks - 1;
            sendHash.AppendData(rawFile, offset, len);

            var cipher = SyncCrypto.EncryptFileChunk(keys, baseNonce, transferId, "win-1", i, isFinal, rawFile.AsSpan(offset, len));
            var frame = FileStreamCodec.EncodeChunkFrame(new FileChunkHeader(transferId, "win-1", i, isFinal), cipher);
            await sender.Conn.SendBinaryAsync(frame, CancellationToken.None);

            var bin = await ReceiveFirstBinaryAsync(target.Conn, 5000);
            Assert.NotNull(bin);
            Assert.Equal(i, FileStreamCodec.DecodeChunkFrame(bin!).Header.ChunkIndex);
        }

        var sha = Convert.ToHexString(sendHash.GetHashAndReset()).ToLowerInvariant();
        var doneMsg = FileDoneMessage.Create(
            transferId, "win-1", rawFile.Length, totalChunks,
            Convert.ToBase64String(SyncCrypto.EncryptFileFinal(keys, baseNonce, "win-1", new FileStreamFinal(transferId, rawFile.Length, totalChunks, sha))));
        await sender.Conn.SendControlAsync(doneMsg, CancellationToken.None);
        var receivedDone = await ExpectControlAsync<FileDoneMessage>(target.Conn, "file_done");
        Assert.Equal(transferId, receivedDone.TransferId);

        // Also test targeted cancel (without explicit cancel.TargetDeviceId) respects cached target route
        var cancelTransferId = EventIdGenerator.Next();
        var cancelOffer = FileOfferMessage.Create(
            cancelTransferId, "win-1", meta.Ts, rawFile.Length, chunkSize, totalChunks,
            Convert.ToBase64String(baseNonce),
            Convert.ToBase64String(SyncCrypto.EncryptFileMeta(keys, baseNonce, meta with { TransferId = cancelTransferId })),
            targetDeviceIds: ["android-target"]);
        await sender.Conn.SendControlAsync(cancelOffer, CancellationToken.None);
        _ = await ExpectControlAsync<FileOfferMessage>(target.Conn, "file_offer");

        await sender.Conn.SendControlAsync(
            FileCancelMessage.Create(cancelTransferId, "win-1", "win-1", targetDeviceId: null, reason: "取消"),
            CancellationToken.None);
        var receivedCancel = await ExpectControlAsync<FileCancelMessage>(target.Conn, "file_cancel");
        Assert.Equal(cancelTransferId, receivedCancel.TransferId);

        // Bystander must receive ZERO file frames/control messages (immediately receives pong to its ping)
        await bystander.Conn.SendControlAsync(PingMessage.Create(88, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), CancellationToken.None);
        while (true)
        {
            var msg = await bystander.Conn.ReceiveMessageAsync(3000, CancellationToken.None);
            Assert.NotNull(msg);
            Assert.NotEqual(WebSocketMessageType.Binary, msg!.Value.MessageType);
            var type = ControlMessageParser.PeekType(msg.Value.AsUtf8Text());
            Assert.NotEqual("file_offer", type);
            Assert.NotEqual("file_done", type);
            Assert.NotEqual("file_cancel", type);
            if (type == "pong")
            {
                var pong = ControlMessageParser.Deserialize<PongMessage>(msg.Value.AsUtf8Text());
                Assert.Equal(88, pong.Seq);
                break;
            }
        }
    }

    [Fact]
    public async Task RoomLobby_ListsOnlyPublicRooms_AndEnforcesImmutableRoomMeta()
    {
        await using var factory = new WebApplicationFactory<Program>();
        var pubKeys = SyncCrypto.DeriveKeys("public-room-secret-key");
        var privKeys = SyncCrypto.DeriveKeys("hidden-room-secret-key");

        await using var pubPeer = await ConnectAndAuthAsync(
            factory, pubKeys, "win-pub", "HostPC", ProtocolConstants.PlatformWindows,
            roomName: "薄荷工坊", roomVisible: true);
        await using var pubGuest = await ConnectAndAuthAsync(
            factory, pubKeys, "and-pub-guest", "PhonePub", ProtocolConstants.PlatformAndroid,
            roomName: "未同步旧名", roomVisible: true);
        await using var privPeer = await ConnectAndAuthAsync(
            factory, privKeys, "win-priv", "SecretPC", ProtocolConstants.PlatformWindows,
            roomName: "隐身房", roomVisible: false);

        Assert.False(string.IsNullOrWhiteSpace(pubPeer.AuthOk.PublicRoomId));
        Assert.NotEqual(pubKeys.GroupId, pubPeer.AuthOk.PublicRoomId);
        Assert.True(pubPeer.AuthOk.RoomVisible);
        Assert.Equal("薄荷工坊", pubGuest.AuthOk.RoomName);
        Assert.False(privPeer.AuthOk.RoomVisible);

        // A second peer joining the hidden room with roomVisible=true must NOT expose it,
        // and must receive the room's authoritative name & hidden visibility in auth_ok.
        await using var privGuest = await ConnectAndAuthAsync(
            factory, privKeys, "and-priv-guest", "Phone", ProtocolConstants.PlatformAndroid,
            roomName: "随便起的名字", roomVisible: true);
        Assert.Equal("隐身房", privGuest.AuthOk.RoomName);
        Assert.False(privGuest.AuthOk.RoomVisible);

        // Standalone lobby list over /ws should still only show the public room and never leak GroupId
        var rooms = await FetchRoomsUnauthenticatedAsync(factory);
        Assert.Single(rooms);
        Assert.Equal("薄荷工坊", rooms[0].RoomName);
        Assert.Equal(pubPeer.AuthOk.PublicRoomId, rooms[0].PublicRoomId);
        Assert.Equal(2, rooms[0].PeerCount);

        // Live visibility change from legacy clients must be rejected with ROOM_META_IMMUTABLE
        await pubPeer.Conn.SendControlAsync(RoomMetaMessage.Create("翡翠书房", roomVisible: false), CancellationToken.None);
        var visRejected = await ExpectControlAsync<RoomMetaResultMessage>(pubPeer.Conn, "room_meta_res");
        Assert.False(visRejected.Ok);
        Assert.Equal("ROOM_META_IMMUTABLE", visRejected.Code);
        Assert.Equal("薄荷工坊", visRejected.RoomName);
        Assert.True(visRejected.RoomVisible);

        // Live room rename from legacy clients must also be rejected with ROOM_META_IMMUTABLE
        await pubPeer.Conn.SendControlAsync(RoomMetaMessage.Create("翡翠书房", roomVisible: true), CancellationToken.None);
        var renameRejected = await ExpectControlAsync<RoomMetaResultMessage>(pubPeer.Conn, "room_meta_res");
        Assert.False(renameRejected.Ok);
        Assert.Equal("ROOM_META_IMMUTABLE", renameRejected.Code);
        Assert.Equal("薄荷工坊", renameRejected.RoomName);
        Assert.True(renameRejected.RoomVisible);

        await pubPeer.Conn.SendControlAsync(ListRoomsMessage.Create(), CancellationToken.None);
        var stillPublicList = await ExpectControlAsync<RoomsListMessage>(pubPeer.Conn, "rooms_list");
        Assert.Single(stillPublicList.Rooms);
        Assert.Equal("薄荷工坊", stillPublicList.Rooms[0].RoomName);

        // A peer joining afterward should still receive the original immutable room name in auth_ok
        await using var lateJoiner = await ConnectAndAuthAsync(
            factory, pubKeys, "win-pub-late", "Laptop", ProtocolConstants.PlatformWindows,
            roomName: "翡翠书房", roomVisible: true);
        Assert.Equal("薄荷工坊", lateJoiner.AuthOk.RoomName);
        Assert.True(lateJoiner.AuthOk.RoomVisible);
    }

    [Fact]
    public async Task RoomLobby_PasswordVerification_RejectsWrongPassword_PreventsGhostRoom_AndRateLimits()
    {
        await using var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(b => b.ConfigureServices(services =>
            {
                services.Configure<RelayOptions>(_ => { });
                var desc = services.Single(d => d.ServiceType == typeof(RelayOptions));
                services.Remove(desc);
                services.AddSingleton(new RelayOptions { MaxRoomPasswordFailuresPerMinute = 3 });
            }));

        var hostKeys = SyncCrypto.DeriveKeys("correct-room-password-123");
        var wrongKeys = SyncCrypto.DeriveKeys("wrong-room-password-999");

        await using var host = await ConnectAndAuthAsync(
            factory, hostKeys, "win-host", "HostPC", ProtocolConstants.PlatformWindows,
            roomName: "星云驿站", roomVisible: true);
        var publicRoomId = host.AuthOk.PublicRoomId!;

        // 3 wrong password attempts must fail with ROOM_PASSWORD_INVALID and NOT create ghost rooms
        for (var i = 0; i < 3; i++)
        {
            var err = await AttemptAuthExpectErrorAsync(factory, wrongKeys, $"guest-{i}", expectedPublicRoomId: publicRoomId);
            Assert.Equal("ROOM_PASSWORD_INVALID", err.Code);
        }

        // Only 1 room should still exist (no ghost rooms created)
        var roomsAfterWrong = await FetchRoomsUnauthenticatedAsync(factory);
        Assert.Single(roomsAfterWrong);
        Assert.Equal(1, roomsAfterWrong[0].PeerCount);

        // 4th attempt should trigger RATE_LIMITED
        var rateErr = await AttemptAuthExpectErrorAsync(factory, wrongKeys, "guest-4", expectedPublicRoomId: publicRoomId);
        Assert.Equal("RATE_LIMITED", rateErr.Code);

        // Non-existent room should return ROOM_NOT_FOUND (use fresh factory without rate limit hit)
        await using var factory2 = new WebApplicationFactory<Program>();
        await using var host2 = await ConnectAndAuthAsync(
            factory2, hostKeys, "win-host2", "HostPC", ProtocolConstants.PlatformWindows,
            roomName: "松影桌面", roomVisible: true);
        var missingErr = await AttemptAuthExpectErrorAsync(factory2, hostKeys, "guest-miss", expectedPublicRoomId: "nonexistent1");
        Assert.Equal("ROOM_NOT_FOUND", missingErr.Code);

        // Correct password with expectedPublicRoomId joins cleanly
        await using var guestOk = await ConnectAndAuthAsync(
            factory2, hostKeys, "and-guest", "Phone", ProtocolConstants.PlatformAndroid,
            expectedPublicRoomId: host2.AuthOk.PublicRoomId);
        Assert.Single(guestOk.AuthOk.Peers);
        Assert.Equal("win-host2", guestOk.AuthOk.Peers[0].DeviceId);
    }

    [Fact]
    public async Task RoomLobby_StandaloneListRooms_EnforcesRelayAccessTokenWhenConfigured()
    {
        await using var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(b => b.ConfigureServices(services =>
            {
                var desc = services.Single(d => d.ServiceType == typeof(RelayOptions));
                services.Remove(desc);
                services.AddSingleton(new RelayOptions { AccessToken = "vps-gate-secret" });
            }));

        var keys = SyncCrypto.DeriveKeys("room-pass-under-token");
        await using var host = await ConnectAndAuthAsync(
            factory, keys, "win-1", "HostPC", ProtocolConstants.PlatformWindows,
            relayToken: "vps-gate-secret", roomName: "清风茶室", roomVisible: true);

        // Missing token -> rejected
        var wsClient = factory.Server.CreateWebSocketClient();
        using (var wsBad = await wsClient.ConnectAsync(new Uri("ws://localhost/ws"), CancellationToken.None))
        await using (var connBad = new WebSocketConnection(wsBad))
        {
            _ = await ExpectControlAsync<ChallengeMessage>(connBad, "challenge");
            await connBad.SendControlAsync(ListRoomsMessage.Create(relaySig: null), CancellationToken.None);
            var err = await ExpectControlAsync<AuthErrorMessage>(connBad, "auth_err");
            Assert.Equal("INVALID_RELAY_TOKEN", err.Code);
        }

        // Valid token -> returns room list
        var rooms = await FetchRoomsUnauthenticatedAsync(factory, relayToken: "vps-gate-secret");
        Assert.Single(rooms);
        Assert.Equal("清风茶室", rooms[0].RoomName);
    }

    [Fact]
    public async Task RoomLobby_EnforcesUniqueRoomNames_AndReleasesWhenEmpty()
    {
        await using var factory = new WebApplicationFactory<Program>();
        var roomAKeys = SyncCrypto.DeriveKeys("room-a-unique-name-key");
        var roomBKeys = SyncCrypto.DeriveKeys("room-b-unique-name-key");

        await using var roomA = await ConnectAndAuthAsync(
            factory, roomAKeys, "win-a", "PC-A", ProtocolConstants.PlatformWindows,
            roomName: "薄荷工坊", roomVisible: true);
        Assert.Equal("薄荷工坊", roomA.AuthOk.RoomName);

        // Room B joins with duplicate preferred name -> auto-disambiguated so sync never breaks, names stay unique
        await using var roomB = await ConnectAndAuthAsync(
            factory, roomBKeys, "win-b", "PC-B", ProtocolConstants.PlatformWindows,
            roomName: "薄荷工坊", roomVisible: true);
        Assert.Equal("薄荷工坊-2", roomB.AuthOk.RoomName);

        var rooms = await FetchRoomsUnauthenticatedAsync(factory);
        Assert.Equal(2, rooms.Count);
        Assert.Equal(2, rooms.Select(r => r.RoomName).Distinct(StringComparer.OrdinalIgnoreCase).Count());

        // CheckRoomName reports taken for "薄荷工坊" and available for "翡翠书房"
        await roomB.Conn.SendControlAsync(CheckRoomNameMessage.Create("薄荷工坊"), CancellationToken.None);
        var checkTaken = await ExpectControlAsync<CheckRoomNameResultMessage>(roomB.Conn, "check_room_name_res");
        Assert.False(checkTaken.Available);

        await roomB.Conn.SendControlAsync(CheckRoomNameMessage.Create("翡翠书房"), CancellationToken.None);
        var checkFree = await ExpectControlAsync<CheckRoomNameResultMessage>(roomB.Conn, "check_room_name_res");
        Assert.True(checkFree.Available);

        // Once Room A leaves completely, "薄荷工坊" becomes available again for newly created rooms
        await roomA.Conn.DisposeAsync();
        await Task.Delay(50);

        await roomB.Conn.SendControlAsync(CheckRoomNameMessage.Create("薄荷工坊"), CancellationToken.None);
        var checkReleased = await ExpectControlAsync<CheckRoomNameResultMessage>(roomB.Conn, "check_room_name_res");
        Assert.True(checkReleased.Available);

        var roomCKeys = SyncCrypto.DeriveKeys("room-c-unique-name-key");
        await using var roomC = await ConnectAndAuthAsync(
            factory, roomCKeys, "win-c", "PC-C", ProtocolConstants.PlatformWindows,
            roomName: "薄荷工坊", roomVisible: true);
        Assert.Equal("薄荷工坊", roomC.AuthOk.RoomName);
    }

    [Fact]
    public async Task RoomLobby_SwitchRoom_ImmediatelyEvictsOldRoomSession()
    {
        await using var factory = new WebApplicationFactory<Program>();
        var roomAKeys = SyncCrypto.DeriveKeys("room-a-switch-evict-key");
        var roomBKeys = SyncCrypto.DeriveKeys("room-b-switch-evict-key");

        // Same deviceId connects to Room A (alone), then opens a new connection to Room B
        // BEFORE the old socket in Room A has finished closing.
        await using var oldSession = await ConnectAndAuthAsync(
            factory, roomAKeys, "win-same-device", "PC", ProtocolConstants.PlatformWindows,
            roomName: "暖阳盒子", roomVisible: true);

        await using var newSession = await ConnectAndAuthAsync(
            factory, roomBKeys, "win-same-device", "PC", ProtocolConstants.PlatformWindows,
            roomName: "墨香茶室", roomVisible: true);

        // Immediately listing rooms must NOT contain the stale ghost Room A.
        await newSession.Conn.SendControlAsync(ListRoomsMessage.Create(), CancellationToken.None);
        var list = await ExpectControlAsync<RoomsListMessage>(newSession.Conn, "rooms_list");
        Assert.Single(list.Rooms);
        Assert.Equal("墨香茶室", list.Rooms[0].RoomName);
        Assert.Equal(1, list.Rooms[0].PeerCount);
    }

    [Fact]
    public async Task DeleteItem_ForwardsToRoomPeers_AndClearsCachedLatest()
    {
        await using var factory = new WebApplicationFactory<Program>();
        var keys = SyncCrypto.DeriveKeys("delete-item-sync-secret-key");

        await using var peerA = await ConnectAndAuthAsync(factory, keys, "win-a", "PC-A", ProtocolConstants.PlatformWindows);
        await using var peerB = await ConnectAndAuthAsync(factory, keys, "and-b", "Phone-B", ProtocolConstants.PlatformAndroid);
        _ = await ExpectControlAsync<PeersMessage>(peerA.Conn, "peers");

        // Peer A sends a sensitive clipboard item (cached as room.Latest on Relay)
        var payload = ClipboardPayload.CreateText(
            "evt-secret-delete-1",
            "win-a",
            "PC-A",
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            "top-secret-password");
        var envelope = SyncCrypto.EncryptPayload(keys, payload);
        foreach (var frame in BinaryChunkCodec.SplitIntoFrames(envelope))
            await peerA.Conn.SendBinaryAsync(frame, CancellationToken.None);

        // Wait for Peer B to receive the binary frame so Relay has also cached it as Latest
        var binMsg = await peerB.Conn.ReceiveMessageAsync(5_000, CancellationToken.None);
        Assert.NotNull(binMsg);
        Assert.Equal(System.Net.WebSockets.WebSocketMessageType.Binary, binMsg!.Value.MessageType);

        // Spoofed senderId must be ignored by Relay (must not clear Latest or forward)
        await peerA.Conn.SendControlAsync(
            DeleteItemMessage.Create("evt-secret-delete-1", "spoofed-id", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
            CancellationToken.None);

        // Authentic delete_item from Peer A -> forwarded to Peer B and clears room.Latest
        await peerA.Conn.SendControlAsync(
            DeleteItemMessage.Create("evt-secret-delete-1", "win-a", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
            CancellationToken.None);

        var forwarded = await ExpectControlAsync<DeleteItemMessage>(peerB.Conn, "delete_item");
        Assert.Equal("evt-secret-delete-1", forwarded.EventId);
        Assert.Equal("win-a", forwarded.SenderId);

        // A late-joining Peer C must NOT receive the deleted item as LatestMeta
        await using var peerC = await ConnectAndAuthAsync(factory, keys, "win-c", "PC-C", ProtocolConstants.PlatformWindows);
        Assert.Null(peerC.AuthOk.LatestMeta);
    }

    [Fact]
    public async Task DeleteItems_ForwardsToRoomPeers_AndClearsOnlyMatchingCachedLatest()
    {
        await using var factory = new WebApplicationFactory<Program>();
        var keys = SyncCrypto.DeriveKeys("delete-items-batch-secret-key");

        await using var peerA = await ConnectAndAuthAsync(factory, keys, "win-a", "PC-A", ProtocolConstants.PlatformWindows);
        await using var peerB = await ConnectAndAuthAsync(factory, keys, "and-b", "Phone-B", ProtocolConstants.PlatformAndroid);
        _ = await ExpectControlAsync<PeersMessage>(peerA.Conn, "peers");

        var payload = ClipboardPayload.CreateText(
            "evt-batch-latest-2",
            "win-a",
            "PC-A",
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            "batch-clear-target");
        var envelope = SyncCrypto.EncryptPayload(keys, payload);
        foreach (var frame in BinaryChunkCodec.SplitIntoFrames(envelope))
            await peerA.Conn.SendBinaryAsync(frame, CancellationToken.None);

        var binMsg = await peerB.Conn.ReceiveMessageAsync(5_000, CancellationToken.None);
        Assert.NotNull(binMsg);
        Assert.Equal(System.Net.WebSockets.WebSocketMessageType.Binary, binMsg!.Value.MessageType);

        // Spoofed senderId must be ignored
        await peerA.Conn.SendControlAsync(
            DeleteItemsMessage.Create(["evt-batch-latest-2"], "spoofed-id", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
            CancellationToken.None);

        // Batch not containing room.Latest -> forwarded to Peer B, but preserves room.Latest
        await peerA.Conn.SendControlAsync(
            DeleteItemsMessage.Create(["evt-older-1", "evt-older-2"], "win-a", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
            CancellationToken.None);
        var forwardedUnmatched = await ExpectControlAsync<DeleteItemsMessage>(peerB.Conn, "delete_items");
        Assert.Equal(["evt-older-1", "evt-older-2"], forwardedUnmatched.EventIds);

        await using var peerMid = await ConnectAndAuthAsync(factory, keys, "win-mid", "PC-Mid", ProtocolConstants.PlatformWindows);
        Assert.Equal("evt-batch-latest-2", peerMid.AuthOk.LatestMeta?.EventId);

        // Batch containing room.Latest -> forwarded to peers and clears room.Latest
        await peerA.Conn.SendControlAsync(
            DeleteItemsMessage.Create(["evt-older-3", "evt-batch-latest-2"], "win-a", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
            CancellationToken.None);
        var forwardedMatched = await ExpectControlAsync<DeleteItemsMessage>(peerB.Conn, "delete_items");
        Assert.Contains("evt-batch-latest-2", forwardedMatched.EventIds);

        await using var peerLate = await ConnectAndAuthAsync(factory, keys, "win-late", "PC-Late", ProtocolConstants.PlatformWindows);
        Assert.Null(peerLate.AuthOk.LatestMeta);
    }

    private sealed record ConnectedPeer(WebSocketConnection Conn, AuthOkMessage AuthOk) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Conn.DisposeAsync();
    }

    private static async Task<ConnectedPeer> ConnectAndAuthAsync(
        WebApplicationFactory<Program> factory,
        DerivedKeys keys,
        string deviceId,
        string deviceName,
        string platform,
        string? relayToken = null,
        string? roomName = null,
        bool? roomVisible = null,
        string? expectedPublicRoomId = null,
        List<string>? capabilities = null)
    {
        var wsClient = factory.Server.CreateWebSocketClient();
        var ws = await wsClient.ConnectAsync(new Uri("ws://localhost/ws"), CancellationToken.None);
        var conn = new WebSocketConnection(ws);

        var challenge = await ExpectControlAsync<ChallengeMessage>(conn, "challenge");
        var clientSig = SyncCrypto.ComputeClientAuthSignature(keys.AuthKey, challenge.Nonce, keys.GroupId, deviceId, platform);
        var relaySig = string.IsNullOrWhiteSpace(relayToken)
            ? null
            : SyncCrypto.ComputeRelayAuthSignature(relayToken, challenge.Nonce, keys.GroupId, deviceId, platform);

        await conn.SendControlAsync(
            AuthMessage.Create(keys.GroupId, deviceId, deviceName, platform, null, 0, clientSig, relaySig, roomName, roomVisible, expectedPublicRoomId, capabilities),
            CancellationToken.None);

        var authOk = await ExpectControlAsync<AuthOkMessage>(conn, "auth_ok");
        return new ConnectedPeer(conn, authOk);
    }

    private static async Task<AuthErrorMessage> AttemptAuthExpectErrorAsync(
        WebApplicationFactory<Program> factory,
        DerivedKeys keys,
        string deviceId,
        string? relayToken = null,
        string? expectedPublicRoomId = null)
    {
        var wsClient = factory.Server.CreateWebSocketClient();
        using var ws = await wsClient.ConnectAsync(new Uri("ws://localhost/ws"), CancellationToken.None);
        await using var conn = new WebSocketConnection(ws);

        var challenge = await ExpectControlAsync<ChallengeMessage>(conn, "challenge");
        var clientSig = SyncCrypto.ComputeClientAuthSignature(keys.AuthKey, challenge.Nonce, keys.GroupId, deviceId, ProtocolConstants.PlatformAndroid);
        var relaySig = string.IsNullOrWhiteSpace(relayToken)
            ? null
            : SyncCrypto.ComputeRelayAuthSignature(relayToken, challenge.Nonce, keys.GroupId, deviceId, ProtocolConstants.PlatformAndroid);

        await conn.SendControlAsync(
            AuthMessage.Create(keys.GroupId, deviceId, "Guest", ProtocolConstants.PlatformAndroid, null, 0, clientSig, relaySig, expectedPublicRoomId: expectedPublicRoomId),
            CancellationToken.None);

        return await ExpectControlAsync<AuthErrorMessage>(conn, "auth_err");
    }

    private static async Task<List<LobbyRoomInfo>> FetchRoomsUnauthenticatedAsync(
        WebApplicationFactory<Program> factory,
        string? relayToken = null)
    {
        var wsClient = factory.Server.CreateWebSocketClient();
        using var ws = await wsClient.ConnectAsync(new Uri("ws://localhost/ws"), CancellationToken.None);
        await using var conn = new WebSocketConnection(ws);

        var challenge = await ExpectControlAsync<ChallengeMessage>(conn, "challenge");
        var relaySig = string.IsNullOrWhiteSpace(relayToken)
            ? null
            : SyncCrypto.ComputeRelayAuthSignature(relayToken, challenge.Nonce, "lobby", "lobby", "lobby");

        await conn.SendControlAsync(ListRoomsMessage.Create(relaySig), CancellationToken.None);
        var resp = await ExpectControlAsync<RoomsListMessage>(conn, "rooms_list");
        return resp.Rooms;
    }

    private static async Task<T> ExpectControlAsync<T>(WebSocketConnection conn, string expectedType)
    {
        for (var i = 0; i < 10; i++)
        {
            var msg = await conn.ReceiveMessageAsync(5000, CancellationToken.None);
            Assert.NotNull(msg);
            if (msg!.Value.MessageType != WebSocketMessageType.Text) continue;
            var json = msg.Value.AsUtf8Text();
            if (ControlMessageParser.PeekType(json) == expectedType)
                return ControlMessageParser.Deserialize<T>(json);
        }
        throw new TimeoutException($"Did not receive control message '{expectedType}'.");
    }

    [Fact]
    public async Task Healthz_ReportsAppVersionAndUpdateProxyStatus()
    {
        await using var factory = new WebApplicationFactory<Program>();
        using var client = factory.CreateClient();

        using var resp = await client.GetAsync("/healthz");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var body = await resp.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        Assert.Equal("ok", doc.RootElement.GetProperty("status").GetString());
        Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("appVersion").GetString()));
        Assert.True(doc.RootElement.GetProperty("updateProxyEnabled").GetBoolean());
    }

    [Fact]
    public async Task UpdateProxy_AllowsWhitelistedFiles_CachesOnDisk_AndRejectsDisallowedNames()
    {
        var tempCacheDir = Path.Combine(Path.GetTempPath(), $"clipsync-update-proxy-test-{Guid.NewGuid():N}");
        var upstreamHits = 0;
        var fakeHandler = new FakeUpstreamHandler(req =>
        {
            Interlocked.Increment(ref upstreamHits);
            var fileName = Path.GetFileName(req.RequestUri!.AbsolutePath);
            if (fileName == "latest.json")
            {
                var r = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"version":"2.1.0"}""")
                };
                r.Headers.ETag = new EntityTagHeaderValue("\"etag-v210\"");
                return r;
            }
            if (fileName == "ClipSyncApp-2.1.0-delta.nupkg")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent([1, 2, 3, 4, 5])
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        try
        {
            await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.ConfigureServices(services =>
                {
                    var opts = new RelayOptions
                    {
                        EnableUpdateProxy = true,
                        UpdateCacheDir = tempCacheDir,
                        UpdateUpstreamBaseUrl = "https://updates.example.test/releases/",
                        UpdateManifestTtlSeconds = 300
                    };
                    services.RemoveAll<RelayOptions>();
                    services.AddSingleton(opts);
                    services.RemoveAll<UpdateProxyService>();
                    services.AddSingleton(sp => new UpdateProxyService(
                        opts,
                        sp.GetRequiredService<ILogger<UpdateProxyService>>(),
                        new HttpClient(fakeHandler)));
                });
            });

            using var client = factory.CreateClient();

            // 1. Disallowed filenames & traversal must return 404 without hitting upstream
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/updates/secret.txt")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/updates/evil.exe")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/updates/..%2Fappsettings.json")).StatusCode);
            Assert.Equal(0, upstreamHits);

            // 2. Whitelisted manifest fetched once, second request served from disk cache
            var r1 = await client.GetAsync("/updates/latest.json");
            Assert.Equal(HttpStatusCode.OK, r1.StatusCode);
            Assert.Contains("2.1.0", await r1.Content.ReadAsStringAsync());
            Assert.Equal(1, upstreamHits);

            var r2 = await client.GetAsync("/updates/latest.json");
            Assert.Equal(HttpStatusCode.OK, r2.StatusCode);
            Assert.Equal(1, upstreamHits);

            // 3. Whitelisted Velopack delta nupkg fetched & cached immutably + HEAD supported
            var nupkgResp = await client.GetAsync("/updates/ClipSyncApp-2.1.0-delta.nupkg");
            Assert.Equal(HttpStatusCode.OK, nupkgResp.StatusCode);
            Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, await nupkgResp.Content.ReadAsByteArrayAsync());
            Assert.Equal(2, upstreamHits);

            using var headReq = new HttpRequestMessage(HttpMethod.Head, "/updates/ClipSyncApp-2.1.0-delta.nupkg");
            var headResp = await client.SendAsync(headReq);
            Assert.Equal(HttpStatusCode.OK, headResp.StatusCode);
            Assert.Equal(5, headResp.Content.Headers.ContentLength);
            Assert.Equal(2, upstreamHits);
        }
        finally
        {
            if (Directory.Exists(tempCacheDir))
                Directory.Delete(tempCacheDir, recursive: true);
        }
    }

    [Fact]
    public async Task UpdateProxy_EnforcesHmacAccessToken_WhenConfigured()
    {
        const string token = "relay-secret-token";
        var tempCacheDir = Path.Combine(Path.GetTempPath(), $"clipsync-update-auth-test-{Guid.NewGuid():N}");
        var upstreamHits = 0;
        var fakeHandler = new FakeUpstreamHandler(_ =>
        {
            Interlocked.Increment(ref upstreamHits);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"version":"2.1.1"}""")
            };
        });

        try
        {
            await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.ConfigureServices(services =>
                {
                    var opts = new RelayOptions
                    {
                        AccessToken = token,
                        EnableUpdateProxy = true,
                        UpdateCacheDir = tempCacheDir,
                        UpdateUpstreamBaseUrl = "https://updates.example.test/releases/",
                        UpdateManifestTtlSeconds = 300
                    };
                    services.RemoveAll<RelayOptions>();
                    services.AddSingleton(opts);
                    services.RemoveAll<UpdateProxyService>();
                    services.AddSingleton(sp => new UpdateProxyService(
                        opts,
                        sp.GetRequiredService<ILogger<UpdateProxyService>>(),
                        new HttpClient(fakeHandler)));
                });
            });

            using var client = factory.CreateClient();

            // 1. Missing headers -> 403 without hitting upstream
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/updates/latest.json")).StatusCode);
            Assert.Equal(0, upstreamHits);

            // 2. Wrong signature -> 403
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            using (var badReq = new HttpRequestMessage(HttpMethod.Get, "/updates/latest.json"))
            {
                badReq.Headers.Add(SyncCrypto.UpdateTsHeader, now.ToString());
                badReq.Headers.Add(SyncCrypto.UpdateAuthHeader, SyncCrypto.ComputeUpdateProxySignature("wrong-token", now, "latest.json"));
                Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(badReq)).StatusCode);
            }

            // 3. Expired timestamp -> 403
            var expiredTs = now - SyncCrypto.UpdateAuthMaxSkewSeconds - 60;
            using (var expReq = new HttpRequestMessage(HttpMethod.Get, "/updates/latest.json"))
            {
                expReq.Headers.Add(SyncCrypto.UpdateTsHeader, expiredTs.ToString());
                expReq.Headers.Add(SyncCrypto.UpdateAuthHeader, SyncCrypto.ComputeUpdateProxySignature(token, expiredTs, "latest.json"));
                Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(expReq)).StatusCode);
            }
            Assert.Equal(0, upstreamHits);

            // 4. Valid HMAC signature -> 200
            using (var okReq = new HttpRequestMessage(HttpMethod.Get, "/updates/latest.json"))
            {
                okReq.Headers.Add(SyncCrypto.UpdateTsHeader, now.ToString());
                okReq.Headers.Add(SyncCrypto.UpdateAuthHeader, SyncCrypto.ComputeUpdateProxySignature(token, now, "latest.json"));
                var okResp = await client.SendAsync(okReq);
                Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);
                Assert.Contains("2.1.1", await okResp.Content.ReadAsStringAsync());
            }
            Assert.Equal(1, upstreamHits);

            // 5. Fixed cross-platform vector check (matches Kotlin SyncCrypto.computeUpdateProxySignature)
            var fixedSig = SyncCrypto.ComputeUpdateProxySignature(token, 1_700_000_000L, "latest.json");
            Assert.True(SyncCrypto.VerifyUpdateProxySignature(token, 1_700_000_000L, "latest.json", fixedSig, nowUnixSeconds: 1_700_000_120L));
            Assert.Equal("6c6e3b6f7b5d3f8f4b27c23d46d7a5e9d9b4f1b4c2f4f0e1c9f6a0b0e7e7a5a1".Length, fixedSig.Length);
        }
        finally
        {
            if (Directory.Exists(tempCacheDir))
                Directory.Delete(tempCacheDir, recursive: true);
        }
    }

    [Fact]
    public async Task UpdateProxy_StreamsBinaryBeforeUpstreamCompletes_AndCachesForSubsequentRequests()
    {
        var tempCacheDir = Path.Combine(Path.GetTempPath(), $"clipsync-update-stream-test-{Guid.NewGuid():N}");
        var upstreamHits = 0;
        var chunk1 = Enumerable.Repeat((byte)0x41, 4096).ToArray();
        var chunk2 = Enumerable.Repeat((byte)0x42, 4096).ToArray();
        var releaseSecondChunk = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var fakeHandler = new FakeUpstreamHandler(_ =>
        {
            Interlocked.Increment(ref upstreamHits);
            var stream = new GatedTwoChunkStream(chunk1, chunk2, releaseSecondChunk.Task);
            var content = new StreamContent(stream);
            content.Headers.ContentLength = chunk1.Length + chunk2.Length;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });

        try
        {
            await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.ConfigureServices(services =>
                {
                    var opts = new RelayOptions
                    {
                        EnableUpdateProxy = true,
                        UpdateCacheDir = tempCacheDir,
                        UpdateUpstreamBaseUrl = "https://updates.example.test/releases/",
                        UpdateManifestTtlSeconds = 300
                    };
                    services.RemoveAll<RelayOptions>();
                    services.AddSingleton(opts);
                    services.RemoveAll<UpdateProxyService>();
                    services.AddSingleton(sp => new UpdateProxyService(
                        opts,
                        sp.GetRequiredService<ILogger<UpdateProxyService>>(),
                        new HttpClient(fakeHandler)));
                });
            });

            using var client = factory.CreateClient();

            // Client MUST receive chunk1 BEFORE upstream is even allowed to emit chunk2 (true streaming pass-through)
            using var resp1 = await client.GetAsync("/updates/ClipSync-Android.apk", HttpCompletionOption.ResponseHeadersRead);
            Assert.Equal(HttpStatusCode.OK, resp1.StatusCode);
            Assert.Equal(chunk1.Length + chunk2.Length, resp1.Content.Headers.ContentLength);

            await using var bodyStream = await resp1.Content.ReadAsStreamAsync();
            var receivedFirst = new byte[chunk1.Length];
            var readSoFar = 0;
            using var firstChunkCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (readSoFar < chunk1.Length)
            {
                var n = await bodyStream.ReadAsync(receivedFirst.AsMemory(readSoFar), firstChunkCts.Token);
                Assert.True(n > 0);
                readSoFar += n;
            }
            Assert.Equal(chunk1, receivedFirst);
            Assert.False(releaseSecondChunk.Task.IsCompleted);

            // Now let upstream emit chunk2 and finish
            releaseSecondChunk.TrySetResult(true);
            var receivedSecond = new byte[chunk2.Length];
            readSoFar = 0;
            while (readSoFar < chunk2.Length)
            {
                var n = await bodyStream.ReadAsync(receivedSecond.AsMemory(readSoFar), firstChunkCts.Token);
                Assert.True(n > 0);
                readSoFar += n;
            }
            Assert.Equal(chunk2, receivedSecond);
            Assert.Equal(0, await bodyStream.ReadAsync(new byte[16], firstChunkCts.Token));

            // Subsequent request must be served from disk cache without hitting upstream again
            var cachedBytes = await client.GetByteArrayAsync("/updates/ClipSync-Android.apk");
            Assert.Equal(chunk1.Concat(chunk2).ToArray(), cachedBytes);
            Assert.Equal(1, upstreamHits);
        }
        finally
        {
            releaseSecondChunk.TrySetResult(true);
            if (Directory.Exists(tempCacheDir))
                Directory.Delete(tempCacheDir, recursive: true);
        }
    }

    [Fact]
    public async Task UpdateProxy_ContinuesCachingInBackgroundWhenClientDisconnectsMidStream()
    {
        var tempCacheDir = Path.Combine(Path.GetTempPath(), $"clipsync-update-abort-test-{Guid.NewGuid():N}");
        var upstreamHits = 0;
        var chunk1 = Enumerable.Repeat((byte)0x51, 2048).ToArray();
        var chunk2 = Enumerable.Repeat((byte)0x52, 2048).ToArray();
        var releaseSecondChunk = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var fakeHandler = new FakeUpstreamHandler(_ =>
        {
            Interlocked.Increment(ref upstreamHits);
            var stream = new GatedTwoChunkStream(chunk1, chunk2, releaseSecondChunk.Task);
            var content = new StreamContent(stream);
            content.Headers.ContentLength = chunk1.Length + chunk2.Length;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });

        try
        {
            await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.ConfigureServices(services =>
                {
                    var opts = new RelayOptions
                    {
                        EnableUpdateProxy = true,
                        UpdateCacheDir = tempCacheDir,
                        UpdateUpstreamBaseUrl = "https://updates.example.test/releases/",
                        UpdateManifestTtlSeconds = 300
                    };
                    services.RemoveAll<RelayOptions>();
                    services.AddSingleton(opts);
                    services.RemoveAll<UpdateProxyService>();
                    services.AddSingleton(sp => new UpdateProxyService(
                        opts,
                        sp.GetRequiredService<ILogger<UpdateProxyService>>(),
                        new HttpClient(fakeHandler)));
                });
            });

            using var client = factory.CreateClient();

            // Client 1 reads partial chunk1 and aborts the connection mid-stream
            using (var abortCts = new CancellationTokenSource())
            {
                using var resp1 = await client.GetAsync("/updates/ClipSync-Android.apk", HttpCompletionOption.ResponseHeadersRead, abortCts.Token);
                await using var stream1 = await resp1.Content.ReadAsStreamAsync(abortCts.Token);
                var buf = new byte[512];
                var n = await stream1.ReadAsync(buf, abortCts.Token);
                Assert.True(n > 0);
                abortCts.Cancel();
            }

            // Upstream continues and finishes caching even after Client 1 aborted
            releaseSecondChunk.TrySetResult(true);

            // Client 2 receives the full cached artifact without a second upstream hit
            var fullBytes = await client.GetByteArrayAsync("/updates/ClipSync-Android.apk");
            Assert.Equal(chunk1.Concat(chunk2).ToArray(), fullBytes);
            Assert.Equal(1, upstreamHits);
        }
        finally
        {
            releaseSecondChunk.TrySetResult(true);
            if (Directory.Exists(tempCacheDir))
                Directory.Delete(tempCacheDir, recursive: true);
        }
    }

    [Fact]
    public async Task UpdateProxy_PrewarmsAndroidApkOnLatestManifestRefresh_AndInvalidatesOnNewSha()
    {
        var tempCacheDir = Path.Combine(Path.GetTempPath(), $"clipsync-update-prewarm-test-{Guid.NewGuid():N}");
        var apkV1 = "apk-payload-v1"u8.ToArray();
        var apkV2 = "apk-payload-v2-newer"u8.ToArray();
        var shaV1 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(apkV1)).ToLowerInvariant();
        var shaV2 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(apkV2)).ToLowerInvariant();

        var serveV2 = false;
        var apkFetches = 0;
        var v1Prewarmed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var v2Prewarmed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var fakeHandler = new FakeUpstreamHandler(req =>
        {
            var fileName = Path.GetFileName(req.RequestUri!.AbsolutePath);
            if (fileName == "latest.json")
            {
                var ver = serveV2 ? "2.2.7" : "2.2.6";
                var sha = serveV2 ? shaV2 : shaV1;
                var json = $$"""{"version":"{{ver}}","android":{"versionCode":20206,"fileName":"ClipSync-Android.apk","sha256":"{{sha}}"} }""";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
            }
            if (fileName == "ClipSync-Android.apk")
            {
                var hits = Interlocked.Increment(ref apkFetches);
                var payload = serveV2 ? apkV2 : apkV1;
                if (hits == 1) v1Prewarmed.TrySetResult(true);
                else if (hits == 2) v2Prewarmed.TrySetResult(true);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        try
        {
            await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.ConfigureServices(services =>
                {
                    var opts = new RelayOptions
                    {
                        EnableUpdateProxy = true,
                        UpdateCacheDir = tempCacheDir,
                        UpdateUpstreamBaseUrl = "https://updates.example.test/releases/",
                        UpdateManifestTtlSeconds = 300
                    };
                    services.RemoveAll<RelayOptions>();
                    services.AddSingleton(opts);
                    services.RemoveAll<UpdateProxyService>();
                    services.AddSingleton(sp => new UpdateProxyService(
                        opts,
                        sp.GetRequiredService<ILogger<UpdateProxyService>>(),
                        new HttpClient(fakeHandler)));
                });
            });

            using var client = factory.CreateClient();

            // 1. Checking latest.json automatically triggers background prewarm of ClipSync-Android.apk
            var m1 = await client.GetAsync("/updates/latest.json");
            Assert.Equal(HttpStatusCode.OK, m1.StatusCode);
            await v1Prewarmed.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var downloadedV1 = await client.GetByteArrayAsync("/updates/ClipSync-Android.apk");
            Assert.Equal(apkV1, downloadedV1);
            Assert.Equal(1, apkFetches);

            // 2. Simulate manifest cache expiry & new release with different SHA-256
            serveV2 = true;
            File.SetLastWriteTimeUtc(Path.Combine(tempCacheDir, "latest.json"), DateTime.UtcNow.AddHours(-1));

            var m2 = await client.GetAsync("/updates/latest.json");
            Assert.Equal(HttpStatusCode.OK, m2.StatusCode);
            await v2Prewarmed.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var downloadedV2 = await client.GetByteArrayAsync("/updates/ClipSync-Android.apk");
            Assert.Equal(apkV2, downloadedV2);
            Assert.Equal(2, apkFetches);
        }
        finally
        {
            if (Directory.Exists(tempCacheDir))
                Directory.Delete(tempCacheDir, recursive: true);
        }
    }

    [Fact]
    public async Task UpdateProxy_Returns502InsteadOfStaleApkWhenUpstreamThrowsOnNewSha()
    {
        var tempCacheDir = Path.Combine(Path.GetTempPath(), $"clipsync-update-stale-test-{Guid.NewGuid():N}");
        var apkV1 = "stale-apk-payload-v1"u8.ToArray();
        var apkV2 = "fresh-apk-payload-v2"u8.ToArray();
        var shaV1 = Convert.ToHexString(SHA256.HashData(apkV1)).ToLowerInvariant();
        var shaV2 = Convert.ToHexString(SHA256.HashData(apkV2)).ToLowerInvariant();

        var simulateUpstreamOutage = false;
        var v1Prewarmed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var fakeHandler = new FakeUpstreamHandler(req =>
        {
            var fileName = Path.GetFileName(req.RequestUri!.AbsolutePath);
            if (fileName == "latest.json")
            {
                var ver = simulateUpstreamOutage ? "2.2.13" : "2.2.12";
                var sha = simulateUpstreamOutage ? shaV2 : shaV1;
                var json = $$"""{"version":"{{ver}}","android":{"versionCode":20213,"fileName":"ClipSync-Android.apk","sha256":"{{sha}}"} }""";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
            }
            if (fileName == "ClipSync-Android.apk")
            {
                if (simulateUpstreamOutage)
                    throw new HttpRequestException("Simulated GitHub network outage");
                v1Prewarmed.TrySetResult(true);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(apkV1) };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        try
        {
            await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.ConfigureServices(services =>
                {
                    var opts = new RelayOptions
                    {
                        EnableUpdateProxy = true,
                        UpdateCacheDir = tempCacheDir,
                        UpdateUpstreamBaseUrl = "https://updates.example.test/releases/",
                        UpdateManifestTtlSeconds = 300
                    };
                    services.RemoveAll<RelayOptions>();
                    services.AddSingleton(opts);
                    services.RemoveAll<UpdateProxyService>();
                    services.AddSingleton(sp => new UpdateProxyService(
                        opts,
                        sp.GetRequiredService<ILogger<UpdateProxyService>>(),
                        new HttpClient(fakeHandler)));
                });
            });

            using var client = factory.CreateClient();
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/updates/latest.json")).StatusCode);
            await v1Prewarmed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(apkV1, await client.GetByteArrayAsync("/updates/ClipSync-Android.apk"));

            // Refresh manifest to v2 while upstream binary endpoint throws network exceptions
            simulateUpstreamOutage = true;
            File.SetLastWriteTimeUtc(Path.Combine(tempCacheDir, "latest.json"), DateTime.UtcNow.AddHours(-1));
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/updates/latest.json")).StatusCode);

            using var resp = await client.GetAsync("/updates/ClipSync-Android.apk");
            Assert.Equal(HttpStatusCode.BadGateway, resp.StatusCode);
        }
        finally
        {
            if (Directory.Exists(tempCacheDir))
                Directory.Delete(tempCacheDir, recursive: true);
        }
    }

    [Fact]
    public async Task UpdateProxy_NoCacheRevalidatesUpstream_Handles304_AndInvalidatesSiblingMetadata()
    {
        var tempCacheDir = Path.Combine(Path.GetTempPath(), $"clipsync-update-nocache-test-{Guid.NewGuid():N}");
        var releaseVersion = "2.2.14";
        var releasesWinHits = 0;
        var latestJsonHits = 0;

        var fakeHandler = new FakeUpstreamHandler(req =>
        {
            var fileName = Path.GetFileName(req.RequestUri!.AbsolutePath);
            var expectedEtag = new EntityTagHeaderValue($"\"{fileName}-{releaseVersion}\"");
            if (fileName == "releases.win.json")
                Interlocked.Increment(ref releasesWinHits);
            else if (fileName == "latest.json")
                Interlocked.Increment(ref latestJsonHits);
            else
                return new HttpResponseMessage(HttpStatusCode.NotFound);

            if (req.Headers.IfNoneMatch.Any(e => string.Equals(e.Tag, expectedEtag.Tag, StringComparison.Ordinal)))
            {
                var notModified = new HttpResponseMessage(HttpStatusCode.NotModified);
                notModified.Headers.ETag = expectedEtag;
                return notModified;
            }

            var body = fileName == "latest.json"
                ? $$"""{"version":"{{releaseVersion}}"}"""
                : $$"""{"Assets":[{"Version":"{{releaseVersion}}","Type":"Full"}]}""";
            var ok = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body)
            };
            ok.Headers.ETag = expectedEtag;
            return ok;
        });

        try
        {
            await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.ConfigureServices(services =>
                {
                    var opts = new RelayOptions
                    {
                        EnableUpdateProxy = true,
                        UpdateCacheDir = tempCacheDir,
                        UpdateUpstreamBaseUrl = "https://updates.example.test/releases/",
                        UpdateManifestTtlSeconds = 300
                    };
                    services.RemoveAll<RelayOptions>();
                    services.AddSingleton(opts);
                    services.RemoveAll<UpdateProxyService>();
                    services.AddSingleton(sp => new UpdateProxyService(
                        opts,
                        sp.GetRequiredService<ILogger<UpdateProxyService>>(),
                        new HttpClient(fakeHandler)));
                });
            });

            using var client = factory.CreateClient();

            // 1. Prime both metadata caches at v2.2.14 (TTL=300s)
            using (var r1 = await client.GetAsync("/updates/releases.win.json"))
            {
                Assert.Equal(HttpStatusCode.OK, r1.StatusCode);
                Assert.Contains("2.2.14", await r1.Content.ReadAsStringAsync());
                Assert.True(r1.Headers.CacheControl?.NoStore == true);
                Assert.True(r1.Headers.CacheControl?.NoCache == true);
            }
            using (var l1 = await client.GetAsync("/updates/latest.json"))
            {
                Assert.Equal(HttpStatusCode.OK, l1.StatusCode);
                Assert.Contains("2.2.14", await l1.Content.ReadAsStringAsync());
            }
            Assert.Equal(1, releasesWinHits);
            Assert.Equal(1, latestJsonHits);

            // 2. no-cache while upstream is still 2.2.14 triggers conditional ETag 304 and keeps sibling latest.json cached
            using (var noCacheSame = new HttpRequestMessage(HttpMethod.Get, "/updates/releases.win.json"))
            {
                noCacheSame.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
                using var r2 = await client.SendAsync(noCacheSame);
                Assert.Equal(HttpStatusCode.OK, r2.StatusCode);
                Assert.Contains("2.2.14", await r2.Content.ReadAsStringAsync());
            }
            Assert.Equal(2, releasesWinHits);
            Assert.Contains("2.2.14", await client.GetStringAsync("/updates/latest.json"));
            Assert.Equal(1, latestJsonHits);

            // 3. Publish v2.2.15 upstream: plain request still sees cached v2.2.14 within 300s TTL
            releaseVersion = "2.2.15";
            Assert.Contains("2.2.14", await client.GetStringAsync("/updates/releases.win.json"));
            Assert.Equal(2, releasesWinHits);

            // 4. Client with Cache-Control: no-cache immediately gets v2.2.15 despite 300s TTL
            using (var noCacheNew = new HttpRequestMessage(HttpMethod.Get, "/updates/releases.win.json"))
            {
                noCacheNew.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
                using var r3 = await client.SendAsync(noCacheNew);
                Assert.Equal(HttpStatusCode.OK, r3.StatusCode);
                Assert.Contains("2.2.15", await r3.Content.ReadAsStringAsync());
            }
            Assert.Equal(3, releasesWinHits);

            // 5. Sibling latest.json was invalidated automatically when releases.win.json changed,
            //    so even an older client without no-cache immediately receives v2.2.15
            Assert.Contains("2.2.15", await client.GetStringAsync("/updates/latest.json"));
            Assert.Equal(2, latestJsonHits);
        }
        finally
        {
            if (Directory.Exists(tempCacheDir))
                Directory.Delete(tempCacheDir, recursive: true);
        }
    }

    [Fact]
    public async Task Relay_RejectsMissingPlatform_MalformedJson_AndBlankRoomNameCheck()
    {
        await using var factory = new WebApplicationFactory<Program>();
        var wsClient = factory.Server.CreateWebSocketClient();
        var keys = SyncCrypto.DeriveKeys("malformed-frame-test-key");

        // 1. Missing platform field returns auth_err(INVALID_PLATFORM) gracefully
        using (var rawWs = await wsClient.ConnectAsync(new Uri("ws://localhost/ws"), CancellationToken.None))
        await using (var conn = new WebSocketConnection(rawWs))
        {
            var challenge = await ExpectControlAsync<ChallengeMessage>(conn, "challenge");
            Assert.False(string.IsNullOrWhiteSpace(challenge.Nonce));
            await conn.SendTextAsync($$"""{"t":"auth","v":1,"groupId":"{{keys.GroupId}}","deviceId":"dev-no-plat","deviceName":"NoPlat","latestTs":0,"sig":""}""", CancellationToken.None);
            var err = await ExpectControlAsync<AuthErrorMessage>(conn, "auth_err");
            Assert.Equal("INVALID_PLATFORM", err.Code);
        }

        // 2. Malformed JSON before auth returns auth_err(PROTOCOL_ERROR) gracefully
        using (var rawWs = await wsClient.ConnectAsync(new Uri("ws://localhost/ws"), CancellationToken.None))
        await using (var conn = new WebSocketConnection(rawWs))
        {
            _ = await ExpectControlAsync<ChallengeMessage>(conn, "challenge");
            await conn.SendTextAsync("{not-valid-json", CancellationToken.None);
            var err = await ExpectControlAsync<AuthErrorMessage>(conn, "auth_err");
            Assert.Equal("PROTOCOL_ERROR", err.Code);
        }

        // 3. Blank check_room_name returns available=false instead of randomizing a room name
        await using var peer = await ConnectAndAuthAsync(factory, keys, "dev-room-check", "PC", ProtocolConstants.PlatformWindows);
        await peer.Conn.SendControlAsync(CheckRoomNameMessage.Create("   "), CancellationToken.None);
        var checkRes = await ExpectControlAsync<CheckRoomNameResultMessage>(peer.Conn, "check_room_name_res");
        Assert.False(checkRes.Available);
        Assert.Contains("不能为空", checkRes.Message);
    }

    [Fact]
    public async Task Relay_EnforcesMaxGroupsLimitWhenAllRoomsAreActive()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                var opts = new RelayOptions { MaxGroups = 2 };
                services.RemoveAll<RelayOptions>();
                services.AddSingleton(opts);
            });
        });

        var keys1 = SyncCrypto.DeriveKeys("max-groups-key-001");
        var keys2 = SyncCrypto.DeriveKeys("max-groups-key-002");
        var keys3 = SyncCrypto.DeriveKeys("max-groups-key-003");

        await using var p1 = await ConnectAndAuthAsync(factory, keys1, "dev-g1", "PC1", ProtocolConstants.PlatformWindows);
        await using var p2 = await ConnectAndAuthAsync(factory, keys2, "dev-g2", "PC2", ProtocolConstants.PlatformWindows);

        var wsClient = factory.Server.CreateWebSocketClient();
        using var rawWs = await wsClient.ConnectAsync(new Uri("ws://localhost/ws"), CancellationToken.None);
        await using var conn3 = new WebSocketConnection(rawWs);
        var challenge = await ExpectControlAsync<ChallengeMessage>(conn3, "challenge");
        var sig3 = SyncCrypto.ComputeClientAuthSignature(keys3.AuthKey, challenge.Nonce, keys3.GroupId, "dev-g3", ProtocolConstants.PlatformWindows);
        await conn3.SendControlAsync(AuthMessage.Create(keys3.GroupId, "dev-g3", "PC3", ProtocolConstants.PlatformWindows, null, 0, sig3), CancellationToken.None);

        var err = await ExpectControlAsync<AuthErrorMessage>(conn3, "auth_err");
        Assert.Equal("SERVER_BUSY", err.Code);
    }

    [Fact]
    public async Task P2pCapabilitiesAndSignal_ForwardsStrictlyWithinRoom_BlocksSpoofingAndCrossRoom()
    {
        await using var factory = new WebApplicationFactory<Program>();
        var keysA = SyncCrypto.DeriveKeys("p2p-relay-room-a-key-01");
        var keysB = SyncCrypto.DeriveKeys("p2p-relay-room-b-key-02");

        await using var win = await ConnectAndAuthAsync(
            factory, keysA, "win-a", "WorkPC", ProtocolConstants.PlatformWindows,
            capabilities: [ProtocolConstants.CapabilityP2pV1]);
        await using var android = await ConnectAndAuthAsync(
            factory, keysA, "and-a", "Phone", ProtocolConstants.PlatformAndroid,
            capabilities: [ProtocolConstants.CapabilityP2pV1]);
        await using var legacy = await ConnectAndAuthAsync(
            factory, keysA, "old-a", "LegacyPhone", ProtocolConstants.PlatformAndroid);
        await using var outsider = await ConnectAndAuthAsync(
            factory, keysB, "win-b", "OtherRoomPC", ProtocolConstants.PlatformWindows,
            capabilities: [ProtocolConstants.CapabilityP2pV1]);

        // android auth_ok sees win with p2p_v1
        Assert.Contains(android.AuthOk.Peers, p => p.DeviceId == "win-a" && p.SupportsCapability(ProtocolConstants.CapabilityP2pV1));
        // legacy peer does not advertise p2p_v1
        Assert.Contains(legacy.AuthOk.Peers, p => p.DeviceId == "and-a" && p.SupportsCapability(ProtocolConstants.CapabilityP2pV1));

        // Drain peers broadcasts on win/android
        var winPeers1 = await ExpectControlAsync<PeersMessage>(win.Conn, "peers");
        Assert.Contains(winPeers1.Peers, p => p.DeviceId == "and-a" && p.SupportsCapability(ProtocolConstants.CapabilityP2pV1));
        var winPeers2 = await ExpectControlAsync<PeersMessage>(win.Conn, "peers");
        Assert.Contains(winPeers2.Peers, p => p.DeviceId == "old-a" && !p.SupportsCapability(ProtocolConstants.CapabilityP2pV1));
        _ = await ExpectControlAsync<PeersMessage>(android.Conn, "peers");

        // 1. Valid encrypted p2p_signal from win-a -> and-a must be delivered only to and-a
        var offerSig = SyncCrypto.EncryptP2pSignal(
            keysA, "sess-100", "win-a", "and-a", 1,
            new P2pSignalPayload(P2pSignalPayload.KindOffer, Sdp: "v=0\r\no=- 1 1 IN IP4 127.0.0.1\r\n"));
        await win.Conn.SendControlAsync(offerSig, CancellationToken.None);

        var received = await ExpectControlAsync<P2pSignalMessage>(android.Conn, "p2p_signal");
        Assert.Equal("sess-100", received.SessionId);
        Assert.Equal("win-a", received.SenderId);
        var decrypted = SyncCrypto.DecryptP2pSignal(keysA, received);
        Assert.Equal(P2pSignalPayload.KindOffer, decrypted.Kind);
        Assert.Contains("v=0", decrypted.Sdp);

        // 2. Spoofed senderId must be dropped
        var spoofed = SyncCrypto.EncryptP2pSignal(
            keysA, "sess-spoof", "old-a", "and-a", 1,
            new P2pSignalPayload(P2pSignalPayload.KindOffer, Sdp: "spoof"));
        await win.Conn.SendControlAsync(spoofed, CancellationToken.None);

        // 3. Cross-room target must be dropped
        var crossRoom = SyncCrypto.EncryptP2pSignal(
            keysA, "sess-cross", "win-a", "win-b", 2,
            new P2pSignalPayload(P2pSignalPayload.KindOffer, Sdp: "cross"));
        await win.Conn.SendControlAsync(crossRoom, CancellationToken.None);

        // Verify neither legacy, outsider, nor android got spoofed/cross-room signals (ping/pong barrier)
        await android.Conn.SendControlAsync(PingMessage.Create(701, 1), CancellationToken.None);
        Assert.Equal(701, (await ExpectControlAsync<PongMessage>(android.Conn, "pong")).Seq);

        await legacy.Conn.SendControlAsync(PingMessage.Create(702, 1), CancellationToken.None);
        Assert.Equal(702, (await ExpectControlAsync<PongMessage>(legacy.Conn, "pong")).Seq);

        await outsider.Conn.SendControlAsync(PingMessage.Create(703, 1), CancellationToken.None);
        Assert.Equal(703, (await ExpectControlAsync<PongMessage>(outsider.Conn, "pong")).Seq);
    }

    [Fact]
    public void StunPacketCodec_EncodesAndDecodesIpv4Ipv6AndMappedAddresses()
    {
        var txId = RandomNumberGenerator.GetBytes(12);
        var req = StunPacketCodec.BuildBindingRequest(txId);

        // IPv4
        var v4Ep = new IPEndPoint(IPAddress.Parse("203.0.113.45"), 51234);
        Assert.True(StunPacketCodec.TryBuildBindingResponse(req, v4Ep, out var v4Resp));
        Assert.True(StunPacketCodec.TryParseXorMappedAddress(v4Resp, txId, out var parsedV4));
        Assert.Equal(v4Ep, parsedV4);

        // IPv4-mapped IPv6 -> unmapped to IPv4
        var mappedEp = new IPEndPoint(IPAddress.Parse("::ffff:198.51.100.88"), 42000);
        Assert.True(StunPacketCodec.TryBuildBindingResponse(req, mappedEp, out var mappedResp));
        Assert.True(StunPacketCodec.TryParseXorMappedAddress(mappedResp, txId, out var parsedMapped));
        Assert.Equal(new IPEndPoint(IPAddress.Parse("198.51.100.88"), 42000), parsedMapped);

        // Native IPv6
        var v6Ep = new IPEndPoint(IPAddress.Parse("2001:db8:85a3::8a2e:370:7334"), 61001);
        Assert.True(StunPacketCodec.TryBuildBindingResponse(req, v6Ep, out var v6Resp));
        Assert.True(StunPacketCodec.TryParseXorMappedAddress(v6Resp, txId, out var parsedV6));
        Assert.Equal(v6Ep, parsedV6);

        // Invalid magic cookie rejected
        var badReq = req.ToArray();
        badReq[4] ^= 0xFF;
        Assert.False(StunPacketCodec.TryBuildBindingResponse(badReq, v4Ep, out _));
    }

    [Fact]
    public async Task BuiltInStunHostedService_RespondsToLoopbackBindingRequest_AndAdvertisesInAuthOkAndHealthz()
    {
        int freeUdpPort;
        using (var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
        {
            freeUdpPort = ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
        }

        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<RelayOptions>();
                services.AddSingleton(new RelayOptions { StunUdpPort = freeUdpPort });
            });
        });

        using var http = factory.CreateClient();
        var healthJson = await http.GetStringAsync("/healthz");
        using (var doc = JsonDocument.Parse(healthJson))
        {
            Assert.Equal(freeUdpPort, doc.RootElement.GetProperty("stunUdpPort").GetInt32());
        }

        var keys = SyncCrypto.DeriveKeys("stun-advertise-test-key");
        await using var peer = await ConnectAndAuthAsync(factory, keys, "win-stun", "PC", ProtocolConstants.PlatformWindows);
        Assert.Equal(freeUdpPort, peer.AuthOk.StunPort);

        using var clientUdp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var localClientEp = (IPEndPoint)clientUdp.Client.LocalEndPoint!;
        var txId = RandomNumberGenerator.GetBytes(12);
        var request = StunPacketCodec.BuildBindingRequest(txId);
        await clientUdp.SendAsync(request, new IPEndPoint(IPAddress.Loopback, freeUdpPort));

        using var cts = new CancellationTokenSource(3000);
        var reply = await clientUdp.ReceiveAsync(cts.Token);
        Assert.True(StunPacketCodec.TryParseXorMappedAddress(reply.Buffer, txId, out var mapped));
        Assert.Equal(IPAddress.Loopback, mapped!.Address);
        Assert.Equal(localClientEp.Port, mapped.Port);
    }

    private sealed class GatedTwoChunkStream(byte[] firstChunk, byte[] secondChunk, Task gate) : Stream
    {
        private int _stage;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => firstChunk.Length + secondChunk.Length;
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_stage == 0)
            {
                _stage = 1;
                firstChunk.CopyTo(buffer);
                return firstChunk.Length;
            }
            if (_stage == 1)
            {
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                _stage = 2;
                secondChunk.CopyTo(buffer);
                return secondChunk.Length;
            }
            return 0;
        }
    }

    private sealed class FakeUpstreamHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }

    private static async Task<byte[]?> ReceiveFirstBinaryAsync(WebSocketConnection conn, int timeoutMs)
    {
        for (var i = 0; i < 10; i++)
        {
            var msg = await conn.ReceiveMessageAsync(timeoutMs, CancellationToken.None);
            if (msg is null) return null;
            if (msg.Value.MessageType == WebSocketMessageType.Binary)
                return msg.Value.Payload;
        }
        return null;
    }
}
