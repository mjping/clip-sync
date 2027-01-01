using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using ClipSync.Protocol.Crypto;
using ClipSync.Protocol.Wire;
using ClipSync.Windows.Network.P2p;
using Xunit;

namespace ClipSync.Windows.Storage
{
    internal static class AppLogger
    {
        public static void Info(string tag, string message) { }
        public static void Warn(string tag, string message, Exception? ex = null) { }
        public static void Error(string tag, string message, Exception? ex = null) { }
    }
}

namespace ClipSync.Protocol.Tests
{
    public class P2pNativeLoopbackTests
    {
        [Fact]
        public void RtcConfigurationNative_MatchesWin64AbiSize()
        {
            if (IntPtr.Size == 8)
                Assert.Equal(88, Marshal.SizeOf<RtcConfigurationNative>());
        }

        [Fact]
        public async Task LibDataChannel_LoopbackEncryptedSignalingAndMultiMegabyteStream_MatchesSha256()
        {
            if (!OperatingSystem.IsWindows() || IntPtr.Size != 8)
                return;

            Assert.True(LibDataChannelNative.TryEnsureLoaded(), $"Expected datachannel.dll to load: {LibDataChannelNative.UnavailableReason}");

            var keys = SyncCrypto.DeriveKeys("p2p-native-loopback-smoke-key-01");
            const string sessionId = "loopback-sess-01";
            const string aliceId = "win-alice";
            const string bobId = "and-bob";

            using var alice = new NativePeerConnection([]);
            using var bob = new NativePeerConnection([]);

            long aliceSeq = 0;
            long bobSeq = 0;
            var bobRemoteDescSet = 0;
            var aliceRemoteDescSet = 0;
            var pendingForBob = new ConcurrentQueue<(string Cand, string Mid)>();
            var pendingForAlice = new ConcurrentQueue<(string Cand, string Mid)>();

            alice.LocalDescriptionReady += (sdp, type) =>
            {
                var sig = SyncCrypto.EncryptP2pSignal(keys, sessionId, aliceId, bobId, Interlocked.Increment(ref aliceSeq),
                    new P2pSignalPayload(type, Sdp: sdp));
                var dec = SyncCrypto.DecryptP2pSignal(keys, sig);
                Assert.True(bob.SetRemoteDescription(dec.Sdp!, dec.Kind));
                Volatile.Write(ref bobRemoteDescSet, 1);
                while (pendingForBob.TryDequeue(out var c))
                    bob.AddRemoteCandidate(c.Cand, c.Mid);
            };
            alice.LocalCandidateReady += (cand, mid) =>
            {
                var sig = SyncCrypto.EncryptP2pSignal(keys, sessionId, aliceId, bobId, Interlocked.Increment(ref aliceSeq),
                    new P2pSignalPayload(P2pSignalPayload.KindCandidate, Candidate: cand, Mid: mid));
                var dec = SyncCrypto.DecryptP2pSignal(keys, sig);
                if (Volatile.Read(ref bobRemoteDescSet) != 0)
                    bob.AddRemoteCandidate(dec.Candidate!, dec.Mid ?? "0");
                else
                    pendingForBob.Enqueue((dec.Candidate!, dec.Mid ?? "0"));
            };

            bob.LocalDescriptionReady += (sdp, type) =>
            {
                var sig = SyncCrypto.EncryptP2pSignal(keys, sessionId, bobId, aliceId, Interlocked.Increment(ref bobSeq),
                    new P2pSignalPayload(type, Sdp: sdp));
                var dec = SyncCrypto.DecryptP2pSignal(keys, sig);
                Assert.True(alice.SetRemoteDescription(dec.Sdp!, dec.Kind));
                Volatile.Write(ref aliceRemoteDescSet, 1);
                while (pendingForAlice.TryDequeue(out var c))
                    alice.AddRemoteCandidate(c.Cand, c.Mid);
            };
            bob.LocalCandidateReady += (cand, mid) =>
            {
                var sig = SyncCrypto.EncryptP2pSignal(keys, sessionId, bobId, aliceId, Interlocked.Increment(ref bobSeq),
                    new P2pSignalPayload(P2pSignalPayload.KindCandidate, Candidate: cand, Mid: mid));
                var dec = SyncCrypto.DecryptP2pSignal(keys, sig);
                if (Volatile.Read(ref aliceRemoteDescSet) != 0)
                    alice.AddRemoteCandidate(dec.Candidate!, dec.Mid ?? "0");
                else
                    pendingForAlice.Enqueue((dec.Candidate!, dec.Mid ?? "0"));
            };

            var totalBytes = 3 * 1024 * 1024 + 12345; // ~3.01 MiB across 13 streaming chunks -> >100 32 KiB SCTP sub-frames
            var rawData = RandomNumberGenerator.GetBytes(totalBytes);
            var expectedSha = SyncCrypto.Sha256Hex(rawData);
            var chunkSize = ProtocolConstants.FileStreamChunkSizeBytes;
            var totalChunks = (totalBytes + chunkSize - 1) / chunkSize;
            var baseNonce = SyncCrypto.GenerateStreamBaseNonce();
            const string transferId = "tx-loopback-01";

            var aliceOpenTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var bobDoneTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var reassembler = new P2pFrameReassembler();
            using var receiverHasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long expectedChunk = 0;

            NativeDataChannel? bobDc = null;
            bob.DataChannelReceived += dc =>
            {
                bobDc = dc;
                dc.BinaryMessageReceived += raw =>
                {
                    var completed = reassembler.AddSubFrame(raw);
                    if (completed is null) return;
                    if (completed.Type == P2pFrameType.BinaryFileChunk)
                    {
                        var decoded = FileStreamCodec.DecodeChunkFrame(completed.Payload);
                        Assert.Equal(expectedChunk, decoded.Header.ChunkIndex);
                        var plain = SyncCrypto.DecryptFileChunk(
                            keys, baseNonce, transferId, aliceId,
                            decoded.Header.ChunkIndex, decoded.Header.IsFinal, decoded.CiphertextAndTag);
                        receiverHasher.AppendData(plain);
                        expectedChunk++;
                        if (decoded.Header.IsFinal)
                        {
                            bobDoneTcs.TrySetResult(Convert.ToHexString(receiverHasher.GetHashAndReset()).ToLowerInvariant());
                        }
                    }
                };
                dc.CheckInitialOpen();
            };

            using var aliceDc = alice.CreateDataChannel(ProtocolConstants.P2pDataChannelLabel, ProtocolConstants.P2pBufferedAmountLowWaterBytes);
            var bufferLowTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var bufferGate = new Lock();
            aliceDc.Opened += () => aliceOpenTcs.TrySetResult(true);
            aliceDc.BufferedAmountLow += () =>
            {
                lock (bufferGate)
                {
                    var prev = bufferLowTcs;
                    bufferLowTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    prev.TrySetResult(true);
                }
            };
            aliceDc.CheckInitialOpen();

            using var connectCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            Assert.True(await aliceOpenTcs.Task.WaitAsync(connectCts.Token));

            uint msgId = 0;
            for (var idx = 0; idx < totalChunks; idx++)
            {
                var offset = idx * chunkSize;
                var len = Math.Min(chunkSize, totalBytes - offset);
                var isFinal = idx == totalChunks - 1;
                var cipher = SyncCrypto.EncryptFileChunk(keys, baseNonce, transferId, aliceId, idx, isFinal, rawData.AsSpan(offset, len));
                var fileFrame = FileStreamCodec.EncodeChunkFrame(new FileChunkHeader(transferId, aliceId, idx, isFinal), cipher);
                var subFrames = P2pDataChannelCodec.SplitMessage(P2pFrameType.BinaryFileChunk, ++msgId, fileFrame);

                foreach (var sf in subFrames)
                {
                    while (aliceDc.GetBufferedAmount() >= ProtocolConstants.P2pBufferedAmountHighWaterBytes)
                    {
                        Task waitTask;
                        lock (bufferGate) waitTask = bufferLowTcs.Task;
                        await Task.WhenAny(waitTask, Task.Delay(50, connectCts.Token));
                    }
                    Assert.True(aliceDc.TrySendBinary(sf));
                }
            }

            var actualSha = await bobDoneTcs.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(expectedSha, actualSha);
            Assert.Equal(totalChunks, expectedChunk);

            bobDc?.Dispose();
        }
    }
}
