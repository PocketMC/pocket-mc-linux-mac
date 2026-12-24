#!/usr/bin/env bash
# Real local ELF binaries, isolated temp HOME. No network, system writes, or game launch.
set -euo pipefail
if [[ $(uname -s) != Linux || $EUID == 0 || ! -x /usr/bin/python3 ]]; then echo 'SKIP: needs non-root Linux + system python3.'; exit 0; fi
repo=$(cd "$(dirname "$0")/../.." && pwd)
tmp=$(mktemp -d); trap 'rm -rf "$tmp"' EXIT
tmp=$(cd "$tmp" && pwd -P)
export HOME="$tmp/user home"
umask 022
base="$HOME/.local/share/pocketmc"; rel="$base/releases"; old="$rel/build.original"; bin="$HOME/.local/bin"
mkdir -p "$old" "$bin" "$tmp/new" "$HOME/.config/PocketMC" "$HOME/.pocketmc/Instances/demo/world"
printf '{"unchanged":true}' > "$HOME/.config/PocketMC/settings.json"
printf 'world bytes' > "$HOME/.pocketmc/Instances/demo/world/level.dat"
cp /bin/true "$old/PocketMC.App"; printf './PocketMC.App\0' > "$old/.pocketmc-files"; ln -s "$old/PocketMC.App" "$bin/pocketmc"
cp /bin/echo "$tmp/new/PocketMC.App"; tar -C "$tmp/new" -czf "$tmp/good.tar.gz" .
hash() { sha256sum "$1" | cut -d' ' -f1; }
apply() { bash "$repo/scripts/apply-desktop-update.sh" apply "$1" "$2" "$3" "$4"; }
rollback() { bash "$repo/scripts/apply-desktop-update.sh" rollback "$1"; }
reject() { if "$@" >/dev/null 2>&1; then echo "Unexpected success: $1" >&2; exit 1; fi; }
orig="$old/PocketMC.App"; sum=$(hash "$tmp/good.tar.gz")
reject apply "$tmp/good.tar.gz" "$(printf '0%.0s' {1..64})" v1.2.3 "$orig"
reject apply "$tmp/good.tar.gz" "$sum" '../../bad' "$orig"
reject apply "$tmp/good.tar.gz" "$sum" v1.2.3 /usr/bin/false
echo data > "$tmp/outside"
ln -s "$tmp/outside" "$tmp/new/not-an-icon"
tar -C "$tmp/new" -czf "$tmp/link.tar.gz" .
reject apply "$tmp/link.tar.gz" "$(hash "$tmp/link.tar.gz")" v1.2.3 "$orig"
[[ $(cat "$tmp/outside") == data && $(readlink "$bin/pocketmc") == "$orig" ]]
apply "$tmp/good.tar.gz" "$sum" v1.2.3 "$orig"
active=$(readlink "$bin/pocketmc")
[[ $active != "$orig" && $(hash "$active") == "$(hash /bin/echo)" && -x "$orig" ]]
reject rollback "$orig" # the old active process has not restarted into its new executable
echo 'changed' >> "$orig"; reject rollback "$active"; [[ $(readlink "$bin/pocketmc") == "$active" ]]
cp /bin/true "$orig"; rollback "$active"
[[ $(readlink "$bin/pocketmc") == "$orig" && $(hash "$orig") == "$(hash /bin/true)" ]]
[[ $(cat "$HOME/.config/PocketMC/settings.json") == '{"unchanged":true}' && $(cat "$HOME/.pocketmc/Instances/demo/world/level.dat") == 'world bytes' ]]
# Unknown/package-manager/macOS scopes must not get launcher writes; clients show a manual path.
rm "$old/.pocketmc-files"; reject apply "$tmp/good.tar.gz" "$sum" v1.2.3 "$orig"
[[ $(readlink "$bin/pocketmc") == "$orig" ]]
echo 'Verified staged-byte apply, exact rollback, rejected invalid inputs, custom data retained; local Linux TAR helper only.'
