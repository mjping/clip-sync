#!/usr/bin/env bash
# ClipSync.Relay Linux VPS 一键升级脚本（支持 SHA-256 校验与健康检查失败自动回滚）
# 用法示例：
#   sudo bash deploy/update-relay.sh
#   sudo bash deploy/update-relay.sh --version v2.1.0
#   sudo bash deploy/update-relay.sh --mirror https://gh-proxy.example.com/https://github.com/mjping/clip-sync/releases/latest/download

set -euo pipefail

REPO="mjping/clip-sync"
INSTALL_DIR="/opt/clipsync-relay"
SERVICE_NAME="clipsync-relay"
HEALTH_URL="http://127.0.0.1:8787/healthz"
TARGET_VERSION="latest"
MIRROR_BASE=""
FORCE=0

while [[ $# -gt 0 ]]; do
  case "$1" in
    --version)     TARGET_VERSION="$2"; shift 2 ;;
    --repo)        REPO="$2"; shift 2 ;;
    --dir)         INSTALL_DIR="$2"; shift 2 ;;
    --service)     SERVICE_NAME="$2"; shift 2 ;;
    --health-url)  HEALTH_URL="$2"; shift 2 ;;
    --mirror)      MIRROR_BASE="${2%/}"; shift 2 ;;
    --force)       FORCE=1; shift ;;
    -h|--help)
      echo "用法: $0 [--version latest|vX.Y.Z] [--repo owner/repo] [--dir /opt/clipsync-relay] [--service clipsync-relay] [--health-url http://127.0.0.1:8787/healthz] [--mirror <base_url>] [--force]"
      exit 0
      ;;
    *) echo "未知参数: $1" >&2; exit 1 ;;
  esac
done

if [[ -n "$MIRROR_BASE" ]]; then
  BASE_URL="$MIRROR_BASE"
elif [[ "$TARGET_VERSION" == "latest" ]]; then
  BASE_URL="https://github.com/${REPO}/releases/latest/download"
else
  BASE_URL="https://github.com/${REPO}/releases/download/${TARGET_VERSION}"
fi

TMP_DIR="$(mktemp -d)"
cleanup() { rm -rf "$TMP_DIR"; }
trap cleanup EXIT

echo "[1/5] 读取当前运行版本 (${HEALTH_URL})..."
CURRENT_JSON="$(curl -fsS --max-time 5 "$HEALTH_URL" || true)"
CURRENT_VER="$(printf '%s' "$CURRENT_JSON" | sed -n 's/.*"appVersion"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p')"
echo "      当前中转站版本: ${CURRENT_VER:-未知}"

echo "[2/5] 获取最新版本信息 (${BASE_URL}/latest.json)..."
curl -fsSL --max-time 20 "${BASE_URL}/latest.json" -o "${TMP_DIR}/latest.json"
REMOTE_VER="$(sed -n 's/.*"version"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' "${TMP_DIR}/latest.json" | head -n1)"
RELAY_FILE="$(sed -n '/"relay"[[:space:]]*:/,/}/s/.*"fileName"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' "${TMP_DIR}/latest.json" | head -n1)"
EXPECTED_SHA="$(sed -n '/"relay"[[:space:]]*:/,/}/s/.*"sha256"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' "${TMP_DIR}/latest.json" | head -n1)"
RELAY_FILE="${RELAY_FILE:-ClipSync-Relay-linux-x64.tar.gz}"

echo "      目标最新版本: ${REMOTE_VER:-未知} (${RELAY_FILE})"
if [[ "$FORCE" -eq 0 && -n "$CURRENT_VER" && -n "$REMOTE_VER" && "$CURRENT_VER" == "$REMOTE_VER" ]]; then
  echo "已是最新版本 v${CURRENT_VER}，无需升级（可加 --force 强制重装）。"
  exit 0
fi

echo "[3/5] 下载并校验 ${RELAY_FILE}..."
ARCHIVE_PATH="${TMP_DIR}/${RELAY_FILE}"
curl -fL --max-time 180 "${BASE_URL}/${RELAY_FILE}" -o "$ARCHIVE_PATH"

if [[ -n "$EXPECTED_SHA" ]]; then
  ACTUAL_SHA="$(sha256sum "$ARCHIVE_PATH" | awk '{print tolower($1)}')"
  EXPECTED_SHA_LC="$(printf '%s' "$EXPECTED_SHA" | tr '[:upper:]' '[:lower:]')"
  if [[ "$ACTUAL_SHA" != "$EXPECTED_SHA_LC" ]]; then
    echo "SHA-256 校验失败! 期望=${EXPECTED_SHA_LC} 实际=${ACTUAL_SHA}" >&2
    exit 1
  fi
  echo "      SHA-256 校验通过 (${ACTUAL_SHA:0:12}...)"
else
  echo "      警告: latest.json 未包含 relay.sha256，跳过哈希校验"
fi

EXTRACT_DIR="${TMP_DIR}/extract"
mkdir -p "$EXTRACT_DIR"
tar -xzf "$ARCHIVE_PATH" -C "$EXTRACT_DIR"
NEW_BIN="${EXTRACT_DIR}/ClipSync.Relay"
if [[ ! -f "$NEW_BIN" ]]; then
  echo "压缩包内未找到 ClipSync.Relay 可执行文件" >&2
  exit 1
fi
chmod +x "$NEW_BIN"

echo "[4/5] 备份旧版本并切换重启服务 (${SERVICE_NAME})..."
TARGET_BIN="${INSTALL_DIR}/ClipSync.Relay"
BACKUP_BIN="${INSTALL_DIR}/ClipSync.Relay.bak"
mkdir -p "$INSTALL_DIR"

if [[ -f "$TARGET_BIN" ]]; then
  cp -a "$TARGET_BIN" "$BACKUP_BIN"
fi

rollback_and_exit() {
  local reason="$1"
  echo "${reason}，正在自动回滚到旧版本..." >&2
  if [[ -f "$BACKUP_BIN" ]]; then
    mv -f "$BACKUP_BIN" "$TARGET_BIN"
    if systemctl restart "$SERVICE_NAME"; then
      echo "已回滚并重启旧版本，请检查 journalctl -u ${SERVICE_NAME} -n 50。" >&2
    else
      echo "已恢复旧版二进制，但重启 ${SERVICE_NAME} 仍失败，请立即检查 journalctl -u ${SERVICE_NAME} -n 50。" >&2
    fi
  else
    echo "未找到旧版本备份 (${BACKUP_BIN})，无法自动回滚，请检查 journalctl -u ${SERVICE_NAME} -n 50。" >&2
  fi
  exit 1
}

# 先拷到同目录临时名再 mv，确保原子替换且避免 ETXTBSY
cp -a "$NEW_BIN" "${TARGET_BIN}.new"
mv -f "${TARGET_BIN}.new" "$TARGET_BIN"
if ! systemctl restart "$SERVICE_NAME"; then
  rollback_and_exit "新版本服务重启失败 (${SERVICE_NAME})"
fi

echo "[5/5] 健康检查探活 (${HEALTH_URL})..."
HEALTH_OK=0
for i in $(seq 1 15); do
  sleep 1
  if RESP="$(curl -fsS --max-time 3 "$HEALTH_URL" 2>/dev/null)" && printf '%s' "$RESP" | grep -q '"status"[[:space:]]*:[[:space:]]*"ok"'; then
    NEW_LIVE_VER="$(printf '%s' "$RESP" | sed -n 's/.*"appVersion"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p')"
    echo "升级成功! 当前在线版本: v${NEW_LIVE_VER:-${REMOTE_VER}}"
    HEALTH_OK=1
    break
  fi
done

if [[ "$HEALTH_OK" -ne 1 ]]; then
  rollback_and_exit "新版本健康检查失败"
fi
