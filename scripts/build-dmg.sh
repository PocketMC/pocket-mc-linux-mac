#!/usr/bin/env bash
# macOS DMG Packaging Script for PocketMC
# Usage: ./scripts/build-dmg.sh <rid> <version> [publish_dir]

set -euo pipefail

RID="${1:-osx-arm64}"
VERSION="${2:-1.0.0}"
PUBLISH_DIR="${3:-publish}"
OUTPUT_DMG="PocketMC-${RID}.dmg"

echo "==> Packaging macOS DMG for ${RID} (v${VERSION})..."

case "$RID" in osx-arm64|osx-x64) ;; *) echo "Unsupported RID: $RID" >&2; exit 1;; esac
[[ -f "$PUBLISH_DIR/PocketMC.App" ]] || { echo "Missing published PocketMC.App" >&2; exit 1; }
for tool in hdiutil codesign ditto plutil sips iconutil lipo otool python3; do command -v "$tool" >/dev/null || { echo "Missing macOS tool: $tool" >&2; exit 1; }; done
case "$RID" in osx-arm64) cpu=arm64;; osx-x64) cpu=x86_64;; esac
lipo -verify_arch "$cpu" "$PUBLISH_DIR/PocketMC.App"
# The artifact's own native libraries determine its technical minimum; this
# does not make older macOS versions maintained or tested.
min_macos=$(python3 "$(dirname "$0")/macos-minimum-version.py" "$cpu" "$PUBLISH_DIR")
echo "Native Mach-O deployment floor ($cpu): macOS $min_macos"
# Apple ignores a fourth CFBundleVersion field; do not collapse .0/.1/.2 revisions.
# CI supplies one monotonic run number shared by Intel and arm64. An offline
# release build must be given an explicit sequence; never guess from its clock.
bundle_meta=$(bash "$(dirname "$0")/macos-bundle-version.sh" "$VERSION" "${POCKETMC_MACOS_BUILD_NUMBER:-${GITHUB_RUN_NUMBER:-}}")
bundle_short=${bundle_meta%$'\n'*}; bundle_version=${bundle_meta##*$'\n'}

TMP_BUILD_DIR=$(mktemp -d /tmp/pocketmc-dmg.XXXXXX)
trap 'rm -rf "${TMP_BUILD_DIR}"' EXIT

APP_DIR="${TMP_BUILD_DIR}/PocketMC.app"
mkdir -p "${APP_DIR}/Contents/MacOS"
mkdir -p "${APP_DIR}/Contents/Resources"

# Copy published application files
ditto "$PUBLISH_DIR" "$APP_DIR/Contents/MacOS"
if [ -f "${APP_DIR}/Contents/MacOS/PocketMC.App" ]; then
  chmod +x "${APP_DIR}/Contents/MacOS/PocketMC.App"
fi

# Generate Info.plist
cat <<EOF > "${APP_DIR}/Contents/Info.plist"
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>CFBundleDevelopmentRegion</key>
    <string>en</string>
    <key>CFBundleExecutable</key>
    <string>PocketMC.App</string>
    <key>CFBundleIconFile</key>
    <string>pocketmc.icns</string>
    <key>CFBundleIdentifier</key>
    <string>io.github.pocketmc.app</string>
    <key>CFBundleInfoDictionaryVersion</key>
    <string>6.0</string>
    <key>CFBundleName</key>
    <string>PocketMC</string>
    <key>CFBundlePackageType</key>
    <string>APPL</string>
    <key>CFBundleShortVersionString</key>
    <string>${bundle_short}</string>
    <key>CFBundleVersion</key>
    <string>${bundle_version}</string>
    <key>PocketMCReleaseVersion</key>
    <string>${VERSION}</string>
    <key>LSMinimumSystemVersion</key>
    <string>${min_macos}</string>
    <key>NSHighResolutionCapable</key>
    <true/>
    <key>CFBundleURLTypes</key>
    <array>
        <dict>
            <key>CFBundleURLName</key>
            <string>io.github.pocketmc.app</string>
            <key>CFBundleURLSchemes</key>
            <array>
                <string>pocketmc</string>
            </array>
        </dict>
    </array>
</dict>
</plist>
EOF

# Generate the ICNS file actually named in Info.plist.
iconset="$TMP_BUILD_DIR/pocketmc.iconset"
mkdir "$iconset"
for size in 16 32 128 256 512; do
  for scale in 1 2; do
    name="icon_${size}x${size}"; [[ $scale == 1 ]] || name+="@2x"
    pixels=$((size * scale))
    sips -z "$pixels" "$pixels" PocketMC.App/Assets/logo_highres.png --out "$iconset/$name.png" >/dev/null
  done
done
iconutil -c icns "$iconset" -o "$APP_DIR/Contents/Resources/pocketmc.icns"
plutil -lint "$APP_DIR/Contents/Info.plist"
codesign --force --deep --sign - "$APP_DIR"
codesign --verify --deep --strict "$APP_DIR"
# ZIP and DMG must expose the same signed bundle, not a flat publish folder.
ditto -c -k --keepParent "$APP_DIR" "$TMP_BUILD_DIR/PocketMC.zip"
ditto -x -k "$TMP_BUILD_DIR/PocketMC.zip" "$TMP_BUILD_DIR/unzipped"
codesign --verify --deep --strict "$TMP_BUILD_DIR/unzipped/PocketMC.app"
mv "$TMP_BUILD_DIR/PocketMC.zip" "PocketMC-${RID}.zip"

# Prepare DMG volume staging with drag-and-drop /Applications shortcut
DMG_STAGING="${TMP_BUILD_DIR}/dmg_staging"
mkdir -p "${DMG_STAGING}"
cp -R "${APP_DIR}" "${DMG_STAGING}/"
ln -sf /Applications "${DMG_STAGING}/Applications"

if command -v hdiutil >/dev/null 2>&1; then
  echo "==> Creating DMG disk image using hdiutil..."
  hdiutil create -volname "PocketMC" \
    -srcfolder "${DMG_STAGING}" \
    -ov -format UDZO \
    "${OUTPUT_DMG}"
  hdiutil verify "${OUTPUT_DMG}"
  echo "[SUCCESS] Generated ${OUTPUT_DMG} and PocketMC-${RID}.zip"
else
  echo "Warning: 'hdiutil' is only available natively on macOS. Staging .app bundle created."
fi
