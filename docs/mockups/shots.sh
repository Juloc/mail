#!/usr/bin/env bash
# Takes the mockup pictures (served on 127.0.0.1, since Chromium does not load the icon sprite from file://): every page at 375 and 1440 px, light and dark. Runs through devq (machine rule C-08).
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
prof="$(mktemp -d)"
port=$((20000 + RANDOM % 20000))
python3 -m http.server "$port" --bind 127.0.0.1 --directory "$here" >/dev/null 2>&1 & srv=$!
trap 'kill "$srv"; rm -rf "$prof"' EXIT
sleep 1
mkdir -p "$here/shots"
pages="${*:-inbox thread compose approval}"   # one or more page names, or all
for page in $pages; do
  for w in 375 1440; do
    h=$([ "$w" = 375 ] && echo 812 || echo 900)
    for s in light dark; do
      q=$([ "$s" = dark ] && echo "?dark" || echo "")
      chromium --headless=new --no-sandbox --disable-gpu --hide-scrollbars --user-data-dir="$prof" \
        --window-size="$w,$h" --virtual-time-budget=1500 \
        --screenshot="$here/shots/$page-$w-$s.png" "http://127.0.0.1:$port/$page.html$q" >/dev/null 2>&1
    done
  done
done
ls "$here/shots" | wc -l
