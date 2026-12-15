#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")/.."
rid="$1"
stage=$(mktemp -d)
app="$stage/WebFile.app"
resources="$app/Contents/Resources"
mkdir -p "$resources"
cp -R "dist/$rid" "$app/Contents/MacOS"
cp assets/NOTICE.md "$resources/"
version=$(sed -n 's/.*<Version>\(.*\)<\/Version>.*/\1/p' WebFile.csproj)
cat > "$app/Contents/Info.plist" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<plist version="1.0">
<dict>
  <key>CFBundleIdentifier</key><string>com.github.coding-ghost.webfile</string>
  <key>CFBundleName</key><string>WebFile</string>
  <key>CFBundleExecutable</key><string>WebFile</string>
  <key>CFBundleIconFile</key><string>WebFile.icns</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleVersion</key><string>$version</string>
  <key>CFBundleShortVersionString</key><string>$version</string>
  <key>NSHighResolutionCapable</key><true/>
  <key>NSLocalNetworkUsageDescription</key><string>允许局域网设备访问你选择的共享目录。</string>
</dict>
</plist>
EOF
plutil -lint "$app/Contents/Info.plist"

# The first ICO entry contains the original 256px PNG.
icons="$stage/WebFile.iconset"
mkdir "$icons"
size=$(od -An -tu4 -j14 -N4 assets/WebFile.ico | tr -d ' ')
offset=$(od -An -tu4 -j18 -N4 assets/WebFile.ico | tr -d ' ')
dd if=assets/WebFile.ico of="$stage/source.png" bs=1 skip="$offset" count="$size"
for n in 16 32 128 256 512; do
    sips -z "$n" "$n" "$stage/source.png" --out "$icons/icon_${n}x$n.png" >/dev/null
    sips -z "$((n*2))" "$((n*2))" "$stage/source.png" --out "$icons/icon_${n}x$n@2x.png" >/dev/null
done
iconutil -c icns "$icons" -o "$resources/WebFile.icns"
chmod +x "$app/Contents/MacOS/WebFile"
codesign --force --deep --sign - "$app"
codesign --verify --deep --strict "$app"
ditto -c -k --keepParent "$app" "dist/WebFile-$rid.zip"
