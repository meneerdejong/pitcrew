using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PitCrewSharp.Services.Desktop;

var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
if (args.Length == 3 && args[0] == "--child" && args[2] is "fresh" or "expired" or "same")
{
    // The trusted key is passed independently of the untrusted receipt directory.
    var root = Path.GetFullPath(args[1]);
    var key = Convert.FromBase64String(await Console.In.ReadLineAsync() ?? "");
    var childId = Convert.ToHexStringLower(SHA256.HashData(key));
    using var receiptFile = File.OpenRead(Path.Combine(root, "receipt.json"));
    using var packageFile = File.OpenRead(Path.Combine(root, "package.bin"));
    var answer = await LinuxSignedUpdateReceipt.AuthenticateAsync(receiptFile, packageFile,
        () => new Dictionary<string, byte[]> { [childId] = key }, () => args[2] == "expired" ? now.AddMinutes(2) : now,
        () => args[2] == "same" ? new Version(0, 8, 7) : new Version(0, 8, 6));
    return answer?.Release.Version == new Version(0, 8, 7) ? 0 : 1;
}

int passed = 0;
void Check(bool value, string name)
{ if (!value) throw new Exception("FAIL " + name); Console.WriteLine("PASS " + name); passed++; }

using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
var spki = signer.ExportSubjectPublicKeyInfo();
var id = Convert.ToHexStringLower(SHA256.HashData(spki));
var package = Encoding.UTF8.GetBytes("synthetic receipt package; not an application\n");
// Deliberately different order and whitespace: reserialization must not change signed bytes.
var metadata = Encoding.UTF8.GetBytes($" \n{{ \"keyId\":\"{id}\", \"expires\":{now.AddMinutes(2).ToUnixTimeSeconds()}, " +
    $"\"size\":{package.Length}, \"sha256\":\"{Convert.ToHexStringLower(SHA256.HashData(package))}\", " +
    "\"version\":\"0.8.7\", \"platform\":\"linux-x64\", \"schema\":1 }\n");
var signature = signer.SignData(metadata, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
var envelope = JsonSerializer.SerializeToUtf8Bytes(new { metadata = Convert.ToBase64String(metadata), signature = Convert.ToBase64String(signature) });
var keys = new Dictionary<string, byte[]> { [id] = spki };
using var client = new HttpClient(new Wire(envelope)) { Timeout = Timeout.InfiniteTimeSpan };
var original = await LinuxSignedChannel.CheckAsync(client, keys, new Version(0, 8, 6), () => now, TimeSpan.FromSeconds(3), default);
Check(original != null, "actual signed channel verifies synthetic offer");
var receipt = LinuxSignedUpdateReceipt.Export(original!);
using (var doc = JsonDocument.Parse(receipt))
    Check(Convert.FromBase64String(doc.RootElement.GetProperty("metadata").GetString()!).SequenceEqual(metadata) &&
          Convert.FromBase64String(doc.RootElement.GetProperty("signature").GetString()!).SequenceEqual(signature) &&
          doc.RootElement.EnumerateObject().Count() == 2, "receipt preserves signed bytes and contains no trust key");

async Task<LinuxSignedReceiptVerification?> Read(byte[] signed, byte[] data,
    Func<IReadOnlyDictionary<string, byte[]>>? trust = null, Func<DateTimeOffset>? clock = null,
    Func<Version>? installed = null, CancellationToken token = default)
{
    using var r = new MemoryStream(signed, writable: false); using var p = new MemoryStream(data, writable: false);
    return await LinuxSignedUpdateReceipt.AuthenticateAsync(r, p, trust ?? (() => keys), clock ?? (() => now),
        installed ?? (() => new Version(0, 8, 6)), token);
}
Check((await Read(receipt, package))?.Release.Version == new Version(0, 8, 7), "valid receipt and package are reauthenticated");
Check(await Read(receipt, package, () => new Dictionary<string, byte[]>()) == null, "empty trust rejects receipt");
var otherSpki = other.ExportSubjectPublicKeyInfo(); var otherId = Convert.ToHexStringLower(SHA256.HashData(otherSpki));
Check(await Read(receipt, package, () => new Dictionary<string, byte[]> { [otherId] = otherSpki }) == null, "different key rejects receipt");
using (var wrongCurve = ECDsa.Create(ECCurve.NamedCurves.nistP384))
{
    var wrongSpki = wrongCurve.ExportSubjectPublicKeyInfo();
    var wrongId = Convert.ToHexStringLower(SHA256.HashData(wrongSpki));
    var wrongMetadata = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(metadata).Replace(id, wrongId, StringComparison.Ordinal));
    Check(LinuxSignedRelease.VerifyMetadata(wrongMetadata, new byte[64], new Dictionary<string, byte[]> { [wrongId] = wrongSpki },
        now, new Version(0, 8, 6)) == null, "wrong named curve is refused without throwing");
}
// Some crypto backends canonicalize explicit P-256 parameters to a named curve or do not support
// exporting them. Only exercise the no-OID path if an imported SPKI actually retains that form.
try
{
    using var explicitSigner = ECDsa.Create(signer.ExportExplicitParameters(true));
    var explicitSpki = explicitSigner.ExportSubjectPublicKeyInfo();
    using var inspected = ECDsa.Create(); inspected.ImportSubjectPublicKeyInfo(explicitSpki, out var consumed);
    if (consumed == explicitSpki.Length && inspected.ExportParameters(false).Curve.Oid?.Value == null)
    {
        var explicitId = Convert.ToHexStringLower(SHA256.HashData(explicitSpki));
        var explicitMetadata = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(metadata).Replace(id, explicitId, StringComparison.Ordinal));
        var explicitSignature = explicitSigner.SignData(explicitMetadata, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        Check(LinuxSignedRelease.VerifyMetadata(explicitMetadata, explicitSignature,
            new Dictionary<string, byte[]> { [explicitId] = explicitSpki }, now, new Version(0, 8, 6)) == null,
            "explicit P-256 key without a named OID is refused without throwing");
    }
    else Console.WriteLine("SKIP explicit no-OID key: backend canonicalizes the curve");
}
catch (Exception error) when (error is CryptographicException or NotSupportedException)
{ Console.WriteLine("SKIP explicit no-OID key: backend does not support it"); }
Check(await Read(receipt, package, clock: () => now.AddMinutes(2)) == null, "expired receipt is rejected");
Check(await Read(receipt, package, installed: () => new Version(0, 8, 7)) == null, "same-version replay is rejected");
Check(await Read(receipt, package, installed: () => new Version(0, 8, 8)) == null, "downgrade is rejected");
Check(await Read([], package) == null, "missing receipt is rejected");
Check(await Read(new byte[LinuxSignedChannel.MaximumEnvelopeBytes + 1], package) == null, "oversized receipt is rejected");
using (var r = new CountingStream(new byte[LinuxSignedChannel.MaximumEnvelopeBytes + 500]))
using (var p = new CountingStream(package))
{
    Check(await LinuxSignedUpdateReceipt.AuthenticateAsync(r, p, () => keys, () => now, () => new Version(0, 8, 6)) == null &&
          r.BytesRead == LinuxSignedChannel.MaximumEnvelopeBytes + 1 && p.BytesRead == 0,
          "receipt reads stop at the size limit plus one byte");
}
var m64 = Convert.ToBase64String(metadata); var s64 = Convert.ToBase64String(signature);
Check(await Read(Encoding.UTF8.GetBytes($"{{\"metadata\":\"{m64}\",\"metadata\":\"{m64}\",\"signature\":\"{s64}\"}}"), package) == null,
    "duplicate receipt fields are rejected");
Check(await Read(Encoding.UTF8.GetBytes($"{{\"metadata\":\"{m64}\",\"signature\":\"{s64}\",\"extra\":0}}"), package) == null,
    "extra receipt fields are rejected");
Check(await Read(Encoding.UTF8.GetBytes($"{{\"metadata\":\"{m64} \",\"signature\":\"{s64}\"}}"), package) == null,
    "noncanonical base64 is rejected");
var badMetadata = metadata.ToArray(); badMetadata[0] ^= 1;
byte[] MakeReceipt(byte[] m, byte[] sig) => JsonSerializer.SerializeToUtf8Bytes(new { metadata = Convert.ToBase64String(m), signature = Convert.ToBase64String(sig) });
Check(await Read(MakeReceipt(badMetadata, signature), package) == null, "changed signed bytes are rejected");
var changedExpiry = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(metadata).Replace("1800000120", "1800000121", StringComparison.Ordinal));
Check(!changedExpiry.SequenceEqual(metadata) && await Read(MakeReceipt(changedExpiry, signature), package) == null,
    "valid metadata with modified expiry cannot reuse the signature");
var badSignature = signature.ToArray(); badSignature[0] ^= 1;
Check(await Read(MakeReceipt(metadata, badSignature), package) == null, "changed signature is rejected");
var badPackage = package.ToArray(); badPackage[0] ^= 1;
Check(await Read(receipt, badPackage) == null, "changed package bytes are rejected");
Check(await Read(receipt, package[..^1]) == null, "truncated package is rejected");
Check(await Read(receipt, [.. package, 0]) == null, "oversized package is rejected");
using (var r = new MemoryStream(receipt))
using (var p = new CountingStream([.. package, .. new byte[500]]))
{
    Check(await LinuxSignedUpdateReceipt.AuthenticateAsync(r, p, () => keys, () => now, () => new Version(0, 8, 6)) == null &&
          p.BytesRead == package.Length + 1, "extra package reads stop at the signed length plus one byte");
}
using (var r = new MemoryStream(receipt))
using (var p = new CountingStream(package))
{
    Check(await LinuxSignedUpdateReceipt.AuthenticateAsync(r, p, () => new Dictionary<string, byte[]>(), () => now,
          () => new Version(0, 8, 6)) == null && p.BytesRead == 0, "missing trust does not read the package");
}
using (var r = new MemoryStream(receipt))
using (var p = new MemoryStream(package))
{ p.Position = 1; Check(await LinuxSignedUpdateReceipt.AuthenticateAsync(r, p, () => keys, () => now, () => new Version(0, 8, 6)) == null,
    "package stream must begin at zero"); }
using (var stop = new CancellationTokenSource())
{ stop.Cancel(); try { await Read(receipt, package, token: stop.Token); throw new Exception("Cancellation accepted"); }
  catch (OperationCanceledException) { Check(true, "caller cancellation propagates"); } }
using (var stop = new CancellationTokenSource())
using (var r = new MemoryStream(receipt))
using (var p = new CancellationEofStream())
{
    var pending = LinuxSignedUpdateReceipt.AuthenticateAsync(r, p, () => keys, () => now, () => new Version(0, 8, 6), stop.Token);
    await p.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); stop.Cancel();
    try { await pending; throw new Exception("Cancellation during package read accepted"); }
    catch (OperationCanceledException) { Check(true, "caller cancellation propagates even if a package stream returns EOF"); }
}
using (var r = new CancellationEofStream())
using (var p = new MemoryStream(package))
using (var stop = new CancellationTokenSource())
{
    var pending = LinuxSignedUpdateReceipt.AuthenticateAsync(r, p, () => keys, () => now, () => new Version(0, 8, 6), stop.Token);
    await r.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); stop.Cancel();
    try { await pending; throw new Exception("Cancellation during receipt read accepted"); }
    catch (OperationCanceledException) { Check(true, "caller cancellation propagates even if a receipt stream returns EOF"); }
}
using (var stop = new CancellationTokenSource())
using (var r = new MemoryStream(receipt))
using (var p = new CancellationIoStream())
{
    var pending = LinuxSignedUpdateReceipt.AuthenticateAsync(r, p, () => keys, () => now, () => new Version(0, 8, 6), stop.Token);
    await p.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); stop.Cancel();
    try { await pending; throw new Exception("Cancellation with I/O error accepted"); }
    catch (OperationCanceledException) { Check(true, "caller cancellation takes precedence over an I/O failure"); }
}

// Hold the actual package read to prove checks after I/O use a fresh trust snapshot and clock.
DateTimeOffset dynamicNow = now;
Version dynamicVersion = new(0, 8, 6);
async Task<LinuxSignedReceiptVerification?> DuringRead(Action change)
{
    using var r = new MemoryStream(receipt); using var p = new BlockingStream(package);
    var task = LinuxSignedUpdateReceipt.AuthenticateAsync(r, p, () => keys, () => dynamicNow, () => dynamicVersion);
    await p.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); change(); p.Release.TrySetResult();
    return await task;
}
Check(await DuringRead(() => keys.Clear()) == null, "key revocation while reading is rechecked");
keys[id] = spki;
Check(await DuringRead(() => dynamicNow = now.AddMinutes(2)) == null, "expiry while reading is rechecked");
dynamicNow = now;
Check(await DuringRead(() => dynamicVersion = new Version(0, 8, 7)) == null, "installed version while reading is rechecked");
dynamicVersion = new Version(0, 8, 6);
using (var r = new MemoryStream(receipt))
using (var p = new BlockingStream(package))
{
    var task = LinuxSignedUpdateReceipt.AuthenticateAsync(r, p, () => keys, () => now,
        () => dynamicVersion, TimeSpan.FromMilliseconds(50), default);
    await p.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Check(await task.WaitAsync(TimeSpan.FromSeconds(5)) == null, "deadline stops a cooperatively stalled package stream");
}
using (var r = new BlockingStream(receipt))
using (var p = new MemoryStream(package))
{
    var task = LinuxSignedUpdateReceipt.AuthenticateAsync(r, p, () => keys, () => now,
        () => dynamicVersion, TimeSpan.FromMilliseconds(50), default);
    await r.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Check(await task.WaitAsync(TimeSpan.FromSeconds(5)) == null, "deadline stops a cooperatively stalled receipt stream");
}
using (var r = new MemoryStream(receipt))
using (var p = new DeniedStream())
    Check(await LinuxSignedUpdateReceipt.AuthenticateAsync(r, p, () => keys, () => now, () => dynamicVersion) == null,
        "unreadable package is refused without success");

var directory = Directory.CreateTempSubdirectory("pitcrew-signed-receipt-");
try
{
    async Task<int> Restart(byte[] storedReceipt, byte[] storedPackage, byte[] untrustedPublic, byte[] trustedPublic, string mode = "fresh")
    {
        File.WriteAllBytes(Path.Combine(directory.FullName, "public.der"), untrustedPublic);
        File.WriteAllBytes(Path.Combine(directory.FullName, "receipt.json"), storedReceipt);
        File.WriteAllBytes(Path.Combine(directory.FullName, "package.bin"), storedPackage);
        using var child = Process.Start(new ProcessStartInfo("dotnet") { ArgumentList = { typeof(Program).Assembly.Location,
            "--child", directory.FullName, mode }, UseShellExecute = false, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true })!;
        try
        {
            await child.StandardInput.WriteLineAsync(Convert.ToBase64String(trustedPublic)); child.StandardInput.Close();
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            return child.ExitCode;
        }
        finally
        {
            if (!child.HasExited) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(); }
        }
    }
    Check(await Restart(receipt, package, spki, spki) == 0,
        "a fresh process reauthenticates receipt and package using a separately supplied public pin");
    var attackerMetadata = JsonSerializer.SerializeToUtf8Bytes(new { schema = 1, platform = "linux-x64", version = "0.8.7",
        sha256 = Convert.ToHexStringLower(SHA256.HashData(package)), size = package.Length,
        expires = now.AddMinutes(2).ToUnixTimeSeconds(), keyId = otherId });
    var attackerSignature = other.SignData(attackerMetadata, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    Check(await Restart(MakeReceipt(attackerMetadata, attackerSignature), package, otherSpki, spki) == 1,
        "replacing the receipt directory's public key and receipt cannot replace the independent pin");
    Check(await Restart(receipt, badPackage, spki, spki) == 1, "changed package is refused after process restart");
    Check(await Restart(receipt, package, spki, spki, "expired") == 1, "expired receipt is refused after process restart");
    Check(await Restart(receipt, package, spki, spki, "same") == 1, "same-version replay is refused after process restart");
}
finally { directory.Delete(recursive: true); }
Console.WriteLine($"{passed} passed; synthetic keys, package and in-memory transport only");
return 0;

sealed class Wire(byte[] bytes) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = new ByteArrayContent(bytes) });
}

sealed class BlockingStream(byte[] bytes) : MemoryStream(bytes, writable: false)
{
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
    { Entered.TrySetResult(); await Release.Task.WaitAsync(token); return await base.ReadAsync(buffer, token); }
}

sealed class CountingStream(byte[] bytes) : MemoryStream(bytes, writable: false)
{
    public int BytesRead { get; private set; }
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
    { int read = await base.ReadAsync(buffer, token); BytesRead += read; return read; }
}

sealed class CancellationEofStream() : MemoryStream(new byte[1], writable: false)
{
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
    {
        Entered.TrySetResult();
        try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
        catch (OperationCanceledException) { return 0; }
        return 0;
    }
}

sealed class DeniedStream() : MemoryStream(new byte[1], writable: false)
{
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) =>
        ValueTask.FromException<int>(new UnauthorizedAccessException("synthetic"));
}

sealed class CancellationIoStream() : MemoryStream(new byte[1], writable: false)
{
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
    {
        Entered.TrySetResult();
        try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
        catch (OperationCanceledException) { throw new IOException("synthetic cancellation-related I/O failure"); }
        return 0;
    }
}
