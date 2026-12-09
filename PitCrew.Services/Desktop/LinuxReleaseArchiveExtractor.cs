using System.Formats.Tar;

namespace PitCrewSharp.Services.Desktop;

/// <summary>
/// Extracts an already authenticated sealed release into a caller-owned, empty private staging
/// root. This does not publish, run, clean up or authorize installation. Caller must hold an
/// interprocess staging/install lock, establish safe ancestry and filesystem/ACL policy, reserve
/// resources, revalidate trust and antirollback at publication and recover incomplete staging.
/// The staging filesystem must implement openat2, no-follow and fsync semantics correctly.
/// No protection is provided against hostile processes with the same UID or privileged actors.
/// </summary>
internal static class LinuxReleaseArchiveExtractor
{
    public static Task ExtractAsync(LinuxSealedUpdatePackage package, NativeStore.Root staging,
        long expandedBudget, int entryBudget, CancellationToken token = default) =>
        ExtractCore(package, staging, expandedBudget, entryBudget, rejectTestMarker: true, token);

#if DEBUG
    // Internal Debug-only probe for the explicitly non-redistributable local test package.
    // Release builds have no such entry point; it never publishes or runs extracted content.
    internal static Task ExtractTestPackageAsync(LinuxSealedUpdatePackage package, NativeStore.Root staging,
        long expandedBudget, int entryBudget, CancellationToken token = default) =>
        ExtractCore(package, staging, expandedBudget, entryBudget, rejectTestMarker: false, token);
#endif

    private static Task ExtractCore(LinuxSealedUpdatePackage package, NativeStore.Root staging,
        long expandedBudget, int entryBudget, bool rejectTestMarker, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(package); ArgumentNullException.ThrowIfNull(staging);
        if (expandedBudget is <= 0 or > LinuxReleaseArchivePolicy.MaximumExpanded ||
            entryBudget is <= 0 or > LinuxReleaseArchivePolicy.MaximumEntries)
            throw new ArgumentOutOfRangeException(nameof(expandedBudget));
        return Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            using var root = staging.OpenExtractionRoot();
            if (root.ListNames().Count != 0) throw new IOException("Extraction staging root must be empty");
            using var input = package.OpenForExtraction();
            LinuxReleaseArchivePolicy.Process(input, package.Release.Version.ToString(3), expandedBudget, entryBudget,
                (entry, path, data) =>
                {
                    token.ThrowIfCancellationRequested();
                    var parts = path.Split('/');
                    using var parent = OpenParent(root, parts);
                    string name = parts[^1];
                    if (entry.EntryType == TarEntryType.Directory)
                    {
                        using var created = parent.CreateExtractionChild(name);
                        created.Sync(); parent.Sync();
                        return;
                    }
                    if (data == null && entry.Length != 0) throw new InvalidDataException("Archive file contents are missing");
                    using var file = parent.CreateExtractionFile(name);
                    var buffer = new byte[81920]; long total = 0;
                    if (data != null)
                    {
                        int read;
                        while ((read = data.Read(buffer, 0, buffer.Length)) != 0)
                        {
                            token.ThrowIfCancellationRequested();
                            total += read;
                            if (total > entry.Length) throw new InvalidDataException("Archive file exceeds declared length");
                            file.Write(buffer, 0, read);
                        }
                    }
                    if (total != entry.Length) throw new InvalidDataException("Archive file is incomplete");
                    bool executable = (entry.Mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
                    if (executable) NativeStore.Directory.MakeExtractionFileExecutable(file);
                    NativeStore.Root.SyncFileChecked(file);
                    parent.Sync();
                }, rejectTestMarker, token);
            token.ThrowIfCancellationRequested();
            root.Sync();
        }, CancellationToken.None);
    }

    private static NativeStore.Directory OpenParent(NativeStore.Directory root, string[] parts)
    {
        var current = NativeStore.Directory.DuplicatePrivate(root.Handle);
        try
        {
            for (int index = 0; index < parts.Length - 1; index++)
            {
                var next = current.OpenExtractionChild(parts[index]);
                current.Dispose(); current = next;
            }
            return current;
        }
        catch { current.Dispose(); throw; }
    }
}
