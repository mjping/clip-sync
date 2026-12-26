using System.Buffers.Binary;
using System.Text.Json;

namespace ClipSync.Protocol.Wire;

public sealed record DecodedFileChunkFrame(FileChunkHeader Header, byte[] CiphertextAndTag);

public static class FileStreamCodec
{
    public const int MaxEncryptedChunkBytes = ProtocolConstants.FileStreamChunkSizeBytes + 16;

    public static byte[] EncodeChunkFrame(FileChunkHeader header, ReadOnlySpan<byte> ciphertextAndTag)
    {
        ValidateHeader(header);
        if (ciphertextAndTag.Length < 17 || ciphertextAndTag.Length > MaxEncryptedChunkBytes)
            throw new ArgumentOutOfRangeException(nameof(ciphertextAndTag), $"Invalid encrypted file chunk size: {ciphertextAndTag.Length}");

        var headerBytes = JsonSerializer.SerializeToUtf8Bytes(header, ProtocolJson.Options);
        if (headerBytes.Length > ushort.MaxValue)
            throw new InvalidOperationException("File chunk header exceeds 65535 bytes.");

        var frame = new byte[1 + 2 + headerBytes.Length + ciphertextAndTag.Length];
        frame[0] = ProtocolConstants.BinaryFrameTypeFileChunk;
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(1, 2), (ushort)headerBytes.Length);
        headerBytes.CopyTo(frame, 3);
        ciphertextAndTag.CopyTo(frame.AsSpan(3 + headerBytes.Length));
        return frame;
    }

    public static DecodedFileChunkFrame DecodeChunkFrame(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < 4)
            throw new InvalidDataException("File stream binary frame too short.");
        if (frame[0] != ProtocolConstants.BinaryFrameTypeFileChunk)
            throw new InvalidDataException($"Unexpected file stream frame type: 0x{frame[0]:X2}");

        var headerLen = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(1, 2));
        if (3 + headerLen > frame.Length)
            throw new InvalidDataException("File stream frame header length out of bounds.");

        var header = JsonSerializer.Deserialize<FileChunkHeader>(frame.Slice(3, headerLen), ProtocolJson.Options)
                     ?? throw new InvalidDataException("Null file stream chunk header.");

        ValidateHeader(header);

        var dataLen = frame.Length - 3 - headerLen;
        if (dataLen < 17 || dataLen > MaxEncryptedChunkBytes)
            throw new InvalidDataException($"Invalid encrypted file chunk size: {dataLen}");

        var ciphertextAndTag = frame.Slice(3 + headerLen, dataLen).ToArray();
        return new DecodedFileChunkFrame(header, ciphertextAndTag);
    }

    public static void ValidateOffer(FileOfferMessage offer)
    {
        if (string.IsNullOrWhiteSpace(offer.TransferId) || string.IsNullOrWhiteSpace(offer.SenderId))
            throw new InvalidDataException("Missing transferId or senderId in file_offer.");
        if (offer.TotalBytes <= 0)
            throw new InvalidDataException($"Invalid file_offer totalBytes: {offer.TotalBytes}");
        if (offer.ChunkSize <= 0 || offer.ChunkSize > ProtocolConstants.FileStreamChunkSizeBytes)
            throw new InvalidDataException($"Invalid file_offer chunkSize: {offer.ChunkSize}");

        var expectedChunks = (offer.TotalBytes + offer.ChunkSize - 1) / offer.ChunkSize;
        if (offer.TotalChunks != expectedChunks || offer.TotalChunks <= 0)
            throw new InvalidDataException($"Invalid file_offer totalChunks: {offer.TotalChunks} (expected {expectedChunks})");
        if (string.IsNullOrWhiteSpace(offer.BaseNonce) || string.IsNullOrWhiteSpace(offer.EncryptedMeta))
            throw new InvalidDataException("Missing baseNonce or encryptedMeta in file_offer.");
    }

    private static void ValidateHeader(FileChunkHeader header)
    {
        if (string.IsNullOrWhiteSpace(header.TransferId) || string.IsNullOrWhiteSpace(header.SenderId))
            throw new InvalidDataException("Missing transferId or senderId in file chunk header.");
        if (header.ChunkIndex < 0)
            throw new InvalidDataException($"Invalid file chunkIndex: {header.ChunkIndex}");
    }
}
