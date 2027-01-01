using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace ClipSync.Relay.Hub;

/// <summary>
/// 轻量无状态 RFC 5389 STUN Binding 编解码器（支持 IPv4、IPv6 与 IPv4-mapped IPv6 的 XOR-MAPPED-ADDRESS 响应）。
/// </summary>
public static class StunPacketCodec
{
    public const ushort BindingRequestType = 0x0001;
    public const ushort BindingSuccessResponseType = 0x0101;
    public const uint MagicCookie = 0x2112A442;
    public const ushort AttrXorMappedAddress = 0x0020;
    public const int HeaderBytes = 20;

    public static bool TryBuildBindingResponse(
        ReadOnlySpan<byte> request,
        IPEndPoint remoteEndPoint,
        out byte[] response)
    {
        response = [];
        if (request.Length < HeaderBytes)
            return false;

        var msgType = BinaryPrimitives.ReadUInt16BigEndian(request.Slice(0, 2));
        if (msgType != BindingRequestType)
            return false;

        var msgLen = BinaryPrimitives.ReadUInt16BigEndian(request.Slice(2, 2));
        if ((msgLen & 0x03) != 0 || HeaderBytes + msgLen > request.Length)
            return false;

        var cookie = BinaryPrimitives.ReadUInt32BigEndian(request.Slice(4, 4));
        if (cookie != MagicCookie)
            return false;

        var address = remoteEndPoint.Address;
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        var isIpv4 = address.AddressFamily == AddressFamily.InterNetwork;
        var isIpv6 = address.AddressFamily == AddressFamily.InterNetworkV6;
        if (!isIpv4 && !isIpv6)
            return false;

        var addrBytes = address.GetAddressBytes();
        var attrValueLen = isIpv4 ? 8 : 20; // 1B reserved + 1B family + 2B xPort + 4B/16B xAddr
        var attrTotalLen = 4 + attrValueLen;
        response = new byte[HeaderBytes + attrTotalLen];

        // STUN header
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(0, 2), BindingSuccessResponseType);
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(2, 2), (ushort)attrTotalLen);
        BinaryPrimitives.WriteUInt32BigEndian(response.AsSpan(4, 4), MagicCookie);
        request.Slice(8, 12).CopyTo(response.AsSpan(8, 12)); // Echo 96-bit Transaction ID

        // XOR-MAPPED-ADDRESS attribute
        var attr = response.AsSpan(HeaderBytes);
        BinaryPrimitives.WriteUInt16BigEndian(attr.Slice(0, 2), AttrXorMappedAddress);
        BinaryPrimitives.WriteUInt16BigEndian(attr.Slice(2, 2), (ushort)attrValueLen);
        attr[4] = 0x00;
        attr[5] = isIpv4 ? (byte)0x01 : (byte)0x02;

        var xPort = (ushort)((ushort)remoteEndPoint.Port ^ (ushort)(MagicCookie >> 16));
        BinaryPrimitives.WriteUInt16BigEndian(attr.Slice(6, 2), xPort);

        Span<byte> xorMask = stackalloc byte[16];
        BinaryPrimitives.WriteUInt32BigEndian(xorMask.Slice(0, 4), MagicCookie);
        request.Slice(8, 12).CopyTo(xorMask.Slice(4, 12));

        for (var i = 0; i < addrBytes.Length; i++)
            attr[8 + i] = (byte)(addrBytes[i] ^ xorMask[i]);

        return true;
    }

    public static byte[] BuildBindingRequest(ReadOnlySpan<byte> transactionId)
    {
        if (transactionId.Length != 12)
            throw new ArgumentException("STUN transaction ID must be 12 bytes.", nameof(transactionId));

        var packet = new byte[HeaderBytes];
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(0, 2), BindingRequestType);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2, 2), 0);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4, 4), MagicCookie);
        transactionId.CopyTo(packet.AsSpan(8, 12));
        return packet;
    }

    public static bool TryParseXorMappedAddress(
        ReadOnlySpan<byte> response,
        ReadOnlySpan<byte> expectedTransactionId,
        out IPEndPoint? mappedEndPoint)
    {
        mappedEndPoint = null;
        if (response.Length < HeaderBytes || expectedTransactionId.Length != 12)
            return false;
        if (BinaryPrimitives.ReadUInt16BigEndian(response.Slice(0, 2)) != BindingSuccessResponseType)
            return false;
        if (BinaryPrimitives.ReadUInt32BigEndian(response.Slice(4, 4)) != MagicCookie)
            return false;
        if (!response.Slice(8, 12).SequenceEqual(expectedTransactionId))
            return false;

        var msgLen = BinaryPrimitives.ReadUInt16BigEndian(response.Slice(2, 2));
        if (HeaderBytes + msgLen > response.Length)
            return false;

        Span<byte> xorMask = stackalloc byte[16];
        BinaryPrimitives.WriteUInt32BigEndian(xorMask.Slice(0, 4), MagicCookie);
        expectedTransactionId.CopyTo(xorMask.Slice(4, 12));

        var pos = HeaderBytes;
        var end = HeaderBytes + msgLen;
        while (pos + 4 <= end)
        {
            var attrType = BinaryPrimitives.ReadUInt16BigEndian(response.Slice(pos, 2));
            var attrLen = BinaryPrimitives.ReadUInt16BigEndian(response.Slice(pos + 2, 2));
            pos += 4;
            if (pos + attrLen > end)
                return false;

            if (attrType == AttrXorMappedAddress && attrLen >= 8)
            {
                var family = response[pos + 1];
                var xPort = BinaryPrimitives.ReadUInt16BigEndian(response.Slice(pos + 2, 2));
                var port = (ushort)(xPort ^ (ushort)(MagicCookie >> 16));
                var addrLen = family == 0x01 ? 4 : family == 0x02 ? 16 : 0;
                if (addrLen > 0 && attrLen >= 4 + addrLen)
                {
                    var rawAddr = new byte[addrLen];
                    for (var i = 0; i < addrLen; i++)
                        rawAddr[i] = (byte)(response[pos + 4 + i] ^ xorMask[i]);
                    mappedEndPoint = new IPEndPoint(new IPAddress(rawAddr), port);
                    return true;
                }
            }

            var padded = (attrLen + 3) & ~3;
            pos += padded;
        }

        return false;
    }
}
