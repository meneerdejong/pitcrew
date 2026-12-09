using System.IO.MemoryMappedFiles;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PitCrewSharp.Core.SharedMemory;

/// <summary>
/// Opens a game's shared memory by its Windows name, for reading.
///
/// Windows: the named map the game made, as the readers always opened it. Linux: a game under Proton makes its maps inside
/// its own Wine prefix, out of reach of a Linux program. simshmbridge (Spacefreak18, GPL-3.0: a Linux helper plus a small
/// exe started in the game's prefix) gives each one a file in /dev/shm under the same name without "Local\" ($pcars2$,
/// acpmf_physics, LMU_Data; the names are in its simapi headers), and that file is mapped instead. The bytes are the game's
/// own, so the readers' offsets stay as they are. A map that isn't there is a FileNotFoundException either way, which the
/// readers take as "game not running". Docs/LINUX-SUPPORT.md.
/// </summary>
public static class SharedMemoryMap
{
    private const int MaximumBridgeBytes = 64 * 1024 * 1024;
    private sealed record LinuxSnapshot(string Path, byte[] Bytes)
    {
        public bool Owned { get; set; }
        public long LastAcceptedOwnedTick { get; set; }
    }
    private sealed class PublicationInProgressException : IOException
    {
        public PublicationInProgressException() : base("Bridge frame and heartbeat are not the same snapshot.") { }
    }
    private static readonly ConditionalWeakTable<MemoryMappedFile, LinuxSnapshot> Snapshots = new();

    public static MemoryMappedFile OpenRead(string name)
    {
        if (OperatingSystem.IsWindows())
            return MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.Read);

        // A file-backed mapping can terminate the whole process with SIGBUS when a bridge restarts
        // and truncates its file. Keep parser accessors on an anonymous, fixed-size copy instead.
        // Refresh reopens the path, so atomic bridge replacement also follows the new inode.
        string path = LinuxPath(name);
        using var file = OpenLinuxFile(path);
        long size = file.Length;
        if (size is <= 0 or > MaximumBridgeBytes) throw new IOException("Invalid shared-memory bridge size.");
        var state = new LinuxSnapshot(path, new byte[(int)size]);
        ReadFreshSnapshot(state);
        var map = MemoryMappedFile.CreateNew(null, size, MemoryMappedFileAccess.ReadWrite);
        try
        {
            WriteSnapshot(map, state.Bytes);
            Snapshots.Add(map, state);
            return map;
        }
        catch { map.Dispose(); throw; }
    }

    /// <summary>Refreshes the safe Linux bridge copy before parsing a frame. Windows maps are already live.</summary>
    public static void Refresh(MemoryMappedFile? map)
    {
        if (OperatingSystem.IsWindows() || map == null || !Snapshots.TryGetValue(map, out var state)) return;
        lock (state)
        {
            if (ReadFreshSnapshot(state)) WriteSnapshot(map, state.Bytes);
        }
    }

    private static bool ReadFreshSnapshot(LinuxSnapshot state)
    {
        // Our bridge publishes a small heartbeat before replacing the raw file. A reader can
        // briefly observe the previous inode with the next heartbeat; retry by reopening both.
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using var file = OpenLinuxFile(state.Path);
                ReadSnapshot(file, state.Bytes);
                ValidateHeartbeat(file, state);
                return true;
            }
            catch (IOException) when (attempt < 2) { Thread.Sleep(1); }
            catch (PublicationInProgressException) when (state.LastAcceptedOwnedTick != 0
                && System.Diagnostics.Stopwatch.GetElapsedTime(state.LastAcceptedOwnedTick) < TimeSpan.FromSeconds(5))
            {
                // Publishing two files is not atomic. A preempted producer may leave the new
                // marker visible for longer than a scheduler tick. Retain the last safe map,
                // without ever copying mismatched bytes or extending the ownership timeout.
                return false;
            }
        }
    }

    private static void ValidateHeartbeat(FileStream raw, LinuxSnapshot state)
    {
        string marker = Path.Combine("/dev/shm", ".pitcrew-owned-heartbeat." + Path.GetFileName(state.Path));
        FileStream heartbeat;
        try { heartbeat = OpenLinuxFile(marker); }
        catch (FileNotFoundException) when (!state.Owned) { return; } // Existing third-party bridges have no marker.
        using (heartbeat)
        {
            if (heartbeat.Length is <= 0 or > 512) throw new IOException("Invalid bridge heartbeat size.");
            var bytes = new byte[(int)heartbeat.Length];
            heartbeat.ReadExactly(bytes);
            if (bytes.Any(value => value > 127)) throw new IOException("Invalid bridge heartbeat encoding.");
            var lines = Encoding.ASCII.GetString(bytes).TrimEnd('\n').Split('\n');
            if (lines.Length != 4 || lines[0] != "PITCREW-BRIDGE-1" || lines[1].Length != 64
                || lines[1].Any(value => !char.IsAsciiHexDigit(value))
                || !long.TryParse(lines[2], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out long timestamp)
                || !int.TryParse(lines[3], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int length))
                throw new IOException("Invalid bridge heartbeat.");
            var modified = File.GetLastWriteTimeUtc(raw.SafeFileHandle);
            bool matches = length == state.Bytes.Length && timestamp == modified.ToFileTimeUtc();
            // A killed helper can leave its marker behind when a third-party bridge later takes
            // over the public raw path. Only a new connection may accept that distinct frame,
            // after the marker itself has stopped changing for the full ownership timeout.
            if (!matches && !state.Owned && DateTime.UtcNow - File.GetLastWriteTimeUtc(heartbeat.SafeFileHandle) > TimeSpan.FromSeconds(5)
                && IsUnownedLegacyFile(raw))
                return;
            state.Owned = true;
            if (!matches)
                throw new PublicationInProgressException();
            if (DateTime.UtcNow - modified > TimeSpan.FromSeconds(5))
                throw new IOException("The PitCrew bridge stopped updating.");
            state.LastAcceptedOwnedTick = System.Diagnostics.Stopwatch.GetTimestamp();
        }
    }

    private static void ReadSnapshot(FileStream file, byte[] bytes)
    {
        if (file.Length != bytes.Length) throw new IOException("Shared-memory bridge changed size; reconnect required.");
        file.ReadExactly(bytes);
        if (file.Length != bytes.Length) throw new IOException("Shared-memory bridge changed size during read.");
    }

    private static void WriteSnapshot(MemoryMappedFile map, byte[] bytes)
    {
        using var writer = map.CreateViewAccessor(0, bytes.Length, MemoryMappedFileAccess.Write);
        writer.WriteArray(0, bytes, 0, bytes.Length);
    }

    private static bool IsUnownedLegacyFile(FileStream raw)
    {
        // Our bridge retains a private hardlink to its published inode. A crash between
        // marker/raw renames must not turn that older owned inode into permanent legacy data.
        // statx on the open descriptor avoids following a replacement path or a symlink.
        const int atEmptyPath = 0x1000;
        const uint statxLinkCount = 0x4;
        if (Statx(raw.SafeFileHandle.DangerousGetHandle().ToInt32(), "", atEmptyPath, statxLinkCount, out var status) != 0
            || (status.Mask & statxLinkCount) == 0)
            throw new IOException("Cannot verify shared-memory bridge ownership.");
        return status.LinkCount == 1;
    }

    // Linux UAPI struct statx is 256 bytes on all supported architectures. Only the
    // fixed-layout mask/nlink fields are needed; unused trailing fields stay reserved.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct LinuxFileStatus
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(16)] public uint LinkCount;
    }

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int Statx(int descriptor, [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        int flags, uint mask, out LinuxFileStatus status);

    private static FileStream OpenLinuxFile(string path)
    {
        // O_NOFOLLOW prevents a raced symlink from redirecting /dev/shm access. O_NONBLOCK also
        // keeps a malicious FIFO from hanging the telemetry loop; non-regular files fail Length/read.
        // ARM64 keeps its AArch32-compatible O_NOFOLLOW value; x86/x64 use asm-generic.
        int noFollow = RuntimeInformation.ProcessArchitecture is Architecture.Arm or Architecture.Arm64 ? 1 << 15 : 1 << 17;
        int descriptor = Open(path, (1 << 19) | noFollow | (1 << 11));
        if (descriptor < 0)
        {
            int error = Marshal.GetLastPInvokeError();
            if (error == 2) throw new FileNotFoundException("Shared-memory bridge is absent.", path);
            throw new IOException("Cannot open shared-memory bridge.", new Win32Exception(error));
        }
        var handle = new SafeFileHandle((IntPtr)descriptor, ownsHandle: true);
        try
        {
            var file = new FileStream(handle, FileAccess.Read);
            if (file.CanSeek) return file;
            file.Dispose();
            throw new IOException("Shared-memory bridge must be a seekable file.");
        }
        catch { handle.Dispose(); throw; }
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    /// <summary>The /dev/shm file that holds a map on Linux: the Windows name without its "Local\" or "Global\" part.</summary>
    public static string LinuxPath(string name)
    {
        int slash = name.IndexOf('\\');
        string leaf = slash >= 0 ? name[(slash + 1)..] : name;
        if (string.IsNullOrWhiteSpace(leaf) || leaf is "." or ".." || leaf.Contains('/') || leaf.Contains('\\') || leaf.Contains('\0'))
            throw new ArgumentException("Expected a shared-memory map name, not a path.", nameof(name));
        return "/dev/shm/" + leaf;
    }
}
