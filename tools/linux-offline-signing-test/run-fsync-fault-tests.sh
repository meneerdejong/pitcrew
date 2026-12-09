#!/usr/bin/env bash
# Isolated synthetic key/package only. strace injects EIO in this child process only.
set -euo pipefail
app_dir=$(cd -- "$(dirname -- "$0")/../.." && pwd -P)
scratch=$(mktemp -d "${XDG_CACHE_HOME:-$HOME/.cache}/pitcrew-signer-fsync-fault-XXXXXX")
trap 'rm -rf -- "$scratch"' EXIT
test_dll="$app_dir/tools/linux-offline-signing-test/bin/Debug/net10.0/LinuxOfflineSigningTest.dll"
test -f "$test_dll"
ulimit -c 0
for error in EIO EINVAL EOPNOTSUPP; do
for mode in key-before key-after key-ready release-before release-after release-ready; do
    case "$mode" in
        key-before) suffix='/key>'; number=5 ;;
        key-after) suffix='/key>'; number=7 ;;
        key-ready) suffix='/key/READY>'; number=6 ;;
        release-before) suffix='/release>'; number=14 ;;
        release-after) suffix='/release>'; number=16 ;;
        release-ready) suffix='/release/READY>'; number=15 ;;
    esac
    trace="$scratch/$mode-$error.trace"
    TMPDIR="$scratch" strace -f -e trace=fsync -yy -e "inject=fsync:error=$error:when=$number" -o "$trace" \
        dotnet "$test_dll" --fsync-fault-probe "$mode"
    if ! grep -F "$suffix) = -1 $error" "$trace" | grep -Fq INJECTED; then
        printf 'The injected syscall did not match %s/%s\n' "$mode" "$error" >&2; exit 1
    fi
done
done
