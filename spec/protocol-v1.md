# ClipSync Protocol v1 Specification

## 1. Key Derivation (HKDF-SHA256)

Given a UTF-8 `syncKey` (recommended: 32 CSPRNG bytes encoded as Base64Url without padding, 43 chars):

- `salt` = UTF-8 bytes of `"clipsync-v1-salt"`
- `groupId` = lowercase hex of `HKDF-SHA256(ikm=UTF8(syncKey.trim()), salt, info="clipsync-v1-group", length=16)` (32 hex chars)
- `authKey` = `HKDF-SHA256(ikm=UTF8(syncKey.trim()), salt, info="clipsync-v1-auth", length=32)` (32 bytes)
- `encKey`  = `HKDF-SHA256(ikm=UTF8(syncKey.trim()), salt, info="clipsync-v1-enc", length=32)` (32 bytes)

`syncKey` is never sent over the network.

## 2. Plaintext Payload & AES-256-GCM Encryption

### Plaintext Layout
`[1 byte version = 0x01][2 bytes big-endian uint16 metaJsonLen][metaJson UTF-8][rawPayloadBytes]`

`metaJson`:
```json
{
  "eventId": "01948a12bc34-a1b2c3d4",
  "senderId": "win-1234",
  "senderName": "My-PC",
  "ts": 1735100000000,
  "kind": "text",
  "mime": "text/plain;charset=utf-8",
  "sha256": "<64 lowercase hex chars of SHA-256(rawPayloadBytes)>"
}
```

Size limits:
- `kind = "text"`: `rawPayloadBytes` <= 2 MiB (2,097,152 bytes)
- `kind = "image"`: `rawPayloadBytes` <= 10 MiB (10,485,760 bytes), `mime` in `image/png`, `image/jpeg`, `image/webp`

### AEAD Encryption
- Algorithm: `AES-256-GCM`, 12-byte random nonce, 16-byte authentication tag appended to ciphertext (`ciphertext || tag`).
- AAD: UTF-8 bytes of `"v1|" + groupId + "|" + eventId + "|" + senderId + "|" + kind`.

## 3. Unified WebSocket Framing (LAN WS & Relay WSS)

Both LAN direct connections (`ws://<lan-ip>:19527/ws`) and Relay connections (`wss://<host>/ws`) use the exact same protocol.

### 3.1 Text Frames (Control Messages)

1. Server -> Client (`challenge`):
   `{"t":"challenge","v":1,"nonce":"<base64 32 bytes>","serverTime":1735100000000,"serverDeviceId":"<optional>"}`
2. Client -> Server (`auth`):
   `{"t":"auth","v":1,"groupId":"<32 hex>","deviceId":"<id>","deviceName":"<name>","platform":"windows|android","latestEventId":"<optional>","latestTs":0,"sig":"<hex HMAC-SHA256(authKey, nonce + '|' + groupId + '|' + deviceId + '|' + platform)>"}`
3. Server -> Client (`auth_ok` or `auth_err`):
   `{"t":"auth_ok","v":1,"sessionId":"<id>","serverDeviceId":"<optional>","serverSig":"<optional hex HMAC-SHA256(authKey, 'srv|' + nonce + '|' + groupId + '|' + serverDeviceId)>","peers":[...],"latestMeta":{...}|null}`
   `{"t":"auth_err","v":1,"code":"INVALID_AUTH","message":"..."}`
4. Presence (`peers`):
   `{"t":"peers","peers":[{"deviceId":"...","deviceName":"...","platform":"windows|android"}]}`
5. Heartbeat (`ping` / `pong`):
   `{"t":"ping","seq":1,"ts":1735100000000}` -> `{"t":"pong","seq":1,"ts":1735100000000}`
   - Client ping interval: 20s (Windows) / 25s (Android)
   - Pong timeout: 10s
   - Server read idle timeout: 60s
6. Delivery ACK (`ack`):
   `{"t":"ack","eventId":"...","receiverId":"...","ts":1735100000000}`
7. Reconnect Backfill (`pull_latest`):
   `{"t":"pull_latest","eventId":"..."}`

### 3.2 Binary Frames (Encrypted Clipboard Chunks)

Format:
`[1 byte frameType = 0x01][2 bytes big-endian uint16 headerJsonLen][headerJson UTF-8][chunkCipherBytes]`

`headerJson`:
```json
{
  "eventId": "01948a12bc34-a1b2c3d4",
  "senderId": "win-1234",
  "ts": 1735100000000,
  "kind": "image",
  "totalSize": 524304,
  "chunkIndex": 0,
  "totalChunks": 3,
  "nonce": "<base64 12 bytes>",
  "excludeDeviceIds": ["android-5678"],
  "isBackfill": false
}
```

- Chunk payload size: max 256 KiB (262,144 bytes).
- Receiver reassembles all chunks for `eventId`, validates `totalSize <= 10,551,296`, decrypts via AES-256-GCM, checks `sha256`, applies clipboard, and replies `ack`.

## 4. LAN UDP Discovery (Port 19528)

JSON UTF-8 datagram:
```json
{
  "t": "announce",
  "v": 1,
  "groupId": "<32 hex>",
  "deviceId": "win-1234",
  "deviceName": "My-PC",
  "platform": "windows",
  "wsPort": 19527,
  "ts": 1735100000000,
  "sig": "<hex HMAC-SHA256(authKey, 'lan|' + t + '|' + groupId + '|' + deviceId + '|' + wsPort + '|' + ts)>"
}
```
- `t` is `"announce"` (Windows server broadcasts & responds) or `"probe"` (Android/Windows searches for peers).
- Reject packets with `|now - ts| > 300000` ms or invalid HMAC.

## 5. QR Pairing URI

`clipsync://pair?v=1&k=<urlEncodedSyncKey>&r=<urlEncodedRelayUrl>&lan=<urlEncodedLanHostPort>`
