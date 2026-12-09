using System.Runtime.InteropServices;
using System.Diagnostics;
using Microsoft.Win32.SafeHandles;
using PitCrewSharp.Services.Desktop;

// Narrow native-storage checks for a fresh, private fixture root only. This is not a production test harness.
internal static class NativeTests
{
    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int OpenPath([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
    [DllImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static extern int Fcntl(int fd, int command);
    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int Link([MarshalAs(UnmanagedType.LPUTF8Str)] string source,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string destination);
    [DllImport("libc", EntryPoint = "mkfifo", SetLastError = true)]
    private static extern int MkFifo([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);

    internal static int Run(string rootPath, NativeStore.Root root)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        ArgumentNullException.ThrowIfNull(root);
        var full = Path.GetFullPath(rootPath);
        if (Path.GetDirectoryName(full) != "/tmp" || !Path.GetFileName(full).StartsWith("pitcrew-handoff-csharp-", StringComparison.Ordinal))
            throw new ArgumentException("Only a fresh private /tmp fixture root is supported.");
        int checks = 0;
        void Check(bool ok, string name)
        {
            if (!ok) throw new InvalidOperationException("FAIL " + name);
            Console.WriteLine("PASS " + name); checks++;
        }
        void Refuse(Action action, string name)
        {
            bool rejected = false;
            try { action(); }
            catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException) { rejected = true; }
            Check(rejected, name);
        }
        static string Pending() => "pending-" + Guid.NewGuid().ToString("N");
        static string Ready() => "ready-" + Guid.NewGuid().ToString("N");
        static void Fill(NativeStore.Directory stage)
        {
            foreach (var name in new[] { "package.bin", "receipt.bin" })
            {
                using var file = stage.CreateFile(name);
                file.WriteByte(42); file.Flush(flushToDisk: true);
            }
        }

        // Ownership is independent in both directions. Closing either input or duplicate
        // must not close the other descriptor, and a used-after-dispose input fails closed.
        using (var original = FixtureRoot.OpenHandle(full))
        {
            using (var owned = NativeStore.Root.OpenTrustedRoot(original)) owned.Sync();
            using var secondRoot = NativeStore.Root.OpenTrustedRoot(original);
            secondRoot.Sync();
            Check(true, "disposing a duplicated root leaves the caller descriptor usable");
        }
        var disposed = FixtureRoot.OpenHandle(full); disposed.Dispose();
        Refuse(() => { using var ignored = NativeStore.Root.OpenTrustedRoot(disposed); }, "closed caller descriptor is refused");
        using (var original = FixtureRoot.OpenHandle(full))
        {
            using var owned = NativeStore.Root.OpenTrustedRoot(original);
            original.Dispose();
            owned.Sync();
            Check(true, "closing the caller descriptor leaves the owned root usable");
        }
        var ordinary = Path.Combine(full, "plain-root-test");
        File.WriteAllText(ordinary, "fixture");
        using (var file = File.OpenHandle(ordinary))
            Refuse(() => { using var ignored = NativeStore.Root.OpenTrustedRoot(file); }, "regular-file descriptor is refused");
        File.Delete(ordinary);
        var pathFd = OpenPath(full, 0x200000 | 0x10000 | 0x80000); // O_PATH | O_DIRECTORY | O_CLOEXEC
        if (pathFd < 0) throw new IOException("Cannot open test O_PATH descriptor");
        using (var pathOnly = new SafeFileHandle((IntPtr)pathFd, ownsHandle: true))
            Refuse(() => { using var ignored = NativeStore.Root.OpenTrustedRoot(pathOnly); }, "O_PATH-only descriptor is refused");
        File.SetUnixFileMode(full, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead);
        try
        {
            using var original = FixtureRoot.OpenHandle(full);
            Refuse(() => { using var ignored = NativeStore.Root.OpenTrustedRoot(original); }, "non-private root mode is refused without changing it");
            Check(File.GetUnixFileMode(full).HasFlag(UnixFileMode.GroupRead), "refused root mode remains unchanged");
        }
        finally { File.SetUnixFileMode(full, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }

        var rootFds = System.IO.Directory.EnumerateFileSystemEntries("/proc/self/fd")
            .Where(path => new FileInfo(path).LinkTarget == full)
            .Select(path => int.Parse(Path.GetFileName(path))).ToArray();
        Check(rootFds.Length > 0 && rootFds.All(fd => { int flags = Fcntl(fd, 1); return flags >= 0 && (flags & 1) != 0; }),
            "root descriptors have FD_CLOEXEC set");
        using (var start = new Process())
        {
            start.StartInfo = new ProcessStartInfo("/bin/bash") { RedirectStandardOutput = true, UseShellExecute = false };
            start.StartInfo.ArgumentList.Add("-c");
            start.StartInfo.ArgumentList.Add("for fd in /proc/self/fd/*; do readlink -- \"$fd\" || :; done");
            start.Start();
            var links = start.StandardOutput.ReadToEnd();
            if (!start.WaitForExit(10000) || start.ExitCode != 0) throw new IOException("Descriptor inheritance check failed");
            Check(!links.Split('\n').Contains(full, StringComparer.Ordinal), "owned root descriptor is not inherited across exec");
        }

        var pending = Pending(); var readyName = Ready();
        using var staged = root.CreateStage(pending);
        Fill(staged); staged.CheckOnlyPair(); staged.CheckOnlyPair(); staged.Sync(); root.Sync();
        Refuse(() => { using var file = staged.CreateFile("package.bin"); }, "exclusive create cannot overwrite");
        Refuse(() => { using var file = staged.OpenFile("../../other"); }, "unsafe file name rejected");

        var readyPath = Path.Combine(full, readyName);
        System.IO.Directory.CreateDirectory(readyPath);
        Refuse(() => root.RenameNoReplace(pending, readyName, staged), "rename cannot overwrite an existing directory");
        Check(System.IO.Directory.Exists(Path.Combine(full, pending)), "failed rename preserves staging");
        System.IO.Directory.Delete(readyPath); // This test created an empty directory at a fresh GUID name.
        root.RenameNoReplace(pending, readyName, staged); root.CheckReadyMatches(readyName, staged); root.Sync();
        using (var opened = root.OpenReady(readyName)) opened.CheckOnlyPair();
        Check(true, "valid pair is atomically published");

        var second = Pending();
        using (var other = root.CreateStage(second))
        {
            Fill(other);
            Refuse(() => root.CheckReadyMatches(readyName, other), "different staged inode is detected");
            var extra = Path.Combine(full, second, "extra");
            using (var created = new FileStream(extra, FileMode.CreateNew, FileAccess.Write, FileShare.None)) created.WriteByte(7);
            Refuse(() => root.Discard(second), "unexpected staging entry prevents cleanup");
            Check(File.Exists(extra), "unexpected entry remains untouched");
            File.Delete(extra); // Only the test-created GUID-scoped entry is removed.
            root.Discard(second);
        }
        Check(!System.IO.Directory.Exists(Path.Combine(full, second)), "known staging pair is removed");

        var linkStage = Pending();
        using (var stage = root.CreateStage(linkStage))
        {
            var link = Path.Combine(full, linkStage, "package.bin");
            File.CreateSymbolicLink(link, "/dev/null");
            Refuse(() => { using var file = stage.OpenFile("package.bin"); }, "symbolic link is refused");
            File.Delete(link); root.Discard(linkStage);
        }

        var hardStage = Pending();
        using (var stage = root.CreateStage(hardStage))
        {
            var filePath = Path.Combine(full, hardStage, "package.bin");
            using (var file = stage.CreateFile("package.bin")) { file.WriteByte(1); file.Flush(flushToDisk: true); }
            var linkPath = Path.Combine(full, hardStage, "second-link");
            if (Link(filePath, linkPath) != 0) throw new IOException("Cannot create fixture hard link.");
            Refuse(() => { using var file = stage.OpenFile("package.bin"); }, "hard-linked file is refused");
            File.Delete(linkPath); root.Discard(hardStage);
        }

        var fifoStage = Pending();
        using (var stage = root.CreateStage(fifoStage))
        {
            var fifo = Path.Combine(full, fifoStage, "package.bin");
            if (MkFifo(fifo, 0x180) != 0) throw new IOException("Cannot create fixture FIFO.");
            Refuse(() => { using var file = stage.OpenFile("package.bin"); }, "FIFO is refused without blocking");
            File.Delete(fifo); root.Discard(fifoStage);
        }

        // The ready directory is intentionally retained; NativeStore never blindly deletes published output.
        return checks;
    }
}
