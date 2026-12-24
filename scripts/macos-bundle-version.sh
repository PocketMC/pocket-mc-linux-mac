#!/usr/bin/env bash
set -euo pipefail
[[ $# == 2 ]] || { echo "Usage: $0 RELEASE_VERSION BUILD_SEQUENCE" >&2; exit 2; }
VERSION=$1; bundle_build=$2
[[ "$VERSION" =~ ^([0-9]+)[.]([0-9]+)[.]([0-9]+)([.][0-9]+)?(-[a-zA-Z0-9]+([.-][a-zA-Z0-9]+)*)?$ ]] || { echo 'Invalid release version for macOS bundle.' >&2; exit 1; }
bundle_short="${BASH_REMATCH[1]}.${BASH_REMATCH[2]}.${BASH_REMATCH[3]}"
[[ "$bundle_build" =~ ^[1-9][0-9]{0,6}$ ]] || { echo 'Set POCKETMC_MACOS_BUILD_NUMBER to a positive release sequence (up to 7 digits).' >&2; exit 1; }
# Encode the sequence without exceeding even the legacy 4.2.2 field widths.
bundle_build=$((20000+10#$bundle_build))
printf -v bundle_version '%d.%d.%d' "$((bundle_build/10000))" "$((bundle_build/100%100))" "$((bundle_build%100))"
printf '%s\n%s\n' "$bundle_short" "$bundle_version"
