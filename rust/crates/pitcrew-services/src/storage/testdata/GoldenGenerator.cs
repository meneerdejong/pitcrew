// Writes what the C# LocalTelemetryStore makes of a fixed script, for the Rust port to be held to
// (rust/crates/pitcrew-services/src/storage/parity_tests.rs runs the same script):
//
//   schema.txt     sqlite_master and the pragmas of a database made by Initialize on an empty folder
//   data.txt       what the write methods of the script returned, what the read methods gave while the last session
//                  was still being recorded, and every table after Dispose
//   reads.txt      what the read methods give after the store is opened again
//   telemetry.db   the database the C# store wrote (after Dispose)
//
// Build it outside the repo: a console project (net10.0-windows) with a ProjectReference to PitCrew.Services.csproj
// and this file as its only source (GoldenGenerator.csproj.txt), then: GoldenGenerator <output folder>.
// Times the store takes from the clock are written as <now>, random ids as <guid>.
using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using PitCrewSharp.Core.Championship;
using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Strategy;
using PitCrewSharp.Core.Timing;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Ai;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length < 1) { Console.WriteLine("GoldenGenerator <output folder>"); return 1; }
string outDir = Path.GetFullPath(args[0]);
Directory.CreateDirectory(outDir);
string work = Path.Combine(Path.GetTempPath(), "pitcrew-golden-" + Guid.NewGuid().ToString("N"));
// The logs of this run stay out of the player's own log folder
Environment.SetEnvironmentVariable(AppLog.FolderVariable, Path.Combine(work, "logs"));

// 1. The schema of a new database
string emptyDir = Path.Combine(work, "empty");
Directory.CreateDirectory(emptyDir);
using (var empty = new LocalTelemetryStore())
{
    if (!empty.Initialize(emptyDir)) { Console.WriteLine("Initialize: " + empty.LastInitError); return 1; }
}
Release();
File.WriteAllLines(Path.Combine(outDir, "schema.txt"), G.Schema(Path.Combine(emptyDir, "telemetry.db")));

// 2. The script
string dataDir = Path.Combine(work, "data");
Directory.CreateDirectory(dataDir);
var w = new List<string>();
using (var store = new LocalTelemetryStore())
{
    if (!store.Initialize(dataDir)) { Console.WriteLine("Initialize: " + store.LastInitError); return 1; }
    G.Script(store, w);
    w.Add("## reads while recording");
    G.Reads(store, w);
}
Release();
string db = Path.Combine(dataDir, "telemetry.db");
using (var c = new SqliteConnection($"Data Source={db};Pooling=False"))
{
    c.Open();
    using var cmd = c.CreateCommand();
    cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
    cmd.ExecuteNonQuery();
}
Release();
File.Copy(db, Path.Combine(outDir, "telemetry.db"), overwrite: true);
w.AddRange(G.Tables(db));
File.WriteAllLines(Path.Combine(outDir, "data.txt"), w);

// 3. The read methods on the store opened again
var reads = new List<string>();
using (var store = new LocalTelemetryStore())
{
    if (!store.Initialize(dataDir)) { Console.WriteLine("Initialize: " + store.LastInitError); return 1; }
    G.Reads(store, reads);
}
Release();
File.WriteAllLines(Path.Combine(outDir, "reads.txt"), reads);
try { Directory.Delete(work, true); } catch (IOException) { }
Console.WriteLine($"written to {outDir}: schema.txt, data.txt ({w.Count} lines), reads.txt ({reads.Count} lines), telemetry.db");
return 0;

static void Release()
{
    LocalTelemetryStore.ReleaseFileHandles();
    SqliteConnection.ClearAllPools();
    GC.Collect();
    GC.WaitForPendingFinalizers();
}

static class G
{
    // ── The text of a value ────────────────────────────────────────────────────

    static readonly Regex NowO = new(@"[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}\.[0-9]{7}Z");
    static readonly Regex NowSql = new(@"[0-9]{4}-[0-9]{2}-[0-9]{2} [0-9]{2}:[0-9]{2}:[0-9]{2}");
    static readonly Regex GuidN = new(@"\b[0-9a-f]{32}\b");

    public static string Mask(string text)
    {
        text = NowO.Replace(text, m => m.Value.StartsWith("2020") ? m.Value : "<now>");
        text = NowSql.Replace(text, m => m.Value.StartsWith("2020") ? m.Value : "<now-sql>");
        return GuidN.Replace(text, "<guid>");
    }

    public static string Text(string text) =>
        "t:\"" + Mask(text).Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "\\r").Replace("\n", "\\n") + "\"";

    static string F(float v) => float.IsNaN(v) ? "f:nan" : "f:" + BitConverter.SingleToInt32Bits(v).ToString("x8");
    static string D(double v) => double.IsNaN(v) ? "d:nan" : "d:" + BitConverter.DoubleToInt64Bits(v).ToString("x16");

    static string Time(DateTime at)
    {
        if (at.Kind == DateTimeKind.Local) at = at.ToUniversalTime();
        string kind = at.Kind == DateTimeKind.Utc ? "utc" : "unspec";
        return at.Year == 2020 || at.Ticks == 0 ? $"dt:{at.Ticks}:{kind}" : $"dt:<now>:{kind}";
    }

    static string Norm(string name) => name.Replace("_", "").ToLowerInvariant();

    /// <summary>One value, or one object with everything in it, as lines "path = value".</summary>
    public static void Dump(List<string> w, string path, object? value)
    {
        switch (value)
        {
            case null: w.Add($"{path} = n"); return;
            case bool b: w.Add($"{path} = b:{(b ? 1 : 0)}"); return;
            case int or long or uint or short or byte: w.Add($"{path} = i:{Convert.ToInt64(value)}"); return;
            case float f: w.Add($"{path} = {F(f)}"); return;
            case double d: w.Add($"{path} = {D(d)}"); return;
            case string s: w.Add($"{path} = {Text(s)}"); return;
            case DateTime at: w.Add($"{path} = {Time(at)}"); return;
            case Enum e: w.Add($"{path} = i:{Convert.ToInt64(e)}"); return;
            case TrackCornerMap map: w.Add($"{path} = {Text(map.ToJson())}"); return;
            case LapTrace trace:
                Dump(w, path + ".laptime", trace.LapTime);
                Dump(w, path + ".count", trace.Count);
                Dump(w, path + ".startdistance", trace.StartDistance);
                Dump(w, path + ".enddistance", trace.EndDistance);
                Dump(w, path + ".hasgap", trace.HasGap);
                return;
            case WelcomeFacts facts:
                Dump(w, path + ".name", facts.Name);
                Dump(w, path + ".sessions", facts.Sessions);
                Dump(w, path + ".track", facts.Track);
                Dump(w, path + ".recall", facts.Recall?.Sessions);
                Dump(w, path + ".focusturn", facts.FocusTurn?.Number);
                return;
            case EngineerHistory history:
                Dump(w, path + ".litresperlap", history.LitresPerLap);
                Dump(w, path + ".avglaptime", history.AvgLapTime);
                Dump(w, path + ".bestlaptime", history.BestLapTime);
                Dump(w, path + ".tyrewearperlap", history.TyreWearPerLap);
                return;
            case ITuple tuple:
                for (int i = 0; i < tuple.Length; i++) Dump(w, $"{path}.{i}", tuple[i]);
                return;
            case IEnumerable list:
                var items = list.Cast<object?>().ToList();
                if (value is HashSet<int> set) items = set.OrderBy(x => x).Cast<object?>().ToList();
                w.Add($"{path}.len = i:{items.Count}");
                for (int i = 0; i < items.Count; i++) Dump(w, $"{path}[{i}]", items[i]);
                return;
        }
        var type = value.GetType();
        var members = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanRead && p.GetIndexParameters().Length == 0 && p.Name != "EqualityContract")
            .Select(p => (Name: Norm(p.Name), Value: p.GetValue(value)))
            .Concat(type.GetFields(BindingFlags.Public | BindingFlags.Instance).Select(f => (Name: Norm(f.Name), Value: f.GetValue(value))))
            .OrderBy(m => m.Name, StringComparer.Ordinal);
        foreach (var (name, v) in members) Dump(w, $"{path}.{name}", v);
    }

    /// <summary>A call that may throw: its result, or "!err".</summary>
    static void Call(List<string> w, string path, Func<object?> call)
    {
        object? result;
        try { result = call(); }
        catch (Exception) { w.Add($"{path} = !err"); return; }
        Dump(w, path, result);
    }

    static void Do(List<string> w, string path, Action call)
    {
        try { call(); w.Add($"{path} = ok"); }
        catch (Exception) { w.Add($"{path} = !err"); }
    }

    /// <summary>An upload payload: its JSON, the names in order.</summary>
    static void Payload(List<string> w, string path, object payload)
    {
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(payload));
        foreach (var p in doc.RootElement.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
        {
            string v = p.Value.ValueKind switch
            {
                JsonValueKind.Number => D(p.Value.GetDouble()),
                JsonValueKind.String => Text(p.Value.GetString()!),
                JsonValueKind.Null => "n",
                JsonValueKind.True => "b:1",
                JsonValueKind.False => "b:0",
                _ => Text(p.Value.GetRawText()),
            };
            w.Add($"{path}.{p.Name} = {v}");
        }
    }

    // ── The database as text ───────────────────────────────────────────────────

    static string Cell(object value) => value switch
    {
        DBNull => "n",
        long i => $"i:{i}",
        double d => D(d),
        string s => Text(s),
        byte[] x => "x:" + Convert.ToHexString(x).ToLowerInvariant(),
        _ => "?" + value.GetType().Name,
    };

    public static List<string> Schema(string db)
    {
        var w = new List<string>();
        using var c = new SqliteConnection($"Data Source={db};Mode=ReadOnly;Pooling=False");
        c.Open();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT type, name, tbl_name, sql FROM sqlite_master ORDER BY type, name";
            using var r = cmd.ExecuteReader();
            while (r.Read()) w.Add($"{r.GetString(0)}|{r.GetString(1)}|{r.GetString(2)}|{Cell(r.GetValue(3))}");
        }
        foreach (var pragma in new[] { "user_version", "application_id", "journal_mode", "auto_vacuum", "encoding", "page_size" })
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "PRAGMA " + pragma;
            w.Add($"pragma {pragma} = {Cell(cmd.ExecuteScalar()!)}");
        }
        return w;
    }

    public static List<string> Tables(string db)
    {
        var w = new List<string>();
        using var c = new SqliteConnection($"Data Source={db};Mode=ReadOnly;Pooling=False");
        c.Open();
        var tables = new List<string>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name";
            using var r = cmd.ExecuteReader();
            while (r.Read()) tables.Add(r.GetString(0));
        }
        foreach (var table in tables)
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = $"SELECT * FROM \"{table}\" ORDER BY rowid";
            using var r = cmd.ExecuteReader();
            var rows = new List<string>();
            while (r.Read())
            {
                var cells = new List<string>();
                for (int i = 0; i < r.FieldCount; i++) cells.Add($"{r.GetName(i)}={Cell(r.GetValue(i))}");
                rows.Add(string.Join("|", cells));
            }
            w.Add($"## table {table} ({rows.Count} rows)");
            w.AddRange(rows);
        }
        return w;
    }

    // ── The script ─────────────────────────────────────────────────────────────

    static readonly DateTime T0 = new(2020, 5, 17, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>A square of 250 m a side, driven round: where the car is after <paramref name="dist"/> metres.</summary>
    static (float X, float Z) Square(float dist)
    {
        float d = dist % 1000f;
        if (d < 250f) return (d, 0f);
        if (d < 500f) return (250f, d - 250f);
        if (d < 750f) return (750f - d, 250f);
        return (0f, 1000f - d);
    }

    static float[] Four(float a) => new[] { a, a + 1f, a + 2f, a + 3f };
    static float[] Three(float a) => new[] { a, a + 0.5f, a + 1f };

    /// <summary>Frame <paramref name="k"/> (0..59) of telemetry lap <paramref name="lap"/>, every channel filled.</summary>
    static TelemetryRecord Frame(int lap, int k)
    {
        int i = lap * 60 + k;
        float dist = 5f + k * 16.5f;
        var (x, z) = Square(dist);
        bool off = lap == 1 && k >= 20 && k <= 22;
        return new TelemetryRecord
        {
            TyresOut = k % 9 == 0 ? -1 : k % 5,
            TrackLimitsJson = k == 7 ? "{\"cut\":true}" : null,
            Lap = lap,
            LapDistance = dist,
            CurrentSector = k / 20 + 1,
            LapInvalidated = lap == 2 && k > 40,
            Position = 3,
            LapTime = 0.25f + k * 0.5f,
            Sector1Time = k >= 20 ? 10.125f : 0f,
            Sector2Time = k >= 40 ? 10.25f : 0f,
            Sector3Time = 0f,
            SplitAhead = 1.5f + k * 0.01f,
            SplitBehind = 2.5f - k * 0.01f,
            Throttle = (k % 4) * 0.25f,
            Brake = k % 5 == 0 ? 0.5f : 0f,
            Steering = (k % 7 - 3) * 0.1f,
            Clutch = k % 10 == 0 ? 1f : 0f,
            Handbrake = k == 3 ? 0.75f : 0f,
            Speed = 30f + k * 0.25f,
            Rpm = 6000f + k * 50f,
            Gear = 3 + k % 3,
            BoostAmount = 0.1f * (k % 3),
            EngineTorque = 300f + k,
            TurboBoost = 1.25f,
            BrakeBias = 56.5f,
            FuelLevel = 0.9f - i * 0.0005f,
            LocalAcceleration = Three(0.5f + k * 0.01f),
            Orientation = Three(0.1f * (k % 6)),
            WorldPosition = new[] { x, 12.5f, z },
            AngularVelocity = Three(-0.25f),
            LocalVelocity = Three(k * 0.125f),
            TyreTemp = Four(80f + k * 0.1f),
            TyreTempLeft = Four(81f),
            TyreTempCenter = Four(82f + lap),
            TyreTempRight = Four(83f),
            TyreWear = Four(0.01f + i * 0.0001f),
            TyrePressure = Four(160f + k * 0.05f),
            BrakeTemp = Four(400f + k),
            BrakeDamage = Four(0.001f),
            SuspensionDamage = Four(0.002f),
            SuspensionTravel = Four(0.03f),
            RideHeight = Four(4.5f),
            TyreRPS = Four(90f + k * 0.5f),
            Terrain = off ? new uint[] { 7, 7, 7, 0 } : new uint[] { 0, 0, 10, 0 },
            TyreTreadTemp = Four(85f),
            TyreLayerTemp = Four(86f),
            TyreCarcassTemp = Four(87f),
            TyreRimTemp = Four(60f),
            TyreAirTemp = Four(55f),
            TyreHeight = Four(0.33f),
            WheelPosY = Four(-0.2f),
            TyreSlipAngle = k % 2 == 0 ? Four(0.02f) : null,
            TyreLoad = k % 2 == 0 ? Four(3500f) : null,
            TyreCamber = k % 2 == 0 ? Four(-2.5f) : null,
            TyreAligningTorque = k % 2 == 0 ? Four(12f) : null,
            SteeringShaftTorque = k % 3 == 0 ? float.NaN : 4.5f + k,
            SteeringForceRaw = k % 3 == 0 ? float.NaN : -0.75f * k,
            OilTemp = 105.5f,
            WaterTemp = 92.25f,
            AmbientTemp = 21.5f,
            TrackTemp = 30.25f,
            AeroDamage = lap >= 3 ? 0.125f : 0f,
            EngineDamage = 0.0625f,
            CrashState = lap == 2 && k == 30 ? 3 : 0,
            ClutchTemp = 150f,
            ClutchWear = 0.05f,
            PitMode = lap == 0 && k < 3 ? 1 : 0,
            PitSchedule = 0,
            FlagColour = k == 50 ? 2 : 0,
            FlagReason = k == 50 ? 1 : 0,
            YellowFlagState = 0,
            DrsState = k % 2,
            ErsMode = 2,
            BatteryCharge = k % 4 == 0 ? -1f : 0.5f + k * 0.005f,
            ElectricMotorState = 1,
            BrakeMigration = k % 6 == 0 ? -1f : 1.25f,
            MotorMap = k % 8 == 0 ? -1 : 4,
            RainDensity = lap == 4 ? 0.25f : 0f,
            SnowDensity = 0f,
            WindSpeed = 3.5f,
            WingFront = 5.5f,
            WingRear = 8.5f,
            WorldFastestS1 = 9.5f,
            WorldFastestS2 = 9.75f,
            WorldFastestS3 = 10f,
            NumSectors = 3,
        };
    }

    static CornerPassData Pass(int session, int lap, int corner) => new()
    {
        SessionId = session,
        LapNumber = lap,
        CornerNumber = corner,
        EntryTime = 5f + corner,
        ApexTime = 6.5f + corner,
        ExitTime = 8.25f + corner + lap * 0.125f,
        BrakePointDistance = 200f * corner - 20f,
        MaxBrakePressure = 0.875f,
        BrakeDuration = 1.25f,
        EntrySpeed = 55.5f,
        ApexSpeed = 28.25f + lap,
        ExitSpeed = 40.5f,
        MinSpeed = 27.75f,
        EntryGear = 5,
        ApexGear = 2 + corner % 2,
        ExitGear = 3,
        TrailBraking = (lap + corner) % 2 == 0,
        ThrottleOnApex = 0.125f,
        MaxSteering = 0.625f,
        CoastingDuration = 0.375f,
        ScreenshotBrakeId = corner == 1 ? $"shot-brake-{lap}" : null,
        ScreenshotTurnInId = corner == 1 ? $"shot-turnin-{lap}" : null,
        ScreenshotThrottleId = null,
        ScreenshotExitId = corner == 2 ? $"shot-exit-{lap}" : null,
        Timestamp = T0.AddSeconds(lap * 30 + corner),
    };

    static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    const string Ams2 = "Automobilista 2", Ring = "Testring", Gp = "GP", Car = "Formula Test";

    public const string PulledSession = @"{""id"": 9100, ""track_name"": ""Cloudring"", ""track_variation"": ""Short"", ""car_name"": ""Cloud Car"",
        ""car_class"": null, ""session_type"": ""Race"", ""track_length"": 2345.5, ""started_at"": ""2020-03-01T10:00:00Z"",
        ""ended_at"": ""2020-03-01T10:30:00Z"", ""game_name"": ""Le Mans Ultimate"", ""weather_ambient_temp"": 18.5,
        ""weather_track_temp"": null, ""weather_rain_density"": 0.5, ""setup_brake_bias"": 54.25, ""setup_wing_front"": 3,
        ""setup_anti_lock"": 2, ""setup_traction_control"": true, ""setup_tyre_pressure_fl"": 1.75, ""setup_max_rpm"": 9000,
        ""setup_num_gears"": 6, ""client_session_id"": ""cloud-abc"", ""total_telemetry"": 3, ""total_laps"": 2}";
    public const string PulledTelemetry = @"[
        {""timestamp"": ""2020-03-01T10:00:01Z"", ""lap"": 0, ""lap_distance"": 10.5, ""current_sector"": 1, ""lap_invalidated"": false,
         ""position"": 2, ""lap_time"": 1.25, ""throttle"": 1, ""brake"": 0, ""steering"": -0.125, ""speed"": 44.5, ""rpm"": 7000,
         ""gear"": 4, ""fuel_level"": 0.75, ""world_pos_x"": 1.5, ""world_pos_y"": 2.5, ""world_pos_z"": 3.5,
         ""tyre_temp_fl"": 80.5, ""tyre_wear_rr"": 0.02, ""brake_temp_fl"": 300, ""oil_temp"": 100, ""crash_state"": 0,
         ""pit_mode"": 1, ""flag_colour"": 0, ""rain_density"": 0.5, ""wing_rear"": 7.5},
        {""timestamp"": ""2020-03-01T10:00:02Z"", ""lap"": 0, ""lap_distance"": 55.25, ""lap_invalidated"": true, ""speed"": 45.5,
         ""gear"": 5, ""local_accel_x"": 0.5, ""orientation_y"": 1.5, ""tyre_pressure_fl"": 170.5, ""engine_damage"": 0.25},
        {""timestamp"": ""2020-03-01T10:00:03Z"", ""lap"": 1, ""lap_distance"": 99.75, ""speed"": 46.5, ""gear"": 5, ""sector1_time"": 20.5}]";
    public const string PulledLaps = @"[
        {""lap_number"": 1, ""lap_time"": 81.25, ""sector1"": 20.5, ""sector2"": 30.25, ""sector3"": null, ""valid"": true, ""timestamp"": ""2020-03-01T10:01:22Z""},
        {""lap_number"": 2, ""lap_time"": 80.5, ""valid"": 0, ""timestamp"": ""2020-03-01T10:02:43Z""}]";

    public static void Script(LocalTelemetryStore store, List<string> w)
    {
        w.Add("## script");
        // Settings
        store.SaveCoachSetting("coach_volume", "0.8");
        store.SaveCoachSetting("coach_volume", "0.9");
        store.SaveCoachSetting(LocalTelemetryStore.GameDriverNameSetting, "Test Driver");
        Do(w, "coach_atomic", () => store.SaveCoachSettingsAtomically(new Dictionary<string, string> { ["jack_level"] = "3", ["jack_mode"] = "calm" }, durable: true));
        Do(w, "coach_atomic_plain", () => store.SaveCoachSettingsAtomically(new Dictionary<string, string> { ["jack_level"] = "4" }));
        Do(w, "experiment_atomic", () => store.SaveExperimentSettingsAtomically(new Dictionary<string, string> { ["experiment_share"] = "off", ["experiment_queue"] = "[]" }));

        // Session 1: practice on the test ring, five laps recorded
        int s1 = store.StartSession(Ring, Car, "Practice", Gp, "F-Test", 1000f, Ams2, 21.5f, 30.25f, 0f, 3.5f);
        Dump(w, "s1", s1);
        store.UpdateSessionSetup(s1, 56.5f, 1.6f, 1.61f, 1.5f, 1.51f, 3, 4, 5.5f, 8.5f, 110f, 55.5f,
            "Soft", "Soft", "Medium", null, 3.1f, 3.2f, 5.1f, 5.2f, 2, 12500f, 7);
        float[] lapTimes = { 30.5f, 30.25f, 30f, 30.75f, 31f };
        var saved = new List<int>();
        for (int lap = 0; lap < 5; lap++)
        {
            for (int k = 0; k < 60; k++) saved.Add(store.SaveTelemetry(Frame(lap, k)));
            store.SaveLapTime(lap + 1, lapTimes[lap], lap == 3 ? null : 10.125f, lap == 3 ? null : 10.25f, lap == 3 ? null : lapTimes[lap] - 20.375f, lap != 2);
            for (int corner = 1; corner <= 3; corner++) store.SaveCornerPass(Pass(s1, lap + 1, corner));
        }
        Dump(w, "save_telemetry.first", saved[0]);
        Dump(w, "save_telemetry.last", saved[^1]);
        Dump(w, "total_records", store.TotalRecords);
        Dump(w, "current_session_id", store.CurrentSessionId);
        Dump(w, "telemetry_rows_dropped", store.TelemetryRowsDropped);

        store.SaveTrackLayout(new TrackLayout
        {
            TrackName = Ring, TrackVariation = Gp, TrackLength = 1000f, LastUpdated = T0, LapsAnalyzed = 5, GameVersion = "1.6",
            Corners =
            {
                new Corner { CornerNumber = 1, EntryDistance = 200f, ApexDistance = 250f, ExitDistance = 300f, TypicalBrakePoint = 180f, Direction = "Left", CornerType = "Slow", CornerName = "Eén \"quote\"", IsOvertakingSpot = true },
                new Corner { CornerNumber = 2, EntryDistance = 450f, ApexDistance = 500f, ExitDistance = 550.5f, TypicalBrakePoint = 430.25f, Direction = "Left", CornerType = "Medium" },
            },
        });
        var map = new TrackCornerMap
        {
            TrackLength = 1000f,
            Turns =
            {
                new TrackTurn { Number = 1, Start = 200f, End = 300f, Apex = 250f, Left = true, AngleDeg = 90f, MinSpeedKph = 80.5f, SegmentStart = 100f },
                new TrackTurn { Number = 2, Start = 450f, End = 550f, Apex = 500f, Left = true, AngleDeg = 90f, MinSpeedKph = 82f, SegmentStart = 300f },
                new TrackTurn { Number = 3, Start = 700f, End = 800f, Apex = 750f, Left = true, AngleDeg = 90f, MinSpeedKph = 79.25f, SegmentStart = 550f },
            },
        };
        store.SaveCoachTrackMap(Ams2, Ring, Gp, map);
        store.SaveCoachFocus(Ams2, Ring, Gp, Car, s1, 2, "ApexSlow", 2);
        Dump(w, "focus_plan", store.SaveCoachFocusPlan(new[]
        {
            new FocusPoint(s1, 2, "minimum_speed", "You lose most there"),
            new FocusPoint(s1, 3, "line", null),
        }));
        Dump(w, "focus_plan_unknown", store.SaveCoachFocusPlan(new[] { new FocusPoint(s1, 1, "no_such_aspect", null) }));
        Dump(w, "focus_plan_empty", store.SaveCoachFocusPlan(Array.Empty<FocusPoint>()));
        store.SaveCoachNote(s1, 4, 6, 20, "F-Test", "wing +1");
        store.SaveCoachNote(s1, null, null, null, null, null);
        var skills = new SortedDictionary<string, float>(StringComparer.Ordinal)
        {
            ["aggression"] = 0.75f, ["avoidance_of_mistakes"] = 0.5f, ["consistency"] = 0.625f, ["defending"] = 0.25f,
            ["qualifying_skill"] = 0.875f, ["race_skill"] = 0.8125f,
        };
        store.SaveAiLap(new AiLapRecord
        {
            SessionId = s1, AtUtc = T0.AddSeconds(31), SessionType = "Race", Track = Ring, TrackVariation = Gp, DriverName = "A. Ivanov",
            IsPlayer = false, CarClass = "F-Test", CarName = Car, Lap = 1, LapTime = 31.5f, Invalid = false, PitLap = true, SeenWhole = true,
            Traffic = 0.25f, Position = 2, RainDensity = 0f, AmbientTemp = 21.5f, TrackTemp = 30.25f, AiFile = "F-Test.xml",
            AiFileWrittenUtc = T0.AddDays(-1), AiAmbiguous = true, Skills = skills,
        });
        store.SaveAiLap(new AiLapRecord { SessionId = 0, AtUtc = T0.AddSeconds(32.5), DriverName = "Player", IsPlayer = true, Lap = 1, LapTime = 30.5f });
        store.SaveAiDuel(new AiDuelRecord
        {
            SessionId = s1, AtUtc = T0.AddSeconds(62), Track = Ring, TrackVariation = Gp, CarClass = "F-Test", Lap = 2, Attacker = "A. Ivanov",
            Defender = "B. Jones", AttackerIsPlayer = false, DefenderIsPlayer = false, GapBefore = 0.4, GapAfter = -0.2, AttackerLapTime = 30.9,
            DefenderLapTime = 31.5, Pit = false, Invalid = true, AttackerFile = "F-Test.xml", DefenderFile = null, AttackerSkills = skills,
        });
        store.SaveAiDuel(new AiDuelRecord { SessionId = 0, AtUtc = T0, Lap = 3, Attacker = "Player", Defender = "A. Ivanov", AttackerIsPlayer = true, GapBefore = 0.5, GapAfter = 0.25, DefenderSkills = skills });
        store.SaveDriftRun(new DriftRunRecord
        {
            ExternalRef = "drift-1", SessionId = s1, GameName = "BeamNG.drive", TrackName = "Drift Lot", CarName = "Slider", TotalPoints = 12345.5,
            BestChainPoints = 4000.25, ChainsBanked = 7, ChainsLost = 2, Transitions = 15, Spins = 1, Hits = 3, DriftSeconds = 88.5,
            DurationSeconds = 240.25, AverageAngle = 32.5, MaxAngle = 71.25, MaxSpeedKmh = 130.5, BonusPoints = 500, NearMisses = 4,
            Full360s = 1, TandemSeconds = 12.5, ClosestWall = 0.35, PartsLost = 2, Crashes = 1, DamagePoints = 150.5, StartedAtUtc = T0,
        });
        store.SaveDriftRun(new DriftRunRecord { ExternalRef = "drift-2", GameName = "Assetto Corsa", TrackName = "Drift Lot", CarName = "Slider", TotalPoints = 10, StartedAtUtc = T0.AddSeconds(1) });
        store.SaveDestructionRun(new DestructionRunRecord
        {
            ExternalRef = "wreck-1", SessionId = s1, GameName = "BeamNG.drive", TrackName = "Arena", CarName = "Banger", DestructionPoints = 900.5,
            StylePoints = 300.25, BestComboPoints = 120, Tricks = 5, Jumps = 2, Flips = 1, Rolls = 3, PartsLost = 9, Crushes = 1, DamageDealt = 55.5,
            CarsWrecked = 2, Rollovers = 1, LongestAir = 2.5, HighestAir = 4.25, MaxDestruction = 0.875, DurationSeconds = 181.5, StartedAtUtc = T0,
        });
        store.SaveDestructionRun(new DestructionRunRecord { ExternalRef = "wreck-2", GameName = "BeamNG.drive", TrackName = "Arena", CarName = "Banger", DestructionPoints = 100, StylePoints = 50, StartedAtUtc = T0 });
        store.SaveRallyStage(new RallyStageRecord
        {
            ExternalRef = "stage-1", SessionId = s1, GameName = "DiRT Rally 2.0", TrackName = "Forest", CarName = "Group B", StageTime = 245.5,
            Distance = 6100.5, StageLength = 6200, AverageSpeedKmh = 91.25, TopSpeedKmh = 170.5, Hits = 2, WorstCondition = 3, GameTimed = true,
            Splits = new[] { 60.5f, 121.25f, 183f }, StartedAtUtc = T0,
        });
        store.SaveRallyStage(new RallyStageRecord { ExternalRef = "stage-2", GameName = "DiRT Rally 2.0", TrackName = "Forest", CarName = "Group B", StageTime = 250.25, Distance = 6100, StartedAtUtc = T0.AddSeconds(5) });
        store.EndSession();

        // Session 2: the same circuit in another game
        int s2 = store.StartSession(Ring, "GT Test", "Race", null, null, 1010f, "Assetto Corsa");
        Dump(w, "s2", s2);
        for (int k = 0; k < 12; k++) store.SaveTelemetry(Frame(0, k));
        store.SaveLapTime(1, 33.5f, null, null, null, true);
        store.SaveLapTime(2, 32.25f, 11f, 11f, 10.25f, true);
        store.SaveCoachNote(s2, 1, 2, 12, "", "");
        store.EndSession();

        // Session 3: a race on the test ring with the same car, wet
        int s3 = store.StartSession(Ring, Car, "Race", Gp, "F-Test", 1000f, Ams2, 15f, 17.5f, 0.75f, 9.5f);
        Dump(w, "s3", s3);
        store.UpdateSessionSetup(s3, 55f, 1.6f, 1.6f, 1.5f, 1.5f, 0, 0, 6f, 9f, 110f, 80f, null, null, null, null, 3f, 3f, 5f, 5f, 0, 12500f, 7);
        for (int k = 0; k < 6; k++) store.SaveTelemetry(Frame(0, k));
        store.SaveLapTime(1, 36.5f, 12f, 12.25f, 12.25f, true);
        store.EndSession();

        // Session 4: goes again
        int s4 = store.StartSession("Gone", "Gone Car", "Practice");
        Dump(w, "s4", s4);
        store.SaveTelemetry(Frame(0, 0));
        store.SaveLapTime(1, 99f, null, null, null, false);
        store.SaveCornerPass(Pass(s4, 1, 1));
        Do(w, "delete_recording", () => store.DeleteSession(s4));
        store.EndSession();
        Do(w, "delete_session", () => store.DeleteSession(s4));
        Do(w, "delete_session_none", () => store.DeleteSession(0));

        // Language packs and the player's own lines
        store.SaveTranslations("nl", new List<(string, string, int, string, bool, bool, string?)>
        {
            ("jack", "brake_late", 0, "Rem later", false, true, "jack_brake_late_0.ogg"),
            ("jack", "brake_late", 1, "Later remmen", false, false, null),
            ("carlo", "fuel_low", 0, "Brandstof laag: {laps} ronden", true, false, null),
        });
        store.SaveTranslations("de", new List<(string, string, int, string, bool, bool, string?)> { ("fred", "start", 0, "Los geht's", true, true, "fred_start_0.ogg") });
        store.SetLanguagePackVersion("nl", 7, 2);
        store.SetLanguagePackVersion("de", 3);
        store.SetLanguagePackVersion("fr", 1, 0);
        store.DeleteLanguagePack("fr");
        store.SaveCustomResponse("jack", "brake_late", "nl", "Eigen tekst");
        store.SaveCustomResponse("jack", "brake_late", "nl", "Eigen tekst 2");
        store.SaveCustomResponse("carlo", "fuel_low", "nl", "Tanken!");
        store.SaveCustomResponse("fred", "start", "en", "Go go go");

        // The sync: what is waiting, then one session up
        Call(w, "sync.unsynced_sessions", () => store.GetUnsyncedSessions());
        Call(w, "sync.stats", () => store.GetSyncStats());
        store.MarkSessionSynced(s1, 9001);
        store.StoreServerSessionId(s2, 9002);
        Call(w, "sync.partial", () => store.GetPartialSyncedSessions());
        Call(w, "sync.unsynced_telemetry", () => store.GetUnsyncedTelemetry(s1, 3));
        TelemetryUploadBatch Prepare(int server, List<SyncTelemetry> frames) =>
            new(server, $"key-{server}-{frames[0].LocalId}", frames.Select(f => f.LocalId).ToList(), $"{{\"n\":{frames.Count}}}");
        var batch = store.GetTelemetryUploadBatch(s1, 9001, 250, Prepare);
        Dump(w, "sync.batch", batch);
        Call(w, "sync.batch_again", () => store.GetTelemetryUploadBatch(s1, 9001, 10, Prepare));
        Call(w, "sync.pending", () => store.HasPendingTelemetryBatches());
        Do(w, "sync.complete", () => store.CompleteTelemetryUploadBatch(s1, batch!));
        Do(w, "sync.complete_twice", () => store.CompleteTelemetryUploadBatch(s1, batch!));
        Call(w, "sync.batch_stale", () => store.GetTelemetryUploadBatch(s1, 9001, 20, Prepare));
        Call(w, "sync.batch_other_server", () => store.GetTelemetryUploadBatch(s1, 9009, 20, Prepare));
        var rest = store.GetUnsyncedTelemetry(s1);
        Dump(w, "sync.rest", rest.Count);
        store.MarkTelemetrySynced(rest.Select(f => f.LocalId).ToList());
        Call(w, "sync.sessions_laps", () => store.GetSessionsWithUnsyncedLapTimes());
        var laps = store.GetUnsyncedLapTimes(s1);
        Dump(w, "sync.unsynced_laps", laps);
        store.MarkLapTimesSynced(laps.Select(l => l.LocalId).ToList());
        Call(w, "sync.sessions_passes", () => store.GetSessionsWithUnsyncedCornerPasses());
        var passes = store.GetUnsyncedCornerPasses(s1, 4);
        Dump(w, "sync.unsynced_passes", passes);
        store.MarkCornerPassesSynced(passes.Select(p => p.LocalId).ToList());
        Call(w, "sync.unsynced_passes_left", () => store.GetUnsyncedCornerPasses(s1, 100).Count);
        store.MarkAllCornerPassesSynced(s1);
        Call(w, "sync.ready", () => store.GetReadyUploadCompletions());
        Do(w, "sync.completion_sent", () => store.MarkUploadCompletionSent(s1, 9001));
        Call(w, "sync.ready_after", () => store.GetReadyUploadCompletions());
        Call(w, "sync.unsynced_settings", () => store.GetUnsyncedCoachSettings());
        store.MarkCoachSettingsSynced(new List<string> { "coach_volume", "jack_mode" });
        store.MarkCustomResponsesSynced("nl");
        var drifts = store.GetUnsyncedDriftRuns();
        Dump(w, "sync.drifts", drifts);
        foreach (var run in drifts) Payload(w, $"sync.drift_payload.{run.ExternalRef}", run.ToUploadPayload());
        store.MarkDriftRunSynced("drift-1");
        var wrecks = store.GetUnsyncedDestructionRuns();
        Dump(w, "sync.wrecks", wrecks);
        foreach (var run in wrecks) Payload(w, $"sync.wreck_payload.{run.ExternalRef}", run.ToUploadPayload());
        store.MarkDestructionRunSynced("wreck-2");
        var stages = store.GetUnsyncedRallyStages();
        Dump(w, "sync.stages", stages);
        foreach (var stage in stages) Payload(w, $"sync.stage_payload.{stage.ExternalRef}", stage.ToUploadPayload());
        store.MarkRallyStageSynced("stage-1");

        // The download: a session of the server, its frames and laps
        var pulled = Json(PulledSession);
        Call(w, "pull.prepare_new", () => store.PrepareSessionPull(pulled));
        int cloud = store.GetLocalSessionIdByServerId(9100);
        Dump(w, "pull.local", cloud);
        Call(w, "pull.state", () => store.GetCloudDownloadState(cloud));
        Call(w, "pull.state_none", () => store.GetCloudDownloadState(4242));
        Call(w, "pull.incomplete", () => store.GetIncompleteDownloadCount());
        Do(w, "pull.telemetry_wrong_offset", () => store.InsertPulledTelemetry(cloud, Json(PulledTelemetry), 5, 77));
        Do(w, "pull.telemetry", () => store.InsertPulledTelemetry(cloud, Json(PulledTelemetry), 0, 77));
        Call(w, "pull.offset", () => store.GetPullOffset(cloud));
        Call(w, "pull.prepare_partial", () => store.PrepareSessionPull(pulled));
        Do(w, "pull.laps_index", () => store.InsertPulledLapTimes(cloud, Json(PulledLaps), replaceExisting: true));
        Do(w, "pull.laps", () => store.InsertPulledLapTimes(cloud, Json(PulledLaps), completePull: true));
        Call(w, "pull.prepare_complete", () => store.PrepareSessionPull(pulled));
        Call(w, "pull.refresh_known", () => store.RefreshCloudSessionMetadata(Json(@"{""id"": 9100, ""total_telemetry"": 2}")));
        Call(w, "pull.refresh_local", () => store.RefreshCloudSessionMetadata(Json(@"{""id"": 9001, ""total_telemetry"": 999999}")));
        Call(w, "pull.refresh_new", () => store.RefreshCloudSessionMetadata(Json(@"{""id"": 9200, ""track_name"": ""Index Only"", ""car_name"": ""Car"", ""session_type"": ""Practice"", ""started_at"": ""2020-04-01T08:00:00Z""}")));
        Call(w, "pull.insert", () => store.InsertPulledSession(Json(@"{""id"": 9300, ""track_name"": 12, ""car_name"": ""Car"", ""track_length"": ""long""}")));
        Call(w, "pull.prepare_local", () => store.PrepareSessionPull(Json(@"{""id"": 9001}")));
        Call(w, "pull.prepare_bad", () => store.PrepareSessionPull(Json(@"{""name"": 1}")));
        Do(w, "forget_server_copy", () => store.ForgetServerCopy(s2));

        // A new session, left open: the reads below see it as the one being recorded
        int s5 = store.StartSession(Ring, Car, "Practice", Gp, "F-Test", 1000f, Ams2, 22f, 31f, 0f, 1f);
        Dump(w, "s5", s5);
        for (int k = 0; k < 4; k++) store.SaveTelemetry(Frame(0, k));
        store.SaveLapTime(1, 29.75f, 9.75f, 10f, 10f, true);
        for (int corner = 1; corner <= 2; corner++) store.SaveCornerPass(Pass(s5, 1, corner));
        store.SaveCornerPass(Pass(s5, 2, 1));
    }

    public static void Reads(LocalTelemetryStore store, List<string> w)
    {
        Dump(w, "is_initialized", store.IsInitialized);
        Dump(w, "current_session_id", store.CurrentSessionId);
        Dump(w, "total_records", store.TotalRecords);
        Dump(w, "last_init_error", store.LastInitError);
        Dump(w, "database_path", Path.GetFileName(store.GetDatabasePath()));
        Dump(w, "database_size_positive", store.GetDatabaseSize() > 0);
        Call(w, "all_sessions", () => store.GetAllSessions());
        Call(w, "unsynced_sessions", () => store.GetUnsyncedSessions());
        Call(w, "partial_synced", () => store.GetPartialSyncedSessions());
        Call(w, "unsynced_session_count", () => store.GetUnsyncedSessionCount());
        Call(w, "unsynced_telemetry_count", () => store.GetUnsyncedTelemetryCount());
        Call(w, "unsynced_lap_time_count", () => store.GetUnsyncedLapTimeCount());
        Call(w, "sync_stats", () => store.GetSyncStats());
        Call(w, "all_server_session_ids", () => store.GetAllServerSessionIds());
        Call(w, "sessions_unsynced_laps", () => store.GetSessionsWithUnsyncedLapTimes());
        Call(w, "sessions_unsynced_passes", () => store.GetSessionsWithUnsyncedCornerPasses());
        Call(w, "unsynced_coach_settings", () => store.GetUnsyncedCoachSettings());
        Call(w, "unsynced_coach_settings_count", () => store.GetUnsyncedCoachSettingsCount());
        Call(w, "incomplete_downloads", () => store.GetIncompleteDownloadCount());
        Call(w, "ready_completions", () => store.GetReadyUploadCompletions());
        Call(w, "pending_batches", () => store.HasPendingTelemetryBatches());
        Call(w, "unsynced_drifts", () => store.GetUnsyncedDriftRuns());
        Call(w, "unsynced_wrecks", () => store.GetUnsyncedDestructionRuns());
        Call(w, "unsynced_stages", () => store.GetUnsyncedRallyStages());
        Call(w, "best_destruction", () => store.GetBestDestructionTotal("Arena", "BeamNG.drive"));
        Call(w, "best_destruction_none", () => store.GetBestDestructionTotal("Nowhere", "BeamNG.drive"));
        Call(w, "best_stage", () => store.GetBestRallyStage("DiRT Rally 2.0", "Forest"));
        Call(w, "best_stage_none", () => store.GetBestRallyStage("DiRT Rally 2.0", "Nowhere"));
        for (int id = 1; id <= 8; id++)
        {
            int session = id;
            Call(w, $"session[{id}].unsynced_telemetry", () => store.GetUnsyncedTelemetry(session, 2));
            Call(w, $"session[{id}].unsynced_laps", () => store.GetUnsyncedLapTimes(session));
            Call(w, $"session[{id}].unsynced_passes", () => store.GetUnsyncedCornerPasses(session, 2));
            Call(w, $"session[{id}].lap_times", () => store.GetLapTimesForSession(session));
            Call(w, $"session[{id}].server_id", () => store.GetServerSessionId(session));
            Call(w, $"session[{id}].pull_offset", () => store.GetPullOffset(session));
            Call(w, $"session[{id}].cloud_state", () => store.GetCloudDownloadState(session));
            Call(w, $"session[{id}].car", () => store.GetSessionCar(session));
            Call(w, $"session[{id}].track_info", () => store.GetSessionTrackInfo(session));
            Call(w, $"session[{id}].coach_samples", () =>
            {
                var samples = store.ReadCoachSamples(session);
                return (samples.Count, samples.Take(3).ToList(), samples.Skip(Math.Max(0, samples.Count - 2)).ToList());
            });
            Call(w, $"session[{id}].lap_positions", () =>
            {
                var points = store.GetLapPositionsLocal(session, 2);
                return (points.Count, points.Take(2).ToList());
            });
            Call(w, $"session[{id}].lap_positions_timed", () => store.GetLapPositionsLocal(session, 1, 30.5).Count);
        }
        foreach (int server in new[] { 9001, 9002, 9100, 9200, 1 })
        {
            Call(w, $"server[{server}].local", () => store.GetLocalSessionIdByServerId(server));
            Call(w, $"server[{server}].local_for_server", () => store.LocalSessionIdForServer(server));
            Call(w, $"server[{server}].lap_count", () => store.GetLapCountByServerId(server));
        }
        Call(w, "all_time_best", () => store.GetAllTimeBestLap(Ring, Car));
        Call(w, "all_time_best_none", () => store.GetAllTimeBestLap(Ring, "No Car"));
        Call(w, "pb_trace", () => store.GetPersonalBestTrace(Ams2, Ring, Car, 1000f));
        Call(w, "pb_trace_other_game", () => store.GetPersonalBestTrace("Assetto Corsa", Ring, "GT Test", 1010f));
        Call(w, "pb_trace_layout", () => store.GetPersonalBestTrace(Ams2, Ring, Gp, Car, 1000f));
        Call(w, "pb_trace_layout_blank", () => store.GetPersonalBestTrace(Ams2, Ring, "", Car, 1000f));
        Call(w, "pb_trace_layout_length", () => store.GetPersonalBestTrace(Ams2, Ring, Gp, Car, 1100f));
        Dump(w, "known_delta_circuit", new[]
        {
            LocalTelemetryStore.KnownDeltaCircuit(Ams2, Ring, Gp, Car, 1000f),
            LocalTelemetryStore.KnownDeltaCircuit(Ams2, Ring, " ", Car, 1000f),
            LocalTelemetryStore.KnownDeltaCircuit("Assetto Corsa", Ring, null, Car, 1000f),
            LocalTelemetryStore.KnownDeltaCircuit(null, Ring, Gp, Car, 1000f),
            LocalTelemetryStore.KnownDeltaCircuit("RR", Ring, "", Car, 1000f),
            LocalTelemetryStore.KnownDeltaCircuit(Ams2, Ring, Gp, Car, float.NaN),
        });
        Call(w, "track_layout", () => store.LoadTrackLayout(Ring, Gp));
        Call(w, "track_layout_none", () => store.LoadTrackLayout(Ring, "Other"));
        for (int corner = 1; corner <= 3; corner++)
        {
            int c = corner;
            Call(w, $"corner_passes[{corner}]", () => store.GetCornerPasses(c, 3));
        }
        Call(w, "corner_passes_session", () => store.GetCornerPassesForSession(Ring, 2));
        Call(w, "coach_setting", () => store.GetCoachSetting("coach_volume"));
        Call(w, "coach_setting_atomic", () => store.GetCoachSetting("jack_level"));
        Call(w, "coach_setting_experiment", () => store.GetCoachSetting("experiment_queue"));
        Call(w, "coach_setting_none", () => store.GetCoachSetting("no_such_setting"));
        Call(w, "translations_nl", () => store.GetTranslations("nl"));
        Call(w, "translations_none", () => store.GetTranslations("ko"));
        foreach (var lang in new[] { "nl", "de", "fr", "ko" }) Call(w, $"pack_version[{lang}]", () => store.GetLanguagePackVersion(lang));
        Call(w, "cached_packs", () => store.GetCachedLanguagePacks());
        Call(w, "custom_responses_nl", () => store.GetCustomResponses("nl"));
        Call(w, "custom_responses_en", () => store.GetCustomResponses("en"));
        Call(w, "distinct_tracks", () => store.GetDistinctTracks());
        Call(w, "cars_for_track", () => store.GetCarsForTrack(Ring));
        Call(w, "best_lap_track_car", () => store.GetBestLapForTrackCar(Ring, Car));
        Call(w, "best_lap_track_car_none", () => store.GetBestLapForTrackCar("Nowhere", Car));
        Call(w, "all_laps_for_track", () => store.GetAllLapsForTrack(Ring));
        Call(w, "all_laps_for_track_gp", () => store.GetAllLapsForTrack(Ring, Gp));
        Call(w, "screenshot_ids", () => store.GetScreenshotIds());
        Call(w, "coach_track_map", () => store.LoadCoachTrackMap(Ams2, Ring, Gp));
        Call(w, "coach_track_map_none", () => store.LoadCoachTrackMap(Ams2, Ring, "Other"));
        Call(w, "coach_track_map_same_length", () => store.LoadCoachTrackMapSameLength("Assetto Corsa", Ring, "", 1004f));
        Call(w, "coach_track_map_other_length", () => store.LoadCoachTrackMapSameLength("Assetto Corsa", Ring, "", 1500f));
        Call(w, "coach_history", () => store.GetCoachHistorySessions(Ams2, Ring, Gp, Car, 0, 5));
        Call(w, "coach_history_any_car", () => store.GetCoachHistorySessions(Ams2, Ring, Gp, null, 1, 5));
        Call(w, "coach_history_wet", () => store.GetCoachHistorySessions(Ams2, Ring, Gp, Car, 0, 5, true));
        Call(w, "coach_history_dry", () => store.GetCoachHistorySessions(Ams2, Ring, Gp, Car, 0, 5, false));
        Call(w, "focus_plan", () => store.GetCoachFocusPlan(Ams2, Ring, Gp, Car, 99));
        Call(w, "focus_plan_before", () => store.GetCoachFocusPlan(Ams2, Ring, Gp, Car, 1));
        Call(w, "focus_turn", () => store.GetCoachFocusTurn(Ams2, Ring, Gp, Car, 0));
        Call(w, "focus_turn_excluded", () => store.GetCoachFocusTurn(Ams2, Ring, Gp, Car, 1));
        Call(w, "practice_bests", () => store.GetRecentPracticeBests(Ams2, Ring, Gp, Car, 0, 5));
        Call(w, "practice_bests_dry", () => store.GetRecentPracticeBests(Ams2, Ring, Gp, Car, 3, 5, false));
        Call(w, "session_memories", () => store.GetSessionMemories(Ams2, Ring, Gp, 0, LocalTelemetryStore.MemorySessions));
        Call(w, "session_memories_before", () => store.GetSessionMemories(Ams2, Ring, Gp, 3, 1));
        Call(w, "other_game_memories", () => store.GetOtherGameMemories(Ams2, Ring, Gp, 1000f, 0, 4));
        Call(w, "other_game_memories_ac", () => store.GetOtherGameMemories("Assetto Corsa", Ring, "", 1010f, 0, 4));
        Call(w, "welcome", () => store.ReadWelcomeFacts("André"));
        Call(w, "driven_shape", () =>
        {
            var shape = store.LoadDrivenTrackShape(Ams2, Ring, Gp);
            return shape == null ? null : (object)(shape.TrackLength, shape.Points.Count, shape.Points.Take(2).ToList());
        });
        Call(w, "driven_shape_none", () => store.LoadDrivenTrackShape("Assetto Corsa", Ring, ""));
        Call(w, "carlo_history", () => store.LoadCarloHistory(Ams2, Ring, Car, 0));
        Call(w, "carlo_history_none", () => store.LoadCarloHistory(Ams2, Ring, "No Car", 0));
    }
}
