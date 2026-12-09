// The offline league on paper (the owner's idea of 22 October 2026): players race each other without being online together.
// Every player drives each round against the league's AI roster plus the other players as AI, built from profiles measured
// from their own laps and races. A player's points come from his own race only. Set against that: the same drives raced
// together ("live"), so whatever differs is the profiles' doing.
//
// The world is a stand-in for AMS2 (World). Lap time follows the skill on a line, with each driver's own scatter and
// mistakes. The grid comes from qualifying; a car that catches the one ahead has to pass it, with a chance that grows with
// how much faster it is and with its attacking against the other's defending, and a car that cannot get by is held up;
// a duel can end in contact. Everything in a profile is read against the AI, whose settings are known: pace against the
// AI's skill (PaceCalibration), attacking and defending against how the AI's duels go for their aggression and defending,
// starts against the AI's start reactions (DuelModel). Whatever the game does with those numbers, and however a duel looks
// from the laps, is then the same for the player as for the AI it is read against. A duel is seen as the app's AI lap log
// sees one (AiLapLog, table ai_duels): a lap started within PassCalibration.DuelGap behind another car at the line, passed
// if it ends the lap ahead; so what the log collects in real races can take the place of this world's guesses.
//
//   LeagueSim                    the checks, then the report
//   LeagueSim --checks           only the checks
//   LeagueSim --seasons 100      seasons per line of the report
//   LeagueSim --seed 1           another set of dice
//   LeagueSim --only close       only the report lines whose name holds this (and their indented "same" lines)
using System.Globalization;
using PitCrewSharp.Core.Championship;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

string? Arg(string name)
{
    int i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}
int seasons = int.Parse(Arg("--seasons") ?? "100");
int seed = int.Parse(Arg("--seed") ?? "1");
bool checksOnly = args.Contains("--checks");
string? only = Arg("--only");

int failed = 0, passed = 0;
void Check(bool ok, string what, string? detail = null)
{
    if (ok) passed++; else failed++;
    Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  {what}");
    if (!ok && detail != null) Console.WriteLine($"          {detail}");
}

Console.WriteLine("== Checks: pace");
{
    // The line through exact lap times gives the skill back
    var s = new Setup();
    var exact = Enumerable.Range(0, 8).Select(i => 0.3 + i * 0.05).Select(k => (k, World.Lap(s, k))).ToList();
    var line = PaceCalibration.Fit(exact)!;
    // In percent of the session's median lap, not of the 100 s base: -1.0 % of 100 s is -0.9975 % of 100.25 s
    double expected = s.Slope * World.BaseLap / line.Reference;
    Check(Math.Abs(line.Slope / 10 - expected) < 1e-6 && line.R2 > 0.999999
          && Math.Abs(line.SkillFor(World.Lap(s, 0.47))!.Value - 0.47) < 1e-6,
        $"the pace line through exact laps is {s.Slope:+0.0;-0.0} % per +0.1 skill and turns a lap time back into its skill",
        $"slope {line.Slope / 10:F4} for {expected:F4}, R² {line.R2:F6}");
}
{
    // Many laps against the AI: the profile finds the player
    var s = new Setup();
    var rng = new Random(seed);
    bool ok = true;
    string? worst = null;
    double mistakes = 0;
    var skills = new[] { 0.25, 0.43, 0.6, 0.78 };
    foreach (double skill in skills)
    {
        var h = new Human { Skill = skill, Spread = 0.4, Mistakes = 0.01 };
        for (int k = 0; k < 20; k++) League.Practice(s, h, 50, skill, rng);
        var p = Profiler.Estimate(h, new DuelModel())!;
        mistakes += p.Mistakes / skills.Length;
        bool good = Math.Abs(p.Skill - skill) < 0.01 && Math.Abs(p.Spread - 0.4) < 0.08;
        if (!good) worst ??= $"true {skill:F2} 0.40 % -> profile {p.Skill:F3} {p.Spread:F2} %";
        ok &= good;
    }
    Check(ok, "1000 laps against the AI: the profile finds the player's pace (within 0.01) and lap scatter", worst);
    // A mistake rate is slow to measure: 1000 laps at 1 % is ten mistakes, give or take three, so over four players
    Check(Math.Abs(mistakes - 0.01) < 0.004, "and over 4000 laps his mistakes per lap", $"{mistakes:F4} for 0.0100");
}
{
    // An AI built from a true profile drives like the player (on his own, nobody in the way)
    var s = new Setup();
    var rng = new Random(seed + 1);
    var h = new Human { Skill = 0.52, Spread = 0.5, Mistakes = 0.012, Start = 0.6 };
    var ghost = League.Ghost(s, Profile.True(h), 0);
    var me = League.Driving(h, 0);
    double mine = 0, its = 0;
    for (int i = 0; i < 2000; i++)
    {
        mine += World.SoloTime(World.DriveOf(s, me, rng));
        its += World.SoloTime(World.DriveOf(s, ghost, rng));
    }
    Check(Math.Abs(its / mine - 1) < 0.0005, "an AI built from a true profile takes as long over a race as the player",
        $"player {mine / 2000:F2} s, his AI {its / 2000:F2} s");
}
{
    // Without scatter, mistakes, retirements or racing, perfect profiles give the live standings exactly
    var s = new Setup
    {
        LapSpread = (0, 0), MistakeRate = (0, 0), DnfRate = 0, AiNoise = 0, StartNoise = 0, Racing = false, PerfectProfiles = true,
    };
    var rng = new Random(seed + 2);
    bool same = true;
    for (int i = 0; i < 20; i++)
    {
        var r = League.Season(s, rng);
        same &= r.PointsAlone.SequenceEqual(r.PointsLive);
    }
    Check(same, "no scatter, mistakes or racing, true profiles: every player's points alone are his points live");
}

Console.WriteLine("== Checks: racing");
{
    var s = new Setup { DnfRate = 0 };
    var rng = new Random(seed + 3);
    // Two cars, the second on the grid this much faster per lap: how often is it ahead at the flag, and was it ever held up?
    (double Ahead, double HeldLaps) Duel(double faster, double attack, double defend, int races = 600)
    {
        int ahead = 0, held = 0;
        for (int k = 0; k < races; k++)
        {
            var front = new Car { Pace = 0.5, Spread = 0.3, Defend = defend, Attack = 0.5, Start = 0.6, Player = 0 };
            // Pace in skill: a second a lap on a 100 s lap is 1 %, so 0.1 of skill at -1 % per 0.1
            var back = new Car
            {
                Pace = 0.5 + faster / (World.BaseLap / 100) / -s.Slope * 0.1, Spread = 0.3, Attack = attack, Defend = 0.5, Start = 0.6,
                Player = 1,
            };
            var drives = new[] { World.DriveOf(s, front, rng), World.DriveOf(s, back, rng) };
            drives[0].Quali = 0;
            drives[1].Quali = 1;   // the faster car starts behind
            drives[0].StartLoss = drives[1].StartLoss = 0;
            var r = World.Race(s, new[] { front, back }, drives, rng);
            if (r.Time[1] < r.Time[0]) ahead++;
            held += r.Laps[1].Count(l => l.Traffic);
        }
        return (ahead / (double)races, held / (double)races);
    }
    var clear = Duel(1.0, 0.5, 0.5);
    Check(clear.Ahead > 0.95 && clear.HeldLaps > 0.1,
        "a car a second a lap faster gets by (and is held up for a while first)",
        $"ahead {clear.Ahead:P0}, held {clear.HeldLaps:F2} laps a race");
    var strong = Duel(0.0, 0.9, 0.2);
    var weak = Duel(0.0, 0.2, 0.9);
    Check(strong.Ahead > weak.Ahead + 0.3 && weak.HeldLaps > 3 * strong.HeldLaps,
        "equal pace: a strong attacker gets past a weak defender far more often than the other way round, and is held up less",
        $"strong attacker ahead {strong.Ahead:P0}, held {strong.HeldLaps:F1} laps; weak attacker {weak.Ahead:P0}, {weak.HeldLaps:F1} laps");
}
{
    // Sixty races against AI of known aggression and defending: the profile finds the player's racecraft
    var s = new Setup();
    var rng = new Random(seed + 4);
    var errors = new List<(double A, double D, double S)>();
    var model = new DuelModel();
    var players = new[] { (0.8, 0.3, 0.8), (0.3, 0.8, 0.4), (0.55, 0.55, 0.6) }
        .Select(t => new Human { Skill = 0.5, Spread = 0.4, Mistakes = 0.01, Attack = t.Item1, Defend = t.Item2, Start = t.Item3 })
        .ToList();
    foreach (var h in players)
        for (int race = 0; race < 60; race++)
        {
            var cars = League.Roster(s, 15, 0.5, 0.06, rng).Append(League.Driving(h, 0)).ToList();
            var drives = cars.Select(c => World.DriveOf(s, c, rng)).ToList();
            var r = World.Race(s, cars, drives, rng);
            if (Profiler.ObserveRace(cars, r, cars.Count - 1, model) is { } view) h.Absorb(view);
        }
    model.Fit();
    foreach (var h in players)
    {
        var p = Profiler.Estimate(h, model)!;
        errors.Add((p.Attack - h.Attack, p.Defend - h.Defend, p.Start - h.Start));
    }
    // Racecraft is slow to measure, like mistakes: thirty races leave about a tenth either way (now and then a player 0.3),
    // starts more (the first lap is the start and the crowd behind it together: one player can be 0.4 off); sixty a little
    // better
    Check(errors.Average(e => (Math.Abs(e.A) + Math.Abs(e.D)) / 2) < 0.12 && errors.Average(e => Math.Abs(e.S)) < 0.2
          && errors.All(e => Math.Abs(e.A) <= 0.35 && Math.Abs(e.D) <= 0.35),
        "60 races against AI of known racecraft: the profile finds attacking and defending (about 0.1 either way) and starts",
        string.Join("; ", errors.Select(e => $"attack {e.A:+0.00;-0.00} defend {e.D:+0.00;-0.00} start {e.S:+0.00;-0.00}")));
}
Console.WriteLine($"{passed} passed, {failed} failed");
if (checksOnly) return failed > 0 ? 1 : 0;

Console.WriteLine();
Console.WriteLine($"== What the profiles do to the league ({seasons} seasons a line, 12 players, 12 AI, 10 rounds, 20-lap races)");
Console.WriteLine("   alone = each player against the AI and the others' AI, the format of the offline league");
Console.WriteLine("   live  = the same drives raced together; truth = the players' real race pace");
Console.WriteLine("   pace err: |profile - true race pace| in skill (0.01 is about 0.1 % of a lap); craft err: the same for attacking");
Console.WriteLine("   and defending (0..1); tau: Kendall's tau of the standings against the true pace (or alone against live); shift:");
Console.WriteLine("   mean |place alone - place live| per player; passes: in a player's race alone");
Console.WriteLine();
Console.WriteLine("   setup                                        | pace err  craft err | tau alone  live  alone~live | same champ  shift | passes");
var b = new Setup();
var lines = new List<(string Name, Setup S)>
{
    ("no racing (cars never meet), true profiles", b with { Racing = false, PerfectProfiles = true }),
    ("racing, true profiles", b with { PerfectProfiles = true }),
    ("true pace, racecraft not profiled (all 0.5)", b with { CraftUnknown = true }),
    ("true pace, racecraft off by sd 0.2", b with { CraftError = 0.2 }),
    ("pace off by sd 0.03, true racecraft", b with { InjectedError = 0.03 }),
    ("measured: 3x15 practice laps + races", b),
    ("measured: 1x5 practice laps + races", b with { HistorySessions = 1, HistoryLaps = 5 }),
    ("measured, AI attacks 0.2 above its number", b with { AiCraftBias = 0.2 }),
    ("measured, racecraft counts double in AMS2", b with { CraftWeight = 6 }),
    ("hard to pass (1.0 s a lap needed): true", b with { PassNeed = 1.0, PerfectProfiles = true }),
    ("  same, measured", b with { PassNeed = 1.0 }),
    ("easy to pass (0.2 s a lap needed): measured", b with { PassNeed = 0.2 }),
    ("close league (pace sd 0.03): true", b with { SkillSpread = 0.03, PerfectProfiles = true }),
    ("  same, measured", b with { SkillSpread = 0.03 }),
    ("no AI roster, only the others: true", b with { Ai = 0, PerfectProfiles = true }),
    ("  same, measured", b with { Ai = 0 }),
    ("players race unlike they practise, practice only", b with { PlayerRaceGap = 0.02, ProfileFromRaces = false }),
};
string group = "";
foreach (var (name, setup) in lines)
{
    if (!name.StartsWith("  ")) group = name;
    if (only != null && !group.Contains(only, StringComparison.OrdinalIgnoreCase)) continue;
    var m = League.Measure(setup, seasons, new Random(seed * 7919 + Math.Abs(name.GetHashCode() % 1000)));
    Console.WriteLine($"   {name,-45}| {m.PaceError,6:F3}    {m.CraftError,6:F2}   | {m.TauAlone,6:F2}  {m.TauLive,5:F2}  {m.TauBetween,6:F2}    |" +
                      $" {m.SameChampion,6:P0}    {m.PlaceShift,5:F2} | {m.PassesPerRace,5:F1}");
}
if (only != null) return failed > 0 ? 1 : 0;
Console.WriteLine();
Console.WriteLine("== One player's AI off, everyone else's true: the places he gains in the final standings against live");
Console.WriteLine("   his AI                          with the AI roster   no AI roster");
foreach (var (name, pace, attack, defend) in new[]
         {
             ("0.05 too slow", -0.05, 0.0, 0.0), ("0.05 too fast", 0.05, 0.0, 0.0),
             ("defends 0.3 better", 0.0, 0.0, 0.3), ("defends 0.3 worse", 0.0, 0.0, -0.3), ("attacks 0.3 better", 0.0, 0.3, 0.0),
         })
{
    var off = new Offset(pace, attack, defend);
    var withRoster = League.Measure(b with { OneOffset = off }, seasons, new Random(seed * 31 + name.Length));
    var onlyOthers = League.Measure(b with { OneOffset = off, Ai = 0 }, seasons, new Random(seed * 37 + name.Length));
    Console.WriteLine($"   {name,-30}  {withRoster.FirstPlayerGain,8:+0.00;-0.00}             {onlyOthers.FirstPlayerGain,8:+0.00;-0.00}");
}
return failed > 0 ? 1 : 0;

/// <summary>One line of the report: the league as it is set up.</summary>
sealed record Setup
{
    public int Humans { get; init; } = 12;
    public int Ai { get; init; } = 12;
    public int Rounds { get; init; } = 10;
    public int RaceLaps { get; init; } = 20;
    /// <summary>The players' true pace (skill scale): mean and spread, and how much they improve per round.</summary>
    public double SkillMean { get; init; } = 0.5;
    public double SkillSpread { get; init; } = 0.08;
    public double Drift { get; init; }
    public double DriftSpread { get; init; }
    /// <summary>The players' lap-to-lap scatter (% of a lap) and mistakes per lap, each player somewhere in between.</summary>
    public (double Lo, double Hi) LapSpread { get; init; } = (0.25, 0.8);
    public (double Lo, double Hi) MistakeRate { get; init; } = (0.005, 0.03);
    public double DnfRate { get; init; } = 0.015;
    /// <summary>The scatter of a start around what the driver's start skill gives (s).</summary>
    public double StartNoise { get; init; } = 0.2;
    /// <summary>Practice before the season: sessions and laps per session, against AI of the league's level.</summary>
    public int HistorySessions { get; init; } = 3;
    public int HistoryLaps { get; init; } = 15;
    /// <summary>The league races feed the profiles too (each is a session against AI of known skill and racecraft).</summary>
    public bool ProfileFromRaces { get; init; } = true;
    /// <summary>The world: % lap time per +0.1 skill, how far the line bends, and how much better AI races than it practises.</summary>
    public double Slope { get; init; } = -1.0;
    public double Curve { get; init; }
    public double RaceBias { get; init; }
    /// <summary>Cars meet: a grid, passing, being held up, contact. Off: everyone drives alone and the times decide.</summary>
    public bool Racing { get; init; } = true;
    /// <summary>The world's passing: how much faster per lap (s) a car must be to get by half the time when attacking and
    /// defending are equal, and how much attacking against defending counts. The profile assumes the defaults.</summary>
    public double PassNeed { get; init; } = 0.5;
    public double CraftWeight { get; init; } = 3.0;
    /// <summary>AMS2's AI attacks this much better than its aggression number says (the profile does not know).</summary>
    public double AiCraftBias { get; init; }
    /// <summary>Scales every AI's scatter and mistakes (0 for the check without noise).</summary>
    public double AiNoise { get; init; } = 1;
    /// <summary>A class of several makes: every car its own pace (sd, % of a lap), for the season. A player's AI drives his
    /// own car, or the car of the livery it is given.</summary>
    public double CarSpread { get; init; }
    public bool GhostOwnCar { get; init; }
    /// <summary>How differently the players race than they practise: per player, for the whole season (skill, sd).</summary>
    public double PlayerRaceGap { get; init; }
    /// <summary>The profiles: the truth itself, or the truth off by this much (normal sd, one draw per player for the whole
    /// season), racecraft not profiled at all or off by this much, or measured.</summary>
    public bool PerfectProfiles { get; init; }
    public double InjectedError { get; init; } = -1;
    public bool CraftUnknown { get; init; }
    public double CraftError { get; init; } = -1;
    /// <summary>Everyone's profile true except the first player's, off by this much.</summary>
    public Offset? OneOffset { get; init; }
}

sealed record Offset(double Pace, double Attack, double Defend);

/// <summary>What a profile says about a player: pace on the AI's skill scale, lap scatter (% of a lap), mistakes per lap,
/// and attacking, defending and starts (0..1, AMS2's aggression, defending and start reactions).</summary>
sealed record Profile(double Skill, double Spread, double Mistakes, double Attack, double Defend, double Start)
{
    public static Profile True(Human h) => new(h.RacePace, h.Spread, h.Mistakes, h.Attack, h.Defend, h.Start);
}

/// <summary>One lap: its time, a mistake the game marked, held up behind another car.</summary>
readonly record struct LapRun(double Time, bool Mistake, bool Traffic);

/// <summary>One duel of the player: his pace advantage from the race's medians (s a lap; as defender, the attacker's), the
/// other car's known defending (he attacked) or aggression (he defended), and whether he won it.</summary>
readonly record struct DuelView(double Advantage, double Other, bool Won);

/// <summary>One session as the profile sees it: the skill the player's median clean lap is worth, how many clean laps,
/// their scatter, the laps and incidents; from a race also his duels and what the start cost him.</summary>
sealed record SessionView(double Implied, int CleanLaps, double SpreadPct, int Laps, int Incidents,
    IReadOnlyList<DuelView> Attacks, IReadOnlyList<DuelView> Defences, double? StartLoss);

sealed class Human
{
    /// <summary>Skill is the practice pace; RaceGap what racing adds or takes (RacePace); Offset the injected pace error.</summary>
    public double Skill, RaceGap, Offset, Drift, Spread, Mistakes, SkillSum;
    public double Attack = 0.5, Defend = 0.5, Start = 0.6;
    public double AttackOffset, DefendOffset;
    /// <summary>His car's own pace (% of a lap), and that of the car his AI is given.</summary>
    public double Car, GhostCar;
    public double RacePace => Skill + RaceGap;
    public readonly List<SessionView> Seen = new();

    /// <summary>All his duels and starts so far (read again whenever the model learnt from the AI has moved).</summary>
    public readonly List<DuelView> Attacks = new(), Defences = new();
    public readonly List<double> StartLosses = new();

    public void Absorb(SessionView view)
    {
        Seen.Add(view);
        Attacks.AddRange(view.Attacks);
        Defences.AddRange(view.Defences);
        if (view.StartLoss is double loss) StartLosses.Add(loss);
    }
}

/// <summary>A car on the track. Pace is the skill it drives at; FileSkill what its AI file says (NaN for a player). For AI,
/// Attack and Defend are its file's aggression and defending.</summary>
sealed class Car
{
    /// <summary>CarPace: the car's own pace in % of a lap (a class of several makes), on top of the driver's.</summary>
    public double Pace, Spread, Mistakes, CarPace;
    public double Attack = 0.5, Defend = 0.5, Start = 0.6;
    public double FileSkill = double.NaN;
    public int Player = -1;
    public int GhostOf = -1;
    public bool IsAi => Player < 0;
}

/// <summary>One car's own driving in one race, before anyone is in its way: each lap's time (pace, scatter, mistakes), its
/// qualifying lap, what the start costs, and the lap it retires on (-1: it finishes).</summary>
sealed class Drive
{
    public double[] Free = Array.Empty<double>();
    public bool[] Mistake = Array.Empty<bool>();
    public double Quali, StartLoss;
    public int DnfLap = -1;
}

sealed class RaceOutcome
{
    public double[] Time = Array.Empty<double>();
    public bool[] Dnf = Array.Empty<bool>();
    public LapRun[][] Laps = Array.Empty<LapRun[]>();
    /// <summary>When each car crossed the line: [car][0] is its place on the grid, [car][k] the end of lap k (NaN: it did
    /// not finish that lap).</summary>
    public double[][] Line = Array.Empty<double[]>();
    public readonly List<(int Attacker, int Defender, int Lap, bool Passed)> Duels = new();
    public int Passes;

    public int Place(int i) => Dnf[i] ? 0 : 1 + Enumerable.Range(0, Time.Length).Count(j => j != i && !Dnf[j] && Time[j] < Time[i]);
}

/// <summary>The stand-in for AMS2.</summary>
static class World
{
    public const double BaseLap = 100.0;

    /// <summary>A clean lap at this skill: the line, bent by Curve per (0.1 skill)².</summary>
    public static double Lap(Setup s, double skill)
    {
        double x = (skill - 0.5) * 10;
        return BaseLap * (1 + (s.Slope * x + s.Curve * x * x) / 100);
    }

    /// <summary>Assumed until the AI lap log says otherwise: AMS2's consistency 1..0 as 0.15..0.75 % lap scatter, its
    /// avoidance of mistakes 1..0 as 0.5..3.5 % of laps with a mistake.</summary>
    public static double AiSpread(double consistency) => 0.15 + 0.6 * (1 - consistency);
    public static double ConsistencyFor(double spread) => Math.Clamp(1 - (spread - 0.15) / 0.6, 0, 1);
    public static double AiMistakes(double avoidance) => 0.005 + 0.03 * (1 - avoidance);
    public static double AvoidanceFor(double rate) => Math.Clamp(1 - (rate - 0.005) / 0.03, 0, 1);

    /// <summary>A mistake costs 2 to 8 s; the game marks most (an invalid lap, an incident), not all.</summary>
    public const double MarkedShare = 0.9;

    /// <summary>Racing: a car this close behind at the line (s) is held up; the grid is spaced this much; a pass costs the
    /// attacker and the defender this much; a start costs up to StartScale for the worst starter.</summary>
    public const double MinGap = 0.3, GridGap = 0.25, PassCost = 0.2, DefendCost = 0.1, StartScale = 1.0;

    /// <summary>How fast the chance of a pass grows per second a lap of advantage.</summary>
    public const double PassSlope = 3.0;

    /// <summary>Contact in a duel: more likely when both are determined (attacking times defending).</summary>
    public const double ContactBase = 0.002, ContactScale = 0.02, ContactRetire = 0.1;

    public static double PassChance(double advantage, double attack, double defend, double need, double craftWeight) =>
        1 / (1 + Math.Exp(-(PassSlope * (advantage - need) + craftWeight * (attack - defend))));

    public static (double Time, bool Marked)[] Laps(Setup s, Car c, int n, Random rng)
    {
        var laps = new (double Time, bool Marked)[n];
        double pace = Lap(s, c.Pace) * (1 + c.CarPace / 100);
        for (int i = 0; i < n; i++)
        {
            double t = pace * (1 + Gauss(rng) * c.Spread / 100);
            bool marked = false;
            if (rng.NextDouble() < c.Mistakes)
            {
                t += 2 + 6 * rng.NextDouble();
                marked = rng.NextDouble() < MarkedShare;
            }
            laps[i] = (t, marked);
        }
        return laps;
    }

    public static Drive DriveOf(Setup s, Car c, Random rng)
    {
        var laps = Laps(s, c, s.RaceLaps, rng);
        double pace = Lap(s, c.Pace) * (1 + c.CarPace / 100);
        double quali = double.MaxValue;
        for (int k = 0; k < 3; k++) quali = Math.Min(quali, pace * (1 + Gauss(rng) * c.Spread / 100));
        return new Drive
        {
            Free = laps.Select(l => l.Time).ToArray(),
            Mistake = laps.Select(l => l.Marked).ToArray(),
            Quali = quali,
            StartLoss = Math.Max(0, StartScale * (1 - c.Start) + Gauss(rng) * s.StartNoise),
            DnfLap = rng.NextDouble() < s.DnfRate ? rng.Next(s.RaceLaps) : -1,
        };
    }

    /// <summary>A race driven alone: the start and the laps, nobody in the way.</summary>
    public static double SoloTime(Drive d) => d.StartLoss + d.Free.Sum();

    /// <summary>
    /// A race, lap by lap. The grid is the qualifying order. Each lap the cars cross the line in the order they started it;
    /// a car whose own lap would bring it within MinGap of the car just ahead fights it: it gets by with PassChance, or is
    /// held up behind. The defender loses a little in a pass; a duel can end in contact (both lose 1-5 s, the attacker may
    /// retire).
    /// </summary>
    public static RaceOutcome Race(Setup s, IReadOnlyList<Car> cars, IReadOnlyList<Drive> drives, Random rng)
    {
        int n = cars.Count, laps = s.RaceLaps;
        var result = new RaceOutcome { Time = new double[n], Dnf = new bool[n], Laps = new LapRun[n][], Line = new double[n][] };
        var t = result.Time;
        var outed = result.Dnf;
        for (int i = 0; i < n; i++)
        {
            result.Laps[i] = new LapRun[laps];
            result.Line[i] = Enumerable.Repeat(double.NaN, laps + 1).ToArray();
        }

        var grid = Enumerable.Range(0, n).ToArray();
        var quali = drives.Select(d => d.Quali).ToArray();
        Array.Sort(quali, grid);
        for (int k = 0; k < n; k++) result.Line[grid[k]][0] = t[grid[k]] = k * GridGap;

        var next = new double[n];
        var order = new int[n];
        var keys = new double[n];
        for (int lap = 0; lap < laps; lap++)
        {
            int alive = 0;
            for (int i = 0; i < n; i++)
                if (!outed[i]) { order[alive] = i; keys[alive] = t[i]; alive++; }
            Array.Sort(keys, order, 0, alive);

            int tail = -1;   // the last car over the line so far this lap: the one directly ahead on the road
            for (int k = 0; k < alive; k++)
            {
                int i = order[k];
                double own = drives[i].Free[lap] + (lap == 0 ? drives[i].StartLoss : 0);
                double free = t[i] + own;
                bool held = false;
                if (s.Racing && tail >= 0 && free < next[tail] + MinGap)
                {
                    int j = tail;
                    double attack = cars[i].Attack + (cars[i].IsAi ? s.AiCraftBias : 0);
                    double defend = cars[j].Defend;
                    double advantage = (next[j] - t[j]) - own;
                    bool passed = rng.NextDouble() < PassChance(advantage, attack, defend, s.PassNeed, s.CraftWeight);
                    result.Duels.Add((i, j, lap, passed));
                    if (passed)
                    {
                        next[i] = Math.Min(free + PassCost, next[j] - 0.05);
                        next[j] += DefendCost;
                        result.Passes++;
                    }
                    else
                    {
                        next[i] = next[j] + MinGap;
                        held = true;
                    }
                    if (rng.NextDouble() < ContactBase + ContactScale * Math.Clamp(attack, 0, 1) * Math.Clamp(defend, 0, 1))
                    {
                        next[i] += 1 + 4 * rng.NextDouble();
                        next[j] += 1 + 4 * rng.NextDouble();
                        if (rng.NextDouble() < ContactRetire) outed[i] = true;
                    }
                }
                else next[i] = free;
                result.Laps[i][lap] = new LapRun(next[i] - t[i], drives[i].Mistake[lap], held);
                if (tail < 0 || next[i] > next[tail]) tail = i;
            }
            for (int k = 0; k < alive; k++)
            {
                int i = order[k];
                t[i] = next[i];
                if (drives[i].DnfLap == lap) outed[i] = true;
                if (!outed[i]) result.Line[i][lap + 1] = next[i];
            }
        }
        return result;
    }

    public static double Gauss(Random rng)
    {
        double u1 = 1.0 - rng.NextDouble(), u2 = 1.0 - rng.NextDouble();
        return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Sin(2.0 * Math.PI * u2);
    }
}

/// <summary>
/// How passing and starts go in this game, learnt from the AI, whose aggression, defending and start reactions are known
/// (the same idea as the pace line): every duel between two AI cars and every AI start of the league's races. A player's
/// duels and starts are read with it, so whatever the game does with those numbers, and however a duel looks from the laps
/// (a duel happens on the lap the attacker caught up, which is when he was quick), is the same for him as for the AI.
/// </summary>
sealed class DuelModel
{
    private readonly List<(double Advantage, double Craft, bool Passed)> _duels = new();
    private readonly List<(double Weakness, double Loss)> _starts = new();

    /// <summary>The pass model learnt so far (PassCalibration); until there are AI duels to learn from, the default.</summary>
    public PassModel Pass { get; private set; } = PassModel.Default;

    /// <summary>What a start costs: S0 + S1 · (1 - start reactions) seconds on the first lap.</summary>
    public double S0 { get; private set; }
    public double S1 { get; private set; } = World.StartScale;

    public int Duels => _duels.Count;

    public void AddDuel(double advantage, double attack, double defend, bool passed) => _duels.Add((advantage, attack - defend, passed));
    public void AddStart(double start, double loss) => _starts.Add((1 - start, loss));

    public double Chance(double advantage, double attack, double defend) => Pass.Chance(advantage, attack, defend);

    public void Fit()
    {
        if (PassCalibration.Fit(_duels, Pass) is { } pass) Pass = pass;
        if (_starts.Count >= 20)
        {
            double mx = _starts.Average(p => p.Weakness), my = _starts.Average(p => p.Loss);
            double sxx = _starts.Sum(p => (p.Weakness - mx) * (p.Weakness - mx));
            double slope = sxx > 1e-9 ? _starts.Sum(p => (p.Weakness - mx) * (p.Loss - my)) / sxx : 0;
            if (slope > 0.05)
            {
                S1 = slope;
                S0 = my - slope * mx;
            }
        }
    }
}

/// <summary>
/// The profile from the laps and races, as the league would make it. Pace: per session the pace line of the AI
/// (PaceCalibration) turns the player's median clean lap (no mistake, not held up) into a skill; sessions weigh by clean
/// laps, the newer ones more (a player improves). Racecraft: the most likely attacking and defending for his duels, read
/// with the duel model learnt from the AI, pulled a little towards 0.5; starts the same way.
/// </summary>
static class Profiler
{
    public const double Recency = 0.85;
    private const double PriorMistakes = 0.015, PriorLaps = 20;
    public const int Grid = 21;
    public static double Value(int g) => g / (double)(Grid - 1);
    private const double CraftPriorSd = 0.25;

    public static SessionView? Observe(IEnumerable<(double FileSkill, LapRun[] Laps)> ai, LapRun[] player,
        IReadOnlyList<DuelView>? attacks = null, IReadOnlyList<DuelView>? defences = null, double? startLoss = null)
    {
        static List<double> Clean(LapRun[] laps) => PaceCalibration.Clean(laps.Select(l => (l.Time, l.Mistake || l.Traffic)));
        var line = PaceCalibration.Fit(ai.Select(a => (a.FileSkill, PaceCalibration.Median(Clean(a.Laps)))));
        var clean = Clean(player);
        if (line == null || clean.Count < 3) return null;
        double median = PaceCalibration.Median(clean);
        if (line.SkillFor(median) is not double implied) return null;
        int incidents = player.Count(l => l.Time > 0 && (l.Mistake || (!l.Traffic && l.Time > median * 1.02)));
        return new SessionView(implied, clean.Count, PaceCalibration.RobustSpread(clean) / median * 100,
            player.Count(l => l.Time > 0), incidents, attacks ?? Array.Empty<DuelView>(), defences ?? Array.Empty<DuelView>(), startLoss);
    }

    /// <summary>
    /// A race of the player (index me) against AI whose file skill, aggression, defending and start reactions are known.
    /// Duels as the AI lap log sees them: a lap started within PassCalibration.DuelGap behind the car that crossed the line
    /// just before for the same lap, passed if it ends the lap ahead; its advantage the defender's lap as driven against the
    /// attacker's race pace (his median clean lap). The AI's own duels and starts go into the model, the player's into his view.
    /// </summary>
    public static SessionView? ObserveRace(IReadOnlyList<Car> cars, RaceOutcome r, int me, DuelModel model)
    {
        var pace = new double[cars.Count];
        for (int i = 0; i < cars.Count; i++)
        {
            var clean = PaceCalibration.Clean(r.Laps[i].Select(l => (l.Time, l.Mistake || l.Traffic)));
            pace[i] = clean.Count > 0 ? PaceCalibration.Median(clean) : PaceCalibration.Median(r.Laps[i].Where(l => l.Time > 0).Select(l => l.Time));
        }
        var attacks = new List<DuelView>();
        var defences = new List<DuelView>();
        int laps = r.Line.Length > 0 ? r.Line[0].Length - 1 : 0;
        var crossed = new List<int>();
        for (int lap = 1; lap < laps; lap++)   // lap 0 starts on the grid: the start is no duel
        {
            crossed.Clear();
            for (int i = 0; i < cars.Count; i++)
                if (!double.IsNaN(r.Line[i][lap])) crossed.Add(i);
            crossed.Sort((x, y) => r.Line[x][lap].CompareTo(r.Line[y][lap]));
            for (int k = 1; k < crossed.Count; k++)
            {
                int d = crossed[k - 1], a = crossed[k];
                if (r.Line[a][lap] - r.Line[d][lap] > PassCalibration.DuelGap) continue;
                if (double.IsNaN(r.Line[a][lap + 1]) || double.IsNaN(r.Line[d][lap + 1]) || double.IsNaN(pace[a])) continue;
                bool passed = r.Line[a][lap + 1] < r.Line[d][lap + 1];
                double advantage = r.Laps[d][lap].Time - pace[a];
                if (a == me) attacks.Add(new DuelView(advantage, cars[d].Defend, passed));
                else if (d == me) defences.Add(new DuelView(advantage, cars[a].Attack, !passed));
                else if (cars[a].IsAi && cars[d].IsAi) model.AddDuel(advantage, cars[a].Attack, cars[d].Defend, passed);
            }
        }
        for (int i = 0; i < cars.Count; i++)
            if (i != me && cars[i].IsAi && r.Laps[i][0].Time > 0 && !double.IsNaN(pace[i]))
                model.AddStart(cars[i].Start, r.Laps[i][0].Time - pace[i]);
        double? start = r.Laps[me][0].Time > 0 && !double.IsNaN(pace[me]) ? r.Laps[me][0].Time - pace[me] : null;
        var ai = Enumerable.Range(0, cars.Count).Where(i => i != me && cars[i].IsAi).Select(i => (cars[i].FileSkill, r.Laps[i]));
        return Observe(ai, r.Laps[me], attacks, defences, start);
    }

    public static Profile? Estimate(Human h, DuelModel model)
    {
        var seen = h.Seen;
        if (seen.Count == 0) return null;
        double weights = 0, skill = 0, spread = 0;
        for (int i = 0; i < seen.Count; i++)
        {
            double w = seen[i].CleanLaps * Math.Pow(Recency, seen.Count - 1 - i);
            weights += w;
            skill += w * seen[i].Implied;
            spread += w * seen[i].SpreadPct;
        }
        double mistakes = (seen.Sum(v => v.Incidents) + PriorMistakes * PriorLaps) / (seen.Sum(v => v.Laps) + PriorLaps);
        double start = 0.5;
        if (h.StartLosses.Count > 0)
        {
            double measured = Math.Clamp(1 - (h.StartLosses.Average() - model.S0) / model.S1, 0, 1);
            start = (h.StartLosses.Count * measured + 2 * 0.5) / (h.StartLosses.Count + 2);
        }
        // Attacking: how likely his passes and failed attempts are for each value; defending: the same for the duels he
        // was attacked in (a defence won is a pass that did not happen)
        double attack = Best(v => h.Attacks.Sum(d => Log(model.Chance(d.Advantage, v, d.Other), d.Won)));
        double defend = Best(v => h.Defences.Sum(d => Log(model.Chance(d.Advantage, d.Other, v), !d.Won)));
        return new Profile(skill / weights, spread / weights, mistakes, attack, defend, start);
    }

    private static double Log(double passChance, bool passed) => Math.Log(Math.Clamp(passed ? passChance : 1 - passChance, 1e-9, 1));

    private static double Best(Func<double, double> logLikelihood)
    {
        double best = 0.5, bestScore = double.NegativeInfinity;
        for (int g = 0; g < Grid; g++)
        {
            double v = Value(g);
            double score = logLikelihood(v) - (v - 0.5) * (v - 0.5) / (2 * CraftPriorSd * CraftPriorSd);
            if (score > bestScore) { bestScore = score; best = v; }
        }
        return best;
    }
}

sealed record SeasonResult(int[] PointsAlone, int[] PointsLive, double[] TrueSkill, double[] PaceError, double AbsPaceError,
    double AbsCraftError, double PassesPerRace);

sealed record Measures(double PaceError, double CraftError, double TauAlone, double TauLive, double TauBetween,
    double SameChampion, double PlaceShift, double FirstPlayerGain, double PassesPerRace);

static class League
{
    /// <summary>The player as he drives: in a race at his race pace, in practice at his practice pace.</summary>
    public static Car Driving(Human h, int index, bool racing = true) => new()
    {
        Pace = racing ? h.RacePace : h.Skill, Spread = h.Spread, Mistakes = h.Mistakes, Player = index, CarPace = h.Car,
        Attack = h.Attack, Defend = h.Defend, Start = h.Start,
    };

    /// <summary>The player as AI, from his profile: the skill as race_skill, the scatter and mistakes through AMS2's
    /// consistency and avoidance of mistakes (with their limits), attacking as aggression, defending, the start.</summary>
    public static Car Ghost(Setup s, Profile p, int of, double carPace = 0)
    {
        double file = Math.Clamp(p.Skill, 0.0001, 0.9999);
        return new Car
        {
            CarPace = carPace,
            FileSkill = file,
            Pace = file + s.RaceBias,
            Spread = World.AiSpread(World.ConsistencyFor(p.Spread)) * s.AiNoise,
            Mistakes = World.AiMistakes(World.AvoidanceFor(p.Mistakes)) * s.AiNoise,
            Attack = Math.Clamp(p.Attack, 0, 1),
            Defend = Math.Clamp(p.Defend, 0, 1),
            Start = Math.Clamp(p.Start, 0, 1),
            GhostOf = of,
        };
    }

    /// <summary>AI drivers around a level: file skill level ± spread, aggression, defending and starts of every kind.</summary>
    public static List<Car> Roster(Setup s, int count, double level, double spread, Random rng)
    {
        double U(double lo, double hi) => lo + (hi - lo) * rng.NextDouble();
        return Enumerable.Range(0, count).Select(_ =>
        {
            double file = Math.Clamp(level + U(-spread, spread), 0.0001, 0.9999);
            return new Car
            {
                FileSkill = file, Pace = file + s.RaceBias, CarPace = World.Gauss(rng) * s.CarSpread,
                Spread = World.AiSpread(U(0.5, 0.9)) * s.AiNoise, Mistakes = World.AiMistakes(U(0.6, 0.95)) * s.AiNoise,
                Attack = U(0.3, 0.9), Defend = U(0.3, 0.9), Start = U(0.4, 0.9),
            };
        }).ToList();
    }

    /// <summary>A practice session of n laps against eight AI around this level (they practise at their file skill).</summary>
    public static void Practice(Setup s, Human h, int laps, double level, Random rng)
    {
        var ai = Enumerable.Range(0, 8).Select(_ =>
        {
            double file = Math.Clamp(level + (rng.NextDouble() - 0.5) * 0.24, 0.0001, 0.9999);
            return (file, AsLaps(World.Laps(s, new Car
            {
                Pace = file, CarPace = World.Gauss(rng) * s.CarSpread, Spread = World.AiSpread(0.5 + 0.4 * rng.NextDouble()) * s.AiNoise,
                Mistakes = World.AiMistakes(0.6 + 0.35 * rng.NextDouble()) * s.AiNoise,
            }, laps, rng)));
        }).ToList();
        if (Profiler.Observe(ai, AsLaps(World.Laps(s, Driving(h, 0, racing: false), laps, rng))) is { } view) h.Absorb(view);
    }

    private static LapRun[] AsLaps((double Time, bool Marked)[] laps) => laps.Select(l => new LapRun(l.Time, l.Marked, false)).ToArray();

    private static Profile ProfileOf(Setup s, Human h, int index, DuelModel model)
    {
        var truth = Profile.True(h);
        if (s.OneOffset is { } off)
            return index == 0
                ? truth with { Skill = truth.Skill + off.Pace, Attack = truth.Attack + off.Attack, Defend = truth.Defend + off.Defend }
                : truth;
        if (s.PerfectProfiles) return truth;
        if (s.InjectedError >= 0) return truth with { Skill = truth.Skill + h.Offset };
        if (s.CraftUnknown) return truth with { Attack = 0.5, Defend = 0.5, Start = 0.5 };
        if (s.CraftError >= 0) return truth with { Attack = truth.Attack + h.AttackOffset, Defend = truth.Defend + h.DefendOffset };
        return Profiler.Estimate(h, model) ?? new Profile(s.SkillMean, 0.5, 0.015, 0.5, 0.5, 0.5);
    }

    public static SeasonResult Season(Setup s, Random rng)
    {
        double U(double lo, double hi) => lo + (hi - lo) * rng.NextDouble();
        int n = s.Humans;
        var humans = Enumerable.Range(0, n).Select(_ => new Human
        {
            Skill = Math.Clamp(s.SkillMean + World.Gauss(rng) * s.SkillSpread, 0.05, 0.95),
            RaceGap = World.Gauss(rng) * s.PlayerRaceGap,
            Offset = World.Gauss(rng) * Math.Max(0, s.InjectedError),
            AttackOffset = World.Gauss(rng) * Math.Max(0, s.CraftError),
            DefendOffset = World.Gauss(rng) * Math.Max(0, s.CraftError),
            Car = World.Gauss(rng) * s.CarSpread,
            GhostCar = World.Gauss(rng) * s.CarSpread,
            Drift = s.Drift + World.Gauss(rng) * s.DriftSpread,
            Spread = U(s.LapSpread.Lo, s.LapSpread.Hi),
            Mistakes = U(s.MistakeRate.Lo, s.MistakeRate.Hi),
            Attack = U(0.2, 0.9), Defend = U(0.2, 0.9), Start = U(0.3, 0.9),
        }).ToList();

        // The league's AI roster, around the players' level
        var roster = Roster(s, s.Ai, s.SkillMean, 0.1, rng);

        bool measured = !s.PerfectProfiles && s.InjectedError < 0 && s.OneOffset == null && !s.CraftUnknown && s.CraftError < 0;
        if (measured)
            foreach (var h in humans)
                for (int k = 0; k < s.HistorySessions; k++) Practice(s, h, s.HistoryLaps, s.SkillMean, rng);

        // What the AI's duels and starts in the league's races teach, for reading the players' (the server would pool them)
        var model = new DuelModel();
        var alone = new int[n];
        var live = new int[n];
        var paceError = new double[n];
        double absPace = 0, absCraft = 0, passes = 0;
        for (int round = 0; round < s.Rounds; round++)
        {
            // The profiles as they stand when the round opens: everyone races the same AI of the others
            var profiles = humans.Select((h, i) => ProfileOf(s, h, i, model)).ToList();
            for (int i = 0; i < n; i++)
            {
                paceError[i] += profiles[i].Skill - humans[i].RacePace;
                absPace += Math.Abs(profiles[i].Skill - humans[i].RacePace);
                absCraft += (Math.Abs(profiles[i].Attack - humans[i].Attack) + Math.Abs(profiles[i].Defend - humans[i].Defend)) / 2;
            }
            var ghosts = profiles.Select((p, i) => Ghost(s, p, i, s.GhostOwnCar ? humans[i].Car : humans[i].GhostCar)).ToList();

            // Each player's own driving this round, the same alone and live
            var mine = humans.Select((h, i) => (Car: Driving(h, i), Drive: World.DriveOf(s, Driving(h, i), rng))).ToList();

            for (int i = 0; i < n; i++)
            {
                var cars = roster.Concat(ghosts.Where(g => g.GhostOf != i)).Append(mine[i].Car).ToList();
                var drives = cars.Take(cars.Count - 1).Select(c => World.DriveOf(s, c, rng)).Append(mine[i].Drive).ToList();
                var r = World.Race(s, cars, drives, rng);
                int me = cars.Count - 1;
                alone[i] += ChampionshipEngine.PointsFor(r.Place(me));
                passes += r.Passes;
                if (s.ProfileFromRaces && measured && Profiler.ObserveRace(cars, r, me, model) is { } view)
                    humans[i].Absorb(view);
            }
            if (measured) model.Fit();

            // Live: the players' same drives together, with the roster once
            var liveCars = roster.Concat(mine.Select(m => m.Car)).ToList();
            var liveDrives = roster.Select(c => World.DriveOf(s, c, rng)).Concat(mine.Select(m => m.Drive)).ToList();
            var lr = World.Race(s, liveCars, liveDrives, rng);
            for (int i = 0; i < n; i++) live[i] += ChampionshipEngine.PointsFor(lr.Place(roster.Count + i));

            foreach (var h in humans)
            {
                h.SkillSum += h.RacePace;
                h.Skill = Math.Clamp(h.Skill + h.Drift, 0.05, 0.95);
            }
        }
        return new SeasonResult(alone, live, humans.Select(h => h.SkillSum / s.Rounds).ToArray(),
            paceError.Select(e => e / s.Rounds).ToArray(), absPace / (n * s.Rounds), absCraft / (n * s.Rounds),
            passes / (n * s.Rounds));
    }

    public static Measures Measure(Setup s, int seasons, Random rng)
    {
        double pace = 0, craft = 0, tauAlone = 0, tauLive = 0, tauBetween = 0, same = 0, shift = 0, first = 0, passes = 0;
        for (int k = 0; k < seasons; k++)
        {
            var r = Season(s, rng);
            pace += r.AbsPaceError;
            craft += r.AbsCraftError;
            passes += r.PassesPerRace;
            var a = r.PointsAlone.Select(p => (double)p).ToArray();
            var l = r.PointsLive.Select(p => (double)p).ToArray();
            tauAlone += TauB(a, r.TrueSkill);
            tauLive += TauB(l, r.TrueSkill);
            tauBetween += TauB(a, l);
            double topA = a.Max(), topL = l.Max();
            if (Enumerable.Range(0, a.Length).Any(i => a[i] == topA && l[i] == topL)) same++;
            var rankA = Ranks(a);
            var rankL = Ranks(l);
            shift += rankA.Zip(rankL).Average(p => Math.Abs(p.First - p.Second));
            first += rankL[0] - rankA[0];
        }
        return new Measures(pace / seasons, craft / seasons, tauAlone / seasons, tauLive / seasons, tauBetween / seasons,
            same / seasons, shift / seasons, first / seasons, passes / seasons);
    }

    /// <summary>Places by points, the best 1; a tie shares the average place.</summary>
    private static double[] Ranks(double[] points) =>
        points.Select(p => 1 + points.Count(q => q > p) + (points.Count(q => q == p) - 1) / 2.0).ToArray();

    /// <summary>Kendall's tau-b: 1 when two orders agree on every pair, ties allowed.</summary>
    private static double TauB(double[] a, double[] b)
    {
        long concordant = 0, discordant = 0, tiesA = 0, tiesB = 0;
        for (int i = 0; i < a.Length; i++)
            for (int j = i + 1; j < a.Length; j++)
            {
                int da = Math.Sign(a[i] - a[j]), db = Math.Sign(b[i] - b[j]);
                if (da == 0 && db == 0) continue;
                if (da == 0) tiesA++;
                else if (db == 0) tiesB++;
                else if (da == db) concordant++;
                else discordant++;
            }
        double denominator = Math.Sqrt((double)(concordant + discordant + tiesA) * (concordant + discordant + tiesB));
        return denominator == 0 ? 0 : (concordant - discordant) / denominator;
    }
}
