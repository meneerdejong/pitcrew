#!/usr/bin/env bash
# Build the unmodified, verified upstream SDL2 source, solely in a private Linux builder.
set -euo pipefail
tool="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
archive="$(realpath "${1:?Pass the official SDL2-2.32.10.tar.gz archive}")"
destination="$(realpath -m "${2:?Pass a fresh artifact output directory}")"
expected=5f5993c530f084535c65a6879e9b26ad441169b3e25d789d83287040a9ca5165
printf '%s  %s\n' "$expected" "$archive" | sha256sum --check
[[ "$(uname -m)" == x86_64 ]] || { echo 'The packaged artifact targets Linux x86_64.' >&2; exit 1; }
work="$(mktemp -d /work/pitcrew-sdl2.XXXXXXXX)"
mkdir -p "$destination"
tar -xzf "$archive" -C "$work"
source="$work/SDL2-2.32.10"
export SOURCE_DATE_EPOCH=1760000000 LC_ALL=C TZ=UTC
cmake -S "$source" -B "$work/build" -G Ninja \
  -DCMAKE_BUILD_TYPE=Release -DCMAKE_C_FLAGS="-ffile-prefix-map=$work=/usr/src/pitcrew-sdl2" \
  -DSDL_SHARED=ON -DSDL_STATIC=OFF -DSDL_TEST=OFF -DSDL_TESTS=OFF \
  -DSDL_VIDEO=OFF -DSDL_RENDER=OFF -DSDL_DUMMYAUDIO=OFF -DSDL_DISKAUDIO=OFF \
  -DSDL_AUDIO=ON -DSDL_ALSA=ON -DSDL_ALSA_SHARED=ON \
  -DSDL_PULSEAUDIO=ON -DSDL_PULSEAUDIO_SHARED=ON -DSDL_PIPEWIRE=ON -DSDL_PIPEWIRE_SHARED=ON \
  -DSDL_JOYSTICK=ON -DSDL_HAPTIC=ON -DSDL_HIDAPI=ON -DSDL_HIDAPI_LIBUSB=ON -DSDL_LIBUDEV=ON
configuration="$work/build/include-config-release/SDL2/SDL_config.h"
for definition in SDL_AUDIO_DRIVER_ALSA SDL_AUDIO_DRIVER_PULSEAUDIO SDL_AUDIO_DRIVER_PIPEWIRE SDL_JOYSTICK_LINUX HAVE_LIBUDEV_H; do
  grep -q "^#define $definition 1" "$configuration" || { echo "Missing required native backend: $definition" >&2; exit 1; }
done
for backend in ALSA PULSEAUDIO PIPEWIRE; do
  grep -q "^#define SDL_AUDIO_DRIVER_${backend}_DYNAMIC \"" "$configuration" || { echo "Backend is not dynamically loaded: $backend" >&2; exit 1; }
done
cmake --build "$work/build" --parallel 2
cp -L "$work/build/libSDL2-2.0.so.0" "$destination/libSDL2-2.0.so.0"
strip --strip-unneeded "$destination/libSDL2-2.0.so.0"
cp "$source/LICENSE.txt" "$destination/SDL2.txt"
cp "$source/src/hidapi/LICENSE-bsd.txt" "$destination/SDL2-HIDAPI-BSD.txt"
cp "$work/build/CMakeCache.txt" "$destination/CMakeCache.txt"
cp "$configuration" "$destination/SDL_config.h"
{
  printf 'SDL2 version: 2.32.10\nSource SHA256: %s\nSource URL: https://github.com/libsdl-org/SDL/releases/download/release-2.32.10/SDL2-2.32.10.tar.gz\n' "$expected"
  printf 'Source modifications: none\nBuild variant: shared audio, joystick, haptic; video/render/test/dummy/disk disabled\nArchitecture: '; uname -m
  cc --version | head -n 1
  cmake --version | head -n 1
  sha256sum "$destination/libSDL2-2.0.so.0" "$destination/SDL2.txt"
} > "$destination/build-metadata.txt"
ldd "$destination/libSDL2-2.0.so.0" > "$destination/ldd.txt"
if grep -q 'not found' "$destination/ldd.txt"; then cat "$destination/ldd.txt" >&2; exit 1; fi
readelf --version-info "$destination/libSDL2-2.0.so.0" > "$destination/elf-symbol-versions.txt"
readelf -d "$destination/libSDL2-2.0.so.0" > "$destination/elf-dynamic.txt"
while IFS= read -r needed; do
  case "$needed" in
    libc.so.6|libm.so.6|libdl.so.2|libpthread.so.0|librt.so.1|ld-linux-x86-64.so.2) ;;
    *) echo "Unexpected hard dependency in private SDL2: $needed" >&2; exit 1 ;;
  esac
done < <(sed -n 's/.*(NEEDED).*\[\([^]]*\)\].*/\1/p' "$destination/elf-dynamic.txt")
dpkg-query -W > "$destination/builder-packages.txt"
dpkg-query -W gcc libc6-dev cmake ninja-build pkg-config libasound2-dev libpulse-dev libpipewire-0.3-dev libudev-dev libusb-1.0-0-dev libdbus-1-dev > "$destination/build-input-packages.txt"
cc -std=c11 -O2 -Wall -Wextra -Werror -I"$work/build/include-config-release/SDL2" -I"$source/include" \
  "$tool/runtime-probe.c" -L"$destination" -Wl,-rpath,'$ORIGIN' -l:libSDL2-2.0.so.0 -lm -o "$destination/runtime-probe"
