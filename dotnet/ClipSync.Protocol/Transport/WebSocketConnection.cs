using System.Net.WebSockets;
using System.Text;
using ClipSync.Protocol.Wire;

namespace ClipSync.Protocol.Transport;

public readonly record struct WsIncomingMessage(WebSocketMessageType MessageType, byte[] Payload)
{
    public string AsUtf8Text() => Encoding.UTF8.GetString(Payload);
}

public sealed class WebSocketConnection : IAsyncDisposable
{
    private readonly WebSocket _socket;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private int _disposed;

    public WebSocketConnection(WebSocket socket)
    {
        _socket = socket;
    }

    public bool IsOpen => _socket.State == WebSocketState.Open && Volatile.Read(ref _disposed) == 0;

    public async Task SendTextAsync(string text, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        await SendRawAsync(bytes, WebSocketMessageType.Text, ct).ConfigureAwait(false);
    }

    public async Task SendBinaryAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        await SendRawAsync(data, WebSocketMessageType.Binary, ct).ConfigureAwait(false);
    }

    public async Task SendControlAsync<T>(T message, CancellationToken ct)
    {
        var json = ControlMessageParser.Serialize(message);
        await SendTextAsync(json, ct).ConfigureAwait(false);
    }

    private async Task SendRawAsync(ReadOnlyMemory<byte> payload, WebSocketMessageType type, CancellationToken ct)
    {
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_socket.State != WebSocketState.Open)
                throw new WebSocketException("WebSocket is not open.");

            await _socket.SendAsync(payload, type, endOfMessage: true, ct).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public async Task<WsIncomingMessage?> ReceiveMessageAsync(int readTimeoutMs, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (readTimeoutMs > 0)
            timeoutCts.CancelAfter(readTimeoutMs);

        var buffer = new byte[16 * 1024];
        using var ms = new MemoryStream();

        while (true)
        {
            var result = await _socket.ReceiveAsync(buffer, timeoutCts.Token).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                await TryCloseAsync(WebSocketCloseStatus.NormalClosure, "peer_closed").ConfigureAwait(false);
                return null;
            }

            if (ms.Length + result.Count > ProtocolConstants.MaxWsFrameBytes)
                throw new InvalidDataException($"Incoming WebSocket message exceeds limit ({ProtocolConstants.MaxWsFrameBytes} bytes).");

            if (result.Count > 0)
                ms.Write(buffer, 0, result.Count);

            if (result.EndOfMessage)
                return new WsIncomingMessage(result.MessageType, ms.ToArray());
        }
    }

    public async Task TryCloseAsync(WebSocketCloseStatus status, string description)
    {
        try
        {
            if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _socket.CloseOutputAsync(status, description, cts.Token).ConfigureAwait(false);
            }
        }
        catch
        {
            // Ignore close errors on already-broken sockets.
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        await TryCloseAsync(WebSocketCloseStatus.NormalClosure, "dispose").ConfigureAwait(false);
        _socket.Dispose();
        _sendLock.Dispose();
    }
}
