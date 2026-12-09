using System.Net;
using System.Text;
using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Core.Timing;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Desktop;

/// <summary>The delta rival through the real host, with the server's lap as JSON.</summary>
internal static class DesktopRivalTests
{
    private sealed class Server : HttpMessageHandler
    {
        public string Trace = "";
        public TaskCompletionSource? Hold;
        public int TraceCalls;
        public string FastestLap = "{}";
        public readonly List<string> Fastest = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/login") return Json("{\"token\":\"synthetic\",\"username\":\"Driver\",\"user_id\":1}");
            if (path.EndsWith("/lap-trace", StringComparison.Ordinal))
            {
                TraceCalls++;
                if (Hold is { } hold) await hold.Task;
                return Json(Trace);
            }
            if (path.EndsWith("/fastest-lap", StringComparison.Ordinal)) { lock (Fastest) Fastest.Add(request.RequestUri.Query); return Json(FastestLap); }
            return Json("{}");
        }
        private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private static string Lap(float length, float seconds)
    {
        var points = Enumerable.Range(0, 100).Select(i => $"[{(i * length / 99).ToString(System.Globalization.CultureInfo.InvariantCulture)},{(i * seconds / 99).ToString(System.Globalization.CultureInfo.InvariantCulture)}]");
        return $"{{\"lap_time\":{seconds.ToString(System.Globalization.CultureInfo.InvariantCulture)},\"track_length\":{length.ToString(System.Globalization.CultureInfo.InvariantCulture)},\"trace\":[{string.Join(",", points)}]}}";
    }

    private static TelemetryData Frame(string track) => new()
    {
        Timestamp = DateTime.UtcNow, GameState = GameState.IngamePlaying, SessionState = SessionState.Practice, RaceState = RaceState.Racing,
        TrackName = track, TrackVariation = "GP", CarName = "Car", TrackLength = 3000, Speed = 40,
    };

    private static DeltaTimer Timer(LinuxDesktopHost host) => (DeltaTimer)typeof(LinuxDesktopHost).GetField("_delta", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(host)!;

    private static string? CornerRival(LinuxDesktopHost host) => (string?)typeof(CornerCoach).GetField("_rivalName", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(host.Engine.CornerCoach);
    private static string Record(string name, int user)
    {
        var points = Enumerable.Range(0, 60).Select(i => $"{{\"dist\":{i * 50},\"speed\":180,\"t\":1,\"b\":0,\"s\":0,\"g\":4,\"x\":{i},\"z\":0}}");
        return $"{{\"username\":\"{name}\",\"user_id\":{user},\"lap_time\":100,\"points\":[{string.Join(",", points)}]}}";
    }

    private static async Task CornerRivals(string fixture, Action<string, bool, string?> check)
    {
        var server = new Server { FastestLap = Record("Fastest One", 9) };
        await using var host = new LinuxDesktopHost(Path.Combine(fixture, "corner-rival"), offline: false, apiFactory: () => new PitCrewApiClient(server) { BaseUrl = "http://127.0.0.1:9" }, retentionDelay: TimeSpan.FromHours(1), autoChampionshipSync: false);
        await host.LoginAsync("Driver", "synthetic");
        host.UpdateSettings(s => { s.VoicesEnabled = false; s.Game = "AMS2"; });
        host.ProcessFrame(Frame("Spa"), "AMS2");
        for (var i = 0; i < 300 && CornerRival(host) == null; i++) await Task.Delay(10);
        check("Jack gets the fastest lap on record as his corner rival", CornerRival(host) == "Fastest One" && server.Fastest.Single().Contains("wet=0", StringComparison.Ordinal), string.Join(" ", server.Fastest));
        host.ProcessFrame(new TelemetryData { GameState = GameState.Exited }, "AMS2");

        server.FastestLap = "{\"no_data\":true}";
        var wet = Frame("Spa"); wet.RainDensity = .8f;
        host.ProcessFrame(wet, "AMS2");
        for (var i = 0; i < 300 && server.Fastest.Count < 2; i++) await Task.Delay(10);
        await Task.Delay(100);
        check("In the rain a dry record is no yardstick, and there is none", CornerRival(host) == null && server.Fastest[1].Contains("wet=1", StringComparison.Ordinal), string.Join(" ", server.Fastest));
        host.ProcessFrame(new TelemetryData { GameState = GameState.Exited }, "AMS2");

        server.FastestLap = "{\"username\":\"Short\",\"lap_time\":100,\"points\":[{\"dist\":1,\"x\":0,\"z\":0}]}";
        host.ProcessFrame(Frame("Spa"), "AMS2");
        for (var i = 0; i < 300 && server.Fastest.Count < 3; i++) await Task.Delay(10);
        await Task.Delay(100);
        check("A lap that does not cover the track is not used", CornerRival(host) == null, null);
    }

    public static async Task Run(string fixture, Action<string, bool, string?> check)
    {
        await CornerRivals(fixture, check);
        var server = new Server { Trace = Lap(3000, 100) };
        var root = Path.Combine(fixture, "rival");
        LinuxDesktopHost Make() => new(root, offline: false, apiFactory: () => new PitCrewApiClient(server) { BaseUrl = "http://127.0.0.1:9" }, retentionDelay: TimeSpan.FromHours(1), autoChampionshipSync: false);
        var host = Make();
        await host.LoginAsync("Driver", "synthetic");
        host.UpdateSettings(s => { s.VoicesEnabled = false; s.Game = "AMS2"; });
        var rival = new DeltaRival("Rival", 5, 77, "Spa", "GT3", 105);
        check("The rival mode can be chosen", host.SetDeltaMode(host.ProfileToken, DeltaMode.OtherPlayer), null);
        check("A rival without a lap time is refused", !host.SetRival(host.ProfileToken, rival with { BestLap = 0 }), null);
        check("A rival is taken", host.SetRival(host.ProfileToken, rival) && host.Rival == rival, null);
        var load = await host.LoadRivalTraceAsync(host.ProfileToken);
        check("The lap becomes a trace and its time replaces the listed one", load == DeltaRivalLoad.Loaded && host.RivalTracePoints > 0 && host.Rival!.BestLap == 100, load.ToString());
        check("The delta holds the rival's trace", Timer(host).OtherPlayer != null && Timer(host).OtherPlayerLapTime == 100, null);

        host.ProcessFrame(Frame("Monza"), "AMS2");
        check("On another track the rival's lap is not used", Timer(host).OtherPlayer == null && Timer(host).OtherPlayerLapTime == 0, null);
        check("It says so", host.Messages.Any(m => m.Text.Contains("Spa", StringComparison.Ordinal)), null);
        check("Loading on another track is refused", await host.LoadRivalTraceAsync(host.ProfileToken) == DeltaRivalLoad.OtherTrack, null);
        host.ProcessFrame(new TelemetryData { GameState = GameState.Exited }, "AMS2");

        host.ProcessFrame(Frame("Spa"), "AMS2");
        for (var i = 0; i < 200 && Timer(host).OtherPlayer == null; i++) await Task.Delay(10);
        check("Back on the rival's track the trace applies again", Timer(host).OtherPlayer != null, null);
        host.ProcessFrame(new TelemetryData { GameState = GameState.Exited }, "AMS2");

        await host.DisposeAsync();
        host = Make();
        await host.LoginAsync("Driver", "synthetic");
        check("The rival and the mode survive a restart", host.Rival is { Name: "Rival", SessionId: 77, BestLap: 100 } && host.SelectedDeltaMode == DeltaMode.OtherPlayer, host.Rival?.ToString());

        server.Trace = "{\"trace\":[[0,0],[10,1]],\"lap_time\":100,\"track_length\":3000}";
        check("A short lap falls back to the lap time", await host.LoadRivalTraceAsync(host.ProfileToken) == DeltaRivalLoad.Estimated && Timer(host).OtherPlayer == null, null);
        server.Trace = "{\"error\":\"no\"}";
        check("An answer without a lap falls back too", await host.LoadRivalTraceAsync(host.ProfileToken) == DeltaRivalLoad.Estimated, null);

        server.Trace = Lap(3000, 100);
        server.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = host.LoadRivalTraceAsync(host.ProfileToken);
        host.SetRival(host.ProfileToken, rival with { UserId = 6, SessionId = 88 });
        server.Hold.TrySetResult(); server.Hold = null;
        check("A late lap of the previous rival is dropped", await slow == DeltaRivalLoad.Stale && host.RivalTracePoints == 0, null);

        var profile = host.ProfileToken;
        server.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var late = host.LoadRivalTraceAsync(profile);
        await host.LogoutAsync();
        server.Hold.TrySetResult(); server.Hold = null;
        check("A late lap cannot reach the next profile", await late == DeltaRivalLoad.Stale && host.Rival == null, null);
        check("Another profile does not see the rival", !host.SetRival(profile, rival), null);
        await host.DisposeAsync();
    }
}
