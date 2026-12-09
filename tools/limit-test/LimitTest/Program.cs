// The car's own limit (10 November 2026): the set of car limits the app ships with (CarLimits), what Jack makes of a stint
// against the car (LimitUse), Carlo's tyre window from where a car really runs (TyreWindow.FromMeasured), and Jack saying it
// in a made-up practice (CornerCoach.Limit). Synthetic laps, no database, no game.
using System.Globalization;
using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Setup;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
int failures = 0;
void Check(string label, bool ok, string detail = "")
{
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {label}{(ok || detail.Length == 0 ? "" : "  (" + detail + ")")}");
    if (!ok) failures++;
}
bool Near(float v, float target, float tol) => !float.IsNaN(v) && MathF.Abs(v - target) <= tol;

// ── The set the app ships with ──
Check("the shipped set holds a few hundred cars", CarLimits.Count >= 300, $"{CarLimits.Count}");
Check("the shipped set says when it was made", CarLimits.Generated.StartsWith("20"), CarLimits.Generated);
var gt3 = CarLimits.Find("Automobilista 2", "Porsche 992 GT3 R", "GT3_Gen2");
Check("a car many drove has its own record, with high confidence", gt3 is { FromClass: false, Confidence: LimitConfidence.High }, $"{gt3}");
if (gt3 != null)
{
    Check("a GT3 holds 1.6 to 2.0 g in a slow corner", gt3.Value(GripBand.Slow) / 9.81f is > 1.6f and < 2.0f, $"{gt3.Value(GripBand.Slow) / 9.81f:F2}");
    Check("it corners harder at 200 than at 100 km/h: downforce", gt3.LatAt(200) > gt3.LatAt(100) && gt3.HasDownforce == true,
        $"{gt3.LatAt(100):F1} -> {gt3.LatAt(200):F1}, gain {gt3.AeroGain():F3}");
    Check("it brakes harder at speed too", gt3.BrakeAt(200) > gt3.BrakeAt(100), $"{gt3.BrakeAt(100):F1} -> {gt3.BrakeAt(200):F1}");
    Check("its working tyre temperature is that of a slick (60-95 degrees)", gt3.Working is { TempFront: { Typical: > 60 and < 95 } }, $"{gt3.Working}");
}
Check("the name is found whatever the case and spaces", CarLimits.Find("automobilista 2", " porsche 992 gt3 r ", "") == gt3);
var vee = CarLimits.Find("Automobilista 2", "Formula Vee Gen2", "F-Vee_Gen2");
Check("a Formula Vee has no downforce to speak of", vee != null && vee.HasDownforce != true, $"{vee?.AeroGain():F3}");
Check("a road tyre works far below a slick's temperature (the Vee: under 60 degrees)", vee?.Working is { TempFront: { Typical: < 60 } }, $"{vee?.Working?.TempFront}");
var unknown = CarLimits.Find("Automobilista 2", "A car nobody drove yet", "GT3_Gen2");
Check("an unknown car of a known class gets the class's record", unknown is { FromClass: true, Car: "" }, $"{unknown}");
Check("an unknown game has nothing", CarLimits.Find("Some Other Game", "Porsche 992 GT3 R", "GT3_Gen2") == null);
Check("no car in the set has a limit that is no grip (under 0.4 g) with medium or high confidence",
    CarLimits.All().Where(c => c.Confidence >= LimitConfidence.Medium).All(c => float.IsNaN(c.LatAt(100)) || c.LatAt(100) > 0.4f * 9.81f),
    string.Join(", ", CarLimits.All().Where(c => c.Confidence >= LimitConfidence.Medium && c.LatAt(100) <= 0.4f * 9.81f).Select(c => c.Car)));
Check("rally games are not in the set (their grip is the surface's)",
    !CarLimits.All().Any(c => c.Game is "DiRT Rally 2.0" or "Richard Burns Rally" or "Assetto Corsa Rally"));

// ── A made-up car: 17 m/s² in slow corners, 20 in fast ones, 16 on the brakes ──
const string TestSet = """
{"version":1,"generated":"2026-11-10T00:00:00Z","cars":[
 {"game":"Test","car":"Test GT","class":"GT","sessions":40,"drivers":8,"confidence":"high","top_speed":75,
  "stint":{"slow":[17.0,30],"medium":[17.5,30],"fast":[20.0,25],"braking":[16.0,30]},
  "working":{"laps":200,"temp_front":[64.6,78.6,85.6],"temp_rear":[62.7,79.9,87.6],"pressure_front":[192.1,197.6,205.6],"pressure_rear":[189.5,197.6,208.6],"cold_below":60.0,"cold_costs":3.6},
  "lat":[[50,14.0],[70,17.0],[110,17.4],[150,18.5],[190,19.8],[230,21.0]],
  "brake":[[70,13.5],[110,15.5],[150,16.2],[190,17.0],[230,17.8]]},
 {"game":"Test","car":"Test Low","class":"GT","sessions":3,"drivers":1,"confidence":"low",
  "stint":{"slow":[17.0,3],"medium":[17.5,3],"fast":[20.0,3],"braking":[16.0,3]},"lat":[[70,17.0],[110,17.4],[150,18.5]]}],
 "classes":[{"game":"Test","class":"GT","sessions":43,"drivers":9,"confidence":"high",
  "stint":{"slow":[17.0,33],"medium":[17.5,33],"fast":[20.0,28],"braking":[16.0,33]},"lat":[[70,17.0],[110,17.4],[150,18.5],[190,19.8],[230,21.0]]}]}
""";
var set = CarLimits.ReadSet(TestSet);
var car = set.First(c => c.Car == "Test GT");
var lowCar = set.First(c => c.Car == "Test Low");
var klass = set.First(c => c.FromClass);
Check("the table is straight between its points", Near(car.LatAt(90), 17.2f, 0.01f) && Near(car.LatAt(170), 19.15f, 0.01f), $"{car.LatAt(90):F2} {car.LatAt(170):F2}");
Check("and flat outside them", Near(car.LatAt(20), 14.0f, 0.01f) && Near(car.LatAt(300), 21.0f, 0.01f));
Check("downforce: 15% more cornering at 200 than at 100", Near(car.AeroGain(), 20.1f / 17.3f - 1f, 0.01f) && car.HasDownforce == true, $"{car.AeroGain():F3}");
Check("a car not measured fast has no downforce verdict", lowCar.HasDownforce == null && float.IsNaN(lowCar.AeroGain()));
Check("the working range is read", car.Working is { Laps: 200, ColdBelow: 60f, HasTemps: true } && Near(car.Working.PressureFront!.Value.Typical, 197.6f, 0.01f));

// ── A session's corners against the car ──
// The test car holds 17.0 m/s² at 80 km/h, 17.9 at 130, 20.1 at 200 and 20.4 at 210; it stops with 14.0 at 80 and 17.2 at 200.
// A pass that asks <share> of that, as the corner coach measures it; four passes per corner make a session.
CornerRun Pass(int turn, float kph, float share, float vert = 0f, bool own = true, bool traffic = false, float brakeShare = float.NaN) => new()
{
    TurnNumber = turn, Valid = true, InTraffic = traffic,
    MinSpeed = kph / 3.6f, ExitSpeed = kph / 3.6f + 6f, EntrySpeed = kph / 3.6f + 30f,
    BrakePoint = 100f, ThrottleOn = own ? 200f : null,
    PeakLat = share * car.HoldsAt(kph, vert), PeakLatSpeed = kph / 3.6f, PeakLatVert = vert,
    PeakDecel = float.IsNaN(brakeShare) ? float.NaN : brakeShare * car.BrakeAt(kph + 100f), PeakDecelSpeed = (kph + 100f) / 3.6f,
};
List<CornerRun> Corner(int turn, float kph, float share, int passes = 4, float vert = 0f, bool own = true, bool traffic = false, float brakeShare = float.NaN) =>
    Enumerable.Range(0, passes).Select(i => Pass(turn, kph, share * (1f + 0.01f * (i - 1.5f)), vert, own, traffic, brakeShare)).ToList();
LimitVerdict Session(CarLimit? limit, params List<CornerRun>[] corners) => LimitUse.Judge(limit, corners);

var timidFast = Session(car, Corner(1, 80, 0.97f), Corner(2, 130, 0.97f), Corner(3, 200, 0.80f), Corner(4, 210, 0.82f));
Check("on the car in slow and medium corners, 81% in the two fast ones: the fast corners are weak, at 84% of the others",
    timidFast is { Kind: LimitVerdictKind.CornersWeak, Band: GripBand.Fast, Percent: > 81 and < 86 }, timidFast.ToString());
Check("the corner to start with is the fast one that asks the least of the car", LimitUse.WeakestCorner(timidFast, GripBand.Fast)?.Turn == 3);
Check("a band without a corner has none to start with", LimitUse.WeakestCorner(timidFast, GripBand.Braking) == null);
var allLow = Session(car, Corner(1, 80, 0.88f), Corner(2, 130, 0.88f), Corner(3, 200, 0.88f), Corner(4, 210, 0.88f));
Check("every kind of corner 12% under the car is the tyres or the day, not the driver: nothing said", allLow.Kind == LimitVerdictKind.None, allLow.ToString());
var oneCorner = Session(car, Corner(1, 80, 0.97f), Corner(2, 130, 0.97f), Corner(3, 200, 0.86f));
Check("one fast corner 11% behind may be a crest: not enough for a verdict", oneCorner.Kind == LimitVerdictKind.None, oneCorner.ToString());
var oneCornerFar = Session(car, Corner(1, 80, 0.97f), Corner(2, 130, 0.97f), Corner(3, 200, 0.78f));
Check("one fast corner 20% behind is", oneCornerFar is { Kind: LimitVerdictKind.CornersWeak, Band: GripBand.Fast }, oneCornerFar.ToString());
var slowWeak = Session(car, Corner(1, 80, 0.84f), Corner(5, 70, 0.86f), Corner(2, 130, 0.97f), Corner(3, 200, 0.98f));
Check("careful in the slow corners only: the slow corners are weak", slowWeak is { Kind: LimitVerdictKind.CornersWeak, Band: GripBand.Slow }, slowWeak.ToString());

// A compression: the same share of what the tyres hold is a fifth more cornering force than on the flat.
var dip = Corner(2, 130, 0.95f, vert: 3.5f);
Check("in a compression the car corners harder than its flat limit", dip[0].PeakLat > 1.1f * car.LatAt(130), $"{dip[0].PeakLat:F1} against {car.LatAt(130):F1}");
var withDip = Session(car, Corner(1, 80, 0.95f), dip, Corner(3, 200, 0.93f), Corner(4, 210, 0.94f));
Check("held against the load in the compression it is 95% like the rest, and no other corner looks weak next to it",
    withDip.Kind != LimitVerdictKind.CornersWeak && withDip.Corners.First(c => c.Turn == 2).Share is > 0.93f and < 0.97f, withDip.ToString());
Check("over a crest the car holds less than on the flat, in a compression more", car.HoldsAt(130, -3f) < car.LatAt(130) && car.HoldsAt(130, 3f) > car.LatAt(130));

var kink = Session(car, Corner(1, 80, 0.97f), Corner(2, 130, 0.97f), Corner(3, 200, 0.60f, own: false), Corner(4, 210, 0.96f));
Check("a kink driven through on the brakes for the next corner does not count", kink.Kind != LimitVerdictKind.CornersWeak && kink.Corners.All(c => c.Turn != 3), kink.ToString());
var traffic = Session(car, Corner(1, 80, 0.97f), Corner(2, 130, 0.97f), Corner(3, 200, 0.70f, traffic: true), Corner(4, 210, 0.96f));
Check("passes with a car in the way do not count", traffic.Corners.All(c => c.Turn != 3), traffic.ToString());
var fewPasses = Session(car, Corner(1, 80, 0.97f, passes: 2), Corner(2, 130, 0.97f, passes: 2), Corner(3, 200, 0.75f, passes: 2));
Check("two passes per corner are too few", fewPasses.Kind == LimitVerdictKind.None && fewPasses.Corners.Count == 0, fewPasses.ToString());

var softBrakes = Session(car, Corner(1, 80, 0.97f, brakeShare: 0.74f), Corner(2, 130, 0.97f, brakeShare: 0.76f), Corner(3, 200, 0.96f, brakeShare: 0.70f));
Check("the corners used, the hardest stops at 76% of the car: the braking is weak",
    softBrakes is { Kind: LimitVerdictKind.BrakingWeak, Band: GripBand.Braking, Percent: > 74 and < 82 }, softBrakes.ToString());
var normalBrakes = Session(car, Corner(1, 80, 0.97f, brakeShare: 0.84f), Corner(2, 130, 0.97f, brakeShare: 0.86f), Corner(3, 200, 0.96f, brakeShare: 0.85f));
Check("stops at 86% are within what a downhill zone or a cautious lap does: not weak", normalBrakes.Kind != LimitVerdictKind.BrakingWeak, normalBrakes.ToString());
var onIt = Session(car, Corner(1, 80, 0.97f, brakeShare: 0.95f), Corner(2, 130, 0.96f, brakeShare: 0.93f), Corner(3, 200, 0.95f, brakeShare: 0.94f));
Check("everything within a few percent: all of the car is used", onIt.Kind == LimitVerdictKind.AllUsed, onIt.ToString());
var onItClass = Session(klass, Corner(1, 80, 0.97f), Corner(2, 130, 0.96f), Corner(3, 200, 0.95f));
Check("with only the class's record nobody is told he uses all of the car", onItClass.Kind == LimitVerdictKind.None, onItClass.ToString());
var weakClass = Session(klass, Corner(1, 80, 0.97f), Corner(2, 130, 0.97f), Corner(3, 200, 0.80f), Corner(4, 210, 0.82f));
Check("but the class's record does show a weak kind of corner (the shape of a class is shared)", weakClass is { Kind: LimitVerdictKind.CornersWeak, Band: GripBand.Fast }, weakClass.ToString());
Check("a car few drove gives no verdict", Session(lowCar, Corner(1, 80, 0.97f), Corner(2, 130, 0.97f), Corner(3, 140, 0.70f)).Kind == LimitVerdictKind.None);
Check("no car, no verdict", Session(null, Corner(1, 80, 0.97f), Corner(2, 130, 0.97f), Corner(3, 200, 0.70f)).Kind == LimitVerdictKind.None);
Check("the share of a band against the driver's best kind of corner", Near(timidFast.RelativePercent(GripBand.Fast), timidFast.Percent, 0.01f)
      && Near(timidFast.RelativePercent(GripBand.Slow), 100f, 1.5f), $"{timidFast.RelativePercent(GripBand.Fast):F1} {timidFast.RelativePercent(GripBand.Slow):F1}");

// ── Carlo's tyre window from where the car runs ──
var slick = TyreWindow.FromMeasured(64.6f, 78.6f, 85.6f, 62.7f, 79.9f, 87.6f, 60f)!;
Check("a GT3 slick: cold under 60 (where its grip goes), hot limits as before", Near(slick.Cold, 60, 0.1f) && slick.AxleHot == TyreWindow.Default.AxleHot && slick.Overheating == TyreWindow.Default.Overheating, slick.ToString());
var road = TyreWindow.FromMeasured(38.5f, 44.9f, 55.1f, 42.8f, 50.8f, 62.4f, 35f)!;
Check("a road tyre that works at 45: cold only under 35, not under 70", Near(road.Cold, 35, 0.1f), road.ToString());
var formula = TyreWindow.FromMeasured(86.9f, 98.2f, 110.6f, 89.4f, 100.4f, 112.7f)!;
Check("a formula tyre that works at 100: cold under 82, an axle hot only from 123, overheating from 138",
    Near(formula.Cold, 81.9f, 0.2f) && Near(formula.AxleHot, 122.7f, 0.2f) && Near(formula.Overheating, 137.7f, 0.2f), formula.ToString());
var narrow = TyreWindow.FromMeasured(72f, 77f, 84f, 74f, 80f, 85f, 80f)!;
Check("a cold edge above the working temperature is not believed: cold stays 8 under typical", Near(narrow.Cold, 69f, 0.1f), narrow.ToString());
Check("temperatures in kelvin make no window", TyreWindow.FromMeasured(330, 345, 360, 330, 345, 360) == null);

// ── Jack says it: a practice on a made-up lap with a slow, a medium and a fast corner ──
var t1 = new TrackTurn { Number = 1, SegmentStart = 300, Start = 400, Apex = 440, End = 480, Left = true, AngleDeg = 90, Braked = true };
var t2 = new TrackTurn { Number = 2, SegmentStart = 1200, Start = 1280, Apex = 1320, End = 1360, Left = false, AngleDeg = 80, Braked = true };
var t3 = new TrackTurn { Number = 3, SegmentStart = 2100, Start = 2160, Apex = 2200, End = 2240, Left = true, AngleDeg = 60, Braked = true };
var map = new TrackCornerMap { TrackLength = 3000, Turns = { t1, t2, t3 } };

// One lap as samples every metre: full throttle at 60 m/s, braking into each corner, the cornering force held around the apex.
// careful: the medium corner braked 50 m early and taken 4 m/s slower (a lap that loses time there, so Jack has work).
IEnumerable<CoachSample> Lap(float slow, float medium, float fast, float decelScale = 1f, bool careful = false)
{
    (float Brake, float Apex, float End, float V, float Lat)[] corners =
    {
        (300, 440, 480, 20f, slow), careful ? (1150, 1320, 1360, 32f, medium * 0.85f) : (1200, 1320, 1360, 36f, medium), (2100, 2200, 2240, 52f, fast),
    };
    float time = 0;
    for (float d = 0; d < 3000; d += 1f)
    {
        float speed = 60, lat = 0, lon = 0, brake = 0, throttle = 1, steer = 0;
        foreach (var c in corners)
        {
            float turnIn = c.Apex - 50;
            if (d >= c.Brake && d < c.Apex)
            {
                float share = (d - c.Brake) / (c.Apex - c.Brake);
                speed = MathF.Sqrt(60 * 60 + (c.V * c.V - 60 * 60) * share);
                float decel = (60 * 60 - c.V * c.V) / (2 * (c.Apex - c.Brake));
                bool turning = d >= turnIn;
                lon = turning ? decel * (c.Apex - d) / 50f : decel * decelScale;
                brake = turning ? MathF.Max(0.06f, 0.9f * (c.Apex - d) / 50f) : 0.9f;
                throttle = 0;
                lat = turning ? c.Lat * MathF.Min(1f, (d - turnIn) / 20f) : 0;
            }
            else if (d >= c.Apex && d < c.End + 60)
            {
                float share = (d - c.Apex) / (c.End + 60 - c.Apex);
                speed = c.V + (60 - c.V) * share * 0.5f;
                lat = d < c.End ? c.Lat * (1f - 0.6f * (d - c.Apex) / (c.End - c.Apex)) : 0;
                lon = -5;
                throttle = d < c.Apex + 6 ? 0.3f : 1f;
            }
            else if (d >= c.End + 60 && d < c.End + 260)
                speed = MathF.Min(60, c.V + (60 - c.V) * 0.5f + (d - c.End - 60) * 0.1f);
            if (lat > 0) steer = (c.V < 30 ? 0.4f : 0.2f) * lat / c.Lat * (c.Brake == 1200 ? -1 : 1);
        }
        yield return new CoachSample(d, time, speed, throttle, brake, steer, speed < 30 ? 2 : speed < 45 ? 3 : 4, 0, 0, false, false,
            LatAccel: lat, LonAccel: lon);
        time += 1f / speed;
    }
}

var output = new Recorder();
var coach = new CornerCoach(output);
// decelScale: how hard the made-up driver brakes in a straight line (1 = 11.4 m/s² into the slow corner, 71% of the car).
// wobble: from the fourth lap on the medium corner is driven carefully, so Jack finds a corner to work on.
void Practice(float slow, float medium, float fast, int laps = 9, bool qualifying = false, CarLimit? limit = null, float decelScale = 1f, bool wobble = false)
{
    coach.Qualifying = qualifying;
    coach.StartSession(3000, map, CoachMode.Technique);
    coach.CarLimit = limit ?? car;
    output.Said.Clear();
    for (int lap = 0; lap < laps; lap++)
        foreach (var s in Lap(slow, medium, fast, decelScale, careful: wobble && lap >= 3))
        {
            output.Clock += 1f / MathF.Max(1f, s.Speed);
            coach.Update(s, clock: output.Clock);
        }
}
string Limits() => string.Join(" | ", output.Said.SelectMany(m => m.Phrases).Where(p => p.Key.StartsWith("cc_limit")).Select(p => p.Key + "(" + string.Join(",", p.Args.Select(Arg)) + ")"));
string Arg(object a) => a switch { Percent p => p.Value.ToString("F0"), TurnRef t => "T" + t.Turn.Number, _ => a.ToString() ?? "" };
bool SaidKey(string key) => output.Said.SelectMany(m => m.Phrases).Any(p => p.Key == key);
float PercentOf(string key, int arg = 0) => output.Said.SelectMany(m => m.Phrases).First(p => p.Key == key).Args[arg] is Percent p ? p.Value : float.NaN;

Practice(16.9f, 17.3f, 16.0f);
Check("the corners of the made-up lap are measured (three best passes with their hardest cornering)",
    new[] { 1, 2, 3 }.All(n => coach.BestRun(n) is { Valid: true } r && !float.IsNaN(r.PeakLat)),
    string.Join(", ", new[] { 1, 2, 3 }.Select(n => $"T{n} {coach.BestRun(n)?.PeakLatSpeed * 3.6f:F0} km/h {coach.BestRun(n)?.PeakLat:F1}")));
Check("Jack says the fast corners are where the car has more, with the downforce line", SaidKey("cc_limit_fast_aero"), Limits() + " / " + coach.LimitVerdictNow());
if (SaidKey("cc_limit_fast_aero"))
{
    Check("with the share in use (about 82%)", PercentOf("cc_limit_fast_aero") is > 78 and < 86, Limits());
    Check("and the corner to start with: the fast one", output.Said.SelectMany(m => m.Phrases).Any(p => p.Key == "cc_limit_corner" && p.Args[0] is TurnRef { Turn.Number: 3 }), Limits());
    Check("once in the session", output.Said.SelectMany(m => m.Phrases).Count(p => p.Key.StartsWith("cc_limit_fast")) == 1, Limits());
}
float before = SaidKey("cc_limit_fast_aero") ? PercentOf("cc_limit_fast_aero") : float.NaN;

Practice(16.9f, 17.3f, 16.0f);
Check("the next session with the same car and the same share: not said again", !output.Said.SelectMany(m => m.Phrases).Any(p => p.Key.StartsWith("cc_limit")), Limits());

Practice(16.9f, 17.3f, 17.8f);
Check("a session later the fast corner is at 91%, no longer weak: Jack still says the progress, from the old share to the new",
    SaidKey("cc_limit_progress_fast") && Near(PercentOf("cc_limit_progress_fast"), before, 0.5f) && PercentOf("cc_limit_progress_fast", 1) is > 88 and < 95, Limits() + " / " + coach.LimitVerdictNow());

Practice(16.9f, 17.3f, 19.5f);
Check("the fast corner all the way up: progress once more, before anything else", SaidKey("cc_limit_progress_fast") && !SaidKey("cc_limit_braking_aero"), Limits());

Practice(16.9f, 17.3f, 19.5f);
Check("the corners on the car's limit, the stops at two thirds of it: Jack says the brakes, with the downforce line",
    SaidKey("cc_limit_braking_aero") && PercentOf("cc_limit_braking_aero") is > 55 and < 80, Limits() + " / " + coach.LimitVerdictNow());

Practice(16.9f, 17.3f, 19.5f, decelScale: 1.5f);
Check("the stops as hard as the car's: first the progress on the brakes", SaidKey("cc_limit_progress_braking") && !SaidKey("cc_limit_all"), Limits());

Practice(16.9f, 17.3f, 19.5f, decelScale: 1.5f);
Check("on the car's limit everywhere, brakes too: Jack says the time is in the line and the exits", SaidKey("cc_limit_all"), Limits() + " / " + coach.LimitVerdictNow());

var other = new CornerCoach(output);
coach = other;
Practice(16.9f, 17.3f, 16.0f, qualifying: true);
Check("in qualifying there is no homework about the car", !output.Said.SelectMany(m => m.Phrases).Any(p => p.Key.StartsWith("cc_limit")), Limits());
coach = new CornerCoach(output);
Practice(16.9f, 17.3f, 16.0f, laps: 4);
Check("four laps are too few to say it", !output.Said.SelectMany(m => m.Phrases).Any(p => p.Key.StartsWith("cc_limit")), Limits());
coach = new CornerCoach(output);
Practice(16.9f, 17.3f, 16.0f, limit: lowCar);
Check("with a record few made Jack says nothing about the car's limit", !output.Said.SelectMany(m => m.Phrases).Any(p => p.Key.StartsWith("cc_limit")), Limits());

// ── Jack's short explanations (CornerCoachOptions.Brief) ──
string Keys() => string.Join(" ", output.Said.SelectMany(m => m.Phrases).Select(p => p.Key));
bool SaidStarting(params string[] prefixes) => output.Said.SelectMany(m => m.Phrases).Any(p => prefixes.Any(p.Key.StartsWith));
coach = new CornerCoach(output);
Practice(16.9f, 17.3f, 19.5f, wobble: true, decelScale: 1.5f);
Check("a corner that loses time: Jack starts on it, with the rung of the skill ladder it belongs to", SaidKey("cc_focus") && SaidStarting("cc_rung_"), Keys());
coach = new CornerCoach(output);
coach.Options.Brief = true;
Practice(16.9f, 17.3f, 19.5f, wobble: true, decelScale: 1.5f);
Check("with short explanations he still names the corner and what to change", SaidKey("cc_focus") && SaidStarting("cc_diag_", "cc_plan_"), Keys());
Check("and leaves out the skill ladder, what it is worth, the track notes and the overview of the lap",
    !SaidStarting("cc_rung_", "cc_worth", "cc_guide_", "cc_ov_", "cc_review_last"), Keys());

Console.WriteLine();
// ── The engine: power against engine speed, and where to shift (CarPower, 11 November 2026) ──
var engines = CarLimits.All().Where(c => c.Power != null).ToList();
Check("the shipped set holds the engines of well over a hundred cars", engines.Count >= 120, $"{engines.Count}");
Check("every engine in it is one the night called good enough to speak of", engines.All(c => c.Power!.Confidence >= LimitConfidence.Medium));
{
    // The curve's points are the middles of its steps, so the last one may lie up to a step past the top of the measurement
    var odd = engines.Where(c => c.Power!.Curve.Count < 6 || c.Power.PeakWkg <= 20f || c.Power.RpmTo < c.Power.Curve[0].Rpm
                                 || c.Power.Curve[^1].Rpm > c.Power.RpmTo + (c.Power.Curve[^1].Rpm - c.Power.Curve[^2].Rpm)).ToList();
    Check("every curve has its points, a real peak and its end near where it was measured to", odd.Count == 0,
        string.Join("; ", odd.Take(3).Select(c => $"{c.Game} / {c.Car}: {c.Power}, last point {c.Power!.Curve[^1].Rpm:0}")));
}
{
    // Every shift point the night worked out, worked out again here from the same file with the same ratios
    int pairs = 0, off = 0;
    string worst = "";
    foreach (var c in engines)
    {
        var p = c.Power!;
        foreach (int gear in p.Gears.Keys.Where(g => p.Gears.ContainsKey(g + 1)))
        {
            pairs++;
            float? mine = p.ShiftRpm(p.Gears[gear + 1] / p.Gears[gear]);
            bool has = p.NightShift.TryGetValue(gear, out int theirs);
            if (mine == null && !has || mine is { } m && has && MathF.Abs(m - theirs) <= 50f) continue;
            off++;
            worst = $"{c.Game} / {c.Car} gear {gear}: app {(mine is { } x ? x.ToString("0") : "limiter")}, night {(has ? theirs.ToString() : "limiter")}";
        }
    }
    Check($"the app finds the night's own shift points from the file with the same ratios ({pairs} gear pairs)", pairs > 400 && off == 0, $"{off} differ, e.g. {worst}");
}
var trainer = CarLimits.Power("Automobilista 2", "Formula Trainer");
Check("the Formula Trainer is past its best well before its limiter: shift 300 or more under the top in second and third",
    trainer is { Confidence: LimitConfidence.High } && trainer.Gears.ContainsKey(2) && trainer.Gears.ContainsKey(3)
    && trainer.ShiftRpm(trainer.Gears[3] / trainer.Gears[2]) is { } early23 && early23 < trainer.RpmTo - 300f, $"{trainer}");
Check("its curve's shape is the game's own torque", trainer?.FromGame == true);
var cup = CarLimits.Power("Automobilista 2", "Porsche 992 GT3 R");
Check("a 992 GT3 R pulls to the top: every gear to the limiter",
    cup != null && cup.Gears.Keys.Where(g => cup.Gears.ContainsKey(g + 1)).All(g => cup.ShiftRpm(cup.Gears[g + 1] / cup.Gears[g]) == null), $"{cup}");
Check("an engine is the car's own: a class has none, an unknown car has none",
    CarLimits.Power("Automobilista 2", "A car nobody drove yet") == null && CarLimits.All().Where(c => c.FromClass).All(c => c.Power == null));

// A made-up engine that peaks at 6000 (200 W/kg, 150 left at 7500) and one that gains to the top
const string EngineSet = """
{"version":1,"generated":"2026-11-11T00:00:00Z","cars":[
 {"game":"Test","car":"Peaky","class":"F","sessions":20,"drivers":4,"confidence":"medium","lat":[[70,17.0],[110,17.4],[150,18.5]],
  "power":{"rpm":[4000,4500,5000,5500,6000,6500,7000,7500],"wkg":[112.0,150.5,178.0,194.5,200.0,194.5,178.0,150.5],"rpm_to":7500,"peak_rpm":6000,"peak_wkg":200.0,
           "source":"fit","sessions":20,"gears":{"2":200.0,"3":155.0,"4":125.0,"5":105.0,"6":92.0},"shift":{"2":6750,"3":6650,"4":6500,"5":6400},"confidence":"high"}},
 {"game":"Test","car":"Revvy","class":"F","sessions":20,"drivers":4,"confidence":"medium","lat":[[70,17.0],[110,17.4],[150,18.5]],
  "power":{"rpm":[4000,4500,5000,5500,6000,6500,7000,7500],"wkg":[120.0,134.0,149.0,163.0,177.0,191.0,206.0,220.0],"rpm_to":7500,"peak_rpm":7500,"peak_wkg":220.0,
           "source":"torque","sessions":20,"gears":{"2":200.0,"3":155.0,"4":125.0,"5":105.0,"6":92.0},"shift":{},"confidence":"high"}},
 {"game":"Test","car":"No Engine","class":"F","sessions":2,"drivers":1,"confidence":"low","lat":[[70,17.0],[110,17.4],[150,18.5]]},
 {"game":"Test","car":"Half Engine","class":"F","sessions":2,"drivers":1,"confidence":"low","lat":[[70,17.0],[110,17.4],[150,18.5]],
  "power":{"rpm":[4000,4500,5000],"wkg":[100.0,110.0,120.0],"rpm_to":5000,"confidence":"medium"}}]}
""";
var engineSet = CarLimits.ReadSet(EngineSet);
var peaky = engineSet.First(c => c.Car == "Peaky").Power!;
var revvy = engineSet.First(c => c.Car == "Revvy").Power!;
Check("the engine is read: curve, top of the measurement, ratios, where its shape came from",
    peaky.Curve.Count == 8 && peaky.RpmTo == 7500f && peaky.Gears.Count == 5 && !peaky.FromGame && revvy.FromGame && peaky.NightShift[2] == 6750, $"{peaky}");
Check("a car without an engine record has none, and three points are no curve",
    engineSet.First(c => c.Car == "No Engine").Power == null && engineSet.First(c => c.Car == "Half Engine").Power == null);
Check("the power between two points is straight, and flat outside the curve", Near(peaky.At(5750), 197.25f, 0.01f) && peaky.At(3000) == 112f && peaky.At(9000) == 150.5f);
float wide = peaky.ShiftRpm(155f / 200f) ?? float.NaN, close = peaky.ShiftRpm(92f / 105f) ?? float.NaN;
Check("a wide step (the engine drops to 78%) is shifted near 6760", Near(wide, 6760f, 100f), $"{wide}");
Check("a close step (88%) straddles the peak tighter: near 6400, earlier than the wide one", Near(close, 6400f, 100f) && close < wide, $"{close}");
Check("an engine still gaining at the top goes to the limiter in every gear", revvy.ShiftRpm(0.775f) == null && revvy.ShiftRpm(0.9f) == null);
Check("a step that is no gear step gives no shift point", peaky.ShiftRpm(0.99f) == null && peaky.ShiftRpm(0.3f) == null && peaky.ShiftRpm(float.NaN) == null);
Check("held to 7400 the next gear would have given a fifth more; at 6000 this gear gives a quarter more",
    peaky.Edge(7400f, 0.775f) is < -0.15f and > -0.30f && peaky.Edge(6000f, 0.775f) is > 0.20f and < 0.35f, $"{peaky.Edge(7400f, 0.775f):F3} {peaky.Edge(6000f, 0.775f):F3}");

// The ratios as driven: the median of the frames under drive
var ratios = new DrivenRatios();
for (int i = 0; i < 39; i++) ratios.Add(3, 155f * 40f, 40f, 0.8f, 0f);
Check("39 frames in a gear are too few for its ratio", ratios.Of(3) == null);
for (int i = 0; i < 30; i++) ratios.Add(3, (155f + (i % 3 - 1) * 0.4f) * (30f + i), 30f + i, 1f, 0f);
for (int i = 0; i < 8; i++) ratios.Add(3, 190f * 35f, 35f, 1f, 0f);          // wheelspin: the engine ahead of the road
for (int i = 0; i < 50; i++) ratios.Add(3, 120f * 35f, 35f, 0f, 0.6f);       // braking, the clutch in: not under drive
for (int i = 0; i < 50; i++) ratios.Add(1, 400f * 14f, 14f, 1f, 0f);         // first gear
Check("the ratio of a gear is the median of its frames under drive (wheelspin and braking do not move it)", ratios.Of(3) is { } k3 && Near(k3, 155f, 0.5f), $"{ratios.Of(3)}");
Check("first gear and a gear never driven have none", ratios.Of(1) == null && ratios.Of(4) == null);
ratios.Reset();
Check("a new session starts without ratios", ratios.Of(3) == null);

// Where the driver shifts: the last frame before the next gear, with the throttle held
var watch = new ShiftWatch();
float clock = 0f;
void Run(int gear, float fromRpm, float toRpm, float seconds, float throttle = 1f, float brake = 0f, float speed = 40f)
{
    int n = (int)(seconds * 20f);
    for (int i = 0; i < n; i++, clock += 0.05f) watch.Add(clock, gear, fromRpm + (toRpm - fromRpm) * i / Math.Max(1, n - 1), speed, throttle, brake);
}
Run(3, 5000, 7000, 1.5f); Run(4, 5600, 6900, 1.5f); Run(5, 5800, 6500, 1.0f);
Check("two shifts under full throttle are seen, at the engine speed just before each", watch.Shifts.Count == 2 && watch.Shifts[0].Gear == 3 && Near(watch.Shifts[0].Rpm, 7000f, 1f)
    && watch.Shifts[1].Gear == 4 && Near(watch.Shifts[1].Rpm, 6900f, 1f), string.Join(", ", watch.Shifts));
watch.Reset();
Run(3, 5000, 7000, 1.5f); Run(0, 7000, 6000, 0.1f); Run(4, 5600, 6000, 0.5f);
Check("a moment of neutral between the gears is looked through", watch.Shifts.Count == 1 && watch.Shifts[0] == (3, 7000f), string.Join(", ", watch.Shifts));
watch.Reset();
Run(3, 5000, 6200, 1.0f); Run(3, 6200, 6300, 0.3f, throttle: 0.4f); Run(4, 5000, 5200, 0.5f);       // lifted before the shift: a corner, not a shift point
Run(4, 5200, 6800, 1.0f); Run(3, 7500, 7000, 0.5f, throttle: 0f, brake: 0.8f);                       // a downshift
Run(3, 5000, 5500, 0.2f); Run(4, 4300, 4400, 0.5f);                                                    // full throttle for 0.2 s only
Run(2, 5000, 7000, 1.0f, speed: 8f); Run(3, 5400, 5600, 0.5f, speed: 8f);                              // crawling (the pit lane)
Check("a lift before the shift, a downshift, a blip of throttle and the pit lane are no shift points", watch.Shifts.Count == 0, string.Join(", ", watch.Shifts));

// The driver's shifting against the engine, in power given away
float? PeakyRatio(int gear) => peaky.Gears.TryGetValue(gear, out float a) && peaky.Gears.TryGetValue(gear + 1, out float b) ? b / a : null;
List<(int, float)> Shifted(params (int Gear, float Rpm, int Times)[] groups) => groups.SelectMany(g => Enumerable.Range(0, g.Times).Select(i => (g.Gear, g.Rpm + (i % 3 - 1) * 20f))).ToList();
var late = ShiftAdvice.Judge(peaky, PeakyRatio, Shifted((2, 7400, 4), (3, 7400, 6)));
Check("gears held to 7400 on an engine past its best at 6700: late, with the gear shifted most as the example",
    late is { Kind: ShiftVerdictKind.Late, Gear: 3, Shifts: 6 } && Near(late.BestRpm, 6650f, 120f) && Near(late.DrivenRpm, 7400f, 25f) && late.Cost > 0.10f, late.ToString());
var fine = ShiftAdvice.Judge(peaky, PeakyRatio, Shifted((2, 6900, 5), (3, 6800, 5)));
Check("150 rpm past the point on a flat stretch of the curve costs nothing worth a word", fine.Kind == ShiftVerdictKind.None, fine.ToString());
var soon = ShiftAdvice.Judge(peaky, PeakyRatio, Shifted((2, 5600, 6), (3, 5700, 4)));
Check("shifted at 5600 with the engine still climbing: early, the engine pulls to 6760", soon is { Kind: ShiftVerdictKind.Early, Gear: 2 } && Near(soon.BestRpm, 6760f, 100f) && soon.Cost > 0.10f, soon.ToString());
var shortShift = ShiftAdvice.Judge(revvy, PeakyRatio, Shifted((2, 6000, 5), (3, 6000, 5)));
Check("an engine that gains to the top, shifted at 6000: early, and the target stays under the top of the measurement",
    shortShift is { Kind: ShiftVerdictKind.Early } && shortShift.BestRpm < revvy.RpmTo - 99f && shortShift.BestRpm > 7300f, shortShift.ToString());
Check("the same engine taken to 7400 is right", ShiftAdvice.Judge(revvy, PeakyRatio, Shifted((2, 7400, 5), (3, 7420, 5))).Kind == ShiftVerdictKind.None);
var capped = ShiftAdvice.Judge(revvy, PeakyRatio, Shifted((2, 6000, 5), (3, 6000, 5)), maxRpm: 7200f);
Check("nobody is sent past 97% of the game's own maximum engine speed", capped.Kind == ShiftVerdictKind.Early && Near(capped.BestRpm, 0.97f * 7200f, 1f), capped.ToString());
Check("and a driver already shifting just under that maximum is right", ShiftAdvice.Judge(revvy, PeakyRatio, Shifted((2, 6900, 5), (3, 6900, 5)), maxRpm: 7200f).Kind == ShiftVerdictKind.None);
Check("seven shifts are too few to call a habit", ShiftAdvice.Judge(peaky, PeakyRatio, Shifted((2, 7400, 3), (3, 7400, 4))).Kind == ShiftVerdictKind.None);
Check("a gear shifted twice does not count, and without it the session has too few", ShiftAdvice.Judge(peaky, PeakyRatio, Shifted((2, 7400, 2), (3, 7400, 7))).Kind == ShiftVerdictKind.Late
    && ShiftAdvice.Judge(peaky, PeakyRatio, Shifted((2, 7400, 2), (3, 7400, 7))).Shifts == 7);
Check("late in one gear and early in another is no habit to name", ShiftAdvice.Judge(peaky, PeakyRatio, Shifted((2, 7400, 5), (3, 5600, 5))).Kind == ShiftVerdictKind.None);
Check("gears without a known ratio cannot be judged", ShiftAdvice.Judge(peaky, _ => null, Shifted((2, 7400, 5), (3, 7400, 5))).Kind == ShiftVerdictKind.None);

// What Carlo says when asked: one of four shapes
Check("no ratios known: no plan", ShiftPlan.From(new List<(int, float?)>()).Kind == ShiftPlanKind.Unknown);
Check("every gear to the limiter", ShiftPlan.From(new List<(int, float?)> { (2, null), (3, null), (4, null) }).Kind == ShiftPlanKind.Limiter);
Check("two shift points 100 apart are one number, the lower, to the hundred",
    ShiftPlan.From(new List<(int, float?)> { (2, 6400f), (3, 6300f) }) == new ShiftPlan(ShiftPlanKind.One, 0, 6300, 0));
Check("the low gears to the limiter, the top ones early: from that gear up",
    ShiftPlan.From(new List<(int, float?)> { (2, null), (3, null), (4, 8750f), (5, 8700f) }) == new ShiftPlan(ShiftPlanKind.FromGear, 4, 8700, 0));
Check("shift points far apart: the low gears' and the high gears'",
    ShiftPlan.From(new List<(int, float?)> { (2, 7250f), (3, 7150f), (4, 6950f), (5, 6950f) }) == new ShiftPlan(ShiftPlanKind.Spread, 0, 7300, 7000));
Check("an engine speed is said to the hundred, a fifty upward", ShiftPlan.Hundred(6449f) == 6400 && ShiftPlan.Hundred(6450f) == 6500 && ShiftPlan.Hundred(8650f) == 8700);

// ── What the car can do on a track: the night's ideal lap (IdealLap, 11 November 2026) ──
{
    // A made-up lap of 3 km: 60 points, 200 km/h with one corner at 90 km/h around 1500 m
    string Night(string trust = "good", double ideal = 60.0, double driven = 62.0, double clock = 62.31, int version = 1, int points = 60)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append($"{{\"version\":{version},\"trust\":\"{trust}\",\"ideal_lap\":{ideal.ToString(CultureInfo.InvariantCulture)},");
        sb.Append($"\"driven_lap\":{driven.ToString(CultureInfo.InvariantCulture)},\"reference_lap\":{clock.ToString(CultureInfo.InvariantCulture)},");
        sb.Append("\"level\":1.04,\"track_length\":3000.0,\"corners\":[{\"dist\":1525.0,\"from\":1205.0,\"to\":1995.0,\"car\":90.0,\"fast\":84.0,");
        sb.Append("\"gain\":0.42,\"gain_in\":0.12,\"gain_out\":0.30},{\"dist\":2000.0,\"car\":0,\"fast\":80}],\"points\":[");
        for (int i = 0; i < points; i++)
        {
            float d = 25f + 50f * i;
            float speed = MathF.Abs(d - 1525f) <= 25f ? 90f : MathF.Abs(d - 1525f) <= 125f ? 140f : 200f;
            sb.Append($"{(i > 0 ? "," : "")}{{\"dist\":{d.ToString(CultureInfo.InvariantCulture)},\"speed\":{speed.ToString(CultureInfo.InvariantCulture)}}}");
        }
        return sb.Append("]}").ToString();
    }
    IdealLap? Read(string json) { using var doc = System.Text.Json.JsonDocument.Parse(json); return IdealLap.Parse(doc.RootElement); }

    var ideal = Read(Night());
    Check("the night's ideal lap reads", ideal is { Good: true, Points: 60 }, $"{ideal?.Trust}");
    if (ideal != null)
    {
        // The night times both laps along the line (60.0 and 62.0); the quick laps' own clock (62.31) sets the scale
        Check("its times are on the game's own clock", Near(ideal.QuickLapTime, 62.31f, 0.01f) && Near(ideal.LapTime, 60f * 62.31f / 62f, 0.01f),
            $"{ideal.LapTime:F3} / {ideal.QuickLapTime:F3}");
        Check("the speed at a point is the night's, in m/s", Near(ideal.SpeedAt(1525f), 25f, 0.01f) && Near(ideal.SpeedAt(525f), 200f / 3.6f, 0.01f));
        Check("between two points it lies between them", ideal.SpeedAt(1550f) is > 25f and < 140f / 3.6f, $"{ideal.SpeedAt(1550f):F1}");
        Check("the slowest between two places is the corner that lies there", Near(ideal.SlowestBetween(1300f, 1800f), 25f, 0.01f));
        Check("a stretch without the corner does not see it", Near(ideal.SlowestBetween(200f, 900f), 200f / 3.6f, 0.01f));
        Check("a stretch across the start line is read round the lap", Near(ideal.SlowestBetween(2800f, 300f), 200f / 3.6f, 0.01f)
            && Near(ideal.SlowestBetween(2800f, 1600f), 25f, 0.01f));
        Check("a place past the end of the lap is the same place a lap earlier", Near(ideal.SpeedAt(3000f + 1525f), 25f, 0.01f));
        Check("a corner without a speed is left out, the other keeps its two halves",
            ideal.Corners is [{ CarKph: 90f, FastKph: 84f, Gain: 0.42f, GainIn: 0.12f, GainOut: 0.30f }], $"{ideal.Corners.Count}");
    }
    Check("a lap the night does not trust is read but not good", Read(Night("thin")) is { Good: false } && Read(Night("refuted")) is { Good: false });
    Check("another version, too few points or an ideal slower than the quick laps is no ideal lap",
        Read(Night(version: 2)) == null && Read(Night(points: 40)) == null && Read(Night(ideal: 63.0)) == null && Read("{\"version\":1}") == null);
    Check("two clocks too far apart are not used to scale", Read(Night(clock: 80.0)) is { } apart && Near(apart.QuickLapTime, 62f, 0.01f));
}

// ── The setup test (9 December 2026): did Carlo's change help? ──
{
    var change = new SetupChange(SetupParam.AntiRollBar, Axle.Front, Adjust.Down, Symptom.ExitWheelspin, 1f, 2);
    var rng = new Random(7);
    // Four corners of 5, 6, 7 and 8 s, a pass spreading about 0.05 s
    IEnumerable<CornerRun> TestLap(int lap, float shift) => Enumerable.Range(1, 4).Select(turn =>
        new CornerRun { TurnNumber = turn, Lap = lap, Valid = true, CornerTime = 4 + turn + shift + (float)(rng.NextDouble() - 0.5) * 0.1f, ExitTime = 0 });
    SetupTest TestRun(float shift, string? before, string? after, int lapsAfter = SetupTest.LapsToJudge)
    {
        var earlier = Enumerable.Range(0, 3).SelectMany(l => TestLap(l, 0)).ToList();
        var test = new SetupTest(change, before, 0, earlier);
        foreach (var r in Enumerable.Range(3, 3).SelectMany(l => TestLap(l, 0))) test.AddRun(0, r);
        test.NewStint(1, after);
        foreach (var r in Enumerable.Range(10, lapsAfter).SelectMany(l => TestLap(l, shift))) test.AddRun(1, r);
        if (test.ReadyToJudge) test.Judge();
        return test;
    }
    var better = TestRun(-0.15f, "P5", "P4");
    Check("setup test: a change seen in the car (P5 -> P4) and 0.6 s quicker over four corners is 'keep it'",
        better is { State: SetupTestState.Done, Verdict: SetupTestVerdict.Better, SeenChanged: true, Corners.Count: 4 } && Near(better.LapDifference, -0.6f, 0.08f),
        $"{better.Verdict} {better.LapDifference:F3} ± {better.LapNoise:F3}");
    var worse = TestRun(0.15f, null, null);
    Check("setup test: a setting PitCrew cannot see is measured anyway, and slower is 'put it back'",
        worse is { Verdict: SetupTestVerdict.Worse, SeenChanged: null }, $"{worse.Verdict} {worse.LapDifference:F3}");
    var same = TestRun(0f, "P5", "P4");
    Check("setup test: nothing changed in the times is 'can't tell', not better or worse (the stint floor)",
        same.Verdict == SetupTestVerdict.Unclear, $"{same.Verdict} {same.LapDifference:F3} ± {same.LapNoise:F3}");
    var tiny = TestRun(-0.01f, "P5", "P4");
    Check("setup test: a hundredth a corner is within what a stint changes by itself", tiny.Verdict == SetupTestVerdict.Unclear,
        $"{tiny.Verdict} {tiny.LapDifference:F3} ± {tiny.LapNoise:F3}");

    var notIn = new SetupTest(change, "P5", 0, TestLap(0, 0));
    Check("setup test: the same value at the next stint means the change is not in the car", notIn.NewStint(1, "p5 ") == SetupTestState.NotInCar);
    notIn.AddRun(1, TestLap(1, 0).First());
    Check("setup test: passes while it is not in count as 'before'", notIn.PassesBefore == 5 && notIn.PassesAfter == 0, $"{notIn.PassesBefore}/{notIn.PassesAfter}");
    Check("setup test: once it is in, the next stint measures", notIn.NewStint(2, "P4") == SetupTestState.Measuring && notIn.AfterStint == 2);

    var short_ = TestRun(-0.15f, "P5", "P4", lapsAfter: 2);
    Check("setup test: two laps after is not judged on the track", short_.State == SetupTestState.Measuring);
    short_.NewStint(2, "P4");
    Check("setup test: the stint after ended with two laps: too few passes to judge", short_ is { State: SetupTestState.Done, Verdict: SetupTestVerdict.TooFew },
        $"{short_.Verdict}");

    var dirty = new SetupTest(change, null, 0, TestLap(0, 0).Select(r => { r.Valid = false; return r; }));
    Check("setup test: passes that did not count are left out", dirty.PassesBefore == 0);
}

Console.WriteLine(failures == 0 ? "All checks passed." : $"{failures} check(s) FAILED.");
return failures == 0 ? 0 : 1;

/// <summary>Jack's output for the test: what he said, in order; speech takes four seconds.</summary>
sealed class Recorder : ICornerCoachOutput
{
    public List<CoachMessage> Said { get; } = new();
    public float Clock;
    public float Estimate(CoachMessage message) => 4f;
    public void Prepare(CoachMessage message) { }
    public void Say(CoachMessage message) => Said.Add(message);
    public void Cue(CueWord word) { }
    public void CueWindow(bool active) { }
    public void MapReady(TrackCornerMap map) { }
    public void Log(string text) { if (Environment.GetEnvironmentVariable("LIMIT_TEST_LOG") == "1") Console.WriteLine("    log: " + text); }
}
