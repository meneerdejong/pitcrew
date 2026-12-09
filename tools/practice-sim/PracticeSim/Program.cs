// Drives the real CoachingEngine with made-up laps and checks what Jack and Carlo say about the way a session is practised
// (CoachingEngine.Practice, Docs/research/driving-coaching.md §10.5-10.7). The recordings in the local database cannot show
// these: they hold no spin flag and no race finish.
//
//   PracticeSim [--verbose]   every spoken line, not only the checks
using System.Globalization;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

bool verbose = args.Contains("--verbose");
int failed = 0, passed = 0;
void Check(bool ok, string what)
{
    if (ok) passed++; else failed++;
    Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  {what}");
}

// ── 1. Practice with spins: the 90% stint, Carlo's calmer car, then race-ready ──
Console.WriteLine("== Practice: three spins in three laps, then clean laps");
{
    var run = new Run(SessionState.Practice, verbose);
    run.Engine.SetPracticeContext(null, Array.Empty<float>());
    run.Lap(90.5f, spinAt: 0.4f);
    run.Lap(91.8f, spinAt: 0.5f);
    // Said on the next lap, after the off itself has been named (CoachingEngine.Practice, since 17 October)
    run.Lap(92.0f, spinAt: 0.3f);
    Check(run.Said("ninety percent"), "two spins within three laps: Jack asks for three laps at ninety percent");
    Check(run.SaidBy("Carlo", "calmer car", "more forgiving"), "three spins in practice: Carlo suggests a calmer car");
    Check(run.Count("ninety percent") == 1, "the 90% stint is asked once, not after every spin");
    for (int i = 0; i < 3; i++) run.Lap(90.6f + i * 0.1f);
    Check(run.Said("rhythm back", "build the pace back"), "three clean laps after the 90% stint: build the pace back up");
    Check(!run.Said("Five clean laps", "five clean laps"), "three clean laps are not yet race-ready");
    for (int i = 0; i < 2; i++) run.Lap(90.4f);
    Check(run.Said("Five clean laps", "five clean laps"), "five clean laps in a row: Jack says it is time for a race");
    Check(!run.Said("ownership", "What could you have done"), "no ownership prompt in practice");
}

// ── 2. A plateau: three sessions at the same pace, consistent laps, no spins → a sharper car ──
Console.WriteLine("== Practice: lap times flat for three sessions, consistent laps");
{
    var run = new Run(SessionState.Practice, verbose);
    run.Engine.SetPracticeContext(null, new[] { 90.10f, 90.25f, 90.05f });
    for (int i = 0; i < 7; i++) run.Lap(90.3f + (i % 3) * 0.1f);
    Check(!run.SaidBy("Carlo", "sharper car"), "not before eight valid laps");
    run.Lap(90.35f);
    Check(run.SaidBy("Carlo", "sharper car"), "eight consistent laps at the old pace: Carlo suggests a sharper car for one session");
}
{
    var run = new Run(SessionState.Practice, verbose);
    run.Engine.SetPracticeContext(null, new[] { 91.5f, 91.4f, 91.6f });
    for (int i = 0; i < 9; i++) run.Lap(90.3f + (i % 3) * 0.1f);
    Check(!run.SaidBy("Carlo", "sharper car"), "a second quicker than the last sessions: still improving, no sharper car");
}
{
    var run = new Run(SessionState.Practice, verbose);
    run.Engine.SetPracticeContext(null, new[] { 90.10f, 90.25f, 90.05f });
    for (int i = 0; i < 9; i++) run.Lap(i % 2 == 0 ? 90.3f : 91.6f);
    Check(!run.SaidBy("Carlo", "sharper car"), "laps 1.3 s apart: not consistent yet, no sharper car");
}

// ── 3. A race with a spin: the ownership prompt after the flag ──
Console.WriteLine("== Race: a spin on lap 3, then the flag");
{
    var run = new Run(SessionState.Race, verbose);
    run.Lap(92.0f);
    run.Lap(92.1f);
    run.Lap(95.5f, spinAt: 0.6f);
    run.Lap(92.0f);
    Check(!run.Said("lap 3"), "nothing about it during the race");
    run.Finish(10);
    Check(!run.Said("lap 3"), "not straight after the flag (Fred and Ed first)");
    run.Finish(15);
    Check(run.Said("lap 3"), "twenty seconds after the flag: Jack points at lap 3 in the replay");
    Check(run.Count("lap 3") == 1, "and only once");
    Check(!run.SaidBy("Carlo", "calmer car", "more forgiving"), "no setup advice for spins in a race");
}
{
    var run = new Run(SessionState.Race, verbose);
    for (int i = 0; i < 4; i++) run.Lap(92.0f);
    run.Finish(30);
    Check(!run.Said("replay"), "a clean race: no ownership prompt");
}

// ── 4. Passing traffic: held up means following at its speed, not just being in range (LMU Monza, 23 October) ──
Console.WriteLine("== Traffic passes: catching, following, being let by");
{
    // The player at 70 m/s catches a car at 55 m/s from 100 m: in range for seconds, never held up
    var (held, yielded) = Pass(new[] { (0.0, 70f, 55f) }, startGap: 100f);
    Check(held < 2, $"catching a slower class car (Hypercar on a GT3): not held up ({held:F1} s)");
    // Following at 55 m/s, 25 m behind, for 12 s; then 62 m/s past
    (held, yielded) = Pass(new[] { (0.0, 55f, 55f), (12.0, 62f, 55f) }, startGap: 25f);
    Check(held > 9 && !yielded, $"12 s following at its speed, then past: held up ({held:F1} s)");
    // Following for 12 s, then it slows to 35 m/s while the player keeps 55: it let the player by
    (held, yielded) = Pass(new[] { (0.0, 55f, 55f), (12.0, 55f, 35f) }, startGap: 25f);
    Check(yielded && held == 0, "it slowed down to let you by: not your pass, no praise");
}

(double Held, bool Yielded) Pass((double From, float Me, float Car)[] plan, float startGap)
{
    var watch = new PitCrewSharp.Core.Coaching.TrafficPassWatch();
    var rng = new Random(3);
    float length = 5000f, me = 1000f, car = 1000f + startGap;
    for (double now = 0; now < 60; now += 0.05)
    {
        var (_, vMe, vCar) = plan.Last(p => p.From <= now);
        me += vMe * 0.05f;
        car += vCar * 0.05f;
        float noise() => (float)((rng.NextDouble() - 0.5) * 0.6);
        var t = new TelemetryData
        {
            TrackLength = length, LapDistance = me % length + noise(), Speed = vMe, PlayerName = "Me", Position = 2,
            Participants = new[]
            {
                new ParticipantData { IsActive = true, Name = "Me", RacePosition = 2, CurrentLapDistance = me % length, Speed = vMe },
                new ParticipantData { IsActive = true, Name = "Other", RacePosition = 1, CurrentLapDistance = car % length + noise(), Speed = vCar },
            },
        };
        if (watch.Update(t, now, p => p.Name == "Me") != null) return (watch.LastHeldSeconds, watch.LastYielded);
    }
    return (-1, false);
}

Console.WriteLine();
Console.WriteLine($"{passed} passed, {failed} failed");
return failed == 0 ? 0 : 1;

/// <summary>One session through the engine at 10 Hz, on its own clock.</summary>
sealed class Run
{
    public readonly CoachingEngine Engine;
    private readonly List<(string Persona, string Text)> _said = new();
    private readonly SessionState _state;
    private readonly bool _verbose;
    private double _clock;
    private int _lap;
    private float _best;
    private const float Length = 4000f;
    private static readonly DateTime Epoch = new(2026, 10, 3, 12, 0, 0);

    public Run(SessionState state, bool verbose)
    {
        _state = state;
        _verbose = verbose;
        Engine = new CoachingEngine(new ResponseManager(), new TtsService()) { TtsEnabled = true };
        Engine.CornerClock = () => (float)_clock;
        Engine.SpeechClock = () => Epoch.AddSeconds(_clock);
        Engine.OnCoachMessage += (_, e) =>
        {
            _said.Add((e.Persona, e.Message));
            if (_verbose) Console.WriteLine($"     {_clock,6:F0}s [{e.Persona}] {e.Message}");
        };
        Engine.OnSessionStart(Frame(0, 0), "Automobilista 2");
    }

    private TelemetryData Frame(float distance, float speed, bool spinning = false, bool finished = false) => new()
    {
        GameState = GameState.IngamePlaying,
        SessionState = _state,
        RaceState = finished ? RaceState.Finished : RaceState.Racing,
        TrackName = "Test", TrackVariation = "Test", CarName = "Test car", TrackLength = Length,
        PlayerName = "Player", Position = 3, NumParticipants = 10,
        LapDistance = distance, Speed = speed, Throttle = spinning ? 0f : 0.8f,
        LapsCompleted = _lap, FuelLevel = 0.5f, PitMode = PitMode.None,
        CrashState = spinning ? (uint)CrashDamageState.Spinning : (uint)CrashDamageState.None,
    };

    /// <summary>A lap of <paramref name="time"/> seconds; with <paramref name="spinAt"/> a two-second spin there (a share of the lap).</summary>
    public void Lap(float time, float? spinAt = null)
    {
        int ticks = (int)(time * 10);
        for (int i = 0; i < ticks; i++)
        {
            _clock += 0.1;
            float share = (float)i / ticks;
            bool spin = spinAt is float s && share >= s && share < s + 20f / ticks;
            Engine.AnalyzeTelemetry(Frame(share * Length, spin ? 30f : 50f, spin));
        }
        _lap++;
        bool valid = spinAt == null;
        if (valid && (_best <= 0 || time < _best)) _best = time;
        Engine.OnLapCompleted(time, _best, _lap, valid);
    }

    /// <summary>Past the flag: <paramref name="seconds"/> of cool-down lap.</summary>
    public void Finish(double seconds)
    {
        for (int i = 0; i < seconds * 10; i++)
        {
            _clock += 0.1;
            Engine.AnalyzeTelemetry(Frame(100f + i, 40f, finished: true));
        }
    }

    public bool Said(params string[] any) =>
        _said.Any(s => any.Any(a => s.Text.Contains(a, StringComparison.OrdinalIgnoreCase)));

    public bool SaidBy(string persona, params string[] any) =>
        _said.Any(s => s.Persona == persona && any.Any(a => s.Text.Contains(a, StringComparison.OrdinalIgnoreCase)));

    public int Count(string text) => _said.Count(s => s.Text.Contains(text, StringComparison.OrdinalIgnoreCase));
}
