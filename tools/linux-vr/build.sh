#!/usr/bin/env bash
set -euo pipefail
tool="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
destination="$(realpath -m "${1:?Pass an artifact directory}")"
[[ "$(uname -m)" == x86_64 ]] || { echo 'VR artifacts target Linux x86_64.' >&2; exit 1; }
printf '%s  %s\n' \
  94e5545370159c85f87cd6e15dd3739f7c919fc7a6e869f5e4ed463533a07ed0 "$tool/vendor/openvr.h" \
  9ba64e5288d450e4b856b7bfbb5de0fa0dcdbdbaba1ae71ccd5a7ae3ae7d6662 "$tool/bin/linux-x64/libopenvr_api.so" \
  f56ff606104d4ef18e617921a75c73ad73b5a1a1d70c69590c29de16919e04ad "$tool/vendor/OpenVR-LICENSE.txt" | sha256sum --check
mkdir -p "$destination"
export SOURCE_DATE_EPOCH=1760000000 LC_ALL=C TZ=UTC
g++ -std=c++17 -O2 -g -fno-omit-frame-pointer -Wall -Wextra -Werror \
  -ffile-prefix-map="$tool"=/usr/src/pitcrew-vr -I"$tool/vendor" "$tool/host.cpp" \
  -L"$tool/bin/linux-x64" -Wl,--disable-new-dtags,-rpath,'$ORIGIN' \
  -lopenvr_api -lX11 -lGL -ldl -pthread -o "$destination/pitcrew-vr-host.unstripped"
cp "$destination/pitcrew-vr-host.unstripped" "$destination/pitcrew-vr-host"
strip --strip-unneeded "$destination/pitcrew-vr-host"
cp "$tool/bin/linux-x64/libopenvr_api.so" "$destination/libopenvr_api.so"
cp "$tool/vendor/OpenVR-LICENSE.txt" "$destination/OpenVR-LICENSE.txt"
readelf --version-info "$destination/pitcrew-vr-host" > "$destination/elf-symbol-versions.txt"
readelf -d "$destination/pitcrew-vr-host" > "$destination/elf-dynamic.txt"
ldd "$destination/pitcrew-vr-host" > "$destination/ldd.txt"
if grep -q 'not found' "$destination/ldd.txt"; then cat "$destination/ldd.txt" >&2; exit 1; fi
dpkg-query -W > "$destination/builder-packages.txt"
g++ --version > "$destination/compiler.txt"
sha256sum "$destination/pitcrew-vr-host" "$destination/libopenvr_api.so" "$tool/host.cpp" > "$destination/artifact-sha256.txt"
"$destination/pitcrew-vr-host" --probe-abi > "$destination/abi-probe.json"
"$destination/pitcrew-vr-host" --probe-keyboard-owner > "$destination/keyboard-owner-probe.json"
