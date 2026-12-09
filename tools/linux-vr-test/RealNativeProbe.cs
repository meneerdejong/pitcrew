using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using PitCrewSharp.Services;

internal static class RealNativeProbe
{
    public static async Task<int> Run(string output)
    {
        if (!OperatingSystem.IsLinux() || Environment.GetEnvironmentVariable("PITCREW_LINUX_VR_TEST") != "1")
            throw new InvalidOperationException("This probe requires its isolated Linux container.");
        string directory = Path.Combine(AppContext.BaseDirectory, "vr");
        string helper = Path.Combine(directory, "pitcrew-vr-host"), client = Path.Combine(directory, "libopenvr_api.so");
        if (!File.Exists(helper) || !File.Exists(client)) throw new IOException("The real pinned helper/client must be adjacent to the test assembly.");
        File.SetUnixFileMode(helper, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await using var backend = new LinuxVrProcessBackend(directory);
        await using var service = new LinuxVrOverlayService(backend);
        var clock = Stopwatch.StartNew();
        bool started = await service.StartAsync();
        bool okay = !started && !service.IsSessionActive && !service.IsOverlayActive && backend.ProcessId == null
            && service.Status.Kind == LinuxVrStatusKind.RuntimeUnavailable && clock.Elapsed < TimeSpan.FromSeconds(12);
        var result = new
        {
            success = okay,
            scope = "Actual production C# process backend, native helper and official OpenVR client with no installed runtime; no compositor/headset proof",
            started, overlay_active = service.IsOverlayActive, status = service.Status.Kind.ToString(),
            service.Status.NativeError, service.Status.Message, service.Status.ClientLibraryPath,
            child_retired = backend.ProcessId == null, elapsed_ms = clock.ElapsedMilliseconds,
            helper_sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(helper))).ToLowerInvariant(),
            client_sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(client))).ToLowerInvariant()
        };
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        File.WriteAllText(output, JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine(JsonSerializer.Serialize(result));
        return okay ? 0 : 1;
    }
}
