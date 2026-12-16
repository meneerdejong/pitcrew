// Writes what the C# analysis classes make of a database of made-up sessions, for the Rust port to be held to
// (rust/crates/pitcrew-services/src/analysis/parity_tests.rs):
//
//   analysis.db.gz the database, written through the real C# LocalTelemetryStore: six sessions on a made-up track of
//                  1.2 km (Automobilista 2 with offs, a spin and a refuel; Le Mans Ultimate in the rain; Assetto Corsa
//                  in its own units; two rally sessions; a second AMS2 session), with Jack's corner map of the track
//   golden.txt     what PostSessionAnalyzer, SessionCorners, LocalRatingCalculator, LocalSetupAdvisor,
//                  CoachReportFormatter, CarSetupPicture, LocalBenchmarkEngine, CornerDetectionService,
//                  CornerAnalysisEngine, NightProposalStore, ReferenceLapStore, RivalLap and SetupValueDisplay gave,
//                  and how .NET writes and sorts the numbers they use, in sections ("== name")
//   strings.json   the English texts of the keys these classes use
//   night/, reference/   the files the night would have written, as input for both sides
//
// Build it outside the repo: a console project (net10.0-windows) with a ProjectReference to PitCrew.Services.csproj
// and this file as its only source (GoldenGenerator.csproj.txt), then: GoldenGenerator <this testdata folder>.
// It opens no database but its own in the temp folder, reads no settings and calls no server.
using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length < 1) { Console.WriteLine("GoldenGenerator <output folder>"); return 1; }
string outDir = Path.GetFullPath(args[0]);
Directory.CreateDirectory(outDir);
string work = Path.Combine(Path.GetTempPath(), "pitcrew-analysis-golden-" + Guid.NewGuid().ToString("N"));
// The logs of this run stay out of the player's own log folder
Environment.SetEnvironmentVariable(AppLog.FolderVariable, Path.Combine(work, "logs"));
LocalizationService.Instance.SetLanguage("en");
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

var w = new List<string>();
const string Ams2 = "Automobilista 2", Track = "Testring", Layout = "GP", Car = "Formula Test";

// ── 1. The sessions, through the real store ─────────────────────────────────────────────────────────────────────────
string dataDir = Path.Combine(work, "data");
Directory.CreateDirectory(dataDir);
var ring = new Ring(420f, 200f, new[] { 40f, 70f, 30f, 55f });
List<Frame> fastest;
using (var store = new LocalTelemetryStore())
{
    if (!store.Initialize(dataDir)) { Console.WriteLine("Initialize: " + store.LastInitError); return 1; }

    // Session 1: AMS2 practice. Kerbs every lap, an off on lap 3 (the game takes the lap), a spin on lap 4, a refuel
    // before lap 5. The old corner detection runs along, and the corner analysis when it has learned the track.
    int s1 = store.StartSession(Track, Car, "Practice", Layout, "F-Test", ring.Length, Ams2, 22f, 31f, 0f, 2f);
    store.UpdateSessionSetup(s1, 58f, 165f, 165f, 160f, 160f, 0, 2, 5f, 9f, 100f, 0.6f, "Soft", "Soft", "Soft", "Soft",
        5.0f, 5.0f, 7.5f, 7.5f, 0, 9000f, 6);
    // (never constructed the normal way: the constructor makes a folder under %LOCALAPPDATA%, and no capture is taken)
    var screenshots = (ScreenshotService)RuntimeHelpers.GetUninitializedObject(typeof(ScreenshotService));
    var detection = new CornerDetectionService(screenshots, store);
    var cornerAnalysis = new CornerAnalysisEngine(store, (ResponseManager)RuntimeHelpers.GetUninitializedObject(typeof(ResponseManager)));
    var detected = new List<string> { "== corner detection" };
    detection.OnCornerCompleted += (_, pass) => G.Dump(detected, "pass", G.PassOf(pass));
    detection.OnTrackLearned += (_, layout) =>
    {
        G.Dump(detected, "learned", G.LayoutOf(layout));
        var messages = new List<string>();
        cornerAnalysis.OnAnalysisMessage += (_, m) => messages.Add(m);
        cornerAnalysis.AnalyzeCorners(layout, "Andre");
        G.Dump(detected, "analysis", cornerAnalysis.CurrentAnalysis);
        G.Dump(detected, "focus", cornerAnalysis.FocusCorners);
        G.Dump(detected, "ready", cornerAnalysis.AnalysisReady);
        G.Dump(detected, "messages", messages);
    };
    detection.StartSession(Track, Layout, ring.Length, Ams2);
    float fuel = 0.60f;
    var sim1 = new Sim(ring, 12f)
    {
        Grip = new[] { 0.93f, 0.97f, 0.95f, 1.00f, 0.98f, 0.99f, 0.96f },
        Margin = new[] { 14f, 6f, 9f, 0f, 3f, 1f, 5f },
        // Laps 2 and 4 are quick through the first two corners, laps 5 and 6 through the last two: the best corners
        // of the session together are quicker than its best lap
        Corner = new[]
        {
            new[] { 1f, 1f, 1f, 1f }, new[] { 1.03f, 1.03f, 0.96f, 0.96f }, new[] { 1f, 1f, 1f, 1f }, new[] { 1.02f, 1.025f, 0.95f, 0.95f },
            new[] { 0.96f, 0.96f, 1.03f, 1.03f }, new[] { 0.95f, 0.95f, 1.025f, 1.02f }, new[] { 1f, 1f, 1f, 1f },
        },
        Decorate = (lap, s, rec) =>
        {
            if (lap == 4 && s < 20f && fuel < 0.7f) fuel = 0.90f;                 // a refuel
            fuel -= 0.000018f;
            rec.FuelLevel = fuel;
            bool off = lap == 2 && s > 480f && s < 560f;
            bool spin = lap == 3 && s > 700f && s < 745f;
            bool kerb = ring.InArc(s) && (int)(s / 9f) % 3 == 0;
            rec.Terrain = off ? new uint[] { 7, 7, 7, 40 } : kerb ? new uint[] { 40, 40, 0, 0 } : new uint[] { 0, 0, 0, 0 };
            rec.CrashState = off ? 1 : spin ? 3 : 0;
            if (lap == 2 && s > 480f) rec.LapInvalidated = true;
            if (lap == 3 && s >= 700f) rec.AeroDamage = 0.03f;
            if (lap > 3) { rec.AeroDamage = 0.03f; rec.EngineDamage = 0.01f; }
            float warm = MathF.Min(1f, (lap * ring.Length + s) / 2500f);
            float t = 62f + 30f * warm;
            rec.TyreTemp = new[] { t + 4f, t + 2f, t - 3f, t - 4f };
            rec.TyreTempLeft = new[] { t + 15f, t + 1f, t - 2f, t - 5f };
            rec.TyreTempCenter = new[] { t + 3f, t + 3f, t - 3f, t - 4f };
            rec.TyreTempRight = new[] { t - 1f, t + 2f, t - 4f, t - 3f };
            float wear = 0.01f + 0.011f * (lap + s / ring.Length);
            rec.TyreWear = new[] { wear, wear * 0.9f, wear * 0.6f, wear * 0.55f };
            rec.TyrePressure = new[] { 172f + 8f * warm, 171f + 8f * warm, 166f + 7f * warm, 166f + 7f * warm };
            float heat = rec.Brake > 0.1f ? 80f : 0f;
            rec.BrakeTemp = new[] { 420f + heat, 415f + heat, 350f + heat * 0.5f, 345f + heat * 0.5f };
            float squat = rec.Speed * 0.02f;
            bool bottom = lap == 5 && s > 300f && s < 330f;
            rec.RideHeight = new[] { bottom ? 0.4f : 4.6f - squat, 4.7f - squat, 7.1f - squat * 0.5f, 7.2f - squat * 0.5f };
            rec.AmbientTemp = 22f; rec.TrackTemp = 31f;
        },
    };
    int lastLap = 0;
    var frames1 = sim1.Run(store, 7, onFrame: f =>
    {
        if (f.Lap != lastLap) { detection.OnLapCompleted(f.Lap); lastLap = f.Lap; }
        detection.ProcessTelemetry(new TelemetryData
        {
            GameState = GameState.IngamePlaying, SessionState = SessionState.Practice, LapsCompleted = f.Lap,
            LapDistance = f.S, CurrentLapTime = f.T, Speed = f.V, Throttle = f.Throttle, Brake = f.Brake, Steering = f.Steering, Gear = f.Gear,
        });
    });
    detection.OnLapCompleted(lastLap + 1);
    G.Dump(detected, "learning", detection.IsLearning);
    store.EndSession();
    w.AddRange(detected);

    // Jack's corner map of the track, built the way the app builds it: from the fastest clean lap
    var trace = CoachReplay.Replay(store.ReadCoachSamples(s1), ring.Length);
    if (CoachReplay.FastestCleanLap(trace) is not { } clean) { Console.WriteLine("no clean lap in session 1"); return 1; }
    if (TrackCornerMap.Build(clean.Window, ring.Length) is not { Turns.Count: > 0 } map) { Console.WriteLine("no corner map"); return 1; }
    store.SaveCoachTrackMap(Ams2, Track, Layout, map);
    Console.WriteLine($"session 1: {frames1.Count} frames, map of {map.Turns.Count} turns, fastest clean lap {clean.LapTime:F3}");
    fastest = frames1.Where(f => f.Lap == 3).ToList();

    // Session 2: Le Mans Ultimate, a wet race: no surface data, low TC, rear brakes hot, fronts hot, fuel nearly out
    int s2 = store.StartSession(Track, "Hypercar X", "Race", Layout, "Hypercar", ring.Length, "Le Mans Ultimate", 14f, 16f, 0.35f, 6f);
    store.UpdateSessionSetup(s2, 54.5f, 150f, 150f, 148f, 148f, 4, 3, 0f, 17f, 90f, 0.25f, "Wet", "Wet", "Wet", "Wet",
        7.0f, 7.0f, 6.0f, 6.0f, 1, 8500f, 7);
    float fuel2 = 0.25f;
    new Sim(ring, 8f)
    {
        Grip = new[] { 0.80f, 0.84f, 0.83f, 0.86f }, Margin = new[] { 25f, 20f, 22f, 18f }, TopSpeed = 88f, Power = 11f,
        Decorate = (lap, s, rec) =>
        {
            fuel2 -= 0.00035f;
            rec.FuelLevel = fuel2;
            rec.RainDensity = 0.35f;
            rec.TyreTemp = new[] { 101f, 99f, 85f, 84f };
            rec.TyreTempLeft = new[] { 100f, 99f, 84f, 84f };
            rec.TyreTempCenter = new[] { 112f, 110f, 85f, 84f };
            rec.TyreTempRight = new[] { 99f, 98f, 86f, 85f };
            rec.TyreWear = new[] { 0.02f + 0.2f * lap, 0.02f + 0.19f * lap, 0.01f + 0.05f * lap, 0.01f + 0.05f * lap };
            rec.TyrePressure = new[] { 158f, 158f, 155f, 155f };
            rec.BrakeTemp = new[] { 520f, 510f, 690f, 685f };
            rec.RideHeight = new[] { 6.5f, 6.5f, 5.8f, 5.8f };
            rec.AmbientTemp = 14f; rec.TrackTemp = 16f;
        },
    }.Run(store, 4, invalid: new[] { 1 });
    store.EndSession();

    // Session 3: Assetto Corsa as it stored things before October 2026: psi, metres, grip left; not ended properly
    int s3 = store.StartSession("Kleine Baan", "GT Test", "Qualify", null, "GT3", ring.Length, "Assetto Corsa");
    store.UpdateSessionSetup(s3, 0.62f, 26f, 26f, 25f, 25f, 2, 9, 3f, 0f, 0f, 30f, null, null, null, null, 0f, 0f, 0f, 0f, 0, 0f, 6);
    new Sim(ring, 8f)
    {
        Grip = new[] { 0.96f, 0.97f, 0.965f }, Margin = new[] { 4f, 2f, 3f },
        Decorate = (lap, s, rec) =>
        {
            float left = 99.5f - 0.8f * (lap + s / ring.Length);
            rec.TyreWear = new[] { left, left, left + 0.2f, left + 0.2f };
            rec.TyreTemp = new[] { 66f, 65f, 62f, 61f };
            rec.TyreTempLeft = new[] { 64f, 60f, 61f, 60f };
            rec.TyreTempCenter = new[] { 52f, 51f, 62f, 61f };
            rec.TyreTempRight = new[] { 66f, 78f, 62f, 61f };
            rec.TyrePressure = new[] { 27.5f, 27.4f, 26.3f, 26.2f };
            rec.BrakeTemp = new[] { 26f, 26f, 26f, 26f };
            rec.RideHeight = new[] { 0.071f, 0.072f, 0.083f, 0.084f };
            rec.FuelLevel = 0.5f - 0.02f * (lap + s / ring.Length);
        },
    }.Run(store, 3);
    // (no EndSession: the app closed)

    // Session 4: a rally stage the game did not time as a valid lap: nothing to analyse
    store.StartSession("Kakaristo", "Rally Car", "Stage", null, "R5", ring.Length, "DiRT Rally 2.0");
    new Sim(ring, 6f) { Grip = new[] { 0.9f } , Margin = new[] { 10f } }.Run(store, 1, invalid: new[] { 0 });
    store.EndSession();

    // Session 5: a rally stage with a time: left-foot braking all the way
    store.StartSession("Kakaristo", "Rally Car", "Stage", null, "R5", ring.Length, "Richard Burns Rally");
    new Sim(ring, 6f)
    {
        Grip = new[] { 0.9f, 0.92f }, Margin = new[] { 10f, 8f },
        Decorate = (lap, s, rec) => { if (rec.Throttle > 0.5f && ring.InArc(s)) rec.Brake = 0.3f; },
    }.Run(store, 2);
    store.EndSession();

    // Session 6: AMS2 again, the same car on the same track: a race with a pit stop at the end, the driver's best lap
    int s6 = store.StartSession(Track, Car, "Race", Layout, "F-Test", ring.Length, Ams2, 24f, 35f, 0f, 1f);
    store.UpdateSessionSetup(s6, 57f, 168f, 168f, 162f, 162f, 0, 9, 4f, 16f, 100f, 0.4f, "Medium", "Medium", "Medium", "Medium",
        5.5f, 5.5f, 5.4f, 5.4f, 0, 9000f, 6);
    float fuel6 = 0.40f;
    new Sim(ring, 12f)
    {
        Grip = new[] { 1.00f, 1.01f, 0.99f, 1.005f, 0.97f }, Margin = new[] { 2f, 0f, 4f, 1f, 6f }, TopSpeed = 90f, Power = 12f,
        Corner = new[] { new[] { 1.02f, 0.97f, 1.02f, 0.97f }, new[] { 0.97f, 1.02f, 0.97f, 1.02f }, new[] { 1.02f, 0.97f, 1.015f, 0.97f }, new[] { 0.97f, 1.015f, 0.97f, 1.02f }, new[] { 1f, 1f, 1f, 1f } },
        Decorate = (lap, s, rec) =>
        {
            fuel6 -= 0.00002f;
            rec.FuelLevel = fuel6;
            rec.Terrain = new uint[] { 0, 0, 0, 0 };
            if (lap == 4 && s > ring.Length - 160f) rec.PitMode = 1;
            float t = 96f + lap;
            rec.TyreTemp = new[] { t, t, t + 14f, t + 13f };
            rec.TyreTempLeft = new[] { t, t, t + 14f, t + 13f };
            rec.TyreTempCenter = new[] { t + 1f, t, t + 15f, t + 13f };
            rec.TyreTempRight = new[] { t, t - 1f, t + 13f, t + 13f };
            rec.TyreWear = new[] { 0.10f + 0.03f * lap, 0.10f + 0.03f * lap, 0.12f + 0.24f * lap, 0.12f + 0.25f * lap };
            rec.TyrePressure = new[] { 181f, 181f, 176f, 176f };
            rec.BrakeTemp = new[] { 150f, 148f, 140f, 139f };
            rec.RideHeight = new[] { 5.2f, 5.2f, 5.0f, 5.0f };
            rec.AmbientTemp = 24f; rec.TrackTemp = 35f;
        },
    }.Run(store, 5);
    store.EndSession();
}
Release();

// The start and end of the sessions as a real evening would have them (the store wrote them all within a second)
string db = Path.Combine(dataDir, "telemetry.db");
using (var c = new SqliteConnection($"Data Source={db};Pooling=False"))
{
    c.Open();
    void Sql(string text) { using var cmd = c.CreateCommand(); cmd.CommandText = text; cmd.ExecuteNonQuery(); }
    Sql("UPDATE sessions SET started_at = '2020-05-01T18:00:00.0000000Z', ended_at = '2020-05-01T18:42:30.0000000Z' WHERE id = 1");
    Sql("UPDATE sessions SET started_at = '2020-05-02T19:00:00.0000000Z', ended_at = '2020-05-02T19:25:00.0000000Z' WHERE id = 2");
    // (session 3 keeps the start the store gave it: opening the database again ends it at its last frame)
    Sql("UPDATE sessions SET started_at = '2020-05-04T20:00:00.0000000Z', ended_at = '2020-05-04T20:05:00.0000000Z' WHERE id = 4");
    Sql("UPDATE sessions SET started_at = '2020-05-05T20:00:00.0000000Z', ended_at = 'later that night' WHERE id = 5");
    Sql("UPDATE sessions SET started_at = '2020-05-06 21:00:00', ended_at = '2020-05-06 21:12:00' WHERE id = 6");
    Sql("PRAGMA wal_checkpoint(TRUNCATE)");
    Sql("VACUUM");
    Sql("PRAGMA wal_checkpoint(TRUNCATE)");
}
Release();
// (gzipped: a third of the size in the repository; the Rust test unpacks it into its temp folder)
using (var packed = new System.IO.Compression.GZipStream(File.Create(Path.Combine(outDir, "analysis.db.gz")), System.IO.Compression.CompressionLevel.SmallestSize))
using (var plain = File.OpenRead(db))
    plain.CopyTo(packed);

// ── 2. The analysis, on the database opened again ───────────────────────────────────────────────────────────────────
var community = new CommunitySetupBenchmark { AvgWingRear = 12.4f, AvgBrakeBias = 53.5f, AvgTractionControl = 6.5f, UniqueDrivers = 9 };
using (var store = new LocalTelemetryStore())
{
    if (!store.Initialize(dataDir)) { Console.WriteLine("Initialize: " + store.LastInitError); return 1; }
    var analyzer = new PostSessionAnalyzer(store);
    var calc = new LocalRatingCalculator(store);
    var advisor = new LocalSetupAdvisor();
    var formatter = new CoachReportFormatter();
    foreach (int id in new[] { 1, 2, 3, 4, 5, 6, 99 })
    {
        w.Add($"== session {id}");
        SessionAnalysis a;
        try { a = analyzer.AnalyzeSession(id); }
        catch (Exception) { w.Add("analysis = !err"); continue; }
        G.Dump(w, "analysis", a);
        G.Dump(w, "sr", calc.CalculateSessionSafetyRating(a));
        var (xp, breakdown) = calc.CalculateSessionXp(a);
        G.Dump(w, "xp", xp);
        G.Dump(w, "xp_breakdown", breakdown);
        if (a.HasData) G.Dump(w, "ratings", calc.UpdateDriverRatings(id, a, calc.CalculateSessionSafetyRating(a), xp));
        var advice = advisor.Diagnose(a);
        G.Dump(w, "advice", advice);
        G.Dump(w, "advice_community", advisor.Diagnose(a, community));
        foreach (var persona in new[] { "jack", "Carlo", "FRED", "Max" })
            G.Dump(w, "report." + persona, formatter.FormatForPersona(persona, a));
        G.Dump(w, "picture", CarSetupPicture.Build(a, advice));
        G.Dump(w, "picture_plain", CarSetupPicture.Build(a, null));
        G.Corners(w, "corners", SessionCorners.Measure(store, id));
    }
    w.Add("== ratings");
    G.Dump(w, "current", calc.GetCurrentRatings());
    G.Dump(w, "history", calc.GetRatingHistory());

    w.Add("== benchmarks");
    var bench = new LocalBenchmarkEngine(store);
    foreach (var (track, car, game) in new[] { (Track, Car, Ams2), (Track, Car, ""), (Track, "Hypercar X", "Le Mans Ultimate"), (Track, Car, "rFactor"), ("Nowhere", Car, "") })
    {
        G.Dump(w, $"personal[{track}|{car}|{game}]", bench.CalculatePersonalBenchmark(track, car, game));
        G.Dump(w, $"corners[{track}|{car}|{game}]", bench.CalculatePersonalCornerBenchmarks(track, car, game));
    }
    var merged = bench.GetMergedBenchmarkAsync(Track, Car, Ams2).GetAwaiter().GetResult();
    G.Dump(w, "merged.personal.bestlap", merged.Personal?.BestLap);
    G.Dump(w, "merged.community", merged.Community);
}
Release();

w.Add("== percentile");
var percentile = typeof(LocalBenchmarkEngine).GetMethod("CalculatePercentile", BindingFlags.NonPublic | BindingFlags.Static)!;
var field = new CommunityBenchmark { P10Lap = 90f, P25Lap = 92f, MedianLap = 95f, P75Lap = 99f, P90Lap = 104f };
foreach (float best in new[] { 85f, 90f, 90.5f, 91.3f, 92f, 93.7f, 95f, 96.1f, 98.9f, 99f, 101.25f, 103.99f, 104f, 120f })
    w.Add($"{G.F(best)} => {G.Val(percentile.Invoke(null, new object[] { best, field }))}");
w.Add($"none => {G.Val(percentile.Invoke(null, new object[] { 95f, new CommunityBenchmark() }))}");
w.Add($"flat => {G.Val(percentile.Invoke(null, new object[] { 92f, new CommunityBenchmark { P10Lap = 90f, P25Lap = 92f, MedianLap = 92f, P75Lap = 92f, P90Lap = 95f } }))}");

// ── 3. How .NET writes and sorts ────────────────────────────────────────────────────────────────────────────────────
w.Add("== floats");
foreach (float v in new[] { 0f, -0f, 0.04f, -0.04f, 0.05f, 0.25f, 0.35f, 0.5f, 1.5f, 2.5f, -2.5f, 0.125f, 0.375f, 1.005f, 12f, 99.95f, 999.995f, 35.1235f,
    59.9995f, 59.99951f, 0.0004f, 0.0005f, 123456.7f, 1e7f, 1.5e8f, 1e-5f, 3.14159274f, -7.25f, 17f, 16.5f, 100f, 0.001f, 1234.5f, float.NaN, float.PositiveInfinity })
    w.Add($"{G.F(v)} => {v:F0}|{v:F1}|{v:F2}|{v:F3}|{v:0.000}|{v:00.000}|{v:+0.0;-0.0}|{v}");
w.Add("== doubles");
foreach (double v in new[] { 0d, -0d, 0.5, 1.5, 2.5, -2.5, 0.05, 0.25, 0.005, 0.125, 12d, 12.345, 12.3449999, 99.5, 99.95, 0.001, -0.001, -0.04, 1234.5, 1e15, 123456789.125, 0.6,
    88.6, 12.5, 3d, 7.004999, double.NaN })
    w.Add($"{G.D(v)} => {v:0}|{v:0.#}|{v:0.##}");
w.Add("== times");
var formatTime = typeof(CoachReportFormatter).GetMethod("FormatTime", BindingFlags.NonPublic | BindingFlags.Static)!;
foreach (float v in new[] { 0f, -3f, 0.0004f, 9.9996f, 35.5f, 59.9994f, 59.9996f, 60f, 65f, 95.1235f, 119.99951f, 125.25f, 3599.5f, 3725.125f, 28.512345f })
    w.Add($"{G.F(v)} => {formatTime.Invoke(null, new object[] { v })}");
w.Add("== sort");
// List<T>.Sort with a comparison on the key only: where equal keys end up
var random = new Random(20261202);
foreach (int n in new[] { 2, 3, 3, 3, 4, 5, 7, 9, 12, 16, 16, 17, 17, 18, 19, 23, 33, 40, 64, 100 })
{
    var keys = Enumerable.Range(0, n).Select(_ => random.Next(3)).ToArray();
    var list = keys.Select((k, i) => (Key: k, Id: i)).ToList();
    list.Sort((a, b) => a.Key.CompareTo(b.Key));
    w.Add($"{string.Join(",", keys)} => {string.Join(",", list.Select(x => x.Id))}");
}
w.Add("== format");
foreach (var (template, values) in new (string, object?[])[]
{
    ("{0} laps on {1}", new object?[] { 5, "Spa" }), ("{1}{0}{1}", new object?[] { "a", "b" }), ("{{0}} is {0,4}|{0,-4}|", new object?[] { 7 }),
    ("no {2} here", new object?[] { "a", "b" }), ("open {0", new object?[] { "a" }), ("close } alone", new object?[] { "a" }), ("plain", new object?[] { }),
    ("{0:F1} and {1:000}", new object?[] { "x", "y" }),
})
{
    string result;
    try { result = string.Format(CultureInfo.InvariantCulture, template, values); } catch (FormatException) { result = "!format"; }
    w.Add($"{G.Text(template)} | {string.Join(" | ", values.Select(G.Val))} => {G.Text(result)}");
}
w.Add("== pressure");
var pressureBar = typeof(PostSessionAnalyzer).GetMethod("PressureBar", BindingFlags.NonPublic | BindingFlags.Static)!;
foreach (float v in new[] { 0f, 1.7f, 8f, 8.01f, 26f, 27.5f, 60f, 60.5f, 165f, 181f })
    w.Add($"{G.F(v)} => {G.Val(pressureBar.Invoke(null, new object[] { v }))}");

// ── 4. Setup values ─────────────────────────────────────────────────────────────────────────────────────────────────
w.Add("== setup values");
foreach (var (name, json) in new[]
{
    ("wing_rear", "7"), ("brake_bias", "58.456"), ("tyre_temp", "{\"fl\":88.6,\"fr\":91.2,\"rl\":80,\"rr\":79.5}"), ("tyre_wear", "[0.125,0.03,12.5,1,-0.5]"),
    ("compound", "\"Soft\""), ("", "true"), ("x", "null"), ("TyreWear_total", "0.999"), ("temp_note", "{\"a\":\"warm\",\"b\":false,\"c\":null}"),
    ("ride_height", "-0.001"), ("fuel_per_lap", "2.345"), ("fuel_start", "60"), ("brake_temp_max", "612.5"), ("ünits_of_x", "1e3"), ("_lead", "0.005"),
    ("wear", "1.0000001"), ("nested", "{\"a\":[1,2],\"b\":{\"c\":1}}"),
})
{
    using var doc = JsonDocument.Parse(json);
    w.Add($"{G.Text(name)} | {G.Text(json)} => {G.Text(SetupValueDisplay.Format(name, doc.RootElement))}");
}
// A value of the advisor's own table, as the Linux app shows it
foreach (object value in new object[] { 1.7f, 58f, 412.33334f, 3, 0.1f, 16777216f })
    w.Add($"{G.Val(value)} => {G.Text(SetupValueDisplay.Format("avg_front", JsonSerializer.SerializeToElement(value)))}");

// ── 5. The night's proposals ────────────────────────────────────────────────────────────────────────────────────────
string nightDir = Path.Combine(outDir, "night"), proposals = Path.Combine(nightDir, "proposals");
if (Directory.Exists(nightDir)) Directory.Delete(nightDir, true);
Directory.CreateDirectory(proposals);
File.WriteAllText(Path.Combine(proposals, "2026-11-01.json"), """
    {"date": "2026-11-01", "status": "voorgesteld", "debrief": "Een rustige nacht.",
     "aandachtspunten": [{"game": "AMS2", "baan": "Monza", "auto": "GT1", "punt": "Later remmen", "waarom": "4 herhalingen"},
                         {"game": "AMS2", "baan": "Spa", "punt": "  "}, 12],
     "tekstvoorstellen": [
       {"coach": "Jack", "trigger": "cc_instr_brake", "taal": "nl", "huidige_tekst": "{0}. {1} op de rem.", "voorstel": "{0}. Rem {1}.", "waarom": "korter"},
       {"coach": "Max", "trigger": "spot_clear", "taal": "EN", "huidige_tekst": "Clear.", "voorstel": "Clear.", "waarom": "gelijk: valt weg"},
       {"coach": "Fred", "trigger": "", "taal": "nl", "huidige_tekst": "a", "voorstel": "b", "waarom": "geen trigger: valt weg"},
       "geen voorstel",
       {"coach": " Ed ", "trigger": "fred_quiet", "taal": "PT-BR", "huidige_tekst": " Calma. ", "voorstel": "Tudo calmo.\u00a0", "waarom": 3}],
     "afgewezen": [], "observaties": ["Carlo zei niets.", "  ", 4, " Jack sprak 12 keer. "]}
    """);
File.WriteAllText(Path.Combine(proposals, "2026-11-02.json"), "{\"debrief\": \"half");
File.WriteAllText(Path.Combine(proposals, "2026-11-03.json"), "{\"observaties\": [\"alleen dit\"]}");
File.WriteAllText(Path.Combine(proposals, "2026-11-04.json"), "\uFEFF{\"debrief\": \"Met een BOM.\", \"aandachtspunten\": {\"punt\": \"geen lijst\"}}", new UTF8Encoding(false));
File.WriteAllText(Path.Combine(proposals, "2026-11-05.json"), "[1, 2]");
File.WriteAllText(Path.Combine(proposals, "notes.txt"), "{\"debrief\": \"geen nacht\"}");
File.WriteAllText(Path.Combine(proposals, "2026-11-6.json"), "{\"debrief\": \"te kort\"}");
File.WriteAllText(Path.Combine(proposals, "nacht-11-07.json"), "{\"debrief\": \"geen datum, wel de vorm\"}");
for (int day = 1; day <= 12; day++)
    File.WriteAllText(Path.Combine(proposals, $"2026-10-{day:00}.json"), $"{{\"debrief\": \"Oktober {day}.\"}}");
w.Add("== night");
var night = new NightProposalStore(nightDir);
G.Dump(w, "available", night.Available);
G.Dump(w, "all", night.All());
G.Dump(w, "missing", new NightProposalStore(Path.Combine(nightDir, "absent")).All());
foreach (var (lines, current, proposed) in new[]
{
    (new[] { "Eerste.", "{0}. {1} op de rem.", "Derde." }, "{0}. {1} op de rem.", "{0}. Rem {1}."),
    (new[] { "Eerste." }, "{0}. {1} op de rem.", "{0}. Rem {1}."),
    (new[] { " Twee keer. ", "Twee keer." }, "Twee keer.  ", "  Eén keer. "),
    (Array.Empty<string>(), "x", "y"),
})
    G.Dump(w, "apply", NightProposalStore.Apply(lines, current, proposed));

// ── 6. The reference laps ───────────────────────────────────────────────────────────────────────────────────────────
string refDir = Path.Combine(outDir, "reference");
if (Directory.Exists(refDir)) Directory.Delete(refDir, true);
foreach (var sub in new[] { "laps/ams2", "ideal/ams2", "combined/ams2", "track-limits/ams2" }) Directory.CreateDirectory(Path.Combine(refDir, sub));
string N(float v) => MathF.Round(v, 3).ToString("0.###", CultureInfo.InvariantCulture);
var pts = new List<Frame>();
foreach (var f in fastest) if (pts.Count == 0 || f.S >= pts[^1].S + 10f) pts.Add(f);
float refTime = fastest[^1].T;
string Points(bool clock, bool reversedClock = false) => string.Join(",\n", pts.Select((f, i) =>
    $"{{\"dist\":{N(f.S)},\"speed\":{N(f.V * 3.6f)},\"t\":{N(f.Throttle)},\"b\":{N(f.Brake)},\"s\":{N(f.Steering)},\"g\":{f.Gear},\"x\":{N(f.X)},\"z\":{N(f.Z)}"
    + (clock ? $",\"lt\":{N(reversedClock && i == 0 ? refTime : f.T)}" : "") + "}"));
File.WriteAllText(Path.Combine(refDir, "laps", "index.json"), $$"""
    {"laps": [
      {"game": "{{Ams2}}", "track": "{{Track}}", "variation": "{{Layout}}", "car": "{{Car}}", "laps": 40, "fast_laps": 4, "drivers": 3,
       "lap_time": {{N(refTime)}}, "best_lap": {{N(refTime - 0.4f)}}, "file": "ams2/testring-gp-formula-test.json", "points": {{pts.Count}}},
      {"game": "{{Ams2}}", "track": "{{Track}}", "variation": "Clock", "car": "{{Car}}", "lap_time": {{N(refTime)}}, "file": "ams2/clock.json"},
      {"game": "{{Ams2}}", "track": "{{Track}}", "variation": "Backwards", "car": "{{Car}}", "lap_time": {{N(refTime)}}, "file": "ams2/backwards.json"},
      {"game": "{{Ams2}}", "track": "{{Track}}", "variation": "Gone", "car": "{{Car}}", "lap_time": 30, "file": "ams2/gone.json"},
      {"game": "{{Ams2}}", "track": "{{Track}}", "variation": "Broken", "car": "{{Car}}", "lap_time": 30, "file": "ams2/broken.json"},
      {"game": "{{Ams2}}", "track": "{{Track}}", "variation": "Pointless", "car": "{{Car}}", "lap_time": 30, "file": "ams2/pointless.json"}
    ]}
    """);
File.WriteAllText(Path.Combine(refDir, "laps", "ams2", "testring-gp-formula-test.json"), "{\"points\":[\n" + Points(false) + "\n]}");
File.WriteAllText(Path.Combine(refDir, "laps", "ams2", "clock.json"), "{\"points\":[\n" + Points(true) + "\n]}");
File.WriteAllText(Path.Combine(refDir, "laps", "ams2", "backwards.json"), "{\"points\":[\n" + Points(true, true) + ",\n{\"dist\":5,\"x\":1,\"z\":1},{\"dist\":\"far\"},{\"x\":2}\n]}");
File.WriteAllText(Path.Combine(refDir, "laps", "ams2", "broken.json"), "{\"points\":[");
File.WriteAllText(Path.Combine(refDir, "laps", "ams2", "pointless.json"), "{\"points\":{}}");
string speeds = string.Join(",", pts.Select(f => $"{{\"dist\":{N(f.S)},\"speed\":{N(f.V * 3.6f + 2f)}}}"));
File.WriteAllText(Path.Combine(refDir, "ideal", "ams2", "testring-gp-formula-test.json"),
    $"{{\"version\":1,\"ideal_lap\":{N(refTime - 0.9f)},\"driven_lap\":{N(refTime - 0.1f)},\"reference_lap\":{N(refTime)},\"level\":1.02,\"trust\":\"good\",\"track_length\":{N(ring.Length)},"
    + $"\"corners\":[{{\"dist\":190,\"from\":120,\"to\":300,\"car\":101.5,\"fast\":98.25,\"gain\":0.21,\"gain_in\":0.08,\"gain_out\":0.13}},{{\"dist\":400,\"car\":0,\"fast\":90}}],\"points\":[{speeds}]}}");
File.WriteAllText(Path.Combine(refDir, "ideal", "ams2", "broken.json"), "not json");
File.WriteAllText(Path.Combine(refDir, "combined", "ams2", "testring-gp-formula-test.json"),
    $"{{\"version\":1,\"combined_lap\":{N(refTime - 0.5f)},\"best_lap\":{N(refTime - 0.2f)},\"drivers\":3,\"drivers_used\":2,\"laps\":40,\"trust\":\"good\",\"track_length\":{N(ring.Length)},"
    + $"\"pieces\":[{{\"from\":100,\"to\":520,\"time\":9.5,\"join\":0.02,\"driver\":1}},{{\"from\":520,\"to\":100,\"time\":20.1,\"driver\":2}}],\"points\":[{speeds}]}}");
File.WriteAllText(Path.Combine(refDir, "combined", "ams2", "clock.json"), "{\"version\":2}");
File.WriteAllText(Path.Combine(refDir, "track-limits", "index.json"), $$"""
    {"layouts": [
      {"game": "{{Ams2}}", "track": "{{Track}}", "variation": "{{Layout}}", "file": "ams2/testring-gp.json"},
      {"game": "{{Ams2}}", "track": "{{Track}}", "variation": "Outside", "file": "../outside.json"},
      {"game": "{{Ams2}}", "track": "Eenbaan", "variation": "Enige", "file": "ams2/testring-gp.json"},
      {"game": "{{Ams2}}", "track": "Weg", "variation": "", "file": "ams2/gone.json"},
      "geen layout"
    ]}
    """);
File.WriteAllText(Path.Combine(refDir, "track-limits", "ams2", "testring-gp.json"),
    $"{{\"version\":1,\"verdict_known\":true,\"game\":\"{Ams2}\",\"track\":\"{Track}\",\"variation\":\"{Layout}\",\"track_length\":{N(ring.Length)},\"laps_judged\":240,\"drivers\":6,"
    + "\"wheels_from\":\"terrain\",\"four_off\":{\"kept\":30,\"lost\":12},\"lost_at\":[[512.5,1],[530,2],[518,1],[905.25,3],[20000,1],[\"x\",2],[77]]}");
w.Add("== reference");
var reference = new ReferenceLapStore(refDir);
G.Dump(w, "all", reference.All().Select(i => i.File).ToList());
foreach (var layout in new[] { Layout, "Clock", "Backwards", "Gone", "Broken", "Pointless" })
{
    var info = reference.Find(Ams2, Track, layout, Car)!;
    using var lap = reference.Load(info);
    G.Dump(w, $"load[{layout}].points", lap?.Points.GetArrayLength());
    if (lap != null)
        foreach (float length in new[] { ring.Length, 0f, ring.Length * 1.2f })
            G.Samples(w, $"samples[{layout}|{G.F(length)}]", RivalLap.Samples(lap.Points, info.LapTime, length));
    if (lap != null) G.Samples(w, $"samples[{layout}|no time]", RivalLap.Samples(lap.Points, 0f, ring.Length));
    var ideal = reference.LoadIdeal(info);
    w.Add($"ideal[{layout}] = " + (ideal == null ? "n" : $"{G.F(ideal.LapTime)} {G.F(ideal.QuickLapTime)} {G.F(ideal.Level)} {ideal.Trust} {G.F(ideal.TrackLength)} {ideal.Corners.Count} {ideal.Points}"));
    var combined = reference.LoadCombined(info);
    w.Add($"combined[{layout}] = " + (combined == null ? "n" : $"{G.F(combined.LapTime)} {G.F(combined.BestLapTime)} {combined.Drivers} {combined.DriversUsed} {combined.Laps} {combined.Trust} {G.F(combined.TrackLength)} {combined.Pieces.Count} {combined.Points}"));
}
foreach (var (game, track, layout) in new[] { (Ams2, Track, Layout), ("automobilista 2", " testring ", "gp"), (Ams2, Track, "Outside"), (Ams2, Track, "Elders"), (Ams2, "Eenbaan", "Welke dan ook"),
    (Ams2, "Weg", ""), (Ams2, "", Layout), ("LMU", Track, Layout) })
{
    var verdicts = reference.LoadTrackVerdicts(game, track, layout);
    w.Add($"verdicts[{game}|{track}|{layout}] = " + (verdicts == null ? "n" : $"{verdicts.Game} {verdicts.Track} {verdicts.Variation} {G.F(verdicts.TrackLength)} {verdicts.Laps} {verdicts.Lost} {verdicts.Drivers} {verdicts.FourKept} {verdicts.FourLost}"));
}
var none = new ReferenceLapStore(Path.Combine(refDir, "absent"));
w.Add($"verdicts[no folder] = {(none.LoadTrackVerdicts(Ams2, Track, Layout) == null ? "n" : "?")}");

File.WriteAllLines(Path.Combine(outDir, "golden.txt"), w);

// The English texts of the keys these classes use
var english = (Dictionary<string, string>)typeof(LocalizationService).GetField("_fallbackStrings", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(LocalizationService.Instance)!;
string[] prefixes = { "ui.analysis.", "tyre.", "corner.suggestion.", "corner.coaching.", "rating.", "setup.", "coach.report." };
var used = english.Where(kv => prefixes.Any(p => kv.Key.StartsWith(p, StringComparison.Ordinal))).OrderBy(kv => kv.Key, StringComparer.Ordinal)
    .ToDictionary(kv => kv.Key, kv => kv.Value);
File.WriteAllText(Path.Combine(outDir, "strings.json"), JsonSerializer.Serialize(used, new JsonSerializerOptions { WriteIndented = true }) + "\n");

try { Directory.Delete(work, true); } catch (IOException) { }
Console.WriteLine($"written to {outDir}: golden.txt ({w.Count} lines), strings.json ({used.Count} texts), analysis.db.gz ({new FileInfo(Path.Combine(outDir, "analysis.db.gz")).Length / 1024} KB), night/, reference/");
return 0;

static void Release()
{
    LocalTelemetryStore.ReleaseFileHandles();
    SqliteConnection.ClearAllPools();
    GC.Collect();
    GC.WaitForPendingFinalizers();
}

/// <summary>One frame of a simulated lap.</summary>
record Frame(int Lap, float S, float T, float V, float Throttle, float Brake, float Steering, int Gear, float X, float Z);

/// <summary>
/// A made-up track: a rectangle of straights with four right-hand corners of different radii, the line in the middle of
/// the first straight.
/// </summary>
sealed class Ring
{
    readonly List<(bool Arc, float From, float Len, float R)> _parts = new();
    public float Length { get; }
    public IReadOnlyList<(float From, float To, float R)> Arcs { get; }

    public Ring(float width, float height, float[] r)
    {
        float l1 = width - r[3] - r[0], l2 = height - r[0] - r[1], l3 = width - r[1] - r[2], l4 = height - r[2] - r[3];
        float at = 0f;
        void Add(bool arc, float len, float radius) { _parts.Add((arc, at, len, radius)); at += len; }
        Add(false, l1 / 2f, 0f);
        Add(true, MathF.PI / 2f * r[0], r[0]);
        Add(false, l2, 0f);
        Add(true, MathF.PI / 2f * r[1], r[1]);
        Add(false, l3, 0f);
        Add(true, MathF.PI / 2f * r[2], r[2]);
        Add(false, l4, 0f);
        Add(true, MathF.PI / 2f * r[3], r[3]);
        Add(false, l1 / 2f, 0f);
        Length = at;
        Arcs = _parts.Where(p => p.Arc).Select(p => (p.From, p.From + p.Len, p.R)).ToList();
    }

    public bool InArc(float s) => Arcs.Any(a => s >= a.From && s < a.To);

    /// <summary>The place of a distance along the lap (x east, z north; the lap runs clockwise).</summary>
    public (float X, float Z) At(float s)
    {
        double x = 0, z = 0, heading = 0;   // heading 0 = east, turning right lowers it
        foreach (var p in _parts)
        {
            float d = Math.Clamp(s - p.From, 0f, p.Len);
            if (!p.Arc) { x += d * Math.Cos(heading); z += d * Math.Sin(heading); }
            else
            {
                double turned = d / p.R;
                double cx = x + p.R * Math.Sin(heading), cz = z - p.R * Math.Cos(heading);   // the centre, to the right
                x = cx - p.R * Math.Sin(heading - turned);
                z = cz + p.R * Math.Cos(heading - turned);
                heading -= turned;
            }
            if (s < p.From + p.Len) break;
        }
        return ((float)x, (float)z);
    }
}

/// <summary>A driver on the ring: brakes for each corner, trails the brake in, holds a speed, accelerates out.</summary>
sealed class Sim
{
    readonly Ring _ring;
    readonly float _dt;
    public float[] Grip = { 1f };
    public float[] Margin = { 0f };
    /// <summary>Per lap, how well each of the four corners goes (a factor on the grip); null: all the same.</summary>
    public float[][]? Corner;
    public float TopSpeed = 75f;
    public float Power = 9f;
    public Action<int, float, TelemetryRecord>? Decorate;

    public Sim(Ring ring, float hz) { _ring = ring; _dt = 1f / hz; }

    /// <summary>Drives the laps into the store's current session, with their lap times. <paramref name="invalid"/>: laps the game does not count.</summary>
    public List<Frame> Run(LocalTelemetryStore store, int laps, int[]? invalid = null, Action<Frame>? onFrame = null)
    {
        var frames = new List<Frame>();
        float s = 0f, v = 42f, t = 0f, s1 = 0f, s2 = 0f;
        int lap = 0;
        bool lapInvalid = false;
        const float Lateral = 19f, BrakeDecel = 13f;
        for (int guard = 0; guard < 60000 && lap < laps; guard++)
        {
            float grip = Grip[Math.Min(lap, Grip.Length - 1)], margin = Margin[Math.Min(lap, Margin.Length - 1)];
            float Bias(float from) => Corner == null ? 1f : Corner[Math.Min(lap, Corner.Length - 1)][Enumerable.Range(0, 4).First(i => _ring.Arcs[i].From == from)];
            float throttle, brake, steering = 0f, accel, lateral = 0f;
            var arc = _ring.Arcs.FirstOrDefault(a => s >= a.From && s < a.To);
            if (arc.R > 0f)
            {
                float target = MathF.Sqrt(Lateral * arc.R) * grip * Bias(arc.From), p = (s - arc.From) / (arc.To - arc.From);
                steering = 0.22f + 6f / arc.R;
                lateral = v * v / arc.R;
                if (v > target + 0.3f && p < 0.5f) { brake = 0.12f + 0.35f * (1f - p); throttle = 0f; accel = -5f; }
                else if (p > 0.55f) { brake = 0f; throttle = 0.75f; accel = 3f; }
                else { brake = 0f; throttle = 0.3f; accel = 0f; }
            }
            else
            {
                var next = _ring.Arcs.FirstOrDefault(a => a.From > s);
                float bias = next.R <= 0f ? Bias(_ring.Arcs[0].From) : Bias(next.From);
                if (next.R <= 0f) next = (_ring.Arcs[0].From + _ring.Length, 0f, _ring.Arcs[0].R);
                float entry = MathF.Sqrt(Lateral * next.R) * grip * bias + 2f, room = next.From - s;
                if (v > entry && room <= (v * v - entry * entry) / (2f * BrakeDecel) + margin) { brake = 0.9f; throttle = 0f; accel = -BrakeDecel; }
                else { brake = 0f; throttle = 1f; accel = Power * (1f - v / TopSpeed); }
                if (room < 8f) steering = 0.06f;
            }
            var (x, z) = _ring.At(s);
            int gear = Math.Min(6, 1 + (int)(v / 13f));
            var rec = new TelemetryRecord
            {
                Lap = lap, LapDistance = s, LapTime = t, Speed = v, Throttle = throttle, Brake = brake, Steering = steering, Gear = gear,
                Rpm = 3000f + 5500f * (v % 13f) / 13f, CurrentSector = s < _ring.Length / 3f ? 0 : s < _ring.Length * 2f / 3f ? 1 : 2,
                LapInvalidated = lapInvalid, WorldPosition = new[] { x, 0f, z }, LocalAcceleration = new[] { lateral, 0f, -accel },
            };
            Decorate?.Invoke(lap, s, rec);
            if (rec.LapInvalidated) lapInvalid = true;
            store.SaveTelemetry(rec);
            var frame = new Frame(lap, s, t, v, rec.Throttle, rec.Brake, steering, gear, x, z);
            frames.Add(frame);
            onFrame?.Invoke(frame);

            float before = s;
            v = Math.Clamp(v + accel * _dt, 8f, TopSpeed);
            s += v * _dt;
            t += _dt;
            if (before < _ring.Length / 3f && s >= _ring.Length / 3f) s1 = t;
            if (before < _ring.Length * 2f / 3f && s >= _ring.Length * 2f / 3f) s2 = t;
            if (s >= _ring.Length)
            {
                s -= _ring.Length;
                float lapTime = t - s / v;
                bool valid = !lapInvalid && invalid?.Contains(lap) != true;
                store.SaveLapTime(lap + 1, lapTime, s1, s2 - s1, lapTime - s2, valid);
                t = s / v;
                lap++;
                lapInvalid = false;
            }
        }
        return frames;
    }
}

static class G
{
    public static string Text(string text) =>
        "t:\"" + text.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "\\r").Replace("\n", "\\n") + "\"";

    public static string F(float v) => float.IsNaN(v) ? "f:nan" : "f:" + BitConverter.SingleToInt32Bits(v).ToString("x8");
    public static string D(double v) => double.IsNaN(v) ? "d:nan" : "d:" + BitConverter.DoubleToInt64Bits(v).ToString("x16");

    static string Norm(string name) => name.Replace("_", "").ToLowerInvariant();

    /// <summary>A plain value as one word.</summary>
    public static string Val(object? value) => value switch
    {
        null => "n",
        bool b => $"b:{(b ? 1 : 0)}",
        int or long or uint or short or byte => $"i:{Convert.ToInt64(value)}",
        float f => F(f),
        double d => D(d),
        string s => Text(s),
        Enum e => $"i:{Convert.ToInt64(e)}",
        _ => "?" + value.GetType().Name,
    };

    /// <summary>One value, or one object with everything in it, as lines "path = value".</summary>
    public static void Dump(List<string> w, string path, object? value)
    {
        switch (value)
        {
            case null or bool or int or long or uint or short or byte or float or double or string or Enum:
                w.Add($"{path} = {Val(value)}");
                return;
            case ITuple tuple:
                for (int i = 0; i < tuple.Length; i++) Dump(w, $"{path}.{i}", tuple[i]);
                return;
            case IEnumerable list:
                var items = list.Cast<object?>().ToList();
                w.Add($"{path}.len = i:{items.Count}");
                for (int i = 0; i < items.Count; i++) Dump(w, $"{path}[{i}]", items[i]);
                return;
        }
        var type = value.GetType();
        var members = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanRead && p.GetIndexParameters().Length == 0 && p.Name != "EqualityContract")
            .Select(p => (Name: Norm(p.Name), Value: p.GetValue(value)))
            .OrderBy(m => m.Name, StringComparer.Ordinal);
        foreach (var (name, v) in members)
        {
            // (the moment a rating was saved is the clock's)
            if (name == "createdat" && v is string) { w.Add($"{path}.{name} = <now>"); continue; }
            Dump(w, $"{path}.{name}", v);
        }
    }

    /// <summary>What the detection measured of a pass (not the moment it was measured).</summary>
    public static object PassOf(CornerPassData p) => new
    {
        p.LapNumber, p.CornerNumber, p.EntryTime, p.ExitTime, p.BrakePointDistance, p.MaxBrakePressure, p.EntrySpeed, p.MinSpeed, p.ExitSpeed, p.MaxSteering,
        p.TrailBraking, p.ThrottleOnApex, p.CoastingDuration, p.EntryGear, p.ApexGear, p.ExitGear, p.ScreenshotBrakeId, p.ScreenshotExitId,
    };

    public static object LayoutOf(TrackLayout l) => new { l.TrackName, l.TrackVariation, l.TrackLength, l.LapsAnalyzed, l.Corners };

    static string Opt(float? v) => v is float f ? F(f) : "n";

    public static void Corners(List<string> w, string path, SessionCorners? c)
    {
        if (c == null) { w.Add($"{path} = n"); return; }
        w.Add($"{path} = {Text(c.Game)} {Text(c.Track)} {Text(c.Variation)} {F(c.Length)} turns {c.Map.Turns.Count} runs {c.Runs.Count}");
        foreach (var r in c.Runs)
            w.Add($"{path}.run = {r.TurnNumber} {r.Lap} {(r.Valid ? 1 : 0)} {r.InvalidReason ?? "-"} {(r.Towed ? 1 : 0)} {F(r.TechTime)} {F(r.CornerTime)} {F(r.ExitTime)} {Opt(r.BrakePoint)} {F(r.PeakBrake)} "
                + $"{Opt(r.BrakeRelease)} {Opt(r.TurnIn)} {F(r.MinSpeed)} {F(r.EntrySpeed)} {F(r.ExitSpeed)} {r.ApexGear}");
        if (c.Combined is not { } lap) w.Add($"{path}.combined = n");
        else w.Add($"{path}.combined = {F(lap.LapTime)} {F(lap.BestLapTime)} {F(lap.Gain)} {lap.Laps} {lap.LapsUsed} {(lap.Thin ? 1 : 0)} {lap.Pieces.Count}");
        w.Add($"{path}.most = " + (c.CombinedMost() is var (turn, seconds) ? $"{turn.Number} {F(seconds)}" : "n"));
    }

    public static void Samples(List<string> w, string path, List<CoachSample>? samples)
    {
        if (samples == null) { w.Add($"{path} = n"); return; }
        w.Add($"{path}.len = i:{samples.Count}");
        foreach (var s in samples)
            w.Add($"{path} = {F(s.LapDistance)} {F(s.LapTime)} {F(s.Speed)} {F(s.Throttle)} {F(s.Brake)} {F(s.Steering)} {s.Gear} {F(s.X)} {F(s.Z)} {(s.LapInvalidated ? 1 : 0)} {(s.InPit ? 1 : 0)}");
    }
}
