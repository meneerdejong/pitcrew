using System.Formats.Tar;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.Json;

namespace PitCrewSharp.Services.Desktop;

/// <summary>Common bounded tar policy for the offline signer and a future managed installer.</summary>
internal static class LinuxReleaseArchivePolicy
{
    internal const long MaximumExpanded = 4L * 1024 * 1024 * 1024;
    internal const long MaximumFile = 1024L * 1024 * 1024;
    internal const int MaximumEntries = 100000;
    internal const int MaximumIdentityFile = 32 * 1024 * 1024;
    private static readonly string[] RequiredFiles = ["pitcrew", "PitCrew.Linux", "PitCrew.Linux.dll", "PitCrew.Linux.deps.json",
        "PitCrew.Linux.runtimeconfig.json", "libcoreclr.so", "libhostpolicy.so", "release-manifest.json"];

    internal static void Process(Stream source, string version, long expandedBudget, int entryBudget,
        Action<TarEntry, string, Stream?> process, bool rejectTestMarker, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(source); ArgumentNullException.ThrowIfNull(version); ArgumentNullException.ThrowIfNull(process);
        if (expandedBudget is <= 0 or > MaximumExpanded || entryBudget is <= 0 or > MaximumEntries)
            throw new ArgumentOutOfRangeException(nameof(expandedBudget));
        using var gzip = new LinuxStrictGzipStream(source);
        using var limited = new LimitedReadStream(gzip, checked(expandedBudget + 256L * 1024 * 1024), token);
        // TarReader allocates PAX/GNU-longname payloads from the declared size before reading
        // them. Reject such headers before exposing even one header byte to TarReader.
        using var guarded = new PlainTarHeaderStream(limited);
        using var tar = new TarReader(guarded, leaveOpen: true);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var directories = new HashSet<string>(StringComparer.Ordinal);
        var required = new HashSet<string>(StringComparer.Ordinal);
        long expanded = 0; int count = 0; bool manifest = false; TarEntry? entry;
        while ((entry = tar.GetNextEntry()) != null)
        {
            token.ThrowIfCancellationRequested();
            if (++count > entryBudget || entry.Length < 0 || entry.Length > MaximumFile || expanded > expandedBudget - entry.Length)
                throw new InvalidDataException("Archive expansion exceeds its budget");
            expanded += entry.Length;
            if (entry.EntryType is not (TarEntryType.Directory or TarEntryType.RegularFile or TarEntryType.V7RegularFile) ||
                ((int)entry.Mode & 0xe00) != 0)
                throw new InvalidDataException("Archive links, special files and special permission bits are forbidden");
            var name = entry.Name.TrimEnd('/');
            var parts = name.Split('/');
            if (parts.Length is 0 or > 64 || parts[0] != "PitCrew" || name.Length > 4096 ||
                parts.Any(part => part.Length == 0 || part is "." or ".." || part.Contains('\\') ||
                    part.Any(char.IsControl) || Encoding.UTF8.GetByteCount(part) > 255) || !seen.Add(name))
                throw new InvalidDataException("Invalid or duplicate archive path");
            if (name == "PitCrew")
            {
                if (entry.EntryType != TarEntryType.Directory) throw new InvalidDataException("Package root must be a directory");
            }
            else if (!directories.Contains(name[..name.LastIndexOf('/')]))
                throw new InvalidDataException("Archive parent directory must precede its contents");
            if (entry.EntryType == TarEntryType.Directory) directories.Add(name);
            if (rejectTestMarker && string.Equals(name, "PitCrew/NON-REDISTRIBUTABLE-TEST-PACKAGE.txt", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("A non-redistributable test package is not accepted");
            if (parts.Length == 2 && RequiredFiles.Contains(parts[1], StringComparer.Ordinal))
            {
                if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile) || entry.Length <= 0)
                    throw new InvalidDataException("Required release entry must be a nonempty ordinary file");
                if (parts[1] is "pitcrew" or "PitCrew.Linux" &&
                    (entry.Mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) == 0)
                    throw new InvalidDataException("Required launcher is not executable");
                required.Add(parts[1]);
            }
            if (name == "PitCrew/release-manifest.json")
            {
                if (manifest || entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile) ||
                    entry.Length is <= 0 or > 4096 || entry.DataStream == null)
                    throw new InvalidDataException("Invalid release manifest");
                using var data = new MemoryStream();
                entry.DataStream.CopyTo(data);
                if (data.Length != entry.Length) throw new InvalidDataException("Incomplete release manifest");
                var bytes = data.ToArray();
                using var document = JsonDocument.Parse(bytes); var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 3 ||
                    root.EnumerateObject().Select(x => x.Name).Distinct(StringComparer.Ordinal).Count() != 3 ||
                    !root.TryGetProperty("schema", out var schema) || schema.ValueKind != JsonValueKind.Number ||
                    !schema.TryGetInt32(out int value) || value != 1 ||
                    !root.TryGetProperty("platform", out var platform) || platform.ValueKind != JsonValueKind.String || platform.GetString() != "linux-x64" ||
                    !root.TryGetProperty("version", out var actualVersion) || actualVersion.ValueKind != JsonValueKind.String || actualVersion.GetString() != version)
                    throw new InvalidDataException("Release manifest does not match version and platform");
                manifest = true;
                using var manifestStream = new MemoryStream(bytes, writable: false);
                process(entry, name, manifestStream);
            }
            else if (name is "PitCrew/PitCrew.Linux" or "PitCrew/PitCrew.Linux.dll")
            {
                if (entry.Length is <= 0 or > MaximumIdentityFile || entry.DataStream == null)
                    throw new InvalidDataException("Executable identity file exceeds its separate memory limit");
                using var file = new MemoryStream((int)entry.Length);
                entry.DataStream.CopyTo(file);
                if (file.Length != entry.Length) throw new InvalidDataException("Executable identity file is incomplete");
                file.Position = 0;
                if (name == "PitCrew/PitCrew.Linux") CheckElf(file);
                else CheckAssembly(file, version);
                file.Position = 0;
                process(entry, name, file);
            }
            else process(entry, name, entry.DataStream);
        }
        if (!manifest) throw new InvalidDataException("Release manifest is missing");
        if (!required.SetEquals(RequiredFiles)) throw new InvalidDataException("Release package is missing required files");
        // Read the complete gzip stream so corrupt trailers cannot be hidden after the tar terminator.
        var buffer = new byte[81920];
        while (guarded.Read(buffer, 0, buffer.Length) != 0) { }
        guarded.CheckComplete();
        token.ThrowIfCancellationRequested();
    }

    /// <summary>
    /// Only plain regular-file and directory records are supported, in exact GNU or ustar headers.
    /// PAX, GNU long-name/link and all special records are rejected before .NET sees their header.
    /// Base-256 sizes are rejected; release payloads use ordinary octal sizes well below 1 GiB.
    /// Read preserves 512-byte header/body boundaries even when the consumer requests other sizes.
    /// </summary>
    private sealed class PlainTarHeaderStream(Stream inner) : Stream
    {
        private readonly byte[] header = new byte[512];
        private int headerOffset = 512;
        private long remainingBody;
        private int remainingPadding;
        private bool afterTerminator;
        private long tailBytes;

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            if (buffer.Length == 0) return 0;
            if (headerOffset < 512)
            {
                int count = Math.Min(buffer.Length, 512 - headerOffset);
                header.AsSpan(headerOffset, count).CopyTo(buffer);
                headerOffset += count;
                return count;
            }
            if (afterTerminator)
            {
                int count = inner.Read(buffer);
                if (buffer[..count].IndexOfAnyExcept((byte)0) >= 0) throw new InvalidDataException("Nonzero data follows the tar terminator");
                tailBytes += count;
                return count;
            }
            if (remainingBody > 0)
            {
                int count = (int)Math.Min(buffer.Length, remainingBody);
                int read = inner.Read(buffer[..count]);
                if (read == 0) throw new EndOfStreamException("Truncated tar entry");
                remainingBody -= read;
                return read;
            }
            if (remainingPadding > 0)
            {
                int count = Math.Min(buffer.Length, remainingPadding);
                int read = inner.Read(buffer[..count]);
                if (read == 0) throw new EndOfStreamException("Truncated tar padding");
                if (buffer[..read].IndexOfAnyExcept((byte)0) >= 0) throw new InvalidDataException("Nonzero tar padding is forbidden");
                remainingPadding -= read;
                return read;
            }
            int filled = 0;
            while (filled < header.Length)
            {
                int read = inner.Read(header.AsSpan(filled));
                if (read == 0)
                {
                    if (filled == 0) return 0;
                    throw new EndOfStreamException("Truncated tar header");
                }
                filled += read;
            }
            if (header.All(value => value == 0)) afterTerminator = true;
            else
            {
                long checksum = ParseOctalSize(header.AsSpan(148, 8));
                long sum = 0;
                for (int i = 0; i < header.Length; i++) sum += i is >= 148 and < 156 ? 32 : header[i];
                if (checksum == 0 || checksum != sum) throw new InvalidDataException("Tar header checksum is invalid");
                bool ustar = header.AsSpan(257, 6).SequenceEqual("ustar\0"u8) && header.AsSpan(263, 2).SequenceEqual("00"u8);
                bool gnu = header.AsSpan(257, 6).SequenceEqual("ustar "u8) && header.AsSpan(263, 2).SequenceEqual(" \0"u8);
                if (!ustar && !gnu) throw new InvalidDataException("Unsupported tar magic or version");
                byte type = header[156];
                if (type is not (0 or (byte)'0' or (byte)'5'))
                    throw new InvalidDataException("Only plain tar files and directories are supported");
                string name = StrictUtf8Field(header.AsSpan(0, 100));
                if (name.Length == 0 || (type is 0 or (byte)'0' && name.EndsWith('/')))
                    throw new InvalidDataException("Invalid tar name for entry type");
                if (ustar) _ = StrictUtf8Field(header.AsSpan(345, 155));
                long size = ParseOctalSize(header.AsSpan(124, 12));
                if (size > MaximumFile || (type == (byte)'5' && size != 0))
                    throw new InvalidDataException("Tar header size exceeds the supported limit");
                remainingBody = size;
                remainingPadding = (int)((512 - size % 512) % 512);
            }
            headerOffset = 0;
            return Read(buffer);
        }
        internal void CheckComplete()
        {
            if (!afterTerminator || tailBytes < 512 || tailBytes % 512 != 0)
                throw new InvalidDataException("Tar archive is missing its two complete zero end blocks");
        }
        private static long ParseOctalSize(ReadOnlySpan<byte> field)
        {
            int index = 0;
            while (index < field.Length && field[index] == (byte)' ') index++;
            long size = 0; bool digits = false;
            while (index < field.Length && field[index] is >= (byte)'0' and <= (byte)'7')
            { digits = true; size = checked(size * 8 + field[index++] - (byte)'0'); }
            while (index < field.Length && (field[index] == 0 || field[index] == (byte)' ')) index++;
            if (!digits || index != field.Length) throw new InvalidDataException("Unsupported tar size encoding");
            return size;
        }
        private static string StrictUtf8Field(ReadOnlySpan<byte> field)
        {
            int end = field.IndexOf((byte)0);
            if (end >= 0)
            {
                if (field[(end + 1)..].IndexOfAnyExcept((byte)0) >= 0)
                    throw new InvalidDataException("Nonzero bytes follow tar field terminator");
                field = field[..end];
            }
            try { return new UTF8Encoding(false, true).GetString(field); }
            catch (DecoderFallbackException error) { throw new InvalidDataException("Tar name is not valid UTF-8", error); }
        }
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException(); public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { } public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException(); public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
    }

    private static void CheckElf(Stream file)
    {
        Span<byte> bytes = stackalloc byte[20]; file.ReadExactly(bytes);
        if (!bytes[..7].SequenceEqual(new byte[] { 0x7f, (byte)'E', (byte)'L', (byte)'F', 2, 1, 1 }) || bytes[18] != 0x3e || bytes[19] != 0)
            throw new InvalidDataException("App host is not Linux x86-64 ELF");
    }
    private static void CheckAssembly(Stream file, string releaseVersion)
    {
        using var image = new PEReader(file, PEStreamOptions.LeaveOpen);
        if (!image.HasMetadata) throw new InvalidDataException("App assembly has no metadata");
        var metadata = image.GetMetadataReader();
        if (!metadata.IsAssembly) throw new InvalidDataException("App file is not an assembly");
        var assembly = metadata.GetAssemblyDefinition(); var version = assembly.Version;
        if (metadata.GetString(assembly.Name) != "PitCrew.Linux" || $"{version.Major}.{version.Minor}.{version.Build}" != releaseVersion)
            throw new InvalidDataException("App assembly does not match release version");
    }

    private sealed class LimitedReadStream(Stream inner, long maximum, CancellationToken token) : Stream
    {
        private long count;
        public override int Read(byte[] buffer, int offset, int length) => Read(buffer.AsSpan(offset, length));
        public override int Read(Span<byte> buffer)
        {
            token.ThrowIfCancellationRequested();
            var permitted = (int)Math.Min(buffer.Length, Math.Max(0, maximum + 1 - count));
            if (permitted == 0 && buffer.Length > 0) throw new InvalidDataException("Archive decompression exceeds its budget");
            int read = inner.Read(buffer[..permitted]); count += read;
            if (count > maximum) throw new InvalidDataException("Archive decompression exceeds its budget");
            token.ThrowIfCancellationRequested();
            return read;
        }
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException(); public override long Position { get => count; set => throw new NotSupportedException(); }
        public override void Flush() { } public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException(); public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
    }
}
