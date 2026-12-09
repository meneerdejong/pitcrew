#!/usr/bin/env bash
# Test-only injected syscall failures in disposable private fixture roots.
set -euo pipefail
app_dir=$(cd -- "$(dirname -- "$0")/../.." && pwd -P)
scratch=$(mktemp -d "${XDG_CACHE_HOME:-$HOME/.cache}/pitcrew-handoff-fsync-fault-XXXXXX")
trap 'rm -rf -- "$scratch"' EXIT
test_dll="$app_dir/tools/linux-handoff-store-csharp/bin/Debug/net10.0/LinuxHandoffStoreTest.dll"
test -f "$test_dll"
ulimit -c 0
for error in EIO EINVAL EOPNOTSUPP; do
    for mode in handoff-receipt handoff-package state-identity extract-file; do
        case "$mode" in
            handoff-receipt) argument=--fsync-handoff; suffix='/receipt.bin>'; number=1 ;;
            handoff-package) argument=--fsync-handoff; suffix='/package.bin>'; number=2 ;;
            state-identity) argument=--fsync-state; suffix='/identity>'; number=1 ;;
            extract-file) argument=--fsync-extract-file; suffix='/extracted.bin>'; number=1 ;;
        esac
        trace="$scratch/$mode-$error.trace"
        strace -f -e trace=fsync -yy -e "inject=fsync:error=$error:when=$number" -o "$trace" dotnet "$test_dll" "$argument"
        if ! grep -F "$suffix) = -1 $error" "$trace" | grep -Fq INJECTED; then
            printf 'The injected syscall did not match %s/%s\n' "$mode" "$error" >&2; exit 1
        fi
    done
    # Filter on the exact file created by the real extractor, so earlier handoff fsyncs are not injected.
    target=$(mktemp -d /tmp/pitcrew-handoff-csharp-XXXXXX)
    trace="$scratch/extractor-$error.trace"
    strace -f -e trace=fsync -yy -P "$target/PitCrew/release-manifest.json" \
        -e "inject=fsync:error=$error:when=1" -o "$trace" dotnet "$test_dll" --extract-fsync "$target"
    if ! grep -F "/PitCrew/release-manifest.json>) = -1 $error" "$trace" | grep -Fq INJECTED; then
        printf 'The injected syscall did not match extractor/%s\n' "$error" >&2; exit 1
    fi
done
