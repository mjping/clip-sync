# ClipSync

轻量、高可靠的 **Android ↔ Windows** 剪贴板与文件跨端加密同步工具。

## AI 一键部署

如果你正在使用具备终端操作能力的 AI 助手（如 Claude Code、Codex、Cursor、Antigravity 等），直接复制下方提示词发给 AI，即可自动完成自建中转站部署与客户端引导（仅局域网同步可直接前往 [GitHub Releases](https://github.com/mjping/clip-sync/releases/latest) 下载 Windows 与 Android 客户端，无需服务器）：

```text
请帮我部署并配置 ClipSync（仓库地址：https://github.com/mjping/clip-sync）：

1. 先向我确认本次需要的范围以及必要信息：
   - 仅同局域网使用：无需服务器，直接帮我从 GitHub Releases 最新版下载并安装 Windows（ClipSync-Windows-win-x64.zip）和 Android（ClipSync-Android.apk）客户端。
   - 需要跨网/5G 同步（部署自建中转站）：请向我询问 Linux VPS 的 SSH 连接信息、用于中转的域名（如 clip.example.com），以及偏好部署方式（推荐：从 Releases 下载 ClipSync-Relay-linux-x64.tar.gz 配合 deploy/clipsync-relay.service 运行；或使用 deploy/docker-compose.yml）。
2. 部署中转站时请自动完成以下步骤：
   - 将服务监听在 127.0.0.1:8787，自动生成一个高强度随机的 CLIPSYNC_ACCESS_TOKEN（如我只想私用且关闭公开房间大厅，再设置 CLIPSYNC_ENABLE_ROOM_LOBBY=false）。
   - 参考仓库 deploy/Caddyfile 或 deploy/nginx-ws.conf 配置 HTTPS 反向代理（正确转发 /ws 的 WebSocket 升级头与 /healthz）。
   - 启动服务并执行健康检查，确认 https://<我的域名>/healthz 返回 {"status":"ok",...}。
3. 全部完成后，输出可直接复制到客户端的中转地址（wss://<我的域名>/ws）、生成的访问令牌，以及客户端下载链接与后续「扫码进房 / 授权 Shizuku」的简明步骤。
```

## 核心特性

- **双通道无缝协同**：同局域网走直连（零外网流量，HMAC 认证 UDP 自动发现 + 上次 IP 快速直连）；跨网或 5G 自动回退自建轻量中转站，局域网 ACK 超时（文本 2s / 图片 8s）瞬时补发中转。
- **防假在线与快速恢复**：应用层 Ping/Pong 心跳探活、指数退避重连、系统切网 / 休眠唤醒即时恢复，彻底杜绝僵尸连接。
- **纯文本 + 图片（≤ 10MB）**：全链路统一 RFC 6455 WebSocket 协议，256 KB 分片传输大图，无奇怪限速器逻辑。
- **端到端零明文加密**：单一口令经 HKDF-SHA256 派生 `groupId` / `authKey` / `encKey`，载荷使用 AES-256-GCM 端到端加密，中转站纯内存缓存最新 1 条密文（重连自动补同步最新 1 条），零数据库依赖。
- **Android 10+ 后台无感同步**：原生 Kotlin + **Shizuku `UserService`**（UID 2000 反射适配 Android 10~15+ `IClipboard` 及图片 `content://` URI）；Shizuku 未激活时自动降级为「下拉快捷磁贴 / 通知栏一键发送 / 系统分享 / 切回前台检测」兜底。

## 目录结构

- `spec/`：Wire Protocol v1 规范与 OpenSSL/.NET/Kotlin 三端一致的测试向量 `protocol-vectors.json`
- `dotnet/ClipSync.Protocol`：共享协议、HKDF/HMAC/AES-256-GCM 加解密、分片与防回环核心库
- `dotnet/ClipSync.Relay`：.NET 10 极简纯内存 WebSocket 中转服务
- `dotnet/ClipSync.Windows`：Windows 原生 WPF + 系统托盘客户端（免管理员权限，支持二维码配对与开机自启）
- `android/`：Android 原生 Kotlin 客户端（Shizuku 后台监听 + 快捷磁贴 + 二维码扫码）
- `deploy/`：Relay 的 `Dockerfile`、`docker-compose.yml`、Nginx / Caddy 反代配置与 `systemd` 单元

## 构建与测试

### 1. 构建并测试 .NET 全量项目（Protocol + Relay + Windows）

```powershell
dotnet test ClipSync.sln -c Release
```

发布 Windows 单文件（依赖本机 .NET 10 Desktop Runtime）或自包含目录：

```powershell
dotnet publish dotnet\ClipSync.Windows\ClipSync.Windows.csproj -c Release -r win-x64 --self-contained false -o publish\windows
```

### 2. 部署自建中转站（VPS）

**方式 A：Docker Compose（推荐）**

```bash
cd deploy
docker compose up -d --build
```

配合 `deploy/Caddyfile` 或 `deploy/nginx-ws.conf` 挂载 HTTPS，客户端中转地址填写 `wss://你的域名/ws`。

**方式 B：Linux 自包含单文件二进制**

```powershell
dotnet publish dotnet\ClipSync.Relay\ClipSync.Relay.csproj -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -o publish\relay-linux
```

将 `publish/relay-linux/ClipSync.Relay` 上传至 VPS `/opt/clipsync-relay/` 并参考 `deploy/clipsync-relay.service` 启用。

可选安全环境变量：
- `CLIPSYNC_ACCESS_TOKEN`：中转站访问令牌（设置后客户端需在「中转访问令牌」填写相同值）
- `CLIPSYNC_ALLOWED_GROUPS`：允许接入的 `groupId` 白名单（逗号分隔，可在 Windows 或 Android 的「系统设置 → 高级选项」中复制组 ID）

### 3. 构建 Android APK 与单测

```powershell
cd android
gradle testDebugUnitTest assembleDebug
```

产物位于 `android\app\build\outputs\apk\debug\app-debug.apk`。

## 快速上手

1. 运行 Windows 客户端 `ClipSync.exe`。需要跨网同步时，在「系统设置 → 跨网中转」中配置中转地址和可选的访问令牌，保存后再配对。
2. 打开「设备配对」，选择一种方式连接其他设备。
   - **扫码配对**。手机安装 `app-debug.apk`，在「配对」页扫描电脑上的二维码，自动导入配对口令和连接信息。
   - **口令配对**。在已配对的设备上点击「复制口令」，在另一台设备的配对页输入相同口令，点击「保存并重连」。跨网使用时，两端还需配置同一中转站。
   - **局域网配对**。在局域网设备列表中选择目标电脑，按提示核对数字并确认。
3. 在手机激活 **Shizuku**（无线调试或 Root），在 ClipSync 顶部点击**授权 Shizuku**，并点击底部**申请忽略电池优化**。
4. （可选）将「同步剪贴板」添加到系统下拉快捷磁贴，即使未开启 Shizuku 也能随时一键将手机剪贴板推到电脑。
