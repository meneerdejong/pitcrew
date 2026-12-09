#!/bin/bash
# Opens and closes windows hundreds of times on a private headless GNOME Shell: no sudo, nothing on the desktop. Without the gate
# (STRESS_GATE=0) Avalonia.Wayland 12.1.4 dies with exit 134 within a run. Usage: run-stress.sh [runs] [cycles]. Exit 0 when every run is clean.
runs=${1:-5}; cycles=${2:-300}
here=$(dirname "$(readlink -f "$0")")
dll=$here/bin/Debug/net10.0/LinuxWaylandWindowStress.dll
root=${XDG_CACHE_HOME:-$HOME/.cache}/pitcrew-window-stress; mkdir -p "$root"
bad=0
for n in $(seq 1 "$runs"); do
  d=$(mktemp -d "$root/XXXXXX"); mkdir -p "$d"/{home,data,config,cache,run}; chmod 700 "$d/run"
  cat > "$d/session.sh" <<S
#!/bin/bash
export XDG_RUNTIME_DIR=$d/run HOME=$d/home XDG_DATA_HOME=$d/data XDG_CONFIG_HOME=$d/config XDG_CACHE_HOME=$d/cache LIBGL_ALWAYS_SOFTWARE=1
unset DISPLAY WAYLAND_DISPLAY
gnome-shell --headless --virtual-monitor 1280x850 --wayland-display pcw > $d/shell.log 2>&1 &
shell=\$!
for i in \$(seq 1 100); do [ -S $d/run/pcw ] && break; sleep .2; done
WAYLAND_DISPLAY=pcw timeout ${STRESS_LIMIT:-150} dotnet $dll $cycles mixed > $d/app.log 2>&1
echo app-exit \$?
kill \$shell
S
  chmod +x "$d/session.sh"
  out=$(timeout $(( ${STRESS_LIMIT:-150}+30 )) dbus-run-session -- "$d/session.sh" 2>&1 | grep app-exit)
  gate=$(grep -E '^gate matched' "$d/app.log")
  echo "run $n: $out; ${gate:-no gate line}"
  if [ "$out" = "app-exit 0" ] && { [ "${STRESS_GATE:-1}" = 0 ] || [[ "$gate" == "gate matched $((cycles+1)), timed out 0" ]]; }; then rm -rf "$d"
  else bad=$((bad+1)); grep -E 'first-chance|at cycle' "$d/app.log" | tail -3; echo "kept $d"; fi
done
echo "clean $((runs-bad)) of $runs"
exit $((bad>0))
