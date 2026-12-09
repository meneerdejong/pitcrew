# Signed handoff storage: isolated C# experiment

This is a Linux x64-only integration fixture, not a product installer. It links
`PitCrew.Services/Desktop/LinuxHandoffNativeStore.cs` and `LinuxPreparedHandoff.cs`, the actual
internal storage and authenticated-handoff composition compiled into Services. Run:

```sh
dotnet run --project tools/linux-handoff-store-csharp/LinuxHandoffStoreTest.csproj -c Debug
```

It uses a fresh, owner-only test directory under `/tmp`, temporary synthetic P-256 keys and fake
package bytes. No real key, game, user installation, profile or network is accessed. A process
interrupted by the operating system can leave its private synthetic test directory behind.

The fixture stages an original signed receipt and package, re-verifies the staged bytes using
independently supplied trust/time/version, syncs the files and directories, then uses an exclusive
same-parent `renameat2(RENAME_NOREPLACE)` inside a short simulated profile guard. A separate close
gate remains held through the parent-directory `fsync`; expensive copying and file sync occur before
the profile guard. Error, cancellation or interruption after rename may have become visible is an
uncertain result: the final directory is never blindly deleted and a future consumer must reverify.
If staging itself fails and conservative cleanup also fails, the fixture reports the generated
pending id together with both errors and leaves unknown entries untouched. Closing a prepared
handoff only closes its descriptor; it deliberately does not perform fallible cleanup that could
mask an earlier error. A caller can explicitly request conservative discard before any rename;
failed discard is reported and the pending entry is left for inspection. Unused pending entries
may therefore remain until a separately reviewed cleanup procedure handles them.
Failure or interruption around `mkdirat` or opening its result is separately reported as an
uncertain staging creation with its generated id; no identity was established so the fixture does
not delete that path. Process kill or OOM cannot report an in-process outcome, and discovering or
recovering abandoned staging directories after such termination remains undefined.

The fixture opens only its newly created private `/tmp` root. The Services storage primitive
accepts an already securely obtained directory descriptor, duplicates it with `F_DUPFD_CLOEXEC`,
checks that it is a readable, user-owned 0700 directory, and owns the duplicate independently of
the caller. It never opens an initial root by path; the caller must establish safe ancestry and
mount policy before passing the descriptor. The primitive itself does not authenticate the pair,
check signing trust or current version, acquire profile/install guards, or guarantee that callers
perform the necessary fsyncs. Those steps are composed by the unconnected Services handoff and exercised by this fixture.
There is no application caller, production path resolver, profile, trust lifecycle, or launcher yet.
`openat2`/`renameat2`/directory fsync failures fail closed, without a copy/delete fallback. Support
for mount crossings, older kernels and filesystems such as FUSE/NFS requires an explicit policy;
`renameat2` itself can block while the short profile guard is held.
The close gate's semaphore wait is synchronous but cancellation-aware. The fixture runs the wait
on a worker thread and passes the handoff token; cancellation while waiting does not release another
publisher's gate. A callback or filesystem syscall already underway may still block cancellation.

The fixture does not protect against malicious changes by another process with the same UID or a
whole-tree rollback. The result remains tied to the original directory descriptor and caller's
profile generation; real UI must suppress stale completion after a profile switch. Nor do process
termination and injected failures prove real power-loss durability or actual package compatibility.
The eventual consumer must independently revalidate trust and the exact stable bytes under its own
cross-process installation lock, with a reviewed high-water and rollback policy.

The service's internal stage-creation callback remains solely to inject a deterministic failure
after `mkdirat` in the linked integration test; normal calls pass no callback. No test-only
preprocessor variant of the service code is used. Descriptor ownership, refusal of closed, file,
O_PATH and non-private descriptors, and close-on-exec are tested on the actual linked source.

`PreparedHandoff` duplicates the trusted root descriptor, rechecks trust before copying,
binds the staged envelope byte-for-byte to the offer revalidated under the profile guard, and
reauthenticates the staged receipt and package. Injected publication and profile guards must
cooperate with all relevant state changes. Their callbacks are synchronous, single-use and
confined to their calling thread; late, cross-thread and repeated callbacks are rejected.
The publication guard must remain held through parent fsync and the profile guard through
rename; the test adapts the real close gate, not an Avalonia dependency in Services. Competing
publish/discard/dispose calls are refused during an operation. The caller must supply a deadline
and idle-read policy: a noncooperative stream or blocking filesystem call cannot be forcibly
interrupted. The consumer must reverify exact stable bytes under a separate cross-process install
lock and reviewed rollback policy.

`LinuxUpdateStateRoot` is an unconnected Services primitive for a caller-provided, already
securely resolved XDG-base descriptor. It does not find or create an XDG base. The caller must
independently establish both permission for first setup and a nonempty identity durably stored
outside this state before initialization. The marker is only an identity comparison; it is not
a trust anchor or anti-rollback proof. `OpenExisting` never initializes missing state and compares
the exact user-owned, private, single-link marker. Other existing state entries are not interpreted
or removed. First setup writes a private pending marker, syncs it and its directory and parent,
publishes with no replacement, checks the resulting directory and syncs the parent. A failure
before publication reports a possibly remaining pending name; a failure at or after attempted
rename reports uncertainty and never blindly deletes the final. Process kill or OOM may prevent
reporting; discovery, cleanup, externally held identity recovery and loss of the external anchor
remain unspecified. Only the base and child descriptors are checked: safe ancestors, mount/ACL
policy, protection from hostile same-UID actors and restoration of the entire tree remain outside
this API. No chmod of existing directories, app hookup, installation or launcher is performed.

The linked fixture tests wrong/missing/exact identities, mode, symlink, hardlink and FIFO rejection,
preservation of unexpected staging entries, descriptor lifetimes, injected errors on both sides of
rename and around parent fsync, real child-process kills at three phases, and two real competing
setup processes. These injections do not make fsync itself fail, simulate a power failure or cross
an actual mount. A truly different-UID owner fixture
was not created; owner rejection uses the shared native `fstat` check but is not demonstrated here
with a differently owned disposable directory. Synchronous syscalls can block; callers must run
these operations off the UI thread and apply a reviewed filesystem and timeout policy.

`LinuxXdgStateBase` is an unconnected, read-only descriptor resolver. The caller selects XDG or
HOME according to its own policy, securely opens an anchor and supplies individual relative
components. The resolver performs no environment lookup, fallback, mkdir or chmod. It duplicates
the anchor with close-on-exec, checks the anchor and each child for a root/euid owner, no group or
other write and no special mode bits, and requires the final base to be euid-owned exactly 0700.
Every child uses `openat2` BENEATH, NO_SYMLINKS, NO_MAGICLINKS and NO_XDEV; the last flag also
rejects legitimate bind mounts or separate filesystems below the anchor. A future caller must
choose an independently trusted anchor on the appropriate mount; safe earlier ancestors, mount
namespace, filesystem-specific ACL behavior and privileged/same-UID actors remain outside this
primitive. The FD pins an opened directory, not a guarantee that its name cannot later change.
This conservative fixture rejects backslashes, control characters, invalid UTF-8 components and
paths over 64 components even where the underlying Linux filesystem might accept them.

The linked tests cover invalid names, missing paths with no fallback, existing entries left intact,
unsafe anchor/ancestor/final modes, symlink substitution before open and parent replacement between
components, FD ownership and failed-traversal leak checks. On systems that permit unprivileged user
and mount namespaces, they also mount a throwaway tmpfs inside a private mount namespace and verify
that the actual kernel rejects crossing it with EXDEV. If namespaces, tmpfs mounting or `unshare`
are unavailable, that one check is explicitly skipped; no host mount is modified. A distinct-UID
owner fixture is not created here. These tests do not prove real power-loss durability, safe
network/FUSE behavior, or the trust of ancestors above the supplied anchor.

`LinuxSealedUpdatePackage` is an unconnected Services consumer for a ready pair. It verifies the
receipt against a fresh caller-provided trust snapshot before allocating the signed, explicitly
budgeted number of bytes in an anonymous `memfd`. After copying, it applies and checks kernel
WRITE, GROW, SHRINK and SEAL seals, closes its writable stream, and authenticates the receipt and
the exact sealed bytes again with current trust, clock and installed version. The returned stream
is read-only and rewound. Another descriptor cannot change or resize the sealed file, even when
the ready source later changes. The fixture actually reopens the memfd through `/proc/self/fd` and
tests that the kernel rejects writes and resizing; it tests budget, cancellation, source mutation
and key/time/version revalidation. The memfd is released on disposal and is not durable.

This is still no installer: caller must independently secure the root, provide synchronized trust,
clock, install lock and durable antirollback and revalidate immediately before publication. A seal
protects file contents, not process memory, trust callbacks or the whole machine. A caller must
select a bounded memory/swap budget and account for concurrent snapshots and extraction. A limit
alone cannot prevent memory pressure or OOM, and the signed package may require up to 1.5 GiB;
the current test archive is much larger than the synthetic fixture. No large-package memory/OOM,
actual extraction, app integration, power-loss or recovery test has been performed. Failure of
memfd creation or sealing fails closed; there is no filesystem or unsigned fallback.

`LinuxReleaseArchiveExtractor` consumes the actual sealed handoff through an independently opened,
inode-checked descriptor and writes only to a caller-provided, initially empty 0700 staging root.
Each path component is opened below an anchored descriptor without links or mount crossings; files
and directories are created exclusively. Executables receive mode 0700 and other files mode 0600;
file and directory fsync results are checked. An error may leave partial staging; this component
never publishes, executes or deletes it. Caller must hold an interprocess lock and retain a secure
identity for inspection/recovery; same-UID attacks, hostile filesystems, power loss and the actual
release switch remain outside this component. Budgeting includes a caller-specified expanded-size
and entry limit, but does not reserve disk space or memory.

The extractor shares its archive policy with the offline signer: plain GNU/ustar regular files
and directories only, valid checksums and octal sizes, zero padding and complete end markers;
PAX, GNU long-name records, base-256 sizes, links and special types fail before `TarReader` can
allocate from metadata. Paths must have explicitly earlier parents; the manifest, essential
nonempty files, launcher permissions, ELF architecture and assembly version are checked. The
launcher and assembly identity buffers each have a separate 32 MiB maximum. A bounded-buffer
single-member zlib decoder requires the gzip CRC and size trailer and refuses trailing bytes.
`libz.so.1` is required (Ubuntu/Debian `zlib1g`); other distributions and zlib builds have not
been verified. Signer and product extractor reject the non-redistributable test marker. A separate
internal Debug-only extraction entry point supports the marked local archive probe and does not
exist in Release; it neither publishes nor runs files. The test scripts inject syscall failures in
disposable children; they do not simulate actual power loss.
