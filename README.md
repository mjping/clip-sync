# ClipSync

轻量、端到端加密的 **Android ↔ Windows** 剪贴板与文件跨端同步工具。

## 🤖 AI 一键部署

将下方提示词发给具备终端能力的 AI 助手（Claude Code / Codex / Cursor / Antigravity 等），即可自动引导部署与配置：

```text
请帮我部署并配置 ClipSync（https://github.com/mjping/clip-sync）：

1. 先向我确认使用方式：
   - 仅同局域网使用：无需服务器，帮我从 GitHub Releases 最新版下载并安装 Windows（便携版 ClipSyncApp-win-Portable.zip 或安装版 ClipSyncApp-win-Setup.exe）和 Android（ClipSync-Android.apk）客户端。
   - 需要跨网 / 5G 同步（自建中转站）：询问我 Linux VPS 的 SSH 信息、域名（如 clip.example.com），以及部署方式（推荐从 Releases 下载 ClipSync-Relay-linux-x64.tar.gz 配合 deploy/clipsync-relay.service，或使用 deploy/docker-compose.yml）。
2. 部署中转站时自动完成：
   - 监听 127.0.0.1:8787，自动生成高强度随机 CLIPSYNC_ACCESS_TOKEN（若仅私用且无需公开大厅，同时设 CLIPSYNC_ENABLE_ROOM_LOBBY=false）。
   - 参考 deploy/Caddyfile 或 deploy/nginx-ws.conf 配置 HTTPS 反向代理（转发 /ws WebSocket 与 /healthz）。
   - 启动并校验 https://<域名>/healthz 返回 {"status":"ok",...}。
3. 完成后输出客户端可用的 wss://<域名>/ws 地址、访问令牌、Releases 下载链接，以及扫码进房和后台无感同步（内置无线调试 / Shizuku / 电脑 ADB）激活步骤。
```

## 核心特性

- **局域网优先 + 中转热备**：同局域网直连零外网流量；跨网 / 5G 自动走自建轻量中转站，局域网超时瞬时补发。
- **剪贴板与流式传文件**：实时同步文本与图片（≤ 10MB），文件走加密分片流式直传与完整性校验。
- **房间大厅与扫码进房**：支持房间名管理、大厅公开/私密切换、一键扫码进房，以及临时关闭剪贴板（仅传文件）。
- **端到端零明文加密**：单一口令经 HKDF-SHA256 派生密钥，载荷 AES-256-GCM 加密，中转站纯内存无数据库。
- **Android 10+ 后台无感同步（免装 Shizuku 可用）**：手机端设置页直接提供「**无线调试** / **电脑 USB** / **Shizuku**」三段式一键切换；电脑端 Windows 客户端内置「**USB 一键激活**」（自动探测或按需下载官方 ADB，无需配环境变量、无需敲命令行），三种方式效果完全一致，未激活时支持下拉磁贴 / 通知栏 / 系统分享兜底。

## 快速开始

1. 前往 [GitHub Releases](https://github.com/mjping/clip-sync/releases/latest) 下载 `ClipSyncApp-win-Portable.zip`（便携版）或 `ClipSyncApp-win-Setup.exe`（安装版），以及 `ClipSync-Android.apk`（Android 客户端）。
2. （可选，跨网同步）部署自建中转站后，在客户端「设置」填入 `wss://你的域名/ws` 与访问令牌。
3. 在 Windows「房间」页打开二维码，用手机扫码进房；手机端在「设置 → 后台无感同步」直接选择 **无线调试**（免电脑/免装 Shizuku）、**电脑 USB**（插线在 Windows 端点「USB 一键激活」）或 **Shizuku**，并忽略电池优化即可后台无感同步。

## 自建中转站

- **Docker Compose**：`cd deploy && docker compose up -d --build`
- **Linux 单文件**：下载 Releases 中的 `ClipSync-Relay-linux-x64.tar.gz`，配合 `deploy/clipsync-relay.service` 运行。
- **HTTPS 反代**：参考 `deploy/Caddyfile` 或 `deploy/nginx-ws.conf`，客户端填写 `wss://你的域名/ws`。
- **常用环境变量**：
  - `CLIPSYNC_ACCESS_TOKEN`：中转站访问令牌（强烈建议设置）
  - `CLIPSYNC_ENABLE_ROOM_LOBBY`：是否启用公开房间大厅（默认 `true`，仅私用可设 `false`）
  - `CLIPSYNC_ALLOWED_GROUPS`：可选，逗号分隔的 `groupId` 白名单
  - `CLIPSYNC_STUN_UDP_PORT`：可选，设为 `3478`（并开放 UDP 3478 端口）即可开启中转站内置轻量无状态 STUN 服务，协助跨网大文件 P2P 打洞直连（无需额外部署 `coturn`，未配置时客户端自动使用内置国内公共 STUN 并支持自定义，打洞失败自动回退中转）

## 从源码构建

```powershell
# 测试全量 .NET 项目
dotnet test ClipSync.sln -c Release

# 发布 Windows 单文件
dotnet publish dotnet\ClipSync.Windows\ClipSync.Windows.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o publish\windows-win-x64

# 构建 Android APK
cd android && gradle testDebugUnitTest assembleDebug
```

## 开源协议

本项目基于 [MIT License](LICENSE) 开源。
