// Standalone synthetic fixture. No real keys, network, updater or installation.
using System.Security.Cryptography;
using System.Text.Json;
using PitCrewSharp.Services.Desktop;

static class Metadata
{
    public static byte[] Create(string version, byte[] archive, long expiry, string keyId) =>
        JsonSerializer.SerializeToUtf8Bytes(new { schema = 1, platform = "linux-x64", version,
            sha256 = Convert.ToHexStringLower(SHA256.HashData(archive)), size = archive.LongLength,
            expires = expiry, keyId });

    public static bool Verify(byte[] bytes, byte[] signature, byte[] archive,
        IReadOnlyDictionary<string, byte[]> pinnedKeys, DateTimeOffset now, Version floor)
    {
        var verified = LinuxSignedRelease.VerifyMetadata(bytes, signature, pinnedKeys, now, floor);
        using var input = new MemoryStream(archive, writable: false);
        return verified != null && LinuxSignedRelease.VerifyPackageAsync(verified, input).GetAwaiter().GetResult();
    }
}

static class Program
{
    static void Main()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] spki = key.ExportSubjectPublicKeyInfo();
        string id = Convert.ToHexStringLower(SHA256.HashData(spki));
        var keys = new Dictionary<string, byte[]> { [id] = spki };
        byte[] archive = "synthetic archive"u8.ToArray();
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        var floor = new Version(1, 2, 2);
        int passed = 0;
        byte[] Sign(byte[] b, ECDsa k) => k.SignData(b, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        void Check(string name, bool actual, bool expected)
        {
            if (actual != expected) throw new Exception($"FAIL: {name}");
            Console.WriteLine($"PASS: {name}"); passed++;
        }
        bool Verify(byte[] b, byte[] s, byte[] a, IReadOnlyDictionary<string, byte[]>? k = null, DateTimeOffset? time = null, Version? minimum = null) =>
            Metadata.Verify(b, s, a, k ?? keys, time ?? now, minimum ?? floor);
        Check("a verified descriptor has no public or internal constructor", typeof(LinuxSignedRelease)
            .GetConstructors(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
            .All(constructor => constructor.IsPrivate), true);
        byte[] metadata = Metadata.Create("1.2.3", archive, now.ToUnixTimeSeconds() + 60, id);
        byte[] signature = Sign(metadata, key);
        Check("valid pinned signature and digest", Verify(metadata, signature, archive), true);
        Check("wrong trusted key", Verify(metadata, Sign(metadata, other), archive), false);
        Check("unknown key", Verify(metadata, signature, archive, new Dictionary<string, byte[]>()), false);
        Check("altered archive", Verify(metadata, signature, "synthetic archivf"u8.ToArray()), false);
        Check("truncated archive", Verify(metadata, signature, archive[..^1]), false);
        Check("expired", Verify(metadata, signature, archive, time: now.AddSeconds(60)), false);
        Check("older than installed version", Verify(metadata, signature, archive, minimum: new Version(1, 2, 4)), false);
        Check("same version cannot be a normal update", Verify(metadata, signature, archive, minimum: new Version(1, 2, 3)), false);
        byte[] altered = metadata.ToArray(); altered[altered.Length - 2] ^= 1;
        Check("modified signed bytes", Verify(altered, signature, archive), false);
        byte[] alternateEncoding = [.. metadata, (byte)' '];
        Check("equivalent JSON with different bytes cannot reuse the signature", Verify(alternateEncoding, signature, archive), false);
        Check("the same alternate bytes are accepted when actually signed", Verify(alternateEncoding, Sign(alternateEncoding, key), archive), true);
        Check("truncated signature", Verify(metadata, signature[..^1], archive), false);
        byte[] Wrong(string find, string replacement) => System.Text.Encoding.UTF8.GetBytes(System.Text.Encoding.UTF8.GetString(metadata).Replace(find, replacement, StringComparison.Ordinal));
        void InvalidSigned(string name, byte[] b) => Check(name, Verify(b, Sign(b, key), archive), false);
        InvalidSigned("wrong platform", Wrong("linux-x64", "win-x64"));
        InvalidSigned("ambiguous duplicate key", Wrong("\"schema\":1", "\"schema\":1,\"schema\":1"));
        InvalidSigned("unknown metadata field", Wrong("\"schema\":1", "\"schema\":1,\"unexpected\":1"));
        InvalidSigned("ambiguous version", Wrong("1.2.3", "01.2.3"));
        InvalidSigned("version with trailing newline", Wrong("1.2.3", "1.2.3\\n"));
        string digest = Convert.ToHexStringLower(SHA256.HashData(archive));
        InvalidSigned("hash with trailing newline", Wrong(digest, digest + "\\n"));
        InvalidSigned("malformed document", "not-json"u8.ToArray());
        InvalidSigned("oversized document", new byte[4097]);
        Check("rotation accepts both explicitly pinned keys", Verify(metadata, signature, archive, new Dictionary<string, byte[]> { [id] = spki, [Convert.ToHexStringLower(SHA256.HashData(other.ExportSubjectPublicKeyInfo()))] = other.ExportSubjectPublicKeyInfo() }), true);
        Check("removed old key is rejected", Verify(metadata, signature, archive, new Dictionary<string, byte[]> { [Convert.ToHexStringLower(SHA256.HashData(other.ExportSubjectPublicKeyInfo()))] = other.ExportSubjectPublicKeyInfo() }), false);
        Check("a key ID cannot point at another public key", Verify(metadata, signature, archive, new Dictionary<string, byte[]> { [id] = other.ExportSubjectPublicKeyInfo() }), false);
        using (var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384))
        {
            var p384spki = p384.ExportSubjectPublicKeyInfo();
            var p384id = Convert.ToHexStringLower(SHA256.HashData(p384spki));
            var p384metadata = Metadata.Create("1.2.3", archive, now.ToUnixTimeSeconds() + 60, p384id);
            var p384sig = Sign(p384metadata, p384);
            Check("a pinned key of a different EC curve is rejected", LinuxSignedRelease.VerifyMetadata(p384metadata, p384sig[..64],
                new Dictionary<string, byte[]> { [p384id] = p384spki }, now, floor) == null, true);
        }
        using (var rsa = RSA.Create(2048))
        {
            var rsaSpki = rsa.ExportSubjectPublicKeyInfo();
            var rsaId = Convert.ToHexStringLower(SHA256.HashData(rsaSpki));
            var rsaMetadata = Metadata.Create("1.2.3", archive, now.ToUnixTimeSeconds() + 60, rsaId);
            Check("a pinned non-ECDSA public key is rejected", LinuxSignedRelease.VerifyMetadata(rsaMetadata, signature,
                new Dictionary<string, byte[]> { [rsaId] = rsaSpki }, now, floor) == null, true);
        }
        Check("an invalid installed version cannot authorize a release", LinuxSignedRelease.VerifyMetadata(metadata, signature, keys, now, new Version(1, 2)) == null, true);
        InvalidSigned("noncanonical uppercase digest", Wrong(digest, digest.ToUpperInvariant()));
        InvalidSigned("key ID with trailing newline", Wrong(id, id + "\\n"));
        InvalidSigned("too-long version component", Wrong("1.2.3", "1000000000.2.3"));
        InvalidSigned("zero package size", Wrong($"\"size\":{archive.Length}", "\"size\":0"));
        InvalidSigned("oversized package", Wrong($"\"size\":{archive.Length}", $"\"size\":{LinuxSignedRelease.MaximumPackageBytes + 1}"));
        var descriptor = LinuxSignedRelease.VerifyMetadata(metadata, signature, keys, now, floor);
        Check("verified descriptor identifies exact signed version and package", descriptor != null && descriptor.Version == new Version(1, 2, 3) &&
            descriptor.Size == archive.Length && descriptor.Sha256 == digest && descriptor.KeyId == id, true);
        var alteredAfterVerification = metadata.ToArray();
        var savedDescriptor = LinuxSignedRelease.VerifyMetadata(alteredAfterVerification, signature, keys, now, floor);
        Array.Fill(alteredAfterVerification, (byte)'x');
        Check("reusing caller metadata buffer cannot change a verified descriptor", savedDescriptor != null && savedDescriptor.Version == new Version(1, 2, 3) && savedDescriptor.Sha256 == digest, true);
        using (var stream = new CountingStream(new byte[archive.Length + 4096]))
        {
            Check("package stream rejects extra bytes", LinuxSignedRelease.VerifyPackageAsync(descriptor!, stream).GetAwaiter().GetResult(), false);
            Check("package verification reads at most the signed size plus one byte", stream.BytesRead == archive.Length + 1, true);
        }
        using (var cancellation = new CancellationTokenSource())
        using (var stream = new MemoryStream(archive, writable: false))
        {
            cancellation.Cancel();
            try { LinuxSignedRelease.VerifyPackageAsync(descriptor!, stream, cancellation.Token).GetAwaiter().GetResult(); throw new Exception("cancellation ignored"); }
            catch (OperationCanceledException) { Check("package cancellation propagates", true, true); }
        }
        Console.WriteLine($"{passed} tests passed; synthetic keys only.");
    }
}

sealed class CountingStream(byte[] content) : Stream
{
    private int _position;
    public int BytesRead => _position;
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        int count = Math.Min(buffer.Length, content.Length - _position);
        content.AsMemory(_position, count).CopyTo(buffer);
        _position += count;
        return ValueTask.FromResult(count);
    }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
