#!/usr/bin/env bash
# PocketMC Universal Installer for Linux and macOS
# Usage: curl -fsSL https://raw.githubusercontent.com/PocketMC/pocket-mc-linux-mac/main/install.sh | bash

set -e

REPO="PocketMC/pocket-mc-linux-mac"
OS="$(uname -s)"
ARCH="$(uname -m)"

# Color formatting
BOLD='\033[1m'
GREEN='\033[0;32m'
BLUE='\033[0;34m'
YELLOW='\033[0;33m'
RED='\033[0;31m'
NC='\033[0m'

echo -e "${BOLD}${BLUE}===========================================${NC}"
echo -e "${BOLD}${BLUE}       PocketMC Universal Installer        ${NC}"
echo -e "${BOLD}${BLUE}===========================================${NC}"

# Handle uninstall command by delegating to uninstall.sh script
if [ "$1" = "uninstall" ] || [ "$1" = "--uninstall" ]; then
  SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" 2>/dev/null && pwd || echo "")"
  if [ -n "$SCRIPT_DIR" ] && [ -f "$SCRIPT_DIR/uninstall.sh" ]; then
    exec "$SCRIPT_DIR/uninstall.sh" "${@:2}"
  else
    echo "Use the standalone uninstall.sh from PocketMC to remove this installation; no files were changed." >&2
    exit 1
  fi
fi

# Robust downloader function supporting curl & wget with retries and timeout
fetch_file() {
  local url="$1"
  local output="$2"
  local max_retries=3
  local count=0
  local success=false

  while [ $count -lt $max_retries ]; do
    if command -v curl >/dev/null 2>&1; then
      if curl --fail -L --progress-bar --connect-timeout 15 "$url" -o "$output"; then
        success=true
        break
      fi
    elif command -v wget >/dev/null 2>&1; then
      if wget -q --show-progress --timeout=15 --tries=1 "$url" -O "$output"; then
        success=true
        break
      fi
    else
      echo -e "${RED}[ERROR] Neither 'curl' nor 'wget' is available.${NC}"
      return 1
    fi

    count=$((count + 1))
    echo -e "${YELLOW}[WARNING] Download stalled or interrupted. Retrying ($count/$max_retries)...${NC}"
    sleep 2
  done

  if [ "$success" = false ]; then
    return 1
  fi
}

echo -e "==> Detecting system architecture..."

case "$OS" in
  Linux)
    case "$ARCH" in
      x86_64|amd64) TARGET="linux-x64"; EXT="tar.gz" ;;
      aarch64|arm64) TARGET="linux-arm64"; EXT="tar.gz" ;;
      *) echo -e "${RED}[ERROR] Unsupported Linux architecture: $ARCH${NC}"; exit 1 ;;
    esac
    ;;
  Darwin)
    case "$ARCH" in
      x86_64) TARGET="osx-x64"; EXT="dmg" ;;
      arm64)  TARGET="osx-arm64"; EXT="dmg" ;;
      *) echo -e "${RED}[ERROR] Unsupported macOS architecture: $ARCH${NC}"; exit 1 ;;
    esac
    ;;
  *)
    echo -e "${RED}[ERROR] Unsupported operating system: $OS${NC}"
    exit 1
    ;;
esac

echo -e "[OK] Operating System: ${BOLD}$OS${NC} | Architecture: ${BOLD}$ARCH${NC} ($TARGET)"

# Ensure extraction tool is available
if [ "$EXT" = "tar.gz" ]; then
  command -v tar >/dev/null 2>&1 || { echo -e "${RED}[ERROR] 'tar' utility is required but not installed.${NC}"; exit 1; }
elif [ "$EXT" = "dmg" ]; then
  command -v hdiutil >/dev/null 2>&1 || { echo -e "${RED}[ERROR] 'hdiutil' utility is required on macOS.${NC}"; exit 1; }
elif [ "$EXT" = "zip" ]; then
  command -v unzip >/dev/null 2>&1 || { echo -e "${RED}[ERROR] 'unzip' utility is required but not installed.${NC}"; exit 1; }
fi

echo -e "==> Resolving latest release version..."
TMP_VER_FILE=$(mktemp /tmp/pocketmc-ver.XXXXXX)
if fetch_file "https://api.github.com/repos/$REPO/releases/latest" "$TMP_VER_FILE" >/dev/null 2>&1; then
  LATEST_TAG=$(grep '"tag_name":' "$TMP_VER_FILE" | sed -E 's/.*"([^"]+)".*/\1/' || true)
fi
rm -f "$TMP_VER_FILE"

if [ -z "$LATEST_TAG" ]; then
  echo -e "${BLUE}[INFO] Could not query GitHub release metadata API. Existing installation was not changed.${NC}"
  exit 1
fi

ASSET_NAME="PocketMC-${TARGET}.${EXT}"
DOWNLOAD_URL="https://github.com/$REPO/releases/download/$LATEST_TAG/$ASSET_NAME"

echo -e "==> Fetching ${BOLD}$ASSET_NAME${NC} ($LATEST_TAG)..."
TMP_DIR=$(mktemp -d /tmp/pocketmc-install.XXXXXX)
MOUNT_DIR=""
cleanup_install() {
  if [[ -n "$MOUNT_DIR" ]]; then
    hdiutil detach "$MOUNT_DIR" -quiet 2>/dev/null || true
    rmdir "$MOUNT_DIR" 2>/dev/null || true
  fi
  rm -rf "$TMP_DIR"
}
trap cleanup_install EXIT

if ! fetch_file "$DOWNLOAD_URL" "$TMP_DIR/$ASSET_NAME"; then
  echo -e "${RED}[ERROR] Failed to download release asset from: $DOWNLOAD_URL${NC}"
  exit 1
fi

if [ "$OS" = "Linux" ]; then
  # Determine installation scope (Root / System-wide vs User-level)
  if [ "$EUID" -eq 0 ]; then
    echo -e "${BLUE}[INFO] Running with root privileges. Installing system-wide...${NC}"
    INSTALL_DIR="/opt/pocketmc"
    BIN_DIR="/usr/local/bin"
    DESKTOP_DIR="/usr/share/applications"
    ICON_DIR="/usr/share/pixmaps"
  else
    echo -e "${BLUE}[INFO] Running as standard user. Installing to $HOME/.local...${NC}"
    INSTALL_DIR="$HOME/.local/share/pocketmc"
    BIN_DIR="$HOME/.local/bin"
    DESKTOP_DIR="$HOME/.local/share/applications"
    ICON_DIR="$HOME/.local/share/icons"
  fi

  mkdir -p "$INSTALL_DIR" "$BIN_DIR" "$DESKTOP_DIR" "$ICON_DIR"

  # Stage into a fresh directory on the destination filesystem. Never empty
  # INSTALL_DIR: older installers shared it with some user-selected data roots.
  mkdir -p "$INSTALL_DIR/releases"
  PAYLOAD=$(mktemp -d "$INSTALL_DIR/releases/build.XXXXXXXX")
  if ! tar --no-same-owner -xzf "$TMP_DIR/$ASSET_NAME" -C "$PAYLOAD" ||
     [[ ! -f "$PAYLOAD/PocketMC.App" || -L "$PAYLOAD/PocketMC.App" ]]; then
    echo "Incomplete PocketMC archive; existing launcher and user data were not changed." >&2
    rm -rf "$PAYLOAD"  # pristine private staging directory, never selected as a data root
    exit 1
  fi
  if [[ -e "$PAYLOAD/.pocketmc-files" || -L "$PAYLOAD/.pocketmc-files" ]]; then
    echo 'Unexpected reserved filename in archive; old installation was not changed.' >&2
    rm -rf "$PAYLOAD"; exit 1
  fi
  chmod +x "$PAYLOAD/PocketMC.App"
  # Only these package files can be removed by the uninstaller, not extra worlds.
  (cd "$PAYLOAD" && find . \( -type f -o -type l \) ! -name .pocketmc-files -print0 > .pocketmc-files)
  if [[ $EUID -eq 0 ]]; then chmod 755 "$PAYLOAD"; fi
  # Replace the launcher in one rename, only after the complete archive exists.
  if [[ -e "$BIN_DIR/pocketmc" && ! -L "$BIN_DIR/pocketmc" ]]; then
    echo "Existing $BIN_DIR/pocketmc is not an installer-managed symlink; it was not replaced." >&2
    exit 1
  fi
  linkstage=$(mktemp -d "$BIN_DIR/.pocketmc-link.XXXXXXXX")
  ln -s "$PAYLOAD/PocketMC.App" "$linkstage/pocketmc"
  mv -Tf "$linkstage/pocketmc" "$BIN_DIR/pocketmc"
  rmdir "$linkstage"

  # Use artwork from the same version; never fetch mutable main branch artwork.
  RAW_ICON_URL="https://raw.githubusercontent.com/$REPO/$LATEST_TAG/docs/assets/branding/logo.png"
  if [ -f "$PAYLOAD/Assets/logo_highres.png" ]; then
    cp "$PAYLOAD/Assets/logo_highres.png" "$ICON_DIR/pocketmc.png"
  else
    fetch_file "$RAW_ICON_URL" "$ICON_DIR/pocketmc.png" >/dev/null 2>&1 || true
  fi

  # Register Linux Desktop Launcher (.desktop)
  cat <<EOF > "$DESKTOP_DIR/pocketmc.desktop"
[Desktop Entry]
Name=PocketMC
Comment=Local-first Minecraft Server Manager
Exec="$BIN_DIR/pocketmc" %u
Icon=$ICON_DIR/pocketmc.png
Terminal=false
Type=Application
Categories=Game;Utility;Network;
MimeType=x-scheme-handler/pocketmc;
EOF

  chmod 644 "$DESKTOP_DIR/pocketmc.desktop"

  # Installing a desktop application must not expose inbound ports.
  # Configure individual firewall rules only when sharing a server.

  echo -e ""
  echo -e "${GREEN}${BOLD}[SUCCESS] PocketMC successfully installed on Linux!${NC}"
  echo -e ""
  echo -e "${BOLD}Installation Directory Overview:${NC}"
  echo -e "  - App Binaries:     ${BOLD}$PAYLOAD${NC}"
  echo -e "  - Terminal Command: ${BOLD}$BIN_DIR/pocketmc${NC}"
  echo -e "  - Desktop Shortcut: ${BOLD}$DESKTOP_DIR/pocketmc.desktop${NC}"
  echo -e "  - Launcher Icon:    ${BOLD}$ICON_DIR/pocketmc.png${NC}"
  echo -e "  - Instance Data:    ${BOLD}$HOME/.pocketmc${NC} (created on first run)"
  echo -e "  - User Configs:     ${BOLD}$HOME/.config/PocketMC${NC} (created on first run)"

  if [ "$EUID" -ne 0 ] && [[ ":$PATH:" != *":$BIN_DIR:"* ]]; then
    echo -e ""
    echo -e "${BLUE}[NOTE] Ensure $BIN_DIR is present in your PATH. Add this to your shell profile (~/.bashrc or ~/.zshrc):${NC}"
    echo -e "  ${BOLD}export PATH=\"\$HOME/.local/bin:\$PATH\"${NC}"
  fi

elif [ "$OS" = "Darwin" ]; then
  if [ "$EUID" -eq 0 ] || [ -w "/Applications" ]; then
    TARGET_APP_DIR="/Applications"
  else
    TARGET_APP_DIR="$HOME/Applications"
    mkdir -p "$TARGET_APP_DIR"
  fi

  echo "==> Verifying and staging PocketMC.app..."
  MOUNT_DIR=$(mktemp -d /tmp/pocketmc-mount.XXXXXX)
  hdiutil attach "$TMP_DIR/$ASSET_NAME" -readonly -nobrowse -mountpoint "$MOUNT_DIR" -quiet
  BUNDLE="$MOUNT_DIR/PocketMC.app"
  [[ -x "$BUNDLE/Contents/MacOS/PocketMC.App" ]] || { echo 'DMG has no PocketMC executable.' >&2; exit 1; }
  [[ $(/usr/libexec/PlistBuddy -c 'Print :CFBundleIdentifier' "$BUNDLE/Contents/Info.plist") == io.github.pocketmc.app ]] || { echo 'Unexpected app identity.' >&2; exit 1; }
  stage=$(mktemp -d "$TARGET_APP_DIR/.pocketmc-install.XXXXXXXX")
  # Release bundles are ad-hoc signed; do not strip quarantine or approve them.
  if ! ditto "$BUNDLE" "$stage/new.app" || ! codesign --verify --deep --strict "$stage/new.app"; then
    rm -rf "$stage"
    echo 'Bundle validation failed; the previous app remains installed.' >&2
    exit 1
  fi
  dest="$TARGET_APP_DIR/PocketMC.app"
  if [[ -e "$dest" || -L "$dest" ]]; then
    [[ ! -L "$dest" && $(/usr/libexec/PlistBuddy -c 'Print :CFBundleIdentifier' "$dest/Contents/Info.plist") == io.github.pocketmc.app ]] || { echo 'Refusing to replace an unrelated file or app.' >&2; exit 1; }
    mv "$dest" "$stage/previous.app"
  fi
  if ! mv "$stage/new.app" "$dest"; then
    [[ ! -d "$stage/previous.app" ]] || mv "$stage/previous.app" "$dest"
    exit 1
  fi
  if [[ -d "$stage/previous.app" ]]; then
    echo "Previous app retained at $stage/previous.app; remove it after testing."
  else
    rmdir "$stage"
  fi

  # Symlink executable to user PATH
  if [ "$EUID" -eq 0 ]; then
    BIN_DIR="/usr/local/bin"
  else
    BIN_DIR="$HOME/.local/bin"
    mkdir -p "$BIN_DIR"
  fi

  if [ -f "$TARGET_APP_DIR/PocketMC.app/Contents/MacOS/PocketMC.App" ]; then
    ln -sf "$TARGET_APP_DIR/PocketMC.app/Contents/MacOS/PocketMC.App" "$BIN_DIR/pocketmc" 2>/dev/null || true
  fi

  echo -e ""
  echo -e "${GREEN}${BOLD}[SUCCESS] PocketMC successfully installed on macOS!${NC}"
  echo -e ""
  echo -e "${BOLD}Installation Directory Overview:${NC}"
  echo -e "  - Application Bundle: ${BOLD}$TARGET_APP_DIR/PocketMC.app${NC}"
  echo -e "  - Terminal Command:   ${BOLD}$BIN_DIR/pocketmc${NC}"
  echo -e "  - Instance Data:      ${BOLD}$HOME/PocketMC${NC} (created on first run)"
  echo -e "  - Application Config: ${BOLD}$HOME/Library/Application Support/PocketMC${NC}"
  echo -e "  - Launch directly via Spotlight or Launchpad."
fi
