using System.Net;
using System.Net.Sockets;

namespace ClipSync.Relay.Hub;

/// <summary>
/// 中转站可选内置的轻量无状态 UDP STUN 服务（默认关闭，通过 CLIPSYNC_STUN_UDP_PORT 开启，无需额外部署 coturn）。
/// </summary>
public sealed class StunUdpHostedService : BackgroundService
{
    private readonly RelayOptions _options;
    private readonly ILogger<StunUdpHostedService> _logger;
    private UdpClient? _udp;

    public int? ActivePort { get; private set; }

    public StunUdpHostedService(RelayOptions options, ILogger<StunUdpHostedService> logger)
    {
        _options = options;
        _logger = logger;
    }

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        if (_options.StunUdpPort is <= 0 or > 65535)
        {
            ActivePort = null;
            return Task.CompletedTask;
        }

        try
        {
            _udp = BindDualStackOrIpv4(_options.StunUdpPort);
            var localEp = (IPEndPoint)_udp.Client.LocalEndPoint!;
            ActivePort = localEp.Port;
            _logger.LogInformation("Built-in UDP STUN responder listening on port {Port} (DualStack={DualStack})",
                ActivePort, _udp.Client.AddressFamily == AddressFamily.InterNetworkV6 && _udp.Client.DualMode);
            return base.StartAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            ActivePort = null;
            try { _udp?.Dispose(); } catch { }
            _udp = null;
            _logger.LogWarning(ex, "Failed to bind built-in UDP STUN on port {Port}; continuing without built-in STUN.", _options.StunUdpPort);
            return Task.CompletedTask;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var udp = _udp;
        if (udp is null) return;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var received = await udp.ReceiveAsync(stoppingToken).ConfigureAwait(false);
                if (StunPacketCodec.TryBuildBindingResponse(received.Buffer, received.RemoteEndPoint, out var response))
                {
                    await udp.SendAsync(response, received.RemoteEndPoint, stoppingToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException ex)
            {
                _logger.LogDebug(ex, "Transient UDP STUN socket error.");
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Unexpected error handling UDP STUN datagram.");
            }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        ActivePort = null;
        try { _udp?.Dispose(); } catch { }
        _udp = null;
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    private static UdpClient BindDualStackOrIpv4(int port)
    {
        try
        {
            var dual = new UdpClient(AddressFamily.InterNetworkV6);
            dual.Client.DualMode = true;
            dual.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            dual.Client.Bind(new IPEndPoint(IPAddress.IPv6Any, port));
            return dual;
        }
        catch
        {
            var v4 = new UdpClient(AddressFamily.InterNetwork);
            v4.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            v4.Client.Bind(new IPEndPoint(IPAddress.Any, port));
            return v4;
        }
    }
}
