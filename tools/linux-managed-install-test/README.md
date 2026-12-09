# Linux managed-install prototype

Run from the App checkout:

```sh
dotnet run --project tools/linux-managed-install-test/LinuxManagedInstallTest.csproj -c Debug
```

This is fixture-only code, not an app service or an installer command. It creates
synthetic archives and a private throwaway root under `~/.cache`, never starts a
package, never touches a real installation or its launcher, and removes its own
test data. The package builder now emits `release-manifest.json` containing schema,
platform and version; archives made before that change do not contain it.
To validate a previously built local archive in a throwaway root, pass
`-- --package /absolute/path/PitCrew-LOCAL-TEST-DO-NOT-PUBLISH-0.8.6-linux-x64.tar.gz 0.8.6` to the
command above. The supplied version must match the package; this does not
install, launch, sign or publish it.

The prototype rejects nonempty or shared roots, linked paths, a bad package hash,
unsafe tar entries, invalid package identity, changed release contents and
invalid rollback targets. It copies the package into a Linux memfd, requires
write, growth, shrink and seal seals, then hashes and extracts the same open
descriptor. The tests attempt real writes, truncation and growth after hashing,
replace the source path, and force a sealing failure with a writable mapping.
The compressed fixture copy is limited to 256 MiB; memfd uses memory/swap and
this cap does not reserve resources or prevent memory pressure or an OOM kill.
Unsupported kernels, allocation and sealing errors have no path-based fallback.
This is a test-only cap, not a product package policy; large real packages,
low-memory/cgroup conditions and resource recovery remain untested. Seals bind
only archive bytes, not extracted files, process memory or state against other
processes with the same UID. The prototype checks the
assembly version and x86-64 ELF header without executing them, stores hashes of
extracted files, and writes `current` and `previous` together in one atomically
replaced status file. An intact release left by a simulated interruption can be
verified and resumed. Rollback records the exact source, target and previous-after
in a bounded journal, flushes the file and syncs its directory before switching.
Recovery validates the journal and releases, syncs again if needed, completes
the same transaction and durably removes the journal. New installation and
rollback requests are refused while recovery is pending. A retry cannot
silently reverse an already applied rollback. `GetState` also refuses a pending
or invalid journal; callers must explicitly recover first. Raw `state.json`
can hold either the old or new state during an interrupted transaction and is
not a startable decision. A future launcher needs one lock spanning recovery,
validation and executable selection; separate calls to this fixture API do not
provide that atomic launcher contract. The fixtures terminate separate
processes at six points around journal creation, state change and removal,
including after state rename but before its directory fsync;
they also simulate sync failures and malformed journals. These are process
interruptions and error injection, not tests of real power loss.

Cooperating callers can supply `expectedCurrent` to `Install`. The prototype
compares it with the current release under the same lock as the installation
before copying or switching. A mismatch, including an empty state, is refused.
Omitting it preserves the old behavior. This comparison does not record a durable
version high-water mark or prevent an explicit rollback followed by replay; an
uncertain successful switch also requires reconciliation before retry.

An opt-in v2 fixture root adds a local high-water experiment. Bootstrap writes
and syncs an explicit empty state before publishing the v2 marker; a partial
pre-marker bootstrap is refused. For v2, current, previous and highest accepted
version plus digest are stored together in the atomically replaced state file.
The existing install lock covers comparison and switch: a lower version or the
same highest version with a different digest is refused. Explicit rollback to
the validated previous release keeps the high-water mark; the exact highest
identity may subsequently be restored. Missing or malformed v2 state is
refused, not silently interpreted as a v1 state. There is no automatic v1
migration. These rules are fixture choices, not product release policy.

The signed composition fixture tests this with synthetic signed releases and
separate restarted processes. It interrupts installations around release
publication, state file sync, rename and directory sync, and interrupts
rollback while its journal is pending. It checks retry, rollback recovery and
refusal after restart, including an injected directory-sync error after rename.
The tests simulate process termination and errors; they do not prove actual
power-loss behavior or filesystem guarantees. A failed sync can leave either
consistent state after a real crash, with success only confirmed after sync.
This local state cannot detect an attacker or restoration process replacing
the entire root, marker or history with an older coherent copy; it cannot
protect against same-user modification, untrusted clocks, keys or metadata.
The prototype does not authenticate a version/hash by itself. An interrupted
pre-marker bootstrap or corrupted protected state requires investigation;
there is no automatic repair or migration policy.

The fixture-only `TryConfirmCurrent` can reconcile a previously authenticated
version and digest after an uncertain switch. It holds the install lock while
checking v2 state and rollback journal, comparing current and high-water,
validating local inventory and syncing directories. False means not confirmed;
validation or sync errors throw. The caller must authenticate the identity
beforehand. The inventory is unsigned and can be modified along with extracted
files by the same UID, so this is not independent verification of the archive.
The result is a snapshot: a launcher needs a lock spanning its own selection.

This is not ready for product integration. SHA-256 from the same server checks
integrity but is not an independently authenticated signature. The signed
release format and trusted-key policy do not exist yet. It has no launcher,
health check, rollback UI, automated integration of journal recovery, or policy
for migrating legacy Piper voices. The journal has no protection from an attacker
with the same user account, nor a policy for recovering a corrupt journal. An
otherwise healthy rollback target can still be blocked when the source selected
as `PreviousAfter` becomes damaged after the journal was created. Recovery
retains the journal and refuses to select a different plan: a production design
needs an explicit, safely reviewed repair or abandonment policy for this case.
After the state has already switched, the target is revalidated on recovery,
but the prior release can subsequently be damaged and requires separate checks
before any later rollback. An
interruption before journal rename can leave an unused temporary file, which this
prototype does not automatically remove. Filesystem durability depends on the
underlying filesystem honoring file and directory fsync. An interrupted
initialization that leaves an incomplete temporary marker is conservatively
refused and requires investigation; it is not deleted automatically. It uses
path-based filesystem operations rather than a full directory-fd / `openat`
design, so its ownership checks do not close every time-of-check/time-of-use
race, particularly against another process with the same UID. The ELF check
validates the header, not whether the whole executable or its dependencies can run. The fixture tests
are not proof that real packages, filesystems, crashes, or upgrades work.
