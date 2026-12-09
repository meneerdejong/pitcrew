#!/usr/bin/env bash
# Executed as a different unprivileged user from the builder, on native container storage.
set -euo pipefail
if [[ "${1:-}" != session ]]; then exec dbus-run-session -- bash "$0" session; fi
[[ "$(id -u)" == 10002 ]]
umask 077
export LIBGL_ALWAYS_SOFTWARE=1 LP_NUM_THREADS=2 XDG_SESSION_TYPE=wayland
if [[ "$PITCREW_INSTALL_CASE" == default ]]; then unset XDG_DATA_HOME; fi
unset WAYLAND_DISPLAY
Xvfb :98 -screen 0 1280x850x24 -nolisten tcp > "$HOME/evidence/xvfb.log" 2>&1 & outer=$!
compositor=
cleanup() {
  [[ -z "$compositor" ]] || { kill "$compositor" 2>/dev/null || true; wait "$compositor" 2>/dev/null || true; }
  kill "$outer" 2>/dev/null || true; wait "$outer" 2>/dev/null || true
  pulseaudio --kill >/dev/null 2>&1 || true
}
trap cleanup EXIT
for _ in {1..50}; do DISPLAY=:98 xdpyinfo >/dev/null 2>&1 && break; sleep .1; done
DISPLAY=:98 WAYLAND_DISPLAY=pitcrew-install weston --backend=x11-backend.so --renderer=gl --xwayland --socket=pitcrew-install --width=1280 --height=850 --idle-time=0 --no-config --log="$HOME/evidence/weston.log" > "$HOME/evidence/weston-stdio.log" 2>&1 & compositor=$!
display=
for _ in {1..70}; do
  if [[ -f "$HOME/evidence/weston.log" ]]; then
    display=$(sed -n 's/.*xserver listening on display \(:[0-9]*\).*/\1/p' "$HOME/evidence/weston.log" | tail -n 1)
  fi
  [[ -n "$display" ]] && break; kill -0 "$compositor"; sleep .1
done
[[ -n "$display" && "$display" != :98 ]]
export DISPLAY="$display" PITCREW_COMPOSITOR_DISPLAY=:98 PITCREW_INSTALL_TEST=1 DOTNET_ROOT=/no-installed-runtime
dbus-update-activation-environment DISPLAY 'WAYLAND_DISPLAY=' XDG_RUNTIME_DIR XDG_SESSION_TYPE
for _ in {1..70}; do xdpyinfo > "$HOME/evidence/xwayland-info.txt" 2>&1 && break; sleep .1; done
pulseaudio --daemonize=yes --exit-idle-time=-1 --log-target="file:$HOME/evidence/pulseaudio.log"
pactl load-module module-null-sink sink_name=pitcrew_test rate=48000 channels=1
pactl load-module module-remap-source master=pitcrew_test.monitor source_name=pitcrew_mic
pactl set-default-sink pitcrew_test; pactl set-default-source pitcrew_mic
export PULSE_SOURCE=pitcrew_mic
mapfile -t archives < <(find /artifacts/package -maxdepth 1 -name 'PitCrew-*-linux-x64.tar.gz' -print)
[[ ${#archives[@]} == 1 ]] || { echo 'Exactly one current package is required.' >&2; exit 1; }
archive=${archives[0]}
if [[ -n "${PITCREW_UPGRADE_FROM:-}" ]]; then
  timeout 180 dotnet /work/App/tools/linux-vr-test/bin/Debug/net10.0/LinuxVrTest.dll --upgrade-user-probe "$PITCREW_UPGRADE_FROM" "$archive" "$HOME/evidence/install.json"
else
  timeout 90 dotnet /work/App/tools/linux-vr-test/bin/Debug/net10.0/LinuxVrTest.dll --installed-user-probe "$archive" "$HOME/evidence/install.json"
fi
