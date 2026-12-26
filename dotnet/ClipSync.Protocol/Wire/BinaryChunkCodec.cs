using System.Buffers.Binary;
using System.Text.Json;

namespace ClipSync.Protocol.Wire;

public sealed record DecodedChunkFrame(ChunkHeader Header, byte[] ChunkData);

public sealed record ReassembledTransfer(EncryptedBlobEnvelope Envelope, ChunkHeader LastHeader);

public static class BinaryChunkCodec
{
    public static IReadOnlyList<byte[]> SplitIntoFrames(
        EncryptedBlobEnvelope envelope,
        IReadOnlyList<string>? excludeDeviceIds = null,
        bool isBackfill = false,
        int chunkSize = ProtocolConstants.ChunkSizeBytes)
    {
        if (chunkSize <= 0 || chunkSize > ProtocolConstants.ChunkSizeBytes)
            throw new ArgumentOutOfRangeException(nameof(chunkSize));
        if (envelope.CiphertextAndTag.Length == 0 || envelope.CiphertextAndTag.Length > ProtocolConstants.MaxEncryptedBlobBytes)
            throw new InvalidOperationException($"Encrypted blob size out of range: {envelope.CiphertextAndTag.Length}");

        var totalSize = envelope.CiphertextAndTag.Length;
        var totalChunks = (totalSize + chunkSize - 1) / chunkSize;
        var nonceB64 = Convert.ToBase64String(envelope.Nonce);
        var exclude = excludeDeviceIds is { Count: > 0 } ? excludeDeviceIds.ToList() : null;
        var frames = new List<byte[]>(totalChunks);

        for (var i = 0; i < totalChunks; i++)
        {
            var offset = i * chunkSize;
            var len = Math.Min(chunkSize, totalSize - offset);
            var header = new ChunkHeader(
                envelope.EventId,
                envelope.SenderId,
                envelope.Ts,
                envelope.Kind,
                totalSize,
                i,
                totalChunks,
                nonceB64,
                i == 0 ? exclude : null,
                isBackfill);

            var headerBytes = JsonSerializer.SerializeToUtf8Bytes(header, ProtocolJson.Options);
            if (headerBytes.Length > ushort.MaxValue)
                throw new InvalidOperationException("Chunk header exceeds 65535 bytes.");

            var frame = new byte[1 + 2 + headerBytes.Length + len];
            frame[0] = ProtocolConstants.BinaryFrameTypeClipChunk;
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(1, 2), (ushort)headerBytes.Length);
            headerBytes.CopyTo(frame, 3);
            Buffer.BlockCopy(envelope.CiphertextAndTag, offset, frame, 3 + headerBytes.Length, len);
            frames.Add(frame);
        }

        return frames;
    }

    public static DecodedChunkFrame DecodeFrame(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < 4)
            throw new InvalidDataException("Binary frame too short.");
        if (frame[0] != ProtocolConstants.BinaryFrameTypeClipChunk)
            throw new InvalidDataException($"Unsupported binary frame type: 0x{frame[0]:X2}");

        var headerLen = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(1, 2));
        if (3 + headerLen > frame.Length)
            throw new InvalidDataException("Binary frame header length out of bounds.");

        var header = JsonSerializer.Deserialize<ChunkHeader>(frame.Slice(3, headerLen), ProtocolJson.Options)
                     ?? throw new InvalidDataException("Null chunk header.");

        ValidateHeader(header);

        var dataLen = frame.Length - 3 - headerLen;
        if (dataLen <= 0 || dataLen > ProtocolConstants.ChunkSizeBytes)
            throw new InvalidDataException($"Invalid chunk payload size: {dataLen}");

        var chunkData = frame.Slice(3 + headerLen, dataLen).ToArray();
        return new DecodedChunkFrame(header, chunkData);
    }

    private static void ValidateHeader(ChunkHeader header)
    {
        if (string.IsNullOrWhiteSpace(header.EventId) || string.IsNullOrWhiteSpace(header.SenderId))
            throw new InvalidDataException("Missing eventId or senderId in chunk header.");
        if (!ProtocolConstants.IsSupportedKind(header.Kind))
            throw new InvalidDataException($"Unsupported clipboard kind: {header.Kind}");
        if (header.TotalSize <= 0 || header.TotalSize > ProtocolConstants.MaxEncryptedBlobBytes)
            throw new InvalidDataException($"TotalSize out of bounds: {header.TotalSize}");
        if (header.TotalChunks <= 0 || header.TotalChunks > ProtocolConstants.MaxTotalChunks)
            throw new InvalidDataException($"TotalChunks out of bounds: {header.TotalChunks}");
        if (header.ChunkIndex < 0 || header.ChunkIndex >= header.TotalChunks)
            throw new InvalidDataException($"ChunkIndex out of bounds: {header.ChunkIndex}/{header.TotalChunks}");
    }
}

public sealed class ChunkReassembler
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, PartialTransfer> _transfers = new(StringComparer.Ordinal);
    private readonly int _maxConcurrent;
    private readonly TimeSpan _timeout;

    public ChunkReassembler(int maxConcurrent = 8, int timeoutMs = ProtocolConstants.ReassemblyTimeoutMs)
    {
        _maxConcurrent = maxConcurrent;
        _timeout = TimeSpan.FromMilliseconds(timeoutMs);
    }

    public ReassembledTransfer? AddFrame(ReadOnlySpan<byte> frame, DateTimeOffset? nowUtc = null)
    {
        var decoded = BinaryChunkCodec.DecodeFrame(frame);
        return AddChunk(decoded, nowUtc);
    }

    public ReassembledTransfer? AddChunk(DecodedChunkFrame decoded, DateTimeOffset? nowUtc = null)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        var header = decoded.Header;

        if (header.TotalChunks == 1)
        {
            if (decoded.ChunkData.Length != header.TotalSize)
                throw new InvalidDataException($"Single-chunk length mismatch: {decoded.ChunkData.Length} != {header.TotalSize}");

            var nonce = DecodeNonce(header.Nonce);
            var env = new EncryptedBlobEnvelope(
                header.EventId,
                header.SenderId,
                header.Ts,
                header.Kind,
                nonce,
                decoded.ChunkData);
            return new ReassembledTransfer(env, header);
        }

        lock (_gate)
        {
            PruneExpiredLocked(now);

            if (!_transfers.TryGetValue(header.EventId, out var transfer))
            {
                if (_transfers.Count >= _maxConcurrent)
                {
                    var oldestKey = _transfers.OrderBy(kv => kv.Value.UpdatedAt).First().Key;
                    _transfers.Remove(oldestKey);
                }

                transfer = new PartialTransfer(header, DecodeNonce(header.Nonce), now);
                _transfers[header.EventId] = transfer;
            }
            else
            {
                if (transfer.TotalSize != header.TotalSize ||
                    transfer.TotalChunks != header.TotalChunks ||
                    !string.Equals(transfer.SenderId, header.SenderId, StringComparison.Ordinal))
                {
                    _transfers.Remove(header.EventId);
                    throw new InvalidDataException("Conflicting chunk header metadata for same eventId.");
                }
            }

            transfer.SetChunk(header.ChunkIndex, decoded.ChunkData, now);
            if (!transfer.IsComplete)
                return null;

            _transfers.Remove(header.EventId);
            var assembled = transfer.Assemble();
            var envelope = new EncryptedBlobEnvelope(
                transfer.EventId,
                transfer.SenderId,
                transfer.Ts,
                transfer.Kind,
                transfer.Nonce,
                assembled);

            return new ReassembledTransfer(envelope, header);
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _transfers.Clear();
        }
    }

    private void PruneExpiredLocked(DateTimeOffset now)
    {
        List<string>? expired = null;
        foreach (var kv in _transfers)
        {
            if (now - kv.Value.UpdatedAt > _timeout)
            {
                expired ??= [];
                expired.Add(kv.Key);
            }
        }

        if (expired is null) return;
        foreach (var key in expired)
            _transfers.Remove(key);
    }

    private static byte[] DecodeNonce(string nonceB64)
    {
        var nonce = Convert.FromBase64String(nonceB64);
        if (nonce.Length != 12)
            throw new InvalidDataException($"Invalid nonce length: {nonce.Length}");
        return nonce;
    }

    private sealed class PartialTransfer
    {
        private readonly byte[]?[] _chunks;
        private int _receivedCount;
        private int _accumulatedBytes;

        public string EventId { get; }
        public string SenderId { get; }
        public long Ts { get; }
        public string Kind { get; }
        public int TotalSize { get; }
        public int TotalChunks { get; }
        public byte[] Nonce { get; }
        public DateTimeOffset UpdatedAt { get; private set; }
        public bool IsComplete => _receivedCount == TotalChunks;

        public PartialTransfer(ChunkHeader first, byte[] nonce, DateTimeOffset now)
        {
            EventId = first.EventId;
            SenderId = first.SenderId;
            Ts = first.Ts;
            Kind = first.Kind;
            TotalSize = first.TotalSize;
            TotalChunks = first.TotalChunks;
            Nonce = nonce;
            UpdatedAt = now;
            _chunks = new byte[TotalChunks][];
        }

        public void SetChunk(int index, byte[] data, DateTimeOffset now)
        {
            UpdatedAt = now;
            if (_chunks[index] is not null)
                return;

            _accumulatedBytes += data.Length;
            if (_accumulatedBytes > TotalSize)
                throw new InvalidDataException($"Reassembled bytes exceed declared totalSize ({_accumulatedBytes} > {TotalSize}).");

            _chunks[index] = data;
            _receivedCount++;
        }

        public byte[] Assemble()
        {
            if (_accumulatedBytes != TotalSize)
                throw new InvalidDataException($"Reassembled size mismatch: {_accumulatedBytes} != {TotalSize}");

            var result = new byte[TotalSize];
            var offset = 0;
            for (var i = 0; i < TotalChunks; i++)
            {
                var chunk = _chunks[i] ?? throw new InvalidDataException($"Missing chunk {i}");
                Buffer.BlockCopy(chunk, 0, result, offset, chunk.Length);
                offset += chunk.Length;
            }

            return result;
        }
    }
}
