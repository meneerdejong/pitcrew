// Where the game takes the lap (TrackVerdicts, CornerCoach.Verdicts; 13 November 2026), on a made-up track: reading the
// night's file, laying the lost laps on the corners of a map, which corners stand out, finding a layout in the folder, and
// what Jack answers when asked, in every language. No game, no network, none of the player's data. The line in the
// overview and the line after a lost lap need a driven session: tools/corner-coach-sim replays one with --reference.
using System.Globalization;
using System.Text.Json;
using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
int failed = 0, checks = 0;
void Check(string name, bool okay, string detail = "")
{
    checks++;
    if (!okay) failed++;
    Console.WriteLine($"{(okay ? "PASS" : "FAIL")} {name}{(okay || detail.Length == 0 ? "" : "  (" + detail + ")")}");
}

// ── A track of 6000 m with eight corners; the third and fourth are one chicane (seven corners to the driver) ──
const float Length = 6000f;
TrackTurn Turn(int number, float start, float end, int part = 0, int size = 0) => new()
{
    // A corner's stretch starts just before its brake point; the second part of a chicane starts where the first ends
    Number = number, Start = start, End = end, Apex = (start + end) / 2f, SegmentStart = part > 1 ? start - 15f : start - 120f,
    Braked = true, MinSpeedKph = 90f, GroupPart = part, GroupSize = size, GroupedWithNext = part == 1,
};
TrackCornerMap Map() => new()
{
    TrackLength = Length,
    Turns =
    {
        Turn(1, 300, 400), Turn(2, 1000, 1100), Turn(3, 1900, 1960, 1, 2), Turn(4, 1990, 2050, 2, 2), Turn(5, 3200, 3320),
        Turn(6, 3900, 4000), Turn(7, 4600, 4700), Turn(8, 5300, 5400),
    },
};
var map = Map();

string File(IEnumerable<(double At, int Driver)> lost, int laps = 200, int kept = 0, int fourLost = 0, string? wheels = "terrain",
    bool verdict = true, bool withLostAt = true, double length = Length, int version = 1, string variation = "GP")
{
    var list = lost.ToList();
    var doc = new Dictionary<string, object?>
    {
        ["version"] = version, ["game"] = "Made Up Sim", ["track"] = "Made Up Ring", ["variation"] = variation, ["drivers"] = 6,
        ["track_length"] = length, ["laps"] = laps + 10, ["laps_judged"] = laps, ["verdict_known"] = verdict, ["lost"] = list.Count,
        ["wheels_from"] = wheels, ["four_off"] = new Dictionary<string, object?> { ["kept"] = kept, ["lost"] = fourLost, ["lost_share"] = null },
        ["edge_points"] = null,
    };
    if (withLostAt) doc["lost_at"] = list.Select(l => new object[] { l.At, l.Driver }).ToArray();
    return JsonSerializer.Serialize(doc);
}
TrackVerdicts? Read(string json) { using var doc = JsonDocument.Parse(json); return TrackVerdicts.Parse(doc.RootElement); }
IEnumerable<(double, int)> Many(double at, int count, params int[] drivers) =>
    Enumerable.Range(0, count).Select(i => (at + i * 1.5, drivers[i % drivers.Length]));

// ── Reading the night's file ──
var busy = Many(1040, 12, 1, 2, 3).Concat(Many(2010, 8, 2, 4)).Concat(Many(3260, 3, 5)).Concat(new[] { (700.0, 1), (2700.0, 3) }).ToList();
var read = Read(File(busy, kept: 90, fourLost: 10));
Check("the file reads: laps, lost laps one by one, drivers", read is { Laps: 200, Lost: 25, Drivers: 6, Known: true } && read.LostAt.Count == 25
    && read.Game == "Made Up Sim" && read.Variation == "GP", read == null ? "null" : $"{read.Laps} {read.Lost} {read.LostAt.Count}");
Check("the share of the laps the game took", read != null && Math.Abs(read.LostShare - 0.125f) < 1e-4f);
Check("four wheels off costs the lap in a tenth of the cases", read?.FourOffLostShare is float tenth && Math.Abs(tenth - 0.1f) < 1e-4f);
Check("too few four-wheel excursions give no share", Read(File(busy, kept: 9, fourLost: 10))?.FourOffLostShare == null);
Check("where nothing tells how many wheels were off, there is no share", Read(File(busy, kept: 90, fourLost: 10, wheels: null)) is { FourOffLostShare: null, FourKept: 0 });
Check("a game that gave no verdict there is no file to use", Read(File(busy, verdict: false)) == null);
Check("a file from before the lost laps were kept one by one is not used", Read(File(busy, withLostAt: false)) == null);
Check("another version of the file is not read", Read(File(busy, version: 2)) == null);
Check("a place that is not on the lap is left out", Read(File(busy.Append((99999.0, 1)).Append((-5.0, 1))))?.Lost == 25);
Check("a handful of laps is not enough to say anything", Read(File(busy, laps: 12)) is { Known: false });

// ── A place on the lap and its corner ──
Check("in a corner: that corner", TrackVerdicts.TurnOf(map, 350f)?.Number == 1 && TrackVerdicts.TurnOf(map, 1050f)?.Number == 2);
Check("in the braking zone before it: that corner", TrackVerdicts.TurnOf(map, 200f)?.Number == 1);
Check("running wide on the way out: still that corner", TrackVerdicts.TurnOf(map, 1100f + 140f)?.Number == 2);
Check("far down the straight after it: no corner", TrackVerdicts.TurnOf(map, 1100f + 200f) == null && TrackVerdicts.TurnOf(map, 2700f) == null);
Check("the second part of a chicane counts as its first", TrackVerdicts.TurnOf(map, 2020f)?.Number == 3 && TrackVerdicts.TurnOf(map, 2100f)?.Number == 3);
Check("before the first brake point, across the line: the last corner's stretch, too far past it", TrackVerdicts.TurnOf(map, 50f) == null);
Check("just after the last corner", TrackVerdicts.TurnOf(map, 3400f)?.Number == 5);

// ── Which corners stand out ──
var spots = read!.Spots(map);
Check("two corners stand out, the one with the most lost laps first", spots.Count == 2 && spots[0] is { Lost: 12, Drivers: 3 } && spots[0].Turn.Number == 2
    && spots[1] is { Lost: 8, Drivers: 2 } && spots[1].Turn.Number == 3, string.Join(", ", spots.Select(s => $"T{s.Turn.Number} {s.Lost}/{s.Drivers}")));
Check("the share is of all the laps lost on the track", Math.Abs(spots[0].Share - 12f / 25f) < 1e-4f);
Check("one driver who keeps losing laps in one place is his habit, not the game's",
    Read(File(Many(1040, 14, 7).Concat(Many(3260, 2, 1, 2))))!.Spots(map).Count == 0);
Check("a few laps lost on the whole track say nothing about where", Read(File(Many(1040, 8, 1, 2, 3)))!.Spots(map).Count == 0);
var even = new[] { 350, 1040, 2010, 3260, 3950, 4650, 5350 }.SelectMany(at => Many(at, 4, 1, 2)).ToList();
Check("spread evenly over the corners: none stands out", Read(File(even))!.Spots(map).Count == 0);
// With few corners a share of 15 % is nothing special: a corner has to take a quarter more than its even part
var fewCorners = new TrackCornerMap { TrackLength = Length, Turns = { Turn(1, 300, 400), Turn(2, 1000, 1100), Turn(3, 3200, 3320), Turn(4, 5300, 5400) } };
var nearlyEven = Many(350, 7, 1, 2).Concat(Many(1040, 7, 1, 2)).Concat(Many(3260, 6, 1, 2)).Concat(Many(5350, 5, 1, 2)).ToList();
Check("four corners that each lose their part (28 % at most): none stands out", Read(File(nearlyEven))!.Spots(fewCorners).Count == 0);
var onePeak = Many(350, 12, 1, 2).Concat(Many(1040, 5, 1, 2)).Concat(Many(3260, 4, 1, 2)).Concat(Many(5350, 4, 1, 2)).ToList();
Check("four corners, one with nearly half: that one", Read(File(onePeak))!.Spots(fewCorners) is { Count: 1 } single && single[0].Turn.Number == 1);
var all = read.PerCorner(map);
Check("every corner is weighed, a chicane once, also the corners where no lap was lost",
    all.Count == 7 && all.Select(s => s.Turn.Number).SequenceEqual(new[] { 1, 2, 3, 5, 6, 7, 8 }) && all[0].Lost == 0 && all[1].Lost == 12 && all[2].Lost == 8
    && all[3].Lost == 3 && all.Sum(s => s.Lost) == 23, string.Join(", ", all.Select(s => $"T{s.Turn.Number} {s.Lost}")));
Check("a map of another layout gets nothing", Read(File(busy, length: 6600))!.Spots(map).Count == 0 && read.Spots(null).Count == 0);
var longer = Map();
longer.TrackLength = 6012f;       // the same layout, measured a few metres longer by this session
Check("a few metres of difference in length is the same layout", read.Spots(longer).Count == 2);

// ── Finding the layout in the folder ──
string folder = Path.Combine(Path.GetTempPath(), "pitcrew-lost-laps-test-" + Guid.NewGuid().ToString("N"));
try
{
    string limits = Path.Combine(folder, "track-limits");
    Directory.CreateDirectory(Path.Combine(limits, "Made_Up_Sim", "Made_Up_Ring"));
    Directory.CreateDirectory(Path.Combine(limits, "Made_Up_Sim", "Lonely_Ring"));
    System.IO.File.WriteAllText(Path.Combine(limits, "Made_Up_Sim", "Made_Up_Ring", "GP.json"), File(busy));
    System.IO.File.WriteAllText(Path.Combine(limits, "Made_Up_Sim", "Made_Up_Ring", "Short.json"), File(Many(350, 11, 1, 2), variation: "Short"));
    System.IO.File.WriteAllText(Path.Combine(limits, "Made_Up_Sim", "Lonely_Ring", "_.json"), File(Many(350, 11, 1, 2), variation: ""));
    object Line(string track, string variation, string file) =>
        new Dictionary<string, object> { ["game"] = "Made Up Sim", ["track"] = track, ["variation"] = variation, ["file"] = file };
    System.IO.File.WriteAllText(Path.Combine(limits, "index.json"), JsonSerializer.Serialize(new Dictionary<string, object>
    {
        ["version"] = 1,
        ["layouts"] = new[]
        {
            Line("Made Up Ring", "GP", "Made_Up_Sim/Made_Up_Ring/GP.json"), Line("Made Up Ring", "Short", "Made_Up_Sim/Made_Up_Ring/Short.json"),
            Line("Lonely Ring", "", "Made_Up_Sim/Lonely_Ring/_.json"), Line("Gone Ring", "", "Made_Up_Sim/Gone_Ring/_.json"),
            Line("Sly Ring", "", "../outside.json"),
        },
    }));
    var store = new ReferenceLapStore(folder);
    Check("the layout is found by the names the game gives, whatever the capitals", store.LoadTrackVerdicts("made up sim", "MADE UP RING", "gp") is { Lost: 25 });
    Check("each layout has its own file", store.LoadTrackVerdicts("Made Up Sim", "Made Up Ring", "Short") is { Lost: 11, Variation: "Short" });
    Check("a layout that is not listed, with two to choose from: nothing", store.LoadTrackVerdicts("Made Up Sim", "Made Up Ring", "Oval") == null);
    Check("a track with one layout is found under another layout name", store.LoadTrackVerdicts("Made Up Sim", "Lonely Ring", "Full") is { Lost: 11 });
    Check("another game, another track, a listed file that is gone: nothing",
        store.LoadTrackVerdicts("Other Sim", "Made Up Ring", "GP") == null && store.LoadTrackVerdicts("Made Up Sim", "No Ring", "") == null
        && store.LoadTrackVerdicts("Made Up Sim", "Gone Ring", "") == null);
    Check("a file name that points outside the folder is not opened", store.LoadTrackVerdicts("Made Up Sim", "Sly Ring", "") == null);
    Check("a folder without the night's list: nothing", new ReferenceLapStore(Path.Combine(folder, "none")).LoadTrackVerdicts("Made Up Sim", "Made Up Ring", "GP") == null);
}
finally
{
    try { Directory.Delete(folder, recursive: true); } catch (IOException) { }
}

// ── What Jack answers when asked ──
CornerCoach Coach(TrackVerdicts? verdicts, TrackCornerMap? withMap, bool brief = false)
{
    var coach = new CornerCoach(new Quiet());
    coach.Options.Brief = brief;
    coach.StartSession(Length, withMap, CoachMode.Technique);
    coach.SetTrackVerdicts(verdicts);
    return coach;
}
string Keys(CoachMessage m) => string.Join("+", m.Phrases.Select(p => p.Key));

var two = Coach(read, Map()).WhereLapsAreTaken();
Check("asked, two corners that are close in count: both, in the order driven, and how strict the game is",
    Keys(two) == "talk_limits_two+talk_limits_four" && two.Phrases[0].Args[0] is TurnRef { Turn.Number: 2 } && two.Phrases[0].Args[1] is TurnRef { Turn.Number: 3 }
    && two.Phrases[1].Args[0] is Percent { Value: 10f }, two.ToString());
var oneCorner = Read(File(Many(1040, 14, 1, 2, 3).Concat(Many(2010, 5, 2, 4)).Concat(Many(3260, 6, 5, 6)), kept: 3, fourLost: 2))!;
var one = Coach(oneCorner, Map()).WhereLapsAreTaken();
Check("asked, one corner well ahead of the next: that corner and its share, no word on strictness without enough to tell",
    Keys(one) == "talk_limits_one" && one.Phrases[0].Args[0] is TurnRef { Turn.Number: 2 } && one.Phrases[0].Args[1] is Percent { Value: 56f }, one.ToString());
var spread = Coach(Read(File(even, laps: 400)), Map()).WhereLapsAreTaken();
Check("asked, no corner stands out: that, with the share of all laps the game took",
    Keys(spread) == "talk_limits_spread" && spread.Phrases[0].Args[0] is Percent { Value: 7f }, spread.ToString());
Check("asked, nothing lost in a lot of laps: none, not a made-up percent", Coach(Read(File(Array.Empty<(double, int)>(), laps: 300)), Map()).WhereLapsAreTaken()
    is { } clean && Keys(clean) == "talk_limits_spread" && clean.Phrases[0].Args[0] is Percent { Value: 0f });
Check("asked without the night's file, or with too few laps in it: he cannot tell yet",
    Keys(Coach(null, Map()).WhereLapsAreTaken()) == "talk_limits_unknown" && Keys(Coach(Read(File(busy, laps: 12)), Map()).WhereLapsAreTaken()) == "talk_limits_unknown");
Check("asked before there is a map of the corners: he cannot tell yet", Keys(Coach(read, null).WhereLapsAreTaken()) == "talk_limits_unknown");
Check("short explanations: the corners, not the share of four wheels off", Keys(Coach(read, Map(), brief: true).WhereLapsAreTaken()) == "talk_limits_two");
Check("the corners Jack knows: only with the night's file and a map", Coach(read, Map()).VerdictSpots().Count == 2 && Coach(null, Map()).VerdictSpots().Count == 0);

// ── Every line in every language: all the fields filled, nothing left over ──
var sample = Map();
var samples = new (string Key, object[] Args)[]
{
    ("cc_ov_limits", new object[] { new TurnRef(sample.Turns[1], sample, Short: true) }),
    ("cc_ov_limits_two", new object[] { new TurnRef(sample.Turns[1], sample, Short: true), new TurnRef(sample.Turns[2], sample, Short: true) }),
    ("cc_limits_spot", new object[] { new TurnRef(sample.Turns[1], sample, Short: true), new Percent(48f) }),
    ("talk_limits_one", new object[] { new TurnRef(sample.Turns[1], sample, Short: true), new Percent(21f) }),
    ("talk_limits_two", new object[] { new TurnRef(sample.Turns[1], sample, Short: true), new TurnRef(sample.Turns[2], sample, Short: true) }),
    ("talk_limits_spread", new object[] { new Percent(8f) }),
    ("talk_limits_four", new object[] { new Percent(1f) }),
    ("talk_limits_unknown", Array.Empty<object>()),
};
bool show = args.Contains("--show");
foreach (string lang in new[] { "en", "nl", "de", "fr", "es", "it", "pl", "ko", "ru", "pt", "ja" })
{
    LocalizationService.Instance.SetLanguage(lang);
    var responses = new ResponseManager();
    responses.SetLanguage(lang);
    var phrases = new CornerCoachPhrases(responses);
    var bad = new List<string>();
    foreach (var (key, values) in samples)
        for (int attempt = 0; attempt < 12; attempt++)      // a variant is picked at random: often enough to meet both
        {
            string text = phrases.Text(new CoachMessage { Priority = 3, Topic = "talkback" }.Add(key, values));
            if (show && attempt == 0) Console.WriteLine($"     {lang} {key}: {text}");
            if (text.Trim().Length < 8 || text.Contains('{') || text.Contains('}') || text.Contains(key)) bad.Add($"{key}: \"{text}\"");
        }
    Check($"{lang}: the eight lines read, with their fields filled", bad.Count == 0, string.Join(" | ", bad.Distinct().Take(3)));
}

Console.WriteLine();
Console.WriteLine(failed == 0 ? $"All {checks} checks passed." : $"{failed} of {checks} checks FAILED.");
return failed == 0 ? 0 : 1;

sealed class Quiet : ICornerCoachOutput
{
    public float Estimate(CoachMessage message) => 2f;
    public void Prepare(CoachMessage message) { }
    public void Say(CoachMessage message) { }
    public void Cue(CueWord word) { }
    public void CueWindow(bool active) { }
    public void MapReady(TrackCornerMap map) { }
    public void Log(string text) { }
}
