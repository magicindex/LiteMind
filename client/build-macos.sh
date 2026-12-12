#!/usr/bin/env bash
# 在 macOS 上构建「弱机智能 LiteMind」客户端并打包成 .app + zip。
#
# 用法：
#   ./build-macos.sh              # 构建 Intel 版（osx-x64）
#   ./build-macos.sh osx-arm64    # 构建 Apple Silicon 版
#
# 前置：安装 .NET 8 SDK（https://dotnet.microsoft.com/download/dotnet/8.0）。
# 产物：dist/LiteMind-<版本>-<RID>.zip，解压后把 LiteMind.app 拖到「应用程序」即可。
# 说明：脚本用 ad-hoc 签名（codesign -s -），首次打开若被拦截，
#       在「系统设置 → 隐私与安全性」点「仍要打开」，或执行：
#       xattr -dr com.apple.quarantine /Applications/LiteMind.app
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
APP_PROJ="$ROOT/src/LiteMind.Client.App"
DIST="$ROOT/../dist"

RID="${1:-osx-x64}"
VERSION="$(grep -o '<Version>[^<]*' "$APP_PROJ/LiteMind.Client.App.csproj" | head -1 | cut -d'>' -f2)"
PUBLISH="$DIST/macos-publish-$RID"
APP="$DIST/macOS/LiteMind.app"

echo "==> 版本 $VERSION · 目标 $RID"
rm -rf "$PUBLISH" "$APP"
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"

dotnet publish "$APP_PROJ" -c Release -r "$RID" --self-contained true \
  -p:PublishSingleFile=false -p:PublishTrimmed=false \
  -o "$PUBLISH"

cp -R "$PUBLISH/"* "$APP/Contents/MacOS/"
if [ -f "$APP/Contents/MacOS/LiteMind.Client.App" ]; then
  mv "$APP/Contents/MacOS/LiteMind.Client.App" "$APP/Contents/MacOS/LiteMind"
fi
chmod +x "$APP/Contents/MacOS/LiteMind"

# 图标：用 sips + iconutil 从 png 生成 icns（macOS 自带工具）。
ICONSET="$DIST/litemind.iconset"
rm -rf "$ICONSET"
mkdir -p "$ICONSET"
SRC_PNG="$APP_PROJ/Assets/litemind.png"
for size in 16 32 128 256 512; do
  sips -z "$size" "$size" "$SRC_PNG" --out "$ICONSET/icon_${size}x${size}.png" >/dev/null
  double=$((size * 2))
  sips -z "$double" "$double" "$SRC_PNG" --out "$ICONSET/icon_${size}x${size}@2x.png" >/dev/null
done
iconutil -c icns "$ICONSET" -o "$APP/Contents/Resources/litemind.icns"
rm -rf "$ICONSET"

cat > "$APP/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>CFBundleName</key>
    <string>LiteMind</string>
    <key>CFBundleDisplayName</key>
    <string>弱机智能 LiteMind</string>
    <key>CFBundleIdentifier</key>
    <string>com.cyberzero.litemind</string>
    <key>CFBundleExecutable</key>
    <string>LiteMind</string>
    <key>CFBundleIconFile</key>
    <string>litemind.icns</string>
    <key>CFBundlePackageType</key>
    <string>APPL</string>
    <key>CFBundleShortVersionString</key>
    <string>${VERSION}</string>
    <key>CFBundleVersion</key>
    <string>${VERSION}</string>
    <key>CFBundleInfoDictionaryVersion</key>
    <string>6.0</string>
    <key>LSMinimumSystemVersion</key>
    <string>11.0</string>
    <key>LSApplicationCategoryType</key>
    <string>public.app-category.productivity</string>
    <key>NSHighResolutionCapable</key>
    <true/>
    <key>NSPrincipalClass</key>
    <string>NSApplication</string>
</dict>
</plist>
PLIST

# ad-hoc 签名：让系统把 App 当作完整签名的程序，辅助功能/屏幕录制授权更稳定。
codesign --force --deep --sign - "$APP" >/dev/null 2>&1 || echo "!! ad-hoc 签名失败，App 仍可运行，但需手动允许打开"

ZIP="$DIST/LiteMind-${VERSION}-${RID}.zip"
rm -f "$ZIP"
(cd "$DIST/macOS" && ditto -c -k --sequesterRsrc --keepParent "LiteMind.app" "$ZIP")

echo "==> 完成：$ZIP"
echo "==> 首次运行：右键 LiteMind.app → 打开；再到 系统设置 → 隐私与安全性，"
echo "    在「辅助功能」和「屏幕录制」中勾选 LiteMind（重启客户端后生效）。"
