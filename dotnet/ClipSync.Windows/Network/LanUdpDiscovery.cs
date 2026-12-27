using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using ClipSync.Protocol.Crypto;
using ClipSync.Protocol.Discovery;
using ClipSync.Protocol.Wire;

namespace ClipSync.Windows.Network;

public sealed class LanUdpDiscovery : IAsyncDisposable
{
    private static readonly string[] ExcludedAdapterKeywords =
        ["vethernet", "wsl", "hyper-v", "docker", "vmware", "virtualbox", "loopback", "bluetooth", "teredo", "isatap"];

    private readonly int _udpPort;
    private readonly int _wsPort;
    private readonly string _deviceId;
    private readonly string _deviceName;
    private readonly DerivedKeys _keys;
    private readonly Func<(string RoomName, bool VisibleInLobby, int PeerCount)> _getRoomState;
    private readonly string _lanPublicRoomId = Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();

    private UdpClient? _udp;
    private CancellationTokenSource? _cts;
    private Task? _listenTask;
    private Task? _announceTask;

    public event Action<IPAddress, LanDiscoveryPacket>? PeerDiscovered;
    public event Action<IPAddress, LanDiscoveryPacket>? OpenPeerDiscovered;

    public LanUdpDiscovery(
        int udpPort,
        int wsPort,
        string deviceId,
        string deviceName,
        DerivedKeys keys,
        Func<(string RoomName, bool VisibleInLobby, int PeerCount)> getRoomState)
    {
        _udpPort = udpPort;
        _wsPort = wsPort;
        _deviceId = deviceId;
        _deviceName = deviceName;
        _keys = keys;
        _getRoomState = getRoomState;
    }

    public void Start()
    {
        _cts = new CancellationTokenSource();
        try
        {
            _udp = new UdpClient();
            _udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _udp.Client.Bind(new IPEndPoint(IPAddress.Any, _udpPort));
            _udp.EnableBroadcast = true;
        }
        catch
        {
            // Fallback to ephemeral port if 19528 is occupied, still able to broadcast announces.
            _udp?.Dispose();
            _udp = new UdpClient(0) { EnableBroadcast = true };
        }

        _listenTask = Task.Run(() => ListenLoopAsync(_cts.Token));
        _announceTask = Task.Run(() => AnnounceLoopAsync(_cts.Token));
    }

    public async Task BroadcastAnnounceNowAsync(CancellationToken ct = default)
    {
        if (_udp is null) return;
        var signedPayload = LanDiscoveryPacket.EncodeSigned(
            _keys,
            LanDiscoveryPacket.TypeAnnounce,
            _deviceId,
            _deviceName,
            ProtocolConstants.PlatformWindows,
            _wsPort);
        await BroadcastPayloadAsync(signedPayload, ct).ConfigureAwait(false);

        var (roomName, visible, peerCount) = _getRoomState();
        if (visible)
        {
            var openPayload = LanDiscoveryPacket.EncodeOpenDiscovery(
                LanDiscoveryPacket.TypeDiscoverAnnounce,
                string.Empty,
                _deviceId,
                _deviceName,
                ProtocolConstants.PlatformWindows,
                _wsPort,
                roomName: roomName,
                publicRoomId: _lanPublicRoomId,
                peerCount: Math.Max(1, peerCount));
            await BroadcastPayloadAsync(openPayload, ct).ConfigureAwait(false);
        }
    }

    public async Task ScanLanNowAsync(CancellationToken ct = default)
    {
        if (_udp is null) return;
        var (roomName, visible, peerCount) = _getRoomState();
        var openProbe = LanDiscoveryPacket.EncodeOpenDiscovery(
            LanDiscoveryPacket.TypeDiscoverProbe,
            string.Empty,
            _deviceId,
            _deviceName,
            ProtocolConstants.PlatformWindows,
            _wsPort,
            roomName: visible ? roomName : null,
            publicRoomId: visible ? _lanPublicRoomId : null,
            peerCount: visible ? Math.Max(1, peerCount) : null);
        var signedProbe = LanDiscoveryPacket.EncodeSigned(
            _keys,
            LanDiscoveryPacket.TypeProbe,
            _deviceId,
            _deviceName,
            ProtocolConstants.PlatformWindows,
            _wsPort);

        for (var i = 0; i < 2; i++)
        {
            await BroadcastPayloadAsync(openProbe, ct).ConfigureAwait(false);
            await BroadcastPayloadAsync(signedProbe, ct).ConfigureAwait(false);
            if (i == 0)
            {
                try { await Task.Delay(550, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private async Task BroadcastPayloadAsync(byte[] payload, CancellationToken ct)
    {
        if (_udp is null) return;
        var targets = new HashSet<IPAddress> { IPAddress.Broadcast };
        foreach (var (_, broadcast) in GetActiveLanSubnets())
            targets.Add(broadcast);

        foreach (var target in targets)
        {
            try
            {
                await _udp.SendAsync(payload, new IPEndPoint(target, _udpPort), ct).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort per-interface UDP broadcast.
            }
        }
    }

    public static string? GetPrimaryLanIp()
    {
        var candidates = GetActiveLanSubnets().Select(x => x.Address).ToList();
        var privateFirst = candidates.FirstOrDefault(IsRfc1918Private);
        return (privateFirst ?? candidates.FirstOrDefault())?.ToString();
    }

    private async Task ListenLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _udp is not null)
        {
            try
            {
                var result = await _udp.ReceiveAsync(ct).ConfigureAwait(false);

                if (LanDiscoveryPacket.TryDecodeOpenDiscovery(result.Buffer, out var openPkt) && openPkt is not null)
                {
                    if (string.Equals(openPkt.DeviceId, _deviceId, StringComparison.Ordinal))
                        continue;

                    if (openPkt.T == LanDiscoveryPacket.TypeDiscoverAnnounce)
                        OpenPeerDiscovered?.Invoke(result.RemoteEndPoint.Address, openPkt);

                    if (openPkt.T == LanDiscoveryPacket.TypeDiscoverProbe)
                    {
                        var (roomName, visible, peerCount) = _getRoomState();
                        if (visible)
                        {
                            var openReply = LanDiscoveryPacket.EncodeOpenDiscovery(
                                LanDiscoveryPacket.TypeDiscoverAnnounce,
                                string.Empty,
                                _deviceId,
                                _deviceName,
                                ProtocolConstants.PlatformWindows,
                                _wsPort,
                                roomName: roomName,
                                publicRoomId: _lanPublicRoomId,
                                peerCount: Math.Max(1, peerCount));
                            await _udp.SendAsync(openReply, result.RemoteEndPoint, ct).ConfigureAwait(false);
                        }
                    }
                    continue;
                }

                if (!LanDiscoveryPacket.TryDecodeAndVerify(result.Buffer, _keys, out var packet) || packet is null)
                    continue;
                if (string.Equals(packet.DeviceId, _deviceId, StringComparison.Ordinal))
                    continue;

                if (packet.T == LanDiscoveryPacket.TypeProbe)
                {
                    var reply = LanDiscoveryPacket.EncodeSigned(
                        _keys,
                        LanDiscoveryPacket.TypeAnnounce,
                        _deviceId,
                        _deviceName,
                        ProtocolConstants.PlatformWindows,
                        _wsPort);
                    await _udp.SendAsync(reply, result.RemoteEndPoint, ct).ConfigureAwait(false);
                }
                else if (packet.T == LanDiscoveryPacket.TypeAnnounce)
                {
                    PeerDiscovered?.Invoke(result.RemoteEndPoint.Address, packet);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                await Task.Delay(300, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task AnnounceLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await BroadcastAnnounceNowAsync(ct).ConfigureAwait(false);
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(12), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private static List<(IPAddress Address, IPAddress Broadcast)> GetActiveLanSubnets()
    {
        var result = new List<(IPAddress, IPAddress)>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

                var desc = $"{nic.Name} {nic.Description}".ToLowerInvariant();
                if (ExcludedAdapterKeywords.Any(k => desc.Contains(k))) continue;

                foreach (var uni in nic.GetIPProperties().UnicastAddresses)
                {
                    if (uni.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    if (IPAddress.IsLoopback(uni.Address)) continue;

                    var ipBytes = uni.Address.GetAddressBytes();
                    if (ipBytes[0] == 169 && ipBytes[1] == 254) continue; // link-local

                    var maskBytes = uni.IPv4Mask?.GetAddressBytes() ?? [255, 255, 255, 0];
                    var bcastBytes = new byte[4];
                    for (var i = 0; i < 4; i++)
                        bcastBytes[i] = (byte)(ipBytes[i] | ~maskBytes[i]);

                    result.Add((uni.Address, new IPAddress(bcastBytes)));
                }
            }
        }
        catch
        {
            // Ignore NIC enumeration errors.
        }
        return result;
    }

    private static bool IsRfc1918Private(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return b[0] == 10 ||
               (b[0] == 192 && b[1] == 168) ||
               (b[0] == 172 && b[1] >= 16 && b[1] <= 31);
    }

    public async ValueTask DisposeAsync()
    {
        if (_cts is not null)
        {
            await _cts.CancelAsync().ConfigureAwait(false);
            _cts.Dispose();
        }

        _udp?.Dispose();
        if (_listenTask is not null) { try { await _listenTask.ConfigureAwait(false); } catch { } }
        if (_announceTask is not null) { try { await _announceTask.ConfigureAwait(false); } catch { } }
    }
}
