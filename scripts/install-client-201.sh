#!/bin/sh
PW="${LITEMIND_NAS_PASSWORD:?请先设置环境变量 LITEMIND_NAS_PASSWORD}"
D=/vol1/@appcenter/cyberzero.litemind/client
printf '%s\n' "$PW" | sudo -S -p '' mv /tmp/LiteMind.Client-2026.12.11.34-win-x64.exe "$D"/
printf '%s\n' "$PW" | sudo -S -p '' chown cyberzero.litemind:cyberzero.litemind "$D"/LiteMind.Client-2026.12.11.34-win-x64.exe
printf '%s\n' "$PW" | sudo -S -p '' rm -f "$D"/LiteMind.Client-2026.12.11.33-win-x64.exe
ls -la "$D"/
