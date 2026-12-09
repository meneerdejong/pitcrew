#!/usr/bin/env bash
# Real private Weston session. The application's selected backend is verified separately in its JSON.
set -euo pipefail
mode=${PITCREW_DISPLAY_SESSION:?Select an explicit compositor session}
case "$mode" in wayland-headless|wayland-nested|xwayland) ;; *) exit 2 ;; esac
export LIBGL_ALWAYS_SOFTWARE=1 LP_NUM_THREADS=2 XDG_SESSION_TYPE=wayland XKB_DEFAULT_LAYOUT=us
unset DISPLAY
compositor= app= outer= capture= input=
cleanup() {
  for owned in "$input" "$capture" "$app" "$compositor" "$outer"; do
    [[ -z "$owned" ]] || kill "$owned" 2>/dev/null || true
  done
  pulseaudio --kill >/dev/null 2>&1 || true
}
trap cleanup EXIT
if [[ "$mode" != wayland-headless ]]; then
  Xvfb :98 -screen 0 1280x850x24 -nolisten tcp > /artifacts/nested-xvfb.log 2>&1 & outer=$!
  for _ in {1..50}; do DISPLAY=:98 xdpyinfo >/dev/null 2>&1 && break; sleep .1; done
  DISPLAY=:98 glxinfo -B > /artifacts/mesa-renderer.txt 2>&1
fi
export WAYLAND_DISPLAY=pitcrew-wayland
weston_args=(--renderer=gl --socket="$WAYLAND_DISPLAY" --width=1280 --height=850 --idle-time=0 --no-config --log=/artifacts/weston.log)
if [[ "$mode" == wayland-headless ]]; then weston_args+=(--backend=headless-backend.so)
else weston_args+=(--backend=x11-backend.so); fi
if [[ "$mode" == xwayland ]]; then weston_args+=(--xwayland); fi
if [[ "$mode" == wayland-headless ]]; then
  WAYLAND_DEBUG=server weston "${weston_args[@]}" > /artifacts/wayland-server.log 2>&1 &
else
  DISPLAY=:98 WAYLAND_DEBUG=server weston "${weston_args[@]}" > /artifacts/wayland-server.log 2>&1 &
fi
compositor=$!
for _ in {1..70}; do
  [[ -S "$XDG_RUNTIME_DIR/$WAYLAND_DISPLAY" ]] && break
  kill -0 "$compositor" 2>/dev/null || { cat /artifacts/weston.log >&2; exit 1; }
  sleep .1
done
[[ -S "$XDG_RUNTIME_DIR/$WAYLAND_DISPLAY" ]]
wayland-info > /artifacts/wayland-info.txt 2>&1
pulseaudio --daemonize=yes --exit-idle-time=-1 --log-target=file:/artifacts/pulseaudio.log
pactl load-module module-null-sink sink_name=pitcrew_test rate=48000 channels=1
pactl load-module module-remap-source master=pitcrew_test.monitor source_name=pitcrew_mic
pactl set-default-sink pitcrew_test
pactl set-default-source pitcrew_mic
export PULSE_SOURCE=pitcrew_mic
args=(--smoke-test /artifacts/desktop-smoke.json)
if [[ "$mode" == xwayland ]]; then
  for _ in {1..70}; do
    display=$(sed -n 's/.*xserver listening on display \(:[0-9]*\).*/\1/p' /artifacts/weston.log | tail -n 1)
    [[ -n "$display" ]] && break; sleep .1
  done
  [[ -n "${display:-}" ]] || { cat /artifacts/weston.log >&2; exit 1; }
  args+=(--display-backend x11)
  dbus-update-activation-environment "DISPLAY=$display" 'WAYLAND_DISPLAY=' XDG_RUNTIME_DIR XDG_SESSION_TYPE
  env -u WAYLAND_DISPLAY DISPLAY="$display" DOTNET_ROOT=/no-installed-runtime /artifacts/package/PitCrew/pitcrew "${args[@]}" > /artifacts/desktop.log 2>&1 &
else
  args+=(--display-backend wayland)
  dbus-update-activation-environment 'DISPLAY=' WAYLAND_DISPLAY XDG_RUNTIME_DIR XDG_SESSION_TYPE
  if [[ "$mode" == wayland-nested ]]; then args+=(--native-input-probe /artifacts/native-input-ready); fi
  env -u DISPLAY WAYLAND_DEBUG=1 DOTNET_ROOT=/no-installed-runtime /artifacts/package/PitCrew/pitcrew "${args[@]}" > /artifacts/desktop.log 2>&1 &
fi
app=$!
for _ in {1..30}; do
  executable=$(readlink "/proc/$app/exe" 2>/dev/null || true)
  [[ "$executable" == */PitCrew.Linux ]] && break
  kill -0 "$app" 2>/dev/null || break; sleep .05
done
readlink "/proc/$app/exe" > /artifacts/app-executable.txt || true
tr '\0' '\n' < "/proc/$app/environ" | grep -E '^(DISPLAY|WAYLAND_DISPLAY|XDG_SESSION_TYPE|HOME|XDG_RUNTIME_DIR|DOTNET_ROOT)=' > /artifacts/app-display-environment.txt || true
if [[ "$mode" != wayland-headless ]]; then
  (
    for _ in {1..120}; do
      kill -0 "$app" 2>/dev/null || exit 0
      if [[ "$mode" == xwayland ]]; then
        if DISPLAY="$display" xwininfo -root -tree 2>/dev/null | grep -q 'PitCrew'; then break; fi
      elif grep -q 'wl_keyboard@.*enter(' /artifacts/desktop.log && [[ -f /artifacts/native-input-ready ]]; then break; fi
      sleep .1
    done
    sleep .5
    DISPLAY=:98 xwininfo -root -tree > /artifacts/compositor-x11-window-tree.txt 2>&1
    if [[ "$mode" == xwayland ]]; then
      DISPLAY="$display" xwininfo -root -tree > /artifacts/xwayland-client-window-tree.txt 2>&1
      ps -eo pid,args | grep '[X]wayland' > /artifacts/xwayland-process.txt
    fi
    ffmpeg -hide_banner -loglevel error -f x11grab -video_size 1280x850 -i :98 -frames:v 1 /artifacts/compositor.png
  ) & capture=$!
fi
if [[ "$mode" == wayland-nested ]]; then
  (
    set -x
    for _ in {1..150}; do
      kill -0 "$app" 2>/dev/null || exit 1
      [[ -f /artifacts/native-input-ready ]] && break; sleep .1
    done
    [[ -f /artifacts/native-input-ready ]]
    # The only outer X11 window is the owned Weston output. Its WM_NAME/_NET_WM_PID properties are
    # not portable, so use real PointerRoot focus from entering/clicking that known private output.
    for _ in {1..60}; do
      grep -q 'wl_keyboard@.*enter(' /artifacts/desktop.log && break
      kill -0 "$app" 2>/dev/null || exit 1; sleep .05
    done
    grep -q 'wl_keyboard@.*enter(' /artifacts/desktop.log
    # The observed account form's username field in this fixed 1280x850 fixture. This real click activates
    # Weston's X11 keyboard delivery as in the separately proven weston-simple-egl prerequisite.
    DISPLAY=:98 xdotool mousemove 400 280 click 1
    # PointerRoot focus is valid without an outer WM; xdotool getwindowfocus treats it as BadWindow.
    DISPLAY=:98 xdotool getmouselocation
    DISPLAY=:98 xdotool key Shift_L
    DISPLAY=:98 xdotool type --clearmodifiers --delay 20 -- 'wayland-fixture'
  ) > /artifacts/native-input-injection.log 2>&1 & input=$!
fi
status=0; wait "$app" || status=$?
app=
if [[ -n "$input" ]]; then wait "$input" || status=1; input=; fi
if [[ -n "$capture" ]]; then wait "$capture" || status=1; capture=; fi
printf 'desktop\t%s\n' "$status" >> /artifacts/suite-exit-codes.tsv
exit "$status"
