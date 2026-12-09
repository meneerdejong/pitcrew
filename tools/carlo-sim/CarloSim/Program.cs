// Speelt een opgenomen sessie uit de lokale database door Carlo (RaceEngineer).
// Laat zien wat hij zegt en wanneer: setupadvies in de box of twee ronden voor
// de tank leeg is, het brandstofplan, de stops, regen.
//
//   CarloSim <sessie-id> [--as practice|qualify|race] [--laps N | --minutes M]
//            [--fuel-mult X] [--tyre-mult X] [--no-refuel] [--stops N] [--tyre-change]
//            [--rain-at LAP] [--forecast-rain LAP] [--history L/lap] [--db pad] [--all] [--game-clock M]
//            [--clock-delay S]   the race clock starts S seconds after the car first moves
//            [--menu-before-start]   the samples before the start are menu samples (the driver is in the pit menu, not in the car)
//            [--then ID [--then-as race|practice]]   replay a second session in the same stream (a practice that turns into the race)
//            [--tools]   every lap, the AI coaches' fuel_plan tool on Carlo's live plan, checked against that plan
//            [--calm]    after each strategy call, the facts Carlo's AI line would get (Ai/CalmMoments), and whether the
//                        numbers of his call are in them (the AI can only explain the call from those)
//            [--summary pad]   Carlo's lines as data for tools/eval (the shape of the corner coach sim's summary)
//   CarloSim --plan-test      rekenvoorbeelden van de strategie, zonder sessie
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Setup;
using PitCrewSharp.Core.Strategy;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Ai;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

if (args.Length == 0)
{
    Console.WriteLine("gebruik: CarloSim <sessie-id> [--as practice|qualify|race] [--laps N | --minutes M] [--fuel-mult X] "
                      + "[--tyre-mult X] [--no-refuel] [--stops N] [--tyre-change] [--rain-at LAP] [--forecast-rain LAP] "
                      + "[--history L/lap] [--db pad] [--all]\n       CarloSim --plan-test");
    return 1;
}

// --lang nl|de|fr|es|it: the coach speaks that language (the built-in translations and the spoken pieces).
{
    var langIndex = Array.IndexOf(args, "--lang");
    if (langIndex >= 0 && langIndex + 1 < args.Length)
        PitCrewSharp.Services.Localization.LocalizationService.Instance.SetLanguage(args[langIndex + 1]);
}
var carloResponses = new ResponseManager();
carloResponses.SetLanguage(PitCrewSharp.Services.Localization.LocalizationService.Instance.CurrentLanguage);
var phrases = new CarloPhrases(carloResponses);
if (args[0] == "--plan-test") { PlanTests.Run(phrases); return 0; }
// --fuel-check: FuelModel on fixed laps; the same numbers as tools/carlo-sim/test_fuel_eval.py
if (args[0] == "--fuel-check") return FuelChecks.Run();
if (args[0] == "--setup-files")
{
    // Wat de setupbestanden van LMU en AC zeggen over de auto (argument: AC-automap).
    // Zonder de leeftijdscontrole van de app: het laatst geschreven bestand, hoe oud ook.
    var svm = PitCrewSharp.Core.Install.SteamLibrary.GameFolders(@"steamapps\common\Le Mans Ultimate")
        .Select(d => Path.Combine(d, "UserData", "player", "TempModFile.svm")).FirstOrDefault(File.Exists);
    if (svm == null) Console.WriteLine("LMU: geen TempModFile.svm");
    else
    {
        var lmu = SetupFileReader.ParseSvm(File.ReadAllLines(svm), "", "");
        Console.WriteLine($"LMU: {string.Join(", ", lmu.Adjustable.OrderBy(p => p))}");
        Console.WriteLine($"     standen: {string.Join("; ", lmu.Current.Select(kv => $"{kv.Key.Item1}/{kv.Key.Item2}={kv.Value}"))}");
        Console.WriteLine($"     banden: {string.Join(",", lmu.Compounds)}");
    }
    foreach (var model in args.Skip(1))
    {
        var ac = SetupFileReader.ReadAc(model);
        Console.WriteLine(ac == null ? $"AC {model}: geen setup" : $"AC {model}: {string.Join(", ", ac.Adjustable.OrderBy(p => p))}");
    }
    return 0;
}

int sessionId = int.Parse(args[0]);
string db = Arg("--db") ?? Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
    "PitCrew", "Users", "André de Jong", "Data", "telemetry.db");
using var conn = new SqliteConnection($"Data Source={db};Mode=ReadOnly");
conn.Open();

// ── De sessie ──
string game = "", track = "", car = "", carClass = "", type = "", compound = "";
float length = 0, capacity = 0, maxRpm = 0; int numGears = 0, tc = -1, abs = -1;
using (var cmd = conn.CreateCommand())
{
    cmd.CommandText = "select game_name, track, car, car_class, session_type, track_length, setup_fuel_capacity, "
                      + "setup_max_rpm, setup_num_gears, setup_tyre_compound_rl, setup_traction_control, setup_anti_lock "
                      + "from sessions where id = $id";
    cmd.Parameters.AddWithValue("$id", sessionId);
    using var r = cmd.ExecuteReader();
    if (!r.Read()) { Console.WriteLine($"sessie {sessionId} niet gevonden"); return 1; }
    game = Str(r, 0); track = Str(r, 1); car = Str(r, 2); carClass = Str(r, 3); type = Str(r, 4);
    length = Flt(r, 5); capacity = Flt(r, 6); maxRpm = Flt(r, 7); numGears = (int)Flt(r, 8);
    compound = Str(r, 9); tc = (int)Flt(r, 10, -1); abs = (int)Flt(r, 11, -1);
}

// The corner map the app saved for this track: Carlo names places the way Jack numbers the corners.
using (var cmd = conn.CreateCommand())
{
    cmd.CommandText = "SELECT m.map_json, m.game, m.track, m.variation FROM coach_track_maps m JOIN sessions s ON s.game_name = m.game "
                      + "AND s.track = m.track AND IFNULL(s.track_variation,'') = m.variation WHERE s.id = $id";
    cmd.Parameters.AddWithValue("$id", sessionId);
    using var mr = cmd.ExecuteReader();
    if (mr.Read() && PitCrewSharp.Core.Coaching.TrackCornerMap.FromJson(mr.GetString(0)) is { } cornerMap)
    {
        // The real corner names, as the app gives them to Jack's map.
        var (names, exact) = PitCrewSharp.Core.Coaching.CornerNameCatalog.For(mr.GetString(1), mr.GetString(2), mr.GetString(3));
        cornerMap.ApplyNames(names, exact);
        phrases.PlaceName = d =>
        {
            var turn = cornerMap.Turns
                .Select(t => (Turn: t, Gap: cornerMap.Forward(t.Start, d) <= cornerMap.Forward(t.Start, t.End) ? 0f
                    : Math.Min(cornerMap.Forward(t.End, d), cornerMap.Forward(d, t.Start))))
                .OrderBy(x => x.Gap).First();
            return turn.Gap <= 150f ? CornerCoachPhrases.ShortName(turn.Turn) : null;
        };
    }
}

var lapTimes = new Dictionary<int, float>();
using (var cmd = conn.CreateCommand())
{
    cmd.CommandText = "select lap_number, lap_time from lap_times where session_id = $id";
    cmd.Parameters.AddWithValue("$id", sessionId);
    using var r = cmd.ExecuteReader();
    while (r.Read()) lapTimes[r.GetInt32(0)] = (float)r.GetDouble(1);
}

var sessionAs = (Arg("--as") ?? type).ToLowerInvariant() switch
{
    "practice" or "test" => EngineerSession.Practice,
    "qualify" => EngineerSession.Qualify,
    "timeattack" => EngineerSession.TimeTrial,
    _ => EngineerSession.Race,
};

var plan = new RacePlan { Source = "sim" };
if (Arg("--laps") is { } laps) { plan.LengthKind = RaceLength.Laps; plan.Laps = int.Parse(laps); }
if (Arg("--minutes") is { } mins) { plan.LengthKind = RaceLength.Minutes; plan.Minutes = int.Parse(mins); }
// --game-clock M: the game reports M minutes on the race clock (time remaining) while the plan stays empty, as in
// a real AMS2 race where nobody filled in the plan. --minutes/--laps fill the plan instead.
var gameClockMinutes = Arg("--game-clock") is { } gc ? float.Parse(gc, CultureInfo.InvariantCulture) : 0f;
// --clock-delay S: the race clock starts S seconds after the car first moves (in the second real drive: 34 s).
var clockDelay = Arg("--clock-delay") is { } cd ? float.Parse(cd, CultureInfo.InvariantCulture) : 0f;
if (Arg("--fuel-mult") is { } fm) plan.FuelMultiplier = float.Parse(fm);
if (Arg("--tyre-mult") is { } tm) plan.TyreWearMultiplier = float.Parse(tm);
if (args.Contains("--no-refuel")) plan.RefuellingAllowed = false;
if (Arg("--stops") is { } st) plan.MandatoryStops = int.Parse(st);
if (args.Contains("--tyre-change")) plan.MandatoryTyreChange = true;
if (Arg("--forecast-rain") is { } fr) { plan.Weather = WeatherForecast.RainExpected; plan.WeatherChangeLap = int.Parse(fr); }
int rainAt = Arg("--rain-at") is { } ra ? int.Parse(ra) : 0;
bool all = args.Contains("--all");
bool menuBeforeStart = args.Contains("--menu-before-start");

Console.WriteLine($"Sessie {sessionId}: {game} / {track} / {car} ({carClass}) / {type} → als {sessionAs}, {length:F0} m, tank {capacity:F0} l");
Console.WriteLine($"Plan: {plan.Describe()}");

var output = new SimOutput(phrases);
var engineer = new RaceEngineer(output);
var profile = SetupCatalog.For(game, car, carClass, telemetryHasAbs: abs > 0, telemetryHasTc: tc > 0);
Console.WriteLine($"Setup: {profile.Source}: {string.Join(", ", profile.Adjustable.OrderBy(p => p))}");
engineer.SetPlan(plan);
if (Arg("--history") is { } h)
{
    // Zoals de app het eerder op deze baan gemeten zou hebben: verbruik van de
    // opdrachtregel, rondetijd uit de rondetijden van deze sessie.
    var times = lapTimes.Values.Where(t => t > 20).OrderBy(t => t).ToList();
    engineer.SetHistory(new EngineerHistory
    {
        LitresPerLap = float.Parse(h),
        AvgLapTime = times.Count > 0 ? times[times.Count / 2] : 0,
        Source = "sim-geschiedenis",
    });
}
engineer.StartSession(game, track, car, carClass, sessionAs);
engineer.SetCar(profile);

// ── Afspelen ──
const string ReplaySql = """
    select timestamp, lap, lap_distance, fuel_level, tyre_wear_fl, tyre_wear_fr, tyre_wear_rl, tyre_wear_rr,
           pit_mode, rain_density, speed, throttle, brake, steering, angular_vel_y, local_vel_x, local_vel_z,
           local_accel_x, tyre_rps_fl, tyre_rps_fr, tyre_rps_rl, tyre_rps_rr,
           tyre_temp_fl, tyre_temp_fr, tyre_temp_rl, tyre_temp_rr,
           tyre_temp_left_fl, tyre_temp_left_fr, tyre_temp_left_rl, tyre_temp_left_rr,
           tyre_temp_center_fl, tyre_temp_center_fr, tyre_temp_center_rl, tyre_temp_center_rr,
           tyre_temp_right_fl, tyre_temp_right_fr, tyre_temp_right_rl, tyre_temp_right_rr,
           brake_temp_fl, brake_temp_fr, brake_temp_rl, brake_temp_rr,
           ride_height_fl, ride_height_fr, ride_height_rl, ride_height_rr,
           water_temp, track_temp, rpm, gear, brake_bias, wing_front, wing_rear, position, local_accel_z, pit_schedule
    from telemetry where session_id = $id order by id
    """;

var s = new EngineerSample
{
    Session = sessionAs, TrackLength = length, FuelCapacity = capacity, MaxRpm = maxRpm,
    NumGears = numGears, Compound = compound, Tc = tc, Abs = abs,
};
DateTime? t0 = null;

// --tools: the AI coaches' tools with Carlo as the live session, as the app gives them (MainWindow.AiCoach)
var simLive = new SimLive(output);
var coachTools = args.Contains("--tools") ? new CoachTools(LocalTelemetryStore.OpenForReading(db), simLive) : null;
int toolChecks = 0, toolFails = 0;

// --calm: as the engine does it (CoachingEngine.CalmMoments, CalmStrategyCall): a stop, fuel or strategy call that isn't urgent,
// said on track, asks the AI why, with the numbers of Carlo's latest plan. The engine speaks his lines after the update that
// made them (FlushCarloQueue), when the plan of that update is published: so here too, after engineer.Update.
int calmCalls = 0, calmAsked = 0, calmCovered = 0;
var calmSaid = new List<(CoachMessage Message, string Text)>();
Action calmCheck = () => { };
if (args.Contains("--calm"))
{
    var calm = new CalmMoments((r, _) =>
    {
        calmAsked++;
        Console.WriteLine("      calm: asked " + r.Coach);
        return Task.FromResult<string?>(null);
    }, () => DateTime.MinValue.AddSeconds(output.Now?.Time ?? 0));
    calm.Log += m => { if (m.Contains("not asked")) Console.WriteLine("      calm: " + m); };
    output.Said = (message, text) => calmSaid.Add((message, text));
    calmCheck = () =>
    {
        foreach (var (message, text) in calmSaid) CalmCall(message, text);
        calmSaid.Clear();
    };
    void CalmCall(CoachMessage message, string text)
    {
        if (message.Priority >= 3 || message.Topic is not ("stop" or "fuel" or "strategy" or "raceplan")) return;
        if (output.Now is not { Pit: PitPhase.None, Speed: > 60f / 3.6f } now || engineer.LatestSnapshot is not { } snap) return;
        calmCalls++;
        var facts = CalmMoments.Facts(snap, now.LapsCompleted, text);
        var question = CalmMoments.CarloQuestion(facts);
        var numbers = question[question.IndexOf("YOUR NUMBERS:", StringComparison.Ordinal)..];
        var missing = new NumberGuard(new[] { numbers }).Unbacked(text);
        if (CalmMoments.Explains(facts)) calmCovered++;
        Console.WriteLine("      calm facts: " + numbers["YOUR NUMBERS:".Length..].Trim().ReplaceLineEndings(" | ")
            + (missing.Count > 0 ? "   NOT IN THE FACTS: " + string.Join(" ", missing) : ""));
        calm.OnStrategyCall(facts);
    }
}

void CheckTool(string name, bool ok, string detail)
{
    toolChecks++;
    if (ok) return;
    toolFails++;
    Console.WriteLine($"  TOOL FAIL {name}: {detail}");
}

void AskFuelTool(int id)
{
    if (coachTools == null || engineer.LatestSnapshot is not { } snap) return;
    simLive.SessionId = id;
    simLive.Strategy = snap;
    var json = coachTools.Run("fuel_plan");
    using var doc = JsonDocument.Parse(json);
    var root = doc.RootElement;
    double? Num(string field) => root.TryGetProperty(field, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
    var stops = root.TryGetProperty("stops", out var st) && st.ValueKind == JsonValueKind.Array
        ? string.Join(" ", st.EnumerateArray().Select(x => $"L{x.GetProperty("lap").GetInt32()}+{x.GetProperty("fuel_to_add_l").GetDouble():0.#}l"))
        : "";
    Console.WriteLine($"  tool fuel_plan, {(root.TryGetProperty("race_not_started", out _) ? "before the race" : $"lap {Num("lap")}")}: {Num("fuel_now_l")} l, {Num("litres_per_lap")} l/lap, {Num("laps_of_fuel")} laps of fuel, "
                      + $"to go {Num("laps_to_go")}, margin {Num("margin_at_flag_l")} l{(stops.Length > 0 ? ", stops " + stops : "")}");
    CheckTool("live", root.TryGetProperty("live", out var live) && live.GetBoolean(), json);
    CheckTool("fuel now = Carlo's (left out while not read)", snap.FuelNow > 0
        ? Num("fuel_now_l") is double f && Math.Abs(f - snap.FuelNow) <= 0.051
        : Num("fuel_now_l") == null, $"{Num("fuel_now_l")} vs {snap.FuelNow:0.00}");
    bool beforeRace = snap.Result?.PreRace == true;
    CheckTool("lap = Carlo's; before the race no lap but race_not_started", beforeRace
        ? Num("lap") == null && root.TryGetProperty("race_not_started", out _)
        : (snap.NowLap <= 0 ? Num("lap") == null : Num("lap") is double lap && (int)lap == snap.NowLap)
          && !root.TryGetProperty("race_not_started", out _), $"{Num("lap")} vs {snap.NowLap}, pre-race {beforeRace}");
    if (Num("litres_per_lap") is double lpl && Num("laps_of_fuel") is double lof)
        CheckTool("laps of fuel = fuel / litres per lap", Math.Abs(lof - snap.FuelNow / snap.LitresPerLap) <= 0.051, $"{lof} vs {snap.FuelNow / snap.LitresPerLap:0.00}");
    if (snap.Result is { } plan)
        CheckTool("every planned stop is in the answer", (st.ValueKind == JsonValueKind.Array ? st.GetArrayLength() : 0) == plan.Stops.Count,
            $"{stops} vs {plan.Stops.Count} stops");
}

void Replay(int id, EngineerSession kind, Dictionary<int, float> laps)
{
    using var cmd = conn.CreateCommand();
    // The grip columns per wheel (26 October 2026) only in a database the app has opened since
    cmd.CommandText = HasColumn("telemetry", "tyre_load_fl")
        ? ReplaySql.Replace("position, local_accel_z", "position, local_accel_z, " + string.Join(", ",
            new[] { "tyre_slip_angle", "tyre_load", "tyre_camber" }.SelectMany(c => new[] { "fl", "fr", "rl", "rr" }.Select(w => $"{c}_{w}"))))
        : ReplaySql;
    cmd.Parameters.AddWithValue("$id", id);
    using var r = cmd.ExecuteReader();

    s.Session = kind;
    s.LapsInEvent = kind == EngineerSession.Race && plan.LengthKind == RaceLength.Laps ? plan.Laps : 0;
    DateTime? raceStart = null;
    bool started = false;
    int lastLap = -1, toolLap = -1;
    while (r.Read())
    {
        var ts = DateTime.Parse(r.GetString(0), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        t0 ??= ts;
        output.Clock = ts;
        s.Time = (float)(ts - t0.Value).TotalSeconds;
        s.LapsCompleted = r.GetInt32(1);
        s.LapDistance = (float)r.GetDouble(2);
        s.FuelLitres = (float)r.GetDouble(3) * capacity;
        for (int w = 0; w < 4; w++) s.TyreWear[w] = F(r, 4 + w);
        s.Pit = (int)F(r, 8) switch { 1 => PitPhase.Entering, 2 => PitPhase.InBox, 3 => PitPhase.Exiting, 4 => PitPhase.Garage, 5 => PitPhase.Exiting, _ => PitPhase.None };
        s.PenaltyPending = (int)F(r, r.GetOrdinal("pit_schedule")) is 5 or 6;   // PitSchedule.DriveThrough, StopGo
        s.Rain = F(r, 9);
        s.Speed = F(r, 10); s.Throttle = F(r, 11); s.Brake = F(r, 12); s.Steering = F(r, 13);
        s.YawRate = F(r, 14); s.LateralVelocity = F(r, 15); s.LongitudinalVelocity = F(r, 16); s.LateralAccel = F(r, 17);
        for (int w = 0; w < 4; w++)
        {
            s.TyreRps[w] = F(r, 18 + w);
            s.TyreTemp[w] = F(r, 22 + w);
            s.TyreTempLeft[w] = F(r, 26 + w);
            s.TyreTempCentre[w] = F(r, 30 + w);
            s.TyreTempRight[w] = F(r, 34 + w);
            s.BrakeTemp[w] = F(r, 38 + w);
            s.RideHeight[w] = F(r, 42 + w);
        }
        s.WaterTemp = F(r, 46); s.TrackTemp = F(r, 47); s.Rpm = F(r, 48); s.Gear = (int)F(r, 49);
        s.BrakeBias = F(r, 50); s.WingFront = F(r, 51); s.WingRear = F(r, 52); s.Position = (int)F(r, 53);
        s.LongitudinalAccel = Flt(r, 54, float.NaN);
        if (r.FieldCount >= 67)
        {
            float[]? Wheels(int at) => r.IsDBNull(at) ? null : Enumerable.Range(0, 4).Select(w => Flt(r, at + w)).ToArray();
            s.TyreSlipAngle = Wheels(55);
            s.TyreLoad = Wheels(59);
            s.TyreCamber = Wheels(63);
        }
        s.InCar = true;

        if (s.LapsCompleted != lastLap)
        {
            s.LastLapTime = laps.TryGetValue(s.LapsCompleted, out var lt) ? lt : 0f;
            lastLap = s.LapsCompleted;
        }
        if (!started && s.Speed > 2f) { started = true; raceStart = ts; }
        s.RaceStarted = kind == EngineerSession.Race && started;
        if (menuBeforeStart && kind == EngineerSession.Race && !started) s.InCar = false;

        // The clock of the game starts with the race, not with the menu before it.
        if (gameClockMinutes > 0)
            s.SessionTimeRemaining = kind == EngineerSession.Race && started
                ? MathF.Max(0f, gameClockMinutes * 60f - MathF.Max(0f, (float)(ts - raceStart!.Value).TotalSeconds - clockDelay))
                : gameClockMinutes * 60f;

        // Kunstmatige regen: vanaf ronde N loopt hij in anderhalve ronde op.
        if (rainAt > 0 && s.LapInProgress >= rainAt)
            s.Rain = MathF.Min(0.45f, 0.04f + 0.3f * ((s.LapInProgress - rainAt) + s.LapFraction));

        output.Now = s;
        engineer.Update(s);
        calmCheck();

        if (coachTools != null && s.LapsCompleted != toolLap && s.LapFraction > 0.05f)
        {
            toolLap = s.LapsCompleted;
            AskFuelTool(id);
        }
    }
}

Replay(sessionId, sessionAs, lapTimes);
if (Arg("--then") is { } thenId)
{
    var thenKind = (Arg("--then-as") ?? "race").ToLowerInvariant() switch
    {
        "practice" => EngineerSession.Practice,
        "qualify" => EngineerSession.Qualify,
        _ => EngineerSession.Race,
    };
    var thenLaps = new Dictionary<int, float>();
    using (var cmd = conn.CreateCommand())
    {
        cmd.CommandText = "select lap_number, lap_time from lap_times where session_id = $id";
        cmd.Parameters.AddWithValue("$id", int.Parse(thenId));
        using var r = cmd.ExecuteReader();
        while (r.Read()) thenLaps[r.GetInt32(0)] = (float)r.GetDouble(1);
    }
    Console.WriteLine($"── dan sessie {thenId} als {thenKind}, in dezelfde stroom ──");
    Replay(int.Parse(thenId), thenKind, thenLaps);
}

Console.WriteLine();
if (engineer.LatestAdvice is { } advice)
{
    Console.WriteLine($"── Laatste setupadvies ({advice.Laps} ronden, genoeg data: {advice.Enough}) ──");
    foreach (var c in advice.Changes)
        Console.WriteLine($"  [{c.Severity}] {phrases.Reason(c)} → {phrases.Describe(c)}  ({c.Why} {c.Evidence:F1})");
    foreach (var c in advice.Checks) Console.WriteLine($"  OK {phrases.CheckText(c)}");
    if (advice.NotAdjustable.Count > 0) Console.WriteLine($"  niet verstelbaar: {string.Join(", ", advice.NotAdjustable)}");
}
if (engineer.LatestSnapshot is { } snap)
{
    Console.WriteLine("── Strategie (scherm) ──");
    Console.WriteLine("  " + snap.Summary.Replace("\n", "\n  "));
}
if (all) output.PrintLog();
if (args.Contains("--calm"))
    Console.WriteLine($"── Calm moments: {calmCalls} calls on track, {calmCovered} his plan explains, {calmAsked} asked (limits) ──");
if (Arg("--summary") is { } summaryPath)
{
    // Carlo's lines as data for tools/eval, in the shape of the corner coach sim's summary: the eval merges him into the
    // session's lines (the archive's night on Station scores all coaches over last week's sessions).
    var spoken = output.Spoken;
    int repeats = spoken.Select((x, i) => spoken.Take(i).Any(y => y.Text == x.Text && (x.At - y.At).TotalMinutes < 5)).Count(r => r);
    double longestGap = spoken.Count > 1 ? spoken.Zip(spoken.Skip(1)).Max(p => (p.Second.At - p.First.At).TotalSeconds) : 0;
    var summary = new
    {
        session = sessionId, track, car, type, laps = lapTimes.Count, lines = spoken.Count,
        per_persona = new Dictionary<string, int> { ["Carlo"] = spoken.Count }, repeats_5min = repeats,
        longest_silence_s = Math.Round(longestGap), start = (t0 ?? DateTime.MinValue).ToString("HH:mm:ss"),
        lines_said = spoken.Select(x => new { t = x.At.ToString("HH:mm:ss"), who = "Carlo", text = x.Text }),
    };
    File.WriteAllText(summaryPath, JsonSerializer.Serialize(summary,
        new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
}
if (coachTools != null)
{
    using var log = JsonDocument.Parse(coachTools.Run("coach_log", "{\"count\":40}"));
    int lines = log.RootElement.GetProperty("lines").GetArrayLength();
    CheckTool("coach_log has Carlo's lines", lines == Math.Min(40, output.Lines.Count), $"{lines} vs {output.Lines.Count}");
    Console.WriteLine($"── AI coach tools: {toolChecks - toolFails}/{toolChecks} checks passed, coach_log {lines} lines ──");
    return toolFails == 0 ? 0 : 1;
}
return 0;

string? Arg(string name)
{
    int i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}

bool HasColumn(string table, string column)
{
    using var c = conn.CreateCommand();
    c.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = $n";
    c.Parameters.AddWithValue("$n", column);
    return Convert.ToInt32(c.ExecuteScalar()) > 0;
}

static float F(SqliteDataReader r, int i) => r.IsDBNull(i) ? 0f : (float)r.GetDouble(i);
static float Flt(SqliteDataReader r, int i, float fallback = 0) => r.IsDBNull(i) ? fallback : (float)r.GetDouble(i);
static string Str(SqliteDataReader r, int i) => r.IsDBNull(i) ? "" : r.GetString(i);

/// <summary>Carlo's uitvoer in de simulatie: wat hij zegt, met de plek en de tank erbij.</summary>
sealed class SimOutput : IEngineerOutput
{
    private readonly CarloPhrases _phrases;
    private readonly List<string> _log = new();
    public EngineerSample? Now { get; set; }
    /// <summary>The telemetry clock of the sample being replayed (--summary puts his lines on it).</summary>
    public DateTime Clock { get; set; }
    /// <summary>What Carlo said, for the coach_log tool (--tools).</summary>
    public List<CoachLine> Lines { get; } = new();
    /// <summary>What Carlo said, on the telemetry clock (--summary).</summary>
    public List<(DateTime At, string Text)> Spoken { get; } = new();
    /// <summary>Each line as it's said, with its message (--calm).</summary>
    public Action<CoachMessage, string>? Said { get; set; }

    public SimOutput(CarloPhrases phrases) => _phrases = phrases;

    public void Say(CoachMessage message)
    {
        var s = Now;
        var where = s == null ? "" : $"ronde {s.LapInProgress,2} {s.LapFraction * 100,3:F0}%  {s.Time,6:F0}s  {s.Pit,-8} {s.FuelLitres,5:F1} l";
        Console.WriteLine($"{where}  P{message.Priority} CARLO: {_phrases.Text(message)}");
        Lines.Add(new CoachLine(DateTime.Now, "Carlo", _phrases.Text(message)));
        Spoken.Add((Clock, _phrases.Text(message)));
        Said?.Invoke(message, _phrases.Text(message));
    }

    public void AdviceReady(SetupAdvice advice) =>
        _log.Add($"advies: {advice.Changes.Count} wijzigingen ({advice.CarDescription})");

    public void StrategyReady(StrategySnapshot snapshot) => _log.Add("strategie: " + snapshot.Summary.Replace("\n", " | "));
    public void Log(string text) => _log.Add(text);
    public void PrintLog() { Console.WriteLine("── Log ──"); foreach (var l in _log) Console.WriteLine("  " + l); }
}

/// <summary>The live session for the AI coaches' tools (--tools): Carlo's plan and his lines, no race field in a recording.</summary>
sealed class SimLive : ICoachLive
{
    private readonly SimOutput _output;
    public SimLive(SimOutput output) => _output = output;
    public int SessionId { get; set; }
    public StrategySnapshot? Strategy { get; set; }
    public IReadOnlyList<ParticipantTracker.Driver> Field => Array.Empty<ParticipantTracker.Driver>();
    public float? GapBetween(string ahead, string behind) => null;
    public IReadOnlyList<CoachLine> RecentLines => _output.Lines;
}

/// <summary>FuelModel on laps with a known answer.</summary>
static class FuelChecks
{
    public static int Run()
    {
        int failed = 0;
        void Check(string name, float[] laps, float expected)
        {
            var model = new PitCrewSharp.Core.FuelModel();
            float tank = 90f;
            model.Update(tank, 0, 0f);
            model.Update(tank, 1, 0f);                      // the first lap is never whole
            for (int i = 0; i < laps.Length; i++)
            {
                tank -= laps[i];
                model.Update(tank, i + 2, 90f);
            }
            bool ok = Math.Abs(model.LitresPerLap - expected) < 0.01f;
            Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {name}: {model.LitresPerLap:F3} (expected {expected:F3})");
            if (!ok) failed++;
        }
        Check("one lap far too high first", new[] { 17.72f, 2.12f, 1.84f }, 1.98f);
        Check("one lap far too high last", new[] { 2.05f, 2.05f, 2.02f, 2.07f, 18.35f }, 2.0475f);
        Check("two laps like it are a real change", new[] { 2f, 2f, 2f, 4f, 4f }, 2.8f);
        Check("two laps say nothing about a spike", new[] { 17.72f, 2.12f }, 9.92f);
        Check("an ordinary window is its mean", new[] { 2f, 2.2f, 2.1f, 1.9f, 2.3f }, 2.1f);
        return failed == 0 ? 0 : 1;
    }
}

/// <summary>Rekenvoorbeelden van de strategie, met de zinnen die Carlo erbij zegt.</summary>
static class PlanTests
{
    public static void Run(CarloPhrases phrases)
    {
        Show("25 ronden, 2,4 l/ronde, tank 100 l (voor de start)", new StrategyInput
            { TotalLaps = 25, LitresPerLap = 2.4f, TankCapacity = 100 }, phrases);
        Show("60 ronden, 3,0 l/ronde, tank 100 l (voor de start)", new StrategyInput
            { TotalLaps = 60, LitresPerLap = 3.0f, TankCapacity = 100 }, phrases);
        Show("100 ronden, 3,0 l/ronde, tank 100 l, banden 1%/ronde (voor de start)", new StrategyInput
            { TotalLaps = 100, LitresPerLap = 3.0f, TankCapacity = 100, TyreWearPerLap = 0.01f, Compound = CompoundKind.Medium,
              DryCompounds = new[] { CompoundKind.Soft, CompoundKind.Medium, CompoundKind.Hard } }, phrases);
        Show("40 ronden, 2,6 l/ronde, tank 100 l, niet bijtanken", new StrategyInput
            { TotalLaps = 40, LitresPerLap = 2.6f, TankCapacity = 100, RefuellingAllowed = false }, phrases);
        Show("20 ronden, 2 l/ronde, 1 verplichte stop met banden", new StrategyInput
            { TotalLaps = 20, LitresPerLap = 2f, TankCapacity = 100, MandatoryStopsLeft = 1, MandatoryTyreChange = true,
              Compound = CompoundKind.Medium, DryCompounds = new[] { CompoundKind.Soft, CompoundKind.Medium } }, phrases);
        Show("25 ronden, regen voorspeld rond ronde 12", new StrategyInput
            { TotalLaps = 25, LitresPerLap = 2.4f, TankCapacity = 100, WeatherChangeLap = 12, TurnsWet = true }, phrases);
        Show("Live: ronde 10 van 25 (9,4 gedaan), 34 l in de tank, 2,4 l/ronde", new StrategyInput
            { TotalLaps = 25, Progress = 9.4f, FuelNow = 34, LitresPerLap = 2.4f, TankCapacity = 100 }, phrases);
        Show("Live: ronde 8, 60 l, 4 l/ronde, 25 ronden, regen nu → vaste stop ronde 9 voor wets", new StrategyInput
            { TotalLaps = 25, Progress = 7.3f, FuelNow = 60, LitresPerLap = 4f, TankCapacity = 100,
              ForcedStopLap = 9, ForcedStopReason = StopReason.Weather, ForcedCompound = CompoundKind.Wet }, phrases);
    }

    private static void Show(string title, StrategyInput input, CarloPhrases phrases)
    {
        var r = StrategyCalculator.Plan(input);
        Console.WriteLine($"── {title}");
        Console.WriteLine($"   nodig {r.LitresToFinish:F1} l, start {r.StartFuel:F0} l, marge {r.MarginAtFlag:F1} l, " +
                          $"tekort zonder stop {r.LitresShortWithoutStop:F1} l, besparen {r.FuelSavePerLap:F2} l/ronde");
        foreach (var s in r.Stops)
        {
            var work = CarloPhrases.WorkText(new StopWork(s.FuelToAdd, s.ChangeTyres, s.Compound, input.LitresPerLap));
            Console.WriteLine($"   stop ronde {s.Lap} ({s.Reason}): aankomst {s.FuelOnArrival:F1} l → \"Box in lap {s.Lap}. We will be needing {work}.\"");
        }
    }
}
