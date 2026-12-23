#!/usr/bin/env bash
# PocketMC Universal Uninstaller for Linux and macOS
# Usage: ./uninstall.sh [--yes]

set -e

OS="$(uname -s)"

# Color formatting
BOLD='\033[1m'
GREEN='\033[0;32m'
BLUE='\033[0;34m'
YELLOW='\033[0;33m'
RED='\033[0;31m'
NC='\033[0m'

echo -e "${BOLD}${BLUE}===========================================${NC}"
echo -e "${BOLD}${BLUE}      PocketMC Universal Uninstaller       ${NC}"
echo -e "${BOLD}${BLUE}===========================================${NC}"

# Confirmation prompt unless --yes or -y flag is passed
AUTO_CONFIRM=false
if [ "$1" = "--yes" ] || [ "$1" = "-y" ]; then
  AUTO_CONFIRM=true
fi

if [ "$AUTO_CONFIRM" = false ]; then
  echo -e "${YELLOW}This action will remove the PocketMC application, binary symlinks, desktop shortcuts, and icons.${NC}"
  printf "${BOLD}Are you sure you want to proceed with uninstallation? (y/N): ${NC}"
  CONFIRM=""
  if [ -c /dev/tty ]; then
    read -r CONFIRM </dev/tty 2>/dev/null || true
  else
    read -r CONFIRM || true
  fi

  case "$CONFIRM" in
    [yY][eE][sS]|[yY]) ;;
    *) echo -e "${BLUE}[INFO] Uninstallation cancelled.${NC}"; exit 0 ;;
  esac
fi

# Login items are per-user preferences, never system-wide. Match the precise
# path and creator marker; do not unlink through symlinked XDG/LaunchAgents dirs.
remove_managed_login_item() {
  [[ $EUID -ne 0 ]] || return 0
  local path="$1" kind="$2" ancestor="$1"
  [[ $path == /* && -f "$path" && ! -L "$path" ]] || return 0
  while [[ "$ancestor" != / ]]; do
    [[ ! -L "$ancestor" ]] || return 0
    ancestor=$(dirname -- "$ancestor")
  done
  case "$kind" in
    linux) grep -Fxq -- '# PocketMC managed login item v1' "$path" || return 0;;
    mac) grep -Eq -- '^[[:blank:]]*<!--[[:blank:]]*PocketMC managed login item v1[[:blank:]]*-->[[:blank:]]*$' "$path" || return 0;;
    *) return 0;;
  esac
  rm -- "$path"
}

echo -e "==> Removing PocketMC installation files..."

if [ "$OS" = "Linux" ]; then
  config="${XDG_CONFIG_HOME:-$HOME/.config}"
  [[ "$config" == /* ]] || config="$HOME/.config"
  remove_managed_login_item "$config/autostart/io.github.pocketmc.desktop" linux
  if [[ $EUID -eq 0 ]]; then
    base=/opt/pocketmc; launcher=/usr/local/bin/pocketmc
    desktop=/usr/share/applications/pocketmc.desktop; icon=/usr/share/pixmaps/pocketmc.png
  else
    base="$HOME/.local/share/pocketmc"; launcher="$HOME/.local/bin/pocketmc"
    desktop="$HOME/.local/share/applications/pocketmc.desktop"; icon="$HOME/.local/share/icons/pocketmc.png"
  fi
  if [[ -L "$launcher" ]]; then
    case "$(readlink "$launcher")" in
      "$base/"*) rm "$launcher"; rm -f "$desktop" "$icon";;
      *) echo 'Launcher is managed elsewhere (e.g. distro package); leaving it alone.'; exit 0;;
    esac
  fi
  # Legacy flat installs had no manifest, so unknown files must be preserved.
  for payload in "$base"/releases/build.*; do
    [[ -d "$payload" && ! -L "$base" && ! -L "$base/releases" && ! -L "$payload" && -f "$payload/.pocketmc-files" && ! -L "$payload/.pocketmc-files" ]] || continue
    physical=$(realpath -- "$payload")
    while IFS= read -r -d '' rel; do
      case "$rel" in ./*) ;; *) continue;; esac
      case "/${rel#./}/" in *'/../'*|*'/./'*|*'//'*) continue;; esac
      d=$(realpath -e -- "$payload/$(dirname -- "$rel")" 2>/dev/null) || continue
      [[ $d == "$physical" || $d == "$physical/"* ]] || continue
      rm -f -- "$payload/$rel"
    done < "$payload/.pocketmc-files"
    rm -- "$payload/.pocketmc-files"
    # Do not remove unlisted files or dirs (including custom game data).
    rmdir -- "$payload" 2>/dev/null || true
  done
  rmdir -- "$base/releases" "$base" 2>/dev/null || true
  echo "PocketMC removed for this scope. Unlisted files and older installs in $base were kept."

elif [ "$OS" = "Darwin" ]; then
  remove_managed_login_item "$HOME/Library/LaunchAgents/io.github.pocketmc.desktop.plist" mac
  if [[ $EUID -eq 0 ]]; then bin=/usr/local/bin/pocketmc; else bin="$HOME/.local/bin/pocketmc"; fi
  if [[ -L "$bin" ]]; then target=$(readlink "$bin"); else target=""; fi
  case "$target" in
    /Applications/PocketMC.app/Contents/MacOS/PocketMC.App|"$HOME/Applications/PocketMC.app/Contents/MacOS/PocketMC.App") app=${target%/Contents/MacOS/PocketMC.App};;
    *) echo 'No script-managed Mac install found. Uninstall PocketMC.app in Finder.'; exit 0;;
  esac
  [[ ! -L "$app" && $(/usr/libexec/PlistBuddy -c 'Print :CFBundleIdentifier' "$app/Contents/Info.plist") == io.github.pocketmc.app ]] || { echo 'Unexpected app identity; nothing removed.' >&2; exit 1; }
  rm -rf -- "$app"; rm -- "$bin"
  echo "PocketMC.app removed. Your worlds and settings were kept."
else
  echo -e "${RED}[ERROR] Unsupported operating system: $OS${NC}"
  exit 1
fi
