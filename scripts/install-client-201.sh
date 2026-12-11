#!/bin/sh
# 用法：install-client-201.sh <客户端安装包文件名>
# 把 /tmp 下的安装包移动到 appcenter 客户端目录，并清理同目录的旧版安装包。
# 例：install-client-201.sh LiteMind.Client-2026.12.11.36-win-x64.exe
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
printf '%s\n' "$PW" | sudo -S -p '' mv "$SRC" "$D/"
printf '%s\n' "$PW" | sudo -S -p '' chown cyberzero.litemind:cyberzero.litemind "$D/$NAME"
# 清理旧版安装包，保留本次安装的版本
for f in "$D"/LiteMind.Client-*.exe; do
    [ -e "$f" ] || continue
    [ "$(basename "$f")" = "$NAME" ] && continue
    echo "清理旧版: $(basename "$f")"
    printf '%s\n' "$PW" | sudo -S -p '' rm -f "$f"
done
ls -la "$D"/
