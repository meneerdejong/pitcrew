using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PitCrewSharp.Services.Desktop;

/// <summary>
/// A descriptor whose exact metadata bytes passed verification against a caller-supplied public key.
/// It does not authenticate an archive until <see cref="VerifyPackageAsync"/> succeeds.
/// There are deliberately no built-in keys, network operations, installation or persistence here.
/// A caller must establish and persist independent trust anchors, a version/hash high-water mark and
/// a trustworthy clock. The normal update path accepts only versions newer than the supplied version;
/// rollback or same-version repair requires a separate explicit recovery policy.
/// </summary>
public sealed class LinuxSignedRelease
{
    private LinuxSignedRelease(Version version, string sha256, long size, long expires, string keyId)
        => (Version, Sha256, Size, Expires, KeyId) = (version, sha256, size, expires, keyId);

    public Version Version { get; }
    public string Sha256 { get; }
    public long Size { get; }
    public long Expires { get; }
    public string KeyId { get; }
    public const int MaximumMetadataBytes = 4096;
    public const long MaximumPackageBytes = 1536L * 1024 * 1024;
    private static readonly Regex ReleaseVersion = new(@"\A(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\z", RegexOptions.CultureInvariant);
    private static readonly Regex Digest = new(@"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant);
    private static readonly string[] Fields = ["schema", "platform", "version", "sha256", "size", "expires", "keyId"];

    public static LinuxSignedRelease? VerifyMetadata(ReadOnlyMemory<byte> metadata, ReadOnlyMemory<byte> signature,
        IReadOnlyDictionary<string, byte[]> trustedKeys, DateTimeOffset now, Version installedVersion)
    {
        if (metadata.Length is 0 or > MaximumMetadataBytes || signature.Length != 64 || trustedKeys == null || installedVersion == null ||
            installedVersion.Build < 0 || installedVersion.Revision >= 0 || installedVersion.Major > 999999999 ||
            installedVersion.Minor > 999999999 || installedVersion.Build > 999999999) return null;
        try
        {
            // Parse and verify the same immutable snapshot even if the caller later reuses its buffers.
            var signedBytes = metadata.ToArray();
            var signatureBytes = signature.ToArray();
            using var document = JsonDocument.Parse(signedBytes, new JsonDocumentOptions { MaxDepth = 2 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var properties = root.EnumerateObject().ToArray();
            if (properties.Length != Fields.Length || properties.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != Fields.Length ||
                properties.Any(p => !Fields.Contains(p.Name, StringComparer.Ordinal))) return null;
            if (root.GetProperty("schema").GetInt32() != 1 || root.GetProperty("platform").GetString() != "linux-x64") return null;
            var versionText = root.GetProperty("version").GetString();
            if (versionText == null || !ReleaseVersion.IsMatch(versionText) || !Version.TryParse(versionText, out var version) || version <= installedVersion) return null;
            var hash = root.GetProperty("sha256").GetString();
            var size = root.GetProperty("size").GetInt64();
            var expiry = root.GetProperty("expires").GetInt64();
            if (hash == null || !Digest.IsMatch(hash) || size is <= 0 or > MaximumPackageBytes || expiry <= now.ToUnixTimeSeconds()) return null;
            var keyId = root.GetProperty("keyId").GetString();
            if (keyId == null || !Digest.IsMatch(keyId) || !trustedKeys.TryGetValue(keyId, out var suppliedKey) || suppliedKey == null ||
                suppliedKey.Length is 0 or > 1024) return null;
            var spki = suppliedKey.ToArray();
            if (keyId != Convert.ToHexStringLower(SHA256.HashData(spki))) return null;
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(spki, out int consumed);
            if (consumed != spki.Length || key.ExportParameters(false).Curve.Oid?.Value != "1.2.840.10045.3.1.7" ||
                !key.VerifyData(signedBytes, signatureBytes, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)) return null;
            return new LinuxSignedRelease(version, hash, size, expiry, keyId);
        }
        catch (Exception error) when (error is JsonException or FormatException or InvalidOperationException or CryptographicException or OverflowException or ArgumentException)
        { return null; }
    }

    /// <summary>
    /// Stream the complete candidate package from its current position, stopping after at most Size+1 bytes.
    /// The caller must keep the same file stable between this check and any later extraction; this method
    /// does not prevent another process from changing or replacing a file. Revalidate signed metadata and
    /// expiry using a trustworthy current time immediately before using a previously verified descriptor.
    /// The caller must supply cancellation/deadlines for streams that can stall.
    /// </summary>
    public static async Task<bool> VerifyPackageAsync(LinuxSignedRelease release, Stream package, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(release);
        ArgumentNullException.ThrowIfNull(package);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long total = 0;
        while (true)
        {
            var read = await package.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, release.Size + 1 - total)), token);
            if (read == 0) break;
            total += read;
            if (total > release.Size) return false;
            hash.AppendData(buffer, 0, read);
        }
        return total == release.Size && CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), Convert.FromHexString(release.Sha256));
    }
}
