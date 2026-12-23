#!/usr/bin/env bash
# Local release-layout checks. Does not install, contact GitHub, or publish.
set -euo pipefail
repo=$(cd "$(dirname "$0")/../.." && pwd)
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
cd "$tmp"
ln -s "$repo/scripts" scripts
ln -s "$repo/PocketMC.App" PocketMC.App
pub="$tmp/publish fixture"
mkdir "$pub"
printf '%s\n' '#!/bin/sh' 'echo POCKETMC_FIXTURE' > "$pub/PocketMC.App"
chmod +x "$pub/PocketMC.App"
for script in scripts/build-dmg.sh scripts/build-deb.sh "$repo/install.sh" "$repo/uninstall.sh"; do bash -n "$script"; done
# Debian menu command must actually exist in the payload. No root install.
if command -v dpkg-deb >/dev/null; then
  for spec in linux-x64:amd64 linux-arm64:arm64; do
    rid=${spec%:*}; arch=${spec#*:}; dest="$tmp/$rid"
    bash scripts/build-deb.sh "$rid" 1.0.0 "$pub"
    deb="pocketmc_1.0.0_${arch}.deb"
    [[ $(dpkg-deb -f "$deb" Architecture) == "$arch" ]]
    deps=$(dpkg-deb -f "$deb" Depends)
    for required in libx11-6 libice6 libsm6 libfontconfig1; do [[ $deps == *"$required"* ]]; done
    [[ $deps != *-dev* ]]
    dpkg-deb -x "$deb" "$dest"
    read -r entry _ < <(sed -n 's/^Exec=//p' "$dest/usr/share/applications/pocketmc.desktop")
    [[ $entry == /usr/bin/pocketmc && -L "$dest$entry" ]]
    target=$(readlink "$dest$entry")
    [[ $target == /usr/lib/pocketmc/PocketMC.App ]]
    [[ $("$dest$target") == POCKETMC_FIXTURE ]]
  done
  # Synthetic packages validate inventory and archive layout, not actual macOS binaries.
  if command -v zip >/dev/null && command -v unzip >/dev/null; then
    mkdir -p PocketMC.app/Contents/MacOS
    cp "$pub/PocketMC.App" PocketMC.app/Contents/MacOS/PocketMC.App
    for cpu in x64 arm64; do
      tar -czf "PocketMC-linux-$cpu.tar.gz" -C "$pub" .
      zip -q -r "PocketMC-osx-$cpu.zip" PocketMC.app
      printf '%s\n' 'DMG layout placeholder; verified natively in build-dmg.sh' > "PocketMC-osx-$cpu.dmg"
    done
    bash scripts/check-release-artifacts.sh 1.0.0 "$tmp"
    mv pocketmc_1.0.0_arm64.deb arm64.saved
    if bash scripts/check-release-artifacts.sh 1.0.0 "$tmp"; then echo 'accepted missing arm64 Debian artifact' >&2; exit 1; fi
    cp pocketmc_1.0.0_amd64.deb pocketmc_1.0.0_arm64.deb
    if bash scripts/check-release-artifacts.sh 1.0.0 "$tmp"; then echo 'accepted mislabeled arm64 Debian artifact' >&2; exit 1; fi
  fi
  if bash scripts/build-deb.sh linux-other 1.0.0 "$pub"; then echo 'invalid RID accepted' >&2; exit 1; fi
else
  echo 'SKIP: Debian package layout requires dpkg-deb.'
fi
# No shell-script fixture can establish Gatekeeper or native CPU compatibility.
if [[ $(uname -s) == Darwin && -n "${MAC_PUBLISH_DIR:-}" ]]; then
  cpu=$(uname -m); rid=osx-arm64; [[ $cpu != x86_64 ]] || rid=osx-x64
  bash scripts/build-dmg.sh "$rid" 1.0.0 "$MAC_PUBLISH_DIR"
  ditto -x -k "PocketMC-$rid.zip" extracted
  unzip -Z1 "PocketMC-$rid.zip" | grep '^PocketMC.app/Contents/MacOS/PocketMC.App$' >/dev/null
  codesign --verify --deep --strict extracted/PocketMC.app
else
  echo 'SKIP: Native macOS bundle needs macOS + real MAC_PUBLISH_DIR.'
fi
echo 'Local packaging contract checks passed.'
