#!/usr/bin/env bash
set -euo pipefail
cd -- "$(dirname -- "${BASH_SOURCE[0]}")"
mkdir -p bin
compiler=${MINGW_CC:-x86_64-w64-mingw32-gcc}
build_dir=$(mktemp -d bin/.bridge-build-XXXXXXXX)
trap 'rm -rf -- "$build_dir"' EXIT
source_before=$(sha256sum bridge.c | cut -d ' ' -f 1)
script_before=$(sha256sum build.sh | cut -d ' ' -f 1)
for source in bridge fixture; do
  output="$build_dir/pitcrew-proton-bridge.exe"
  if [[ "$source" == fixture ]]; then output="$build_dir/bridge-fixture.exe"; fi
  "$compiler" -std=c11 -O2 -Wall -Wextra -Werror -municode -static -Wl,--no-insert-timestamp -o "$output" "$source.c"
done
[[ "$source_before" == "$(sha256sum bridge.c | cut -d ' ' -f 1)" && "$script_before" == "$(sha256sum build.sh | cut -d ' ' -f 1)" ]] || {
  echo 'Bridge source or build script changed while compiling; refusing to publish.' >&2; exit 1;
}
mv -f -- "$build_dir/pitcrew-proton-bridge.exe" bin/pitcrew-proton-bridge.exe
mv -f -- "$build_dir/bridge-fixture.exe" bin/bridge-fixture.exe
sha256sum bridge.c build.sh bin/pitcrew-proton-bridge.exe > "$build_dir/runtime.sha256"
mv -f -- "$build_dir/runtime.sha256" runtime.sha256
sha256sum --check runtime.sha256
