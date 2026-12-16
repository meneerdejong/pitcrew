#!/usr/bin/env bash
# Does the packed Linux app open on a clean Ubuntu? (16 December 2026: from 13 December every Linux build stopped at once on a
# HUD control that only Windows had. It compiled, and every other check passed.) Unpacks the archive, starts it in a
# container without a network, .NET or the project's files, waits, takes a picture and stops it. Needs Docker and bash:
#   bash tools/linux-desktop-test/start-test.sh <PitCrew-x.y.z-linux-x64.tar.gz> <empty output folder> [arguments for the app]
set -euo pipefail
archive="$(realpath "${1:?Pass the archive}")"
out="$(realpath -m "${2:?Pass an empty output folder}")"
shift 2
mkdir -p "$out/app" "$out/evidence" "$out/image"
tar -xf "$archive" -C "$out/app"
chmod 777 "$out/evidence"
cat > "$out/image/Dockerfile" <<'X'
FROM ubuntu:24.04
ENV DEBIAN_FRONTEND=noninteractive
RUN apt-get update && apt-get install --no-install-recommends -y xvfb x11-utils xdotool imagemagick pulseaudio dbus-x11 \
  libfontconfig1 libx11-6 libice6 libsm6 libxrandr2 libxi6 libxcursor1 libxkbcommon0 libxkbcommon-x11-0 libgl1 libegl1 libgl1-mesa-dri \
  libpulse0 libasound2t64 zlib1g fonts-dejavu-core ca-certificates unzip file && rm -rf /var/lib/apt/lists/*
USER 1000
X
docker build -q -t pitcrew-start-test "$out/image" > /dev/null
cat > "$out/go.sh" <<'X'
cd /app/*/
export DISPLAY=:9 HOME=/tmp/home LIBGL_ALWAYS_SOFTWARE=1; mkdir -p "$HOME"
Xvfb :9 -screen 0 1600x1000x24 > /dev/null 2>&1 & sleep 2
pulseaudio --daemonize=yes --exit-idle-time=-1 > /dev/null 2>&1
start=./pitcrew; [ -f "$start" ] || start=./pitcrew-rust
"$start" "$@" > /evidence/app.log 2>&1 & app=$!
sleep 20
import -window root /evidence/window.png
xwininfo -root -tree | grep -i pitcrew > /evidence/windows.txt
kill -0 "$app" 2>/dev/null && [ -s /evidence/windows.txt ]; result=$?
[ -f "$HOME/.local/share/PitCrew/last_crash.json" ] && cp "$HOME/.local/share/PitCrew/last_crash.json" /evidence/
kill "$app" 2>/dev/null
exit $result
X
if docker run --rm --network none -v "$out/app:/app" -v "$out/evidence:/evidence" -v "$out/go.sh:/go.sh:ro" pitcrew-start-test \
  dbus-run-session -- bash /go.sh "$@"; then echo "The app opened and was still running after 20 seconds. Picture: $out/evidence/window.png"
else echo 'The app did not open:'; tail -20 "$out/evidence/app.log"; exit 1; fi
