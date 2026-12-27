using System.Text;
using System.Text.Json;
using ClipSync.Protocol.Crypto;
using ClipSync.Protocol.Wire;

namespace ClipSync.Protocol.Discovery;

public sealed record LanDiscoveryPacket(
    string T,
    int V,
    string GroupId,
    string DeviceId,
    string DeviceName,
    string Platform,
    int WsPort,
    long Ts,
    string Sig,
    string? RoomName = null,
    string? PublicRoomId = null,
    int? PeerCount = null)
{
    public const string TypeAnnounce = "announce";
    public const string TypeProbe = "probe";
    public const string TypeDiscoverProbe = "discover_probe";
    public const string TypeDiscoverAnnounce = "discover_announce";

    public static byte[] EncodeOpenDiscovery(
        string type,
        string groupId,
        string deviceId,
        string deviceName,
        string platform,
        int wsPort,
        long? tsMs = null,
        string? roomName = null,
        string? publicRoomId = null,
        int? peerCount = null)
    {
        if (type is not (TypeDiscoverProbe or TypeDiscoverAnnounce))
            throw new ArgumentException($"Unsupported open discovery type: {type}", nameof(type));

        var ts = tsMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var pkt = new LanDiscoveryPacket(
            type,
            ProtocolConstants.ProtocolVersion,
            groupId ?? string.Empty,
            deviceId,
            deviceName,
            platform,
            wsPort,
            ts,
            string.Empty,
            roomName,
            publicRoomId,
            peerCount);
        return Encoding.UTF8.GetBytes(JsonSerializer.Serialize(pkt, ProtocolJson.Options));
    }

    public static bool TryDecodeOpenDiscovery(
        ReadOnlySpan<byte> datagram,
        out LanDiscoveryPacket? packet,
        long? nowMs = null)
    {
        packet = null;
        if (datagram.Length == 0 || datagram.Length > 4096)
            return false;

        try
        {
            var decoded = JsonSerializer.Deserialize<LanDiscoveryPacket>(datagram, ProtocolJson.Options);
            if (decoded is null)
                return false;
            if (decoded.V != ProtocolConstants.ProtocolVersion)
                return false;
            if (decoded.T is not (TypeDiscoverProbe or TypeDiscoverAnnounce))
                return false;
            if (string.IsNullOrWhiteSpace(decoded.DeviceId))
                return false;
            if (decoded.WsPort is < 0 or > 65535)
                return false;

            var now = nowMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (Math.Abs(now - decoded.Ts) > ProtocolConstants.DiscoveryReplayWindowMs)
                return false;

            packet = decoded;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static byte[] EncodeSigned(
        DerivedKeys keys,
        string type,
        string deviceId,
        string deviceName,
        string platform,
        int wsPort,
        long? tsMs = null)
    {
        var ts = tsMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var sig = SyncCrypto.ComputeDiscoverySignature(keys.AuthKey, type, keys.GroupId, deviceId, wsPort, ts);
        var pkt = new LanDiscoveryPacket(
            type,
            ProtocolConstants.ProtocolVersion,
            keys.GroupId,
            deviceId,
            deviceName,
            platform,
            wsPort,
            ts,
            sig);
        return Encoding.UTF8.GetBytes(JsonSerializer.Serialize(pkt, ProtocolJson.Options));
    }

    public static bool TryDecodeAndVerify(
        ReadOnlySpan<byte> datagram,
        DerivedKeys keys,
        out LanDiscoveryPacket? packet,
        long? nowMs = null)
    {
        packet = null;
        if (datagram.Length == 0 || datagram.Length > 4096)
            return false;

        try
        {
            var decoded = JsonSerializer.Deserialize<LanDiscoveryPacket>(datagram, ProtocolJson.Options);
            if (decoded is null)
                return false;

            if (decoded.V != ProtocolConstants.ProtocolVersion)
                return false;
            if (decoded.T is not (TypeAnnounce or TypeProbe))
                return false;
            if (!string.Equals(decoded.GroupId, keys.GroupId, StringComparison.OrdinalIgnoreCase))
                return false;
            if (string.IsNullOrWhiteSpace(decoded.DeviceId))
                return false;

            var now = nowMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (Math.Abs(now - decoded.Ts) > ProtocolConstants.DiscoveryReplayWindowMs)
                return false;

            var expected = SyncCrypto.ComputeDiscoverySignature(
                keys.AuthKey,
                decoded.T,
                decoded.GroupId,
                decoded.DeviceId,
                decoded.WsPort,
                decoded.Ts);

            if (!SyncCrypto.VerifyHexSignature(expected, decoded.Sig))
                return false;

            packet = decoded;
            return true;
        }
        catch
        {
            return false;
        }
    }
}
