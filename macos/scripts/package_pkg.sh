#!/bin/bash
# 构建 VPN切换器.app（内嵌 UniVPN 无界面内核）并打包为 .pkg 安装包
# 用法: ./package_pkg.sh [内核源目录]
#   内核源目录默认优先用 /usr/local/libexec/univpn-core，否则从本机 /Applications/UniVPN.app 读取
set -euo pipefail
MACOS_DIR="$(cd "$(dirname "$0")/.." && pwd)"
REPO="$(cd "$MACOS_DIR/.." && pwd)"
OUT="$MACOS_DIR/build"
PKG_OUT="$REPO/packages"
mkdir -p "$OUT" "$PKG_OUT"

CORE_SRC="${1:-}"
if [ -z "$CORE_SRC" ]; then
  if [ -d /usr/local/libexec/univpn-core ]; then
    CORE_SRC="/usr/local/libexec/univpn-core"
  elif [ -d "/Applications/UniVPN.app/Contents/MacOS" ]; then
    CORE_SRC="/Applications/UniVPN.app/Contents/MacOS"
  else
    echo "找不到 UniVPN 内核目录，请手动指定：./package_pkg.sh <含 promote/ 和 serviceclient/ 的目录>"; exit 1
  fi
fi

rm -rf "$OUT/VPN切换器.app" "$OUT/pkg_payload"
APP="$OUT/VPN切换器.app"
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"

cd "$MACOS_DIR/Sources"
swiftc -O -target x86_64-apple-macosx14.0 main_app.swift VPNCore.swift UniCore.swift -o "$APP/Contents/MacOS/VPNSwitcher"
cp main_cli.swift "$OUT/main.swift"
swiftc -O -target x86_64-apple-macosx14.0 "$OUT/main.swift" VPNCore.swift UniCore.swift -o "$APP/Contents/Resources/vpnctl"

cat > "$APP/Contents/Info.plist" <<'PLIST'
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
  <key>CFBundleExecutable</key><string>VPNSwitcher</string>
  <key>CFBundleIdentifier</key><string>com.daisd.vpnswitcher</string>
  <key>CFBundleName</key><string>VPN切换器</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleShortVersionString</key><string>1.0.0</string>
  <key>CFBundleVersion</key><string>1</string>
  <key>LSMinimumSystemVersion</key><string>14.0</string>
  <key>LSUIElement</key><true/>
  <key>CFBundleURLTypes</key><array><dict>
    <key>CFBundleURLName</key><string>com.daisd.vpnswitcher.url</string>
    <key>CFBundleURLSchemes</key><array><string>vpnswitcher</string></array>
  </dict></array>
</dict></plist>
PLIST

# 集成厂家内核二进制到 App Resources（供直接拖 App 使用时的自动释放）
mkdir -p "$APP/Contents/Resources/univpn-core/promote" "$APP/Contents/Resources/univpn-core/serviceclient"
cp -f "$CORE_SRC/promote/UniVPNPromoteService" "$APP/Contents/Resources/univpn-core/promote/"
cp -f "$CORE_SRC/serviceclient/UniVPNCS" "$APP/Contents/Resources/univpn-core/serviceclient/"
cp -f "$CORE_SRC/serviceclient/"*.dylib "$APP/Contents/Resources/univpn-core/serviceclient/"

chmod 755 "$APP/Contents/MacOS/VPNSwitcher" "$APP/Contents/Resources/vpnctl"
codesign --force --deep --sign - "$APP"

# 打 .pkg：同时把内核直接装到 /usr/local/libexec/univpn-core
PAY="$OUT/pkg_payload"
mkdir -p "$PAY/Applications" "$PAY/usr/local/libexec"
cp -R "$APP" "$PAY/Applications/"
cp -R "$APP/Contents/Resources/univpn-core" "$PAY/usr/local/libexec/univpn-core"
# 保证写入 payload 的二进制带正确权限
chmod 4755 "$PAY/usr/local/libexec/univpn-core/serviceclient/UniVPNCS"

VERSION="${VERSION:-1.0.0}"
PKG="$PKG_OUT/VPN切换器-${VERSION}-macOS.pkg"
pkgbuild --root "$PAY" --scripts "$MACOS_DIR/scripts/installer" \
  --identifier com.daisd.vpnswitcher.pkg --version "$VERSION" --install-location / "$PKG" >/dev/null
# 单独分发一份带内核的 App zip（免安装直接拖）
ditto -c -k --keepParent "$APP" "$PKG_OUT/VPN切换器-${VERSION}-macOS.zip"
echo "生成成功: $PKG"
