using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace PitCrewSharp.Services.Desktop;

// mkdir may have succeeded even when opening or inspecting the result fails. The name is
// reported for inspection; the caller must not delete it without an independently anchored identity.
internal sealed class StageCreationUncertainException(string pending, Exception inner)
    : IOException("Staging creation may have left " + pending, inner)
{
    public string Pending { get; } = pending;
}

// Native storage primitive only: the caller must supply a previously securely opened root.
// Owner/mode checks do not establish safe ancestry, mount policy or authorization to install.
// This is not wired to the application and does not protect against same-UID attackers.
internal static class NativeStore
{
    private const int OReadOnly = 0, OReadWrite = 2, OCreate = 0x40, OExclusive = 0x80;
    private const int ONonBlock = 0x800, ODirectory = 0x10000, ONoFollow = 0x20000, OCloseOnExec = 0x80000;
    private const int AtRemovedir = 0x200, RenameNoReplaceFlag = 1;
    private const long SysOpenAt2 = 437; // Linux x86-64 only.
    private const ulong ResolveNoXdev = 0x01, ResolveNoMagicLinks = 0x02, ResolveNoSymlinks = 0x04, ResolveBeneath = 0x08;
    private const uint ModeMask = 0xf000, DirectoryMode = 0x4000, RegularMode = 0x8000;
    private static readonly Regex Name = new(@"\A(?:pending|ready)-[a-f0-9]{32}\z", RegexOptions.CultureInvariant);
    private static readonly string[] Files = ["package.bin", "receipt.bin"];

    [StructLayout(LayoutKind.Sequential)]
    private struct OpenHow { public ulong Flags, Mode, Resolve; }
    // Linux x86-64 struct stat, verified only for this architecture.
    [StructLayout(LayoutKind.Sequential)]
    private struct Stat
    {
        public ulong Device, Inode, HardLinks; public uint Mode, User, Group; public int Padding;
        public ulong RDevice; public long Size, BlockSize, Blocks, ATime, ATimeNs, MTime, MTimeNs, CTime, CTimeNs, Reserved1, Reserved2, Reserved3;
    }

    [DllImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static extern int Fcntl(SafeFileHandle fd, int command, int argument);
    [DllImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static extern long Syscall(long number, SafeFileHandle directory,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path, ref OpenHow how, nuint size);
    [DllImport("libc", EntryPoint = "mkdirat", SetLastError = true)]
    private static extern int MkdirAt(SafeFileHandle directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, uint mode);
    [DllImport("libc", EntryPoint = "renameat2", SetLastError = true)]
    private static extern int RenameAt2(SafeFileHandle oldDirectory, [MarshalAs(UnmanagedType.LPUTF8Str)] string oldName,
        SafeFileHandle newDirectory, [MarshalAs(UnmanagedType.LPUTF8Str)] string newName, uint flags);
    [DllImport("libc", EntryPoint = "unlinkat", SetLastError = true)]
    private static extern int UnlinkAt(SafeFileHandle directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int flags);
    [DllImport("libc", EntryPoint = "fstat", SetLastError = true)]
    private static extern int Fstat(SafeFileHandle file, out Stat stat);
    [DllImport("libc", EntryPoint = "fchmod", SetLastError = true)]
    private static extern int Fchmod(SafeFileHandle file, uint mode);
    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static extern int Fsync(SafeFileHandle file);
    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint EffectiveUser();
    [DllImport("libc", EntryPoint = "fdopendir", SetLastError = true)]
    private static extern IntPtr FdOpenDir(int file);
    [DllImport("libc", EntryPoint = "readdir", SetLastError = true)]
    private static extern IntPtr ReadDir(IntPtr directory);
    [DllImport("libc", EntryPoint = "closedir", SetLastError = true)]
    private static extern int CloseDir(IntPtr directory);
    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int Close(int file);

    private static IOException NativeError(string message) =>
        new(message, new Win32Exception(Marshal.GetLastPInvokeError()));
    private static void Supported()
    {
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("This handoff supports Linux x86-64 only.");
    }
    private static SafeFileHandle NewHandle(int fd, string message)
    {
        if (fd < 0) throw NativeError(message);
        return new SafeFileHandle((IntPtr)fd, ownsHandle: true);
    }
    private static SafeFileHandle OpenBelow(SafeFileHandle parent, string name, int flags, uint mode = 0)
    {
        var how = new OpenHow
        {
            Flags = (ulong)flags, Mode = mode,
            Resolve = ResolveBeneath | ResolveNoMagicLinks | ResolveNoSymlinks | ResolveNoXdev
        };
        var fd = Syscall(SysOpenAt2, parent, name, ref how, (nuint)Marshal.SizeOf<OpenHow>());
        return NewHandle(checked((int)fd), "openat2 refused the handoff path");
    }
    private static Stat CheckDirectory(SafeFileHandle handle)
    {
        if (Fstat(handle, out var stat) != 0) throw NativeError("Cannot inspect handoff directory");
        if ((stat.Mode & ModeMask) != DirectoryMode || stat.User != EffectiveUser() || (stat.Mode & 0xfff) != 0x1c0)
            throw new IOException("Handoff directory must be owned by this user and mode 0700.");
        return stat;
    }
    private static Stat CheckFile(SafeFileHandle handle)
    {
        if (Fstat(handle, out var stat) != 0) throw NativeError("Cannot inspect handoff file");
        if ((stat.Mode & ModeMask) != RegularMode || stat.User != EffectiveUser() || (stat.Mode & 0xfff) != 0x180 || stat.HardLinks != 1)
            throw new IOException("Handoff file must be a user-owned, single-link regular file with mode 0600.");
        return stat;
    }
    private static void CheckPairName(string name, string prefix)
    {
        if (name == null || !Name.IsMatch(name) || !name.StartsWith(prefix + "-", StringComparison.Ordinal))
            throw new ArgumentException("Invalid handoff-generated name.", nameof(name));
    }
    private static void CheckFileName(string name)
    {
        if (!Files.Contains(name, StringComparer.Ordinal)) throw new ArgumentException("Unexpected handoff file name.", nameof(name));
    }
    private static bool Same(Stat left, Stat right) => left.Device == right.Device && left.Inode == right.Inode;
    internal static bool SameRegularFile(SafeFileHandle first, SafeFileHandle second)
    {
        if (Fstat(first, out var a) != 0 || Fstat(second, out var b) != 0)
            throw NativeError("Cannot compare update snapshot descriptors");
        return (a.Mode & ModeMask) == RegularMode && (b.Mode & ModeMask) == RegularMode && Same(a, b);
    }
    private static void SyncFile(SafeFileHandle handle)
    {
        if (Fsync(handle) != 0) throw NativeError("Cannot sync handoff data");
    }

    // These helpers only inspect the already-open descriptor and its children. They cannot
    // establish the trust of earlier ancestors, filesystem ACL semantics or mount namespace.
    internal static SafeFileHandle DuplicateXdgAnchor(SafeFileHandle trustedAnchor)
    {
        Supported(); ArgumentNullException.ThrowIfNull(trustedAnchor);
        if (trustedAnchor.IsInvalid || trustedAnchor.IsClosed) throw new ArgumentException("A live anchor descriptor is required", nameof(trustedAnchor));
        var copy = NewHandle(Fcntl(trustedAnchor, 1030, 0), "Cannot duplicate XDG anchor");
        try { CheckReadableAnchor(copy); CheckXdgAncestor(copy); return copy; }
        catch { copy.Dispose(); throw; }
    }
    private static void CheckReadableAnchor(SafeFileHandle handle)
    {
        var flags = Fcntl(handle, 3, 0); // F_GETFL
        if (flags < 0) throw NativeError("Cannot inspect directory flags");
        if ((flags & 0x200003) != 0) throw new IOException("A readable directory descriptor is required");
    }
    private static void CheckXdgAncestor(SafeFileHandle handle)
    {
        if (Fstat(handle, out var stat) != 0) throw NativeError("Cannot inspect XDG ancestor");
        // Ordinary POSIX ACL effective group permissions are represented by the mode mask.
        // Filesystem-specific ACL behavior and privileged actors are outside this check.
        if ((stat.Mode & ModeMask) != DirectoryMode || (stat.User != 0 && stat.User != EffectiveUser()) ||
            (stat.Mode & 0x12) != 0 || (stat.Mode & 0xe00) != 0)
            throw new IOException("XDG ancestor requires a trusted owner, no group/other write and no special mode bits");
    }
    internal static SafeFileHandle OpenXdgComponent(SafeFileHandle parent, string component)
    {
        Supported(); ArgumentNullException.ThrowIfNull(parent);
        if (string.IsNullOrEmpty(component) || component is "." or ".." || component.IndexOfAny(['/', '\\', '\0']) >= 0)
            throw new ArgumentException("A single XDG component is required", nameof(component));
        CheckXdgAncestor(parent);
        var child = OpenBelow(parent, component, OReadOnly | ODirectory | ONoFollow | OCloseOnExec);
        try { CheckXdgAncestor(child); return child; }
        catch { child.Dispose(); throw; }
    }
    internal static void CheckXdgPrivateBase(SafeFileHandle handle) { Supported(); CheckDirectory(handle); }

    internal sealed class Root : IDisposable
    {
        private readonly SafeFileHandle handle;
        private Root(SafeFileHandle handle) => this.handle = handle;
        /// <summary>
        /// Duplicates a caller-owned, already securely resolved directory descriptor. This checks
        /// only the directory itself, not how it was reached or its filesystem/mount trust. The
        /// caller must independently establish that policy, and hold its own cross-process locks.
        /// </summary>
        internal static Root OpenTrustedRoot(SafeFileHandle trustedDirectory)
        {
            Supported();
            ArgumentNullException.ThrowIfNull(trustedDirectory);
            if (trustedDirectory.IsInvalid || trustedDirectory.IsClosed)
                throw new ArgumentException("A live directory descriptor is required.", nameof(trustedDirectory));
            // F_DUPFD_CLOEXEC creates a separate owned descriptor and sets close-on-exec atomically.
            var duplicate = NewHandle(Fcntl(trustedDirectory, 1030, 0), "Cannot duplicate handoff root");
            try
            {
                // O_PATH descriptors can be fstat'ed but cannot be fsync'ed or enumerate a directory.
                var flags = Fcntl(duplicate, 3, 0); // F_GETFL
                if (flags < 0) throw NativeError("Cannot inspect handoff root flags");
                if ((flags & 0x200003) != 0) throw new IOException("Handoff root requires a readable directory descriptor.");
                CheckDirectory(duplicate);
                return new Root(duplicate);
            }
            catch { duplicate.Dispose(); throw; }
        }

        // The duplicate has independent ownership; an in-flight handoff can outlive the caller.
        internal Root Duplicate() => OpenTrustedRoot(handle);
        public void Dispose() => handle.Dispose();
        public void Sync() { CheckDirectory(handle); SyncFile(handle); }
        internal static void SyncFileChecked(FileStream file)
        {
            LinuxDurability.FlushFile(file);
        }

        public Directory CreateStage(string pending, Action<string>? afterMkdirForTest = null)
        {
            CheckPairName(pending, "pending"); CheckDirectory(handle);
            try
            {
                if (MkdirAt(handle, pending, 0x1c0) != 0) throw NativeError("Cannot confirm staging directory creation");
                afterMkdirForTest?.Invoke(pending); return OpenDirectory(pending, "pending");
            }
            catch (Exception error) { throw new StageCreationUncertainException(pending, error); }
        }
        public Directory OpenStage(string pending) => OpenDirectory(pending, "pending");
        public Directory OpenReady(string ready) => OpenDirectory(ready, "ready");
        internal Directory OpenState() => Directory.OpenStateChecked(handle);
        // Caller must have allocated this root solely for one extraction and hold its lifecycle lock.
        internal Directory OpenExtractionRoot() => Directory.DuplicatePrivate(handle);

        // Storage only; the caller handles identity, locking, fsync and uncertain outcomes.
        internal void RenameStateNoReplace(string pending, Directory expectedStage)
        {
            ArgumentNullException.ThrowIfNull(expectedStage);
            CheckPairName(pending, "pending"); CheckDirectory(handle);
            using var named = OpenStage(pending);
            if (!Same(CheckDirectory(named.Handle), CheckDirectory(expectedStage.Handle)))
                throw new IOException("State staging identity changed before rename.");
            if (RenameAt2(handle, pending, handle, "update-state-v1", RenameNoReplaceFlag) != 0)
                throw NativeError("Cannot publish state directory without replacement");
        }
        internal void CheckStateMatches(Directory expectedStage)
        {
            using var named = OpenState();
            if (!Same(CheckDirectory(named.Handle), CheckDirectory(expectedStage.Handle)))
                throw new IOException("Published state directory differs from staging.");
        }

        private Directory OpenDirectory(string name, string prefix) => Directory.OpenChecked(handle, name, prefix);

        // This only performs storage publication. It does not validate the pair's content,
        // authenticate it, acquire trust/profile/install guards, or fsync either directory.
        public void RenameNoReplace(string pending, string ready, Directory expectedStage)
        {
            ArgumentNullException.ThrowIfNull(expectedStage);
            CheckPairName(pending, "pending"); CheckPairName(ready, "ready"); CheckDirectory(handle);
            using var named = OpenStage(pending);
            if (!Same(CheckDirectory(named.Handle), CheckDirectory(expectedStage.Handle)))
                throw new IOException("Staging identity changed before rename.");
            // Never fall back to copy/delete or overwrite. Callers must treat any ambiguous
            // interruption around this syscall as possibly visible and never delete `ready`.
            if (RenameAt2(handle, pending, handle, ready, RenameNoReplaceFlag) != 0)
                throw NativeError("Cannot publish handoff directory without replacement");
        }

        public void CheckReadyMatches(string ready, Directory expectedStage)
        {
            ArgumentNullException.ThrowIfNull(expectedStage);
            using var named = OpenReady(ready);
            if (!Same(CheckDirectory(named.Handle), CheckDirectory(expectedStage.Handle)))
                throw new IOException("Published directory identity differs from the staged directory.");
        }

        public void Discard(string pending)
        {
            CheckPairName(pending, "pending"); CheckDirectory(handle);
            using var staged = OpenStage(pending);
            var entries = staged.ListNames();
            if (entries.Any(name => !Files.Contains(name, StringComparer.Ordinal)))
                throw new IOException("Unexpected staging entry; it is not removed.");
            foreach (var name in entries) using (staged.OpenFile(name)) { }
            using (var named = OpenStage(pending))
                if (!Same(CheckDirectory(named.Handle), CheckDirectory(staged.Handle)))
                    throw new IOException("Staging identity changed; it is not removed.");
            // Only the entries already enumerated and validated are selected. A later extra
            // entry makes rmdir fail rather than being removed without review.
            foreach (var name in entries)
                if (UnlinkAt(staged.Handle, name, 0) != 0) throw NativeError("Cannot discard handoff file");
            staged.Sync();
            if (UnlinkAt(handle, pending, AtRemovedir) != 0) throw NativeError("Cannot remove staging directory");
            Sync();
        }
    }

    internal sealed class Directory : IDisposable
    {
        private readonly SafeFileHandle handle;
        private Directory(SafeFileHandle handle) => this.handle = handle;
        internal static Directory DuplicatePrivate(SafeFileHandle trusted)
        {
            CheckDirectory(trusted);
            var child = NewHandle(Fcntl(trusted, 1030, 0), "Cannot duplicate extraction directory");
            try { CheckDirectory(child); return new Directory(child); }
            catch { child.Dispose(); throw; }
        }
        internal static Directory OpenChecked(SafeFileHandle parent, string name, string prefix)
        {
            Supported();
            CheckPairName(name, prefix); CheckDirectory(parent);
            var child = OpenBelow(parent, name, OReadOnly | ODirectory | ONoFollow | OCloseOnExec);
            try { CheckDirectory(child); return new Directory(child); }
            catch { child.Dispose(); throw; }
        }
        internal static Directory OpenStateChecked(SafeFileHandle parent)
        {
            Supported(); CheckDirectory(parent);
            var child = OpenBelow(parent, "update-state-v1", OReadOnly | ODirectory | ONoFollow | OCloseOnExec);
            try { CheckDirectory(child); return new Directory(child); }
            catch { child.Dispose(); throw; }
        }
        internal SafeFileHandle Handle => handle;
        public void Dispose() => handle.Dispose();
        public void Sync() { CheckDirectory(handle); SyncFile(handle); }
        public FileStream CreateFile(string name) => OpenFileCore(name, create: true, write: true);
        public FileStream OpenFile(string name, bool write = false) => OpenFileCore(name, create: false, write: write);
        private static void CheckExtractionName(string name)
        {
            if (string.IsNullOrEmpty(name) || name is "." or ".." || name.IndexOfAny(['/', '\\', '\0']) >= 0 ||
                name.Any(char.IsControl) || System.Text.Encoding.UTF8.GetByteCount(name) > 255)
                throw new ArgumentException("Invalid extraction component", nameof(name));
        }
        internal Directory OpenExtractionChild(string name)
        {
            CheckExtractionName(name); CheckDirectory(handle);
            var child = OpenBelow(handle, name, OReadOnly | ODirectory | ONoFollow | OCloseOnExec);
            try { CheckDirectory(child); return new Directory(child); }
            catch { child.Dispose(); throw; }
        }
        internal Directory CreateExtractionChild(string name)
        {
            CheckExtractionName(name); CheckDirectory(handle);
            if (MkdirAt(handle, name, 0x1c0) != 0) throw NativeError("Cannot exclusively create extraction directory");
            // A failure here can leave this new entry behind; the staging caller handles recovery.
            return OpenExtractionChild(name);
        }
        internal FileStream CreateExtractionFile(string name)
        {
            CheckExtractionName(name); CheckDirectory(handle);
            var file = OpenBelow(handle, name, OReadWrite | ONoFollow | OCloseOnExec | ONonBlock | OCreate | OExclusive, 0x180);
            try { CheckFile(file); return new FileStream(file, FileAccess.ReadWrite); }
            catch { file.Dispose(); throw; }
        }
        internal static void MakeExtractionFileExecutable(FileStream file)
        {
            CheckFile(file.SafeFileHandle);
            if (Fchmod(file.SafeFileHandle, 0x1c0) != 0) throw NativeError("Cannot set extraction executable mode");
            if (Fstat(file.SafeFileHandle, out var stat) != 0) throw NativeError("Cannot inspect extraction executable");
            if ((stat.Mode & ModeMask) != RegularMode || stat.User != EffectiveUser() ||
                (stat.Mode & 0xfff) != 0x1c0 || stat.HardLinks != 1)
                throw new IOException("Extraction executable must remain private and single-link");
        }
        internal FileStream CreateStateIdentity() => OpenFileCore("identity", create: true, write: true, stateIdentity: true);
        internal FileStream OpenStateIdentity() => OpenFileCore("identity", create: false, write: false, stateIdentity: true);

        private FileStream OpenFileCore(string name, bool create, bool write, bool stateIdentity = false)
        {
            if (!stateIdentity) CheckFileName(name);
            else if (name != "identity") throw new ArgumentException("Invalid state identity name.", nameof(name));
            CheckDirectory(handle);
            var flags = (write ? OReadWrite : OReadOnly) | ONoFollow | OCloseOnExec | ONonBlock;
            if (create) flags |= OCreate | OExclusive;
            var file = OpenBelow(handle, name, flags, create ? 0x180U : 0);
            try
            {
                CheckFile(file);
                return new FileStream(file, write ? FileAccess.ReadWrite : FileAccess.Read);
            }
            catch { file.Dispose(); throw; }
        }

        public void CheckOnlyPair()
        {
            CheckDirectory(handle);
            if (!ListNames().SetEquals(Files)) throw new IOException("Handoff pair is incomplete or contains an unexpected entry.");
            foreach (var name in Files)
                using (var file = OpenFile(name))
                    if (file.Length <= 0) throw new IOException("Handoff file is empty.");
        }

        internal HashSet<string> ListNames()
        {
            CheckDirectory(handle);
            // Open a separate file description so repeated enumeration starts at offset zero.
            using var duplicate = OpenBelow(handle, ".", OReadOnly | ODirectory | ONoFollow | OCloseOnExec);
            // fdopendir consumes the descriptor, so detach it from SafeFileHandle only after success.
            var fd = checked((int)duplicate.DangerousGetHandle());
            var directory = FdOpenDir(fd);
            if (directory == IntPtr.Zero) throw NativeError("Cannot enumerate handoff directory");
            duplicate.SetHandleAsInvalid();
            try
            {
                var result = new HashSet<string>(StringComparer.Ordinal);
                while (true)
                {
                    Marshal.SetLastPInvokeError(0);
                    var entry = ReadDir(directory);
                    if (entry == IntPtr.Zero)
                    {
                        if (Marshal.GetLastPInvokeError() != 0) throw NativeError("Cannot read handoff directory");
                        break;
                    }
                    // x86-64 Linux struct dirent has d_name at offset 19.
                    var name = Marshal.PtrToStringUTF8(IntPtr.Add(entry, 19)) ?? throw new IOException("Invalid directory entry");
                    if (name is not ("." or "..") && !result.Add(name)) throw new IOException("Duplicate directory entry");
                }
                return result;
            }
            finally { CloseDir(directory); }
        }
    }
}
