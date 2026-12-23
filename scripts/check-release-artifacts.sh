#!/usr/bin/env bash
# Release gate, not a native app / installer execution test.
set -euo pipefail
[[ $# == 2 ]] || { echo "Usage: $0 VERSION ARTIFACT_DIRECTORY" >&2; exit 2; }
version=$1; dir=$2
[[ "$version" =~ ^[0-9]+([.][0-9]+){1,3}(-[a-zA-Z0-9]+([.-][a-zA-Z0-9]+)*)?$ && -d "$dir" ]] || exit 2
check_file() { [[ -f "$1" && ! -L "$1" && -s "$1" ]] || { echo "Missing or invalid release package: $1" >&2; exit 1; }; }
for rid in x64 arm64; do
  case "$rid" in x64) debarch=amd64 ;; arm64) debarch=arm64 ;; esac
  archive="$dir/PocketMC-linux-$rid.tar.gz"; deb="$dir/pocketmc_${version}_${debarch}.deb"
  zip="$dir/PocketMC-osx-$rid.zip"; dmg="$dir/PocketMC-osx-$rid.dmg"
  for file in "$archive" "$deb" "$zip" "$dmg"; do check_file "$file"; done
  tar -tzf "$archive" | grep -Fx -- './PocketMC.App' >/dev/null
  unzip -Z1 "$zip" | grep -Fx -- 'PocketMC.app/Contents/MacOS/PocketMC.App' >/dev/null
  [[ "$(dpkg-deb -f "$deb" Architecture)" == "$debarch" && "$(dpkg-deb -f "$deb" Version)" == "$version" ]] || { echo "Wrong Debian version/architecture: $deb" >&2; exit 1; }
done
echo "Eight desktop release packages present; TAR / ZIP application layout and DEB architectures match."
