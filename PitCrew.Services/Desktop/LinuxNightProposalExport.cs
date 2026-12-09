using System.Security.Cryptography;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace PitCrewSharp.Services.Desktop;

/// <summary>Exports a local profile's decisions without taking ownership of another writer's file.</summary>
public static class LinuxNightProposalExport
{
    private const string IdKey = "ui_night_export_id", HashKey = "ui_night_export_hash", PendingKey = "ui_night_export_pending";
    private static readonly object Gate = new();
    private static Action<string> syncDirectory = FsyncDirectory;
    private static Action<FileStream> syncFile = stream => stream.Flush(flushToDisk: true);

    public static string? ProfileId(LocalTelemetryStore store) => store.GetCoachSetting(IdKey);
    public static bool IsDirty(LocalTelemetryStore store, NightProposalStore folder)
    {
        if (store.GetCoachSetting(LinuxNightProposals.ExportDirtyKey) == "1" || !string.IsNullOrEmpty(store.GetCoachSetting(PendingKey))) return true;
        var id = ProfileId(store);
        if (string.IsNullOrEmpty(id)) return LinuxNightProposals.Read(store).Count > 0;
        if (!Guid.TryParseExact(id, "N", out _) || id != id.ToLowerInvariant() || !folder.Available) return true;
        var previousHash = store.GetCoachSetting(HashKey);
        if (string.IsNullOrEmpty(previousHash)) return true;
        try
        {
            var path = Path.Combine(folder.ProposalsFolder, "decisions", id + ".json");
            return !File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0
                || Hash(File.ReadAllBytes(path)) != previousHash;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return true; }
    }

    // All decision read-modify-writes go through the same profile lock as exports, including across app processes.
    public static (bool Completed, bool Exported) Decide(LocalTelemetryStore store, NightProposalStore folder, Func<bool> decision) =>
        WithProfileLock(store, () =>
        {
            if (!decision()) return (false, false);
            try { return (true, ExportLocked(store, folder) != null); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or System.Data.SQLite.SQLiteException)
            { System.Diagnostics.Debug.WriteLine("Night decision export: " + error.Message); return (true, false); }
        });

    public static string? Export(LocalTelemetryStore store, NightProposalStore folder) => WithProfileLock(store, () => ExportLocked(store, folder));

    internal static T WithProfileLock<T>(LocalTelemetryStore store, Func<T> action)
    {
        lock (Gate)
        {
            var profileDirectory = Path.GetDirectoryName(store.GetDatabasePath());
            if (string.IsNullOrEmpty(profileDirectory)) throw new IOException("The profile database is not available.");
            using var profileLock = Lock(Path.Combine(profileDirectory, ".night-decisions.lock"));
            return action();
        }
    }

    // A missing proposals directory is normal; the application database is the source of truth.
    private static string? ExportLocked(LocalTelemetryStore store, NightProposalStore folder)
    {
        if (!folder.Available) return null;
        var id = store.GetCoachSetting(IdKey);
        if (string.IsNullOrEmpty(id))
        {
            id = Guid.NewGuid().ToString("N");
            store.SaveCoachSettingsAtomically(new Dictionary<string, string> { [IdKey] = id }, durable: true);
        }
        if (!Guid.TryParseExact(id, "N", out _) || id != id.ToLowerInvariant())
            throw new IOException("Invalid night decision export identity.");
        var directory = Path.Combine(folder.ProposalsFolder, "decisions");
        if (Directory.Exists(directory) && (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Night decision directory is a symbolic link.");
        Directory.CreateDirectory(directory);
        // Persist the new decisions-directory entry before any export is confirmed.
        syncDirectory(folder.ProposalsFolder);
        var path = Path.Combine(directory, id + ".json");
        using var fileLock = Lock(Path.Combine(directory, "." + id + ".lock"));
        var previousHash = store.GetCoachSetting(HashKey);
        var pendingHash = store.GetCoachSetting(PendingKey);
        var existed = File.Exists(path);
        if (existed)
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Night decision file is a symbolic link.");
            var currentHash = Hash(File.ReadAllBytes(path));
            if ((string.IsNullOrEmpty(previousHash) || currentHash != previousHash)
                && (string.IsNullOrEmpty(pendingHash) || currentHash != pendingHash))
                throw new IOException("Night decision file belongs to another writer or has changed.");
        }
        else if (!string.IsNullOrEmpty(previousHash))
            throw new IOException("Night decision file is missing; existing export was left untouched.");
        var decisions = LinuxNightProposals.Read(store);
        var data = decisions.ToDictionary(d => d.Key, d => new { status = d.Value.Status, when = d.Value.When.ToString("o") });
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }));
        var nextHash = Hash(bytes);
        // Persist intent before replacement: after a crash either the old or the intended hash proves ownership.
        store.SaveCoachSettingsAtomically(new Dictionary<string, string> { [PendingKey] = nextHash }, durable: true);
        var temporary = Path.Combine(directory, ".pitcrew-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { output.Write(bytes); syncFile(output); }
            File.Move(temporary, path, overwrite: existed);
            syncDirectory(directory);
            store.SaveCoachSettingsAtomically(new Dictionary<string, string>
            { [HashKey] = nextHash, [PendingKey] = "", [LinuxNightProposals.ExportDirtyKey] = "" }, durable: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        return id;
    }

    private static FileStream Lock(string path)
    {
        if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Night decision lock is a symbolic link.");
        if (OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("Night decision export requires file locking.");
        var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
        try { stream.Lock(0, 1); return stream; }
        catch { stream.Dispose(); throw; }
    }

    [DllImport("libc", SetLastError = true, EntryPoint = "open")]
    private static extern int OpenDirectory(string path, int flags);
    [DllImport("libc", SetLastError = true, EntryPoint = "fsync")]
    private static extern int SyncDescriptor(int fd);
    [DllImport("libc", EntryPoint = "close")]
    private static extern int CloseDescriptor(int fd);

    private static void FsyncDirectory(string path)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Directory synchronization requires Linux.");
        const int readOnly = 0, directory = 0x10000, closeOnExec = 0x80000;
        var fd = OpenDirectory(path, readOnly | directory | closeOnExec);
        if (fd < 0) throw new IOException("Cannot open night decision directory for synchronization.", new Win32Exception(Marshal.GetLastPInvokeError()));
        try
        {
            if (SyncDescriptor(fd) != 0) throw new IOException("Cannot synchronize night decision directory.", new Win32Exception(Marshal.GetLastPInvokeError()));
        }
        finally { CloseDescriptor(fd); }
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}
