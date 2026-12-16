using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

if (args.Length != 1) throw new ArgumentException("Pass the built LinuxReleaseVerify.dll path.");
if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Linux is required.");
string verifier = Path.GetFullPath(args[0]);
var root = Directory.CreateTempSubdirectory("pitcrew-release-verify-test-");
File.SetUnixFileMode(root.FullName, (UnixFileMode)448);
using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
var pub = key.ExportSubjectPublicKeyInfo();
var id = Convert.ToHexStringLower(SHA256.HashData(pub));
var package = Encoding.UTF8.GetBytes("synthetic package bytes, never extracted or executed");
var dir = root.FullName;
string At(string p) => Path.Combine(dir, p);
var future = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();
int checks = 0;
void Check(bool ok, string description)
{ if (!ok) throw new Exception("FAIL " + description); Console.WriteLine("PASS " + description); checks++; }
byte[] Meta(long? expiry = null, string platform = "linux-x64") => JsonSerializer.SerializeToUtf8Bytes(new {
    schema = 1, platform, version = "0.8.9", sha256 = Convert.ToHexStringLower(SHA256.HashData(package)),
    size = package.Length, expires = expiry ?? future, keyId = id });
byte[] Envelope(byte[] meta, byte[] signature) => JsonSerializer.SerializeToUtf8Bytes(new {
    metadata = Convert.ToBase64String(meta), signature = Convert.ToBase64String(signature) });
void Reset(byte[]? metadata = null)
{
    var meta = metadata ?? Meta();
    var sig = key.SignData(meta, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    File.WriteAllBytes(At("package.tar.gz"), package);
    File.WriteAllBytes(At("metadata.json"), meta); File.WriteAllBytes(At("metadata.sig"), sig);
    File.WriteAllBytes(At("channel-envelope.json"), Envelope(meta, sig));
    File.WriteAllBytes(At("public-key.spki.der"), pub);
    File.WriteAllText(At("READY"), "signed-release-v1\n");
}
async Task<(int Exit, string Output)> Run(params string[] arguments)
{
    var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true };
    start.ArgumentList.Add(verifier);
    foreach (var a in arguments) start.ArgumentList.Add(a);
    using var p = Process.Start(start)!;
    var stdout = p.StandardOutput.ReadToEndAsync(); var stderr = p.StandardError.ReadToEndAsync();
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    try { await p.WaitForExitAsync(timeout.Token); }
    catch { p.Kill(entireProcessTree: true); await p.WaitForExitAsync(); throw; }
    var output = await stdout; var error = await stderr;
    if (p.ExitCode != 0 && output.Length != 0) throw new Exception("Failure printed a successful JSON report.");
    return (p.ExitCode, output);
}
string[] Bundle(params string[] extra) => ["bundle", dir, "--public-key", At("trusted.der"), "--fingerprint", id, ..extra];
async Task Reject(string name) => Check((await Run(Bundle())).Exit == 1, name);
try
{
    File.WriteAllBytes(At("trusted.der"), pub); Reset();
    var success = await Run(Bundle());
    using (var report = JsonDocument.Parse(success.Output))
        Check(success.Exit == 0 && report.RootElement.GetProperty("version").GetString() == "0.8.9" &&
            report.RootElement.GetProperty("keyId").GetString() == id, "bundle reports authenticated release identity");
    Check((await Run("package", At("package.tar.gz"), At("channel-envelope.json"), "--expected-version", "0.8.9",
        "--public-key", At("trusted.der"), "--fingerprint", id)).Exit == 0, "first installation verifies without extracting or running package");
    Check((await Run(Bundle("--expected-version", "0.8.8"))).Exit == 1, "wrong requested version refused");
    Check((await Run("package", At("package.tar.gz"), At("channel-envelope.json"))).Exit == 2, "first installation requires explicit expected version");
    Check((await Run("bundle", dir)).Exit == 1, "empty product trust refuses release");
    Check((await Run("bundle", dir, "--public-key", At("trusted.der"))).Exit == 2, "public key without independent fingerprint refused");
    Check((await Run(Bundle("--fingerprint", id))).Exit == 2, "duplicate options refused");
    var changed = package.ToArray(); changed[0] ^= 1; File.WriteAllBytes(At("package.tar.gz"), changed);
    await Reject("one-bit package modification refused"); Reset();
    File.AppendAllText(At("package.tar.gz"), "extra"); await Reject("appended package bytes refused"); Reset();
    var sig = File.ReadAllBytes(At("metadata.sig")); sig[0] ^= 1;
    File.WriteAllBytes(At("metadata.sig"), sig); File.WriteAllBytes(At("channel-envelope.json"), Envelope(Meta(), sig));
    await Reject("matching envelope with invalid ECDSA signature refused"); Reset();
    File.WriteAllText(At("metadata.json"), "{}"); await Reject("loose metadata differing from signed envelope refused"); Reset();
    File.WriteAllBytes(At("metadata.sig"), new byte[64]); await Reject("loose signature differing from envelope refused"); Reset();
    Reset(Meta(DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeSeconds())); await Reject("correct signature with expired metadata refused"); Reset();
    Reset(Meta(platform: "windows-x64")); await Reject("correct signature for wrong platform refused"); Reset();
    var duplicate = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(Meta()).Replace("{", "{\"schema\":1,"));
    Reset(duplicate); await Reject("signed duplicate JSON metadata fields refused"); Reset();
    File.WriteAllText(At("channel-envelope.json"), new string('x', 8193)); await Reject("oversized envelope refused"); Reset();
    File.WriteAllText(At("READY"), "signed-release-v1\nextra"); await Reject("incorrect completion marker refused"); Reset();
    File.WriteAllBytes(At("public-key.spki.der"), [1,2,3]); await Reject("bundle cannot substitute trusted public key"); Reset();
    using (var other = ECDsa.Create(ECCurve.NamedCurves.nistP256))
    {
        var otherPub = other.ExportSubjectPublicKeyInfo(); File.WriteAllBytes(At("trusted.der"), otherPub);
        await Reject("independent fingerprint rejects substituted key");
        var otherId = Convert.ToHexStringLower(SHA256.HashData(otherPub));
        Check((await Run("bundle", dir, "--public-key", At("trusted.der"), "--fingerprint", otherId)).Exit == 1,
            "different valid trusted key rejects original signature");
        File.WriteAllBytes(At("trusted.der"), pub);
    }
    File.Delete(At("package.tar.gz")); File.CreateSymbolicLink(At("package.tar.gz"), At("metadata.json"));
    await Reject("linked package refused"); File.Delete(At("package.tar.gz")); Reset();
    File.Delete(At("package.tar.gz"));
    if (Native.Mkfifo(At("package.tar.gz"), 384) != 0) throw new IOException("mkfifo failed");
    await Reject("FIFO package refused without blocking"); File.Delete(At("package.tar.gz")); Reset();
    Check(File.ReadAllBytes(At("package.tar.gz")).SequenceEqual(package), "verification left package untouched");
    Console.WriteLine($"{checks} checks passed; all signing keys existed only in test process memory.");
}
finally { root.Delete(recursive: true); }
internal static class Native
{ [DllImport("libc", EntryPoint = "mkfifo", SetLastError = true)] internal static extern int Mkfifo(string path, uint mode); }
