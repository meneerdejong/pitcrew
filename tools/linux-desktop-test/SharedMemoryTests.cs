using System.Diagnostics;
using System.Reflection;
using PitCrewSharp.Core.SharedMemory;

internal static class SharedMemoryTests
{
    public static void Run(Action<string, bool, string?> check)
    {
        foreach (var scenario in new[] { "truncate", "replace", "replace-sized" })
        {
            var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
            start.ArgumentList.Add("--shm-child"); start.ArgumentList.Add(scenario);
            using var child = Process.Start(start)!;
            if (!child.WaitForExit(10000)) { child.Kill(); child.WaitForExit(); }
            check(scenario switch { "truncate" => "A bridge truncated after connection cannot crash the reader process",
                "replace" => "An atomically replaced bridge is read from its current inode", _ => "A replaced bridge with a different layout disconnects and can reconnect" },
                child.ExitCode == 0, $"exit={child.ExitCode};{child.StandardOutput.ReadToEnd()};{child.StandardError.ReadToEnd()}");
        }
        bool invalid = false;
        try { SharedMemoryMap.LinuxPath("Local\\../../other"); } catch (ArgumentException) { invalid = true; }
        check("Linux bridge names cannot escape /dev/shm", invalid, null);
        string leaf = "pitcrew-symlink-" + Guid.NewGuid().ToString("N");
        string path = SharedMemoryMap.LinuxPath(leaf);
        try
        {
            File.CreateSymbolicLink(path, "/etc/passwd");
            bool rejected = false;
            try { using var map = SharedMemoryMap.OpenRead(leaf); }
            catch (IOException error) { rejected = error.InnerException is System.ComponentModel.Win32Exception { NativeErrorCode: 40 }; }
            check("Linux bridge access rejects symlinks without following their target", rejected, null);
        }
        finally { File.Delete(path); }
        string heartbeat = "/dev/shm/.pitcrew-owned-heartbeat." + leaf;
        string privateLink = path + ".private";
        try
        {
            File.WriteAllBytes(path, new byte[40000]);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-1));
            using (var legacy = SharedMemoryMap.OpenRead(leaf)) SharedMemoryMap.Refresh(legacy);
            check("An unmarked third-party bridge keeps the compatible legacy path", true, null);
            void Marker(long? time = null) => File.WriteAllText(heartbeat, $"PITCREW-BRIDGE-1\n{new string('a', 64)}\n{time ?? File.GetLastWriteTimeUtc(path).ToFileTimeUtc()}\n40000\n");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow); Marker();
            using var owned = SharedMemoryMap.OpenRead(leaf);
            SharedMemoryMap.Refresh(owned);
            check("A fresh matching PitCrew heartbeat accepts its live frame", true, null);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(-6)); Marker();
            bool stale = false;
            try { SharedMemoryMap.Refresh(owned); } catch (IOException) { stale = true; }
            check("A killed PitCrew bridge cannot keep driving from a stale raw frame", stale, null);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow); Marker(File.GetLastWriteTimeUtc(path).ToFileTimeUtc() + 1);
            using var accepted = owned.CreateViewAccessor();
            var unpublished = new byte[40000]; unpublished[0] = 42;
            File.WriteAllBytes(path, unpublished); Marker(File.GetLastWriteTimeUtc(path).ToFileTimeUtc() + 1);
            Thread.Sleep(20); // Longer than the short reopen retry budget: simulate producer preemption.
            SharedMemoryMap.Refresh(owned);
            check("A delayed owned publication preserves the last matching bytes without a spurious disconnect", accepted.ReadByte(0) == 0, null);
            bool newMismatchRejected = false;
            try { using var pending = SharedMemoryMap.OpenRead(leaf); } catch (IOException) { newMismatchRejected = true; }
            check("A new connection still refuses a mismatched publication without any accepted snapshot", newMismatchRejected, null);
            Marker(); SharedMemoryMap.Refresh(owned);
            check("An owned publication resumes as soon as its heartbeat and raw bytes match", accepted.ReadByte(0) == 42, null);
            Marker(File.GetLastWriteTimeUtc(path).ToFileTimeUtc() + 1);
            Thread.Sleep(5100);
            bool mismatchExpired = false;
            try { SharedMemoryMap.Refresh(owned); } catch (IOException) { mismatchExpired = true; }
            check("An indefinitely interrupted publication cannot preserve an owned snapshot past the five-second timeout", mismatchExpired, null);
            File.Delete(heartbeat);
            bool removed = false;
            try { SharedMemoryMap.Refresh(owned); } catch (IOException) { removed = true; }
            check("Removing an owned heartbeat cannot silently turn the frame into a legacy bridge", removed, null);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(-7)); Marker();
            File.SetLastWriteTimeUtc(heartbeat, DateTime.UtcNow.AddSeconds(-7));
            bool exactStaleRejected = false;
            try { using var staleOwn = SharedMemoryMap.OpenRead(leaf); } catch (IOException) { exactStaleRejected = true; }
            check("An old exact-match ownership marker still rejects its stale owned raw file", exactStaleRejected, null);
            Marker(File.GetLastWriteTimeUtc(path).ToFileTimeUtc() + 1);
            File.SetLastWriteTimeUtc(heartbeat, DateTime.UtcNow.AddSeconds(-7));
            using (var link = Process.Start(new ProcessStartInfo("ln") { UseShellExecute = false, ArgumentList = { path, privateLink } })!)
            {
                link.WaitForExit();
                bool ownedOrphanRejected = false;
                try { using var crashWindow = SharedMemoryMap.OpenRead(leaf); } catch (IOException) { ownedOrphanRejected = true; }
                check("A crash between marker and raw publication cannot reopen a hardlinked owned inode as permanent legacy data", link.ExitCode == 0 && ownedOrphanRejected, null);
                var inPlace = new byte[40000]; inPlace[0] = 99;
                File.WriteAllBytes(path, inPlace);
                bool inPlaceRejected = false;
                try { using var ambiguous = SharedMemoryMap.OpenRead(leaf); } catch (IOException) { inPlaceRejected = true; }
                check("In-place reuse of a still-owned inode requires ownership cleanup before a legacy bridge can take over", link.ExitCode == 0 && inPlaceRejected, null);
            }
            File.Delete(privateLink);
            File.WriteAllBytes(path, new byte[41000]);
            bool reconnectRequired = false;
            try { SharedMemoryMap.Refresh(owned); } catch (IOException) { reconnectRequired = true; }
            check("A third-party takeover cannot silently switch an existing owned connection", reconnectRequired, null);
            using var takeover = SharedMemoryMap.OpenRead(leaf); SharedMemoryMap.Refresh(takeover);
            check("A new legacy bridge can recover after a killed helper left an unrelated old marker", true, null);
        }
        finally { File.Delete(privateLink); File.Delete(path); File.Delete(heartbeat); }
        try
        {
            using var fifo = Process.Start(new ProcessStartInfo("mkfifo") { UseShellExecute = false, ArgumentList = { path } })!;
            fifo.WaitForExit();
            var clock = Stopwatch.StartNew();
            bool rejected = false;
            try { using var map = SharedMemoryMap.OpenRead(leaf); } catch (IOException) { rejected = true; }
            check("A non-regular bridge cannot block the telemetry thread", fifo.ExitCode == 0 && rejected && clock.Elapsed < TimeSpan.FromSeconds(1), null);
        }
        finally { File.Delete(path); }
        try
        {
            using (var sparse = new FileStream(path, FileMode.CreateNew, FileAccess.Write)) sparse.SetLength(65L * 1024 * 1024);
            bool rejected = false;
            try { using var map = SharedMemoryMap.OpenRead(leaf); } catch (IOException) { rejected = true; }
            check("Linux bridge allocation rejects an oversized sparse file", rejected, null);
        }
        finally { File.Delete(path); }
    }

    public static int Child(string scenario)
    {
        string path = SharedMemoryMap.LinuxPath("$pcars2$");
        var bytes = new byte[40000];
        BitConverter.GetBytes(14u).CopyTo(bytes, 0);
        BitConverter.GetBytes(30f).CopyTo(bytes, 6848);
        File.WriteAllBytes(path, bytes);
        try
        {
            using var reader = new AMS2SharedMemoryReader();
            if (!reader.TryConnect() || reader.ReadTelemetry()?.Speed != 30) return 2;
            if (scenario == "truncate")
            {
                using (var writer = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite)) writer.SetLength(4);
                return reader.ReadTelemetry() == null && !reader.IsConnected ? 0 : 3;
            }
            BitConverter.GetBytes(45f).CopyTo(bytes, 6848);
            string replacement = path + ".replacement";
            if (scenario == "replace-sized") Array.Resize(ref bytes, 41000);
            File.WriteAllBytes(replacement, bytes); File.Move(replacement, path, overwrite: true);
            if (scenario == "replace-sized")
                return reader.ReadTelemetry() == null && !reader.IsConnected && reader.TryConnect() && reader.ReadTelemetry()?.Speed == 45 ? 0 : 5;
            return reader.ReadTelemetry()?.Speed == 45 ? 0 : 4;
        }
        finally { File.Delete(path); }
    }
}
