#!/usr/bin/env bash
# Fail only our synthetic download's fsync in a disposable child process.
set -euo pipefail
app_dir=$(cd -- "$(dirname -- "$0")/../.." && pwd -P)
scratch=$(mktemp -d "${XDG_CACHE_HOME:-$HOME/.cache}/pitcrew-download-fsync-fault-XXXXXX")
trap 'rm -rf -- "$scratch"' EXIT
ulimit -c 0
for error in EIO EINVAL EOPNOTSUPP; do
    for mode in checksum signed; do
        case "$mode" in
            checksum) dll="$app_dir/tools/linux-update-check-test/bin/Debug/net10.0/LinuxUpdateCheckTest.dll"; prefix='/.pitcrew-download-' ;;
            signed) dll="$app_dir/tools/linux-signed-download-test/bin/Debug/net10.0/LinuxSignedDownloadTest.dll"; prefix='/.pitcrew-signed-download-' ;;
        esac
        trace="$scratch/$mode-$error.trace"
        strace -f -e trace=fsync -yy -e "inject=fsync:error=$error:when=1" -o "$trace" dotnet "$dll" --fsync-fault
        if ! grep -F "$prefix" "$trace" | grep -F "= -1 $error" | grep -Fq INJECTED; then
            printf 'The injected syscall did not match %s/%s\n' "$mode" "$error" >&2; exit 1
        fi
    done
done
