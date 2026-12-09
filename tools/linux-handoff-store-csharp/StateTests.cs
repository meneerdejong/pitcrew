using System.Diagnostics;
using System.Runtime.InteropServices;
using PitCrewSharp.Services.Desktop;

// All cases create and remove only their own private synthetic /tmp root.
internal static class StateTests
{
    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int Link([MarshalAs(UnmanagedType.LPUTF8Str)] string source,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string destination);
    [DllImport("libc", EntryPoint = "mkfifo", SetLastError = true)]
    private static extern int MkFifo([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);

    private sealed class Fixture : IDisposable
    {
        internal readonly DirectoryInfo Root = System.IO.Directory.CreateTempSubdirectory("pitcrew-handoff-csharp-");
        internal string State => Path.Combine(Root.FullName, "update-state-v1");
        internal string Identity => Path.Combine(State, "identity");
        public void Dispose() => Root.Delete(recursive: true);
    }

    internal static async Task<int> Run()
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        int passed = 0;
        void Check(bool ok, string name)
        { if (!ok) throw new InvalidOperationException("FAIL " + name); Console.WriteLine("PASS " + name); passed++; }
        T Throws<T>(Action action, string name) where T : Exception
        {
            try { action(); }
            catch (T error) { Check(true, name); return error; }
            throw new InvalidOperationException("Expected " + typeof(T).Name + ": " + name);
        }
        var mode700 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        var mode600 = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        using (var f = new Fixture())
        using (var fd = FixtureRoot.OpenHandle(f.Root.FullName))
        {
            var id = Guid.NewGuid();
            Throws<IOException>(() => { using var _ = LinuxUpdateStateRoot.OpenExisting(fd, id); }, "missing state fails closed");
            Check(!System.IO.Directory.EnumerateFileSystemEntries(f.Root.FullName).Any(), "missing state does not trigger initialization");
            Throws<ArgumentException>(() => { using var _ = LinuxUpdateStateRoot.InitializeExclusive(fd, Guid.Empty); }, "empty external identity is rejected");
            using var state = LinuxUpdateStateRoot.InitializeExclusive(fd, id);
            Check(File.ReadAllText(f.Identity) == id.ToString("N") && File.GetUnixFileMode(f.Identity) == mode600 &&
                File.GetUnixFileMode(f.State) == mode700, "initial state holds exact private identity marker");
            var extra = Path.Combine(f.State, "future-data"); File.WriteAllText(extra, "keep");
            using (var reopened = LinuxUpdateStateRoot.OpenExisting(fd, id)) { }
            Check(File.ReadAllText(extra) == "keep", "reopening validates identity and preserves unrelated state entries");
            Throws<InvalidDataException>(() => { using var _ = LinuxUpdateStateRoot.OpenExisting(fd, Guid.NewGuid()); }, "wrong identity fails closed");
            var otherId = Guid.NewGuid();
            var conflict = Throws<StatePublicationUncertainException>(() => { using var _ = LinuxUpdateStateRoot.InitializeExclusive(fd, otherId); },
                "reinitialization never overwrites existing state");
            Check(conflict.Identity == otherId && File.ReadAllText(f.Identity) == id.ToString("N") &&
                System.IO.Directory.Exists(Path.Combine(f.Root.FullName, conflict.Pending)), "conflict preserves original marker and reports pending id");
            fd.Dispose();
            using var duplicate = state.DuplicateTrustedDirectory(); state.Dispose(); duplicate.Sync();
            Check(true, "independently duplicated state FD survives closure of caller and state handles");
        }
        using (var f = new Fixture())
        using (var fd = FixtureRoot.OpenHandle(f.Root.FullName))
        {
            var id = Guid.NewGuid();
            using (var _ = LinuxUpdateStateRoot.InitializeExclusive(fd, id)) { }
            File.AppendAllText(f.Identity, "\n");
            Throws<InvalidDataException>(() => { using var _ = LinuxUpdateStateRoot.OpenExisting(fd, id); }, "identity requires exact bytes with no trailing newline");
            File.WriteAllText(f.Identity, id.ToString("N")); File.SetUnixFileMode(f.Identity, mode600);
            var hard = Path.Combine(f.Root.FullName, "hardlink");
            if (Link(f.Identity, hard) != 0) throw new IOException("Cannot create synthetic hard link");
            Throws<IOException>(() => { using var _ = LinuxUpdateStateRoot.OpenExisting(fd, id); }, "hard-linked identity is refused");
            File.Delete(hard);
            File.SetUnixFileMode(f.Identity, mode600 | UnixFileMode.GroupRead);
            Throws<IOException>(() => { using var _ = LinuxUpdateStateRoot.OpenExisting(fd, id); }, "non-private identity mode is refused");
            Check(File.GetUnixFileMode(f.Identity).HasFlag(UnixFileMode.GroupRead), "existing identity permissions are not changed");
            File.Delete(f.Identity);
            var sentinel = Path.Combine(f.Root.FullName, "sentinel"); File.WriteAllText(sentinel, "untouched");
            File.CreateSymbolicLink(f.Identity, sentinel);
            Throws<IOException>(() => { using var _ = LinuxUpdateStateRoot.OpenExisting(fd, id); }, "symlink identity is refused");
            Check(File.ReadAllText(sentinel) == "untouched", "symlink target is untouched");
            File.Delete(f.Identity);
            if (MkFifo(f.Identity, 0x180) != 0) throw new IOException("Cannot create synthetic FIFO");
            Throws<IOException>(() => { using var _ = LinuxUpdateStateRoot.OpenExisting(fd, id); }, "FIFO identity is refused without blocking");
        }
        using (var f = new Fixture())
        using (var fd = FixtureRoot.OpenHandle(f.Root.FullName))
        {
            var sentinel = Path.Combine(f.Root.FullName, "sentinel"); System.IO.Directory.CreateDirectory(sentinel);
            File.CreateSymbolicLink(f.State, sentinel);
            var id = Guid.NewGuid();
            Throws<IOException>(() => { using var _ = LinuxUpdateStateRoot.OpenExisting(fd, id); }, "symlink final directory is refused");
            Throws<StatePublicationUncertainException>(() => { using var _ = LinuxUpdateStateRoot.InitializeExclusive(fd, id); },
                "initialization never replaces a symlink final");
            Check(!System.IO.Directory.EnumerateFileSystemEntries(sentinel).Any(), "final symlink target remains untouched");
        }
        using (var f = new Fixture())
        using (var fd = FixtureRoot.OpenHandle(f.Root.FullName))
        {
            File.SetUnixFileMode(f.Root.FullName, mode700 | UnixFileMode.GroupRead);
            try
            {
                Throws<IOException>(() => { using var _ = LinuxUpdateStateRoot.InitializeExclusive(fd, Guid.NewGuid()); }, "unsafe base permissions are refused");
                Check(File.GetUnixFileMode(f.Root.FullName).HasFlag(UnixFileMode.GroupRead), "unsafe base permissions are not changed");
            }
            finally { File.SetUnixFileMode(f.Root.FullName, mode700); }
        }
        foreach (var failedPhase in new[] { "after-mkdir", "after-marker", "before-rename" })
        {
            using var f = new Fixture(); using var fd = FixtureRoot.OpenHandle(f.Root.FullName); var id = Guid.NewGuid();
            var error = Throws<StateStagingUncertainException>(() =>
            {
                using var _ = LinuxUpdateStateRoot.InitializeExclusive(fd, id, (phase, pending) =>
                {
                    if (phase == "after-marker" && failedPhase == "after-marker") File.WriteAllText(Path.Combine(f.Root.FullName, pending, "extra"), "keep");
                    if (phase == failedPhase && phase != "after-marker") throw new IOException("synthetic fault");
                });
            }, "pre-rename fault is uncertain at " + failedPhase);
            Check(error.Identity == id && System.IO.Directory.Exists(Path.Combine(f.Root.FullName, error.Pending)) && !System.IO.Directory.Exists(f.State),
                "pre-rename fault preserves pending and no final at " + failedPhase);
            if (failedPhase == "after-marker")
                Check(File.ReadAllText(Path.Combine(f.Root.FullName, error.Pending, "extra")) == "keep", "unexpected entry is preserved and blocks publication");
        }
        foreach (var failedPhase in new[] { "after-rename", "after-parent-sync" })
        {
            using var f = new Fixture(); using var fd = FixtureRoot.OpenHandle(f.Root.FullName); var id = Guid.NewGuid();
            var error = Throws<StatePublicationUncertainException>(() =>
            {
                using var _ = LinuxUpdateStateRoot.InitializeExclusive(fd, id, (phase, _) =>
                { if (phase == failedPhase) throw new IOException("synthetic fault"); });
            }, "post-rename fault is uncertain at " + failedPhase);
            using (var existing = LinuxUpdateStateRoot.OpenExisting(fd, id)) { }
            Check(error.Identity == id && File.ReadAllText(f.Identity) == id.ToString("N"),
                "visible final and external identity survive fault at " + failedPhase);
        }

        static Process Start(string path, Guid id, string phase)
        {
            var info = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardInput = true,
                RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in new[] { typeof(Program).Assembly.Location, "--state-worker", path, id.ToString("N"), phase }) info.ArgumentList.Add(arg);
            return Process.Start(info) ?? throw new IOException("Cannot start fixture worker");
        }
        foreach (var phase in new[] { "before-rename", "after-rename", "after-parent-sync" })
        {
            using var f = new Fixture(); using var fd = FixtureRoot.OpenHandle(f.Root.FullName); var id = Guid.NewGuid();
            using var worker = Start(f.Root.FullName, id, phase);
            try
            {
                var line = await worker.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15));
                if (line == null || !line.StartsWith("PHASE " + phase + " ", StringComparison.Ordinal)) throw new IOException("worker did not reach " + phase);
                var pending = line.Split(' ')[2];
                worker.Kill(entireProcessTree: true); await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                Check(worker.ExitCode != 0, "own state worker killed at " + phase);
                if (phase == "before-rename")
                    Check(!System.IO.Directory.Exists(f.State) && System.IO.Directory.Exists(Path.Combine(f.Root.FullName, pending)), "pre-rename kill leaves pending only");
                else
                {
                    using var reopened = LinuxUpdateStateRoot.OpenExisting(fd, id);
                    Check(File.ReadAllText(f.Identity) == id.ToString("N"), "post-rename kill leaves independently verifiable final at " + phase);
                }
            }
            finally { if (!worker.HasExited) { worker.Kill(true); await worker.WaitForExitAsync(); } }
        }
        using (var f = new Fixture())
        using (var fd = FixtureRoot.OpenHandle(f.Root.FullName))
        {
            var firstId = Guid.NewGuid(); var secondId = Guid.NewGuid();
            using var first = Start(f.Root.FullName, firstId, "before-rename");
            using var second = Start(f.Root.FullName, secondId, "before-rename");
            try
            {
                var firstPhase = await first.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15));
                var secondPhase = await second.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15));
                if (firstPhase == null || secondPhase == null || !firstPhase.StartsWith("PHASE before-rename ") || !secondPhase.StartsWith("PHASE before-rename "))
                    throw new IOException("competing workers did not both stage");
                await first.StandardInput.WriteLineAsync("go"); await first.StandardInput.FlushAsync();
                await second.StandardInput.WriteLineAsync("go"); await second.StandardInput.FlushAsync();
                await Task.WhenAll(first.WaitForExitAsync(), second.WaitForExitAsync()).WaitAsync(TimeSpan.FromSeconds(15));
                Check(new[] { first.ExitCode, second.ExitCode }.Order().SequenceEqual([0, 3]), "competing processes have one winner and one uncertain collision");
                var winner = first.ExitCode == 0 ? firstId : secondId;
                using var reopened = LinuxUpdateStateRoot.OpenExisting(fd, winner);
                Check(File.ReadAllText(f.Identity) == winner.ToString("N"), "winning external identity matches the preserved final");
            }
            finally
            {
                if (!first.HasExited) { first.Kill(true); await first.WaitForExitAsync(); }
                if (!second.HasExited) { second.Kill(true); await second.WaitForExitAsync(); }
            }
        }
        return passed;
    }
}
