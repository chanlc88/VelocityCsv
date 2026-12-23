#!/usr/bin/env bash
set -euo pipefail

RAW_VERSION="${1:-1.3.0}"
CLEAN_VERSION="${RAW_VERSION#v}"
CLEAN_VERSION="${CLEAN_VERSION#V}"

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
OUT_DIR="$ROOT_DIR/dist/macos"
WORK_DIR="$ROOT_DIR/dist/.macos_work"

rm -rf "$OUT_DIR" "$WORK_DIR"
mkdir -p "$OUT_DIR" "$WORK_DIR"

echo "==> Building Apple Retina VelocityCSV.icns from VelocityCsvLogo.png..."
SRC_PNG="$ROOT_DIR/src/VelocityCsv.App/Assets/VelocityCsvLogo.png"
ICONSET_DIR="$WORK_DIR/VelocityCSV.iconset"
mkdir -p "$ICONSET_DIR"

sips -z 16 16     "$SRC_PNG" --out "$ICONSET_DIR/icon_16x16.png" >/dev/null
sips -z 32 32     "$SRC_PNG" --out "$ICONSET_DIR/icon_16x16@2x.png" >/dev/null
sips -z 32 32     "$SRC_PNG" --out "$ICONSET_DIR/icon_32x32.png" >/dev/null
sips -z 64 64     "$SRC_PNG" --out "$ICONSET_DIR/icon_32x32@2x.png" >/dev/null
sips -z 128 128   "$SRC_PNG" --out "$ICONSET_DIR/icon_128x128.png" >/dev/null
sips -z 256 256   "$SRC_PNG" --out "$ICONSET_DIR/icon_128x128@2x.png" >/dev/null
sips -z 256 256   "$SRC_PNG" --out "$ICONSET_DIR/icon_256x256.png" >/dev/null
sips -z 512 512   "$SRC_PNG" --out "$ICONSET_DIR/icon_256x256@2x.png" >/dev/null
sips -z 512 512   "$SRC_PNG" --out "$ICONSET_DIR/icon_512x512.png" >/dev/null
sips -z 1024 1024 "$SRC_PNG" --out "$ICONSET_DIR/icon_512x512@2x.png" >/dev/null

ICNS_PATH="$WORK_DIR/VelocityCSV.icns"
iconutil -c icns "$ICONSET_DIR" -o "$ICNS_PATH"

package_arch() {
  local RID="$1"
  local ARCH_LABEL="$2"

  echo "==> Publishing self-contained VelocityCsv.Mac for $RID ($ARCH_LABEL)..."
  local PUB_DIR="$WORK_DIR/publish-$ARCH_LABEL"
  dotnet publish "$ROOT_DIR/src/VelocityCsv.Mac/VelocityCsv.Mac.csproj" \
    -c Release \
    -r "$RID" \
    --self-contained true \
    -p:Version="$CLEAN_VERSION" \
    -p:DebugType=none \
    -p:DebugSymbols=false \
    -o "$PUB_DIR"

  local STAGE_DIR="$WORK_DIR/stage-$ARCH_LABEL"
  local APP_DIR="$STAGE_DIR/VelocityCSV.app"
  mkdir -p "$APP_DIR/Contents/MacOS" "$APP_DIR/Contents/Resources"

  cp -R "$PUB_DIR/"* "$APP_DIR/Contents/MacOS/"
  chmod +x "$APP_DIR/Contents/MacOS/VelocityCsv"
  cp "$ICNS_PATH" "$APP_DIR/Contents/Resources/VelocityCSV.icns"

  cat > "$APP_DIR/Contents/Info.plist" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleName</key>
  <string>VelocityCSV</string>
  <key>CFBundleDisplayName</key>
  <string>VelocityCSV</string>
  <key>CFBundleIdentifier</key>
  <string>com.velocitycsv.app</string>
  <key>CFBundleVersion</key>
  <string>${CLEAN_VERSION}</string>
  <key>CFBundleShortVersionString</key>
  <string>${CLEAN_VERSION}</string>
  <key>CFBundlePackageType</key>
  <string>APPL</string>
  <key>CFBundleExecutable</key>
  <string>VelocityCsv</string>
  <key>CFBundleIconFile</key>
  <string>VelocityCSV.icns</string>
  <key>LSMinimumSystemVersion</key>
  <string>11.0</string>
  <key>NSHighResolutionCapable</key>
  <true/>
  <key>CFBundleDocumentTypes</key>
  <array>
    <dict>
      <key>CFBundleTypeName</key>
      <string>CSV / TSV Document</string>
      <key>CFBundleTypeRole</key>
      <string>Editor</string>
      <key>CFBundleTypeExtensions</key>
      <array>
        <string>csv</string>
        <string>tsv</string>
        <string>psv</string>
      </array>
    </dict>
  </array>
</dict>
</plist>
EOF

  echo "==> Applying ad-hoc macOS code signature ($ARCH_LABEL)..."
  codesign --force --deep --sign - "$APP_DIR"

  echo "==> Creating auto-updater archive VelocityCSV-macOS-${ARCH_LABEL}.app.zip..."
  ditto -c -k --sequesterRsrc --keepParent "$APP_DIR" "$OUT_DIR/VelocityCSV-macOS-${ARCH_LABEL}.app.zip"

  echo "==> Creating drag-to-Applications disk image VelocityCSV-macOS-${ARCH_LABEL}.dmg..."
  local DMG_DIR="$WORK_DIR/dmg-$ARCH_LABEL"
  mkdir -p "$DMG_DIR"
  cp -R "$APP_DIR" "$DMG_DIR/VelocityCSV.app"
  ln -s /Applications "$DMG_DIR/Applications"

  hdiutil create \
    -volname "VelocityCSV ${CLEAN_VERSION}" \
    -srcfolder "$DMG_DIR" \
    -ov \
    -format UDZO \
    "$OUT_DIR/VelocityCSV-macOS-${ARCH_LABEL}.dmg"
}

package_arch "osx-arm64" "arm64"
package_arch "osx-x64" "x64"

rm -rf "$WORK_DIR"
echo "==> macOS packaging complete!"
ls -lh "$OUT_DIR"
