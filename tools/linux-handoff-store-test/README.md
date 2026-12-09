# Atomic handoff directory: Linux-only storage experiment

Run from the client repository on Linux:

```sh
python3 tools/linux-handoff-store-test/test_store.py -v
```

This is a **standalone fixture**, not a PitCrew service or installer. It creates
a fresh private temporary directory below `/tmp`, writes only short synthetic
bytes, and deletes its own fixture directory after the tests. It never opens an
app profile, user installation, real update, private key, network connection or
release artifact. Abruptly killing the test runner itself can leave its private
synthetic directory behind.

The storage experiment pins the parent directory with an open descriptor;
creates a unique private staging directory and two exclusive 0600 regular files;
validates file type, owner and link count; and syncs files and staging directory.
Immediately before publication it reopens and validates both files, syncs them,
the staging directory and the parent, and then uses Linux
`renameat2(RENAME_NOREPLACE)` within that same parent. It syncs the parent after
the rename. The resulting directory contains both files under one visible name.
An unsupported or cross-device rename fails; there is no copy/delete fallback.
Only recognized, validated staging entries may be discarded; unexpected or late
entries are not selected for deletion and prevent removal of the directory.

The tests use real parent-sent `SIGKILL` before rename, after rename before the
parent sync, and after parent sync, as well as two actual publisher processes.
They exercise symlink, hardlink, FIFO, missing/extra files, an existing or linked
destination, an fd-anchored parent whose path is replaced, and injected sync,
rename and interruption failures. A failure or interruption around an attempted
rename or after it may have succeeded is **uncertain**; the final directory is
not blindly deleted. Recovery would need to resync and independently verify the
contents. These process and filesystem tests do not simulate a real power loss.

The caller supplies a **previously trusted parent directory**. `open_root`
rejects a symlink for the final path and checks its owner/mode, but does not
safely resolve all ancestors; a real service needs an anchored component-by-
component `openat2`/`openat` strategy and a reviewed policy for mounts and file
systems. The fixture's private root, synchronous callbacks, and 4 KiB synthetic
file limits are test constraints, not a proposed production package limit or
async cancellation design. A crash may leave a staging directory. Its cautious
cleanup can itself fail and leave entries for inspection. `fsync` and `rename`
may block, and filesystems that do not support the required operations must fail
closed. Concurrent changes by a malicious process with the **same UID**, process
memory manipulation, or replacement/restoration of the whole storage tree are
outside this experiment's guarantees.

`receipt.bin` is only synthetic data: **no signature or trust is checked here**.
The name, successful rename and any completion marker must never be treated as
authority to install. A future consumer must use independently provisioned keys,
an appropriate clock and current version/high-water state, reverify the original
signed receipt and exact stable package bytes, and coordinate profile, close and
installation state with the appropriate cross-process locks. The sealed-memfd
installer experiment and receipt verifier are separate; this fixture neither
connects them nor establishes a trusted clock, rollback policy, launcher,
health check, migration or public release readiness.
