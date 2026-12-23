#!/usr/bin/env bash
# Hermetic integration check. No GitHub access, sudo, actual home, or app data.
set -euo pipefail
if [[ $(uname -s) != Linux || $EUID == 0 ]]; then
  echo 'SKIP: requires non-root Linux; no changes made.'; exit 0
fi
repo=$(cd "$(dirname "$0")/../.." && pwd)
tmp=$(mktemp -d); trap 'rm -rf "$tmp"' EXIT
export HOME="$tmp/home with space" FIXTURE="$tmp/fixtures"
base="$HOME/.local/share/pocketmc"; launcher="$HOME/.local/bin/pocketmc"
mkdir -p "$base" "$FIXTURE" "$tmp/bin" "$tmp/publish/Assets" "$HOME/.pocketmc/instances/My World" "$HOME/.config/PocketMC"
printf 'original world\n' > "$HOME/.pocketmc/instances/My World/level.dat"
printf '{"original":true}\n' > "$HOME/.config/PocketMC/settings.json"
printf 'custom data\n' > "$base/previous-world.dat"
cat > "$tmp/bin/curl" <<'FAKE'
#!/usr/bin/env bash
set -eu
url= dest=
while [[ $# -gt 0 ]]; do
  case "$1" in https://*) url="$1";; -o) shift; dest="$1";; esac
  shift
done
case "$url" in
  https://api.github.com/repos/PocketMC/pocket-mc-linux-mac/releases/latest) printf '{"tag_name":"v1.2.3"}\n' > "$dest";;
  https://github.com/PocketMC/pocket-mc-linux-mac/releases/download/v1.2.3/PocketMC-linux-*.tar.gz) cp "$FIXTURE/payload.tgz" "$dest";;
  *) echo "Unexpected external URL in fixture" >&2; exit 1;;
esac
FAKE
chmod +x "$tmp/bin/curl"
export PATH="$tmp/bin:$PATH"
pack() {
  printf '#!/bin/sh\nprintf "%s\\n"\n' "$1" > "$tmp/publish/PocketMC.App"
  chmod +x "$tmp/publish/PocketMC.App"
  printf 'fixture icon' > "$tmp/publish/Assets/logo_highres.png"
  tar -C "$tmp/publish" -czf "$FIXTURE/payload.tgz" .
}
pack ONE
bash "$repo/install.sh" >/dev/null
[[ $("$launcher") == ONE ]]
old=$(readlink "$launcher")
mkdir -p "$(dirname "$old")/custom-world"
printf 'keep me' > "$(dirname "$old")/custom-world/level.dat"
# A corrupt payload must not alter the working launcher.
printf 'not an archive' > "$FIXTURE/payload.tgz"
if bash "$repo/install.sh" >/dev/null 2>&1; then echo 'Invalid upgrade accepted' >&2; exit 1; fi
[[ $(readlink "$launcher") == "$old" && $("$launcher") == ONE ]]
pack TWO
bash "$repo/install.sh" >/dev/null
new=$(readlink "$launcher")
[[ $new != "$old" && $("$launcher") == TWO ]]
grep -Fx "Exec=\"$launcher\" %u" "$HOME/.local/share/applications/pocketmc.desktop" >/dev/null
bash "$repo/uninstall.sh" --yes >/dev/null
[[ ! -e $launcher && ! -L $launcher && ! -e $new && ! -e $old ]]
[[ $(cat "$base/previous-world.dat") == 'custom data' ]]
[[ $(cat "$(dirname "$old")/custom-world/level.dat") == 'keep me' ]]
[[ $(cat "$HOME/.pocketmc/instances/My World/level.dat") == 'original world' ]]
[[ $(cat "$HOME/.config/PocketMC/settings.json") == '{"original":true}' ]]
echo "Linux scripted install, successful upgrade, failed upgrade, uninstall and data preservation passed."
