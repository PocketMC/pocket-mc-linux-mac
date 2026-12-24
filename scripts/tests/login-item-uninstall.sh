#!/usr/bin/env bash
# Cross-platform shell contract in disposable homes. Does not bootstrap launchd.
set -euo pipefail
if [[ $EUID == 0 ]]; then echo 'SKIP: requires non-root user'; exit 0; fi
repo=$(cd "$(dirname "$0")/../.." && pwd)
tmp=$(mktemp -d)
# A macOS TMPDIR often traverses /var -> /private/var. Use the real test home.
tmp=$(cd "$tmp" && pwd -P)
trap 'rm -rf "$tmp"' EXIT
mkdir "$tmp/bin"
cat > "$tmp/bin/uname" <<'UNAME'
#!/bin/sh
printf '%s\n' "$TEST_OS"
UNAME
chmod +x "$tmp/bin/uname"; export PATH="$tmp/bin:$PATH"
for TEST_OS in Linux Darwin; do
  export TEST_OS HOME="$tmp/$TEST_OS home" XDG_CONFIG_HOME="$tmp/$TEST_OS config"
  if [[ $TEST_OS == Linux ]]; then
    dir="$XDG_CONFIG_HOME/autostart"; name=io.github.pocketmc.desktop; marker='# PocketMC managed login item v1'
  else
    dir="$HOME/Library/LaunchAgents"; name=io.github.pocketmc.desktop.plist; marker='<!--PocketMC managed login item v1-->'
  fi
  file="$dir/$name"; mkdir -p "$dir" "$HOME"
  printf 'do not touch' > "$dir/another-app"
  printf '%s\n' "prefix $marker suffix" > "$file"
  bash "$repo/uninstall.sh" --yes >/dev/null; [[ -f "$file" ]]
  printf '%s\n' "$marker" > "$file"
  bash "$repo/uninstall.sh" --yes >/dev/null; [[ ! -e "$file" && -f "$dir/another-app" ]]
  printf '%s\n' "$marker" > "$tmp/target-$TEST_OS"
  ln -s "$tmp/target-$TEST_OS" "$file"
  bash "$repo/uninstall.sh" --yes >/dev/null; [[ -L "$file" && -f "$tmp/target-$TEST_OS" ]]
  rm "$file"; mv "$dir" "$dir.real"; ln -s "$dir.real" "$dir"
  printf '%s\n' "$marker" > "$file"
  bash "$repo/uninstall.sh" --yes >/dev/null; [[ -f "$file" && -f "$dir/another-app" ]]
done
echo 'Login-item uninstall contract passed: managed paths only, symlink file/ancestor and unrelated entries preserved.'
