using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using PitCrewSharp.Services.Desktop;

return await ReleaseVerifier.Run(args);

internal static class ReleaseVerifier
{
    private static readonly Regex Fingerprint = new("\\A[0-9a-f]{64}\\z", RegexOptions.CultureInvariant);
    private static readonly Regex VersionText = new(@"\A(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\z", RegexOptions.CultureInvariant);
    [StructLayout(LayoutKind.Sequential)] private struct NativeStat
    {
        public ulong Device, Inode, HardLinks; public uint Mode, User, Group; public int Padding;
        public ulong RDevice; public long Size, BlockSize, Blocks, ATime, ATimeNs, MTime, MTimeNs, CTime, CTimeNs, Reserved1, Reserved2, Reserved3;
    }
    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
    [DllImport("libc", EntryPoint = "fstat", SetLastError = true)]
    private static extern int FStat(SafeFileHandle fd, out NativeStat stat);

    private static FileStream Regular(string path, long limit)
    {
        // NOFOLLOW | NONBLOCK | CLOEXEC: reject links and special files without blocking on FIFOs.
        int fd = Open(path, 0x20000 | 0x800 | 0x80000);
        if (fd < 0) throw new IOException("Cannot open a regular input file.");
        var handle = new SafeFileHandle((IntPtr)fd, ownsHandle: true);
        try
        {
            if (FStat(handle, out var stat) != 0 || (stat.Mode & 0xf000) != 0x8000 || stat.Size < 0 || stat.Size > limit)
                throw new IOException("Input is not a regular file within the size limit.");
            return new FileStream(handle, FileAccess.Read, 81920, isAsync: false);
        }
        catch { handle.Dispose(); throw; }
    }

    private static byte[] Read(string path, int limit)
    {
        using var input = Regular(path, limit);
        using var output = new MemoryStream();
        var buffer = new byte[Math.Min(limit + 1, 8192)];
        int count;
        while ((count = input.Read(buffer, 0, Math.Min(buffer.Length, limit + 1 - (int)output.Length))) > 0)
        {
            output.Write(buffer, 0, count);
            if (output.Length > limit) throw new IOException("Input grew beyond its size limit.");
        }
        return output.ToArray();
    }

    internal static async Task<int> Run(string[] args)
    {
        if (args.Length < 2 || args[0] is not ("bundle" or "package")) return Usage();
        try
        {
            if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
                throw new PlatformNotSupportedException("Linux x86-64 is required.");
            bool bundle = args[0] == "bundle";
            int position = bundle ? 2 : 3;
            if (args.Length < position) return Usage();
            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = position; i < args.Length; i += 2)
            {
                if (i + 1 >= args.Length || args[i] is not ("--expected-version" or "--public-key" or "--fingerprint") ||
                    !options.TryAdd(args[i], args[i + 1])) return Usage();
            }
            options.TryGetValue("--expected-version", out var expected);
            if ((!bundle && expected == null) || (expected != null && !VersionText.IsMatch(expected))) return Usage();
            bool external = options.ContainsKey("--public-key");
            if (external != options.ContainsKey("--fingerprint")) return Usage();
            IReadOnlyDictionary<string, byte[]> keys = LinuxReleaseTrust.Snapshot();
            if (external)
            {
                string pin = options["--fingerprint"];
                if (!Fingerprint.IsMatch(pin)) return Usage();
                var publicKey = Read(options["--public-key"], 1024);
                if (Convert.ToHexStringLower(SHA256.HashData(publicKey)) != pin)
                    throw new InvalidDataException("Public key does not match the independently supplied fingerprint.");
                keys = new Dictionary<string, byte[]>(StringComparer.Ordinal) { [pin] = publicKey };
            }
            if (keys.Count == 0) throw new InvalidDataException("No trusted product release key is configured. Supply an independently confirmed public key and fingerprint for manual verification.");
            string packagePath = bundle ? Path.Combine(args[1], "package.tar.gz") : args[1];
            string envelopePath = bundle ? Path.Combine(args[1], "channel-envelope.json") : args[2];
            var envelope = Read(envelopePath, LinuxSignedChannel.MaximumEnvelopeBytes);
            if (!LinuxSignedChannel.TryDecodeEnvelope(envelope, out var metadata, out var signature))
                throw new InvalidDataException("Invalid signed envelope.");
            if (bundle)
            {
                if (!Read(Path.Combine(args[1], "READY"), 128).AsSpan().SequenceEqual("signed-release-v1\n"u8) ||
                    !Read(Path.Combine(args[1], "metadata.json"), LinuxSignedRelease.MaximumMetadataBytes).AsSpan().SequenceEqual(metadata) ||
                    !Read(Path.Combine(args[1], "metadata.sig"), 64).AsSpan().SequenceEqual(signature))
                    throw new InvalidDataException("Bundle marker, metadata or signature does not match the envelope.");
            }
            var release = LinuxSignedRelease.VerifyMetadata(metadata, signature, keys, DateTimeOffset.UtcNow, new Version(0, 0, 0))
                ?? throw new InvalidDataException("Metadata signature, trusted key, platform, version or expiry is invalid.");
            if (expected != null && release.Version.ToString(3) != expected)
                throw new InvalidDataException("Signed version does not match the requested release.");
            if (bundle && !Read(Path.Combine(args[1], "public-key.spki.der"), 1024).AsSpan().SequenceEqual(keys[release.KeyId]))
                throw new InvalidDataException("Bundle public key differs from the trusted signing key.");
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
            using var package = Regular(packagePath, LinuxSignedRelease.MaximumPackageBytes);
            if (!await LinuxSignedRelease.VerifyPackageAsync(release, package, timeout.Token) ||
                package.Length != release.Size ||
                LinuxSignedRelease.VerifyMetadata(metadata, signature, keys, DateTimeOffset.UtcNow, new Version(0, 0, 0)) == null)
                throw new InvalidDataException("Package bytes or current metadata validity failed verification.");
            Console.WriteLine(JsonSerializer.Serialize(new { version = release.Version.ToString(3), sha256 = release.Sha256,
                size = release.Size, expires = release.Expires, keyId = release.KeyId }));
            return 0;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or
            InvalidOperationException or CryptographicException or JsonException or PlatformNotSupportedException or OperationCanceledException)
        {
            Console.Error.WriteLine("Release verification failed: " + error.Message);
            return 1;
        }
    }
    private static int Usage()
    {
        Console.Error.WriteLine("Usage: bundle <signed-output> [--expected-version X.Y.Z] [--public-key DER --fingerprint SHA256]\n       package <archive> <envelope> --expected-version X.Y.Z [--public-key DER --fingerprint SHA256]");
        return 2;
    }
}
