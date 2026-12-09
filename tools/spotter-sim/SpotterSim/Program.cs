// Drives a made-up race through RaceSpotter, Max's spotter, and prints every call with its latency against the truth.
//
// Recordings have no other cars (the database keeps the player only), so the field is simulated as tools/commentary-sim does,
// here on a 2D circuit with three lanes: cars that follow, pull out and pass on either side, a rolling start two by two, pit
// stops, a car that stops on the track ahead of the player and an accident of two cars. The physics runs at 100 Hz; the
// spotter gets frames the way the app does, every 50 ms with a few ms of jitter. The truth is the exact overlap at 100 Hz:
// the latency of a call is the time from the overlap (or the clear) in the truth to the call.
//
//   SpotterSim [--laps 6] [--cars 16] [--seed 1] [--noise 0.05] [--stop-lap 2] [--accident-lap 4] [--pit-lap 3]
//              [--lang en] [--quiet] [--kart] [--multiclass 4] [--slow-class 3] [--spins 3] [--practice]
//
// --multiclass N: the last N cars on the grid are a faster class (LMDh, 12% quicker), so they come up from behind and lap the
// field: every pass of the player by a car is checked for Max's "faster car behind" before it.
// --slow-class N: N cars before those are a slower class (GT4, 10% slower): the player laps them.
// --spins K: the player has K accidents of their own (from lap 2): off the road, stopped for a few seconds, back on and up to
// speed. A "faster car" call for a car that is not faster than the player's normal pace is a false one (22 October: the owner
// heard them after his own offs).
// --practice: a practice session (any car closing fast may be called, not only another class or a car lapping you).
using System.Globalization;
using System.Text;
using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services;

Console.OutputEncoding = Encoding.UTF8;
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

string? Arg(string name) { int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
int IntArg(string name, int fallback) => int.TryParse(Arg(name), out var v) ? v : fallback;
double DoubleArg(string name, double fallback) => double.TryParse(Arg(name), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : fallback;

int laps = IntArg("--laps", 6);
int carCount = Math.Clamp(IntArg("--cars", 16), 2, 40);
int seed = IntArg("--seed", 1);
double noise = DoubleArg("--noise", 0.05);
// How the other cars come: a block of positions this often (s), as LMU's scoring (0.2); --carry: carried forward at their speed
double stale = DoubleArg("--stale", 0);
bool carry = args.Contains("--carry");
var block = new Dictionary<string, (float X, float Z, float Vx, float Vz, double At)>();
int stopLap = IntArg("--stop-lap", 2);
int accidentLap = IntArg("--accident-lap", 4);
int pitLap = IntArg("--pit-lap", 3);
string lang = Arg("--lang") ?? "en";
bool quiet = args.Contains("--quiet");
bool kart = args.Contains("--kart");
bool trace = args.Contains("--trace");
// --pit-road: a pitting car is on the pit-entry road (12 m beside the track, at pit speed) before the game marks it as in the
// pits, as LMU does until the pit-lane line (Monza, 23 October: "slow car ahead" for two cars on the pit-entry road)
bool pitRoad = args.Contains("--pit-road");
int faster = IntArg("--multiclass", 0);
int slower = IntArg("--slow-class", 0);
int spins = IntArg("--spins", 0);
bool practice = args.Contains("--practice");

var rng = new Random(seed);
var track = new Track2D();
var responses = new ResponseManager();
responses.SetLanguage(lang);
var spotter = new RaceSpotter();
spotter.ForCar(kart);
float carLen = spotter.CarLength, maxSide = spotter.MaxSideDistance;

string[] names =
{
    "Niels Kuipers", "Luuk Zonneveld", "Rens Mulder", "Floris van Dieren", "Bas Hendriks", "Thijs Visser", "Niek Lindeman",
    "Olav Hermans", "Wouter Bos", "Bram van Leeuwen", "Martijn Evers", "Stijn Meijer", "Sven Bakker", "Joost de Ruiter",
    "Daan Schipper", "Timon Klaassen", "Koen Wessels", "Jesse van Dijk", "Lars Smit", "Tim de Vries", "Mees Jansen",
    "Gijs Peters", "Ruben Kok", "Jelle Prins", "Sem Vos", "Pim Dekker", "Ties Brouwer", "Hugo de Graaf", "Max Willems",
    "Teun Smits", "Noud Maas", "Siem Kramer", "Cas Jacobs", "Mats Hoekstra", "Ravi Verbeek", "Owen Post", "Finn Kuiper",
    "Jurre Bosman", "Lucas Wolters",
};
const string PlayerName = "André de Jong";
const double MatchAhead = 0.6;     // a side call may come this long before the overlap (predicted) and still be right
const double QuietStart = 35;     // RaceSpotter.FasterQuietSeconds and a few seconds: no faster-car calls by design
float[] lanes = { 3.5f, 0f, -3.5f };

var cars = new List<SimCar>();
for (int i = 0; i < carCount; i++)
{
    bool player = i == carCount / 2;      // the player in the middle of the grid: traffic on both sides
    int row = i / 2;
    bool fast = !player && i >= carCount - faster, slow = !player && !fast && i >= carCount - faster - slower;
    cars.Add(new SimCar
    {
        Name = player ? PlayerName : names[i % names.Length],
        IsPlayer = player,
        Pace = player ? 1.0f : fast ? 1.12f : slow ? 0.9f : 0.975f + (float)rng.NextDouble() * 0.05f,
        Class = fast ? "LMDh" : slow ? "GT4" : "GT3",
        Distance = -row * 12.0 - 30,     // two by two, 12 m apart, behind the line
        Lane = i % 2 == 0 ? 1.75f : -1.75f,
        TargetLane = i % 2 == 0 ? 1.75f : -1.75f,
        Speed = 30f,
        Aggression = (float)rng.NextDouble(),
    });
}
var me = cars.First(c => c.IsPlayer);
// The race events, on cars that are near the player on the track then (so the player meets them)
var stopCar = cars.Where(c => !c.IsPlayer).OrderBy(_ => rng.Next()).First();
var pitters = cars.Where(c => !c.IsPlayer).OrderBy(_ => rng.Next()).Take(Math.Max(2, carCount / 3)).ToList();
foreach (var (c, k) in pitters.Select((c, k) => (c, k))) c.PitLap = pitLap + k % 2;

const double Dt = 0.01, FrameDt = 0.05;
double endTime = laps * track.Length / 45.0 + 60;
double nextFrame = 0;
int frames = 0;

// The truth: the side state at 100 Hz, its changes
var truth = new List<(double At, RaceSpotter.Sides State)>();
var truthState = RaceSpotter.Sides.Clear;
double heldSeconds = 0, alongsideTruthSeconds = 0;
var calls = new List<(double At, RaceSpotter.Call Call, RaceSpotter.Sides After)>();
// Every pass of the player on the track (a car from behind to ahead), for the faster-car check
var passes = new List<(double At, SimCar Car)>();
var behindOf = new Dictionary<SimCar, bool>();
var hazards = new List<(string What, double At, SimCar Car)>();
bool stopDone = false, accidentDone = false;
var timing = new List<double>();
var sw = new System.Diagnostics.Stopwatch();
// The player's own accidents: where (distance from the start of the race), and when they happened
var spinAt = Enumerable.Range(0, spins)
    .Select(k => (2 + k * Math.Max(1, laps - 3) / (double)Math.Max(1, spins)) * track.Length + 400 + rng.NextDouble() * (track.Length - 1200))
    .ToList();
var spinTimes = new List<double>();
var nearMiss = new List<(double At, float Left, float Right)>();
// Faster-car calls waiting for their car to arrive (at the player's rear bumper, or past)
var arrivals = new Dictionary<SimCar, double>();
var arrivalTimes = new List<double>();

for (double now = 0; now < endTime; now += Dt)
{
    // ── the player's own accident: off the road, stopped, back on (as an off at speed: the car slides off and stops) ──
    if (spinAt.Count > 0 && me.Distance >= spinAt[0] && me.Speed > 30 && !me.InPitLane)
    {
        spinAt.RemoveAt(0);
        spinTimes.Add(now);
        me.StoppedUntil = now + 2.5 + rng.NextDouble() * 2;
        me.Spinning = true;
        me.TargetLane = 8f;
        if (trace) Console.WriteLine($"    event {Clock(now)} the player goes off at {track.Wrap(me.Distance):F0} m");
    }

    // ── race events: a car stops on the track ahead of the player, later two cars crash ahead ──
    int myLap = (int)Math.Floor(me.Distance / track.Length);
    if (!stopDone && stopLap > 0 && myLap >= stopLap - 1 && me.Speed > 30)
    {
        stopDone = true;
        var c = cars.Where(o => !o.IsPlayer && !o.InPitLane && Ahead(o, me) is > 500 and < 1200).OrderBy(o => Ahead(o, me)).FirstOrDefault();
        if (c == null) { c = stopCar; c.Distance = me.Distance + 800; }   // nobody there: put one there
        stopCar = c;
        c.StoppedUntil = now + 40;
        c.TargetLane = 4.5f;
        hazards.Add(("stopped", now, c));
        if (trace) Console.WriteLine($"    event {Clock(now)} {c.Name} stops, {Ahead(c, me):F0} m ahead");
    }
    if (!accidentDone && accidentLap > 0 && myLap >= accidentLap - 1 && me.Speed > 30)
    {
        accidentDone = true;
        // two cars that collide 1 km ahead of the player (put there: a teleport for the spotter, as a car that is reset)
        var two = cars.Where(o => !o.IsPlayer && !o.InPitLane && o != stopCar && Ahead(o, me) > 150 && Ahead(o, me) < track.Length - 150)
            .OrderByDescending(o => Ahead(o, me)).Take(2).ToList();
        for (int k = 0; k < two.Count; k++)
        {
            two[k].Distance = me.Distance + 1000 + 25 * k;
            two[k].Speed = 20;
            two[k].StoppedUntil = now + 40;
            two[k].TargetLane = k == 0 ? 1f : -2f;
        }
        if (two.Count == 2) hazards.Add(("accident", now, two[0]));
        if (trace) Console.WriteLine($"    event {Clock(now)} accident: {string.Join(", ", two.Select(c => c.Name))}");
    }

    Step(now);
    if (me.Spinning && now >= me.StoppedUntil) me.Spinning = false;
    foreach (var (c, at) in arrivals.ToList())
    {
        float gap = Ahead(me, c);
        if (gap < 15 || gap > track.Length - 30) { arrivalTimes.Add(now - at); arrivals.Remove(c); }
        else if (now - at > 60) arrivals.Remove(c);
    }

    // ── passes of the player: a car within 30 m behind that is now ahead ──
    foreach (var c in cars)
    {
        if (c == me || c.InPitLane || me.InPitLane) { behindOf.Remove(c); continue; }
        float ahead = Ahead(c, me), behindGap = Ahead(me, c);
        bool behind = behindGap < 30 && behindGap < ahead;
        if (behindOf.TryGetValue(c, out var was) && was && !behind && ahead < 30 && now > 10) passes.Add((now, c));
        behindOf[c] = behind;
    }

    // ── truth ──
    var (fx, fz) = me.Heading(track);
    int left = 0, right = 0;
    var latsLeft = new List<float>(); var latsRight = new List<float>();
    float nearL = float.MaxValue, nearR = float.MaxValue;
    foreach (var c in cars)
    {
        if (c == me || c.InPitLane || me.InPitLane || me.Speed < RaceSpotter.MinPlayerSpeed || Math.Abs(c.Speed - me.Speed) >= RaceSpotter.MaxPassingSpeed) continue;
        var (rx, rz) = Rel(c, me);
        float lon = fx * rx + fz * rz, lat = fx * rz - fz * rx;
        // how far (m) from an overlap: lengthwise or across, whichever is more
        float al = Math.Abs(lat), miss = Math.Max(Math.Abs(lon) - carLen, al < spotter.MinSideDistance ? spotter.MinSideDistance - al : al - maxSide);
        if (lat > 0) nearL = Math.Min(nearL, miss); else nearR = Math.Min(nearR, miss);
        if (Math.Abs(lon) >= carLen || Math.Abs(lat) > maxSide || Math.Abs(lat) < spotter.MinSideDistance) continue;
        if (lat > 0) { left++; latsLeft.Add(lat); } else { right++; latsRight.Add(-lat); }
    }
    bool TwoLanes(List<float> l) => l.Count >= 2 && l.Max() - l.Min() > spotter.CarWidth;
    var state = left > 0 && right > 0 ? RaceSpotter.Sides.ThreeWideMiddle
        : TwoLanes(latsLeft) ? RaceSpotter.Sides.ThreeWideRight
        : TwoLanes(latsRight) ? RaceSpotter.Sides.ThreeWideLeft
        : left > 0 ? RaceSpotter.Sides.Left : right > 0 ? RaceSpotter.Sides.Right : RaceSpotter.Sides.Clear;
    if (state != truthState)
    {
        truth.Add((now, state)); truthState = state;
        if (trace) Console.WriteLine($"    truth {Clock(now)} {state}");
    }
    if (state != RaceSpotter.Sides.Clear) alongsideTruthSeconds += Dt;
    nearMiss.Add((now, nearL, nearR));

    // ── a frame for the app ──
    if (now + 1e-9 >= nextFrame)
    {
        nextFrame += FrameDt + (rng.NextDouble() - 0.5) * 0.016;
        frames++;
        var t = Frame(now);
        sw.Restart();
        var got = spotter.Update(t, now);
        sw.Stop();
        timing.Add(sw.Elapsed.TotalMilliseconds);
        if (spotter.Alongside) heldSeconds += FrameDt;
        foreach (var call in got)
        {
            calls.Add((now, call, spotter.State));
            if (call.Kind == RaceSpotter.Kind.Behind && CalledCar(call) is { } fc) arrivals[fc] = now;
            if (trace) Console.WriteLine($"    call  {Clock(now)} {call.Trigger} ({call.Why})");
        }
    }
}

// ── report ──
Console.WriteLine($"== {carCount} cars, {laps} laps of {track.Length:F0} m, seed {seed}, position noise {noise:F2} m, {frames} frames, car {carLen:F1} x {spotter.CarWidth:F1} m");
var onsetLat = new List<double>();
var calledBefore = RaceSpotter.Sides.Clear;
int Cars(RaceSpotter.Sides x) => x switch { RaceSpotter.Sides.Clear => 0, RaceSpotter.Sides.Left or RaceSpotter.Sides.Right => 1, _ => 2 };
var clearLat = new List<double>();
int falseCalls = 0;
var falseMiss = new List<float>();
foreach (var (at, call, after) in calls)
{
    string latency = "";
    if (call.Kind == RaceSpotter.Kind.Side && call.Trigger != "spot_still_there")
    {
        // the change of the truth to the state now called nearest to the call: before it (late), or after it (the lead on a
        // car closing in, up to MatchAhead); one that was over before the call does not count
        var match = Match(at, after);
        if (match == null)
        {
            falseCalls++;
            // How near the car came to an overlap on the side called, within a second of the call
            bool l = after is RaceSpotter.Sides.Left or RaceSpotter.Sides.ThreeWideMiddle or RaceSpotter.Sides.ThreeWideRight;
            bool r = after is RaceSpotter.Sides.Right or RaceSpotter.Sides.ThreeWideMiddle or RaceSpotter.Sides.ThreeWideLeft;
            float closest = after == RaceSpotter.Sides.Clear ? 0 : nearMiss.Where(x => x.At >= at && x.At <= at + 1.0)
                .Select(x => Math.Min(l ? x.Left : float.MaxValue, r ? x.Right : float.MaxValue)).DefaultIfEmpty(float.MaxValue).Min();
            if (after != RaceSpotter.Sides.Clear) falseMiss.Add(closest);
            latency = after == RaceSpotter.Sides.Clear ? "  NO MATCH IN THE TRUTH" : $"  NO MATCH, {closest:F2} m short";
        }
        else
        {
            double ms = (at - match.Value.At) * 1000;
            // a car more alongside is an onset; one fewer (three wide to one side, or clear) a release
            (Cars(after) < Cars(calledBefore) ? clearLat : onsetLat).Add(ms);
            latency = ms >= 0 ? $"  {ms,5:F0} ms after the truth" : $"  {-ms,5:F0} ms before the truth";
        }
    }
    if (call.Kind == RaceSpotter.Kind.Side) calledBefore = after;
    string line = Line(call);
    if (!quiet || call.Kind != RaceSpotter.Kind.Side || latency.Contains("NO MATCH"))
        Console.WriteLine($"  {Clock(at)}  {call.Trigger,-24}{latency,-28} {call.Why}{(line.Length > 0 ? $"   \"{line}\"" : "")}");
}

// Overlaps in the truth that lasted 0.3 s and were never called
int missed = 0;
for (int i = 0; i < truth.Count; i++)
{
    var (at, st) = truth[i];
    if (st == RaceSpotter.Sides.Clear) continue;
    double end = i + 1 < truth.Count ? truth[i + 1].At : endTime;
    if (end - at < 0.3) continue;
    bool said = calls.Any(c => c.Call.Kind == RaceSpotter.Kind.Side && c.At >= at - MatchAhead && c.At <= end && c.After != RaceSpotter.Sides.Clear);
    // a hand-over: one car went as another came, the side was never clear and was already called
    var lastBefore = calls.LastOrDefault(c => c.Call.Kind == RaceSpotter.Kind.Side && c.At < at);
    if (!said && lastBefore.Call.Trigger != null && lastBefore.After != RaceSpotter.Sides.Clear && at - lastBefore.At < 30
        && !calls.Any(c => c.Call.Kind == RaceSpotter.Kind.Side && c.At > lastBefore.At && c.At < at)) said = true;
    if (!said) { missed++; if (!quiet) Console.WriteLine($"  MISSED {Clock(at)} {st} for {end - at:F1} s"); }
}

Console.WriteLine();
// A slow-car call for a car on the pit-entry road (in the pit lane, not yet marked in the pits) is a false one
int pitRoadCalls = calls.Count(c => c.Call.Kind == RaceSpotter.Kind.Hazard && pitters.Any(pc => pc.Name == c.Call.Driver && pc.PitLap > 0
                                    && Math.Abs(c.At - pc.PitRoadAt) < 30));
if (pitRoad) Console.WriteLine($"  slow-car calls for a car on the pit-entry road: {pitRoadCalls} (pit entry learnt at {spotter.PitEntry:F0} m of {track.Length:F0})");
if (pitRoad && trace) foreach (var pc in pitters) Console.WriteLine($"    pitter {pc.Name} road at {Clock(pc.PitRoadAt)}");
foreach (var (what, at, car) in hazards)
{
    var call = calls.FirstOrDefault(c => c.Call.Kind == RaceSpotter.Kind.Hazard && c.At >= at);
    Console.WriteLine(call.Call.Trigger == null
        ? $"  hazard {what} ({car.Name}) at {Clock(at)}: NOT CALLED"
        : $"  hazard {what} ({car.Name}) at {Clock(at)}: {call.Call.Trigger} at {Clock(call.At)}, {call.Call.Why}");
}
if (faster > 0 || passes.Count > 0)
{
    // A pass by a car of the faster class should have had a call before it, a pass for the place in the own class should not
    int classPasses = 0, warned = 0, ownPasses = 0, ownWarned = 0, quietPasses = 0;
    foreach (var (at, car) in passes)
    {
        bool call = calls.Any(c => c.Call.Kind == RaceSpotter.Kind.Behind && c.At <= at && at - c.At < 25);
        // the first seconds of the session are quiet by design (RaceSpotter.FasterQuietSeconds, 30 s): counted apart
        if (car.Class != me.Class && at < QuietStart) { quietPasses++; continue; }
        if (car.Class != me.Class) { classPasses++; if (call) warned++; else if (!quiet) Console.WriteLine($"  faster car NOT CALLED: {car.Name} ({car.Class}) passed at {Clock(at)}"); }
        else { ownPasses++; if (call) ownWarned++; }
    }
    Console.WriteLine($"  faster-car calls: {calls.Count(c => c.Call.Kind == RaceSpotter.Kind.Behind)}; passes by the faster class {classPasses}, called before {warned}; passes in the own class {ownPasses}, with a call before {ownWarned}; in the quiet first {QuietStart:F0} s: {quietPasses}");
    foreach (var (at, call, _) in calls.Where(c => c.Call.Kind == RaceSpotter.Kind.Behind).Take(quiet ? 0 : 12))
        Console.WriteLine($"    {Clock(at)} {call.Trigger} ({call.Why})   \"{Line(call)}\"");
}
{
    // False: a car that is not faster than the player's normal pace (5% or more); the class word for a class that is not faster
    var behindCalls = calls.Where(c => c.Call.Kind == RaceSpotter.Kind.Behind).ToList();
    bool Really(SimCar? c) => c != null && c.Pace >= me.Pace * 1.05f;
    bool AfterSpin(double at) => spinTimes.Any(s => at >= s && at - s < 30);
    var wrong = behindCalls.Where(c => !Really(CalledCar(c.Call))).ToList();
    var wrongClass = behindCalls.Where(c => c.Call.Trigger == "spot_faster_class_behind" && CalledCar(c.Call) is { } fc && fc.Pace <= me.Pace).ToList();
    foreach (var (at, call, _) in wrong.Take(quiet ? 0 : 12))
        Console.WriteLine($"    FALSE {Clock(at)} {call.Trigger} ({call.Why}){(AfterSpin(at) ? ", after the player's own accident" : "")}");
    Console.WriteLine($"  faster-car calls: {behindCalls.Count}, for a car not faster than the player's pace: {wrong.Count} ({wrong.Count(c => AfterSpin(c.At))} within 30 s after the player's own accident), "
        + $"\"faster class\" for a slower class: {wrongClass.Count}; player accidents: {spinTimes.Count}");
    Console.WriteLine($"  faster-car call -> the car within 15 m behind you: {Stats(arrivalTimes.Select(x => x * 1000).ToList())}");
}
Console.WriteLine($"  pit calls: {calls.Count(c => c.Call.Kind == RaceSpotter.Kind.Pit)} ({string.Join(", ", calls.Where(c => c.Call.Kind == RaceSpotter.Kind.Pit).Select(c => $"{c.Call.Trigger[9..]} {DriverNames.Surname(c.Call.Driver ?? "")}"))})");
Console.WriteLine();
Console.WriteLine($"  side calls: {calls.Count(c => c.Call.Kind == RaceSpotter.Kind.Side)} ({calls.Count(c => c.Call.Trigger == "spot_still_there")} still there), truth changes: {truth.Count}");
Console.WriteLine($"  onset latency (car left/right, three wide): {Stats(onsetLat)}");
Console.WriteLine($"  release latency (clear, three wide to one, includes the {RaceSpotter.ClearSettleSeconds * 1000:F0} ms settle): {Stats(clearLat)}");
Console.WriteLine($"  calls with no truth to match: {falseCalls}, overlaps of 0.3 s+ never called: {missed}");
Console.WriteLine($"  of those, car calls (not clear): {falseMiss.Count}, the car within 0.5 m of an overlap: {falseMiss.Count(m => m < 0.5f)}, "
    + $"within 1 m: {falseMiss.Count(m => m < 1f)}");
Console.WriteLine($"  alongside in the truth {alongsideTruthSeconds:F0} s, other coaches held {heldSeconds:F0} s of {endTime:F0} s");
// Chatter: side calls hard on each other's heels ("car left, clear, car left" within a second sounds broken: voice note of
// 23 October, LMU Monza, "the spotter audio is broken")
var sideTimes = calls.Where(c => c.Call.Kind == RaceSpotter.Kind.Side && c.Call.Trigger != "spot_still_there").Select(c => c.At).ToList();
int chatter = sideTimes.Zip(sideTimes.Skip(1), (x, y) => y - x).Count(g => g < 1.0);
// The flips that sound broken: a side called and cleared (or cleared and called again) within a second
static string SideOf(string trigger) => trigger.EndsWith("_left") ? "L" : trigger.EndsWith("_right") ? "R" : "";
var sideSeq = calls.Where(c => c.Call.Kind == RaceSpotter.Kind.Side && c.Call.Trigger != "spot_still_there").ToList();
int flips = 0;
for (int k = 1; k < sideSeq.Count; k++)
{
    string a1 = sideSeq[k - 1].Call.Trigger, b1 = sideSeq[k].Call.Trigger;
    bool sameSide = SideOf(a1) != "" && SideOf(a1) == SideOf(b1) && a1.StartsWith("spot_clear") != b1.StartsWith("spot_clear");
    if (sameSide && sideSeq[k].At - sideSeq[k - 1].At < 1.0) flips++;
}
Console.WriteLine($"  chatter: {chatter} side calls within 1 s of the one before (of {sideTimes.Count}); same-side flips within 1 s: {flips}");
if (args.Contains("--chatter"))
{
    var sideCalls = calls.Where(c => c.Call.Kind == RaceSpotter.Kind.Side && c.Call.Trigger != "spot_still_there").ToList();
    for (int k = 1; k < sideCalls.Count; k++)
        if (sideCalls[k].At - sideCalls[k - 1].At < 1.0)
            Console.WriteLine($"    {Clock(sideCalls[k - 1].At)} {sideCalls[k - 1].Call.Trigger} -> +{(sideCalls[k].At - sideCalls[k - 1].At) * 1000:F0} ms {sideCalls[k].Call.Trigger} ({sideCalls[k].Call.Why})");
}
timing.Sort();
Console.WriteLine($"  RaceSpotter.Update: median {timing[timing.Count / 2]:F3} ms, max {timing[^1]:F3} ms per frame");

// A faster-car call names the car first in its Why ("{name} ({class}) ...")
SimCar? CalledCar(RaceSpotter.Call call)
{
    int k = call.Why.IndexOf(" (", StringComparison.Ordinal);
    return k > 0 ? cars.FirstOrDefault(c => c.Name == call.Why[..k]) : null;
}

// The change of the truth to this state nearest to the call, within 1.5 s before it and MatchAhead after it (a predicted call);
// one that was already over 0.1 s before the call does not count
(double At, RaceSpotter.Sides State)? Match(double at, RaceSpotter.Sides after)
{
    (double At, RaceSpotter.Sides State)? best = null;
    for (int i = 0; i < truth.Count; i++)
    {
        var x = truth[i];
        if (x.State != after || x.At < at - 1.5 || x.At > at + MatchAhead) continue;
        double end = i + 1 < truth.Count ? truth[i + 1].At : double.MaxValue;
        if (x.At <= at && end < at - 0.1) continue;
        if (best == null || Math.Abs(x.At - at) < Math.Abs(best.Value.At - at)) best = x;
    }
    return best;
}

static string Stats(List<double> v)
{
    if (v.Count == 0) return "none";
    var s = v.OrderBy(x => x).ToList();
    return $"n {s.Count}, median {s[s.Count / 2]:F0} ms, p95 {s[(int)(s.Count * 0.95)]:F0} ms, max {s[^1]:F0} ms";
}

string Clock(double at) => TimeSpan.FromSeconds(at).ToString(@"mm\:ss\.ff");

string Line(RaceSpotter.Call call)
{
    var text = responses.GetRandomResponse("Max", call.Trigger);
    if (call.Driver != null && text.Contains("{0}"))
        text = text.Replace("{0}", call.Kind == RaceSpotter.Kind.Behind ? call.Driver : DriverNames.Surname(call.Driver));
    return text;
}

float Ahead(SimCar c, SimCar of)
{
    double d = (c.Distance - of.Distance) % track.Length;
    return (float)(d < 0 ? d + track.Length : d);
}

(float X, float Z) Rel(SimCar c, SimCar of)
{
    var (ax, az) = c.World(track);
    var (bx, bz) = of.World(track);
    return (ax - bx, az - bz);
}

void Step(double now)
{
    foreach (var c in cars)
    {
        float lapD = track.Wrap(c.Distance);
        float target = track.SpeedAt(lapD) * c.Pace;
        if (now < 6) target = Math.Min(target, 32f + (float)now * 3);    // the rolling start
        int lap = (int)Math.Floor(c.Distance / track.Length);
        // pits: in at 250 m before the line on the pit lap, stop 8 s at the line, out to 300 m
        if (c.PitLap > 0 && lap == c.PitLap - 1 && lapD > track.Length - 250 && !c.Pitted && now >= c.StoppedUntil)
        {
            c.InPitLane = true; c.Pitted = true; c.PitPhase = pitRoad ? PitMode.None : PitMode.DrivingIntoPits;
            c.PitRoadAt = now;
            if (trace) Console.WriteLine($"    pits  {Clock(now)} {c.Name} in");
        }
        if (c.InPitLane)
        {
            c.TargetLane = -12f;
            target = Math.Min(target, 22f);
            // the pit-lane line (with --pit-road the game only marks the car from here)
            if (c.PitPhase == PitMode.None && lapD < 100 && c.Pitted && c.InPitLane) c.PitPhase = PitMode.DrivingIntoPits;
            if (c.PitPhase == PitMode.DrivingIntoPits && lapD < 100) { c.PitPhase = PitMode.InPit; c.PitStopUntil = now + 8; }
            if (c.PitPhase == PitMode.InPit)
            {
                target = now < c.PitStopUntil ? 0 : 22f;
                if (now >= c.PitStopUntil && lapD > 40) c.PitPhase = PitMode.DrivingOutOfPits;
            }
            if (c.PitPhase == PitMode.DrivingOutOfPits && lapD > 300 && lapD < 1000) { c.InPitLane = false; c.PitPhase = PitMode.None; c.TargetLane = -3.5f; }
        }
        if (now < c.StoppedUntil) target = 0;
        else if (c.StoppedUntil > 0 && now >= c.StoppedUntil) { c.StoppedUntil = 0; c.TargetLane = 0; }

        // traffic: a slower car ahead in my lane → pass on a free side, or follow
        if (!c.InPitLane && now >= c.StoppedUntil)
        {
            SimCar? block = null; float blockGap = 25;
            foreach (var o in cars)
            {
                if (o == c || o.InPitLane) continue;
                float gap = Ahead(o, c);
                if (gap < blockGap && Math.Abs(o.Lane - c.Lane) < 2.4f) { block = o; blockGap = gap; }
            }
            if (block != null && block.Speed < target - 0.5f)
            {
                if (now >= c.NextLaneChange)
                {
                    var free = lanes.Where(l => Math.Abs(l - c.Lane) > 1 && Math.Abs(l - c.Lane) < 4.5f
                            && !cars.Any(o => o != c && !o.InPitLane && Math.Abs(o.Lane - l) < 2.4f
                                              && Math.Min(Ahead(o, c), Ahead(c, o)) < 9))
                        .OrderBy(_ => rng.Next()).ToList();
                    if (free.Count > 0) { c.TargetLane = free[0]; c.NextLaneChange = now + 2 + rng.NextDouble() * 3; }
                }
                if (Math.Abs(c.TargetLane - block.Lane) < 2.4f && blockGap < 12) target = Math.Min(target, block.Speed);
            }
            else if (now >= c.NextLaneChange && rng.NextDouble() < 0.002 * (0.3 + c.Aggression))
            {
                // drift to another lane now and then (the racing line, a defence)
                c.TargetLane = lanes[rng.Next(lanes.Length)];
                c.NextLaneChange = now + 3;
            }
        }
        float accel = target > c.Speed ? 6f : 11f;
        if (now < c.StoppedUntil) accel = 15f;
        c.Speed += Math.Clamp(target - c.Speed, -accel * (float)Dt, accel * (float)Dt);
        c.Speed = Math.Max(0, c.Speed);
        c.Distance += c.Speed * Dt;
        float lateral = c.InPitLane ? 4f : c.Spinning ? 5f : 1.6f;
        c.Lane += Math.Clamp(c.TargetLane - c.Lane, -lateral * (float)Dt, lateral * (float)Dt);
    }
}

TelemetryData Frame(double now)
{
    var order = cars.OrderByDescending(c => c.Distance).ToList();
    var parts = cars.Select(c =>
    {
        var (x, z) = c.World(track);
        if (stale > 0 && c != me)
        {
            if (!block.TryGetValue(c.Name, out var b) || now - b.At >= stale)
            {
                var (hx, hz) = c.Heading(track);
                block[c.Name] = b = (x, z, hx * c.Speed, hz * c.Speed, now);
            }
            float age = carry ? (float)(now - b.At) : 0;
            x = b.X + b.Vx * age;
            z = b.Z + b.Vz * age;
        }
        float n() => (float)((rng.NextDouble() - 0.5) * 2 * noise);
        return new ParticipantData
        {
            IsActive = true,
            Name = c.Name,
            CarClass = c.Class,
            WorldPosition = new[] { x + n(), 0f, z + n() },
            CurrentLapDistance = track.Wrap(c.Distance),
            LapsCompleted = (int)Math.Floor(c.Distance / track.Length),
            RacePosition = order.IndexOf(c) + 1,
            Speed = c.Speed,
            PitMode = c.PitPhase,
            RaceState = RaceState.Racing,
        };
    }).ToArray();
    var (fx, fz) = me.Heading(track);
    var (px, pz) = me.World(track);
    return new TelemetryData
    {
        GameState = GameState.IngamePlaying,
        SessionState = practice ? SessionState.Practice : SessionState.Race,
        RaceState = RaceState.Racing,
        PlayerName = PlayerName,
        TrackLength = track.Length,
        LapDistance = track.Wrap(me.Distance),
        LapsCompleted = (int)Math.Floor(me.Distance / track.Length),
        Position = order.IndexOf(me) + 1,
        Speed = me.Speed,
        PitMode = me.PitPhase,
        CarClass = "GT3",
        WorldPosition = new[] { px, 0f, pz },
        WorldVelocity = new[] { fx * me.Speed, 0f, fz * me.Speed },
        Participants = parts,
    };
}

sealed class SimCar
{
    public string Name = "";
    public string Class = "GT3";
    public bool IsPlayer;
    public float Pace;
    public double Distance;
    public float Lane, TargetLane;
    public float Speed;
    public float Aggression;
    public double NextLaneChange;
    public double StoppedUntil;
    public bool Spinning;
    public int PitLap;
    public double PitRoadAt = double.NaN;
    public bool Pitted, InPitLane;
    public PitMode PitPhase = PitMode.None;
    public double PitStopUntil;

    public (float X, float Z) World(Track2D t)
    {
        var (x, z, tx, tz) = t.At(t.Wrap(Distance));
        // left of the direction of travel is (-tz, tx) (RaceSpotter: forward × left > 0)
        return (x - tz * Lane, z + tx * Lane);
    }

    /// <summary>The direction of travel, the lane change included.</summary>
    public (float X, float Z) Heading(Track2D t)
    {
        var (_, _, tx, tz) = t.At(t.Wrap(Distance));
        float side = Math.Clamp(TargetLane - Lane, -1.6f, 1.6f) * (InPitLane ? 2.5f : 1f);
        float slope = Speed > 1 ? side / Speed : 0;     // lateral speed / forward speed
        float hx = tx - tz * slope, hz = tz + tx * slope;
        float len = MathF.Sqrt(hx * hx + hz * hz);
        return (hx / len, hz / len);
    }
}

/// <summary>A closed circuit through a few points (Catmull-Rom), about 4.3 km, with a hairpin and fast sweepers.</summary>
sealed class Track2D
{
    private readonly float[] _x, _z, _tx, _tz, _v;
    private const float Step = 1f;
    public float Length { get; }

    public Track2D()
    {
        (float, float)[] p =
        {
            (0, 0), (600, 0), (850, 60), (900, 300), (760, 440), (560, 380), (470, 240), (330, 230), (230, 420),
            (20, 460), (-170, 330), (-180, 110),
        };
        var dense = new List<(float X, float Z)>();
        for (int i = 0; i < p.Length; i++)
        {
            var p0 = p[(i - 1 + p.Length) % p.Length]; var p1 = p[i]; var p2 = p[(i + 1) % p.Length]; var p3 = p[(i + 2) % p.Length];
            for (int k = 0; k < 400; k++)
            {
                float u = k / 400f, u2 = u * u, u3 = u2 * u;
                float X = 0.5f * (2 * p1.Item1 + (-p0.Item1 + p2.Item1) * u + (2 * p0.Item1 - 5 * p1.Item1 + 4 * p2.Item1 - p3.Item1) * u2 + (-p0.Item1 + 3 * p1.Item1 - 3 * p2.Item1 + p3.Item1) * u3);
                float Z = 0.5f * (2 * p1.Item2 + (-p0.Item2 + p2.Item2) * u + (2 * p0.Item2 - 5 * p1.Item2 + 4 * p2.Item2 - p3.Item2) * u2 + (-p0.Item2 + 3 * p1.Item2 - 3 * p2.Item2 + p3.Item2) * u3);
                dense.Add((X, Z));
            }
        }
        // resample by arc length, every metre
        var xs = new List<float>(); var zs = new List<float>();
        float carry = 0;
        xs.Add(dense[0].X); zs.Add(dense[0].Z);
        for (int i = 1; i <= dense.Count; i++)
        {
            var a = dense[i - 1]; var b = dense[i % dense.Count];
            float seg = MathF.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Z - a.Z) * (b.Z - a.Z));
            while (carry + seg >= Step)
            {
                float f = (Step - carry) / seg;
                a = (a.X + (b.X - a.X) * f, a.Z + (b.Z - a.Z) * f);
                seg = MathF.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Z - a.Z) * (b.Z - a.Z));
                carry = 0;
                xs.Add(a.X); zs.Add(a.Z);
            }
            carry += seg;
        }
        int n = xs.Count;
        Length = n * Step;
        _x = xs.ToArray(); _z = zs.ToArray();
        _tx = new float[n]; _tz = new float[n];
        var k2 = new float[n];
        for (int i = 0; i < n; i++)
        {
            int a = (i - 1 + n) % n, b = (i + 1) % n;
            float dx = _x[b] - _x[a], dz = _z[b] - _z[a], l = MathF.Sqrt(dx * dx + dz * dz);
            _tx[i] = dx / l; _tz[i] = dz / l;
        }
        for (int i = 0; i < n; i++)
        {
            int a = (i - 5 + n) % n, b = (i + 5) % n;
            float cross = _tx[a] * _tz[b] - _tz[a] * _tx[b];
            k2[i] = MathF.Abs(MathF.Asin(Math.Clamp(cross, -1, 1))) / 10f;
        }
        // the speed: what the corner allows, braking (11 m/s²) and accelerating (6 m/s²) in between
        _v = new float[n];
        for (int i = 0; i < n; i++) _v[i] = Math.Min(75f, MathF.Sqrt(16f / Math.Max(k2[i], 1e-5f)));
        for (int pass = 0; pass < 2; pass++)
        {
            for (int i = 2 * n - 1; i >= 0; i--) { int j = i % n, nx = (i + 1) % n; _v[j] = Math.Min(_v[j], MathF.Sqrt(_v[nx] * _v[nx] + 2 * 11f * Step)); }
            for (int i = 0; i < 2 * n; i++) { int j = i % n, pv = (i - 1 + n) % n; _v[j] = Math.Min(_v[j], MathF.Sqrt(_v[pv] * _v[pv] + 2 * 6f * Step)); }
        }
    }

    public float Wrap(double d)
    {
        double w = d % Length;
        return (float)(w < 0 ? w + Length : w);
    }

    public (float X, float Z, float Tx, float Tz) At(float s)
    {
        float f = s / Step;
        int i = (int)f % _x.Length, j = (i + 1) % _x.Length;
        float u = f - MathF.Floor(f);
        return (_x[i] + (_x[j] - _x[i]) * u, _z[i] + (_z[j] - _z[i]) * u, _tx[i], _tz[i]);
    }

    public float SpeedAt(float s) => _v[(int)(s / Step) % _v.Length];
}
