using System.IO;
using System.Net.WebSockets;
using ClipSync.Protocol.Crypto;
using ClipSync.Protocol.Transport;
using ClipSync.Protocol.Wire;

namespace ClipSync.Windows.Network;

public static class LanPairingClient
{
    public static async Task<PairSecretsPayload> PairWithHostAsync(
        string host,
        int wsPort,
        string localDeviceId,
        string localDeviceName,
        Action<string, string>? onSasCodeReady,
        CancellationToken ct)
    {
        var uri = new Uri($"ws://{host}:{wsPort}/ws");
        using var ws = new ClientWebSocket();
        using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            connectCts.CancelAfter(ProtocolConstants.ConnectTimeoutMs);
            await ws.ConnectAsync(uri, connectCts.Token).ConfigureAwait(false);
        }

        await using var conn = new WebSocketConnection(ws);

        var challengeRaw = await conn.ReceiveMessageAsync(10_000, ct).ConfigureAwait(false);
        if (challengeRaw is null || challengeRaw.Value.MessageType != WebSocketMessageType.Text)
            throw new IOException("未收到对端握手挑战帧");

        var challenge = ControlMessageParser.Deserialize<ChallengeMessage>(challengeRaw.Value.AsUtf8Text());

        using var clientKp = SyncCrypto.CreatePairingKeyPair();
        var clientPubSpki = SyncCrypto.ExportPairingPublicKey(clientKp);

        await conn.SendControlAsync(
            PairRequestMessage.Create(localDeviceId, localDeviceName, ProtocolConstants.PlatformWindows, Convert.ToBase64String(clientPubSpki)),
            ct).ConfigureAwait(false);

        var verifyRaw = await conn.ReceiveMessageAsync(10_000, ct).ConfigureAwait(false);
        if (verifyRaw is null || verifyRaw.Value.MessageType != WebSocketMessageType.Text)
            throw new IOException("未收到对端配对公钥响应");

        var verifyJson = verifyRaw.Value.AsUtf8Text();
        var verifyType = ControlMessageParser.PeekType(verifyJson);
        if (verifyType == "pair_err")
        {
            var err = ControlMessageParser.Deserialize<PairErrorMessage>(verifyJson);
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(err.Message) ? err.Code : err.Message);
        }
        if (verifyType != "pair_verify")
            throw new IOException($"意外的配对响应: {verifyType}");

        var verify = ControlMessageParser.Deserialize<PairVerifyMessage>(verifyJson);
        var serverPubSpki = Convert.FromBase64String(verify.PubKey);
        var sharedSecret = SyncCrypto.DerivePairingSharedSecret(clientKp, serverPubSpki);
        var sasCode = SyncCrypto.ComputePairingSasCode(sharedSecret, challenge.Nonce, clientPubSpki, serverPubSpki);

        onSasCodeReady?.Invoke(sasCode, verify.ServerDeviceName);

        var resultRaw = await conn.ReceiveMessageAsync(65_000, ct).ConfigureAwait(false);
        if (resultRaw is null || resultRaw.Value.MessageType != WebSocketMessageType.Text)
            throw new IOException("等待对端确认超时或连接已断开");

        var resultJson = resultRaw.Value.AsUtf8Text();
        var resultType = ControlMessageParser.PeekType(resultJson);
        if (resultType == "pair_err")
        {
            var err = ControlMessageParser.Deserialize<PairErrorMessage>(resultJson);
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(err.Message) ? err.Code : err.Message);
        }
        if (resultType != "pair_ok")
            throw new IOException($"意外的配对结果: {resultType}");

        var ok = ControlMessageParser.Deserialize<PairOkMessage>(resultJson);
        return SyncCrypto.DecryptPairSecrets(
            sharedSecret,
            challenge.Nonce,
            clientPubSpki,
            serverPubSpki,
            localDeviceId,
            verify.ServerDeviceId,
            Convert.FromBase64String(ok.Nonce),
            Convert.FromBase64String(ok.EncryptedPayload));
    }
}
