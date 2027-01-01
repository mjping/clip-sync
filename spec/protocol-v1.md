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

### 3.3 Streaming File Transfer (Unlimited Size, Frame `0x02`)

Files are streamed chunk-by-chunk with per-chunk AES-256-GCM authentication and sliding-window backpressure (constant memory, no size cap, zero relay buffering):

1. **Per-transfer Base Nonce & Nonce Derivation**:
   - Sender generates random 12-byte `baseNonce` per `transferId`.
   - `deriveStreamNonce(baseNonce, domainByte, seq64)` XORs `domainByte` into `baseNonce[3]` and big-endian unsigned 64-bit `seq64` into `baseNonce[4..11]`:
     - `domainByte = 0x01, seq = 0`: encrypts `FileStreamMeta` JSON inside `file_offer` (`AAD = "v1|file-offer|" + groupId + "|" + transferId + "|" + senderId`).
     - `domainByte = 0x02, seq = chunkIndex`: encrypts each 256 KiB plaintext chunk in binary frame `0x02` (`AAD = "v1|file-chunk|" + groupId + "|" + transferId + "|" + senderId + "|" + chunkIndex + "|" + (isFinal ? 1 : 0)`).
     - `domainByte = 0x03, seq = totalChunks`: encrypts `FileStreamFinal` JSON (`sha256`, `totalBytes`, `totalChunks`) inside `file_done` (`AAD = "v1|file-done|" + groupId + "|" + transferId + "|" + senderId + "|" + totalBytes + "|" + totalChunks`).
2. **Control Frames**:
   - `file_offer`: `{"t":"file_offer","transferId":"...","senderId":"...","ts":...,"totalBytes":...,"chunkSize":262144,"totalChunks":...,"baseNonce":"<b64>","encryptedMeta":"<b64>","excludeDeviceIds":[...]}`
   - `file_ack`: `{"t":"file_ack","transferId":"...","senderId":"...","receiverId":"...","ackedChunk":-1,"accepted":true,"completed":false}` (`ackedChunk=-1` accepts offer; receiver ACKs every 4 chunks and sets `completed=true` after committing file on `file_done`).
   - `file_done`: `{"t":"file_done","transferId":"...","senderId":"...","totalBytes":...,"totalChunks":...,"encryptedFinal":"<b64>"}`
   - `file_cancel`: `{"t":"file_cancel","transferId":"...","senderId":"...","actorId":"...","targetDeviceId":"...","reason":"..."}`
3. **Binary Frame `0x02`**:
   - `[1 byte frameType = 0x02][2 bytes big-endian uint16 headerJsonLen][headerJson UTF-8][chunkCiphertextAndTag]`
   - `headerJson`: `{"transferId":"...","senderId":"...","chunkIndex":0,"isFinal":false}`
   - Sliding window: max 8 unacked chunks (2 MiB) in flight. Relay forwards `0x02` and `file_*` directly without buffering or modifying `LatestMeta`.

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
- Open LAN discovery uses `"discover_probe"` / `"discover_announce"` (without HMAC or secrets; broadcasts only `deviceId`, `deviceName`, `platform`, `wsPort`, and one-way `groupId`) so users can list all LAN ClipSync devices before pairing and manually choose which peer to connect or pair with.

## 5. QR & LAN ECDH Pairing

- QR Pairing URI: `clipsync://pair?v=1&k=<urlEncodedSyncKey>&r=<urlEncodedRelayUrl>&lan=<urlEncodedLanHostPort>`
- Interactive LAN Pairing (over `ws://<lan-ip>:19527/ws`): after server `challenge`, client sends `pair_req` (with ephemeral P-256 X.509 SPKI public key), server replies `pair_verify` (with its ephemeral P-256 public key), both derive a 6-digit SAS code and HKDF-SHA256 `pairKey`; upon explicit user confirmation on the server, server sends `pair_ok` with AES-256-GCM encrypted `PairSecretsPayload(syncKey, relayUrl, relayToken)`.

## 6. P2P File Transfer Signaling & DataChannel Sub-Framing (`p2p_v1`)

1. **Capability Negotiation & Optional Built-in STUN**:
   - Clients advertise optional `capabilities: ["p2p_v1"]` in `auth`; Relay echoes sanitized `capabilities` in `auth_ok.peers` and `peers` broadcasts.
   - If Relay runs its optional built-in RFC 5389 UDP STUN responder (`CLIPSYNC_STUN_UDP_PORT`), `auth_ok` includes `stunPort`.
2. **End-to-End Encrypted Signaling (`p2p_signal`)**:
   - `{"t":"p2p_signal","sessionId":"...","senderId":"...","targetDeviceId":"...","seq":1,"nonce":"<b64 12B>","encryptedPayload":"<b64 AES-256-GCM>"}`
   - `AAD = UTF8("v1|p2p-signal|" + groupId + "|" + sessionId + "|" + senderId + "|" + targetDeviceId + "|" + seq)`.
   - Plaintext JSON: `{"kind":"offer|answer|candidate|reject|close","sdp":"...","candidate":"...","mid":"...","reason":"..."}`.
   - Relay validates `senderId == session.DeviceId`, enforces size/rate limits, and forwards strictly within the same `GroupRoom` to `targetDeviceId`.
3. **WebRTC DataChannel (`clipsync-file-v1`) Sub-Framing**:
   - Every SCTP binary message uses a 9-byte big-endian header: `[1B type][4B uint32 messageId][2B uint16 partIndex][2B uint16 totalParts][payload <= 32768B]`.
   - `type`: `0x01` (UTF-8 file control JSON), `0x02` (raw `FileStreamCodec` `0x02` binary chunk frame), `0x03` (8B keepalive ping), `0x04` (8B keepalive pong).
