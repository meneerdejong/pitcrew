using System.Globalization;
using System.Text;
using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Strategy;

namespace PitCrewSharp.Services.Ai;

/// <summary>
/// Layer 2 of the AI coaching (Docs/PLAN-AI-COACHING.md part 5): in a calm moment on track a coach's AI says one short line.
/// The rules pick the moment and give the facts, the AI only words them:
///  - Jack, after a lap with something to change: the one thing to change on the next lap (<see cref="OnLap"/>);
///  - Carlo, after a strategy call (a stop, fuel): why, from his race engineer's numbers (<see cref="OnStrategyCall"/>);
///  - Fred and Ed fill the commentary's quiet spells with a line about the race (RaceCommentary.AiColour, with
///    <see cref="ColourQuestion"/>): that goes through the commentary's own air, not through here.
/// The AI is asked right away, without tools (one fast request), so the line is ready by the time a calm moment comes.
/// It is spoken only when the engine says it's calm for as long as the line takes to say (no other coach talking, no
/// countdown cue window, no spotter call, no car close ahead, a straight long enough to finish before the next braking
/// zone), at least <see cref="MinSecondsBetweenLines"/> after the last AI line; not ready, or no such moment within
/// <see cref="MaxAge"/>: dropped, never said late. Each coach has its own limits.
/// Off unless the driver switches it on in the AI tab (it speaks while driving, and live data goes to the provider).
/// </summary>
public sealed class CalmMoments
{
    /// <summary>One corner of the lap just driven, against the driver's best pass there (CornerCoach).</summary>
    /// <param name="Differs">What Jack's diagnosis found different, ready to read: "apex_slow 8.6 km/h (best 120.9)".</param>
    public sealed record CornerLoss(int Corner, string? Name, float LostS, IReadOnlyList<string> Differs);

    /// <param name="BestLap">The session's best valid lap before this one; 0 for none yet.</param>
    /// <param name="PreviousLap">The lap before; 0 for none.</param>
    /// <param name="Offs">The lap had an off or a big moment.</param>
    /// <param name="Corners">The corners where this lap lost most against the best pass, worst first (at most two).</param>
    /// <param name="FocusCorner">The corner Jack works on now, if any.</param>
    public sealed record LapFacts(int Lap, float LapTime, bool Valid, float BestLap, float PreviousLap, bool Offs,
        IReadOnlyList<CornerLoss> Corners, int? FocusCorner);

    /// <summary>Carlo's numbers when he made a call (RaceEngineer's StrategySnapshot); 0 or null where he has none.</summary>
    /// <param name="Lap">Laps completed (the engine's count: spacing and a new session); the question says the lap being driven.</param>
    /// <param name="Call">What Carlo just said, as he said it.</param>
    /// <param name="Stops">The planned stops, ready to read: "in at the end of lap 14, add 12.5 l, for fuel".</param>
    /// <param name="ShortWithoutStop">Litres short of the flag (with the margin) without a stop: the "save 2.8 a lap or box" calls.</param>
    public sealed record StrategyFacts(int Lap, string Call, bool RaceStarted, float FuelNow, float LitresPerLap, float LapsToGo,
        float LitresToFinish, float? MarginAtFlag, float SavePerLap, IReadOnlyList<string> Stops, float PitLoss, float ShortWithoutStop = 0);

    /// <summary>One car in the race, for Fred and Ed (ParticipantTracker): its place, name and gap to the car ahead.</summary>
    /// <param name="ClassPosition">The place in its class in a multiclass race; 0 otherwise.</param>
    public sealed record RaceCar(int Position, int ClassPosition, string Name, string? CarClass, float? GapAheadS, bool InPit,
        int PitStops, bool IsPlayer)
    {
        public int CompletedLaps { get; init; }
        public float? RecentPaceSeconds { get; init; }
    }

    /// <param name="LeaderLap">The lap the leader is on; <paramref name="TotalLaps"/> 0 when the race runs on time or isn't known.</param>
    /// <param name="Cars">The leaders and the cars around the player, in order.</param>
    public sealed record RaceFacts(string Track, int LeaderLap, int TotalLaps, int FieldSize, string Player, IReadOnlyList<RaceCar> Cars)
    {
        public bool Replay { get; init; }
        public double? ElapsedSeconds { get; init; }
        public double? RemainingSeconds { get; init; }
        public float? RainDensity { get; init; }
        public float? TrackTemperature { get; init; }
        public IReadOnlyList<string> RecentEvents { get; init; } = Array.Empty<string>();
        public IReadOnlyList<string> RecentCommentary { get; init; } = Array.Empty<string>();
        public IReadOnlyList<string> Background { get; init; } = Array.Empty<string>();
        public string Angle { get; init; } = "";
    }

    /// <summary>One line to say: who says it and what.</summary>
    public sealed record Line(string Coach, string Text);

    /// <summary>A question for the AI: the coach, the question, and the facts it was made from (for the fakes in the tests).</summary>
    public sealed record Request(string Coach, string Question, LapFacts? Lap = null, StrategyFacts? Strategy = null);

    /// <summary>Jack: at most one line every this many laps, and this many a session.</summary>
    public const int LapsBetweenLines = 2;
    public const int MaxLinesPerSession = 15;
    /// <summary>Carlo: at most one explanation every this many laps, and this many a session.</summary>
    public const int CarloLapsBetween = 3;
    public const int CarloMaxPerSession = 6;
    /// <summary>Between two AI lines, whoever says them: the coaches don't take turns at the microphone.</summary>
    public const double MinSecondsBetweenLines = 25;
    /// <summary>A line older than this is about something else by now.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(40);

    private readonly Func<Request, CancellationToken, Task<string?>> _ask;
    private readonly Func<DateTime> _clock;
    private readonly object _lock = new();
    private CancellationTokenSource _session = new();

    private sealed class Pending
    {
        public string Coach = "";
        public int Lap;
        public DateTime AskedAt;
        public string? Text;
        public bool Ready;
    }

    /// <summary>At most one line waiting per coach.</summary>
    private readonly Dictionary<string, Pending> _pending = new();
    private readonly Dictionary<string, int> _lastAskedLap = new();
    private readonly Dictionary<string, int> _spokenBy = new();
    private DateTime _lastSpokenAt = DateTime.MinValue;
    private int _sessionLap;

    /// <param name="ask">The AI: the question in, the line out (null when it failed or the number guard left nothing).</param>
    /// <param name="clock">The engine's speech clock (a replay's own time in the sims).</param>
    public CalmMoments(Func<Request, CancellationToken, Task<string?>> ask, Func<DateTime>? clock = null)
    {
        _ask = ask;
        _clock = clock ?? (() => DateTime.Now);
    }

    /// <summary>What happened, for sync.log and the tests: asked, answered after, spoken after, dropped and why.</summary>
    public event Action<string>? Log;

    /// <summary>Lines spoken this session, every coach.</summary>
    public int Spoken { get { lock (_lock) return _spokenBy.Values.Sum(); } }

    public int SpokenBy(string coach) { lock (_lock) return _spokenBy.GetValueOrDefault(coach); }

    /// <summary>Jack, at the lap line: asks when the lap has something to change and his limits allow.</summary>
    public void OnLap(LapFacts facts)
    {
        if (!WorthSaying(facts)) return;
        Ask(new Request("Jack", Question(facts), Lap: facts), facts.Lap, LapsBetweenLines, MaxLinesPerSession, Summary(facts));
    }

    /// <summary>Carlo, right after he said a strategy call: asks for the why when his limits allow.</summary>
    public void OnStrategyCall(StrategyFacts facts)
    {
        if (!Explains(facts))
        {
            Log?.Invoke($"Carlo, lap {facts.Lap}: not asked, his plan doesn't hold the numbers of the call ({facts.Call})");
            return;
        }
        Ask(new Request("Carlo", CarloQuestion(facts), Strategy: facts), facts.Lap, CarloLapsBetween, CarloMaxPerSession, facts.Call);
    }

    private const string CarloNumbers = "YOUR NUMBERS:";

    /// <summary>
    /// Whether Carlo's numbers can explain his call: a plan with a fuel use per lap, and every number of the call in it. Right
    /// after a stop the call has the new plan ("next stop at the end of lap 12") while the published one still says lap 6 until
    /// the lap ends (carlo-sim 401 --calm): the why would contradict the call, so it isn't asked.
    /// </summary>
    public static bool Explains(StrategyFacts f)
    {
        if (f.LitresPerLap <= 0) return false;
        var question = CarloQuestion(f);
        var numbers = question[question.IndexOf(CarloNumbers, StringComparison.Ordinal)..];
        return new NumberGuard(new[] { numbers }).Unbacked(f.Call).Count == 0;
    }

    private void Ask(Request request, int lap, int lapsBetween, int maxPerSession, string summary)
    {
        string coach = request.Coach;
        Task<string?> task;
        Pending pending;
        lock (_lock)
        {
            // Lap numbers going back: a new session
            if (lap < _sessionLap - 1) ResetLocked();
            _sessionLap = Math.Max(_sessionLap, lap);
            if (_spokenBy.GetValueOrDefault(coach) >= maxPerSession) return;
            if (_lastAskedLap.TryGetValue(coach, out int last) && lap - last < lapsBetween) return;
            if (_pending.TryGetValue(coach, out var waiting) && !waiting.Ready) return;   // his last question is still out
            _lastAskedLap[coach] = lap;
            pending = _pending[coach] = new Pending { Coach = coach, Lap = lap, AskedAt = _clock() };
            Log?.Invoke($"{coach}, lap {lap}: asked ({summary})");
            task = SafeAsk(request, lap, _session.Token);
        }
        // A finished task (a fake in the tests) is taken at once, so a replay sees it when it happens, as it would live
        if (task.IsCompleted) Answer(pending, task);
        else task.ContinueWith(t => Answer(pending, t), TaskScheduler.Default);
    }

    private async Task<string?> SafeAsk(Request request, int lap, CancellationToken ct)
    {
        try { return await _ask(request, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log?.Invoke($"{request.Coach}, lap {lap}: the AI failed: {ex.Message}");
            return null;
        }
    }

    private void Answer(Pending pending, Task<string?> task)
    {
        lock (_lock)
        {
            if (!_pending.TryGetValue(pending.Coach, out var current) || !ReferenceEquals(current, pending)) return;
            pending.Text = task.IsCompletedSuccessfully ? task.Result?.Trim() : null;
            pending.Ready = true;
            Log?.Invoke($"{pending.Coach}, lap {pending.Lap}: answered after {(_clock() - pending.AskedAt).TotalSeconds:0.0} s"
                        + (string.IsNullOrEmpty(pending.Text) ? ", nothing to say" : ""));
        }
    }

    /// <summary>
    /// Every frame: the line to say now, or null. <paramref name="calmFor"/> answers whether nothing else needs the air
    /// for that many seconds (the time the line takes to say) and that coach may speak. The oldest ready line goes first.
    /// </summary>
    public Line? Take(Func<string, double, bool> calmFor)
    {
        lock (_lock)
        {
            var now = _clock();
            foreach (var p in _pending.Values.ToList())
            {
                if ((now - p.AskedAt).TotalSeconds > MaxAge.TotalSeconds)
                {
                    Log?.Invoke($"{p.Coach}, lap {p.Lap}: dropped, {(p.Ready ? "no calm moment" : "no answer")} within {MaxAge.TotalSeconds:0} s");
                    _pending.Remove(p.Coach);
                }
                else if (p.Ready && string.IsNullOrEmpty(p.Text)) _pending.Remove(p.Coach);
            }
            if ((now - _lastSpokenAt).TotalSeconds < MinSecondsBetweenLines) return null;
            // A coach who can't speak now (asked to be quiet) doesn't hold up the other's line
            var next = _pending.Values.Where(p => p.Ready).OrderBy(p => p.AskedAt)
                .FirstOrDefault(p => calmFor(p.Coach, SpeakSeconds(p.Text!)));
            if (next == null) return null;
            _pending.Remove(next.Coach);
            _spokenBy[next.Coach] = _spokenBy.GetValueOrDefault(next.Coach) + 1;
            _lastSpokenAt = now;
            Log?.Invoke($"{next.Coach}, lap {next.Lap}: spoken {(now - next.AskedAt).TotalSeconds:0.0} s after it was asked: {next.Text}");
            return new Line(next.Coach, next.Text!);
        }
    }

    /// <summary>Forget the session: the questions out are cancelled, the limits start again.</summary>
    public void Reset()
    {
        lock (_lock) ResetLocked();
    }

    private void ResetLocked()
    {
        _session.Cancel();
        _session = new CancellationTokenSource();
        _pending.Clear();
        _lastAskedLap.Clear();
        _spokenBy.Clear();
        _lastSpokenAt = DateTime.MinValue;
        _sessionLap = 0;
    }

    /// <summary>How long a line takes to say: about 2.7 words a second, and a second to start.</summary>
    public static double SpeakSeconds(string text) =>
        1.0 + text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length / 2.7;

    /// <summary>
    /// A lap with something to change: an off, a corner that lost a tenth against the best pass, or a lap three tenths off
    /// the best. A lap close to the best everywhere gets nothing: Jack's rules have the praise.
    /// </summary>
    public static bool WorthSaying(LapFacts f) =>
        f.Offs || f.Corners.Any(c => c.LostS >= 0.1f) || (f.BestLap > 0 && f.LapTime - f.BestLap >= 0.3f);

    private const string NumbersRule = "only numbers from the facts below";

    /// <summary>Jack's question: the instruction (English, like PitCrew's other rules) and the lap's facts.</summary>
    public static string Question(LapFacts f)
    {
        var sb = new StringBuilder();
        sb.AppendLine("CALM MOMENT ON TRACK: the driver is on a straight right now, between corners. Say the one thing to change "
                      + "on the next lap, in one or two short spoken sentences (about 12 words), as you would on the radio. "
                      + $"No greeting, no list, no lap time read out; {NumbersRule}, corners by their number.");
        sb.AppendLine();
        sb.AppendLine("FACTS OF THE LAP JUST DRIVEN:");
        sb.Append(CultureInfo.InvariantCulture, $"lap {f.Lap}: {LapTime(f.LapTime)}{(f.Valid ? "" : " (not valid)")}");
        if (f.BestLap > 0) sb.Append(CultureInfo.InvariantCulture, $", {Signed(f.LapTime - f.BestLap)} s against the best ({LapTime(f.BestLap)})");
        if (f.PreviousLap > 0) sb.Append(CultureInfo.InvariantCulture, $", previous lap {LapTime(f.PreviousLap)}");
        sb.AppendLine(".");
        if (f.Offs) sb.AppendLine("The lap had an off or a big moment.");
        foreach (var c in f.Corners)
            sb.AppendLine(CultureInfo.InvariantCulture, $"Corner {c.Corner}{(c.Name is { Length: > 0 } n ? $" ({n})" : "")}: "
                + $"{c.LostS:0.00} s lost against the best pass{(c.Differs.Count > 0 ? "; differs: " + string.Join(", ", c.Differs) : "")}.");
        if (f.FocusCorner is int focus) sb.AppendLine(CultureInfo.InvariantCulture, $"Jack's current focus: corner {focus}.");
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Carlo's question: why the call he just made, from his numbers. The call itself is not repeated: he said it already.
    /// </summary>
    public static string CarloQuestion(StrategyFacts f)
    {
        var sb = new StringBuilder();
        sb.AppendLine("CALM MOMENT ON TRACK: the driver is on a straight right now. You just told them on the radio: \"" + f.Call + "\". "
                      + "In one or two short spoken sentences (about 12 words), say why, from your numbers below. Don't repeat the "
                      + $"call itself, no greeting; {NumbersRule}.");
        sb.AppendLine();
        sb.AppendLine(CarloNumbers);
        // The lap being driven, numbered as the game shows it and as Carlo's calls say it ("box at the end of lap 14")
        var parts = new List<string> { f.RaceStarted ? $"driving lap {f.Lap + 1}" : "before the race (the plan is for the race ahead)" };
        if (f.FuelNow > 0) parts.Add(F($"fuel now {f.FuelNow:0.0} l"));
        if (f.LitresPerLap > 0) parts.Add(F($"{f.LitresPerLap:0.00} l per lap"));
        if (f.FuelNow > 0 && f.LitresPerLap > 0) parts.Add(F($"{f.FuelNow / f.LitresPerLap:0.0} laps of fuel"));
        if (f.LapsToGo > 0) parts.Add(F($"{f.LapsToGo:0.0} laps to go"));
        if (f.LitresToFinish > 0) parts.Add(F($"{f.LitresToFinish:0.0} l needed to the flag"));
        if (f.MarginAtFlag is float margin) parts.Add(F($"margin at the flag {margin:0.0} l"));
        if (f.SavePerLap > 0) parts.Add(F($"save {f.SavePerLap:0.00} l per lap"));
        if (f.ShortWithoutStop > 0) parts.Add(F($"without a stop {f.ShortWithoutStop:0.0} l short"));
        if (f.PitLoss > 0) parts.Add(F($"a stop costs {f.PitLoss:0} s"));
        sb.AppendLine(string.Join("; ", parts) + ".");
        foreach (var stop in f.Stops) sb.AppendLine("Planned stop: " + stop + ".");
        return sb.ToString().TrimEnd();
    }

    /// <summary>Carlo's numbers from his latest plan (RaceEngineer.LatestSnapshot) when he said <paramref name="said"/>.</summary>
    public static StrategyFacts Facts(StrategySnapshot s, int lap, string said)
    {
        var plan = s.Result;
        var stops = plan?.Stops.Select(p => F($"in at the end of lap {p.Lap}, add {p.FuelToAdd:0.0} l{(p.ChangeTyres ? ", new tyres" : "")}, for {p.Reason.ToString().ToLowerInvariant()}"))
            .ToList() ?? new List<string>();
        return new StrategyFacts(lap, said, plan?.PreRace != true, s.FuelNow, s.LitresPerLap, plan?.LapsToGo ?? 0,
            plan?.LitresToFinish ?? 0, plan?.MarginAtFlag, plan?.FuelSavePerLap ?? 0, stops, s.PitLoss, plan?.LitresShortWithoutStop ?? 0);
    }

    /// <summary>
    /// Fred's or Ed's question for a quiet spell in the race: a line about the race from the field. They commentate the race
    /// and its drivers; the player is one of them, in the third person, never spoken to and never coached (the owner).
    /// </summary>
    public static string ColourQuestion(RaceFacts f, string persona)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"QUIET SPELL IN THE RACE: you are {persona} in the commentary booth. "
                      + "In two connected spoken sentences (about 35 words), tell the viewers something about the race from the facts "
                      + $"below: a gap closing, a battle, the leader, the pit stops. You commentate the race and all its drivers; {f.Player} "
                      + $"is one of them: speak of {f.Player} in the third person, never to them, and never give advice. No greeting; "
                      + $"{NumbersRule}; names as given.");
        sb.AppendLine("Be lively, curious and specific: build anticipation around a real unresolved contest, then connect an observed "
            + "event to its consequence. Save the explosive delivery for decisive action; don't keep shouting. "
            + "Never invent driver intentions, tyre compounds or changes, fuel loads, mechanical causes, forecasts, "
            + "real-world driver biographies or circuit history. Describe possible explanations as possibilities. "
            + "Different pit counts do not prove an undercut, an overcut or a net lead. No catchphrases, sources or other presenters.");
        if (f.Replay) sb.AppendLine("REPLAY: report only what has been observed up to this frame. Never use knowledge of a later result or unseen earlier action.");
        if (f.Angle.Length > 0) sb.AppendLine("EDITORIAL ANGLE (use only if supported): " + f.Angle);
        sb.AppendLine();
        sb.AppendLine("THE RACE NOW:");
        sb.AppendLine(f.TotalLaps > 0 ? F($"{f.Track}, the leader on lap {f.LeaderLap} of {f.TotalLaps}, {f.FieldSize} cars.")
                                      : F($"{f.Track}, the leader on lap {f.LeaderLap}, {f.FieldSize} cars."));
        if (f.ElapsedSeconds is double elapsed) sb.AppendLine(F($"Race clock: {elapsed:0} seconds elapsed."));
        if (f.RemainingSeconds is double remaining) sb.AppendLine(F($"Race clock: {remaining:0} seconds remaining; a finishing lap may follow."));
        if (f.RainDensity is float rain) sb.AppendLine(F($"Measured rain density {rain:0.00} (0 dry, 1 maximum); this is not a forecast."));
        if (f.TrackTemperature is float temp) sb.AppendLine(F($"Measured track temperature {temp:0} C."));
        foreach (var c in f.Cars)
            sb.AppendLine(F($"P{c.Position} {c.Name}{(c.IsPlayer ? " (the player)" : "")}")
                + (c.CarClass is { Length: > 0 } cls ? (c.ClassPosition > 0 ? F($", P{c.ClassPosition} in {cls}") : $", {cls}") : "")
                + (c.GapAheadS is float gap ? F($", {gap:0.0} s behind the car ahead") : "")
                + (c.InPit ? ", in the pits" : "") + (c.PitStops > 0 ? F($", {c.PitStops} stop{(c.PitStops > 1 ? "s" : "")}") : "")
                + (c.CompletedLaps > 0 ? F($", {c.CompletedLaps} completed laps") : "")
                + (c.RecentPaceSeconds is float pace ? F($", observed recent pace {pace:0.00} s/lap") : "") + ".");
        if (f.RecentEvents.Count > 0)
        {
            sb.AppendLine("EARLIER OBSERVED EVENTS (past observations, not necessarily the current order):");
            foreach (var fact in f.RecentEvents.TakeLast(12)) sb.AppendLine(fact);
        }
        if (f.Background.Count > 0)
        {
            sb.AppendLine("SUPPLIED CIRCUIT BACKGROUND (the only historical claims you may use):");
            foreach (var fact in f.Background.Take(4)) sb.AppendLine(fact);
        }
        if (f.RecentCommentary.Count > 0)
        {
            sb.AppendLine("RECENTLY SAID (avoid repeating these lines or the same angle without a new development):");
            foreach (var line in f.RecentCommentary.TakeLast(6)) sb.AppendLine(line);
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>What a finding of Jack's diagnosis says, ready for the question: "apex_slow 8.6 km/h (best 120.9)".</summary>
    public static string Describe(CornerFinding f)
    {
        string unit = f.Kind switch
        {
            FindingKind.BrakeTooSoft or FindingKind.BrakeTooHard => "% brake pedal",
            FindingKind.BrakeWhileTurning => "% steering lock",
            FindingKind.LiftInFlat or FindingKind.LiftTooMuch => "% throttle",
            FindingKind.ApexSlow or FindingKind.ApexFast or FindingKind.ExitSlow => "km/h",
            FindingKind.Gear => "gear",
            _ => "m",
        };
        var name = string.Concat(f.Kind.ToString().Select((ch, i) => i > 0 && char.IsUpper(ch) ? "_" + char.ToLowerInvariant(ch) : char.ToLowerInvariant(ch).ToString()));
        var text = F($"{name} {f.Value:0.#} {unit}");
        return f.Reference != 0 ? F($"{text} (best {f.Reference:0.#})") : text;
    }

    private static string Summary(LapFacts f) =>
        F($"{f.LapTime:0.000}{(f.Offs ? ", off" : "")}{(f.Corners.Count > 0 ? ", " + string.Join(" ", f.Corners.Select(c => F($"T{c.Corner} {c.LostS:0.00}"))) : "")}");

    private static string F(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);

    private static string Signed(float v) => F($"{(v >= 0 ? "+" : "")}{v:0.000}");

    private static string LapTime(float s)
    {
        int m = (int)(s / 60);
        return m > 0 ? F($"{m}:{s - m * 60:00.000}") : s.ToString("0.000", CultureInfo.InvariantCulture);
    }
}
