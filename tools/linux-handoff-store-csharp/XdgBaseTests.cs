using System.Diagnostics;
using PitCrewSharp.Services.Desktop;

// Every path under test belongs to a disposable, private fixture root.
internal static class XdgBaseTests
{
    private sealed class Fixture : IDisposable
    {
        internal readonly DirectoryInfo Root = System.IO.Directory.CreateTempSubdirectory("pitcrew-handoff-csharp-");
        internal string PathOf(params string[] parts) => Path.Combine([Root.FullName, .. parts]);
        public void Dispose() => Root.Delete(recursive: true);
    }

    internal static async Task<int> Run()
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        int passed = 0;
        void Check(bool ok, string name)
        { if (!ok) throw new InvalidOperationException("FAIL " + name); Console.WriteLine("PASS " + name); passed++; }
        void Refuse<T>(Action action, string name) where T : Exception
        {
            try { action(); } catch (T) { Check(true, name); return; }
            throw new InvalidOperationException("Expected " + typeof(T).Name + ": " + name);
        }
        var m700 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        var m755 = m700 | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

        using (var f = new Fixture())
        {
            System.IO.Directory.CreateDirectory(f.PathOf("parent", "base"));
            File.SetUnixFileMode(f.PathOf("parent"), m755); File.SetUnixFileMode(f.PathOf("parent", "base"), m700);
            var sentinel = f.PathOf("parent", "base", "sentinel"); File.WriteAllText(sentinel, "untouched");
            var anchor = FixtureRoot.OpenHandle(f.Root.FullName);
            using var resolved = LinuxXdgStateBase.OpenExisting(anchor, ["parent", "base"]);
            anchor.Dispose();
            var id = Guid.NewGuid(); using var state = LinuxUpdateStateRoot.InitializeExclusive(resolved, id);
            Check(File.ReadAllText(sentinel) == "untouched" && File.ReadAllText(f.PathOf("parent", "base", "update-state-v1", "identity")) == id.ToString("N"),
                "resolved private base remains usable after caller closes anchor");
        }
        using (var f = new Fixture())
        using (var fd = FixtureRoot.OpenHandle(f.Root.FullName))
        {
            using (var same = LinuxXdgStateBase.OpenExisting(fd, [])) { }
            Check(true, "empty component list accepts a private anchor as base");
            foreach (var name in new[] { "", ".", "..", "a/b", "a\\b", "a\nb", "a\0b", new string('a', 256), "\ud800" })
                Refuse<ArgumentException>(() => { using var _ = LinuxXdgStateBase.OpenExisting(fd, [name]); }, "invalid XDG component is rejected");
            Refuse<ArgumentException>(() => { using var _ = LinuxXdgStateBase.OpenExisting(fd, Enumerable.Repeat("x", 65).ToArray()); }, "excessive component count is rejected");
            Check(!System.IO.Directory.EnumerateFileSystemEntries(f.Root.FullName).Any(), "rejected components create no entries");
            Refuse<IOException>(() => { using var _ = LinuxXdgStateBase.OpenExisting(fd, ["missing"]); }, "missing XDG base is refused without fallback");
            Check(!System.IO.Directory.EnumerateFileSystemEntries(f.Root.FullName).Any(), "missing XDG base remains untouched");
            var plain = f.PathOf("plain"); File.WriteAllText(plain, "untouched");
            using (var file = File.OpenHandle(plain))
                Refuse<IOException>(() => { using var _ = LinuxXdgStateBase.OpenExisting(file, []); }, "regular file cannot serve as anchor");
            var closed = FixtureRoot.OpenHandle(f.Root.FullName); closed.Dispose();
            Refuse<ArgumentException>(() => { using var _ = LinuxXdgStateBase.OpenExisting(closed, []); }, "closed anchor is refused");
            Check(File.ReadAllText(plain) == "untouched", "invalid anchor checks do not modify entries");
        }
        using (var f = new Fixture())
        using (var fd = FixtureRoot.OpenHandle(f.Root.FullName))
        {
            System.IO.Directory.CreateDirectory(f.PathOf("parent", "base"));
            File.SetUnixFileMode(f.PathOf("parent", "base"), m700);
            File.SetUnixFileMode(f.PathOf("parent"), m755 | UnixFileMode.GroupWrite);
            Refuse<IOException>(() => { using var _ = LinuxXdgStateBase.OpenExisting(fd, ["parent", "base"]); }, "group-writable ancestor is refused");
            Check(File.GetUnixFileMode(f.PathOf("parent")).HasFlag(UnixFileMode.GroupWrite), "refused ancestor is not chmodded");
            File.SetUnixFileMode(f.PathOf("parent"), m755 | UnixFileMode.OtherWrite);
            Refuse<IOException>(() => { using var _ = LinuxXdgStateBase.OpenExisting(fd, ["parent", "base"]); }, "other-writable ancestor is refused");
            File.SetUnixFileMode(f.PathOf("parent"), m755 | UnixFileMode.SetGroup);
            Refuse<IOException>(() => { using var _ = LinuxXdgStateBase.OpenExisting(fd, ["parent", "base"]); }, "ancestor with special mode bits is refused");
            File.SetUnixFileMode(f.PathOf("parent"), m755);
            File.SetUnixFileMode(f.PathOf("parent", "base"), m755);
            Refuse<IOException>(() => { using var _ = LinuxXdgStateBase.OpenExisting(fd, ["parent", "base"]); }, "final base must be private 0700");
            Check(File.GetUnixFileMode(f.PathOf("parent", "base")) == m755, "unsafe final mode remains unchanged");
            File.SetUnixFileMode(f.Root.FullName, m700 | UnixFileMode.GroupWrite);
            try { Refuse<IOException>(() => { using var _ = LinuxXdgStateBase.OpenExisting(fd, []); }, "unsafe anchor itself is refused"); }
            finally { File.SetUnixFileMode(f.Root.FullName, m700); }
        }
        using (var f = new Fixture())
        using (var fd = FixtureRoot.OpenHandle(f.Root.FullName))
        {
            System.IO.Directory.CreateDirectory(f.PathOf("outside")); File.WriteAllText(f.PathOf("outside", "sentinel"), "untouched");
            System.IO.Directory.CreateDirectory(f.PathOf("parent", "base"));
            File.SetUnixFileMode(f.PathOf("parent"), m700); File.SetUnixFileMode(f.PathOf("parent", "base"), m700);
            File.CreateSymbolicLink(f.PathOf("link"), f.PathOf("outside"));
            Refuse<IOException>(() => { using var _ = LinuxXdgStateBase.OpenExisting(fd, ["link"]); }, "symlink component is refused");
            Refuse<IOException>(() => { using var _ = LinuxXdgStateBase.OpenExisting(fd, ["link", "base"]); }, "intermediate symlink component is refused");
            Refuse<IOException>(() =>
            {
                using var _ = LinuxXdgStateBase.OpenExisting(fd, ["parent", "base"], (index, _) =>
                {
                    if (index == 0) { System.IO.Directory.Move(f.PathOf("parent"), f.PathOf("moved")); File.CreateSymbolicLink(f.PathOf("parent"), f.PathOf("outside")); }
                });
            }, "symlink swapped immediately before component open is refused");
            Check(File.ReadAllText(f.PathOf("outside", "sentinel")) == "untouched" && !System.IO.Directory.Exists(f.PathOf("outside", "base")),
                "symlink swap does not touch the outside sentinel");
        }
        using (var f = new Fixture())
        using (var fd = FixtureRoot.OpenHandle(f.Root.FullName))
        {
            System.IO.Directory.CreateDirectory(f.PathOf("parent", "base")); System.IO.Directory.CreateDirectory(f.PathOf("outside"));
            File.SetUnixFileMode(f.PathOf("parent"), m700); File.SetUnixFileMode(f.PathOf("parent", "base"), m700);
            using var resolved = LinuxXdgStateBase.OpenExisting(fd, ["parent", "base"], (index, _) =>
            {
                if (index == 1) { System.IO.Directory.Move(f.PathOf("parent"), f.PathOf("moved")); File.CreateSymbolicLink(f.PathOf("parent"), f.PathOf("outside")); }
            });
            var id = Guid.NewGuid(); using var state = LinuxUpdateStateRoot.InitializeExclusive(resolved, id);
            Check(File.ReadAllText(f.PathOf("moved", "base", "update-state-v1", "identity")) == id.ToString("N") &&
                !System.IO.Directory.EnumerateFileSystemEntries(f.PathOf("outside")).Any(),
                "opened parent FD stays anchored if its pathname is replaced between components");
        }
        using (var f = new Fixture())
        using (var fd = FixtureRoot.OpenHandle(f.Root.FullName))
        {
            System.IO.Directory.CreateDirectory(f.PathOf("parent")); File.SetUnixFileMode(f.PathOf("parent"), m700);
            int CountFixtureFds() => System.IO.Directory.EnumerateFileSystemEntries("/proc/self/fd")
                .Count(path => (new FileInfo(path).LinkTarget ?? "").StartsWith(f.Root.FullName, StringComparison.Ordinal));
            var before = CountFixtureFds();
            for (int i = 0; i < 100; i++)
                try { using var _ = LinuxXdgStateBase.OpenExisting(fd, ["parent", "missing"]); }
                catch (IOException) { }
            Check(CountFixtureFds() == before, "failed traversal releases anchor duplicates and intermediate descriptors");
        }
        using (var f = new Fixture())
        {
            System.IO.Directory.CreateDirectory(f.PathOf("mounted"));
            var info = new ProcessStartInfo("unshare") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in new[] { "--user", "--map-root-user", "--mount", "--propagation", "private", "/bin/sh", "-c",
                "mount -t tmpfs -o mode=0700,size=1m tmpfs \"$1/mounted\" || exit 30; echo MOUNT_READY; trap 'umount \"$1/mounted\"' EXIT; dotnet \"$2\" --xdg-mount-worker \"$1\"", "fixture", f.Root.FullName, typeof(Program).Assembly.Location })
                info.ArgumentList.Add(arg);
            Process? child = null;
            try
            {
                try { child = Process.Start(info); }
                catch (System.ComponentModel.Win32Exception error) when (error.NativeErrorCode == 2)
                { Console.WriteLine("SKIP actual mount test: unshare is unavailable"); }
                if (child != null)
                {
                    var outputTask = child.StandardOutput.ReadToEndAsync(); var errorTask = child.StandardError.ReadToEndAsync();
                    await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
                    var output = await outputTask; var error = await errorTask;
                    if (child.ExitCode != 0 && !output.Contains("MOUNT_READY", StringComparison.Ordinal) &&
                        (error.Contains("Operation not permitted", StringComparison.OrdinalIgnoreCase) ||
                        error.Contains("Permission denied", StringComparison.OrdinalIgnoreCase)))
                        Console.WriteLine("SKIP actual mount test: private namespaces or tmpfs are not permitted");
                    else
                    {
                        if (child.ExitCode != 0 || !output.Contains("EXDEV", StringComparison.Ordinal))
                            throw new IOException("Isolated tmpfs mount test failed: " + error);
                        Check(true, "actual private-namespace tmpfs mount crossing is refused with EXDEV");
                    }
                }
            }
            finally
            {
                if (child != null) { if (!child.HasExited) { child.Kill(true); await child.WaitForExitAsync(); } child.Dispose(); }
            }
        }
        return passed;
    }
}
