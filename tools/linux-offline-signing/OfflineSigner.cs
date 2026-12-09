using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using PitCrewSharp.Services.Desktop;

namespace PitCrewOfflineSigning;

internal sealed class OfflineSignerPublicationUncertainException(Exception inner)
    : IOException("A READY marker may exist but its durability is uncertain; inspect the destination", inner);

[SupportedOSPlatform("linux")]
internal static class OfflineSigner
{
    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode PrivateDirectory = PrivateFile | UnixFileMode.UserExecute;
    private static readonly Regex VersionPattern = new(@"\A(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\z", RegexOptions.CultureInvariant);
    [StructLayout(LayoutKind.Sequential)] private struct NativeStat
    {
        public ulong Device, Inode, HardLinks; public uint Mode, User, Group; public int Padding;
        public ulong RDevice; public long Size, BlockSize, Blocks, ATime, ATimeNs, MTime, MTimeNs, CTime, CTimeNs, Reserved1, Reserved2, Reserved3;
    }
    [DllImport("libc", EntryPoint = "mkdir", SetLastError = true)] private static extern int Mkdir(string path, uint mode);
    [DllImport("libc", EntryPoint = "lstat", SetLastError = true)] private static extern int LStat(string path, out NativeStat stat);
    [DllImport("libc", EntryPoint = "geteuid")] private static extern uint EffectiveUser();
    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int OpenDirectory([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
    [DllImport("libc", EntryPoint = "fstat", SetLastError = true)] private static extern int FStat(SafeFileHandle handle, out NativeStat stat);
    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)] private static extern int FSync(SafeFileHandle handle);
    private static NativeStat RegularFile(string path)
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64 || LStat(path, out var stat) != 0 || (stat.Mode & 0xf000) != 0x8000)
            throw new IOException("Expected a regular file on Linux x86-64.");
        return stat;
    }

    private static string PrepareNewDirectory(string path, bool excludeGit)
    {
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64) throw new PlatformNotSupportedException("Linux x86-64 is required.");
        var full = Path.GetFullPath(path);
        var parent = new DirectoryInfo(Path.GetDirectoryName(full) ?? throw new ArgumentException("A parent directory is required."));
        if (!parent.Exists || LStat(parent.FullName, out var parentStat) != 0 || (parentStat.Mode & 0xf000) != 0x4000 || parentStat.User != EffectiveUser() || (File.GetUnixFileMode(parent.FullName) & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) != 0)
            throw new IOException("The parent must be an existing private directory.");
        for (var d = parent; d != null; d = d.Parent)
        {
            if (d.LinkTarget != null || (d.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Linked parent paths are not allowed.");
            if (excludeGit && (Directory.Exists(Path.Combine(d.FullName, ".git")) || File.Exists(Path.Combine(d.FullName, ".git"))))
                throw new IOException("Private keys may not be created inside a Git checkout.");
        }
        if (Mkdir(full, 448) != 0) throw new IOException("The destination could not be created exclusively.");
        // Failure leaves the newly created directory for inspection; never delete it implicitly.
        SyncDirectory(parent.FullName);
        return full;
    }
    private static void SyncDirectory(string path)
    {
        if (LStat(path, out var named) != 0 || (named.Mode & 0xf000) != 0x4000 || named.User != EffectiveUser() || (named.Mode & 0x3f) != 0)
            throw new IOException("The directory to sync must be private, owned and not a link.");
        int fd = OpenDirectory(path, 0x10000 | 0x20000 | 0x80000); // DIRECTORY | NOFOLLOW | CLOEXEC
        if (fd < 0) throw new IOException("Cannot open directory for sync");
        using var handle = new SafeFileHandle((IntPtr)fd, true);
        if (FStat(handle, out var opened) != 0 || opened.Device != named.Device || opened.Inode != named.Inode ||
            (opened.Mode & 0xf000) != 0x4000 || opened.User != EffectiveUser() || (opened.Mode & 0x3f) != 0)
            throw new IOException("Directory changed before sync");
        if (FSync(handle) != 0) throw new IOException("Directory sync failed");
    }
    private static void PublishReady(string directory, ReadOnlySpan<byte> contents)
    {
        // Make the already-fsynced file names durable before creating the completion marker.
        SyncDirectory(directory);
        try { WriteNew(Path.Combine(directory, "READY"), contents); SyncDirectory(directory); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { throw new OfflineSignerPublicationUncertainException(error); }
    }
    private static FileStream NewFile(string path) => new(path, new FileStreamOptions
    { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, UnixCreateMode = PrivateFile });
    private static void WriteNew(string path, ReadOnlySpan<byte> bytes)
    { using var output = NewFile(path); output.Write(bytes); SyncFile(output); }
    private static void SyncFile(FileStream file)
    {
        LinuxDurability.FlushFile(file);
    }

    internal static string CreateEncryptedKey(string destination, ReadOnlySpan<char> password)
    {
        if (password.Length < 16) throw new ArgumentException("Passphrase must be at least 16 characters.");
        var directory = PrepareNewDirectory(destination, excludeGit: true);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var encrypted = key.ExportEncryptedPkcs8PrivateKey(password, new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 600_000));
        try
        {
            var pem = Encoding.ASCII.GetBytes(PemEncoding.WriteString("ENCRYPTED PRIVATE KEY", encrypted));
            try { WriteNew(Path.Combine(directory, "private-key.pem"), pem); } finally { CryptographicOperations.ZeroMemory(pem); }
        }
        finally { CryptographicOperations.ZeroMemory(encrypted); }
        var publicKey = key.ExportSubjectPublicKeyInfo();
        WriteNew(Path.Combine(directory, "public-key.spki.der"), publicKey);
        var keyId = Convert.ToHexStringLower(SHA256.HashData(publicKey));
        WriteNew(Path.Combine(directory, "key-id.txt"), Encoding.ASCII.GetBytes(keyId + "\n"));
        PublishReady(directory, "encrypted-key-v1\n"u8);
        return keyId;
    }
    private static ECDsa ReadEncryptedKey(string path, ReadOnlySpan<char> password)
    {
        var info = new FileInfo(Path.GetFullPath(path));
        var stat = RegularFile(info.FullName);
        var parent = new DirectoryInfo(info.DirectoryName ?? throw new IOException("Key parent is missing."));
        if (LStat(parent.FullName, out var parentStat) != 0 || parentStat.User != EffectiveUser() ||
            (parentStat.Mode & 0xf000) != 0x4000 || (parentStat.Mode & 0x3f) != 0) throw new IOException("The key directory must be private and owned.");
        for (var directory = parent; directory != null; directory = directory.Parent)
            if (directory.LinkTarget != null || (directory.Attributes & FileAttributes.ReparsePoint) != 0 ||
                Directory.Exists(Path.Combine(directory.FullName, ".git")) || File.Exists(Path.Combine(directory.FullName, ".git")))
                throw new IOException("Key paths may not traverse symlinks or a Git checkout.");
        if (stat.User != EffectiveUser() || info.LinkTarget != null || !info.Exists || info.Length is <= 0 or > 32768 ||
            (File.GetUnixFileMode(info.FullName) & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) != 0)
            throw new IOException("The encrypted private key must be a private regular file.");
        var bytes = File.ReadAllBytes(info.FullName);
        try
        {
            var text = Encoding.ASCII.GetString(bytes);
            if (!text.StartsWith("-----BEGIN ENCRYPTED PRIVATE KEY-----", StringComparison.Ordinal)) throw new CryptographicException("An encrypted PKCS#8 key is required.");
            var key = ECDsa.Create();
            try
            {
                key.ImportFromEncryptedPem(text, password);
                if (key.ExportParameters(false).Curve.Oid?.Value != "1.2.840.10045.3.1.7") throw new CryptographicException("A P-256 key is required.");
                byte[] PrivateEvidence(string name, long maximum)
                {
                    var evidencePath = Path.Combine(parent.FullName, name); var evidence = RegularFile(evidencePath);
                    if (evidence.User != EffectiveUser() || (evidence.Mode & 0x3f) != 0 || evidence.Size <= 0 || evidence.Size > maximum)
                        throw new IOException("The key directory is incomplete or inconsistent.");
                    return File.ReadAllBytes(evidencePath);
                }
                var ready = PrivateEvidence("READY", 128); var storedPublic = PrivateEvidence("public-key.spki.der", 1024);
                var storedId = PrivateEvidence("key-id.txt", 128); var derivedPublic = key.ExportSubjectPublicKeyInfo();
                var expectedId = Encoding.ASCII.GetBytes(Convert.ToHexStringLower(SHA256.HashData(derivedPublic)) + "\n");
                if (!ready.AsSpan().SequenceEqual("encrypted-key-v1\n"u8) || !CryptographicOperations.FixedTimeEquals(derivedPublic, storedPublic) ||
                    !CryptographicOperations.FixedTimeEquals(expectedId, storedId)) throw new CryptographicException("The key directory is incomplete or inconsistent.");
                return key;
            }
            catch { key.Dispose(); throw; }
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
    internal static string Sign(string privateKey, ReadOnlySpan<char> password, string package, string destination,
        string versionText, DateTimeOffset expiry, DateTimeOffset now, Func<DateTimeOffset>? clock = null)
    {
        if (!VersionPattern.IsMatch(versionText) || !Version.TryParse(versionText, out var version) || version <= new Version(0, 0, 0))
            throw new ArgumentException("Use a newer-than-zero x.y.z version.");
        if (expiry.ToUnixTimeSeconds() <= now.ToUnixTimeSeconds()) throw new ArgumentException("Expiry must be in the future.");
        using var key = ReadEncryptedKey(privateKey, password);
        var input = new FileInfo(Path.GetFullPath(package));
        RegularFile(input.FullName);
        if (input.LinkTarget != null || !input.Exists || input.Length is <= 0 or > LinuxSignedRelease.MaximumPackageBytes)
            throw new IOException("The package must be a nonempty regular file within the size limit.");
        var outputDirectory = PrepareNewDirectory(destination, excludeGit: false);
        var staged = Path.Combine(outputDirectory, "package.tar.gz");
        long count = 0;
        using (var source = new FileStream(input.FullName, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var output = NewFile(staged))
        {
            var buffer = new byte[81920]; int read;
            while ((read = source.Read(buffer)) != 0)
            { count += read; if (count > LinuxSignedRelease.MaximumPackageBytes) throw new IOException("Package exceeds the size limit."); output.Write(buffer, 0, read); }
            if (count == 0) throw new IOException("Package is empty.");
            SyncFile(output);
        }
        VerifyManifest(staged, versionText);
        string sha;
        using (var file = File.OpenRead(staged)) sha = Convert.ToHexStringLower(SHA256.HashData(file));
        var spki = key.ExportSubjectPublicKeyInfo(); var id = Convert.ToHexStringLower(SHA256.HashData(spki));
        var metadata = JsonSerializer.SerializeToUtf8Bytes(new { schema = 1, platform = "linux-x64", version = versionText, sha256 = sha, size = count, expires = expiry.ToUnixTimeSeconds(), keyId = id });
        var signature = key.SignData(metadata, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        var release = LinuxSignedRelease.VerifyMetadata(metadata, signature, new Dictionary<string, byte[]> { [id] = spki }, now, new Version(0, 0, 0))
            ?? throw new CryptographicException("The signed metadata failed verification.");
        using (var file = File.OpenRead(staged))
            if (!LinuxSignedRelease.VerifyPackageAsync(release, file).GetAwaiter().GetResult()) throw new CryptographicException("The staged package failed verification.");
        WriteNew(Path.Combine(outputDirectory, "metadata.json"), metadata);
        WriteNew(Path.Combine(outputDirectory, "metadata.sig"), signature);
        // Proposed channel contract: encode the exact signed bytes, without reserializing metadata.
        var envelope = JsonSerializer.SerializeToUtf8Bytes(new { metadata = Convert.ToBase64String(metadata), signature = Convert.ToBase64String(signature) });
        WriteNew(Path.Combine(outputDirectory, "channel-envelope.json"), envelope);
        WriteNew(Path.Combine(outputDirectory, "public-key.spki.der"), spki);
        var endTime = clock?.Invoke() ?? now;
        if (LinuxSignedRelease.VerifyMetadata(metadata, signature, new Dictionary<string, byte[]> { [id] = spki }, endTime, new Version(0, 0, 0)) == null)
            throw new InvalidDataException("Signed metadata expired while preparing the output.");
        PublishReady(outputDirectory, "signed-release-v1\n"u8);
        return id;
    }
    private static void VerifyManifest(string archive, string expectedVersion)
    {
        using var input = File.OpenRead(archive);
        LinuxReleaseArchivePolicy.Process(input, expectedVersion, LinuxReleaseArchivePolicy.MaximumExpanded,
            LinuxReleaseArchivePolicy.MaximumEntries, (_, _, _) => { }, rejectTestMarker: true, CancellationToken.None);
    }
}
