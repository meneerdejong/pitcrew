using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Data.Sqlite;
using PitCrewSharp.App;
using PitCrewSharp.Core.Championship;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Integrations.AssettoCorsa;
using PitCrewSharp.Services.Integrations.BeamNG;
using PitCrewSharp.Services.Localization;
using PitCrewSharp.Services.PaintBooth;
using PitCrewSharp.Services.Replay;

internal static class Program
{
    private static readonly List<object> Results = [];
    private static int _failures;
    private static readonly DateTime Epoch = new(2026, 10, 25, 14, 0, 0, DateTimeKind.Utc);

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Contains("--help"))
        {
            Console.WriteLine("TrackLimitsTest [--render] [--prepare-integrations]");
            Console.WriteLine("Default: disposable SQLite tests only. --render: offscreen fixture PNG; never Show().");
            Console.WriteLine("--prepare-integrations explicitly permits existing AC/BeamNG install APIs and missing AMS2 key download.");
            return 0;
        }
        if (args.Any(a => a is not ("--render" or "--prepare-integrations")))
        {
            Console.Error.WriteLine("Unknown argument. Use --help.");
            return 2;
        }
        string root = Path.Combine(Path.GetTempPath(), "PitCrewTrackLimitsTest",
            DateTime.UtcNow.ToString("yyyyMMddTHHmmssZ") + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Console.WriteLine("Artifacts: " + root);
        try
        {
            RecordingRoundTrip(root);
            LegacyMigration(root);
            LapValidityJoinerCases();
            AcCompletionRecorderCases(root);
            LocalDebugRecorder(root);
            if (args.Contains("--render")) Render(root);
            if (args.Contains("--prepare-integrations"))
                PrepareIntegrations().GetAwaiter().GetResult();
        }
        catch (Exception error)
        {
            Check(false, "Unhandled test exception: " + error);
        }
        finally
        {
            // Leave only this run's disposable databases/PNG for inspection; never open a user profile DB.
            SqliteConnection.ClearAllPools();
            System.Data.SQLite.SQLiteConnection.ClearAllPools();
            File.WriteAllText(Path.Combine(root, "results.json"),
                JsonSerializer.Serialize(new { failures = _failures, tests = Results },
                    new JsonSerializerOptions { WriteIndented = true }));
        }
        Console.WriteLine(_failures == 0 ? "PASS" : $"FAIL: {_failures}");
        return _failures == 0 ? 0 : 1;
    }

    private static void Check(bool ok, string name)
    {
        Console.WriteLine((ok ? "OK   " : "FAIL ") + name);
        Results.Add(new { name, passed = ok });
        if (!ok) _failures++;
    }

    private static bool Vector(float[]? actual, params float[] expected) =>
        actual != null && actual.Length == expected.Length && actual.SequenceEqual(expected);

    private static TrackLimitTelemetry Fixture() => new()
    {
        Source = "fixture.CSP", SourceVersion = "fixture-v1", ObservedAtUtc = Epoch,
        SourceTimeSeconds = 0, SourceSequence = 0, TrackId = "monza", LayoutId = "", CarId = "bmw_m3_e30",
        WheelsOutside = 0, AllowedTyresOut = 0, PenaltiesEnabled = false, LapValid = false,
        LapCuts = 0, LastLapCuts = null, PenaltyType = 0, PenaltyParameter = 0,
        JoinedLapValidityKnown = false, JoinedPreviousLapValid = null,
        LimitSteps = 0, StepsPerPenalty = null, StepsPerPoint = 2, NumPenalties = 0,
        PathLateralM = -1.25, TrackEdgeM = 0, AiLeftM = 0, AiRightM = null,
        BodySizeM = [1.75f, 1.35f, 4.3f],
        GeometrySource = "fixture.offline", GeometryKind = "candidate, not a legal boundary",
        GeometryLeftM = 5.5, GeometryRightM = 6, GeometryLateralM = 0, GeometryFlag = 1,
        Channels = new() { ["fixture.zero"] = 0, ["fixture.value"] = -2.5 },
        Wheels = Enumerable.Range(0, 4).Select(i => new WheelTrackTelemetry
        {
            ContactPoint = [i + 1, i + 2, i + 3], Position = [i + 4, i + 5, i + 6],
            ContactNormal = [i + 7, i + 8, i + 9], OutsideDirection = [i + 10, i + 11, i + 12],
            WidthM = .225, RadiusM = .30445, SurfaceValid = i == 2 ? null : i == 1,
            SurfaceSection = i, SurfaceOrigin = i == 3 ? -1 : 1, SurfaceType = i == 3 ? null : 255,
            SurfaceName = "fixture-gräs-" + i, SurfacePitlane = i == 2 ? null : false,
            SurfaceGrip = i == 2 ? null : 0, ContactMaterialId1 = i == 2 ? null : 0,
            ContactMaterialId2 = 7 + i, InContact = i == 2 ? null : false,
            Channels = new() { ["fixture.wheel"] = i, ["fixture.zero"] = 0 }
        }).ToArray()
    };

    private static TelemetryData Frame(int index, TrackLimitTelemetry? limits, int tyresOut) => new()
    {
        Timestamp = Epoch.AddMilliseconds(index * 50), SequenceNumber = (uint)index,
        GameState = GameState.IngamePlaying, SessionState = SessionState.Practice, RaceState = RaceState.Racing,
        TrackName = "monza", TrackVariation = "", CarName = "bmw_m3_e30", TrackLength = 5755,
        CurrentLap = 1, LapsCompleted = 0, CurrentLapTime = 60 + index * .05f,
        LapDistance = 100 + index, WorldPosition = [index, 0, 0], Speed = 30 + index,
        RPM = 5000 + index, Gear = 3, TyresOut = tyresOut, TrackLimits = limits
    };

    private static List<TelemetryData> Replay(string database, int session)
    {
        using var reader = new RecordedSessionReader(database, [session]);
        var result = new List<TelemetryData>();
        for (int i = 0; i < reader.TotalFrames; i++)
            result.Add(reader.ReadTelemetry() ?? throw new InvalidOperationException("Missing replay frame"));
        return result;
    }

    private static void RecordingRoundTrip(string root)
    {
        string folder = Path.Combine(root, "recording");
        string database;
        int session;
        var hooks = new Hooks();
        using (var store = new LocalTelemetryStore())
        {
            Check(store.Initialize(folder), "Disposable SQLite initialized: " + (store.LastInitError ?? "ok"));
            var recorder = new SessionRecorder(store, () => "Assetto Corsa", hooks);
            var source = Fixture();
            var frames = new[]
            {
                Frame(1, source, 0),
                Frame(2, null, 4),
                Frame(3, new TrackLimitTelemetry { Source = "fixture.invalid", SourceTimeSeconds = double.NaN }, 0)
            };
            // Grip per wheel (26 October 2026): given on the first frame, not by the game on the others
            frames[0].TyreSlipAngle = new[] { 4.5f, -4.5f, 3f, -3f };
            frames[0].TyreLoad = new[] { 4100f, 4200f, 4300f, 4400f };
            frames[0].TyreCamber = new[] { -2.5f, -2.5f, -1.5f, float.NaN };
            frames[0].TyreAligningTorque = new[] { 30f, -31f, 5f, -5f };
            frames[0].SteeringShaftTorque = -8.5f;
            foreach (var frame in frames)
            {
                recorder.UtcNow = () => frame.Timestamp;
                recorder.Now = () => frame.Timestamp.ToLocalTime();
                recorder.Classify(frame);
                if (recorder.Frame(frame)) recorder.EndIfInMenu(frame);
                recorder.SaveTelemetryIfLive(frame);
                if (frame.SequenceNumber == 1)
                {
                    source.Wheels[0].ContactPoint![0] = 999;
                    source.BodySizeM![0] = 999;
                    source.Channels.Clear();
                }
            }
            session = recorder.SessionId;
            Check(session > 0 && recorder.RecordCount == 3, "SessionRecorder saved all 3 base frames, including NaN optional source");
            recorder.EndSession();
            database = store.GetDatabasePath();
        }
        var replay = Replay(database, session);
        Check(replay.Count == 3, "LocalTelemetryStore → RecordedSessionReader returns all frames");
        var data = replay[0].TrackLimits;
        Check(data is { Source: "fixture.CSP", SourceVersion: "fixture-v1", SourceTimeSeconds: 0, SourceSequence: 0 }
            && data.ObservedAtUtc == Epoch && data.TrackId == "monza" && data.LayoutId == "" && data.CarId == "bmw_m3_e30",
            "Source, identity, zero source clock/sequence and original observation UTC preserved");
        Check(data is { WheelsOutside: 0, AllowedTyresOut: 0, PenaltiesEnabled: false, LapValid: false,
            LapCuts: 0, LastLapCuts: null, PenaltyType: 0, PenaltyParameter: 0 }, "False, zero and null verdict/settings remain distinct");
        Check(data is { JoinedLapValidityKnown: false, JoinedPreviousLapValid: null }
            && replay[0].LapValidityKnown == false && replay[0].PreviousLapValid == null,
            "Joined false/unknown flags survive snapshot storage and restore to replay frame");
        Check(data is { LimitSteps: 0, StepsPerPenalty: null, StepsPerPoint: 2, NumPenalties: 0,
            PathLateralM: -1.25, TrackEdgeM: 0, AiLeftM: 0, AiRightM: null }, "Optional limit scales and AI/edge fields preserved without defaults");
        Check(data is { GeometryLeftM: 5.5, GeometryRightM: 6, GeometryLateralM: 0, GeometryFlag: 1 }
            && data.GeometrySource == "fixture.offline" && data.GeometryKind.Contains("not a legal boundary")
            && Vector(data.BodySizeM, 1.75f, 1.35f, 4.3f), "Recorded geometry source/kind/body size retained, independent of later source mutation");
        Check(data?.Channels.Count == 2 && data.Channels["fixture.zero"] == 0
            && data.Channels["fixture.value"] == -2.5, "Named source channels survive the recording snapshot");
        Check(data?.Wheels.Length == 4, "Four wheel observations retained");
        for (int i = 0; i < Math.Min(data?.Wheels.Length ?? 0, 4); i++)
        {
            var wheel = data!.Wheels[i];
            Check(Vector(wheel.ContactPoint, i + 1, i + 2, i + 3)
                && Vector(wheel.Position, i + 4, i + 5, i + 6)
                && Vector(wheel.ContactNormal, i + 7, i + 8, i + 9)
                && Vector(wheel.OutsideDirection, i + 10, i + 11, i + 12),
                $"Wheel {i}: all four vectors preserved");
            Check(wheel.SurfaceValid == (i == 2 ? null : i == 1)
                && wheel.SurfacePitlane == (i == 2 ? null : false)
                && wheel.InContact == (i == 2 ? null : false)
                && wheel.SurfaceGrip == (i == 2 ? null : 0)
                && wheel.ContactMaterialId1 == (i == 2 ? null : 0)
                && wheel.ContactMaterialId2 == 7 + i && wheel.SurfaceSection == i
                && wheel.SurfaceOrigin == (i == 3 ? -1 : 1) && wheel.SurfaceType == (i == 3 ? null : 255)
                && wheel.SurfaceName == "fixture-gräs-" + i && wheel.WidthM == .225 && wheel.RadiusM == .30445
                && wheel.Channels["fixture.wheel"] == i && wheel.Channels["fixture.zero"] == 0,
                $"Wheel {i}: false/zero/null, raw IDs, material name, size and channels preserved");
        }
        Check(replay[1].TyresOut == 4 && replay[1].TrackLimits == null,
            "Native TyresOut=4 survives without any CSP source");
        Check(replay[2].Speed == 33 && replay[2].RPM == 5003 && replay[2].Gear == 3
            && replay[2].TrackLimits == null, "Nonfinite optional source cannot prevent base frame recording/replay");
        Check(hooks.Errors.Count == 0, "Recorder reports no telemetry database errors");
        using (var grip = new SqliteConnection($"Data Source={database};Mode=ReadOnly;Pooling=False"))
        {
            grip.Open();
            using var q = grip.CreateCommand();
            q.CommandText = @"SELECT tyre_slip_angle_fl, tyre_load_rr, tyre_camber_fl, tyre_camber_rr IS NULL, tyre_load_fl IS NULL,
                                     tyre_mz_fr, steering_torque, steering_torque IS NULL
                              FROM telemetry WHERE session_id = $s ORDER BY id";
            q.Parameters.AddWithValue("$s", session);
            using var r = q.ExecuteReader();
            var rows = new List<(double Slip, double Load, double Camber, bool CamberRrNull, bool LoadNull, double Mz, double Torque, bool TorqueNull)>();
            while (r.Read())
                rows.Add((r.IsDBNull(0) ? double.NaN : r.GetDouble(0), r.IsDBNull(1) ? double.NaN : r.GetDouble(1),
                    r.IsDBNull(2) ? double.NaN : r.GetDouble(2), r.GetInt32(3) == 1, r.GetInt32(4) == 1,
                    r.IsDBNull(5) ? double.NaN : r.GetDouble(5), r.IsDBNull(6) ? double.NaN : r.GetDouble(6), r.GetInt32(7) == 1));
            Check(rows.Count == 3 && rows[0] is { Slip: 4.5, Load: 4400, Camber: -2.5, CamberRrNull: true, LoadNull: false }
                && rows[1].LoadNull && rows[2].LoadNull,
                "Grip per wheel stored (slip angle, load, camber), NULL where the game gives none or a value is not finite");
            Check(rows.Count == 3 && rows[0] is { Mz: -31, Torque: -8.5, TorqueNull: false } && rows[1].TorqueNull && rows[2].TorqueNull,
                "Force feedback torques stored (aligning torque per wheel, steering shaft torque), NULL where not given");
        }

        foreach (string badJson in new[]
        {
            "{broken", "[]", """{"SourceTimeSeconds":"NaN"}""",
            """{"SourceTimeSeconds":1e999}""", """{"Wheels":null}""", """{"Wheels":[null]}"""
        })
        {
            Execute(database, "UPDATE telemetry SET track_limits_json=$json WHERE id=(SELECT MAX(id) FROM telemetry)",
                ("$json", badJson));
            var damaged = Replay(database, session)[2];
            Check(damaged.Speed == 33 && damaged.Gear == 3 && damaged.TyresOut == 0,
                "Corrupt optional JSON leaves base frame readable: " + badJson);
            Check(damaged.TrackLimits == null, "Corrupt/nonfinite optional JSON becomes unknown: " + badJson);
        }
    }

    private static void LegacyMigration(string root)
    {
        string folder = Path.Combine(root, "legacy");
        string database;
        int session;
        using (var store = new LocalTelemetryStore())
        {
            Check(store.Initialize(folder), "Legacy fixture initially created in its own folder");
            session = store.StartSession("monza", "bmw_m3_e30", "Practice", gameName: "Assetto Corsa");
            store.SaveTelemetry(new TelemetryRecord { Speed = 17, Gear = 2, TyresOut = 4,
                TrackLimitsJson = TrackLimitTelemetryCodec.Serialize(Fixture()) });
            store.EndSession();
            database = store.GetDatabasePath();
        }
        // Make the actual previous schema by removing only the newly introduced columns.
        Execute(database, "ALTER TABLE telemetry DROP COLUMN tyres_out");
        Execute(database, "ALTER TABLE telemetry DROP COLUMN track_limits_json");
        var before = Replay(database, session).Single();
        Check(before.Speed == 17 && before.TyresOut == -1 && before.TrackLimits == null,
            "Reader accepts an old database without either optional column; missing tyre-out is -1");
        using (var store = new LocalTelemetryStore())
        {
            Check(store.Initialize(folder), "LocalTelemetryStore automatically migrates previous schema");
            using var connection = Open(database);
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT count(*) FROM pragma_table_info('telemetry') WHERE name IN ('tyres_out','track_limits_json')";
            Check(Convert.ToInt32(cmd.ExecuteScalar()) == 2, "Both optional columns added by the real schema migration");
        }
        var after = Replay(database, session).Single();
        Check(after.Speed == 17 && after.TyresOut == -1 && after.TrackLimits == null,
            "Old migrated row keeps unknown -1/null, without inventing a clean lap");
    }

    private static SqliteConnection Open(string database)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = database, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    private static void LapValidityJoinerCases()
    {
        static TelemetryData Native(int lap, string track = "monza", string car = "bmw_m3_e30", string layout = "")
        {
            var frame = Frame(lap + 1, null, 0);
            frame.LapsCompleted = lap;
            frame.TrackName = track;
            frame.CarName = car;
            frame.TrackVariation = layout;
            return frame;
        }
        static TrackLimitTelemetry Csp(double lap, bool? current, bool? last = null,
            string track = "monza", string car = "bmw_m3_e30", string layout = "")
        {
            var result = new TrackLimitTelemetry
            {
                Source = "AC.CSP", TrackId = track, LayoutId = layout, CarId = car, LapValid = current,
                Channels = new() { ["ac.csp.lap_count"] = lap, ["ac.csp.lap_time_ms"] = 242220 }
            };
            if (last.HasValue) result.Channels["ac.csp.last_lap_valid"] = last.Value ? 1 : 0;
            return result;
        }
        var joiner = new AcLapValidityJoiner();
        Check(joiner.Apply(Native(0), Csp(0, false)) == new AcLapValidityObservation(false, null),
            "AC join: matching invalid source latches current native lap");
        // Actual CSV phase: sample7807 clears validity but still has lap0/time242220.
        var early = Native(0); early.CurrentLapTime = 242.220f;
        Check(joiner.Apply(early, Csp(0, true)) == new AcLapValidityObservation(false, null),
            "AC join: early valid clear with old count/clock cannot clean the ended lap");
        Check(joiner.Apply(early, null) == new AcLapValidityObservation(false, null),
            "AC join: stale/missing source cannot erase a witnessed invalid verdict");
        Check(joiner.Apply(Native(1), Csp(0, false, true)) == new AcLapValidityObservation(null, null),
            "AC join: native new lap plus old CSP count neither carries invalid nor associates previous verdict");
        Check(joiner.Apply(Native(1), Csp(1, true, false)) == new AcLapValidityObservation(true, null),
            "AC join: later matching current source starts clean but does not replay a missed completion event");
        Check(joiner.Apply(Native(1), null) == new AcLapValidityObservation(null, null),
            "AC join: source loss after only true leaves current validity unknown");
        joiner.Reset();
        joiner.Apply(Native(3), Csp(3, true));
        Check(joiner.Apply(Native(4), Csp(4, true, true)) == new AcLapValidityObservation(true, true),
            "AC join: matching new CSP count associates last-lap true at a native +1 boundary");
        Check(joiner.Apply(Native(5), Csp(5, true, false)) == new AcLapValidityObservation(true, false),
            "AC join: matching last-lap false stays separate from the new clean current lap");
        joiner.Apply(Native(5), Csp(5, false));
        Check(joiner.Apply(Native(6), null) == new AcLapValidityObservation(null, null),
            "AC join: first new native lap is unknown without source, without invalid carry");
        joiner.Apply(Native(6), Csp(6, false));
        Check(joiner.Apply(Native(6, track: "imola"), Csp(6, false)) == new AcLapValidityObservation(null, null),
            "AC join: changed native track resets latch and rejects old source identity");
        Check(joiner.Apply(Native(6, track: "imola"), Csp(6, true, track: "IMOLA")) ==
            new AcLapValidityObservation(true, null), "AC join: native/source IDs match case-insensitively");
        joiner.Apply(Native(6, track: "imola"), Csp(6, false, track: "imola"));
        joiner.Reset();
        Check(joiner.Apply(Native(6, track: "imola"), Csp(6, true, track: "imola")) ==
            new AcLapValidityObservation(true, null), "AC join: explicit Reset clears prior lap latch");
        Check(joiner.Apply(Native(6, track: "imola", layout: "gp"), Csp(6, false, track: "imola")) ==
            new AcLapValidityObservation(null, null), "AC join: layout mismatch remains unknown");
        Check(joiner.Apply(Native(6, track: "imola", layout: "gp", car: "other"),
            Csp(6, false, track: "imola", layout: "gp")) == new AcLapValidityObservation(null, null),
            "AC join: car change resets latch and rejects the prior car source");
        joiner.Reset();
        Check(joiner.Apply(Native(1), Csp(1.5, true)) == new AcLapValidityObservation(null, null)
            && joiner.Apply(Native(1), Csp(double.NaN, false)) == new AcLapValidityObservation(null, null),
            "AC join: fractional/nonfinite source counters cannot join");
        var missing = Csp(1, true); missing.Channels.Clear();
        Check(joiner.Apply(Native(1), missing) == new AcLapValidityObservation(null, null),
            "AC join: missing source lap counter is unknown");
        joiner.Apply(Native(1), Csp(1, false));
        Check(joiner.Apply(Native(0), Csp(0, true, true)) == new AcLapValidityObservation(true, null),
            "AC join: backwards native counter resets, without a completion event");
        Check(joiner.Apply(Native(2), Csp(2, true, true)) == new AcLapValidityObservation(true, null),
            "AC join: skipped native counts do not associate an unobserved previous lap");
    }

    private static void LocalDebugRecorder(string root)
    {
        using var debug = new DebugRecorder { UploadToServer = false };
        debug.StartRecording(Path.Combine(root, "local-debug"));
        debug.RecordEvent("fixture", "first");
        debug.RecordEvent("fixture", "second");
        debug.RecordFrame(Frame(1, Fixture(), 0), new AppDiagnostics());
        debug.RecordFrame(Frame(2, Fixture(), 0), new AppDiagnostics()); // intentionally throttled
        var buffer = (ICollection)typeof(DebugRecorder)
            .GetField("_uploadBuffer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(debug)!;
        Check(buffer.Count == 0, "Local-only debug header/events/telemetry never enter the upload buffer");
        string? output = debug.StopRecording();
        Check(buffer.Count == 0 && output != null && File.Exists(output),
            "Local-only debug footer stays local and saves its own temporary file");

        string folder = Path.Combine(root, "segmented-debug");
        using var segmented = new DebugRecorder { UploadToServer = false };
        segmented.StartRecording(folder);
        for (int i = 0; i < 3598; i++) segmented.RecordEvent("fixture", "before-flush");
        segmented.RecordFrame(Frame(1, Fixture(), 0), new AppDiagnostics());
        segmented.RecordEvent("fixture", "after-flush");
        string? finalPath = segmented.StopRecording();
        var files = Directory.GetFiles(folder, "*.json");
        Check(files.Length == 2 && finalPath != null && File.Exists(finalPath) &&
            files.Any(p => File.ReadAllText(p).Contains("before-flush")) &&
            File.ReadAllText(finalPath).Contains("after-flush") && File.ReadAllText(finalPath).Contains("footer"),
            "Stopping a segmented debug recording keeps the previous segment and returns the final file");
    }

    private static void AcCompletionRecorderCases(string root)
    {
        foreach (bool? completedVerdict in new bool?[] { null, true, false })
        {
            string name = completedVerdict?.ToString() ?? "unknown";
            string folder = Path.Combine(root, "ac-completion-" + name);
            string database;
            int session;
            using (var store = new LocalTelemetryStore())
            {
                Check(store.Initialize(folder), "AC completion fixture initialized: " + name);
                var recorder = new SessionRecorder(store, () => "Assetto Corsa", new Hooks());
                var joiner = new AcLapValidityJoiner();
                for (int i = 0; i <= 41; i++)
                {
                    bool completion = i == 41;
                    var csp = Fixture();
                    csp.Source = "AC.CSP";
                    csp.LapValid = true;
                    csp.Channels.Clear();
                    // Missing completion proof is represented by an old, otherwise valid CSP lap.
                    csp.Channels["ac.csp.lap_count"] = completion && completedVerdict.HasValue ? 1 : 0;
                    if (completion && completedVerdict.HasValue)
                        csp.Channels["ac.csp.last_lap_valid"] = completedVerdict.Value ? 1 : 0;
                    var frame = Frame(i + 1, csp, 0);
                    frame.Timestamp = Epoch.AddSeconds(i);
                    frame.TrackLength = 1000;
                    frame.WorldPosition = [i * 25, 0, 0];
                    frame.Speed = 25;
                    frame.LapDistance = completion ? 25 : i * 25;
                    frame.CurrentLapTime = completion ? 0 : i;
                    frame.LapsCompleted = completion ? 1 : 0;
                    frame.LastLapTime = completion ? 40 : 0;
                    var observed = joiner.Apply(frame, csp);
                    frame.LapValidityKnown = observed.CurrentValid.HasValue;
                    frame.LapInvalidated = observed.CurrentValid == false;
                    frame.PreviousLapValid = observed.CompletedLapValid;
                    csp.JoinedLapValidityKnown = frame.LapValidityKnown;
                    csp.JoinedPreviousLapValid = frame.PreviousLapValid;
                    recorder.UtcNow = () => frame.Timestamp;
                    recorder.Now = () => frame.Timestamp.ToLocalTime();
                    recorder.Classify(frame);
                    if (recorder.Frame(frame)) recorder.EndIfInMenu(frame);
                    recorder.SaveTelemetryIfLive(frame);
                }
                session = recorder.SessionId;
                recorder.EndSession();
                database = store.GetDatabasePath();
            }
            using (var connection = Open(database))
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = "SELECT COUNT(*), MAX(valid) FROM lap_times WHERE session_id=$id";
                cmd.Parameters.AddWithValue("$id", session);
                using var row = cmd.ExecuteReader();
                row.Read();
                Check(row.GetInt32(0) == 1 && row.GetInt32(1) == (completedVerdict == true ? 1 : 0),
                    "Real SessionRecorder clean-lap certification requires matching completion proof: " + name);
            }
            var replay = Replay(database, session);
            Check(replay.Count == 42 && replay[^1].BestLapTime == (completedVerdict == true ? 40 : 0),
                "Missing/invalid AC completion cannot become replay best lap; matching true can: " + name);
        }
    }

    private static void Execute(string database, string sql, params (string Name, object Value)[] parameters)
    {
        using var connection = Open(database);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        cmd.ExecuteNonQuery();
    }

    private static void Render(string root)
    {
        LocalizationService.Instance.SetLanguage("nl");
        var frame = Frame(1, Fixture(), 0);
        var window = new TrackLimitsWindow(() => ("AC", frame, "fixture: recorded geometry"));
        // Invoke the actual refresh logic without Loaded/Show or a native window.
        typeof(TrackLimitsWindow).GetMethod("Refresh", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, null);
        var values = (DataGrid)typeof(TrackLimitsWindow).GetField("_values", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
        string? RowValue(string localizedName) => ((IEnumerable)values.ItemsSource).Cast<object>()
            .Where(row => (string?)row.GetType().GetProperty("Name")!.GetValue(row) == localizedName)
            .Select(row => (string?)row.GetType().GetProperty("Value")!.GetValue(row)).SingleOrDefault();
        Check(RowValue(L.Get("track.measure.lapValid")) == L.Get("track.measure.no")
            && RowValue(L.Get("track.measure.stepsPenalty")) == L.Get("track.measure.unknown"),
            "Actual UI distinguishes false verdict from unknown scale");
        Check(!window.Title.StartsWith("track.measure.", StringComparison.Ordinal), "Window title has a real localization");
        var content = (FrameworkElement)window.Content;
        content.Measure(new Size(1050, 1250));
        content.Arrange(new Rect(0, 0, 1050, 1250));
        content.UpdateLayout();
        // An unshown tree needs the dispatcher/layout follow-up a normal window gets.
        var dispatch = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ContextIdle,
            new Action(() => dispatch.Continue = false));
        Dispatcher.PushFrame(dispatch);
        content.InvalidateMeasure();
        content.Measure(new Size(1050, 1250));
        content.Arrange(new Rect(0, 0, 1050, 1250));
        content.UpdateLayout();
        Check(values.Columns.All(c => c.ActualWidth > 100),
            "Offscreen dispatcher/layout pass resolves the real star-column widths");
        var bitmap = new RenderTargetBitmap(1050, 1250, 96, 96, PixelFormats.Pbgra32);
        // The window itself is never shown; composite its declared client background.
        var background = new DrawingVisual();
        using (var drawing = background.RenderOpen())
            drawing.DrawRectangle(window.Background, null, new Rect(0, 0, 1050, 1250));
        bitmap.Render(background);
        bitmap.Render(content);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        string path = Path.Combine(root, "track-limits-window.png");
        using (var file = File.Create(path)) encoder.Save(file);
        Check(File.Exists(path) && new FileInfo(path).Length > 10000,
            "Offscreen actual-window content rendered without Show(): " + path);
        window.Close();
    }

    private static async Task PrepareIntegrations()
    {
        // This branch is never entered by the default test command.
        string[] gameProcesses = ["acs", "acs_x86", "AMS2", "AMS2AVX", "BeamNG.drive.x64", "BeamNG.drive"];
        var running = new List<string>();
        foreach (string name in gameProcesses)
            foreach (var process in Process.GetProcessesByName(name))
            {
                using (process) running.Add(name);
            }
        if (running.Count > 0)
            throw new InvalidOperationException("Integrations unchanged while a game runs: " + string.Join(", ", running.Distinct()));
        var acState = AssettoCorsaIntegration.GetState();
        if (acState is AssettoCorsaIntegration.InstallState.Outdated or AssettoCorsaIntegration.InstallState.NotInstalled)
        {
            var installed = AssettoCorsaIntegration.Install();
            Check(installed.Success, "Explicit AC preparation: " + (installed.Error ?? string.Join(", ", installed.Paths)));
        }
        else Console.WriteLine("AC integration: " + acState);
        var beamState = BeamNGIntegration.GetState();
        if (beamState is BeamNGIntegration.InstallState.Outdated or BeamNGIntegration.InstallState.NotInstalled)
        {
            var installed = BeamNGIntegration.Install();
            Check(installed.Success, "Explicit BeamNG preparation: " + (installed.Error ?? string.Join(", ", installed.Paths)));
        }
        else Console.WriteLine("BeamNG integration: " + beamState);
        if (Ams2Install.FindInstallDir() != null && !PakKeys.Ready)
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(90) };
            int count = await PakKeys.DownloadAsync(http);
            Check(count == 32 && PakKeys.Ready, "Explicit AMS2 key-table preparation: " + Path.GetFileName(PakKeys.FilePath));
        }
        else Console.WriteLine("AMS2 key-table preparation: not needed / game not installed");
    }

    private sealed class Hooks : SessionRecorder.IHooks
    {
        public List<string> Errors { get; } = [];
        public void Log(string action, string detail) { if (action.Contains("Error", StringComparison.Ordinal)) Errors.Add(detail); }
        public void SessionStarting(TelemetryData t) { }
        public void SessionStarted(TelemetryData t, int sessionId) { }
        public void LapSaved(TelemetryData t, int storedLap, bool valid, bool first) { }
        public void LapCountChangedUnsaved(TelemetryData t) { }
        public void SessionClosing() { }
        public void SessionEnding(int sessionId) { }
        public void SessionEnded(int sessionId, int records) { }
        public void SessionCleared() { }
        public void TelemetrySaved(int records) { }
        public void SetupSaved(TelemetryData t) { }
    }
}
