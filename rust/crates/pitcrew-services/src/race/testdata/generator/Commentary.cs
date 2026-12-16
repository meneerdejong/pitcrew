// Makes the golden files of the Rust port of Fred (rust/crates/pitcrew-services/src/commentary/testdata).
//
// It runs the real RaceCommentary and ParticipantTracker over simulated races (the field simulation of
// tools/commentary-sim, with fixed seeds) and writes per scenario:
//   <name>.tape    everything that went into the commentary: the telemetry it was shown, what the tracker knew at
//                  every moment the commentary could ask (after each update and at each event), the tracker's events,
//                  and the calls the simulation made
//   <name>.golden  everything that came out: each line said (time, voice, trigger, text), the queue of moments
//                  whenever it changed (key, priority, routine, times, topic), the facts handed to the AI, the AI log,
//                  return values, the player's result
// and once: fred_lines.txt (Fred's English lines), strings.txt (the English "speech." strings), values.txt (how .NET
// words and writes a sample of numbers and times). The Rust test (commentary/tests.rs) replays each tape through the
// port and compares with the golden file line for line.
//
// Build and run outside the repository (see README.md here):
//   dotnet run --project <copy>\GoldenGen.csproj -p:PitCrewRepo=<App> -- <testdata folder>
using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Text;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Ai;
using PitCrewSharp.Services.Localization;

// THIS COPY (rust/crates/pitcrew-services/src/race/testdata/generator): the same simulations, and next to each tape the
// raw frames the tracker was given (<name>.frames, see Frames.cs), so the Rust ParticipantTracker can be driven by the
// frames instead of by the tape. The tapes and golden files it writes go to a folder outside the repository and must
// be byte for byte those of commentary/testdata. Changes against the original are marked "race:".
static class CommentaryGen
{
    /// <summary>race: the frames to <paramref name="outDir"/>, the tapes and golden files to <paramref name="checkDir"/>.</summary>
    public static void Run(string outDir, string checkDir)
    {
Rec.CheckDir = checkDir;
Directory.CreateDirectory(checkDir);
LocalizationService.Instance.SetLanguage("en");

var scenarios = new[]
{
    new Options("dry") { Laps = 12, Cars = 16, Grid = 12, Seed = 1, Records = "plain", LastRace = "4" },
    new Options("multiclass") { Laps = 6, Cars = 18, Grid = 5, Seed = 2, Multiclass = true, PlayerPit = 3, LastRace = "2/LMDh_Hypercar", TakeTopics = true },
    new Options("flags") { Laps = 7, Cars = 14, Grid = 6, Seed = 3, Crashes = true, ServerFeed = true, PlayerSpin = 3, RainAt = 4, RainStopAt = 5, FlagScript = true, WallLap = 6 },
    new Options("continuous") { Laps = 6, Cars = 12, Grid = 3, Seed = 4, Continuous = true, Busy = 40, SpinAhead = true, LatePitFlag = true, SuspendAt = 300, SpokenName = "Dre", Records = "own" },
    new Options("join") { Laps = 6, Cars = 12, Grid = 8, Seed = 5, JoinLap = 2 },
    new Options("ai") { Laps = 14, Cars = 8, Grid = 2, Seed = 6, Ai = true, LastRace = "1" },
    new Options("timed") { Laps = 999, Cars = 8, Grid = 4, Seed = 7, TimedMinutes = 12, PlayerPit = 2, SpinLap = 2 },
    new Options("qualify") { Session = "qualify", Minutes = 6, Cars = 10, Grid = 5, Seed = 8, PlayerSpin = 3 },
    new Options("practice") { Session = "practice", Minutes = 5, Cars = 6, Grid = 3, Seed = 9, PlayerSpin = 2, Busy = 50 },
    new Options("nofield") { Laps = 5, Cars = 8, Grid = 4, Seed = 10, NoField = true, Records = "plain", RainAt = 2 },
    new Options("pole") { Laps = 4, Cars = 6, Grid = 1, Seed = 11, SpinLap = 1, PlayerPit = 2 },
};
foreach (var o in scenarios) new Sim(o).Run(outDir);
Endurance.Run(outDir);
    }
}

// ═══════════════════════════════════════════════════════════════
// What a scenario is
// ═══════════════════════════════════════════════════════════════

sealed class Options(string name)
{
    public string Name = name;
    public string Session = "race";
    public int Laps = 10, Minutes = 12, Cars = 16, Grid = 12, Seed = 1, RainAt, RainStopAt, PlayerPit, Busy, SpinLap = -1, PlayerSpin, JoinLap;
    public int TimedMinutes, WallLap;
    public double SuspendAt;
    public bool Continuous, NoField, LatePitFlag, Multiclass, SpinAhead, ServerFeed, Crashes, Ai, FlagScript, TakeTopics;
    public string? Records, LastRace;
    public string Player = "André de Jong";
    public string SpokenName = "";
}

// ═══════════════════════════════════════════════════════════════
// The lines, the strings and a sample of .NET's number formats
// ═══════════════════════════════════════════════════════════════

static class Reference
{
    public static void Write(string outDir)
    {
        var manager = new ResponseManager();
        var lines = new StringBuilder();
        foreach (var (trigger, variants) in manager.GetTranslatedResponsesForCoach("Fred", "en").OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (variants.Any(v => v.Contains('\t') || v.Contains('\n'))) throw new InvalidOperationException("a line with a tab: " + trigger);
            lines.Append(trigger).Append('\t').Append(string.Join('\t', variants)).Append('\n');
        }
        File.WriteAllText(Path.Combine(outDir, "fred_lines.txt"), lines.ToString());

        var current = (Dictionary<string, string>)typeof(LocalizationService)
            .GetField("_currentStrings", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(LocalizationService.Instance)!;
        var strings = new StringBuilder();
        foreach (var (key, value) in current.Where(p => p.Key.StartsWith("speech.", StringComparison.Ordinal)).OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (value.Contains('\t') || value.Contains('\n')) continue;
            strings.Append(key).Append('\t').Append(value).Append('\n');
        }
        File.WriteAllText(Path.Combine(outDir, "strings.txt"), strings.ToString());

        var values = new StringBuilder();
        var rng = new Random(12345);
        var seconds = new List<float> { 0f, 0.05f, 0.074f, 0.075f, 0.1f, 0.15f, 0.25f, 0.35f, 0.45f, 0.949f, 0.95f, 1f, 1.05f, 1.55f, 2.45f, 9.95f, 9.96f, -0.3f, -2.25f };
        for (int i = 0; i < 400; i++) seconds.Add((float)(rng.NextDouble() * 3));
        for (int i = 0; i < 200; i++) seconds.Add((float)(rng.NextDouble() * 130));
        for (int i = 0; i < 240; i++) seconds.Add(i * 0.05f);
        foreach (float s in seconds) values.Append($"sec\t{Rec.H(s)}\t{CornerCoachPhrases.SecondsText(s)}\n");
        var laps = new List<float> { 0f, -1f, 59.95f, 59.96f, 60f, 60.04f, 69.95f, 119.96f, 88.412f, 95.13f };
        for (int i = 0; i < 300; i++) laps.Add((float)(rng.NextDouble() * 240));
        foreach (float s in laps) values.Append($"lap\t{Rec.H(s)}\t{CornerCoachPhrases.LapTimeText(s)}\n");
        var whole = new List<float> { 0f, 0.5f, 1.5f, 2.5f, 27.5f, 28f, 31.49f, 99.5f };
        for (int i = 0; i < 200; i++) whole.Add((float)(rng.NextDouble() * 100 - 5));
        foreach (float v in whole) values.Append($"f0\t{Rec.H(v)}\t{v.ToString("0", CultureInfo.InvariantCulture)}\n");
        var tenths = new List<double> { 0, 0.04, 0.05, 0.25, 0.35, 11.95, 11.96 };
        for (int i = 0; i < 240; i++) tenths.Add(i * 0.05);
        for (int i = 0; i < 200; i++) tenths.Add(rng.NextDouble() * 15);
        double step = 0;
        for (int i = 0; i < 150; i++) { step += 0.1; tenths.Add(step); }
        foreach (double v in tenths) values.Append($"d1\t{Rec.HD(v)}\t{v.ToString("0.0", CultureInfo.InvariantCulture)}\n");
        // DateTime.AddSeconds: the ticks of a clock that steps a tenth, and of any number of seconds
        var epoch = new DateTime(2026, 9, 24, 20, 0, 0);
        double t = 0;
        for (int i = 0; i < 3000; i++)
        {
            values.Append($"add\t{Rec.HD(t)}\t{(epoch.AddSeconds(t) - epoch).Ticks}\n");
            t += 0.1;
        }
        for (int i = 0; i < 300; i++)
        {
            double v = rng.NextDouble() * 5000;
            values.Append($"add\t{Rec.HD(v)}\t{(epoch.AddSeconds(v) - epoch).Ticks}\n");
        }
        foreach (float v in new[] { 0.5f, 1.5f, 2.5f, 12.25f, 12.35f, 0.125f })
            values.Append($"round\t{Rec.H(v)}\t{Rec.H(MathF.Round(v))}\t{Rec.H(MathF.Round(v, 1))}\t{Rec.H(MathF.Round(v, 2))}\n");
        for (int i = 0; i < 200; i++)
        {
            float v = (float)(rng.NextDouble() * 60);
            values.Append($"round\t{Rec.H(v)}\t{Rec.H(MathF.Round(v))}\t{Rec.H(MathF.Round(v, 1))}\t{Rec.H(MathF.Round(v, 2))}\n");
        }
        File.WriteAllText(Path.Combine(outDir, "values.txt"), values.ToString());
    }
}

// ═══════════════════════════════════════════════════════════════
// The recorder: what goes in (the tape) and what comes out (the golden file)
// ═══════════════════════════════════════════════════════════════

sealed class Rec
{
    public readonly StringBuilder Tape = new(), Gold = new();
    public ParticipantTracker Tracker = null!;
    public RaceCommentary Commentary = null!;
    private readonly DateTime _epoch;
    private readonly Func<double> _time;
    private int _idle;

    public Rec(DateTime epoch, Func<double> time)
    {
        _epoch = epoch;
        _time = time;
    }

    public static string H(float f) => BitConverter.SingleToInt32Bits(f).ToString("x8");
    public static string H(float? f) => f is float v ? H(v) : "-";
    public static string HD(double d) => BitConverter.DoubleToInt64Bits(d).ToString("x16");
    public static string HD(double? d) => d is double v ? HD(v) : "-";
    private static string B(bool b) => b ? "1" : "0";
    public long Ticks => (_epoch.AddSeconds(_time()) - _epoch).Ticks;

    // race: the frames, and where in the tape a call of the tracker falls (the number of tape lines before it)
    public static string CheckDir = ".";
    public FrameWriter Frames = new(0.1, 0, 0);
    private int _lines;
    private int Position => _lines + (_idle > 0 ? 1 : 0);

    public void Op(string line)
    {
        if (_idle > 0) { Tape.Append("+\t").Append(_idle).Append('\n'); _lines++; }
        _idle = 0;
        Tape.Append(line).Append('\n');
        _lines++;
    }

    public void Out(string kind, string rest) => Gold.Append(kind).Append('\t').Append(Ticks).Append('\t').Append(rest).Append('\n');

    /// <summary>The clock went a step on.</summary>
    public void Advance() => _idle++;

    public void Config(Options o, double dt, int air, bool replay, bool corners) =>
        Op($"CFG\tseed={o.Seed}\tdt={HD(dt)}\tair={air}\tcontinuous={B(o.Continuous)}\treplay={B(replay)}\tspoken={o.SpokenName}\tai={B(o.Ai)}\tcorners={B(corners)}\ttake={B(o.TakeTopics)}");

    // ── The tracker ──

    private static readonly BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
    private static readonly Type TrackerType = typeof(ParticipantTracker);
    private static readonly Type DriverType = TrackerType.GetNestedType("TrackedDriver", BindingFlags.NonPublic)!;
    private static readonly FieldInfo DriversField = TrackerType.GetField("_drivers", Private)!;
    private static readonly FieldInfo FieldCache = TrackerType.GetField("_field", Private)!;
    private static readonly FieldInfo PlayerNameField = TrackerType.GetField("_playerName", Private)!;
    private static readonly FieldInfo PointsField = TrackerType.GetField("_points", Private)!;
    private static readonly FieldInfo SpacingField = TrackerType.GetField("_spacing", Private)!;
    private static readonly MethodInfo PaceMethod = TrackerType.GetMethod("Pace", BindingFlags.NonPublic | BindingFlags.Static)!;
    private static FieldInfo D(string name) => DriverType.GetField(name, BindingFlags.Public | BindingFlags.Instance)!;
    private static readonly FieldInfo DName = D("Name"), DVehicle = D("VehicleId"), DPosition = D("Position"), DClass = D("Class"),
        DRank = D("Rank"), DGrid = D("Grid"), DLaps = D("LapsCompleted"), DBest = D("BestLap"), DInPit = D("InPit"),
        DStops = D("PitStops"), DActive = D("Active"), DRetired = D("Retired"), DFinished = D("Finished"), DLed = D("LapsLed"),
        DCross = D("Cross"), DPrev = D("PrevCross"), DLastDist = D("LastDist");

    private sealed class Shadow
    {
        public string Name = "";
        public readonly Dictionary<string, string> Values = new();
        public string Why = "";
        public float[] Cross = Array.Empty<float>(), Prev = Array.Empty<float>();
        public int Segment = -1;
    }

    private readonly List<Shadow> _shadows = new();
    private string _flags = "", _classes = "", _playerName = "";
    private int _points;

    public void StartTracker(float trackLength, bool isRace)
    {
        Frames.Start(Position, trackLength, isRace);   // race:
        Tracker.StartSession(trackLength, isRace);
        _points = (int)PointsField.GetValue(Tracker)!;
        _shadows.Clear();
        _flags = _classes = _playerName = "";
        Op($"TS\t{_points}");
    }

    /// <summary>race: <paramref name="distances"/> is how far each car has driven as the simulation keeps it (a double),
    /// when it has that: the frames then hold the speed only and the place follows from it.</summary>
    public void TrackerUpdate(TelemetryData t, double[]? distances = null)
    {
        Frames.Update(Position, t, distances);   // race:
        Tracker.Update(t);
        Snap();
    }

    /// <summary>What the tracker knows now, as far as it changed: the commentary may ask at this moment.</summary>
    public void Snap()
    {
        if (FieldCache.GetValue(Tracker) == null) Op("F");
        string flags = $"{B(Tracker.HasField)}\t{B(Tracker.Multiclass)}\t{B(Tracker.GridKnown)}";
        if (flags != _flags) Op("G\t" + (_flags = flags));
        string classes = string.Join('\t', Tracker.Classes);
        if (classes != _classes) Op("C\t" + (_classes = classes));
        string playerName = (string)PlayerNameField.GetValue(Tracker)!;
        if (playerName != _playerName) Op("P\t" + (_playerName = playerName));

        float spacing = (float)SpacingField.GetValue(Tracker)!;
        int i = 0;
        var drivers = ((IDictionary)DriversField.GetValue(Tracker)!).Values;
        if (drivers.Count != _shadows.Count)
        {
            Op($"DC\t{drivers.Count}");
            while (_shadows.Count > drivers.Count) _shadows.RemoveAt(_shadows.Count - 1);
            while (_shadows.Count < drivers.Count) _shadows.Add(new Shadow());
        }
        foreach (var d in drivers)
        {
            var s = _shadows[i];
            string name = (string)DName.GetValue(d)!;
            if (name != s.Name)
            {
                _shadows[i] = s = new Shadow { Name = name, Cross = Enumerable.Repeat(-1f, _points).ToArray(), Prev = Enumerable.Repeat(-1f, _points).ToArray() };
                Op($"DN\t{i}\t{name}");
            }
            var now = new (string Key, string Value)[]
            {
                ("po", ((int)DPosition.GetValue(d)!).ToString()), ("gr", ((int)DGrid.GetValue(d)!).ToString()),
                ("la", ((int)DLaps.GetValue(d)!).ToString()), ("bl", H((float)DBest.GetValue(d)!)),
                ("pa", H((float?)PaceMethod.Invoke(null, new[] { d }))), ("ip", B((bool)DInPit.GetValue(d)!)),
                ("st", ((int)DStops.GetValue(d)!).ToString()), ("ll", ((int)DLed.GetValue(d)!).ToString()),
                ("fi", B((bool)DFinished.GetValue(d)!)), ("cl", (string)DClass.GetValue(d)!), ("rk", ((int)DRank.GetValue(d)!).ToString()),
                ("vi", (string)DVehicle.GetValue(d)!), ("ac", B((bool)DActive.GetValue(d)!)), ("re", B((bool)DRetired.GetValue(d)!)),
            };
            var changed = now.Where(p => !s.Values.TryGetValue(p.Key, out var old) || old != p.Value).ToList();
            if (changed.Count > 0)
            {
                Op($"d\t{i}\t" + string.Join('\t', changed.Select(p => p.Key + "=" + p.Value)));
                foreach (var p in changed) s.Values[p.Key] = p.Value;
            }
            string why = Tracker.WhyLostPlace(name) ?? "";
            if (why != s.Why) Op($"w\t{i}\t{s.Why = why}");

            var cross = (float[])DCross.GetValue(d)!;
            var prev = (float[])DPrev.GetValue(d)!;
            for (int k = 0; k < cross.Length && k < s.Cross.Length; k++)
            {
                if (cross[k].Equals(s.Cross[k]) && prev[k].Equals(s.Prev[k])) continue;
                if (prev[k].Equals(s.Cross[k])) Op($"x\t{i}\t{k}\t{H(cross[k])}");
                else Op($"y\t{i}\t{k}\t{H(cross[k])}\t{H(prev[k])}");
                s.Cross[k] = cross[k];
                s.Prev[k] = prev[k];
                s.Segment = k;
            }
            float lastDist = (float)DLastDist.GetValue(d)!;
            int segment = float.IsNaN(lastDist) ? -1 : (int)(lastDist / spacing) % _points;
            if (segment != s.Segment) Op($"l\t{i}\t{s.Segment = segment}");
            i++;
        }
    }

    /// <summary>Before the commentary attaches: at each event first what the tracker knows at that moment, then the event.</summary>
    public void Subscribe()
    {
        Tracker.OnOvertake += (_, e) => { Snap(); Op($"E\tovertake\t{e.Class}\t{e.OvertakerName}\t{e.PassedName}\t{e.NewPosition}\t{H(e.LapDistance)}\t{H(e.PaceDelta)}"); };
        Tracker.OnBattle += (_, e) => { Snap(); Op($"E\tbattle\t{e.Driver1Name}\t{e.Driver2Name}\t{e.Position}\t{e.Class}\t{H(e.GapSeconds)}\t{H(e.LapDistance)}\t{e.Laps}\t{H(e.PaceDelta)}\t{B(e.InvolvesPlayer)}"); };
        Tracker.OnFastestLap += (_, e) => { Snap(); Op($"E\tfastest\t{e.DriverName}\t{H(e.LapTime)}\t{H(e.PreviousTime)}\t{e.PreviousDriver}\t{B(e.IsPlayer)}\t{e.Class}"); };
        Tracker.OnDriverRetired += (_, e) => { Snap(); Op($"E\tretired\t{e.DriverName}\t{e.Position}\t{B(e.IsPlayer)}\t{e.Class}"); };
        Tracker.OnDriverPitting += (_, e) => { Snap(); Op($"E\tpit\t{e.DriverName}\t{e.Position}\t{B(e.IsPlayer)}\t{e.Class}"); };
        Tracker.OnDriverLeftPits += (_, e) => { Snap(); Op($"E\tout\t{e.DriverName}\t{e.Position}\t{B(e.IsPlayer)}\t{e.Class}"); };
        Tracker.OnIncident += (_, e) => { Snap(); Op($"E\tincident\t{e.DriverName}\t{e.Position}\t{e.Kind}\t{B(e.IsPlayer)}\t{e.Class}\t{e.OtherName}\t{B(e.OtherIsPlayer)}\t{e.Count}\t{H(e.LapDistance)}"); };
        Tracker.OnDriverFinished += (_, e) => { Snap(); Op($"E\tfinish\t{e.DriverName}\t{e.Position}\t{B(e.IsPlayer)}\t{e.GridPosition}\t{e.LapsLed}\t{H(e.GapToWinner)}\t{e.Class}\t{B(e.ClassWinner)}"); };
        Tracker.OnLeaderLap += (_, lap) => { Snap(); Op($"E\tlap\t{lap}"); };
    }

    // ── The telemetry ──

    private readonly Dictionary<string, string> _tel = new();
    private readonly List<string[]> _participants = new();
    private string _lapDistance = "", _speed = "";

    /// <summary>The frame the next calls get, as far as it changed (the lap distance and the speed go with Observe).</summary>
    public void Tel(TelemetryData t)
    {
        var now = new (string Key, string Value)[]
        {
            ("gs", ((int)t.GameState).ToString()), ("ss", ((int)t.SessionState).ToString()), ("rs", ((int)t.RaceState).ToString()),
            ("voc", B(t.ViewingOtherCar)), ("tn", t.TrackName ?? ""), ("tv", t.TrackVariation ?? ""),
            ("ttn", t.TranslatedTrackName ?? ""), ("ttv", t.TranslatedTrackVariation ?? ""), ("cn", t.CarName ?? ""),
            ("cdn", t.CarDisplayName ?? ""), ("cc", t.CarClass ?? ""), ("pos", t.Position.ToString()),
            ("np", t.NumParticipants.ToString()), ("cl", t.CurrentLap.ToString()), ("lc", t.LapsCompleted.ToString()),
            ("li", B(t.LapInvalidated)), ("pn", t.PlayerName ?? ""), ("str", H(t.SessionTimeRemaining)), ("sd", H(t.SessionDuration)),
            ("rpm", H(t.RPM)), ("cf", t.CarFlags.ToString()), ("wx", H(t.WorldPosition[0])), ("wz", H(t.WorldPosition[2])),
            ("at", H(t.AmbientTemp)), ("tt", H(t.TrackTemp)), ("lci", t.LastCollisionIndex.ToString()), ("pm", ((int)t.PitMode).ToString()),
            ("hf", ((int)t.HighestFlag).ToString()), ("rd", H(t.RainDensity)), ("lie", t.LapsInEvent.ToString()), ("lf", B(t.LeaderFinished)),
        };
        if (t.OtherCars.Length > 0) throw new InvalidOperationException("the tape has no other cars");
        var changed = now.Where(p => !_tel.TryGetValue(p.Key, out var old) || old != p.Value).ToList();
        if (changed.Count > 0)
        {
            Op("T\t" + string.Join('\t', changed.Select(p => p.Key + "=" + p.Value)));
            foreach (var p in changed) _tel[p.Key] = p.Value;
        }
        if (t.Participants.Length != _participants.Count)
        {
            Op($"N\t{t.Participants.Length}");
            while (_participants.Count > t.Participants.Length) _participants.RemoveAt(_participants.Count - 1);
            while (_participants.Count < t.Participants.Length) _participants.Add(new[] { "", "", "", "", "" });
        }
        for (int i = 0; i < t.Participants.Length; i++)
        {
            var p = t.Participants[i];
            var values = new[] { B(p.IsActive), p.Name ?? "", p.CarClass ?? "", p.RacePosition.ToString(), p.LapsCompleted.ToString() };
            var keys = new[] { "a", "n", "c", "r", "l" };
            var diff = Enumerable.Range(0, 5).Where(k => values[k] != _participants[i][k]).Select(k => keys[k] + "=" + values[k]).ToList();
            if (diff.Count > 0) Op($"p\t{i}\t" + string.Join('\t', diff));
            _participants[i] = values;
        }
    }

    // ── The calls ──

    public void StartSession(TelemetryData t, string game, bool quiet, RaceCommentary.WatchIntro watch)
    {
        Tel(t);
        Op($"SS\t{game}\t{B(quiet)}\t{(int)watch}\t{H(t.LapDistance)}\t{H(t.Speed)}");
        _lapDistance = H(t.LapDistance);
        _speed = H(t.Speed);
        Commentary.StartSession(t, game, quiet, watch);
        Queue();
    }

    public void Observe(TelemetryData t)
    {
        string lapDistance = H(t.LapDistance), speed = H(t.Speed);
        Op(lapDistance == _lapDistance && speed == _speed ? "o" : $"o\t{lapDistance}\t{speed}");
        _lapDistance = lapDistance;
        _speed = speed;
        Commentary.Observe(t);
    }

    public void PlayerLap(float lapTime, bool personalBest)
    {
        Op($"PL\t{H(lapTime)}\t{B(personalBest)}");
        Commentary.OnPlayerLap(lapTime, personalBest);
    }

    public void ServerEvent(string kind, string driver, string? other = null)
    {
        Op($"SE\t{kind}\t{driver}\t{other ?? "-"}");
        Commentary.PostServerEvent(new RaceCommentary.ServerEvent(kind, driver, other));
    }

    public void ServerFeedAlive(double seconds)
    {
        Op($"SA\t{HD(seconds)}");
        Commentary.ServerFeedAlive(TimeSpan.FromSeconds(seconds));
    }

    public void PlayerIncident(string kind, float lapDistance)
    {
        Op($"PI\t{kind}\t{H(lapDistance)}");
        Out("ret", "PI\t" + B(Commentary.PlayerIncident(kind, lapDistance)));
    }

    public void PlayerContact(TelemetryData t, bool wall, bool major)
    {
        Op($"PC\t{B(wall)}\t{B(major)}");
        Out("ret", "PC\t" + B(Commentary.PlayerContact(t, wall, major)));
    }

    public void TrackRecords(string track, RaceCommentary.TrackRecord? any, RaceCommentary.TrackRecord? car)
    {
        static string R(RaceCommentary.TrackRecord? r) => r == null ? "-" : $"{r.Driver}|{r.Car}|{H(r.LapTime)}|{B(r.Own)}";
        Op($"TR\t{track}\t{R(any)}\t{R(car)}");
        Commentary.SetTrackRecords(track, any, car);
    }

    public void PlayerHistory(int rank, string? className)
    {
        Op($"PH\t{rank}\t{className ?? "-"}");
        Commentary.SetPlayerHistory(new PitCrewSharp.Core.Coaching.SessionMemory { SessionId = 1, SessionType = "Race", FinishRank = rank, ClassName = className });
    }

    public void Suspend()
    {
        Op("SU");
        Commentary.Suspend();
        Queue();
    }

    /// <summary>Another coach talks.</summary>
    public void Busy(GenAir air, string persona)
    {
        Op($"B\t{persona}");
        air.Say("(Jack or Carlo talks)", persona, "other");
    }

    /// <summary>The end of a frame: Fred's turn, then what is waiting and how the player stands.</summary>
    public void SpeakNext()
    {
        Op(";");
        Commentary.SpeakNext();
        Queue();
        var r = Commentary.PlayerResult();
        string result = r is { } p ? $"{p.Rank}\t{p.Grid}\t{p.Field?.ToString() ?? "-"}\t{p.Class ?? "-"}" : "-";
        if (result != _result) Out("pr", _result = result);
    }

    private string _queue = "", _result = "-";
    private static readonly FieldInfo MomentsField = typeof(RaceCommentary).GetField("_moments", Private)!;
    private static readonly Type MomentType = typeof(RaceCommentary).GetNestedType("Moment", BindingFlags.NonPublic)!;
    private static FieldInfo M(string name) => MomentType.GetField(name, BindingFlags.Public | BindingFlags.Instance)!;
    private static readonly FieldInfo MKey = M("Key"), MPriority = M("Priority"), MRoutine = M("Routine"), MCreated = M("Created"),
        MNotBefore = M("NotBefore"), MExpires = M("Expires"), MTopic = M("Topic");

    private void Queue()
    {
        var parts = new List<string>();
        foreach (var m in (IEnumerable)MomentsField.GetValue(Commentary)!)
        {
            long At(FieldInfo f) => ((DateTime)f.GetValue(m)! - _epoch).Ticks;
            parts.Add($"{MKey.GetValue(m)};{MPriority.GetValue(m)};{B((bool)MRoutine.GetValue(m)!)};{At(MCreated)};{At(MNotBefore)};{At(MExpires)};{MTopic.GetValue(m) ?? "-"}");
        }
        string queue = string.Join('|', parts);
        if (queue != _queue) Out("q", _queue = queue);
    }

    public void End(string leader, string fastest, float fastestTime)
    {
        Op("END\t" + leader + "\t" + fastest + "\t" + H(fastestTime));
        Out("status", Commentary.StatusLine(leader, 3));
        Out("status", Commentary.StatusLine("", 4));
        Out("status", Commentary.StatusLine(leader, 1));
        Out("status", Commentary.StatusLine(leader, 0));
        Out("fastest", Commentary.FastestLine(fastest, fastestTime, false));
        Out("fastest", Commentary.FastestLine(fastest, fastestTime, true));
        Out("fastest", Commentary.FastestLine(fastest, 0, false));
        Out("intro", B(Commentary.WatchIntroSaid));
        var events = (IEnumerable<string>)typeof(RaceCommentary).GetField("_raceEvents", Private)!.GetValue(Commentary)!;
        foreach (var e in events) Out("event", e);
    }

    public void Save(string outDir, string name)
    {
        if (_idle > 0) Tape.Append("+\t").Append(_idle).Append('\n');
        // race: the tape and the golden file to the check folder (they are commentary/testdata's), the frames here
        File.WriteAllText(Path.Combine(CheckDir, name + ".tape"), Tape.ToString());
        if (Commentary != null) File.WriteAllText(Path.Combine(CheckDir, name + ".golden"), Gold.ToString());
        Frames.Save(Path.Combine(outDir, name + ".frames"));
        Console.WriteLine($"{name}: tape {Tape.Length / 1024} KB, golden {Gold.Length / 1024} KB, {Gold.ToString().Split('\n').Count(l => l.StartsWith("say\t"))} lines said");
    }

    /// <summary>The seeded lines: the same variants every run.</summary>
    public static ResponseManager Lines(int seed)
    {
        var lines = new ResponseManager();
        lines.SetLanguage("en");
        typeof(ResponseManager).GetField("_random", Private)!.SetValue(lines, new Random(seed + 1000));
        return lines;
    }
}

/// <summary>The air: mode 0 twelve seconds between two lines, 1 as with sound (free a second after the line has been
/// said, about fifteen characters a second), 2 eight seconds between two lines.</summary>
sealed class GenAir : RaceCommentary.IAir
{
    private readonly Func<double> _time;
    private readonly Rec _rec;
    private readonly int _mode;
    private readonly bool _take;
    private double _last = -999, _lastEnd = -999;

    public GenAir(Func<double> time, Rec rec, int mode, bool take)
    {
        _time = time;
        _rec = rec;
        _mode = mode;
        _take = take;
    }

    public bool IsClear() => _mode == 1 ? _time() - _lastEnd >= 1.0 : _time() - _last >= (_mode == 2 ? 8.0 : 12.0);

    public void Interrupt(string persona)
    {
        if (_lastEnd <= _time()) return;
        _lastEnd = _time();
        _last = _time() - 12.0;
        _rec.Out("cut", persona);
    }

    public bool Say(string text, string persona, string trigger)
    {
        _last = _time();
        _lastEnd = _last + text.Length / 15.0;
        _rec.Out("say", $"{persona}\t{trigger}\t{text}");
        return true;
    }

    /// <summary>With "take": one topic in three was just said by another coach.</summary>
    public bool Taken(string topic, string persona)
    {
        bool taken = _take && topic.Sum(c => (int)c) % 3 == 0;
        _rec.Out("taken", $"{topic}\t{persona}\t{(taken ? 1 : 0)}");
        return taken;
    }

    public void Claim(string topic, string persona) => _rec.Out("claim", $"{topic}\t{persona}");
}

/// <summary>A fake AI: it words the closest gap in the facts. In turn: at once, after 3 s, after 14 s (too late), an
/// error, nothing to say.</summary>
sealed class FakeAi
{
    private readonly Rec _rec;
    private readonly Func<double> _time;
    private int _asked;
    private readonly List<(double Due, TaskCompletionSource<string?> Answer, string Line)> _pending = new();

    public FakeAi(Rec rec, Func<double> time, RaceCommentary commentary)
    {
        _rec = rec;
        _time = time;
        commentary.AiLog += m => _rec.Out("ai", m);
        commentary.AiColour = Ask;
    }

    private Task<string?> Ask(string persona, CalmMoments.RaceFacts f, CancellationToken _)
    {
        string cars = string.Join(';', f.Cars.Select(c =>
            $"{c.Position},{c.ClassPosition},{c.Name},{c.CarClass ?? "-"},{Rec.H(c.GapAheadS)},{(c.InPit ? 1 : 0)},{c.PitStops},{(c.IsPlayer ? 1 : 0)},{c.CompletedLaps},{Rec.H(c.RecentPaceSeconds)}"));
        _rec.Out("facts", $"{persona}\t{f.Track}\t{f.LeaderLap}\t{f.TotalLaps}\t{f.FieldSize}\t{f.Player}\t{(f.Replay ? 1 : 0)}\t{Rec.HD(f.ElapsedSeconds)}\t{Rec.HD(f.RemainingSeconds)}\t{Rec.H(f.RainDensity)}\t{Rec.H(f.TrackTemperature)}\t{f.Angle}\t{cars}");
        foreach (var e in f.RecentEvents) _rec.Out("facts-event", e);
        foreach (var e in f.RecentCommentary) _rec.Out("facts-said", e);
        foreach (var e in f.Background) _rec.Out("facts-background", e);

        int turn = ++_asked % 5;
        var close = f.Cars.Where(c => c.GapAheadS is float).OrderBy(c => c.GapAheadS).FirstOrDefault();
        string line = close != null ? $"{close.Name} is {close.GapAheadS:0.0} s behind the car ahead in P{close.Position}."
                                    : $"{f.Cars[0].Name} leads on lap {f.LeaderLap}.";
        if (turn == 4) throw new InvalidOperationException("no model");
        if (turn == 0) return Task.FromResult<string?>(null);
        if (turn == 1) return Task.FromResult<string?>(line);
        var answer = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending.Add((_time() + (turn == 2 ? 3 : 14), answer, line));
        return answer.Task;
    }

    /// <summary>Each frame, before the commentary looks: the answers that are due.</summary>
    public void Complete()
    {
        foreach (var due in _pending.Where(p => _time() >= p.Due).ToList())
        {
            _pending.Remove(due);
            due.Answer.SetResult(due.Line);
        }
    }
}

// ═══════════════════════════════════════════════════════════════
// The simulated race: tools/commentary-sim, with the recorder around the tracker and the commentary
// ═══════════════════════════════════════════════════════════════

sealed class Sim
{
    private readonly Options o;
    private readonly SimTrack track = new();
    private readonly List<SimCar> cars = new();
    private readonly Random rng;
    private readonly SessionState session;
    private readonly bool isRace;
    private readonly int laps;
    private double t;
    private const double dt = 0.1;
    private const double startAt = 8;
    private bool flag, contactDone, offDone, spinAheadDone;
    private int finishOrder;
    private double yellowUntil = -1;
    private SimCar spinner = null!, retiree = null!, me = null!;
    private int spinLap, retireLap;

    public Sim(Options options)
    {
        o = options;
        rng = new Random(o.Seed);
        session = o.Session switch { "qualify" => SessionState.Qualify, "practice" => SessionState.Practice, _ => SessionState.Race };
        isRace = session == SessionState.Race;
        laps = o.Laps;
    }

    public void Run(string outDir)
    {
        int carCount = Math.Clamp(o.Cars, 2, 24);
        int playerGrid = Math.Clamp(o.Grid, 1, carCount);
        string[] names =
        {
            "Niels Kuipers", "Luuk Zonneveld", "Rens Mulder", "Floris van Dieren", "Bas Hendriks", "Thijs Visser",
            "Niek Lindeman", "Olav Hermans", "Wouter Bos", "Bram van Leeuwen", "Ruben 's-Gravenmade", "Martijn Evers",
            "Stijn Meijer", "Sven Bakker", "Joost de Ruiter", "Daan Schipper", "Timon Klaassen", "Koen Wessels",
            "Jesse van Dijk", "Lars Smit", "Tim de Vries", "Mees Jansen", "Gijs Peters",
        };
        for (int i = 0; i < carCount; i++)
        {
            bool player = i == carCount - 1;
            float offset = player ? 0.9f : (float)(rng.NextDouble() * 2.2);
            int cls = o.Multiclass && !player ? i % 3 : 0;
            offset += cls == 1 ? track.ReferenceLap * 0.07f : cls == 2 ? track.ReferenceLap * 0.15f : 0f;
            cars.Add(new SimCar
            {
                Name = player ? o.Player : names[i % names.Length],
                IsPlayer = player,
                Pace = track.ReferenceLap / (track.ReferenceLap + offset),
                Class = !o.Multiclass ? "GT1" : cls == 0 ? "LMDh_Hypercar" : cls == 1 ? "GT3" : "GT4",
            });
        }
        var grid = cars.Where(c => !c.IsPlayer).OrderByDescending(c => c.Pace + (float)(rng.NextDouble() - 0.5) * 0.012f).ToList();
        grid.Insert(playerGrid - 1, cars.Single(c => c.IsPlayer));
        for (int i = 0; i < grid.Count; i++)
        {
            grid[i].Grid = i + 1;
            grid[i].Dist = -(i * 9 + 6);
        }

        var others = cars.Where(c => !c.IsPlayer).ToList();
        spinner = others[rng.Next(others.Count)];
        spinLap = o.SpinLap >= 0 ? o.SpinLap : isRace ? Math.Max(2, laps / 3) : 3;
        retiree = others.Where(c => c != spinner).ElementAt(rng.Next(others.Count - 1));
        retireLap = Math.Max(3, (int)(Math.Min(laps, 14) * 0.6));
        var pitters = others.Where(c => c != retiree).OrderBy(_ => rng.Next()).Take(Math.Min(4, others.Count - 1)).ToList();
        foreach (var c in pitters) c.PitLap = Math.Max(2, Math.Min(laps, 8) / 2 + rng.Next(-1, 2));
        me = cars.Single(c => c.IsPlayer);
        if (o.PlayerPit > 0) me.PitLap = o.PlayerPit;

        var epoch = new DateTime(2026, 9, 24, 20, 0, 0);
        DateTime Now() => epoch.AddSeconds(t);
        var rec = new Rec(epoch, () => t);
        rec.Frames = new FrameWriter(dt, (float)(7 * dt), (float)(-14 * dt));   // race:
        rec.Config(o, dt, o.Continuous ? 1 : 0, o.JoinLap > 0, corners: true);
        var air = new GenAir(() => t, rec, o.Continuous ? 1 : 0, o.TakeTopics);
        var tracker = new ParticipantTracker { Clock = Now };
        var commentary = new RaceCommentary(Rec.Lines(o.Seed), air, o.Seed)
        {
            Clock = Now,
            CornerName = track.CornerAt,
            Continuous = o.Continuous,
            ReplayViewing = o.JoinLap > 0,
            PlayerSpokenName = o.SpokenName,
        };
        rec.Tracker = tracker;
        rec.Commentary = commentary;
        rec.Subscribe();
        commentary.Attach(tracker);
        rec.StartTracker(track.Length, isRace);
        FakeAi? ai = o.Ai ? new FakeAi(rec, () => t, commentary) : null;

        double end = isRace ? 60 * 60 : o.Minutes * 60;
        double lastBusy = 0;
        bool allDone = false;
        double doneAt = double.MaxValue;
        bool joined = o.JoinLap <= 0;
        int serverStep = 0;
        bool suspended = false, wallDone = false;

        if (!isRace)
        {
            foreach (var (c, i) in cars.OrderBy(_ => rng.Next()).Select((c, i) => (c, i)))
            {
                c.Dist = -track.Length * 0.4 - i * 12;
                c.State = RaceState.Racing;
                c.ReleaseAt = i * 6;
            }
        }

        if (joined) rec.StartSession(Build(), "Automobilista 2", false, RaceCommentary.WatchIntro.None);
        if (o.Records == "plain")
            rec.TrackRecords("Hockenheim", new RaceCommentary.TrackRecord("Bas Hendriks", "Porsche 963 GTP", 88.412f, false),
                new RaceCommentary.TrackRecord("Niels Kuipers", "Panoz Esperante GTR-1", 95.130f, false));
        if (o.Records == "own")
            rec.TrackRecords("hockenheim", new RaceCommentary.TrackRecord(o.Player, "Panoz Esperante GTR-1", 93.5f, true), null);
        if (o.LastRace is { } lastRace)
        {
            var parts = lastRace.Split('/');
            rec.PlayerHistory(int.Parse(parts[0]), parts.Length > 1 ? parts[1] : null);
        }
        bool playerSpinDone = false;

        int momentLap = Math.Max(2, laps / 4), contactLap = Math.Max(3, laps * 2 / 5), pileupLap = Math.Max(4, laps * 7 / 10);
        bool momentDone = false, contactCarsDone = false, pileupDone = false;
        void Scripted()
        {
            if (!o.Crashes) return;
            int leaderLaps = cars.Max(c => c.LapsCompleted);
            var racing = cars.Where(c => !c.IsPlayer && c.State == RaceState.Racing && c.Pit == PitMode.None && c.SpinTimer <= 0 && c.DropTimer <= 0).ToList();
            void Drop(SimCar c, float to, double seconds)
            {
                c.DropTo = to;
                c.DropTimer = seconds;
            }
            if (!momentDone && leaderLaps >= momentLap && racing.Count > 0)
            {
                momentDone = true;
                Drop(racing[rng.Next(racing.Count)], 0.3f, 1.2);
            }
            if (!contactCarsDone && leaderLaps >= contactLap)
            {
                var pair = racing.SelectMany(a => racing.Where(b => b != a && b.Dist > a.Dist && b.Dist - a.Dist < 10).Select(b => (a, b))).FirstOrDefault();
                if (pair.a != null)
                {
                    contactCarsDone = true;
                    Drop(pair.a, 0.3f, 3);
                    Drop(pair.b, 0.3f, 3);
                    if (o.ServerFeed) rec.ServerEvent("contact", pair.a.Name, pair.b.Name);
                }
            }
            if (!pileupDone && leaderLaps >= pileupLap)
            {
                var trio = racing.Select(a => racing.Where(b => b.Dist >= a.Dist && b.Dist - a.Dist < 80).OrderBy(b => b.Dist).Take(3).ToList())
                                 .FirstOrDefault(g => g.Count == 3);
                if (trio != null)
                {
                    pileupDone = true;
                    foreach (var c in trio) Drop(c, 0.05f, 5);
                    yellowUntil = t + 16;
                    if (o.ServerFeed) rec.ServerEvent("crash", trio[0].Name, trio[1].Name);
                }
            }
        }

        int lastPlayerLaps = 0;
        int guard = 0;
        while (t < end && t < doneAt + 25 && guard++ < 40_000)
        {
            Scripted();
            Step();
            var tel = Build();
            if (o.JoinLap > 0)
            {
                if (!joined && cars.Max(c => c.LapsCompleted) < o.JoinLap - 1) { t += dt; rec.Advance(); continue; }
                tel.PlayerName = "";
                tel.Position = 0;
                tel.ViewingOtherCar = true;
                if (!joined)
                {
                    joined = true;
                    rec.StartTracker(track.Length, isRace);
                    rec.StartSession(tel, "Automobilista 2", true, RaceCommentary.WatchIntro.Replay);
                    rec.TrackerUpdate(tel, Distances());   // race:
                    t += dt;
                    rec.Advance();
                    continue;
                }
            }
            rec.Tel(tel);

            if (o.JoinLap <= 0 && me.LapsCompleted > lastPlayerLaps)
            {
                lastPlayerLaps = me.LapsCompleted;
                bool pb = me.LastLap > 0 && Math.Abs(me.LastLap - me.BestLap) < 0.0005f;
                rec.PlayerLap(me.LastLap, pb);
            }
            rec.TrackerUpdate(tel, Distances());   // race:
            if (o.ServerFeed && isRace)
            {
                rec.ServerFeedAlive(10);
                var field = Order().Where(x => !x.IsPlayer).ToList();
                int lead = cars.Max(c => c.LapsCompleted);
                if (serverStep == 0 && lead >= 3) { serverStep = 1; rec.ServerEvent("track_limits", field[3].Name); }
                if (serverStep == 1 && lead >= 4) { serverStep = 2; rec.ServerEvent("kicked", field[6].Name); }
                if (serverStep == 2 && lead >= 5) { serverStep = 3; rec.ServerEvent("left", field[9].Name); rec.ServerEvent("left", o.Player); }
            }
            ai?.Complete();
            if (o.SuspendAt > 0 && !suspended && t >= o.SuspendAt)
            {
                suspended = true;
                rec.Suspend();
            }
            rec.Observe(tel);
            if (o.PlayerSpin > 0 && !playerSpinDone && me.LapsCompleted == o.PlayerSpin - 1 && tel.LapDistance > 3000)
            {
                playerSpinDone = true;
                rec.PlayerIncident("off", tel.LapDistance);
                rec.PlayerIncident("spin", tel.LapDistance);
                rec.PlayerIncident("off_slow", tel.LapDistance);
            }
            if (o.JoinLap <= 0 && tel.LastCollisionMagnitude > 0 && !contactDone)
            {
                contactDone = true;
                rec.PlayerContact(tel, wall: false, major: false);
            }
            if (o.WallLap > 0 && !wallDone && me.LapsCompleted == o.WallLap - 1 && tel.LapDistance > 2000)
            {
                wallDone = true;
                rec.PlayerContact(tel, wall: true, major: true);
            }
            rec.SpeakNext();

            if (o.Busy > 0 && t - lastBusy >= o.Busy && air.IsClear())
            {
                lastBusy = t;
                rec.Busy(air, rng.Next(2) == 0 ? "Jack" : "Carlo");
            }

            if (!allDone && isRace && cars.All(c => c.State is RaceState.Finished or RaceState.Retired))
            {
                allDone = true;
                doneAt = t;
            }
            t += dt;
            rec.Advance();
        }

        var result = Order();
        var quickest = cars.Where(c => c.BestLap > 0).OrderBy(c => c.BestLap).FirstOrDefault();
        rec.End(result[0].Name, quickest?.Name ?? "", quickest?.BestLap ?? 0);
        rec.Save(outDir, o.Name);
    }

    /// <summary>race: how far each car has driven, in the order of the participants (none without a field).</summary>
    private double[]? Distances() => o.NoField ? null : cars.Select(c => c.Dist).ToArray();

    private void Step()
    {
        foreach (var c in cars)
        {
            float lapDist = track.LapDistance(c.Dist);
            float target;

            if (!isRace && t < c.ReleaseAt) { c.Speed = 0; continue; }

            if (isRace && t < startAt)
            {
                c.State = RaceState.NotStarted;
                c.Speed = 0;
                continue;
            }
            if (isRace && c.State == RaceState.NotStarted) c.State = RaceState.Racing;

            if (c.State == RaceState.Retired) target = 0;
            else
            {
                target = track.Speed(lapDist) * c.Pace * c.LapNoise;
                if (!isRace && c.Dist < 0) target *= 0.85f;
                if (c.State == RaceState.Finished) target *= 0.6f;
            }

            if (c.PitLap > 0 && c.Pit == PitMode.None && !c.Pitted && c.LapsCompleted == c.PitLap - 1 && lapDist > track.Length - 250)
                c.Pit = PitMode.DrivingIntoPits;
            if (c.Pit == PitMode.DrivingIntoPits && lapDist is > 150 and < 1000)
            {
                c.Pit = PitMode.InPit;
                c.PitTimer = 20;
            }
            if (c.Pit == PitMode.InPit)
            {
                c.PitTimer -= dt;
                target = 0;
                if (c.PitTimer <= 0) c.Pit = PitMode.DrivingOutOfPits;
            }
            if (c.Pit == PitMode.DrivingOutOfPits && lapDist > 450)
            {
                c.Pit = PitMode.None;
                c.Pitted = true;
            }
            if (c.Pit is PitMode.DrivingIntoPits or PitMode.DrivingOutOfPits) target = Math.Min(target, 22);
            if (o.LatePitFlag && c.PitLap > 0 && c.Pit == PitMode.None && !c.Pitted && c.LapsCompleted == c.PitLap - 1 && lapDist > track.Length - 330)
                target = Math.Min(target, 14);

            if (o.SpinAhead && !spinAheadDone && c.IsPlayer && c.LapsCompleted >= spinLap - 1 && Math.Abs(lapDist - 2850) < 30)
            {
                var victim = cars.Where(x => !x.IsPlayer && x.Pit == PitMode.None && x.Dist > c.Dist && x.Dist - c.Dist < 200)
                    .OrderBy(x => x.Dist).FirstOrDefault();
                if (victim != null)
                {
                    spinAheadDone = victim.Spun = true;
                    victim.SpinTimer = 8;
                    yellowUntil = t + 14;
                }
            }
            if (c == spinner && !o.SpinAhead && !c.Spun && c.LapsCompleted == spinLap - 1 && Math.Abs(lapDist - 2900) < 30)
            {
                c.Spun = true;
                c.SpinTimer = 6;
                yellowUntil = t + 14;
            }
            if (c.SpinTimer > 0)
            {
                c.SpinTimer -= dt;
                target = 1.5f;
                c.Speed = Math.Min(c.Speed, 4);
            }
            if (c.DropTimer > 0)
            {
                c.DropTimer -= dt;
                float held = track.Speed(lapDist) * c.Pace * c.DropTo;
                target = held;
                c.Speed = Math.Min(c.Speed, held);
            }

            if (isRace && c == retiree && c.State == RaceState.Racing && c.LapsCompleted == retireLap - 1 && lapDist > 2000)
                c.State = RaceState.Retired;

            if (isRace && c.State == RaceState.Racing && c.Pit == PitMode.None && c.SpinTimer <= 0)
            {
                var ahead = cars.Where(x => x != c && x.Pit == PitMode.None && x.State != RaceState.Retired && x.Dist > c.Dist && x.Dist - c.Dist < 22)
                    .OrderBy(x => x.Dist).FirstOrDefault();
                if (ahead != null && target > ahead.Speed && t > c.PassingUntil)
                {
                    bool zone = lapDist is > 100 and < 330 || lapDist is > 2600 and < 2880;
                    double chance = Math.Clamp((c.Pace - ahead.Pace) * 40, 0.03, 0.5);
                    if (zone && rng.NextDouble() < chance * dt * 10) c.PassingUntil = t + 4;
                    else target = Math.Min(target, ahead.Speed * (ahead.Dist - c.Dist < 10 ? 0.95f : 1f));
                }
            }

            float delta = target - c.Speed;
            c.Speed += Math.Clamp(delta, (float)(-14 * dt), (float)(7 * dt));
            double before = c.Dist;
            c.Dist += c.Speed * dt;

            if (before < 0 && c.Dist >= 0) c.LapStart = t;
            int lapsNow = c.Dist >= 0 ? (int)(c.Dist / track.Length) : 0;
            if (lapsNow > c.LapsCompleted)
            {
                c.LapsCompleted = lapsNow;
                c.LastLap = (float)(t - c.LapStart);
                c.LapStart = t;
                if (!c.OffThisLap && (c.BestLap <= 0 || c.LastLap < c.BestLap)) c.BestLap = c.LastLap;
                c.OffThisLap = false;
                c.LapNoise = 1 + (float)((rng.NextDouble() - 0.5) * 0.006);
                if (!isRace && c.IsPlayer) c.Pace *= 1.0025f;

                if (isRace && c.State == RaceState.Racing)
                {
                    bool distance = o.TimedMinutes > 0 ? t - startAt >= o.TimedMinutes * 60 : c.LapsCompleted >= laps;
                    if (!flag && distance && Order().First() == c) flag = true;
                    if (flag)
                    {
                        c.State = RaceState.Finished;
                        c.FinishOrder = ++finishOrder;
                    }
                }
            }

            if (c.IsPlayer && !offDone && c.LapsCompleted == 2 && Math.Abs(lapDist - 1500) < 40)
            {
                offDone = true;
                c.OffThisLap = true;
            }
        }
    }

    private List<SimCar> Order()
    {
        if (!isRace)
            return cars.OrderBy(c => c.BestLap > 0 ? 0 : 1).ThenBy(c => c.BestLap > 0 ? c.BestLap : -c.Dist).ToList();
        return cars.Where(c => c.State != RaceState.Retired)
            .OrderByDescending(c => c.State == RaceState.Finished ? c.LapsCompleted * (double)track.Length : c.Dist)
            .ThenBy(c => c.FinishOrder)
            .Concat(cars.Where(c => c.State == RaceState.Retired))
            .ToList();
    }

    private TelemetryData Build()
    {
        var order = Order();
        var parts = cars.Select(c => new ParticipantData
        {
            IsActive = true,
            Name = c.Name,
            CarClass = c.Class,
            CurrentLapDistance = track.LapDistance(c.Dist),
            RacePosition = order.IndexOf(c) + 1,
            LapsCompleted = c.LapsCompleted,
            CurrentLap = c.LapsCompleted + 1,
            Speed = c.Speed,
            RaceState = c.State,
            PitMode = c.Pit,
            FastestLapTime = c.BestLap,
            LastLapTime = c.LastLap,
        }).ToArray();

        int collisionWith = -1;
        float collision = 0;
        if (!contactDone && me.LapsCompleted >= 4 && isRace)
        {
            var near = cars.Where(x => x != me && x.Pit == PitMode.None && Math.Abs(x.Dist - me.Dist) < 12).FirstOrDefault();
            if (near != null)
            {
                collisionWith = cars.IndexOf(near);
                collision = 20;
            }
        }

        float rain = 0;
        if (o.RainAt > 0)
        {
            double leader = order.First().Dist / track.Length;
            if (leader >= o.RainAt && (o.RainStopAt <= 0 || leader < o.RainStopAt)) rain = (float)Math.Min(0.4, 0.12 + (leader - o.RainAt) * 0.3);
        }

        var highest = t < yellowUntil ? FlagColour.Yellow : FlagColour.Green;
        if (o.FlagScript)
        {
            if (t is >= 150 and < 165) highest = FlagColour.DoubleYellow;
            if (t is >= 330 and < 345) highest = FlagColour.Red;
            if (t is >= 420 and < 424) highest = FlagColour.Blue;
        }
        bool timed = o.TimedMinutes > 0;
        return new TelemetryData
        {
            GameState = GameState.IngamePlaying,
            SessionState = session,
            RaceState = me.State,
            TrackName = "Hockenheim",
            TrackVariation = "GP",
            CarName = "Panoz Esperante GTR-1",
            CarClass = me.Class,
            TrackLength = track.Length,
            Position = order.IndexOf(me) + 1,
            NumParticipants = cars.Count,
            CurrentLap = me.LapsCompleted + 1,
            LapsCompleted = me.LapsCompleted,
            LapDistance = track.LapDistance(me.Dist),
            LapInvalidated = me.OffThisLap,
            LastLapTime = me.LastLap,
            BestLapTime = me.BestLap,
            Speed = me.Speed,
            CarFlags = (uint)CarFlags.EngineActive,
            PitMode = me.Pit,
            HighestFlag = highest,
            RainDensity = rain,
            TrackTemp = o.Name == "nofield" ? 44 : 28, AmbientTemp = 21,
            LapsInEvent = isRace && !timed ? (uint)laps : 0,
            SessionDuration = timed ? o.TimedMinutes * 60 : isRace ? 0 : o.Minutes * 60,
            SessionTimeRemaining = timed ? (float)Math.Max(0, o.TimedMinutes * 60 - (t - startAt)) : 0,
            LastCollisionIndex = collisionWith,
            LastCollisionMagnitude = collision,
            Participants = o.NoField ? Array.Empty<ParticipantData>() : parts,
            PlayerName = o.NoField ? "" : o.Player,
        };
    }
}

sealed class SimTrack
{
    public float Length => 4600f;
    private const float VMax = 78f;
    private readonly (float At, float Depth, float Width, string Name)[] _corners =
    {
        (350, 0.62f, 60, "Turn 1"), (900, 0.35f, 70, "Turn 2"), (1500, 0.55f, 50, "Turn 3"),
        (2300, 0.25f, 90, "Turn 4"), (2900, 0.62f, 45, "the hairpin"), (3600, 0.4f, 70, "Turn 6"),
        (4200, 0.3f, 80, "Turn 7"),
    };

    public float ReferenceLap { get; }

    public SimTrack()
    {
        double s = 0;
        for (float d = 0; d < Length; d += 1) s += 1.0 / Speed(d);
        ReferenceLap = (float)s;
    }

    public float LapDistance(double dist)
    {
        double d = dist % Length;
        return (float)(d < 0 ? d + Length : d);
    }

    private float Apart(float a, float b)
    {
        float d = Math.Abs(a - b);
        return Math.Min(d, Length - d);
    }

    public float Speed(float d)
    {
        float f = 1;
        foreach (var c in _corners)
        {
            float x = Apart(d, c.At) / c.Width;
            f -= c.Depth * MathF.Exp(-x * x);
        }
        return VMax * Math.Clamp(f, 0.3f, 1f);
    }

    public string CornerAt(float d)
    {
        foreach (var c in _corners)
            if (Apart(d, c.At) < c.Width * 1.3f) return c.Name;
        return "";
    }
}

sealed class SimCar
{
    public string Name = "";
    public string Class = "GT1";
    public bool IsPlayer;
    public float Pace = 1;
    public float LapNoise = 1;
    public int Grid;
    public double Dist;
    public float Speed;
    public int LapsCompleted;
    public double LapStart;
    public float LastLap, BestLap;
    public RaceState State = RaceState.NotStarted;
    public int FinishOrder;
    public PitMode Pit = PitMode.None;
    public int PitLap;
    public bool Pitted;
    public double PitTimer;
    public bool Spun;
    public double SpinTimer;
    public double DropTimer;
    public float DropTo = 1f;
    public double PassingUntil;
    public bool OffThisLap;
    public double ReleaseAt;
}

// ═══════════════════════════════════════════════════════════════
// A long timed race, as tools/commentary-sim's EnduranceChecks: the narrative and the story
// ═══════════════════════════════════════════════════════════════

static class Endurance
{
    public static void Run(string outDir)
    {
        var o = new Options("endurance") { Seed = 7, Ai = true };
        double seconds = 0;
        var epoch = new DateTime(2026, 10, 25, 0, 0, 0, DateTimeKind.Utc);
        var rec = new Rec(epoch, () => seconds);
        rec.Frames = new FrameWriter(1.0, 0, 0);   // race:
        rec.Config(o, 1.0, 2, replay: true, corners: false);
        var air = new GenAir(() => seconds, rec, 2, false);
        var tracker = new ParticipantTracker { Clock = () => epoch.AddSeconds(seconds) };
        var commentary = new RaceCommentary(Rec.Lines(o.Seed), air, o.Seed) { Clock = () => epoch.AddSeconds(seconds), ReplayViewing = true };
        rec.Tracker = tracker;
        rec.Commentary = commentary;
        rec.Subscribe();
        commentary.Attach(tracker);
        rec.StartTracker(5000, true);
        var ai = new FakeAi(rec, () => seconds, commentary);

        const int count = 10;
        TelemetryData Frame()
        {
            // The order: as they run, but the second car is sixth of its class for a while and comes back
            var order = Enumerable.Range(0, count).ToList();
            if (seconds is >= 600 and < 1100) { order.Remove(1); order.Insert(5, 1); }
            if (seconds is >= 1100 and < 1130) { order.Remove(1); order.Insert(3, 1); }
            var participants = Enumerable.Range(0, count).Select(i =>
            {
                double speed = 50 * (1 - i * 0.002);
                double distance = Math.Max(0, seconds * speed - i * 300);
                float lap = (float)(5000 / speed);
                bool pit = i == 3 && seconds is >= 1500 and < 1540;
                return new ParticipantData
                {
                    IsActive = true, Name = "Driver " + (char)('A' + i), CarClass = i < 6 ? "GT3" : "GT4",
                    RacePosition = order.IndexOf(i) + 1, LapsCompleted = (int)(distance / 5000), CurrentLap = (int)(distance / 5000) + 1,
                    CurrentLapDistance = (float)(distance % 5000), Speed = (float)speed, RaceState = RaceState.Racing,
                    PitMode = pit ? PitMode.InPit : PitMode.None,
                    LastLapTime = distance > 5000 ? lap : 0, FastestLapTime = distance > 5000 ? lap : 0,
                };
            }).ToArray();
            return new TelemetryData
            {
                GameState = GameState.IngameReplay, SessionState = SessionState.Race, RaceState = RaceState.Racing,
                ViewingOtherCar = true, TrackName = "Spa", TrackLength = 5000,
                SessionDuration = 7200, SessionTimeRemaining = (float)(7200 - 2400 - seconds),
                TrackTemp = seconds < 3000 ? 32 : 25, AmbientTemp = 19,
                RainDensity = seconds is >= 2000 and < 2600 ? 0.3f : 0,
                Participants = participants,
            };
        }
        rec.StartSession(Frame(), "Automobilista 2", true, RaceCommentary.WatchIntro.Live);
        for (seconds = 0; seconds < 4700; seconds++)
        {
            var t = Frame();
            rec.Tel(t);
            rec.TrackerUpdate(t);
            ai.Complete();
            rec.Observe(t);
            rec.SpeakNext();
            rec.Advance();
        }
        rec.End("Driver A", "Driver C", 100.2f);
        rec.Save(outDir, o.Name);
    }
}
