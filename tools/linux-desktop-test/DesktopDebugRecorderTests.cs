using System.Net;
using System.Text;
using System.Text.Json;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Desktop;

/// <summary>The debug recording through the real host against a fake server: the file, the upload, and whose name it goes up under.</summary>
internal static class DesktopDebugRecorderTests
{
    private sealed class FakeServer : HttpMessageHandler
    {
        public List<(string Token, string Body)> Uploads { get; } = [];
        public HttpStatusCode UploadStatus { get; set; } = HttpStatusCode.OK;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            var path = request.RequestUri!.AbsolutePath;
            HttpResponseMessage Json(HttpStatusCode status, string json) => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            if (path.EndsWith("/login", StringComparison.Ordinal))
            {
                var name = body.Contains("Second", StringComparison.Ordinal) ? "Second" : "First";
                return Json(HttpStatusCode.OK, $"{{\"token\":\"synthetic-{name}\",\"username\":\"{name}\",\"user_id\":7}}");
            }
            if (path == "/api/debug/upload")
            {
                lock (Uploads) Uploads.Add((request.Headers.Authorization?.Parameter ?? "", body));
                return Json(UploadStatus, "{}");
            }
            return Json(HttpStatusCode.OK, "{}");
        }
    }

    private static LinuxDesktopHost Host(string root, FakeServer server) =>
        new(root, offline: true, apiFactory: () => new PitCrewApiClient(server) { BaseUrl = "http://127.0.0.1:9" }, retentionDelay: TimeSpan.FromHours(1));

    private static TelemetryData Frame(float speed = 40) => new()
    {
        Timestamp = DateTime.UtcNow, GameState = GameState.IngamePlaying, SessionState = SessionState.Practice, RaceState = RaceState.Racing,
        TrackName = "Track", CarName = "Car", TrackLength = 1000, Speed = speed,
    };

    private static List<JsonElement> Frames(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        return document.RootElement.EnumerateArray().Select(frame => frame.Clone()).ToList();
    }
    private static IEnumerable<JsonElement> OfType(List<JsonElement> frames, string type) => frames.Where(frame => frame.GetProperty("FrameType").GetString() == type);

    private static async Task<bool> Until(Func<bool> condition)
    {
        for (int i = 0; i < 300 && !condition(); i++) await Task.Delay(20);
        return condition();
    }

    public static async Task Run(string fixture, Action<string, bool, string?> check)
    {
        var root = Path.Combine(fixture, "debug");
        var folder = Path.Combine(fixture, "debug-files");
        var server = new FakeServer();
        var host = Host(root, server);

        check("Nothing records until asked", !host.IsDebugRecording && host.StopDebugRecording() == null, null);
        check("Upload is on by default, as on Windows", host.DebugUploadChosen, null);
        host.StartDebugRecording(folder);
        var key = host.DebugSessionKey;
        check("Recording shows as active with a key", host.IsDebugRecording && key?.StartsWith("debug_", StringComparison.Ordinal) == true, key);
        check("The bug report says a recording runs", host.BugReportContext(1, 1, 1)["debug_recording"] is Dictionary<string, object?> info && (bool)info["active"]! && (string?)info["session_key"] == key, null);
        for (int i = 0; i < 40; i++) host.ProcessFrame(Frame());
        var path = host.StopDebugRecording();
        var frames = Frames(path!);
        check("The file has a header, frames with diagnostics and a footer", OfType(frames, "header").Count() == 1 && OfType(frames, "footer").Count() == 1
            && OfType(frames, "telemetry").FirstOrDefault().GetProperty("Diag").GetProperty("DbInitialized").GetBoolean()
            && OfType(frames, "telemetry").First().GetProperty("TrackName").GetString() == "Track", path);
        check("Forty quick frames are thinned to 2 Hz", OfType(frames, "telemetry").Count() is >= 1 and <= 6, OfType(frames, "telemetry").Count().ToString());
        check("The session event is in the recording", OfType(frames, "event").Any(e => e.GetProperty("DiagEventType").GetString() == "session"), null);
        check("Saving says where the file is", host.Messages.Any(line => line.Text.Contains(Path.GetFileName(path!), StringComparison.Ordinal) && line.Text.Contains(folder, StringComparison.Ordinal)), null);
        check("Without an account nothing goes to the server", server.Uploads.Count == 0, null);
        check("The bug report shows it stopped", host.BugReportContext(1, 1, 1)["debug_recording"] is Dictionary<string, object?> stopped && !(bool)stopped["active"]! && stopped["session_key"] == null, null);

        await host.DisposeAsync(); // the frames opened a session, and an open session keeps the account as it is
        host = Host(root, server);
        await host.LoginAsync("First", "password");
        host.StartDebugRecording(folder);
        await Task.Delay(1100); // the file name is per second: two recordings in one second would share a file
        host.ProcessFrame(Frame());
        var uploaded = host.StopDebugRecording();
        check("A logged-in recording goes up under its own key and account", await Until(() => server.Uploads.Count == 1) && server.Uploads[0].Token == "synthetic-First"
            && server.Uploads[0].Body.Contains("debug_", StringComparison.Ordinal) && server.Uploads[0].Body.Contains("telemetry", StringComparison.Ordinal),
            server.Uploads.FirstOrDefault().Body?[..Math.Min(160, server.Uploads.FirstOrDefault().Body?.Length ?? 0)]);
        check("It is on disk as well", File.Exists(uploaded), uploaded);

        var uploads = server.Uploads.Count;
        server.UploadStatus = HttpStatusCode.InternalServerError;
        host.StartDebugRecording(folder);
        await Task.Delay(1100);
        host.ProcessFrame(Frame());
        var failed = host.StopDebugRecording();
        check("A failed upload is said and the file stays", await Until(() => server.Uploads.Count == uploads + 1 && host.Messages.Any(line => line.Text.Contains("frames", StringComparison.OrdinalIgnoreCase)
            && line.Text != Path.GetFileName(failed))) && File.Exists(failed), string.Join(" | ", host.Messages.TakeLast(3).Select(line => line.Text)));
        server.UploadStatus = HttpStatusCode.OK;

        host.DebugUploadChosen = false;
        uploads = server.Uploads.Count;
        host.StartDebugRecording(folder);
        await Task.Delay(1100);
        var local = host.StopDebugRecording();
        await Task.Delay(200);
        check("Upload off stays local", File.Exists(local) && server.Uploads.Count == uploads, null);
        await host.DisposeAsync();

        host = Host(root, server);
        check("Another profile has its own choice", host.DebugUploadChosen, host.ProfileName);
        await host.LoginAsync("First", "password");
        check("The choice survives a restart", !host.DebugUploadChosen, null);
        host.DebugUploadChosen = true;
        uploads = server.Uploads.Count;
        host.StartDebugRecording(folder);
        await Task.Delay(1100);
        var firstFile = Path.Combine(folder, $"pitcrew_{host.DebugSessionKey}.json");
        host.ProcessFrame(Frame());
        await host.DisposeAsync();
        check("Closing the app saves a running recording", File.Exists(firstFile) && OfType(Frames(firstFile), "footer").Count() == 1, firstFile);

        host = Host(root, server);
        await host.LoginAsync("First", "password");
        host.DebugUploadChosen = true;
        uploads = server.Uploads.Count;
        host.StartDebugRecording(folder);
        await Task.Delay(1100);
        var switched = Path.Combine(folder, $"pitcrew_{host.DebugSessionKey}.json");
        await host.LogoutAsync();
        check("Signing out ends the recording and saves it", !host.IsDebugRecording && File.Exists(switched) && host.Messages.Any(line => line.Text.Contains(Path.GetFileName(switched), StringComparison.Ordinal)), null);
        await host.LoginAsync("Second", "password");
        host.ProcessFrame(Frame());
        await Task.Delay(200);
        check("Nothing of it goes up under the next account", server.Uploads.All(upload => upload.Token != "synthetic-Second"), null);

        var blocked = Path.Combine(fixture, "a-file");
        File.WriteAllText(blocked, "not a folder");
        var fallback = Path.Combine(fixture, "fallback");
        check("A refused folder falls back to the app's own folder", host.StartDebugRecording(blocked, fallback) && host.IsDebugRecording, null);
        await Task.Delay(1100);
        var saved = host.StopDebugRecording();
        check("The fallback file is written", saved?.StartsWith(fallback, StringComparison.Ordinal) == true && File.Exists(saved), saved);
        var unmade = Path.Combine(fixture, "not-made", "data");
        var data = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        Environment.SetEnvironmentVariable("XDG_DATA_HOME", unmade);
        var before = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        LinuxFolders.EnsureAppData();
        check("A new account's data folder exists before anything asks for it", before == "" && Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) == unmade, before);
        Environment.SetEnvironmentVariable("XDG_DATA_HOME", data);
        var messages = host.Messages.Count;
        check("Two refused folders: the app goes on and says so", !host.StartDebugRecording(blocked, Path.Combine(blocked, "below")) && !host.IsDebugRecording && host.Messages.Count > messages, null);
        await host.DisposeAsync();
    }
}
