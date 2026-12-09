using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PitCrewOfflineSigning;
using PitCrewSharp.Services.Desktop;

if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
var parent = Directory.CreateTempSubdirectory("pitcrew-offline-sign-test-");
File.SetUnixFileMode(parent.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
var pass = "synthetic-test-passphrase-only".ToCharArray(); int passed = 0;
void Check(bool value, string name) { if (!value) throw new Exception("FAIL " + name); Console.WriteLine("PASS " + name); passed++; }
void Refused(Action action, string name) { try { action(); } catch (Exception e) when (e is IOException or ArgumentException or CryptographicException or InvalidDataException or System.Text.Json.JsonException) { Check(true, name); return; } throw new Exception("ACCEPTED " + name); }
string PathAt(string name) => Path.Combine(parent.FullName, name);
void ArchiveBadEntry(string filename, string name, TarEntryType type)
{
    using var output = File.Create(filename); using var gzip = new GZipStream(output, CompressionLevel.Optimal); using var tar = new TarWriter(gzip);
    tar.WriteEntry(new UstarTarEntry(TarEntryType.Directory, "PitCrew/"));
    using var source = new MemoryStream(Encoding.UTF8.GetBytes("{\"schema\":1,\"platform\":\"linux-x64\",\"version\":\"0.8.7\"}"));
    tar.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, "PitCrew/release-manifest.json") { DataStream = source });
    var entry = new UstarTarEntry(type, name);
    if (type == TarEntryType.SymbolicLink) entry.LinkName = "/etc/passwd";
    tar.WriteEntry(entry);
}
void Archive(string filename, string json, bool duplicate = false)
{
    using var output = File.Create(filename); using var gzip = new GZipStream(output, CompressionLevel.Optimal); using var tar = new TarWriter(gzip);
    tar.WriteEntry(new UstarTarEntry(TarEntryType.Directory, "PitCrew/"));
    void Add(string text) { using var source = new MemoryStream(Encoding.UTF8.GetBytes(text)); tar.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, "PitCrew/release-manifest.json") { DataStream = source }); }
    Add(json); if (duplicate) Add(json);
    void FileEntry(string name, byte[] data, bool executable = false)
    { using var source = new MemoryStream(data); tar.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, "PitCrew/" + name) { DataStream = source, Mode = (UnixFileMode)(executable ? 0x1c0 : 0x180) }); }
    FileEntry("pitcrew", "fixture"u8.ToArray(), true);
    var elf = new byte[20]; elf[0] = 0x7f; elf[1] = 0x45; elf[2] = 0x4c; elf[3] = 0x46; elf[4] = 2; elf[5] = 1; elf[6] = 1; elf[18] = 0x3e;
    FileEntry("PitCrew.Linux", elf, true);
    FileEntry("PitCrew.Linux.dll", File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "signer-baseline-fixture.dll")));
    foreach (var required in new[] { "PitCrew.Linux.deps.json", "PitCrew.Linux.runtimeconfig.json", "libcoreclr.so", "libhostpolicy.so" }) FileEntry(required, [1]);
}
if (args.Length == 2 && args[0] == "--fsync-fault-probe")
{
    try
    {
        var mode = args[1]; bool keyMode = mode.StartsWith("key-", StringComparison.Ordinal);
        var destination = PathAt(keyMode ? "key" : "release");
        try
        {
            if (keyMode) OfflineSigner.CreateEncryptedKey(destination, pass);
            else
            {
                var key = PathAt("key"); OfflineSigner.CreateEncryptedKey(key, pass);
                var fixture = PathAt("fixture.tar.gz"); Archive(fixture, "{\"schema\":1,\"platform\":\"linux-x64\",\"version\":\"0.8.7\"}");
                var now = DateTimeOffset.FromUnixTimeSeconds(1800000000);
                OfflineSigner.Sign(Path.Combine(key, "private-key.pem"), pass, fixture, destination, "0.8.7", now.AddDays(1), now);
            }
            throw new Exception("Injected fsync failure did not abort");
        }
        catch (OfflineSignerPublicationUncertainException) when (mode.EndsWith("-after", StringComparison.Ordinal) || mode.EndsWith("-ready", StringComparison.Ordinal))
        {
            if (!File.Exists(Path.Combine(destination, "READY"))) throw new Exception("Uncertain marker unexpectedly absent");
            Console.WriteLine("PASS uncertain outcome preserves visible READY for inspection");
        }
        catch (IOException error) when (error is not OfflineSignerPublicationUncertainException && mode.EndsWith("-before", StringComparison.Ordinal))
        {
            if (File.Exists(Path.Combine(destination, "READY"))) throw new Exception("Marker appeared before ready phase");
            Console.WriteLine("PASS pre-READY sync failure preserves incomplete destination without marker");
        }
    }
    finally { Array.Clear(pass); parent.Delete(recursive: true); }
    return;
}
try
{
    string keyDir = PathAt("key"); var keyId = OfflineSigner.CreateEncryptedKey(keyDir, pass); string keyPath = Path.Combine(keyDir, "private-key.pem");
    Check(File.Exists(Path.Combine(keyDir,"READY")) && File.ReadAllText(keyPath).StartsWith("-----BEGIN ENCRYPTED PRIVATE KEY-----"), "only encrypted private key is stored");
    Check((File.GetUnixFileMode(keyDir) & (UnixFileMode)0x3f) == 0 && (File.GetUnixFileMode(keyPath) & (UnixFileMode)0x3f) == 0, "key directory and key are private");
    Check(keyId == Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(keyDir,"public-key.spki.der")))), "key identifier is SPKI SHA-256");
    Refused(() => OfflineSigner.CreateEncryptedKey(keyDir, pass), "existing key directory cannot be overwritten");
    Refused(() => OfflineSigner.CreateEncryptedKey(PathAt("weak"), "short".AsSpan()), "short passphrase refused");
    var root = PathAt("repo"); Directory.CreateDirectory(root); File.SetUnixFileMode(root, (UnixFileMode)448); Directory.CreateDirectory(Path.Combine(root,".git"));
    Refused(() => OfflineSigner.CreateEncryptedKey(Path.Combine(root,"key"), pass), "key generation inside checkout refused");
    var package = PathAt("fixture.tar.gz"); Archive(package, "{\"schema\":1,\"platform\":\"linux-x64\",\"version\":\"0.8.7\"}");
    var now = DateTimeOffset.FromUnixTimeSeconds(1800000000); var output = PathAt("release");
    var readyPath = Path.Combine(keyDir, "READY"); var ready = File.ReadAllBytes(readyPath); File.Delete(readyPath);
    Refused(() => OfflineSigner.Sign(keyPath, pass, package, PathAt("missing-ready"), "0.8.7", now.AddDays(1), now), "incomplete key directory refused");
    File.WriteAllBytes(readyPath, ready); File.SetUnixFileMode(readyPath, (UnixFileMode)384);
    var publicPath = Path.Combine(keyDir, "public-key.spki.der"); var publicBytes = File.ReadAllBytes(publicPath);
    File.WriteAllBytes(publicPath, [1, 2, 3]);
    Refused(() => OfflineSigner.Sign(keyPath, pass, package, PathAt("mismatched-public"), "0.8.7", now.AddDays(1), now), "mismatched key-directory public key refused");
    File.WriteAllBytes(publicPath, publicBytes);
    var idPath = Path.Combine(keyDir, "key-id.txt"); var idBytes = File.ReadAllBytes(idPath); File.WriteAllText(idPath, "incorrect");
    Refused(() => OfflineSigner.Sign(keyPath, pass, package, PathAt("mismatched-id"), "0.8.7", now.AddDays(1), now), "mismatched key-directory identifier refused");
    File.WriteAllBytes(idPath, idBytes);
    File.Delete(readyPath); File.CreateSymbolicLink(readyPath, publicPath);
    Refused(() => OfflineSigner.Sign(keyPath, pass, package, PathAt("linked-ready"), "0.8.7", now.AddDays(1), now), "linked key-directory marker refused");
    File.Delete(readyPath); File.WriteAllBytes(readyPath, ready); File.SetUnixFileMode(readyPath, (UnixFileMode)384);
    Check(OfflineSigner.Sign(keyPath, pass, package, output, "0.8.7", now.AddDays(1), now) == keyId, "synthetic package signs");
    var truncatedGzip = PathAt("truncated-gzip.tar.gz"); var gzipBytes = File.ReadAllBytes(package);
    File.WriteAllBytes(truncatedGzip, gzipBytes[..^8]); var truncatedOutput = PathAt("truncated-gzip-output");
    Refused(() => OfflineSigner.Sign(keyPath, pass, truncatedGzip, truncatedOutput, "0.8.7", now.AddDays(1), now), "truncated gzip trailer cannot be signed");
    Check(!File.Exists(Path.Combine(truncatedOutput, "READY")), "truncated gzip never produces a ready signature bundle");
    var metadata = File.ReadAllBytes(Path.Combine(output,"metadata.json")); var signature = File.ReadAllBytes(Path.Combine(output,"metadata.sig")); var pub = File.ReadAllBytes(Path.Combine(output,"public-key.spki.der"));
    var verified = LinuxSignedRelease.VerifyMetadata(metadata, signature, new Dictionary<string,byte[]> { [keyId] = pub }, now, new Version(0,8,6));
    Check(verified != null && File.Exists(Path.Combine(output,"READY")), "actual verifier accepts signed metadata");
    using (var file = File.OpenRead(Path.Combine(output,"package.tar.gz"))) Check(await LinuxSignedRelease.VerifyPackageAsync(verified!, file), "actual verifier accepts the staged package");
    var envelope = File.ReadAllBytes(Path.Combine(output, "channel-envelope.json"));
    using (var doc = JsonDocument.Parse(envelope))
    {
        var fields = doc.RootElement.EnumerateObject().ToArray();
        var encodedMetadata = doc.RootElement.GetProperty("metadata").GetString();
        var encodedSignature = doc.RootElement.GetProperty("signature").GetString();
        Check(fields.Length == 2 && Convert.ToBase64String(metadata) == encodedMetadata && Convert.ToBase64String(signature) == encodedSignature &&
            Convert.FromBase64String(encodedMetadata!).SequenceEqual(metadata) && Convert.FromBase64String(encodedSignature!).SequenceEqual(signature),
            "channel envelope contains canonical base64 of the original signed bytes");
    }
    var keys = new Dictionary<string, byte[]> { [keyId] = pub }; var installed = new Version(0, 8, 6);
    async Task<LinuxSignedChannelOffer?> CheckChannel(byte[] body, IReadOnlyDictionary<string, byte[]>? trusted = null)
    {
        using var client = new HttpClient(new FixtureWire(body)) { Timeout = Timeout.InfiniteTimeSpan };
        return await LinuxSignedChannel.CheckAsync(client, trusted ?? keys, installed, () => now, TimeSpan.FromSeconds(5), default);
    }
    var offer = await CheckChannel(envelope);
    Check(offer != null && offer.Revalidate(keys, now, installed) != null && offer.Release.Version == new Version(0, 8, 7),
        "actual channel authenticates the offline signer's envelope using the pinned synthetic key");
    using (var untrustedKey = ECDsa.Create(ECCurve.NamedCurves.nistP256))
    {
        var otherPublic = untrustedKey.ExportSubjectPublicKeyInfo();
        var otherId = Convert.ToHexStringLower(SHA256.HashData(otherPublic));
        Check(await CheckChannel(envelope, new Dictionary<string, byte[]> { [otherId] = otherPublic }) == null,
            "offline signer envelope is rejected by a different valid trust pin");
    }
    Check(await CheckChannel(envelope, new Dictionary<string, byte[]>()) == null,
        "offline signer envelope is rejected when the trust set is empty or revoked");
    Check(offer!.DownloadUri.AbsoluteUri == "https://pit.pitcrewdrive.nl/downloads/PitCrew-0.8.7-linux-x64.tar.gz",
        "channel derives the archive name from the signed version");
    using (var file = File.OpenRead(Path.Combine(output, "package.tar.gz")))
        Check(await LinuxSignedRelease.VerifyPackageAsync(offer.Release, file), "channel offer verifies the exact offline-staged package");
    var changedEnvelope = envelope.ToArray(); var fieldName = Encoding.UTF8.GetBytes("metadata");
    var fieldOffset = changedEnvelope.AsSpan().IndexOf(fieldName); if (fieldOffset < 0) throw new Exception("Envelope field not found");
    changedEnvelope[fieldOffset + fieldName.Length - 1] ^= 1;
    Check(await CheckChannel(changedEnvelope) == null, "one-bit envelope field change is rejected");
    byte[] MakeEnvelope(byte[] m, byte[] sig) => JsonSerializer.SerializeToUtf8Bytes(new { metadata = Convert.ToBase64String(m), signature = Convert.ToBase64String(sig) });
    var changedSignedMetadata = metadata.ToArray(); changedSignedMetadata[0] ^= 1;
    Check(await CheckChannel(MakeEnvelope(changedSignedMetadata, signature)) == null, "one-bit signed metadata change is rejected");
    var changedSignature = signature.ToArray(); changedSignature[0] ^= 1;
    Check(await CheckChannel(MakeEnvelope(metadata, changedSignature)) == null, "one-bit signature change is rejected");
    var changedPackage = File.ReadAllBytes(Path.Combine(output, "package.tar.gz")); changedPackage[changedPackage.Length / 2] ^= 1;
    using (var modified = new MemoryStream(changedPackage))
        Check(!await LinuxSignedRelease.VerifyPackageAsync(offer.Release, modified), "one-bit package change is rejected by the actual verifier");
    var output2 = PathAt("release2"); OfflineSigner.Sign(keyPath, pass, package, output2, "0.8.7", now.AddDays(1), now);
    Check(metadata.SequenceEqual(File.ReadAllBytes(Path.Combine(output2,"metadata.json"))), "identical inputs produce identical signed metadata bytes");
    Check(File.ReadAllBytes(package).SequenceEqual(File.ReadAllBytes(Path.Combine(output2,"package.tar.gz"))), "staged archive bytes equal the input fixture");
    var tampered = metadata.ToArray(); tampered[^2] ^= 1;
    Check(LinuxSignedRelease.VerifyMetadata(tampered, signature, new Dictionary<string,byte[]> { [keyId] = pub }, now, new Version(0,8,6)) == null, "changed metadata rejected");
    Refused(() => OfflineSigner.Sign(keyPath, "wrong-passphrase".AsSpan(), package, PathAt("wrong"), "0.8.7", now.AddDays(1), now), "wrong passphrase refused");
    Refused(() => OfflineSigner.Sign(keyPath, pass, package, output, "0.8.7", now.AddDays(1), now), "existing signed output cannot be overwritten");
    Refused(() => OfflineSigner.Sign(keyPath, pass, package, PathAt("expired"), "0.8.7", now, now), "expired metadata refused");
    var expiresDuring = PathAt("expires-during");
    Refused(() => OfflineSigner.Sign(keyPath, pass, package, expiresDuring, "0.8.7", now.AddMinutes(1), now, () => now.AddMinutes(1)), "expiry during preparation is refused");
    Check(!File.Exists(Path.Combine(expiresDuring,"READY")), "expired staged output is not marked ready");
    Refused(() => OfflineSigner.Sign(keyPath, pass, package, PathAt("badversion"), "0.08.7", now.AddDays(1), now), "ambiguous version refused");
    var mismatch=PathAt("mismatch.tar.gz"); Archive(mismatch, "{\"schema\":1,\"platform\":\"linux-x64\",\"version\":\"0.8.8\"}");
    Refused(() => OfflineSigner.Sign(keyPath, pass, mismatch, PathAt("mismatch"), "0.8.7", now.AddDays(1), now), "manifest mismatch refused");
    Check(!File.Exists(Path.Combine(PathAt("mismatch"),"READY")), "incomplete output cannot be mistaken for a completed bundle");
    var duplicate=PathAt("duplicate.tar.gz"); Archive(duplicate, "{\"schema\":1,\"platform\":\"linux-x64\",\"version\":\"0.8.7\"}", true);
    Refused(() => OfflineSigner.Sign(keyPath, pass, duplicate, PathAt("duplicate"), "0.8.7", now.AddDays(1), now), "duplicate manifest refused");
    var nonpublic=PathAt("nonpublic.tar.gz"); ArchiveBadEntry(nonpublic, "PitCrew/NON-REDISTRIBUTABLE-TEST-PACKAGE.txt", TarEntryType.RegularFile);
    Refused(() => OfflineSigner.Sign(keyPath, pass, nonpublic, PathAt("nonpublic"), "0.8.7", now.AddDays(1), now), "explicitly non-redistributable test package refused");
    var traversal=PathAt("traversal.tar.gz"); ArchiveBadEntry(traversal, "PitCrew/../outside", TarEntryType.Directory);
    Refused(() => OfflineSigner.Sign(keyPath, pass, traversal, PathAt("traversal"), "0.8.7", now.AddDays(1), now), "archive path traversal refused");
    var tarLink=PathAt("tar-link.tar.gz"); ArchiveBadEntry(tarLink, "PitCrew/symlink", TarEntryType.SymbolicLink);
    Refused(() => OfflineSigner.Sign(keyPath, pass, tarLink, PathAt("tar-link"), "0.8.7", now.AddDays(1), now), "archive symbolic links refused");
    var invalid=PathAt("bad-manifest.tar.gz"); Archive(invalid, "{\"schema\":1,\"platform\":\"linux-x64\",\"version\":\"0.8.7\",\"version\":\"0.8.7\"}");
    Refused(() => OfflineSigner.Sign(keyPath, pass, invalid, PathAt("bad-manifest"), "0.8.7", now.AddDays(1), now), "duplicate manifest properties refused");
    var link=PathAt("link.tar.gz"); File.CreateSymbolicLink(link, package);
    Refused(() => OfflineSigner.Sign(keyPath, pass, link, PathAt("link"), "0.8.7", now.AddDays(1), now), "symbolic-link package refused");
    File.SetUnixFileMode(keyPath, (UnixFileMode)420);
    Refused(() => OfflineSigner.Sign(keyPath, pass, package, PathAt("public-key"), "0.8.7", now.AddDays(1), now), "non-private key file refused");
    Console.WriteLine($"{passed} checks passed; synthetic keys and packages only.");
}
finally { Array.Clear(pass); Directory.Delete(parent.FullName, true); }

sealed class FixtureWire(byte[] body) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = new ByteArrayContent(body) });
}
