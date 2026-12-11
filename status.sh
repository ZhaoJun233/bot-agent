#!/bin/sh
# Universal trampoline for standard Linux (Ubuntu, Debian, CentOS, etc.) and Termux
if [ -z "$BASH_VERSION" ]; then
    if command -v bash >/dev/null 2>&1; then
        exec bash "$0" "$@"
    else
        echo "Error: bash is required." >&2
        exit 1
    fi
fi
set -euo pipefail

DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
PID_FILE="$DIR/runtime/bot-agent.pid"
PID=""

echo "=== Bot Agent 运行状态 ==="
if [ -f "$PID_FILE" ]; then
    PID=$(cat "$PID_FILE" 2>/dev/null || true)
    if [ -n "$PID" ] && kill -0 "$PID" 2>/dev/null; then
        echo "[+] 状态: 运行中 (PID: $PID)"
    else
        echo "[-] 状态: 未运行 (PID 文件残留)"
    fi
else
    echo "[-] 状态: 未运行"
fi

read_port() {
    awk -F= '/^(BOTAGENT_HEALTH_PORT|HEALTH_PORT)=/ {gsub(/["[:space:]]/, "", $2); if ($2 ~ /^[0-9]+$/) ports[$1]=$2}
        END {print (("BOTAGENT_HEALTH_PORT" in ports) ? ports["BOTAGENT_HEALTH_PORT"] : ports["HEALTH_PORT"])}'
}
DETECTED_PORT=""
if [[ "$PID" =~ ^[0-9]+$ && -r "/proc/$PID/environ" ]]; then
    DETECTED_PORT=$(tr '\0' '\n' < "/proc/$PID/environ" | read_port)
fi

# 3. 再次从 .env 中读取配置
if [ -z "$DETECTED_PORT" ] && [ -f "$DIR/.env" ]; then
    DETECTED_PORT=$(read_port < "$DIR/.env")
fi

PORT="${DETECTED_PORT:-${BOTAGENT_HEALTH_PORT:-${HEALTH_PORT:-18245}}}"
echo ""

if [ "$PORT" = "0" ]; then
    echo "=== HTTP 探针 ==="
    echo "[*] Web 面板与健康检查已关闭 (端口设为 0)"
else
    echo "=== HTTP 探针 (端口: $PORT) ==="
    for probe in healthz readyz; do
        if code=$(curl -s -m 2 -o /dev/null -w '%{http_code}' "http://127.0.0.1:${PORT}/$probe"); then
            echo "/$probe: HTTP $code"
        else
            echo "/$probe: 无法连接"
        fi
    done
fi
