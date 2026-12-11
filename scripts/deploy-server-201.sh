#!/bin/sh
PW="${LITEMIND_NAS_PASSWORD:?请先设置环境变量 LITEMIND_NAS_PASSWORD}"
SVC=cyberzero.litemind
DIR=/vol1/@appcenter/$SVC
printf '%s\n' "$PW" | sudo -S -p '' appcenter-cli stop "$SVC"
printf '%s\n' "$PW" | sudo -S -p '' cp /tmp/litemind-server-new "$DIR"/litemind-server
printf '%s\n' "$PW" | sudo -S -p '' chown "$SVC":"$SVC" "$DIR"/litemind-server
printf '%s\n' "$PW" | sudo -S -p '' chmod +x "$DIR"/litemind-server
printf '%s\n' "$PW" | sudo -S -p '' appcenter-cli start "$SVC"
sleep 4
echo "--- health ---"
curl -s http://127.0.0.1:7801/api/health
echo
echo "--- binary ---"
ls -la "$DIR"/litemind-server
