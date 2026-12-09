#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
DIST_DIR="$SCRIPT_DIR/dist"
APP_NAME="PICOSpacePro文件互传.app"
APP_BUNDLE="$DIST_DIR/$APP_NAME"
ZIP_PATH="$DIST_DIR/PICOSpaceProFileLink-macOS-Beta.zip"

echo "[1/5] Building Universal macOS binary (arm64 + x86_64)..."
cd "$SCRIPT_DIR"
swift build -c release --arch arm64 --arch x86_64

BIN_PATH="$SCRIPT_DIR/.build/apple/Products/Release/PicoSpatialFileLinkMac"
if [[ ! -f "$BIN_PATH" ]]; then
  echo "Fallback: locating Universal binary..."
  BIN_PATH="$(find "$SCRIPT_DIR/.build" -type f -name PicoSpatialFileLinkMac -path '*/Release/*' | head -n 1)"
fi
if [[ ! -f "$BIN_PATH" ]]; then
  echo "ERROR: Compiled PicoSpatialFileLinkMac binary not found." >&2
  exit 1
fi

echo "[2/5] Preparing .app bundle structure..."
rm -rf "$APP_BUNDLE" "$ZIP_PATH"
mkdir -p "$APP_BUNDLE/Contents/MacOS" "$APP_BUNDLE/Contents/Resources"

cp "$BIN_PATH" "$APP_BUNDLE/Contents/MacOS/PicoSpatialFileLinkMac"
chmod +x "$APP_BUNDLE/Contents/MacOS/PicoSpatialFileLinkMac"
cp "$SCRIPT_DIR/Resources/Info.plist" "$APP_BUNDLE/Contents/Info.plist"

echo "[3/5] Generating AppIcon.icns from VR launcher icon..."
SRC_ICON="$REPO_ROOT/vr/app/src/main/res/mipmap-xxxhdpi/ic_spatial_launcher.png"
if [[ -f "$SRC_ICON" ]] && command -v sips >/dev/null 2>&1 && command -v iconutil >/dev/null 2>&1; then
  TMP_ICONSET="$(mktemp -d)/AppIcon.iconset"
  mkdir -p "$TMP_ICONSET"
  sips -z 16 16     "$SRC_ICON" --out "$TMP_ICONSET/icon_16x16.png" >/dev/null
  sips -z 32 32     "$SRC_ICON" --out "$TMP_ICONSET/icon_16x16@2x.png" >/dev/null
  sips -z 32 32     "$SRC_ICON" --out "$TMP_ICONSET/icon_32x32.png" >/dev/null
  sips -z 64 64     "$SRC_ICON" --out "$TMP_ICONSET/icon_32x32@2x.png" >/dev/null
  sips -z 128 128   "$SRC_ICON" --out "$TMP_ICONSET/icon_128x128.png" >/dev/null
  sips -z 256 256   "$SRC_ICON" --out "$TMP_ICONSET/icon_128x128@2x.png" >/dev/null
  sips -z 256 256   "$SRC_ICON" --out "$TMP_ICONSET/icon_256x256.png" >/dev/null
  sips -z 512 512   "$SRC_ICON" --out "$TMP_ICONSET/icon_256x256@2x.png" >/dev/null
  sips -z 512 512   "$SRC_ICON" --out "$TMP_ICONSET/icon_512x512.png" >/dev/null
  sips -z 1024 1024 "$SRC_ICON" --out "$TMP_ICONSET/icon_512x512@2x.png" >/dev/null
  iconutil -c icns "$TMP_ICONSET" -o "$APP_BUNDLE/Contents/Resources/AppIcon.icns"
  rm -rf "$(dirname "$TMP_ICONSET")"
else
  echo "Warning: Skipping AppIcon.icns generation (icon source or iconutil missing)."
fi

echo "[4/5] Ad-hoc signing & verifying Universal architectures..."
codesign --force --deep --sign - "$APP_BUNDLE"
codesign --verify --deep --strict "$APP_BUNDLE"
lipo -info "$APP_BUNDLE/Contents/MacOS/PicoSpatialFileLinkMac"
lipo "$APP_BUNDLE/Contents/MacOS/PicoSpatialFileLinkMac" -verify_arch arm64 x86_64

echo "[5/5] Packaging $ZIP_PATH..."
ditto -c -k --sequesterRsrc --keepParent "$APP_BUNDLE" "$ZIP_PATH"
ls -lh "$ZIP_PATH"
echo "Done: $APP_BUNDLE"
