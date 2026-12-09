using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using PitCrewSharp.Services;

if (!OperatingSystem.IsLinux()) { Console.Error.WriteLine("Linux runtime required"); return 2; }
if (args.Length > 0 && args[0] == "--worker")
{
    var folder = args[1];
    var number = int.Parse(args[2]);
    Configure(folder);
    File.WriteAllText(Path.Combine(folder, $"ready-{number}"), "ready");
    var wait = Stopwatch.StartNew();
    while (!File.Exists(Path.Combine(folder, "go")))
    {
        if (wait.Elapsed.TotalSeconds > 15) return 3;
        await Task.Delay(1);
    }
    try
    {
        var ciphertext = Protect("synthetic-regression-" + number, folder);
        File.WriteAllText(Path.Combine(folder, $"cipher-{number}.json"), JsonSerializer.Serialize(ciphertext));
        return 0;
    }
    catch (CryptographicException) { return 4; }
}

var evidence = Path.GetFullPath(args.Length == 0 ? Directory.GetCurrentDirectory() : args[0]);
var root = Path.Combine(evidence, "key-regression-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
var results = new List<string>();
for (int round = 0; round < 6; round++)
{
    var folder = Path.Combine(root, "round-" + round);
    Directory.CreateDirectory(folder);
    var children = Enumerable.Range(0, 8).Select(index => Start(folder, index)).ToArray();
    var ready = Stopwatch.StartNew();
    while (Enumerable.Range(0, 8).Any(index => !File.Exists(Path.Combine(folder, $"ready-{index}"))))
    {
        if (ready.Elapsed.TotalSeconds > 20) throw new TimeoutException("Concurrent key workers did not become ready");
        await Task.Delay(5);
    }
    File.WriteAllText(Path.Combine(folder, "go"), "go");
    await Task.WhenAll(children.Select(child => child.WaitForExitAsync()));
    if (children.Any(child => child.ExitCode != 0)) throw new Exception("A concurrent key worker failed");
    Configure(folder);
    var keyPath = Path.Combine(folder, "data", "PitCrew", "api-keys.key");
    var original = File.ReadAllBytes(keyPath);
    if (original.Length != 32) throw new Exception("Incomplete encryption key was published");
    for (int index = 0; index < 8; index++)
    {
        var ciphertext = JsonSerializer.Deserialize<string>(File.ReadAllText(Path.Combine(folder, $"cipher-{index}.json")))!;
        if (Unprotect(ciphertext, folder) != "synthetic-regression-" + index)
            throw new Exception("Concurrent writers used different encryption keys");
    }
    if (!original.SequenceEqual(File.ReadAllBytes(keyPath))) throw new Exception("Encryption key changed during reads");
    File.SetUnixFileMode(keyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
    var first = JsonSerializer.Deserialize<string>(File.ReadAllText(Path.Combine(folder, "cipher-0.json")))!;
    if (Unprotect(first, folder) != "synthetic-regression-0" ||
        File.GetUnixFileMode(keyPath) != (UnixFileMode.UserRead | UnixFileMode.UserWrite))
        throw new Exception("Existing key permissions were not tightened without changing its value");
    File.WriteAllBytes(keyPath, [1, 2, 3]);
    bool refused = false;
    try { Protect("synthetic-new-value", folder); } catch (CryptographicException) { refused = true; }
    if (!refused || !File.ReadAllBytes(keyPath).SequenceEqual(new byte[] { 1, 2, 3 }))
        throw new Exception("A damaged key was silently replaced");
    File.Delete(keyPath);
    var outside = Path.Combine(folder, "outside-key");
    File.WriteAllBytes(outside, original);
    File.SetUnixFileMode(outside, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
    File.CreateSymbolicLink(keyPath, outside);
    refused = false;
    try { Protect("synthetic-new-value", folder); } catch (CryptographicException) { refused = true; }
    if (!refused || File.GetUnixFileMode(outside) != (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead))
        throw new Exception("A linked key changed a different file");
    results.Add($"round {round}: 8 concurrent processes, stable key, private permissions, damaged/link protection");
    foreach (var child in children) child.Dispose();
}
File.WriteAllText(Path.Combine(root, "result.json"), JsonSerializer.Serialize(new { Passed = results.Count, Failures = 0, Checks = results },
    new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine($"{results.Count} concurrency rounds passed (48 child processes); evidence {root}");
return 0;

static void Configure(string folder)
{
    var home = Path.Combine(folder, "home");
    var data = Path.Combine(folder, "data");
    Directory.CreateDirectory(home); Directory.CreateDirectory(data);
    Environment.SetEnvironmentVariable("HOME", home);
    Environment.SetEnvironmentVariable("XDG_DATA_HOME", data);
}

static Process Start(string folder, int number)
{
    var info = new ProcessStartInfo("dotnet") { UseShellExecute = false };
    info.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
    info.ArgumentList.Add("--worker"); info.ArgumentList.Add(folder); info.ArgumentList.Add(number.ToString());
    info.Environment["HOME"] = Path.Combine(folder, "home");
    info.Environment["XDG_DATA_HOME"] = Path.Combine(folder, "data");
    return Process.Start(info) ?? throw new Exception("Could not start concurrent key worker");
}

// Use the existing path seam: changing HOME after .NET has cached special folders is not an isolation mechanism.
static string Protect(string text, string folder) => Invoke("Protect", System.Text.Encoding.UTF8.GetBytes(text), folder);
static string Unprotect(string text, string folder) => Invoke("Unprotect", text, folder);
static string Invoke(string method, object value, string folder)
{
    var key = typeof(ApiKeyProtector).GetNestedType("LocalKey", BindingFlags.NonPublic)!;
    var call = key.GetMethod(method, BindingFlags.NonPublic | BindingFlags.Static, null,
        [value.GetType(), typeof(string)], null)!;
    try { return (string)call.Invoke(null, [value, Path.Combine(folder, "data", "PitCrew", "api-keys.key")])!; }
    catch (TargetInvocationException error) when (error.InnerException is CryptographicException)
    { throw error.InnerException; }
}
