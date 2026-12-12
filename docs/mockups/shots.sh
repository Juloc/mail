#!/usr/bin/env bash
# Takes the mockup pictures: every page at 375 and 1440 px, light and dark. Runs through devq (machine rule C-08).
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
prof="$(mktemp -d)"; trap 'rm -rf "$prof"' EXIT
mkdir -p "$here/shots"
for page in inbox thread compose approval; do
  for w in 375 1440; do
    h=$([ "$w" = 375 ] && echo 812 || echo 900)
    for s in light dark; do
      q=$([ "$s" = dark ] && echo "?dark" || echo "")
      chromium --headless=new --no-sandbox --disable-gpu --hide-scrollbars --user-data-dir="$prof" \
        --window-size="$w,$h" --virtual-time-budget=1500 \
        --screenshot="$here/shots/$page-$w-$s.png" "file://$here/$page.html$q" >/dev/null 2>&1
    done
  done
done
ls "$here/shots" | wc -l
