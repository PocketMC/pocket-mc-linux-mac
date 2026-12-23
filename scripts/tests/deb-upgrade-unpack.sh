#!/usr/bin/env bash
# Use a PRIVATE empty dpkg database. Tests dpkg file ownership/replacement/removal,
# NOT apt dependency resolution, post-install hooks, system installation, or GUI launch.
set -euo pipefail
if [[ $(uname -s) != Linux || $EUID == 0 ]]; then echo "Requires non-root Linux" >&2; exit 2; fi
if [[ $# != 2 ]]; then echo "Usage: $0 BASELINE_amd64.deb CANDIDATE_amd64.deb" >&2; exit 2; fi
for pkg in "$1" "$2"; do
  [[ $(dpkg-deb -f "$pkg" Package) == pocketmc ]]
  [[ $(dpkg-deb -f "$pkg" Architecture) == "$(dpkg --print-architecture)" ]]
  # No maintainer scripts, conffiles, or triggers in the verified PocketMC DEBs:
  # decline to use this convenience test on other package types.
  names=$(dpkg-deb --ctrl-tarfile "$pkg" | tar -tf -)
  if grep -vEx '(\./)?(control|md5sums)?/?' <<< "$names" | grep -q .; then
    echo 'Unexpected control entries; use a disposable desktop for this package.' >&2; exit 1
  fi
done
before=$(dpkg-deb -f "$1" Version); after=$(dpkg-deb -f "$2" Version)
dpkg --compare-versions "$after" gt "$before" || { echo 'Candidate version must be newer than baseline.' >&2; exit 2; }
root=$(mktemp -d); trap 'rm -rf "$root"' EXIT
db="$root/var/lib/dpkg"
mkdir -p "$db/updates" "$db/info" "$root/home/qa/.config/PocketMC" "$root/home/qa/world"
: > "$db/status"
printf 'test world\n' > "$root/home/qa/world/level.dat"
printf '{"CustomDataRoot":"/home/qa/world"}\n' > "$root/home/qa/.config/PocketMC/settings.json"
checksums() { sha256sum "$root/home/qa/world/level.dat" "$root/home/qa/.config/PocketMC/settings.json"; }
checksums > "$root/before"
# dpkg-deb extraction works without fake file ownership or elevated rights.
# Some managed Linux systems prohibit chown(), even with dpkg --force-not-root.
if ! command -v fakeroot >/dev/null; then
  dpkg-deb -x "$1" "$root"; prior=$(sha256sum "$root/usr/lib/pocketmc/PocketMC.App" | cut -d' ' -f1)
  dpkg-deb -x "$2" "$root"; current=$(sha256sum "$root/usr/lib/pocketmc/PocketMC.App" | cut -d' ' -f1)
  [[ $prior != "$current" && $(readlink "$root/usr/bin/pocketmc") == /usr/lib/pocketmc/PocketMC.App ]]
  checksums > "$root/after"; cmp "$root/before" "$root/after"
  echo "DEB archives $before -> $after extracted and replaced; world/settings survived."
  echo "SKIP: package-manager database replacement and removal require fakeroot or a disposable native host."
  exit 0
fi
stage() { fakeroot dpkg --root="$root" --admindir="$db" --log="$root/dpkg.log" --no-triggers "$@"; }
stage --unpack "$1"
prior=$(sha256sum "$root/usr/lib/pocketmc/PocketMC.App" | cut -d' ' -f1)
stage --unpack "$2"
current=$(sha256sum "$root/usr/lib/pocketmc/PocketMC.App" | cut -d' ' -f1)
[[ $prior != "$current" && $(readlink "$root/usr/bin/pocketmc") == /usr/lib/pocketmc/PocketMC.App ]]
[[ $(dpkg-query --admindir="$db" -W -f='${Version} ${db:Status-Status}' pocketmc) == "$after unpacked" ]]
checksums > "$root/after"; cmp "$root/before" "$root/after"
stage --remove pocketmc
[[ ! -L "$root/usr/bin/pocketmc" && ! -f "$root/usr/lib/pocketmc/PocketMC.App" ]]
checksums > "$root/after"; cmp "$root/before" "$root/after"
echo "Isolated dpkg real package replacement $before -> $after and removal passed. This is not an apt install, dependency/configuration or desktop test."
