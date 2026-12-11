#!/bin/sh
# 用法：deploy-client-201.sh <客户端安装包文件名>
# 从 /tmp 复制安装包到飞牛 appcenter 的客户端目录（服务端「默认下载」读取该目录）。
# 例：deploy-client-201.sh LiteMind.Client-2026.12.11.36-win-x64.exe
set -u
NAME="${1:-}"
if [ -z "$NAME" ]; then
    echo "用法: $0 <客户端安装包文件名>（需先上传到 /tmp）" >&2
    exit 1
fi
SRC="/tmp/$NAME"
if [ ! -f "$SRC" ]; then
    echo "找不到 $SRC，请先把安装包上传到 /tmp" >&2
    exit 1
fi
PW="${LITEMIND_NAS_PASSWORD:?请先设置环境变量 LITEMIND_NAS_PASSWORD}"
D=/vol1/@appcenter/cyberzero.litemind/client
printf '%s\n' "$PW" | sudo -S -p '' mkdir -p "$D"
printf '%s\n' "$PW" | sudo -S -p '' cp "$SRC" "$D/"
printf '%s\n' "$PW" | sudo -S -p '' chown cyberzero.litemind:cyberzero.litemind "$D/$NAME"
ls -la "$D"
