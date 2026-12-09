using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Reflection;
using Microsoft.Win32.SafeHandles;

// Fixture-only prototype. It is deliberately not referenced by the app and installs no launcher.
[SupportedOSPlatform("linux")]
internal static class ManagedInstallPrototype
{
    private const string Marker = ".pitcrew-managed", StateName = "state.json", JournalName = ".rollback-journal.json";
    // A memfd consumes tmpfs memory/swap. This fixture limit is not a product package policy.
    internal const long MaxPackage = 256L * 1024 * 1024;
    private const long MaxExpanded = 4L * 1024 * 1024 * 1024, MaxFile = 1024L * 1024 * 1024;
    private const int MaxEntries = 100000;
    private const string MarkerV1 = "pitcrew-managed-prototype-v1\n", MarkerV2 = "pitcrew-managed-prototype-v2\n";
    private sealed record State(string Current, string? Previous, string? HighWater = null);
    private sealed record Inventory(string Version, string ArchiveHash, Dictionary<string, string> Files);
    internal sealed record RollbackPlan(string Source, string Target, string? PreviousAfter);
    private sealed record RollbackJournal(int Schema, string Source, string Target, string? PreviousAfter);

    public static void Create(string root, Action? afterMarkerForTest = null, bool protectHighWater = false)
    {
        RequireRealDirectory(root);
        CheckOwnedDirectory(root, privateOnly: false);
        var markerPath = Path.Combine(root, Marker); var releasesPath = Path.Combine(root, "releases");
        var existing = Directory.EnumerateFileSystemEntries(root).ToArray();
        if (existing.Length != 0)
        {
            // Resume only our own completed marker and an absent or empty real releases folder.
            if (existing.Any(path => path != markerPath && path != releasesPath && !(protectHighWater && path == Path.Combine(root, StateName))) || !File.Exists(markerPath)) throw new IOException("The chosen directory is not empty");
            CheckOwnedDirectory(root, privateOnly: true); RequireRegularFile(markerPath);
            if (new FileInfo(markerPath).Length != 29 || File.ReadAllText(markerPath) != (protectHighWater ? MarkerV2 : MarkerV1)) throw new IOException("Invalid managed marker");
            if (protectHighWater && ReadState(root) != null) throw new IOException("Managed directory already contains state");
            if (PathExists(releasesPath))
            {
                CheckOwnedDirectory(releasesPath, privateOnly: true);
                if (Directory.EnumerateFileSystemEntries(releasesPath).Any()) throw new IOException("Managed directory already contains releases");
            }
        }
        File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if (!File.Exists(markerPath))
        {
            if (protectHighWater)
            {
                // Persist an explicit empty state before publishing the protected marker. A partial
                // bootstrap without the marker is refused rather than mistaken for an empty install.
                using (var initial = NewFile(Path.Combine(root, StateName)))
                { JsonSerializer.Serialize(initial, new State(null!, null, null)); initial.Flush(true); }
                SyncDirectory(root);
            }
            var temporary = Path.Combine(root, ".init-" + Guid.NewGuid().ToString("N"));
            try
            {
                using (var marker = NewFile(temporary))
                using (var writer = new StreamWriter(marker, leaveOpen: true))
                { writer.Write(protectHighWater ? MarkerV2 : MarkerV1); writer.Flush(); marker.Flush(true); }
                File.Move(temporary, markerPath, false); SyncDirectory(root);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        afterMarkerForTest?.Invoke();
        Directory.CreateDirectory(releasesPath);
        File.SetUnixFileMode(releasesPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        SyncDirectory(releasesPath); SyncDirectory(root);
    }

    public static string Install(string root, string archive, string version, string hash, Action? afterPublishForTest = null,
        string? expectedCurrent = null, Action<FileStream>? afterVerifiedForTest = null, long? maxPackageForTest = null,
        Action<FileStream>? beforeSealForTest = null)
    {
        CheckRoot(root);
        var maxPackage = maxPackageForTest ?? MaxPackage;
        if (maxPackage <= 0 || maxPackage > MaxPackage) throw new ArgumentOutOfRangeException(nameof(maxPackageForTest));
        if (!Regex.IsMatch(version, @"\A(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\z") ||
            !Regex.IsMatch(hash, @"\A[0-9a-f]{64}\z")) throw new ArgumentException("Invalid release identity");
        RequireRegularFile(archive);
        using var gate = OpenLock(root);
        RequireNoJournal(root);
        var state = ReadState(root);
        // Fixture callers that checked a version before downloading can require that exact
        // release to remain current. Check it only under the same lock held through the switch.
        if (expectedCurrent != null && !string.Equals(state?.Current, expectedCurrent, StringComparison.Ordinal))
            throw new IOException("The current release changed during the update");
        // Updating a damaged current release must first be resolved with rollback; an obsolete damaged
        // previous release need not block an update because it is replaced by the healthy current release.
        if (state != null) ValidateRelease(root, state.Current);
        var id = version + "-" + hash;
        var protectedRoot = IsProtected(root);
        if (protectedRoot && state != null)
        {
            var highest = state.HighWater!;
            var order = CompareReleaseVersion(id, highest);
            if (order < 0 || (order == 0 && id != highest))
                throw new IOException("Candidate is below or conflicts with the protected high-water mark");
        }
        var highWater = protectedRoot ? id : null;
        var release = Path.Combine(root, "releases", id);
        var idTemp = Guid.NewGuid().ToString("N");
        var stage = Path.Combine(root, "releases", ".stage-" + idTemp);
        try
        {
            // Copy to an anonymous memfd, seal it, then hash and extract that same descriptor.
            // Failure to allocate or enforce all seals fails closed; there is no path-based fallback.
            using var target = NewSealableFile();
            using (var source = new FileStream(archive, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var buffer = new byte[81920]; long count = 0; int read;
                while ((read = source.Read(buffer)) != 0)
                {
                    count += read; if (count > maxPackage) throw new InvalidDataException("Archive exceeds limit");
                    target.Write(buffer, 0, read);
                }
                if (count == 0) throw new InvalidDataException("Archive is empty");
            }
            target.Flush();
            beforeSealForTest?.Invoke(target);
            Seal(target);
            target.Position = 0;
            if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(target), Convert.FromHexString(hash)))
                throw new InvalidDataException("Archive digest does not match");
            afterVerifiedForTest?.Invoke(target);
            target.Position = 0;
            if (state?.Current == id)
            {
                // A previous switch may have renamed state but failed to sync its parent directory.
                SyncDirectory(Path.Combine(root, "releases")); SyncDirectory(root);
                return id;
            }
            if (PathExists(release))
            {
                // A process may have stopped after publishing the validated release but before changing state.
                // Reuse it only after checking every recorded file and the package identity again.
                ValidateRelease(root, id);
                SyncDirectory(Path.Combine(root, "releases"));
                WriteInstallState(root, new State(id, state?.Current, highWater));
                return id;
            }
            Directory.CreateDirectory(stage);
            var files = Extract(target, stage, version);
            using (var manifest = NewFile(Path.Combine(stage, ".pitcrew-inventory.json")))
            { JsonSerializer.Serialize(manifest, new Inventory(version, hash, files)); manifest.Flush(true); }
            foreach (var directory in Directory.EnumerateDirectories(stage, "*", SearchOption.AllDirectories).OrderByDescending(x => x.Length)) SyncDirectory(directory);
            SyncDirectory(stage);
            Directory.Move(stage, release);
            SyncDirectory(Path.Combine(root, "releases"));
            InstallPhaseForTest?.Invoke("release-published");
            afterPublishForTest?.Invoke();
            WriteInstallState(root, new State(id, state?.Current, highWater));
            return id;
        }
        finally
        {
            if (Directory.Exists(stage)) Directory.Delete(stage, true);
        }
    }

    public static RollbackPlan PrepareRollback(string root)
    {
        CheckRoot(root); using var gate = OpenLock(root);
        RequireNoJournal(root);
        var state = ReadState(root) ?? throw new IOException("No current release");
        if (state.Previous == null) throw new IOException("No previous release");
        ValidateRelease(root, state.Previous);
        string? oldCurrent = null;
        try { ValidateRelease(root, state.Current); oldCurrent = state.Current; }
        catch (Exception error) when (error is IOException or InvalidDataException or JsonException or BadImageFormatException or UnauthorizedAccessException) { }
        return new RollbackPlan(state.Current, state.Previous, oldCurrent);
    }

    public static void Rollback(string root, RollbackPlan plan)
    {
        CheckRoot(root); using var gate = OpenLock(root);
        var pending = ReadJournal(root);
        if (pending != null && pending != plan) throw new IOException("Another rollback needs recovery");
        if (pending == null) SyncDirectory(root); // Persist a prior journal deletion before any new transaction.
        ApplyRollback(root, plan, pending != null);
    }

    public static bool RecoverRollback(string root)
    {
        CheckRoot(root); using var gate = OpenLock(root);
        var plan = ReadJournal(root);
        if (plan == null) { ReadState(root); SyncDirectory(root); return false; }
        ApplyRollback(root, plan, journalPresent: true);
        return true;
    }

    private static void ApplyRollback(string root, RollbackPlan plan, bool journalPresent)
    {
        ValidateIdentity(plan.Source); ValidateIdentity(plan.Target);
        if (plan.Source == plan.Target || (plan.PreviousAfter != null && plan.PreviousAfter != plan.Source)) throw new IOException("Invalid rollback plan");
        var state = ReadState(root) ?? throw new IOException("No current release");
        if (state.Current == plan.Target && state.Previous == plan.PreviousAfter)
        {
            ValidateRelease(root, plan.Target);
            SyncDirectory(Path.Combine(root, "releases")); SyncDirectory(root);
            if (journalPresent) RemoveJournal(root);
            return;
        }
        if (state.Current != plan.Source || state.Previous != plan.Target) throw new IOException("Stale rollback plan");
        ValidateRelease(root, plan.Target);
        if (plan.PreviousAfter != null) ValidateRelease(root, plan.PreviousAfter);
        if (journalPresent) SyncDirectory(root); // A crash may have occurred after rename but before the journal directory sync.
        else WriteJournal(root, plan);
        WriteState(root, new State(plan.Target, plan.PreviousAfter, state.HighWater), () => RollbackPhaseForTest?.Invoke("state-renamed"));
        RollbackPhaseForTest?.Invoke("state-synced");
        RemoveJournal(root);
    }

    private static void RequireNoJournal(string root)
    {
        if (ReadJournal(root) != null) throw new IOException("Pending rollback requires recovery");
        SyncDirectory(root); // Makes any previous removal durable before another operation.
    }

    private static RollbackPlan? ReadJournal(string root)
    {
        var path = Path.Combine(root, JournalName);
        if (!PathExists(path)) return null;
        RequireRegularFile(path);
        if (new FileInfo(path).Length > 4096) throw new IOException("Invalid rollback journal");
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllBytes(path));
            var item = document.RootElement;
            string[] expected = ["Schema", "Source", "Target", "PreviousAfter"];
            if (item.ValueKind != JsonValueKind.Object || item.EnumerateObject().Count() != expected.Length ||
                item.EnumerateObject().Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != expected.Length ||
                item.EnumerateObject().Any(p => !expected.Contains(p.Name, StringComparer.Ordinal)) ||
                item.GetProperty("Schema").GetInt32() != 1) throw new IOException("Invalid rollback journal");
            var plan = new RollbackPlan(item.GetProperty("Source").GetString()!, item.GetProperty("Target").GetString()!, item.GetProperty("PreviousAfter").GetString());
            ValidateIdentity(plan.Source); ValidateIdentity(plan.Target);
            if (plan.Source == plan.Target || (plan.PreviousAfter != null && plan.PreviousAfter != plan.Source)) throw new IOException("Invalid rollback journal");
            return plan;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException or KeyNotFoundException)
        { throw new IOException("Invalid rollback journal", e); }
    }

    private static void WriteJournal(string root, RollbackPlan plan)
    {
        var temporary = Path.Combine(root, ".rollback-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var file = NewFile(temporary))
            { JsonSerializer.Serialize(file, new RollbackJournal(1, plan.Source, plan.Target, plan.PreviousAfter)); file.Flush(true); }
            RollbackPhaseForTest?.Invoke("journal-file-synced");
            File.Move(temporary, Path.Combine(root, JournalName), false);
            RollbackPhaseForTest?.Invoke("journal-renamed");
            SyncDirectory(root);
            RollbackPhaseForTest?.Invoke("journal-synced");
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static void RemoveJournal(string root)
    {
        File.Delete(Path.Combine(root, JournalName));
        RollbackPhaseForTest?.Invoke("journal-unlinked");
        SyncDirectory(root);
    }

    public static (string? Current, string? Previous) GetState(string root)
    {
        CheckRoot(root); using var gate = OpenLock(root);
        if (ReadJournal(root) != null) throw new IOException("Pending rollback requires recovery");
        var state = ReadState(root); return (state?.Current, state?.Previous);
    }

    // Fixture-only reconciliation: callers must supply an identity authenticated before the uncertain
    // install. This is a momentary local observation, not an authorization to launch after releasing the lock.
    public static bool TryConfirmCurrent(string root, string version, string hash,
        Action? beforeLockForTest = null, Action? afterMatchForTest = null)
    {
        CheckRoot(root);
        var expected = version + "-" + hash;
        ValidateIdentity(expected);
        beforeLockForTest?.Invoke();
        using var gate = OpenLock(root);
        if (!IsProtected(root)) throw new IOException("Confirmation requires a protected fixture root");
        RequireNoJournal(root);
        var state = ReadState(root);
        if (state?.Current != expected || state.HighWater != expected) return false;
        ValidateRelease(root, expected);
        afterMatchForTest?.Invoke();
        SyncDirectory(Path.Combine(root, "releases"));
        SyncDirectory(root);
        return true;
    }

    private static Dictionary<string, string> Extract(Stream input, string stage, string version)
    {
        using var gzip = new GZipStream(input, CompressionMode.Decompress, leaveOpen: true);
        using var tar = new TarReader(gzip);
        var seen = new HashSet<string>(StringComparer.Ordinal); var files = new Dictionary<string, string>(StringComparer.Ordinal); long total = 0; int count = 0;
        TarEntry? entry;
        while ((entry = tar.GetNextEntry()) != null)
        {
            if (++count > MaxEntries) throw new InvalidDataException("Too many archive entries");
            var parts = entry.Name.TrimEnd('/').Split('/');
            if (parts.Length == 0 || parts[0] != "PitCrew" || parts.Any(p => p.Length == 0 || p == "." || p == ".." || p.Contains('\\') || p.Any(char.IsControl)))
                throw new InvalidDataException("Invalid archive path");
            var relative = string.Join('/', parts);
            if (!seen.Add(relative)) throw new InvalidDataException("Duplicate archive path");
            if (((int)entry.Mode & 0xE00) != 0) throw new InvalidDataException("Special permission bits are not accepted");
            var path = Path.Combine(stage, Path.Combine(parts));
            if (entry.EntryType == TarEntryType.Directory) { Directory.CreateDirectory(path); continue; }
            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile)) throw new InvalidDataException("Archive links and special files are not accepted");
            if (entry.Length < 0 || entry.Length > MaxFile || total > MaxExpanded - entry.Length) throw new InvalidDataException("Archive expansion exceeds limit");
            total += entry.Length;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var output = NewFile(path))
            {
                entry.DataStream?.CopyTo(output);
                if (output.Length != entry.Length) throw new InvalidDataException("Incomplete archive entry");
                output.Flush(true);
                if ((entry.Mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0)
                {
                    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                    output.Flush(true);
                }
            }
            using var inputFile = File.OpenRead(path);
            files[relative] = Convert.ToHexString(SHA256.HashData(inputFile)).ToLowerInvariant();
        }
        // Reach the gzip trailer to validate it, without accepting unlimited bytes after the tar terminator.
        var remainder = new byte[8192]; int read; long trailing = 0;
        while ((read = gzip.Read(remainder)) != 0)
            if ((trailing += read) > 1024 * 1024) throw new InvalidDataException("Archive has excessive trailing data");
        ValidatePackage(Path.Combine(stage, "PitCrew"), version);
        return files;
    }

    private static State? ReadState(string root)
    {
        var path = Path.Combine(root, StateName);
        var protectedRoot = IsProtected(root);
        if (!PathExists(path))
        {
            if (protectedRoot) throw new IOException("Protected state is missing");
            return null;
        }
        RequireRegularFile(path);
        if (new FileInfo(path).Length > 4096) throw new IOException("Invalid managed state");
        var bytes = File.ReadAllBytes(path);
        if (protectedRoot)
        {
            using var document = JsonDocument.Parse(bytes);
            var item = document.RootElement;
            string[] expected = ["Current", "Previous", "HighWater"];
            if (item.ValueKind != JsonValueKind.Object || item.EnumerateObject().Count() != expected.Length ||
                item.EnumerateObject().Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != expected.Length ||
                item.EnumerateObject().Any(p => !expected.Contains(p.Name, StringComparer.Ordinal)) ||
                item.EnumerateObject().Any(p => p.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null)))
                throw new IOException("Invalid protected state");
        }
        var state = JsonSerializer.Deserialize<State>(bytes) ?? throw new IOException("Invalid managed state");
        if (protectedRoot && state.Current == null && state.Previous == null && state.HighWater == null) return null;
        ValidateIdentity(state.Current);
        if (state.Previous != null) ValidateIdentity(state.Previous);
        if (state.Current == state.Previous) throw new IOException("Current and previous releases are identical");
        if (protectedRoot)
        {
            ValidateIdentity(state.HighWater!);
            if (CompareReleaseVersion(state.Current, state.HighWater!) > 0 ||
                (CompareReleaseVersion(state.Current, state.HighWater!) == 0 && state.Current != state.HighWater) ||
                (state.Previous != null && (CompareReleaseVersion(state.Previous, state.HighWater!) > 0 ||
                 (CompareReleaseVersion(state.Previous, state.HighWater!) == 0 && state.Previous != state.HighWater))))
                throw new IOException("Protected state exceeds or conflicts with high-water mark");
        }
        return state;
    }

    private static int CompareReleaseVersion(string left, string right) =>
        Version.Parse(left[..left.IndexOf('-')]).CompareTo(Version.Parse(right[..right.IndexOf('-')]));

    private static void ValidateRelease(string root, string id)
    {
        ValidateIdentity(id);
        var directory = Path.Combine(root, "releases", id);
        if (!Directory.Exists(directory) || IsLink(directory) || !Directory.Exists(Path.Combine(directory, "PitCrew")) || IsLink(Path.Combine(directory, "PitCrew"))) throw new IOException("Release is missing or linked");
        var metadata = Path.Combine(directory, ".pitcrew-inventory.json");
        RequireRegularFile(metadata);
        if (new FileInfo(metadata).Length > 32 * 1024 * 1024) throw new IOException("Release inventory missing or invalid");
        var inventory = JsonSerializer.Deserialize<Inventory>(File.ReadAllText(metadata)) ?? throw new IOException("Invalid release inventory");
        var split = id.IndexOf('-'); var version = id[..split];
        if (inventory.Version != version || inventory.ArchiveHash != id[(split + 1)..] || inventory.Files == null || inventory.Files.Count > MaxEntries) throw new IOException("Release identity does not match inventory");
        var expected = new Dictionary<string, string>(inventory.Files, StringComparer.Ordinal);
        var directories = new Stack<string>(); directories.Push(Path.Combine(directory, "PitCrew"));
        long total = 0; int count = 0;
        while (directories.TryPop(out var folder))
        {
            foreach (var item in Directory.EnumerateFileSystemEntries(folder))
            {
                if (++count > MaxEntries * 2 || IsLink(item)) throw new IOException("Release contains links or too many entries");
                if (Directory.Exists(item)) { directories.Push(item); continue; }
                var relative = Path.GetRelativePath(directory, item).Replace(Path.DirectorySeparatorChar, '/');
                if (!expected.Remove(relative, out var digest) || digest is not { Length: 64 } || !digest.All(Uri.IsHexDigit)) throw new IOException("Unexpected release file");
                RequireRegularFile(item);
                var length = new FileInfo(item).Length;
                if (length > MaxFile || total > MaxExpanded - length) throw new IOException("Release exceeds size limit");
                total += length; using var file = File.OpenRead(item);
                if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(file), Convert.FromHexString(digest))) throw new IOException("Release file changed");
            }
        }
        if (expected.Count != 0) throw new IOException("Release file is missing");
        ValidatePackage(Path.Combine(directory, "PitCrew"), version);
    }

    private static void ValidateIdentity(string id)
    {
        if (id == null || !Regex.IsMatch(id, @"\A(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})-[0-9a-f]{64}\z")) throw new IOException("Invalid release identity");
    }

    private static void ValidatePackage(string folder, string version)
    {
        foreach (var required in new[] { "pitcrew", "PitCrew.Linux", "PitCrew.Linux.dll", "PitCrew.Linux.deps.json", "PitCrew.Linux.runtimeconfig.json", "libcoreclr.so", "libhostpolicy.so", "release-manifest.json" })
            if (!File.Exists(Path.Combine(folder, required))) throw new InvalidDataException("Required package file missing: " + required);
        foreach (var executable in new[] { "pitcrew", "PitCrew.Linux" })
            if ((File.GetUnixFileMode(Path.Combine(folder, executable)) & UnixFileMode.UserExecute) == 0) throw new InvalidDataException("Required executable has no execute bit");
        var manifestPath = Path.Combine(folder, "release-manifest.json");
        if (new FileInfo(manifestPath).Length > 4096) throw new InvalidDataException("Release manifest is too large");
        using var manifest = JsonDocument.Parse(File.ReadAllBytes(manifestPath));
        var root = manifest.RootElement;
        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 3 ||
            !root.TryGetProperty("schema", out var schema) || schema.ValueKind != JsonValueKind.Number || !schema.TryGetInt32(out var n) || n != 1 ||
            !root.TryGetProperty("platform", out var platform) || platform.ValueKind != JsonValueKind.String || platform.GetString() != "linux-x64" ||
            !root.TryGetProperty("version", out var v) || v.ValueKind != JsonValueKind.String || v.GetString() != version) throw new InvalidDataException("Release manifest does not match version/platform");
        var identity = AssemblyName.GetAssemblyName(Path.Combine(folder, "PitCrew.Linux.dll"));
        if (identity.Name != "PitCrew.Linux" || identity.Version == null || $"{identity.Version.Major}.{identity.Version.Minor}.{identity.Version.Build}" != version)
            throw new InvalidDataException("Assembly version does not match release");
        using var host = File.OpenRead(Path.Combine(folder, "PitCrew.Linux"));
        Span<byte> header = stackalloc byte[20]; host.ReadExactly(header);
        if (!header[..7].SequenceEqual(new byte[] { 0x7f, (byte)'E', (byte)'L', (byte)'F', 2, 1, 1 }) || header[18] != 0x3e || header[19] != 0)
            throw new InvalidDataException("App host is not Linux x86-64 ELF");
    }

    private static void WriteInstallState(string root, State state) => WriteState(root, state,
        () => InstallPhaseForTest?.Invoke("state-renamed"), () => InstallPhaseForTest?.Invoke("state-file-synced"),
        () => InstallPhaseForTest?.Invoke("state-synced"));

    private static void WriteState(string root, State state, Action? afterRenameForTest = null, Action? beforeRenameForTest = null,
        Action? afterSyncForTest = null)
    {
        ValidateRelease(root, state.Current); if (state.Previous != null) ValidateRelease(root, state.Previous);
        var temporary = Path.Combine(root, ".state-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var file = NewFile(temporary)) { JsonSerializer.Serialize(file, state); file.Flush(true); }
            beforeRenameForTest?.Invoke();
            File.Move(temporary, Path.Combine(root, StateName), true);
            afterRenameForTest?.Invoke();
            SyncDirectory(root);
            afterSyncForTest?.Invoke();
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static void CheckRoot(string root)
    {
        RequireRealDirectory(root);
        var marker = Path.Combine(root, Marker); var releases = Path.Combine(root, "releases");
        CheckOwnedDirectory(root, privateOnly: true); CheckOwnedDirectory(releases, privateOnly: true);
        RequireRegularFile(marker);
        if (new FileInfo(marker).Length != 29 || (File.ReadAllText(marker) is not (MarkerV1 or MarkerV2)) ||
            !Directory.Exists(releases) || IsLink(releases)) throw new IOException("Not an owned managed installation");
    }

    private static bool IsProtected(string root) => File.ReadAllText(Path.Combine(root, Marker)) == MarkerV2;

    private static FileStream OpenLock(string root)
    {
        var path = Path.Combine(root, ".lock");
        if (IsLink(path)) throw new IOException("Managed lock is linked");
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }
    private static FileStream NewFile(string path) => new(path, new FileStreamOptions
    { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite });
    private const int MemfdCloseOnExec = 0x0001, MemfdAllowSealing = 0x0002;
    private const int AddSeals = 1033, GetSeals = 1034, RequiredSeals = 0x000f; // SEAL, SHRINK, GROW, WRITE
    [DllImport("libc", EntryPoint = "memfd_create", SetLastError = true)]
    private static extern int MemfdCreate(string name, uint flags);
    [DllImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static extern int Fcntl(int fd, int command, int argument);
    private static FileStream NewSealableFile()
    {
        var fd = MemfdCreate("pitcrew-fixture", MemfdCloseOnExec | MemfdAllowSealing);
        if (fd < 0) throw new IOException("Cannot allocate sealed package fixture", new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
        var handle = new SafeFileHandle((IntPtr)fd, ownsHandle: true);
        try { return new FileStream(handle, FileAccess.ReadWrite); }
        catch { handle.Dispose(); throw; }
    }
    private static void Seal(FileStream file)
    {
        var fd = checked((int)file.SafeFileHandle.DangerousGetHandle());
        if (Fcntl(fd, AddSeals, RequiredSeals) < 0)
            throw new IOException("Cannot seal package fixture", new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
        var actual = Fcntl(fd, GetSeals, 0);
        if (actual < 0 || (actual & RequiredSeals) != RequiredSeals)
            throw new IOException("Cannot verify package seals", new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
    }
    private static bool IsLink(string path) => new FileInfo(path).LinkTarget != null || new DirectoryInfo(path).LinkTarget != null;
    private static bool PathExists(string path) => File.Exists(path) || Directory.Exists(path) || IsLink(path);
    [DllImport("libc", EntryPoint = "open", SetLastError = true)] private static extern int OpenDirectory(string path, int flags);
    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)] private static extern int Fsync(int fd);
    [DllImport("libc", EntryPoint = "close", SetLastError = true)] private static extern int Close(int fd);
    private static void SyncDirectory(string path)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        SyncingForTest?.Invoke(path);
        var fd = OpenDirectory(path, 0x10000 | 0x80000); // O_DIRECTORY | O_CLOEXEC
        if (fd < 0) throw new IOException("Cannot open directory for sync", new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
        try { if (Fsync(fd) != 0) throw new IOException("Cannot sync directory", new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error())); }
        finally { Close(fd); }
    }
    internal static Action<string>? SyncingForTest;
    internal static Action<string>? RollbackPhaseForTest;
    internal static Action<string>? InstallPhaseForTest;
    private static void RequireRealDirectory(string root)
    {
        if (!Path.IsPathFullyQualified(root) || !Directory.Exists(root)) throw new IOException("Choose an existing absolute directory");
        for (var item = new DirectoryInfo(Path.GetFullPath(root)); item != null; item = item.Parent)
        {
            if (item.LinkTarget != null || LStat(item.FullName, out var stat) != 0 ||
                (stat.Mode & 0xf000) != 0x4000 || (stat.User != 0 && stat.User != EffectiveUser()) || (stat.Mode & 0x12U) != 0)
                throw new IOException("Managed root cannot traverse a linked, shared or untrusted directory");
        }
    }

    // Linux x86-64 stat layout; this fixture is not an installer API for other platforms.
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeStat
    {
        public ulong Device, Inode, HardLinks; public uint Mode, User, Group; public int Padding;
        public ulong RDevice; public long Size, BlockSize, Blocks, ATime, ATimeNs, MTime, MTimeNs, CTime, CTimeNs, Reserved1, Reserved2, Reserved3;
    }
    [DllImport("libc", EntryPoint = "lstat", SetLastError = true)] private static extern int LStat(string path, out NativeStat stat);
    [DllImport("libc", EntryPoint = "geteuid")] private static extern uint EffectiveUser();
    private static void CheckOwnedDirectory(string path, bool privateOnly)
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64 || LStat(path, out var stat) != 0 ||
            (stat.Mode & 0xf000) != 0x4000 || stat.User != EffectiveUser() ||
            (stat.Mode & (privateOnly ? 0x3fU : 0x12U)) != 0) throw new IOException("Managed directory must be owned and private");
    }
    private static void RequireRegularFile(string path)
    {
        if (LStat(path, out var stat) != 0 || (stat.Mode & 0xf000) != 0x8000) throw new IOException("Expected a regular file");
    }
}
