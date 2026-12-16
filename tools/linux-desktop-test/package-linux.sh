#!/usr/bin/env bash
# Build a local, self-contained archive. This script never publishes or changes versions.
set -euo pipefail
cd "$(dirname "$0")/../.."
destination="$(realpath -m "${1:?Pass an output directory}")"
if [[ -e "$destination" ]] && { [[ ! -d "$destination" ]] || [[ -n "$(find "$destination" -mindepth 1 -maxdepth 1 -print -quit)" ]]; }; then
  echo 'Choose an empty output directory; existing files are never packaged or overwritten.' >&2
  exit 1
fi
# PITCREW_RELEASE_PACKAGE=1 (9 December 2026, the owner chose signed Linux releases): a Release build with the voices and
# without the test marker, named PitCrew-<version>-linux-x64.tar.gz, ready for tools/linux-offline-signing `sign`. It is not
# published by this script: signing (the owner's key) and publishing are separate steps.
release="${PITCREW_RELEASE_PACKAGE:-0}"
configuration=Debug
[[ "$release" == 1 ]] && configuration=Release
voice_source="${PITCREW_VOICES_SOURCE:-}"
if [[ -z "$voice_source" ]]; then
  if [[ -d Voices ]]; then voice_source=Voices
  elif [[ -d ../Voices ]]; then voice_source=../Voices
  fi
fi
if [[ -n "$voice_source" ]]; then
  if [[ "$release" != 1 && "${PITCREW_ALLOW_VOICE_TEST_PACKAGE:-0}" != 1 ]]; then
    # A package with the voices is either a release (PITCREW_RELEASE_PACKAGE=1, signed afterwards with the owner's key) or an
    # explicitly local test (PITCREW_ALLOW_VOICE_TEST_PACKAGE=1, marked as not for redistribution).
    echo 'Choose PITCREW_RELEASE_PACKAGE=1 for a release package to sign, or PITCREW_ALLOW_VOICE_TEST_PACKAGE=1 for a local test package.' >&2
    exit 1
  fi
  python3 tools/linux-desktop-test/stage_voice_assets.py "$voice_source"
elif [[ "$release" == 1 ]]; then
  echo 'A release package needs the voices: set PITCREW_VOICES_SOURCE.' >&2
  exit 1
elif [[ "${PITCREW_ALLOW_SILENT_PACKAGE:-0}" == 1 ]]; then
  echo 'WARNING: building a silent test package without the public voice models.' >&2
else
  echo 'Public voice assets are missing. Set PITCREW_VOICES_SOURCE or use PITCREW_ALLOW_SILENT_PACKAGE=1 for an explicitly silent test package.' >&2
  exit 1
fi
version="$(sed -n 's/.*<Version>\([^<]*\)<\/Version>.*/\1/p' Directory.Build.props | head -n 1 | tr -d '\r')"
source tools/linux-desktop-test/release-version.sh
is_linux_release_version "$version" || { echo 'Invalid existing Linux release version' >&2; exit 1; }
mkdir -p "$destination/PitCrew"
(cd tools/linux-sdl && sha256sum --check runtime.sha256)
(cd tools/linux-vr && sha256sum --check runtime.sha256)
python3 tools/proton-shm-bridge/verify_inputs.py tools/proton-shm-bridge
python3 tools/linux-desktop-test/verify_native_inputs.py tools/linux-vr > "$destination/vr-build-inputs-verified.json"
dotnet publish PitCrew.Linux/PitCrew.Linux.csproj --no-restore -c "$configuration" -r linux-x64 --self-contained true \
  -p:PitCrewToolFramework=net10.0 -p:UseSharedCompilation=false -m:1 -o "$destination/PitCrew"
cp tools/linux-desktop-test/pitcrew "$destination/PitCrew/pitcrew"
cp tools/linux-desktop-test/pitcrew.desktop "$destination/PitCrew/pitcrew.desktop"
cp tools/linux-desktop-test/install-user.sh "$destination/PitCrew/install-user.sh"
# PitCrew is GPL-3.0 (9 December 2026): its licence, the third-party overview and the vendored SIPSorcery licence go along
cp LICENSE "$destination/PitCrew/LICENSE.txt"
cp THIRD-PARTY-NOTICES.md "$destination/PitCrew/THIRD-PARTY-NOTICES.md"
mkdir -p "$destination/PitCrew/Licenses"
cp vendor/SIPSorcery/LICENSE.md "$destination/PitCrew/Licenses/SIPSorcery-BSD-3-Clause.md"
chmod 755 "$destination/PitCrew/pitcrew" "$destination/PitCrew/PitCrew.Linux" "$destination/PitCrew/install-user.sh"
test -f "$destination/PitCrew/bridge/pitcrew-proton-bridge.exe"
test -f "$destination/PitCrew/bridge/pitcrew-proton-bridge"
[[ "$(sha256sum tools/proton-shm-bridge/bin/pitcrew-proton-bridge.exe | cut -d ' ' -f 1)" == "$(sha256sum "$destination/PitCrew/bridge/pitcrew-proton-bridge.exe" | cut -d ' ' -f 1)" ]] || { echo 'Published Proton bridge differs from the verified input.' >&2; exit 1; }
chmod 755 "$destination/PitCrew/bridge/pitcrew-proton-bridge"
test -f "$destination/PitCrew/vr/pitcrew-vr-host"
test -f "$destination/PitCrew/vr/libopenvr_api.so"
test -f "$destination/PitCrew/Licenses/OpenVR-BSD-3-Clause.txt"
chmod 755 "$destination/PitCrew/vr/pitcrew-vr-host"
for native in pitcrew-vr-host libopenvr_api.so; do
  [[ "$(sha256sum "tools/linux-vr/bin/linux-x64/$native" | cut -d ' ' -f 1)" == "$(sha256sum "$destination/PitCrew/vr/$native" | cut -d ' ' -f 1)" ]] || { echo 'Published VR artifact differs from the pinned input.' >&2; exit 1; }
done
sha256sum "$destination/PitCrew/vr/pitcrew-vr-host" "$destination/PitCrew/vr/libopenvr_api.so" > "$destination/vr-sha256.txt"
if [[ -n "$voice_source" ]]; then
  python3 tools/linux-desktop-test/stage_voice_assets.py "$voice_source" "$destination/PitCrew/Voices"
fi
# Carry the licence files supplied inside NuGet packages that actually have
# byte-matching assets in the bundle. This is only part of the notices review.
nuget_package_root="$(python3 - <<'PY'
import json
from pathlib import Path
data = json.loads(Path('PitCrew.Linux/obj/project.assets.json').read_text(encoding='utf-8'))
roots = list(data['packageFolders'])
if len(roots) != 1:
    raise SystemExit('Expected one NuGet package root; inspect multi-root restore before packaging.')
print(roots[0])
PY
)"
python3 tools/linux-license-inventory/stage_file_licenses.py \
  --deps "$destination/PitCrew/PitCrew.Linux.deps.json" --package-root "$nuget_package_root" \
  --bundle "$destination/PitCrew" --destination "$destination/PitCrew/Licenses/NuGet"
# Generic SPDX templates and parsed NuSpec metadata are explicitly labelled;
# they do not replace original notices or establish full copyright coverage.
python3 tools/linux-license-inventory/stage_expression_templates.py \
  --deps "$destination/PitCrew/PitCrew.Linux.deps.json" --package-root "$nuget_package_root" \
  --bundle "$destination/PitCrew" --destination "$destination/PitCrew/Licenses/SPDX-Templates"
# Supplemental source texts are tied to the exact previously examined package
# and binary bytes. They are evidence, not proof of source-to-binary provenance.
python3 tools/linux-license-inventory/stage_upstream_evidence.py \
  --deps "$destination/PitCrew/PitCrew.Linux.deps.json" --package-root "$nuget_package_root" \
  --bundle "$destination/PitCrew" --destination "$destination/PitCrew/Licenses/UpstreamEvidence"
# Copy the actual runtime pack's original licence and third-party notices only
# after matching the self-contained runtime assets to the same local archive.
python3 tools/linux-license-inventory/stage_runtime_notices.py \
  --runtimeconfig "$destination/PitCrew/PitCrew.Linux.runtimeconfig.json" \
  --deps "$destination/PitCrew/PitCrew.Linux.deps.json" --package-root "$nuget_package_root" \
  --bundle "$destination/PitCrew" --destination "$destination/PitCrew/Licenses/DotNetRuntime"
printf 'libwebkit2gtk-4.1-0\nlibpulse0\nzlib1g\n' > "$destination/PitCrew/dependencies.txt"
file "$destination/PitCrew/PitCrew.Linux" > "$destination/apphost-file.txt"
test -f "$destination/PitCrew/libcoreclr.so"
test -f "$destination/PitCrew/libhostpolicy.so"
test -f "$destination/PitCrew/libSDL2-2.0.so.0"
test -f "$destination/PitCrew/Licenses/SDL2.txt"
cmp -s PitCrew.Linux/Licenses/three-js-r170-MIT.txt "$destination/PitCrew/Licenses/three-js-r170-MIT.txt" || { echo 'Published three.js licence differs from the bundled upstream notice.' >&2; exit 1; }
test -f "$destination/PitCrew/Licenses/sherpa-onnx-Apache-2.0.txt"
test -f "$destination/PitCrew/Licenses/silero-vad-MIT.txt"
file "$destination/PitCrew/libSDL2-2.0.so.0" > "$destination/sdl-file.txt"
sha256sum "$destination/PitCrew/libSDL2-2.0.so.0" > "$destination/sdl-sha256.txt"
[[ "$(sha256sum tools/linux-sdl/bin/linux-x64/libSDL2-2.0.so.0 | cut -d ' ' -f 1)" == "$(cut -d ' ' -f 1 "$destination/sdl-sha256.txt")" ]] || { echo 'Published SDL artifact differs from the pinned input.' >&2; exit 1; }
ldd "$destination/PitCrew/libSDL2-2.0.so.0" > "$destination/sdl-ldd.txt"
if grep -q 'not found' "$destination/sdl-ldd.txt"; then cat "$destination/sdl-ldd.txt" >&2; exit 1; fi
ldd "$destination/PitCrew/PitCrew.Linux" > "$destination/apphost-ldd.txt"
if grep -q 'not found' "$destination/apphost-ldd.txt"; then cat "$destination/apphost-ldd.txt" >&2; exit 1; fi
command -v readelf >/dev/null
: > "$destination/elf-glibc-requirements.tsv"
while IFS= read -r -d '' library; do
  if readelf --file-header "$library" >/dev/null 2>&1; then
    versions="$(readelf --version-info "$library" 2>/dev/null || true)"
    required="$(printf '%s\n' "$versions" | grep -oE 'GLIBC_[0-9]+(\.[0-9]+)*' | sort -Vu | tail -n 1 || true)"
    all_required="$(printf '%s\n' "$versions" | grep -oE 'GLIBC_[A-Za-z0-9_.]+' | sort -Vu | paste -sd ',' - || true)"
    printf '%s\t%s\t%s\n' "${library#"$destination/PitCrew/"}" "${required:-none}" "${all_required:-none}" >> "$destination/elf-glibc-requirements.tsv"
  fi
done < <(find "$destination/PitCrew" -type f -print0)
cut -f 2 "$destination/elf-glibc-requirements.tsv" | grep '^GLIBC_' | sort -Vu | tail -n 1 > "$destination/bundle-maximum-glibc-symbol.txt"
# The managed-install fixture checks this identity against the app assembly and ELF header.
# It is package metadata, not a signature or permission to install automatically.
printf '{"schema":1,"platform":"linux-x64","version":"%s"}\n' "$version" > "$destination/PitCrew/release-manifest.json"
if [[ "$release" == 1 ]]; then
  # The name the app downloads (LinuxSignedPackageDownload: /downloads/PitCrew-X.Y.Z-linux-x64.tar.gz). Unsigned until the
  # owner runs `sign` on it; only the signed output's package.tar.gz is published.
  archive="$destination/PitCrew-$version-linux-x64.tar.gz"
else
  printf '%s\n' 'LOCAL TEST PACKAGE ONLY — DO NOT REDISTRIBUTE.' 'This is a local test build. Only a release package signed with the PitCrew release key is published.' > "$destination/PitCrew/NON-REDISTRIBUTABLE-TEST-PACKAGE.txt"
  archive="$destination/PitCrew-LOCAL-TEST-DO-NOT-PUBLISH-$version-linux-x64.tar.gz"
  printf '%s\n' 'LOCAL TEST PACKAGE ONLY — DO NOT REDISTRIBUTE OR PUBLISH.' > "$destination/LOCAL-TEST-DO-NOT-PUBLISH.txt"
fi
tar -C "$destination" -czf "$archive" PitCrew
sha256sum "$archive" > "$destination/archive-sha256.txt"
