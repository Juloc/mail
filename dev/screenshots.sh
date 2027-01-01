#!/usr/bin/env bash
# All pictures of the README (docs/pictures/) and of the store (store/pictures/), made again from nothing with one call: dev/screenshots.sh
# A throwaway PostgreSQL in Docker, the real app with a stand-in mailbox full of made-up mail (dev/pictures-seed.sql, dev/pictures.cs), and a headless Chromium.
# Needs Docker, the .NET SDK, Chromium and ImageMagick (magick). Everything it starts is removed afterwards. Look at the pictures before they go in.
# PICTURES_RAW=<folder> keeps the plain screenshots (PNG) there.
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
cd "$root"
work="$(mktemp -d)"
raw="${PICTURES_RAW:-$work/raw}"
db="mail-pictures-$$"
trap 'docker rm -f -v "$db" >/dev/null 2>&1 || true; rm -rf "$work"' EXIT
mkdir -p "$raw" "$work/photos" docs/pictures store/pictures
rm -rf "$raw"/data-*

# three small pictures from the lake, drawn here
lake() { # lake <file> <sky top> <sky bottom> <sun x> <water> <hill>
  magick -size 480x360 "gradient:$2-$3" \
    -fill "#ffe29a" -draw "circle $4,120 $4,152" \
    -fill "$6" -draw "path 'M 0,230 C 90,150 170,190 240,215 C 320,170 400,160 480,205 L 480,240 L 0,240 Z'" \
    -fill "$5" -draw "rectangle 0,232 480,360" \
    -stroke "#ffffff80" -strokewidth 3 -draw "line $(($4 - 40)),262 $(($4 + 40)),262 line $(($4 - 24)),284 $(($4 + 24)),284 line $(($4 - 10)),306 $(($4 + 10)),306" \
    -stroke none -fill "#3b2f2f" -draw "polygon 70,300 170,300 150,318 90,318" \
    -fill "#fdf6ec" -draw "polygon 118,240 118,296 158,296" -quality 86 "$1"
}
lake "$work/photos/lake-1.jpg" "#7ec8f2" "#dff1fb" 360 "#3f8fb5" "#4c7a5a"
lake "$work/photos/lake-2.jpg" "#f7a072" "#fde2a7" 240 "#8a6f8f" "#5d5a6e"
lake "$work/photos/lake-3.jpg" "#2d3a6b" "#e58c8a" 130 "#33486f" "#26304d"

docker run -d --name "$db" -e POSTGRES_HOST_AUTH_METHOD=trust -p 127.0.0.1::5432 postgres:18-alpine >/dev/null
port="$(docker port "$db" 5432 | head -n 1 | sed 's/.*://')"
for _ in $(seq 60); do docker exec "$db" pg_isready -q -h 127.0.0.1 -U postgres && break; sleep 0.5; done
PICTURES_DB="Host=127.0.0.1;Port=$port;Username=postgres" dotnet run dev/pictures.cs -- "$root" "$raw" "$work/photos"

# GitHub: rounded corners, a hairline and a soft shadow on transparent ground, so they stand on a light and on a dark page
framed() { # framed <raw> <name> <width> <radius>
  magick "$raw/$1.png" -resize "$3x" -alpha set \
    \( +clone -alpha transparent -fill white -draw "roundrectangle 0,0 %[fx:w-1],%[fx:h-1] $4,$4" \) -compose DstIn -composite \
    -compose over \( +clone -alpha transparent -fill none -stroke "#80808055" -strokewidth 2 -draw "roundrectangle 1,1 %[fx:w-2],%[fx:h-2] $4,$4" \) -composite \
    \( +clone -background black -shadow 28x18+0+10 \) +swap -background none -layers merge +repage \
    -quality 82 -define webp:alpha-quality=90 -define webp:method=6 "docs/pictures/$2.webp"
}
framed en-conversation-phone conversation-phone 720 44
framed en-inbox-phone-dark inbox-phone-dark 720 44
framed en-tidy tidy 1920 22
framed en-vouchers vouchers 1920 22
cp base/src/Base.Web/AppIcons/mail/icon.svg docs/pictures/icon.svg

# the head of the README and the strip "part of JulOS": dev/banner/*.html, filled here and photographed on transparent ground
banner() { # banner <name> <width> <height> <sed script>
  sed -e "$4" "dev/banner/$1.html" >"$work/$1.html"
  chromium --headless=new --no-sandbox --hide-scrollbars --allow-file-access-from-files --default-background-color=00000000 --force-device-scale-factor=2 \
    --window-size="$2,$3" --screenshot="$work/$1.png" "file://$work/$1.html" >/dev/null 2>&1
  magick "$work/$1.png" -resize 1920x -quality 86 -define webp:alpha-quality=95 -define webp:method=6 "docs/pictures/$1.webp"
}
icons="$root/base/src/Base.Web/AppIcons"
font="/@font-face/s|FONT|file://$root/base/src/Base.Ui/Kit/fonts/InterTightVariable.woff2|"
banner head 1280 460 "$font; s|NAME|Mail|; s|LINE|All your mailboxes in one quiet inbox. On your own server.|; s|ICON|file://$icons/mail/icon.svg|; s|SHOT|file://$raw/en-inbox.png|; s|PHONE|file://$raw/en-conversation-phone.png|"
family=""
for app in to-do calendar files finance health school remote docker caddy ai pages nas; do [ -f "$icons/$app/icon.svg" ] && family+="<img src=\"file://$icons/$app/icon.svg\">"; done
banner julos 1280 210 "$font; s|JULOS|file://$icons/julos/icon.svg|; s|ICONS|$family|"

# the store: as they are, under 250 KB
store() { magick "$raw/$1.png" -resize "$3x" -quality 82 -define webp:method=6 "store/pictures/$2.webp"; }
store de-inbox posteingang 1920
store de-conversation-phone gespraech-handy 780
store de-tidy aufraeumen 1920
store de-vouchers gutscheine 1920
store de-inbox-dark posteingang-dunkel 1920
store de-compose schreiben 1920
ls -l docs/pictures store/pictures
