#!/usr/bin/env bash
set -euo pipefail
cd /work/App
tool=tools/linux-desktop-test

if [[ "${1:-}" == prepare ]]; then
  dotnet --info > /artifacts/dotnet-info.txt
  cat /etc/os-release > /artifacts/os-release.txt
  dpkg-query -W > /artifacts/native-packages.txt
  projects=()
  case "${PITCREW_TEST_SUITE:-all}" in
    all) projects=("$tool/LinuxDesktopTest.csproj" tools/sync-safety-test/SyncSafetyTest tools/beamng-test/BeamNGReaderTest tools/ac-test/AcModTest tools/modes-sim/ModesSim tools/linux-key-test/LinuxKeyTest.csproj tools/linux-platform-test/WebRtcLoopbackTest tools/linux-platform-test/LinuxPlatformTest tools/linux-vr-test/LinuxVrTest.csproj) ;;
    native) projects=("$tool/LinuxDesktopTest.csproj") ;;
    keys) projects=(tools/linux-key-test/LinuxKeyTest.csproj) ;;
    platform) projects=(tools/linux-platform-test/LinuxPlatformTest) ;;
    webrtc) projects=(tools/linux-platform-test/WebRtcLoopbackTest) ;;
    managed-vr|real-vr|vr|installed) projects=(tools/linux-vr-test/LinuxVrTest.csproj) ;;
    bridge|desktop) ;;
    *) echo 'Unknown explicit test suite' >&2; exit 2 ;;
  esac
  if [[ "${PITCREW_TEST_BRIDGE:-0}" == 1 ]]; then
    bash tools/proton-shm-bridge/build.sh
    cp -a tools/proton-shm-bridge/bin /artifacts/bridge-bin
    case "${PITCREW_TEST_SUITE:-all}" in all|native|bridge) projects+=(tools/proton-shm-bridge/BridgeTest) ;; esac
  fi
  for project in "${projects[@]}"; do
    dotnet restore "$project" -r linux-x64 --configfile "$tool/NuGet.Config" -p:PitCrewToolFramework=net10.0 --disable-parallel
    dotnet build "$project" --no-restore -c Debug -r linux-x64 -p:AppendRuntimeIdentifierToOutputPath=false -p:PitCrewToolFramework=net10.0 -p:UseSharedCompilation=false -m:1
  done
  if [[ "${PITCREW_TEST_DESKTOP:-0}" == 1 ]]; then
    if [[ -n "${PITCREW_CANDIDATE_PACKAGE:-}" ]]; then
      mkdir -p /artifacts/package
      cp "$PITCREW_CANDIDATE_PACKAGE" /artifacts/package/
      tar -xzf "$PITCREW_CANDIDATE_PACKAGE" -C /artifacts/package
      sha256sum "$PITCREW_CANDIDATE_PACKAGE" > /artifacts/reused-candidate-sha256.txt
    else
      dotnet restore PitCrew.Linux/PitCrew.Linux.csproj -r linux-x64 --configfile "$tool/NuGet.Config" -p:SelfContained=true -p:PitCrewToolFramework=net10.0 --disable-parallel
      # A smoke-only package may intentionally omit --voices; it is not a release package.
      PITCREW_ALLOW_SILENT_PACKAGE=1 PITCREW_ALLOW_VOICE_TEST_PACKAGE=1 bash "$tool/package-linux.sh" /artifacts/package
    fi
  fi
  exit
fi

if [[ "${1:-}" == test ]]; then
  exec dbus-run-session -- bash "$tool/run-in-container.sh" session
fi

if [[ "${1:-}" == session ]]; then
  if [[ "${PITCREW_DISPLAY_SESSION:-x11}" != x11 ]]; then
    exec timeout 120 bash "$tool/compositor-session.sh"
  fi
  Xvfb :99 -screen 0 1280x800x24 -nolisten tcp > /artifacts/xvfb.log 2>&1 &
  xvfb_pid=$!
  trap 'pulseaudio --kill >/dev/null 2>&1 || true; kill "$xvfb_pid" 2>/dev/null || true' EXIT
  for _ in {1..50}; do xdpyinfo >/dev/null 2>&1 && break; sleep 0.1; done
  pulseaudio --daemonize=yes --exit-idle-time=-1 --log-target=file:/artifacts/pulseaudio.log
  pactl load-module module-null-sink sink_name=pitcrew_test rate=48000 channels=1
  pactl load-module module-remap-source master=pitcrew_test.monitor source_name=pitcrew_mic source_properties=device.description=PitCrew_Test_Microphone
  pactl set-default-sink pitcrew_test
  pactl set-default-source pitcrew_mic
  export PULSE_SOURCE=pitcrew_mic
  pactl info > /artifacts/pulseaudio-info.txt
  pactl list short sources > /artifacts/pulseaudio-sources.txt
  failed=0
  run_suite() {
    local name="$1"; shift
    local status=0
    "$@" > >(tee "/artifacts/$name.log") 2>&1 || status=$?
    printf '%s\t%s\n' "$name" "$status" >> /artifacts/suite-exit-codes.tsv
    if [[ "$status" != 0 ]]; then failed=1; fi
  }
  if [[ "${PITCREW_TEST_SUITE:-all}" == all || "${PITCREW_TEST_SUITE:-all}" == native ]]; then
    run_suite native timeout 240 dotnet "$tool/bin/Debug/net10.0/LinuxDesktopTest.dll" /artifacts/runtime-tests.json
    run_suite champ-money timeout 240 dotnet "$tool/bin/Debug/net10.0/LinuxDesktopTest.dll" --champ-money /artifacts/champ-money-tests.json
  fi
  if [[ "${PITCREW_TEST_SUITE:-all}" == all ]]; then
    run_suite sync dotnet tools/sync-safety-test/SyncSafetyTest/bin/Debug/net10.0/SyncSafetyTest.dll
    run_suite beamng dotnet tools/beamng-test/BeamNGReaderTest/bin/Debug/net10.0/BeamNGReaderTest.dll
    run_suite ac dotnet tools/ac-test/AcModTest/bin/Debug/net10.0/AcModTest.dll
    run_suite modes dotnet tools/modes-sim/ModesSim/bin/Debug/net10.0/ModesSim.dll
  fi
  if [[ "${PITCREW_TEST_SUITE:-all}" == all || "${PITCREW_TEST_SUITE:-all}" == keys ]]; then
    run_suite keys-bind dotnet tools/linux-key-test/bin/Debug/net10.0/LinuxKeyTest.dll /artifacts/keys
    run_suite keys-overlay dotnet tools/linux-key-test/bin/Debug/net10.0/LinuxKeyTest.dll /home/pitcrew/key-evidence
    cp -a /home/pitcrew/key-evidence /artifacts/keys-overlay
  fi
  if [[ "${PITCREW_TEST_SUITE:-all}" == all || "${PITCREW_TEST_SUITE:-all}" == platform ]]; then
    ffmpeg -hide_banner -loglevel error -f lavfi -i 'sine=frequency=523.25:duration=0.3' -codec:a libmp3lame /artifacts/test.mp3
    run_suite platform dotnet tools/linux-platform-test/LinuxPlatformTest/bin/Debug/net10.0/LinuxPlatformTest.dll --mp3 /artifacts/test.mp3 --evidence /artifacts/platform
  fi
  if [[ "${PITCREW_TEST_SUITE:-all}" == all || "${PITCREW_TEST_SUITE:-all}" == webrtc ]]; then
    if [[ -f tools/linux-platform-test/WebRtcLoopbackTest/bin/Debug/net10.0/WebRtcLoopbackTest.dll ]]; then
      run_suite webrtc timeout 90 dotnet tools/linux-platform-test/WebRtcLoopbackTest/bin/Debug/net10.0/WebRtcLoopbackTest.dll /artifacts/webrtc
    fi
  fi
  if [[ "${PITCREW_TEST_SUITE:-all}" == all || "${PITCREW_TEST_SUITE:-all}" == managed-vr || "${PITCREW_TEST_SUITE:-all}" == vr ]]; then
    run_suite managed-vr timeout 45 env PITCREW_LINUX_VR_TEST=1 dotnet tools/linux-vr-test/bin/Debug/net10.0/LinuxVrTest.dll /artifacts/managed-vr-tests.json
  fi
  if [[ "${PITCREW_TEST_SUITE:-all}" == real-vr || "${PITCREW_TEST_SUITE:-all}" == vr ]]; then
    run_suite real-vr timeout 20 env PITCREW_LINUX_VR_TEST=1 dotnet tools/linux-vr-test/bin/Debug/net10.0/LinuxVrTest.dll --real-native-probe /artifacts/real-native-probe.json
  fi
  if [[ "${PITCREW_TEST_BRIDGE:-0}" == 1 && ( "${PITCREW_TEST_SUITE:-all}" == all || "${PITCREW_TEST_SUITE:-all}" == native || "${PITCREW_TEST_SUITE:-all}" == bridge ) ]]; then
    export WINEDEBUG=-all WINEARCH=win64
    export WINEDLLOVERRIDES='mscoree,mshtml='
    export WINEPREFIX='/home/pitcrew/wine environment probe'
    wine="${PITCREW_WINE:-/usr/lib/wine/wine64}"
    run_suite wine-environment timeout 45 "$wine" cmd /c exit 0
    run_suite bridge timeout 150 dotnet tools/proton-shm-bridge/BridgeTest/bin/Debug/net10.0/BridgeTest.dll \
      --wine "$wine" --bin /work/App/tools/proton-shm-bridge/bin --evidence /artifacts/bridge
  fi
  if [[ "${PITCREW_TEST_DESKTOP:-0}" == 1 ]]; then
    run_suite desktop timeout 90 env DOTNET_ROOT=/no-installed-runtime /artifacts/package/PitCrew/pitcrew --smoke-test /artifacts/desktop-smoke.json
  fi
  exit "$failed"
fi

echo 'Expected prepare or test' >&2
exit 2
