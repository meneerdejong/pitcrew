using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PitCrewSharp.Services.Desktop;

internal static class ArchiveExtractionTests
{
    // Explicitly invoked, pinned, non-redistributable local test archive; no app is started.
    internal static async Task RunRealArchive()
    {
        const string path = "/home/andre/.cache/pitcrew-linux-state-isolation-rS6xsz/package/PitCrew-LOCAL-TEST-DO-NOT-PUBLISH-0.8.6-linux-x64.tar.gz";
        const string expected = "f0b1b92c80c4cceac2012ad63967fad750e4f3d494e1d32afa4ea45bbcdc2fe0";
        using var source = System.IO.File.OpenRead(path);
        if (source.Length != 210893535 || Convert.ToHexStringLower(await SHA256.HashDataAsync(source)) != expected)
            throw new IOException("The designated non-redistributable test package does not match its pinned bytes");
        source.Position = 0;
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pub = signer.ExportSubjectPublicKeyInfo(); var keyId = Convert.ToHexStringLower(SHA256.HashData(pub));
        var keys = new Dictionary<string, byte[]> { [keyId] = pub };
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        var metadata = JsonSerializer.SerializeToUtf8Bytes(new { schema = 1, platform = "linux-x64", version = "0.8.6",
            sha256 = expected, size = source.Length, expires = now.AddMinutes(10).ToUnixTimeSeconds(), keyId });
        var signature = signer.SignData(metadata, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        var offer = LinuxSignedChannelOffer.Verify(metadata, signature, keys, now, new Version(0, 8, 5)) ?? throw new Exception("Invalid synthetic signature");
        var handoffDir = Directory.CreateTempSubdirectory("pitcrew-handoff-csharp-");
        var targetDir = Directory.CreateTempSubdirectory("pitcrew-handoff-csharp-");
        var probeDir = Directory.CreateTempSubdirectory("pitcrew-handoff-csharp-");
        try
        {
            using var root = FixtureRoot.Open(handoffDir.FullName);
            using var target = FixtureRoot.Open(targetDir.FullName);
            using var handoff = await PreparedHandoff.StageAsync(root, offer, source, () => keys, () => now, () => new Version(0, 8, 5), default);
            var ready = await handoff.PublishAsync(callback => callback(), action => { action(); return true; }, () => keys, () => now, () => new Version(0, 8, 5), default);
            using var snapshot = await LinuxSealedUpdatePackage.OpenAsync(root, ready, () => keys, () => now, () => new Version(0, 8, 5), 220_000_000);
            try
            {
                await LinuxReleaseArchiveExtractor.ExtractAsync(snapshot, target, 400_000_000, 1000);
                throw new Exception("Product extractor accepted a marked test package");
            }
            catch (InvalidDataException error) when (error.Message.Contains("non-redistributable", StringComparison.Ordinal))
            { Console.WriteLine("PASS production extraction rejects the non-redistributable test marker"); }
#if DEBUG
            using var probe = FixtureRoot.Open(probeDir.FullName);
            await LinuxReleaseArchiveExtractor.ExtractTestPackageAsync(snapshot, probe, 400_000_000, 1000);
#else
            throw new InvalidOperationException("The marked-package extraction probe exists only in Debug");
#endif
            source.Position = 0;
            using var gzip = new GZipStream(source, CompressionMode.Decompress, leaveOpen: true);
            using var tar = new TarReader(gzip);
            int fileCount = 0, dirCount = 0; TarEntry? entry;
            while ((entry = tar.GetNextEntry()) != null)
            {
                var name = entry.Name.TrimEnd('/');
                if (entry.EntryType == TarEntryType.Directory) { dirCount++; continue; }
                if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile) || entry.DataStream == null)
                    throw new InvalidDataException("Unexpected test archive type");
                using var staged = System.IO.File.OpenRead(Path.Combine(probeDir.FullName, name));
                if (staged.Length != entry.Length || !SHA256.HashData(staged).SequenceEqual(SHA256.HashData(entry.DataStream)))
                    throw new InvalidDataException("Extracted test file differs: " + name);
                fileCount++;
            }
            if (Directory.EnumerateFiles(probeDir.FullName, "*", SearchOption.AllDirectories).Count() != fileCount)
                throw new IOException("Unexpected extracted test files");
            Console.WriteLine($"PASS DEBUG-ONLY probe extracted pinned non-redistributable archive: {fileCount} files and {dirCount} directories; all file hashes match");
            Console.WriteLine("Synthetic in-memory key only; no application, network, release key or existing installation used.");
        }
        finally { probeDir.Delete(recursive: true); targetDir.Delete(recursive: true); handoffDir.Delete(recursive: true); }
    }

    internal static async Task<int> Run(string? fsyncProbeTarget = null)
    {
        int passed = 0;
        void Check(bool condition, string name)
        { if (!condition) throw new Exception("FAIL " + name); Console.WriteLine("PASS " + name); passed++; }
        async Task Refused(Func<Task> action, string name)
        {
            try { await action(); }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or OperationCanceledException or ArgumentException or BadImageFormatException)
            { Check(true, name); return; }
            throw new Exception("Accepted: " + name);
        }
        var scratch = Directory.CreateTempSubdirectory("pitcrew-handoff-csharp-");
        var stages = new List<DirectoryInfo>();
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] pub = signer.ExportSubjectPublicKeyInfo();
        string id = Convert.ToHexStringLower(SHA256.HashData(pub));
        var keys = new Dictionary<string, byte[]> { [id] = pub };
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        using var root = FixtureRoot.Open(scratch.FullName);
        DirectoryInfo StageDir()
        { var dir = Directory.CreateTempSubdirectory("pitcrew-handoff-csharp-"); stages.Add(dir); return dir; }

        byte[] MakeArchive(Action<TarWriter>? extra = null, string version = "0.0.1", bool badElf = false,
            bool includeAssembly = true, bool omitRequired = false, bool emptyRuntime = false)
        {
            using var bytes = new MemoryStream();
            using (var gzip = new GZipStream(bytes, CompressionLevel.Fastest, leaveOpen: true))
            using (var tar = new TarWriter(gzip))
            {
                tar.WriteEntry(new UstarTarEntry(TarEntryType.Directory, "PitCrew/") { Mode = (UnixFileMode)0x1c0 });
                void File(string name, byte[] content, bool executable = false)
                {
                    using var input = new MemoryStream(content, writable: false);
                    tar.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, "PitCrew/" + name)
                    { DataStream = input, Mode = (UnixFileMode)(executable ? 0x1c0 : 0x180) });
                }
                File("release-manifest.json", Encoding.UTF8.GetBytes($"{{\"schema\":1,\"platform\":\"linux-x64\",\"version\":\"{version}\"}}"));
                File("pitcrew", Encoding.UTF8.GetBytes("#!/bin/sh\nexit 0\n"), executable: true);
                var elf = new byte[20]; if (!badElf) { elf[0] = 0x7f; elf[1] = 0x45; elf[2] = 0x4c; elf[3] = 0x46; elf[4] = 2; elf[5] = 1; elf[6] = 1; elf[18] = 0x3e; }
                File("PitCrew.Linux", elf, executable: true);
                if (includeAssembly) File("PitCrew.Linux.dll", System.IO.File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "archive-baseline-fixture.dll")));
                File("PitCrew.Linux.deps.json", "{}"u8.ToArray());
                File("PitCrew.Linux.runtimeconfig.json", "{}"u8.ToArray());
                File("libcoreclr.so", [1]);
                if (!omitRequired) File("libhostpolicy.so", emptyRuntime ? [] : [2]);
                extra?.Invoke(tar);
            }
            return bytes.ToArray();
        }
        async Task<LinuxSealedUpdatePackage> Seal(byte[] bytes)
        {
            var metadata = JsonSerializer.SerializeToUtf8Bytes(new { schema = 1, platform = "linux-x64", version = "0.0.1",
                sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)), size = bytes.Length, expires = now.AddMinutes(5).ToUnixTimeSeconds(), keyId = id });
            var signature = signer.SignData(metadata, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            var offer = LinuxSignedChannelOffer.Verify(metadata, signature, keys, now, new Version(0, 0, 0)) ?? throw new Exception("bad fixture signature");
            using var source = new MemoryStream(bytes, writable: false);
            using var handoff = await PreparedHandoff.StageAsync(root, offer, source, () => keys, () => now, () => new Version(0, 0, 0), default);
            var ready = await handoff.PublishAsync(callback => callback(), action => { action(); return true; }, () => keys, () => now, () => new Version(0, 0, 0), default);
            return await LinuxSealedUpdatePackage.OpenAsync(root, ready, () => keys, () => now, () => new Version(0, 0, 0), bytes.Length);
        }
        async Task Extract(byte[] bytes, DirectoryInfo dir, long budget = 8 * 1024 * 1024, int entries = 100)
        {
            using var sealedPackage = await Seal(bytes);
            using var target = FixtureRoot.Open(dir.FullName);
            await LinuxReleaseArchiveExtractor.ExtractAsync(sealedPackage, target, budget, entries);
        }
        try
        {
            var archive = MakeArchive();
            if (fsyncProbeTarget != null)
            {
                var target = new DirectoryInfo(fsyncProbeTarget);
                stages.Add(target);
                await Refused(() => Extract(archive, target), "actual extractor refuses injected file fsync failure");
                Check(System.IO.File.Exists(Path.Combine(target.FullName, "PitCrew", "release-manifest.json")),
                    "failed extractor leaves its incomplete staging for inspection");
                return passed;
            }
            using (var sealedPackage = await Seal(archive))
            using (var independent = sealedPackage.OpenForExtraction())
            {
                var originalHandle = ((FileStream)sealedPackage.Package).SafeFileHandle;
                var independentHandle = independent.SafeFileHandle;
                Check(SnapshotSealTest.Seek(originalHandle, 7, 0) == 7 && SnapshotSealTest.Seek(independentHandle, 0, 1) == 0,
                    "extractor reader has an independent kernel file offset");
                var dir = StageDir(); using var target = FixtureRoot.Open(dir.FullName);
                await LinuxReleaseArchiveExtractor.ExtractAsync(sealedPackage, target, 8 * 1024 * 1024, 100);
                var installed = Path.Combine(dir.FullName, "PitCrew");
                Check(System.IO.File.ReadAllBytes(Path.Combine(installed, "PitCrew.Linux.dll")).SequenceEqual(System.IO.File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "archive-baseline-fixture.dll"))),
                    "signed sealed archive extracts the exact validated application assembly");
                Check(System.IO.File.GetUnixFileMode(Path.Combine(installed, "PitCrew.Linux")) == (UnixFileMode)0x1c0 &&
                    System.IO.File.GetUnixFileMode(Path.Combine(installed, "PitCrew.Linux.dll")) == (UnixFileMode)0x180,
                    "extraction restricts executables to 0700 and ordinary files to 0600");
            }
            var occupied = StageDir(); var sentinel = Path.Combine(occupied.FullName, "sentinel"); System.IO.File.WriteAllText(sentinel, "keep");
            await Refused(() => Extract(archive, occupied), "nonempty target is rejected");
            Check(System.IO.File.ReadAllText(sentinel) == "keep", "nonempty target content is preserved");
            await Refused(() => Extract(archive, StageDir(), budget: 100), "expanded size budget is enforced");
            await Refused(() => Extract(archive, StageDir(), entries: 2), "archive entry budget is enforced");
            await Refused(() => Extract(MakeArchive(version: "0.0.2"), StageDir()), "signed archive with mismatched manifest is rejected");
            await Refused(() => Extract(MakeArchive(badElf: true), StageDir()), "invalid executable architecture is rejected");
            await Refused(() => Extract(MakeArchive(includeAssembly: false), StageDir()), "missing app assembly is rejected");
            await Refused(() => Extract(MakeArchive(omitRequired: true), StageDir()), "missing required runtime library is rejected");
            await Refused(() => Extract(MakeArchive(emptyRuntime: true), StageDir()), "empty required runtime library is rejected");
            await Refused(() => Extract(MakeArchive(tar => { using var body = new MemoryStream([1]); tar.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, "PitCrew/../escape") { DataStream = body }); }), StageDir()), "archive traversal is rejected");
            await Refused(() => Extract(MakeArchive(tar => tar.WriteEntry(new UstarTarEntry(TarEntryType.SymbolicLink, "PitCrew/link") { LinkName = "/etc/passwd" })), StageDir()), "archive symlink is rejected");
            await Refused(() => Extract(MakeArchive(tar => { using var body = new MemoryStream([1]); tar.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, "PitCrew/pitcrew") { DataStream = body }); }), StageDir()), "duplicate archive entry is rejected");
            await Refused(() => Extract(MakeArchive(tar => { using var body = new MemoryStream([1]); tar.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, "PitCrew/missing-parent/file") { DataStream = body }); }), StageDir()), "archive child without explicit preceding parent is rejected");
            await Refused(() => Extract(MakeArchive(tar => { using var body = new MemoryStream([1]); tar.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, "PitCrew/non-redistributable-test-package.txt") { DataStream = body }); }), StageDir()), "marked test package is rejected regardless of marker casing");
            foreach (char type in new[] { 'x', 'g', 'L', 'K' })
                Check(await ArchiveHeaderTests.RunBombChildProcess(type), $"oversized {type} metadata header is rejected in a 128 MiB child before allocation");
            foreach (int missing in new[] { 1, 4, 8 })
                await Refused(() => Extract(archive[..^missing], StageDir()), $"gzip missing {missing} trailer bytes is rejected");
            var badCrc = archive.ToArray(); badCrc[^8] ^= 1;
            await Refused(() => Extract(badCrc, StageDir()), "gzip with changed CRC is rejected");
            await Refused(() => Extract([.. archive, 0x42], StageDir()), "gzip trailing bytes are rejected");
            await Refused(() => Extract([.. archive, .. archive], StageDir()), "concatenated gzip members are rejected");
            var tarBytes = ArchiveHeaderTests.Inflate(archive);
            var oneEnd = tarBytes[..^512];
            await Refused(() => Extract(ArchiveHeaderTests.Deflate(oneEnd), StageDir()), "tar missing the second zero end block is rejected");
            var badTail = tarBytes.ToArray(); badTail[^1] = 1;
            await Refused(() => Extract(ArchiveHeaderTests.Deflate(badTail), StageDir()), "nonzero data after tar terminator is rejected");
            var badChecksum = tarBytes.ToArray(); Array.Fill(badChecksum, (byte)'0', 148, 7); badChecksum[155] = 0;
            await Refused(() => Extract(ArchiveHeaderTests.Deflate(badChecksum), StageDir()), "nonempty header with zero checksum is rejected");
            var embeddedNul = tarBytes.ToArray(); embeddedNul[124] = (byte)'0'; embeddedNul[125] = 0; embeddedNul[126] = (byte)'1'; ArchiveHeaderTests.Checksum(embeddedNul);
            await Refused(() => Extract(ArchiveHeaderTests.Deflate(embeddedNul), StageDir()), "embedded NUL followed by numeric junk in size is rejected");
            var binarySize = tarBytes.ToArray(); binarySize[124] = 0x80; Array.Fill(binarySize, (byte)0, 125, 11); ArchiveHeaderTests.Checksum(binarySize);
            await Refused(() => Extract(ArchiveHeaderTests.Deflate(binarySize), StageDir()), "base-256 tar size is rejected");
            var badMagic = tarBytes.ToArray(); badMagic[257] = (byte)'x'; ArchiveHeaderTests.Checksum(badMagic);
            await Refused(() => Extract(ArchiveHeaderTests.Deflate(badMagic), StageDir()), "unknown tar magic is rejected");
            var badUtf8 = tarBytes.ToArray(); badUtf8[0] = 0xff; ArchiveHeaderTests.Checksum(badUtf8);
            await Refused(() => Extract(ArchiveHeaderTests.Deflate(badUtf8), StageDir()), "invalid UTF-8 in tar name is rejected");
            var badPrefix = tarBytes.ToArray(); badPrefix[345] = 0xff; ArchiveHeaderTests.Checksum(badPrefix);
            await Refused(() => Extract(ArchiveHeaderTests.Deflate(badPrefix), StageDir()), "invalid UTF-8 in ustar prefix is rejected");
            var slashFile = tarBytes.ToArray();
            Array.Clear(slashFile, 512, 100); Encoding.UTF8.GetBytes("PitCrew/release-manifest.json/").CopyTo(slashFile, 512);
            ArchiveHeaderTests.Checksum(slashFile, 512);
            await Refused(() => Extract(ArchiveHeaderTests.Deflate(slashFile), StageDir()), "regular file name ending in slash is rejected");
            var badPadding = tarBytes.ToArray();
            int manifestSize = Convert.ToInt32(Encoding.ASCII.GetString(badPadding, 512 + 124, 11).TrimEnd('\0', ' '), 8);
            badPadding[1024 + manifestSize] = 1;
            await Refused(() => Extract(ArchiveHeaderTests.Deflate(badPadding), StageDir()), "nonzero tar entry padding is rejected");
        }
        finally
        {
            foreach (var stage in stages) stage.Delete(recursive: true);
            scratch.Delete(recursive: true);
        }
        return passed;
    }
}
