#!/bin/sh
PW="${LITEMIND_NAS_PASSWORD:?请先设置环境变量 LITEMIND_NAS_PASSWORD}"
D=/vol1/@appcenter/cyberzero.litemind/client
SRC=/tmp/LiteMind.Client-2026.12.10.19-win-x64.exe
printf '%s\n' "$PW" | sudo -S -p '' mkdir -p "$D"
printf '%s\n' "$PW" | sudo -S -p '' cp "$SRC" "$D/"
printf '%s\n' "$PW" | sudo -S -p '' chown cyberzero.litemind:cyberzero.litemind "$D"/*.exe
ls -la "$D"
