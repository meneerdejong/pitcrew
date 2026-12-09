// The fastest corners as one lap (CombinedLap, GridLap, FieldLap; 12 November 2026), on laps made by formula. The numbers
// in "the night's numbers" come from the night's own version on the same laps (Server/tools/archive/combined_lap.py, printed
// by a script that builds them with the same formulas): the app and the night have to give the same lap. No game, no
// network, none of the player's data.
using System.Globalization;
using System.Text.Json;
using PitCrewSharp.Core.Coaching;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
int failed = 0, checks = 0;
void Check(string name, bool okay, string detail = "")
{
    checks++;
    if (!okay) failed++;
    Console.WriteLine($"{(okay ? "PASS" : "FAIL")} {name}{(okay || detail.Length == 0 ? "" : "  (" + detail + ")")}");
}

const int Length = 2000;
const int Size = Length / 10 + 1;
int[] brakingPoints = { 400, 1000, 1600 };      // three corners: flat out up to each, 100 m of braking, then accelerating again
int[] marks = { 37, 97, 157 };                   // where the night cuts these laps

// m/s on every 10 m edge of a lap with the given slowest speed in each of the three corners (the same as the night's tests)
double[] Speeds(double[] slowest, double[] top)
{
    var points = new List<(double D, double V)>();
    for (int i = 0; i < 3; i++) { points.Add((brakingPoints[i], top[i])); points.Add((brakingPoints[i] + 100, slowest[i])); }
    points.Insert(0, (points[^1].D - Length, points[^1].V));
    points.Add((points[1].D + Length, points[1].V));
    var v = new double[Size];
    for (int e = 0; e < Size; e++)
    {
        double d = e * 10;
        for (int i = 0; i + 1 < points.Count; i++)
            if (points[i].D <= d && d <= points[i + 1].D)
            {
                v[e] = points[i].V + (points[i + 1].V - points[i].V) * (d - points[i].D) / (points[i + 1].D - points[i].D);
                break;
            }
    }
    return v;
}

GridLap Lap(double[] slowest, double[]? top = null, (int From, int To)? traffic = null, (int From, int To)? off = null,
    string source = "session", int number = 0, bool valid = true)
{
    var v = Speeds(slowest, top ?? new[] { 60.0, 60.0, 60.0 });
    var t = new double[Size];
    for (int i = 0; i + 1 < Size; i++) t[i + 1] = t[i] + 10.0 / (0.5 * (v[i] + v[i + 1]));
    double lapTime = t[^1];
    // The night has nothing measured on the line itself and takes the neighbour's speed there
    v[0] = v[1];
    v[^1] = v[^2];
    bool[] Flags((int From, int To)? range) =>
        Enumerable.Range(0, Size).Select(e => range is var (a, b) && e * 10 >= a && e * 10 <= b).ToArray();
    return new GridLap((float)lapTime, t.Select(x => (float)x).ToArray(), v.Select(x => (float)x).ToArray(),
        Flags(off), Flags(traffic), valid, source, number);
}
double[] A(params double[] values) => values;
GridLap ByFormula(int i) => Lap(A(30 + i * 7 % 5 * 1.3, 30 + i * 3 % 7 * 0.9, 30 + i * 5 % 6 * 1.1),
    A(58.0 + i % 4, 59.0 + i * 2 % 3, 60.0 - i % 3 * 0.8), number: i);

bool Same(CombinedLap? lap, Expected want, out string detail)
{
    detail = lap == null ? "no lap" : $"combined {lap.LapTime:F4} best {lap.BestLapTime:F4} joins {lap.Joins:F4} from {lap.LapsUsed} laps; " +
        string.Join(" ", lap.Pieces.Select(p => $"[{p.From:F0} {p.Time:F4} +{p.Join:F4}]"));
    if (lap == null || lap.Pieces.Count != want.Pieces.Length) return false;
    bool same = Math.Abs(lap.LapTime - want.Combined) < 0.002 && Math.Abs(lap.BestLapTime - want.Best) < 0.002
                && Math.Abs(lap.Joins - want.Joins) < 0.002 && lap.LapsUsed == want.LapsUsed;
    for (int i = 0; i < want.Pieces.Length; i++)
        same &= (int)lap.Pieces[i].From == want.Pieces[i].From && Math.Abs(lap.Pieces[i].Time - want.Pieces[i].Time) < 0.002
                && Math.Abs(lap.Pieces[i].Join - want.Pieces[i].Join) < 0.002;
    return same;
}

// ── The night's numbers (combined_lap.py on the same laps, cut at the same edges) ──
var expectedTwoDrivers = new Expected(42.5710f, 43.6590f, 0.0010f, 2, new (int, float, float)[] { (370, 12.7690f, 0.0010f), (970, 12.7720f, 0.0000f), (1570, 17.0290f, 0.0000f) });
var expectedTwelveLaps = new Expected(42.7210f, 43.3440f, 0.0040f, 2, new (int, float, float)[] { (370, 12.7840f, 0.0030f), (970, 12.8970f, 0.0020f), (1570, 17.0360f, 0.0000f) });
var expectedSixteenClean = new Expected(41.6580f, 43.3440f, 0.0050f, 3, new (int, float, float)[] { (370, 12.3080f, 0.0010f), (970, 12.3100f, 0.0020f), (1570, 17.0360f, 0.0020f) });

var twoDrivers = new[] { Lap(A(36, 30, 30), source: "a"), Lap(A(35.8, 30, 30), source: "a", number: 1), Lap(A(30, 36, 36), source: "b"), Lap(A(30, 35.8, 35.8), source: "b", number: 1) };
var first = CombinedLap.Build(twoDrivers, marks);
Check("two drivers, each quick somewhere else: the night's lap", Same(first, expectedTwoDrivers, out string d1), d1);
Check("it is made of two laps from two sessions, and quicker than either drove", first is { LapsUsed: 2, SourcesUsed: 2 } && first.LapTime < first.BestLapTime - 0.2f
    && first.Gain > 1f && !first.Thin);
Check("the piece where the best lap leaves the most is the first corner", first?.MostGain is { From: 370f, Gain: > 0.2f });
Check("the pieces of the combined lap and their joins add up to it", first != null && Math.Abs(first.Pieces.Sum(p => p.Time + p.Join) - first.LapTime) < 0.002f);

var twelve = Enumerable.Range(0, 12).Select(ByFormula).ToList();
var second = CombinedLap.Build(twelve, marks);
Check("twelve laps with different top speeds (joins at the borders): the night's lap", Same(second, expectedTwelveLaps, out string d2), d2);
Check("every edge of it has a speed", second != null && second.Speed.Length == Size && second.Speed.All(s => s > 0f));

// Four laps that would be the quickest through a piece: two with a car close through the first piece, two across the grass
// in the second. They must not count; with nothing wrong with them, they do. (The night finds "off the road" from positions,
// a share of the piece; here it is the game's own flag, so the grass lies inside the piece.)
var spoiledOnes = new[] { Lap(A(39, 29, 29), traffic: (370, 970), number: 20), Lap(A(38.9, 29, 29), traffic: (370, 970), number: 21),
                          Lap(A(29, 39, 29), off: (980, 1560), number: 22), Lap(A(29, 38.9, 29), off: (980, 1560), number: 23) };
var third = CombinedLap.Build(twelve.Concat(spoiledOnes), marks);
Check("a pass in traffic or off the road is left out: the same lap as without those laps", Same(third, expectedTwelveLaps, out string d3), d3);
var cleanOnes = new[] { Lap(A(39, 29, 29), number: 20), Lap(A(38.9, 29, 29), number: 21), Lap(A(29, 39, 29), number: 22), Lap(A(29, 38.9, 29), number: 23) };
var fourth = CombinedLap.Build(twelve.Concat(cleanOnes), marks);
Check("the same four laps with nothing wrong with them count: the night's lap", Same(fourth, expectedSixteenClean, out string d4), d4);

// ── The rules one by one ──
var alone = CombinedLap.Build(new[] { Lap(A(30, 30, 30)) }, marks);
Check("one lap is its own combined lap, and thin", alone is { Gain: 0f, Thin: true, LapsUsed: 1 } && Math.Abs(alone.LapTime - alone.BestLapTime) < 1e-4f);
var oneDriver = CombinedLap.Build(new[] { Lap(A(36, 30, 30)), Lap(A(35.8, 30, 30), number: 1), Lap(A(30, 36, 36), number: 2), Lap(A(30, 35.8, 35.8), number: 3) }, marks);
Check("one driver alone: his own best corners make a quicker lap than he drove", oneDriver is { LapsUsed: 2, SourcesUsed: 1, Thin: false } && oneDriver.Gain > 1f);

var backed = new[] { Lap(A(36, 30, 30)), Lap(A(35.8, 30, 30), number: 1), Lap(A(30, 36, 36), number: 2), Lap(A(30, 35.8, 35.8), number: 3) };
var without = CombinedLap.Build(backed, marks)!;
var withCut = CombinedLap.Build(backed.Append(Lap(A(50, 28, 28), number: 4)), marks)!;
Check("a lone quick pass is no target (a chicane cut once)", Math.Abs(withCut.LapTime - without.LapTime) < 1e-4f);
var cutTwice = CombinedLap.Build(backed.Append(Lap(A(50, 28, 28), number: 4)).Append(Lap(A(49.8, 28, 28), number: 5)), marks)!;
Check("done twice it is a way through that corner", cutTwice.LapTime < without.LapTime - 0.3f);
var bestAlone = Lap(A(50, 36, 36), number: 9);
Check("the best lap counts whole, also where nothing backs it up",
    CombinedLap.Build(new[] { Lap(A(36, 30, 30)), Lap(A(35.8, 30, 30), number: 1), Lap(A(30, 35, 35), number: 2), bestAlone }, marks) is { } withBest
    && withBest.LapTime <= bestAlone.Time + 1e-4f);

var raced = new[] { Lap(A(30, 30, 30), traffic: (0, 2000)), Lap(A(33, 30, 30), traffic: (0, 2000), number: 1), Lap(A(30, 33, 33), traffic: (0, 2000), number: 2),
                    Lap(A(32.9, 30, 30), traffic: (0, 2000), number: 3), Lap(A(30, 32.9, 32.9), traffic: (0, 2000), number: 4) };
var onlyTraffic = CombinedLap.Build(raced, marks);
Check("a piece only driven in traffic is made of those passes, and the lap is thin", onlyTraffic is { Thin: true } && onlyTraffic.Gain > 0.1f
    && onlyTraffic.Pieces.All(p => p.Passes == 0));

var invalidQuick = Lap(A(40, 40, 40), valid: false, number: 7);      // through the pits or taken away by the game: its time is no lap time
var withInvalid = CombinedLap.Build(new[] { Lap(A(30, 30, 30)), Lap(A(30.1, 30, 30), number: 1), invalidQuick }, marks);
Check("a lap that does not count is not the best lap", withInvalid != null && Math.Abs(withInvalid.BestLapTime - Lap(A(30.1, 30, 30)).Time) < 1e-4f);
Check("no valid lap at all: no combined lap", CombinedLap.Build(new[] { invalidQuick }, marks) == null);
Check("no laps: no combined lap", CombinedLap.Build(Array.Empty<GridLap>(), marks) == null);
Check("without two borders the lap is one piece and its own combined lap", CombinedLap.Build(twelve, new[] { 37 }) is { Gain: 0f } whole && whole.Pieces.Count == 1);

float[] b = { 50f, 50f, 50f, 50f, 40f, 30f };
Check("arriving slower keeps the gap until the pass slows down by itself", CombinedLap.Slowed(b, 40f).SequenceEqual(new[] { 40f, 40f, 40f, 40f, 40f, 30f })
    && ReferenceEquals(CombinedLap.Slowed(b, 50f), b) && ReferenceEquals(CombinedLap.Slowed(b, 55f), b));
Check("while it still accelerates the gap stays under its top speed", CombinedLap.Slowed(new[] { 50f, 55f, 60f, 58f, 30f }, 45f).SequenceEqual(new[] { 45f, 50f, 55f, 55f, 30f }));
Check("what that costs (the night: 0.177778 s)", Math.Abs(CombinedLap.JoinCost(new[] { 30f, 40f }, b, 9f) - 0.177778) < 1e-5);
float[] a = { 40f, 50f, 60f, 60f };
var early = CombinedLap.Braked(a, 50f, 10f);
Check("arriving faster brakes earlier", early[^1] == 50f && Math.Abs(early[2] - MathF.Sqrt(2700f)) < 1e-4f && early[0] == 40f && early[1] == 50f
    && ReferenceEquals(CombinedLap.Braked(a, 60f, 10f), a));
Check("what that costs (the night: 0.043820 s)", Math.Abs(CombinedLap.JoinCost(a, new[] { 50f, 40f }, 10f) - 0.043820) < 1e-5);
var (total, extra, driven) = CombinedLap.Assemble(new[] { 10f, 10f, 10f },
    new[] { new[] { 40f, 44f, 48f }, new[] { 60f, 61f, 62f }, new[] { 62f, 62f, 30f, 40f } }, 9f);
Check("what a piece never loses is carried into the next", driven[1].SequenceEqual(new[] { 48f, 49f, 50f }) && driven[2].SequenceEqual(new[] { 50f, 50f, 30f, 40f })
    && extra[1] > 0 && extra[2] > 0 && Math.Abs(total - 30 - extra.Sum()) < 1e-9);
Check("the quickest pass a second one backs up", CombinedLap.TrustedFrom(new[] { 10f, 10.05f, 10.4f }) == 0 && CombinedLap.TrustedFrom(new[] { 9f, 10f, 10.05f }) == 1
    && CombinedLap.TrustedFrom(new[] { 9f }) == 0 && CombinedLap.TrustedFrom(new[] { 9f, 10f, 11f, 12f, 13f, 14f }) == 1);

// Never slower than the best lap and never quicker than the quickest pieces, on laps of any kind (a fixed seed)
var rng = new Random(12);
bool bounded = true;
for (int round = 0; round < 25 && bounded; round++)
{
    var laps = Enumerable.Range(0, rng.Next(2, 15)).Select(i => Lap(A(27 + rng.NextDouble() * 10, 27 + rng.NextDouble() * 10, 27 + rng.NextDouble() * 10),
        A(57 + rng.NextDouble() * 5, 57 + rng.NextDouble() * 5, 57 + rng.NextDouble() * 5), number: i)).ToList();
    var lap = CombinedLap.Build(laps, marks);
    float quickest = 0f;
    foreach (var (from, to) in new[] { (37, 97), (97, 157), (157, 37) })
        quickest += laps.Min(l => to > from ? l.T[to] - l.T[from] : l.Time - l.T[from] + l.T[to]);
    bounded = lap != null && lap.LapTime <= laps.Min(l => l.Time) + 1e-4f && lap.LapTime >= quickest - 1e-3f;
}
Check("never slower than the best lap, never quicker than the quickest pieces (25 sets of laps)", bounded);

// ── A driver's laps against a piece cut somewhere else (FieldLap) ──
Check("the quickest pass between two edges, clean before traffic, backed up",
    Math.Abs(CombinedLap.QuickestPass(twelve.Concat(spoiledOnes), 37, 97) - expectedTwelveLaps.Pieces[0].Time) < 0.002f
    && Math.Abs(CombinedLap.QuickestPass(twelve.Concat(cleanOnes), 37, 97) - expectedSixteenClean.Pieces[0].Time) < 0.002f);
Check("across the line too, and nothing for edges that are not on the lap",
    Math.Abs(CombinedLap.QuickestPass(twelve, 157, 37) - expectedTwelveLaps.Pieces[2].Time) < 0.002f && float.IsNaN(CombinedLap.QuickestPass(twelve, 157, 900)));

// ── The night's file, as the app reads it ──
string File(float combined, float best, string trust, int points = Size) => JsonSerializer.Serialize(new
{
    version = 1, game = "Sim", track = "Spa", variation = "GP", car = "GT3", track_length = 2000.0, trust,
    combined_lap = combined, best_lap = best, gain = best - combined, drivers = 3, drivers_used = 2, laps = 40, bin_m = 10,
    pieces = new[] { new { from = 370, to = 970, time = 12.0, join = 0.01, driver = 1 }, new { from = 970, to = 1570, time = 13.0, join = 0.0, driver = 2 },
                     new { from = 1570, to = 370, time = 15.0, join = 0.0, driver = 1 } },
    points = Enumerable.Range(0, points).Select(e => new { dist = e * 10, speed = 180.0 }).ToArray(),
});
FieldLap? Read(string json) { using var doc = JsonDocument.Parse(json); return FieldLap.Parse(doc.RootElement); }
var field = Read(File(40.01f, 40.8f, "good"));
Check("the night's file reads: lap, best lap, drivers, pieces", field is { Good: true, Drivers: 3, DriversUsed: 2, Laps: 40, Points: Size }
    && Math.Abs(field.LapTime - 40.01f) < 1e-3f && Math.Abs(field.Gain - 0.79f) < 1e-3f && field.Pieces.Count == 3
    && Math.Abs(field.Pieces[0].Time - 12.01f) < 1e-4f && field.Pieces[2] is { From: 1570f, To: 370f, Driver: 1 });
Check("a stretch of it reads in the game's seconds (the whole lap is the lap time)", field != null
    && Math.Abs(field.TimeBetween(0f, 0f) - 40.01f) < 0.01f && Math.Abs(field.TimeBetween(500f, 1500f) - 20.005f) < 0.01f
    && Math.Abs(field.TimeBetween(1500f, 500f) - 20.005f) < 0.01f && Math.Abs(field.SpeedAt(725f) - 50f) < 1e-3f);
Check("thin and behind are read and not good", Read(File(40.01f, 40.8f, "thin")) is { Good: false, Trust: "thin" } && Read(File(40.01f, 40.8f, "behind")) is { Good: false });
Check("a combined lap slower than its best lap is no file", Read(File(41f, 40.8f, "good")) == null);
Check("too few points, another version, or points that are not this lap: no file", Read(File(40.01f, 40.8f, "good", points: 20)) == null
    && Read(File(40.01f, 40.8f, "good").Replace("\"version\":1", "\"version\":2")) == null && Read(File(80f, 81f, "good")) == null
    && Read("[1,2]") == null);

Console.WriteLine();
Console.WriteLine(failed == 0 ? $"All {checks} checks passed." : $"{failed} of {checks} checks FAILED.");
return failed == 0 ? 0 : 1;

record Expected(float Combined, float Best, float Joins, int LapsUsed, (int From, float Time, float Join)[] Pieces);
