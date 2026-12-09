using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Desktop;
using PitCrewSharp.Services.Localization;

/// <summary>The track-limit observations on the frame, through the real host into the recording, and what the measurements window shows.</summary>
internal static class DesktopTrackLimitsTests
{
    private static TelemetryData Frame(GameState state = GameState.IngamePlaying) => new()
    {
        Timestamp = DateTime.UtcNow, GameState = state, SessionState = SessionState.Practice, RaceState = RaceState.Racing,
        TrackName = "Track", TrackVariation = "GP", CarName = "Car", TrackLength = 1000, Speed = 40, TyresOut = 3, Version = 7, SequenceNumber = 12,
        LapInvalidated = true, CrashState = 2, Terrain = [1u, 2u, 3u, 4u], BuildVersion = 1234,
    };

    public static async Task Run(string fixture, Action<string, bool, string?> check)
    {
        LocalizationService.Instance.SetLanguage("en");
        long clock = 1000;
        var noCsp = new DesktopTrackLimits.AcSnapshot((string _, string? _, string _, out TrackLimitTelemetry? snapshot) => { snapshot = null; return false; });
        using (var limits = new DesktopTrackLimits(noCsp, _ => { }, () => null, () => clock))
        {
            var ams2 = Frame();
            limits.Enrich(ams2, "AMS2", false);
            check("AMS2 gets its observation", ams2.TrackLimits is { Source: "AMS2.sharedmemory", LapValid: false, SourceVersion: "memory:7", SourceSequence: 12, TrackId: "Track", LayoutId: "GP" }, ams2.TrackLimits?.Source);
            check("AMS2 channels are the raw values", ams2.TrackLimits!.Channels["ams2.crash_state"] == 2 && ams2.TrackLimits.Channels["ams2.terrain_w3"] == 4 && ams2.TrackLimits.Channels["ams2.build"] == 1234, null);
            check("The window sees the fresh frame", ReferenceEquals(limits.Frame, ams2), null);
            clock += 2499;
            check("It still does just inside the gap", limits.Frame != null, null);
            clock += 1;
            check("Not after it", limits.Frame == null, null);
            for (int i = 0; i < 30 && limits.GeometryState("AMS2") == "Loading"; i++) await Task.Delay(20);
            check("Without AMS2 the geometry says so and the frame goes on", limits.GeometryState("AMS2") == "GameNotFound" && limits.GeometryState("AC") == "", limits.GeometryState("AMS2"));

            var menu = Frame(GameState.FrontEnd);
            menu.TrackLimits = new TrackLimitTelemetry();
            limits.Enrich(menu, "AMS2", false);
            check("In the menu there is nothing to measure", menu.TrackLimits == null && limits.Frame == null, null);
            var replay = Frame();
            limits.Enrich(replay, "AMS2", true);
            check("A replay on screen is not this driver's data", replay.TrackLimits == null && limits.Frame == null, null);

            var ace = Frame();
            limits.Enrich(ace, "ACE", false);
            check("AC EVO reports validity, and no tyre count it does not have", ace.TrackLimits is { Source: "ACE.sharedmemory", LapValid: false, WheelsOutside: null }, null);
            var acr = Frame();
            limits.Enrich(acr, "ACR", false);
            check("AC Rally has no live verdict", acr.TrackLimits is { Source: "ACR.sharedmemory", LapValid: null }, null);
            var other = Frame();
            limits.Enrich(other, "LMU", false);
            check("A reader's own observation is left alone", other.TrackLimits == null, null);
            limits.Enrich(null, "AMS2", false);
            check("A read gap shows as waiting, not as an old frame", limits.Frame == null, null);

            var outside = Frame(); outside.LapInvalidated = false; outside.TyresOut = 3; outside.CurrentLap = 2;
            limits.Enrich(outside, "AC", false);
            check("AC without CSP counts the native tyres out", outside.TrackLimits is { Source: "AC.sharedmemory", WheelsOutside: 3 }, null);
            var strange = Frame(); strange.TyresOut = 9;
            limits.Enrich(strange, "AC", false);
            check("A tyre count that cannot be is unknown", strange.TrackLimits is { WheelsOutside: null }, null);
        }

        var csp = new TrackLimitTelemetry { Source = "AC.csp", LapValid = false, LapCuts = 2, WheelsOutside = 1 };
        using (var limits = new DesktopTrackLimits((string track, string? layout, string car, out TrackLimitTelemetry? snapshot) => { snapshot = csp; return track == "Track"; }, _ => { }, () => null, () => clock))
        {
            var viaCsp = Frame();
            limits.Enrich(viaCsp, "AC", false);
            check("CSP's snapshot is used and joined with the recording's verdict", ReferenceEquals(viaCsp.TrackLimits, csp) && viaCsp.TrackLimits!.JoinedLapValidityKnown == viaCsp.LapValidityKnown, null);
            var watching = Frame(); watching.ViewingOtherCar = true;
            limits.Enrich(watching, "AC", false);
            check("Another car on screen does not get my snapshot", watching.TrackLimits?.Source == "AC.sharedmemory", watching.TrackLimits?.Source);
        }

        var logs = new List<string>();
        using (var limits = new DesktopTrackLimits((string _, string? _, string _, out TrackLimitTelemetry? snapshot) => throw new InvalidOperationException("broken"), logs.Add, () => null, () => clock))
        {
            var broken = Frame();
            limits.Enrich(broken, "AC", false); limits.Enrich(Frame(), "AC", false);
            check("A broken source costs the observation, once in the log, not the frame", logs.Count == 1 && logs[0].Contains("broken", StringComparison.Ordinal), string.Join("|", logs));
        }

        var full = Frame();
        full.TrackLimits = new TrackLimitTelemetry
        {
            Source = "LMU.test", WheelsOutside = 2, LapCuts = 3, PenaltiesEnabled = true, BodySizeM = [1.5f, 2.25f, float.NaN], PathLateralM = 1.25,
            Wheels = [new WheelTrackTelemetry { SurfaceValid = true, SurfaceOrigin = 1, SurfaceSection = 2, SurfaceType = 3, SurfaceName = "asphalt", ContactPoint = [1, 2, 3], Position = [4, 5, 6], WidthM = .3f, RadiusM = .33f,
                ContactMaterialId1 = 7, Channels = { ["lmu.x"] = 1.5 } }],
            Channels = { ["z.last"] = 2, ["a.first"] = 1 },
        };
        var report = TrackLimitsReport.Build("LMU", full, "");
        string Row(string key) => report.Values.First(row => row.Name == L.Get("track.measure." + key)).Value;
        check("The report has Windows' 31 rows in its order", report.Values.Count == 31 && report.Values[0].Name == L.Get("track.measure.source") && report.Values[^1].Name == L.Get("track.measure.sequence"), report.Values.Count.ToString());
        check("Known values show, unknown stays unknown, never zero", Row("source") == "LMU.test" && Row("outside") == "2" && Row("penalties") == L.Get("track.measure.yes") && Row("pathLateral") == "1.25"
            && Row("aiLeft") == L.Get("track.measure.unknown") && Row("outsideNative") == "3", Row("aiLeft"));
        check("A vector with a bad part is unknown", Row("body") == L.Get("track.measure.unknown"), Row("body"));
        check("Wheels and their channels show", report.Wheels.Count == 1 && report.Wheels[0].Surface == "1/2 · asphalt · 3" && report.Wheels[0].Contact == "1 / 2 / 3" && report.Wheels[0].Size == "0.3 / 0.33"
            && report.Channels[0].Name == "a.first" && report.Channels.Any(row => row.Name == "0 · lmu.x" && row.Value == "1.5") && report.Channels.Any(row => row.Name.Contains(L.Get("track.measure.material1"), StringComparison.Ordinal)), null);
        var waiting = TrackLimitsReport.Build("", null, "");
        check("Without a game it waits and says so", waiting.State == L.Get("track.measure.waiting") && waiting.Knowledge == L.Get("track.measure.knowledge.unknown") && waiting.Wheels.Count == 0, null);

        foreach (var language in new[] { "en", "nl", "de", "fr", "es", "it", "pl", "ko", "ru", "pt" })
        {
            LocalizationService.Instance.SetLanguage(language);
            var all = new[] { "ams2", "ac", "lmu", "bng", "dr2", "rbr", "ace", "acr" }.Select(game => TrackLimitsReport.Build(game.ToUpperInvariant(), full, "")).ToArray();
            check($"Every text exists in {language}", all.All(r => !r.Knowledge.StartsWith("track.measure", StringComparison.Ordinal) && !r.State.StartsWith("track.measure", StringComparison.Ordinal)
                && r.Values.All(row => !row.Name.StartsWith("track.measure", StringComparison.Ordinal)) && r.Channels.All(row => !row.Name.Contains("track.measure", StringComparison.Ordinal))), null);
        }
        LocalizationService.Instance.SetLanguage("en");

        var root = Path.Combine(fixture, "track-limits");
        await using var host = new LinuxDesktopHost(root, offline: true, retentionDelay: TimeSpan.FromHours(1));
        var folder = Path.Combine(fixture, "track-limits-debug");
        host.StartDebugRecording(folder);
        host.ProcessFrame(Frame(), "AMS2");
        check("The host fills the frame before the window reads it", host.Frame?.TrackLimits?.Source == "AMS2.sharedmemory", host.Frame?.TrackLimits?.Source);
        var live = host.TrackLimitsNow();
        check("The window's report comes from the host", live.State == L.Get("track.measure.receiving") && live.Context == "AMS2 · Track · GP · Car" && live.Values[0].Value == "AMS2.sharedmemory", live.Context);
        var saved = File.ReadAllText(host.StopDebugRecording()!);
        check("The debug recording carries the observation", saved.Contains("AMS2.sharedmemory", StringComparison.Ordinal), null);
        host.ProcessFrame(new TelemetryData { GameState = GameState.Exited }, "AMS2");
        using var connection = LocalTelemetryDatabase.CreateConnection(host.Store.GetDatabasePath(), readOnly: true);
        connection.Open();
        using var query = connection.CreateCommand();
        query.CommandText = "SELECT track_limits_json FROM telemetry WHERE track_limits_json IS NOT NULL LIMIT 1";
        var stored = query.ExecuteScalar() as string;
        check("The drive recording keeps it, and a replay reads it back", TrackLimitTelemetryCodec.Deserialize(stored)?.Source == "AMS2.sharedmemory", stored);
    }
}
