# Synthetic XDG state bootstrap experiment

Run on Linux x86-64 with Python 3:

```sh
python3 tools/linux-state-bootstrap-test/test_bootstrap.py
```

This is a **standalone test fixture**, not an application service or installer.
Tests create a fresh private temporary root and short synthetic identity markers;
all synthetic absolute paths are resolved *inside that root descriptor*. They do
not open an actual home, XDG path, PitCrew profile or installation, or use a
network or signing key. A killed runner can leave its temporary tree behind.
The supplied root fd is a trusted private test anchor; this does not establish a
trustworthy anchor from `/` on a real machine.

A nonempty absolute synthetic `XDG_STATE_HOME` is used as supplied; an empty,
missing, or relative value uses the synthetic absolute `HOME/.local/state`.
Invalid path syntax or a missing, unsafe or inaccessible absolute XDG path fails
without silently switching to HOME. Every existing component is opened relative
to its parent using `openat2` with BENEATH, NO_SYMLINKS, NO_MAGICLINKS and
NO_XDEV; each directory must be owned by the effective user with mode exactly
0700. This intentionally strict test policy does **not** imply that real system
ancestors like `/home` must be user-owned 0700. It neither creates missing base
components nor changes permissions of existing directories. Unsupported syscalls
fail closed. For the production question, see the XDG specification:
https://specifications.freedesktop.org/basedir/latest/ .

An explicit boolean enables first setup; otherwise the caller must independently
supply a prior random identity and the existing private, single-link marker must
match exactly. The decision and prior identity are **not** derived from the state
being checked. The test caller retains that identity only in test memory; a real
independent persistent identity source, first-setup policy and recovery flow are
not designed. If both that external information and the state vanish, this
fixture cannot distinguish loss from a new setup. A marker is not a signing key,
authorization to install, or anti-rollback proof against a same-user attacker.

First setup exclusively creates a random pending directory and marker, fsyncs
them and the parent, then uses `renameat2(RENAME_NOREPLACE)` and fsyncs the
parent. An already-present final is preserved; its failure reports the generated
pending name. Stage and potentially successful rename failures report uncertainty
and never blindly delete pending or final. The in-process uncertain result carries
the candidate identity for correlation, not as proof of a completed transaction.
A process kill/OOM may prevent any result or identity from reaching the caller;
startup inventory and safe cleanup/recovery are not implemented. `fsync` and
rename can block, and power-loss durability is not established by these tests.

Tests include a deterministic symlink replacement immediately before an open,
two competing first setups in separate processes, existing and replaced marker
checks, and injected EXDEV/ENOSYS and sync/after-rename failures. The EXDEV test
is an injection: it does not create or cross an actual mount. NO_XDEV on every
component under the private root is intentionally conservative; choosing a real
trusted mount anchor and handling common separate `/home`, bind mounts, ACLs,
FUSE/NFS and other filesystems remains product policy and needs real testing.
The fixture does not defeat hostile same-UID processes, already-open external
file descriptors, kernel/root compromise or wholesale restoration of state. Its
path-replacement test only covers the described timing, not every race.
