#!/usr/bin/env bash
# On Linux/non-root: use actual release/candidate tarballs already downloaded by the operator.
# Reconstruct the old flat user install, exercise the new installer. Never launch either binary.
set -euo pipefail
if [[ $(uname -s) != Linux || $EUID == 0 ]]; then echo 'Requires non-root Linux.' >&2; exit 2; fi
if [[ $# != 2 ]]; then echo "Usage: $0 RELEASE_BASELINE.tar.gz CANDIDATE.tar.gz" >&2; exit 2; fi
repo=$(cd "$(dirname "$0")/../.." && pwd)
prior=$(realpath "$1"); candidate=$(realpath "$2")
scratch=$(mktemp -d); trap 'rm -rf "$scratch"' EXIT
export HOME="$scratch/home with spaces"
base="$HOME/.local/share/pocketmc"; bin="$HOME/.local/bin"; conf="$HOME/.config/PocketMC"; worldroot="$base/servers chosen by user"
mkdir -p "$base" "$bin" "$conf" "$scratch/mock" "$worldroot/Instances/QA/world" "$worldroot/Backups"
tar --no-same-owner -xzf "$prior" -C "$base"
test -x "$base/PocketMC.App"; ln -s "$base/PocketMC.App" "$bin/pocketmc"
printf '{"CustomDataRoot":"%s"}\n' "$worldroot" > "$conf/settings.json"
printf 'world fixture bytes\n' > "$worldroot/Instances/QA/world/level.dat"
printf 'backup fixture bytes\n' > "$worldroot/Backups/qa.zip"
checksums() { sha256sum "$conf/settings.json" "$worldroot/Instances/QA/world/level.dat" "$worldroot/Backups/qa.zip"; }
checksums > "$scratch/before"
# Avoid refreshing anyone's real GitHub version or using a public update feed.
cat > "$scratch/mock/curl" <<'CURL'
#!/usr/bin/env bash
set -eu
url=""; output=""
while [[ $# -gt 0 ]]; do case "$1" in https://*) url="$1";; -o) shift; output="$1";; esac; shift; done
case "$url" in
  https://api.github.com/repos/PocketMC/pocket-mc-linux-mac/releases/latest) printf '{"tag_name":"v0.0.0-qa"}\n' > "$output";;
  https://github.com/PocketMC/pocket-mc-linux-mac/releases/download/v0.0.0-qa/PocketMC-linux-*.tar.gz) cp "$CANDIDATE" "$output";;
  https://raw.githubusercontent.com/PocketMC/pocket-mc-linux-mac/*/docs/assets/branding/logo.png) cp "$QA_ICON" "$output";;
  *) echo 'Unplanned URL in offline test' >&2; exit 1;;
esac
CURL
chmod +x "$scratch/mock/curl"
export PATH="$scratch/mock:$PATH" CANDIDATE="$candidate" QA_ICON="$repo/PocketMC.App/Assets/logo_highres.png"
bash "$repo/install.sh" >/dev/null
checksums > "$scratch/after"; cmp "$scratch/before" "$scratch/after"
installed=$(realpath "$bin/pocketmc")
[[ -x "$installed" && $installed == "$base/releases/"* ]]
member=$(tar -tzf "$candidate" | grep -Ex '(\./)?PocketMC\.App')
expected=$(tar -xOzf "$candidate" "$member" | sha256sum | cut -d' ' -f1)
actual=$(sha256sum "$installed" | cut -d' ' -f1)
[[ $actual == "$expected" ]]
readelf -h "$installed" | grep -E 'Class:|Machine:'
echo "Real archived payload installed via launcher (SHA-256: $actual)."
bash "$repo/uninstall.sh" --yes >/dev/null
checksums > "$scratch/after"; cmp "$scratch/before" "$scratch/after"
[[ ! -L "$bin/pocketmc" && ! -e "$installed" && -x "$base/PocketMC.App" ]]
echo 'Actual legacy-to-candidate archive upgrade preserved the disposable custom-root world, backup and settings; uninstall preserved unlisted files. This did not launch or join a game.'
