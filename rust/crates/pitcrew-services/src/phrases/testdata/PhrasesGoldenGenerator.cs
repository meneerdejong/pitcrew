// Writes what the C# (PitCrew.Services: the coaches' phrases, the response templates, the localization, the speech
// text) gives for the commands the Rust test `phrases::tests::the_golden_file_of_the_csharp_is_replayed` replays:
// phrases_golden.txt here. Every line is a command with its fields and, last, what the C# answered; the Rust test runs
// the same command on its own port and compares. The commands are in the order they ran: the response manager's
// random draws and its memory of the last variants carry over from line to line.
//
// Not part of any build; to run it again, put it in a console project outside the repository that references
// PitCrew.Services:
//
//   <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType>
//     <TargetFramework>net10.0-windows</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable>
//     </PropertyGroup><ItemGroup>
//     <Compile Include="<repo>/rust/crates/pitcrew-services/src/phrases/testdata/PhrasesGoldenGenerator.cs" />
//     <ProjectReference Include="<repo>/PitCrew.Services/PitCrew.Services.csproj" /></ItemGroup></Project>
//
//   dotnet run -c Release -- <repo>
//
// It reads nothing but the resources built into PitCrew.Services and writes nothing but the golden file.
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Setup;
using PitCrewSharp.Core.Strategy;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;
using PitCrewSharp.Services.Replay;
using Loc = PitCrewSharp.Services.Localization.L;

var repo = args.Length > 0 ? args[0] : Directory.GetCurrentDirectory();
var outPath = Path.Combine(repo, "rust", "crates", "pitcrew-services", "src", "phrases", "testdata", "phrases_golden.txt");
var inv = CultureInfo.InvariantCulture;
var o = new StringBuilder();

static string Esc(string s) => s.Replace("\\", "\\\\").Replace("\t", "\\t").Replace("\r", "\\r").Replace("\n", "\\n");
void Line(params string[] fields) => o.Append(string.Join('\t', fields.Select(Esc))).Append('\n');
static string Hash(string s)
{
    uint h = 2166136261;
    foreach (byte b in Encoding.UTF8.GetBytes(s)) { h ^= b; h *= 16777619; }
    return h.ToString("x8", CultureInfo.InvariantCulture);
}
// A line with the whole text, or (the command with a '#') with its hash
void Emit(bool full, string cmd, IEnumerable<string> fields, string text) =>
    Line(new[] { full ? cmd : cmd + "#" }.Concat(fields).Append(full ? text : Hash(text)).ToArray());
static uint KeyHash(string s)
{
    uint h = 2166136261;
    foreach (char c in s) { h ^= c; h *= 16777619; }
    return h;
}

string[] langs = { "en", "nl", "de", "fr", "es", "it", "pl", "ko", "ru", "pt", "ja" };
string[] coaches = { "Jack", "Carlo", "Fred" };

// ---- the corner map and the setup changes the values refer to ----
const string MapSpec = "5000@1;-;R;95;Slow;100;-;0;0;300;420/2;-;L;150;Hairpin;100;-;0;0;1300;1400/3;-;R;60;Medium;010;-;1;2;1500;1560"
    + "/4;-;L;55;Medium;001;-;2;2;1570;1640/5;7;L;30;Fast;000;-;0;0;2500;2600/6;-;R;70;Fast;100;Eau Rouge;0;0;2700;2800"
    + "/7;-;L;40;Fast;000;;1;3;3000;3050/8;-;R;40;Fast;001;-;2;3;3060;3100/9;-;L;40;Fast;001;-;3;3;3110;3150"
    + "/10;-;R;50;Fast;010;-;0;0;4200;4300/11;-;L;20;Fast;000;-;0;0;4400;4450/12;-;R;80;Slow;100;-;0;0;4600;4700";
TrackCornerMap ParseMap(string spec)
{
    var parts = spec.Split('@');
    var m = new TrackCornerMap { TrackLength = float.Parse(parts[0], inv) };
    foreach (var t in parts[1].Split('/'))
    {
        var f = t.Split(';');
        m.Turns.Add(new TrackTurn
        {
            Number = int.Parse(f[0], inv), Official = f[1] == "-" ? null : int.Parse(f[1], inv), Left = f[2] == "L",
            AngleDeg = float.Parse(f[3], inv), Kind = Enum.Parse<TurnKind>(f[4]),
            Braked = f[5][0] == '1', Lifted = f[5][1] == '1', Linked = f[5][2] == '1',
            Name = f[6] == "-" ? null : f[6], GroupPart = int.Parse(f[7], inv), GroupSize = int.Parse(f[8], inv),
            Start = float.Parse(f[9], inv), End = float.Parse(f[10], inv),
        });
    }
    return m;
}
var map = ParseMap(MapSpec);
Line("MAP", MapSpec, map.Turns.Count.ToString(inv));

SetupChange ParseChange(string s)
{
    var f = s.Split(';');
    return new SetupChange(Enum.Parse<SetupParam>(f[0]), Enum.Parse<Axle>(f[1]), Enum.Parse<Adjust>(f[2]), Enum.Parse<Symptom>(f[3]),
        float.Parse(f[4], inv), int.Parse(f[5], inv))
    {
        Current = f[6] == "-" ? null : f[6],
        Spots = f[7].Length == 0 ? Array.Empty<float>() : f[7].Split(',').Select(x => float.Parse(x, inv)).ToArray(),
    };
}
var changes = new List<SetupChange>();
{
    var pars = Enum.GetValues<SetupParam>();
    var whys = Enum.GetValues<Symptom>();
    string[] axles = { "Front", "Rear", "Both" };
    string[] evidence = { "3.6", "12", "0.5", "2.5", "87.4" };
    string[] current = { "-", "P2", "46.0:54.0", "", "12 clicks" };
    string[] spots = { "", "2400,300,310,5000", "700", "-5,4100", "1200,2200,3200,4200,300" };
    int i = 0;
    foreach (var p in pars)
        foreach (var dir in new[] { "Up", "Down" })
        {
            string spec = $"{p};{axles[i % 3]};{dir};{whys[i % whys.Length]};{evidence[i % 5]};{1 + i % 3};{current[i % 5]};{spots[(i / 2) % 5]}";
            changes.Add(ParseChange(spec));
            Line("CHG", spec, (changes.Count - 1).ToString(inv));
            i++;
        }
}
static string? Place(float d) => d < 0 ? null : d % 1000f < 500f ? "Turn " + ((int)(d / 1000f) + 1).ToString(CultureInfo.InvariantCulture) : "";

// ---- values as tokens ----
float Fl(string t) => float.Parse(t[1..], inv);
int In(string t) => int.Parse(t[1..], inv);
object JackObj(string t)
{
    switch (t[0])
    {
        case 'T': return new TurnRef(map.Turns[In(t)], map);
        case 't': return new TurnRef(map.Turns[In(t)], map, true);
        case 'm': return new Meters(Fl(t));
        case 'p': return new Percent(Fl(t));
        case 'k': return new Kph(Fl(t));
        case 's': return new Seconds(Fl(t));
        case 'g': return new GearNo(In(t));
        case 'l': return new LapTimeValue(Fl(t));
        case 'x': return new Times(In(t));
        case 'n':
        {
            var f = t[1..].Split('|');
            return new GuideNote(f[0], f[1], int.Parse(f[2], inv), Enum.Parse<GuideField>(f[3]));
        }
        case '=': return t[1..];
        case 'f': return Fl(t);
        case 'i': return In(t);
        case 'w': return new CarHealth.WheelRef(In(t));
        default: throw new ArgumentException(t);
    }
}
object CarloObj(string t)
{
    switch (t[0])
    {
        case 'L': return new Litres(Fl(t));
        case 'P': return new LitresPerLap(Fl(t));
        case 'N': return new LapNumber(In(t));
        case 'C': return new LapCount(Fl(t));
        case 'W':
        {
            var f = t[1..].Split('/');
            return new StopWork(float.Parse(f[0], inv), f[1] == "1", Enum.Parse<CompoundKind>(f[2]), float.Parse(f[3], inv));
        }
        case 'Y': return new TyreSet(Enum.Parse<CompoundKind>(t[1..]));
        case 'D': return new DriverName(t[1..]);
        case 'M': return new PitCrewSharp.Core.Strategy.Minutes(Fl(t));
        case 'c': return new ChangeCount(In(t));
        case 'o': return new StopCount(In(t));
        case 'r': return new RacePosition(In(t));
        case 'X': return new ChangeRef(changes[In(t)]);
        case 'S': return new SymptomRef(changes[In(t)]);
        case 'F':
        {
            var f = t[1..].Split('/');
            return new TrafficRef(int.Parse(f[0], inv), f[1], f[2] == "-" ? null : f[2]);
        }
        case 'p': return new Percent(Fl(t));
        case 's': return new Seconds(Fl(t));
        case 'l': return new LapTimeValue(Fl(t));
        case 'f': return Fl(t);
        case 'i': return In(t);
        case '=': return t[1..];
        default: throw new ArgumentException(t);
    }
}

string[] jackPool =
{
    "T0", "T1", "T2", "T3", "T4", "T5", "T6", "T7", "T8", "T9", "T10", "T11", "t0", "t4", "t5", "t6",
    "m0.4", "m3.3", "m7.5", "m12.4", "m18", "m43", "m150", "s0.04", "s0.1", "s0.3", "s0.52", "s0.95", "s1", "s1.25", "s2.5", "s12.34",
    "p0", "p1", "p2", "p4.5", "p5", "p12", "p21.5", "p22", "p100", "k0.2", "k1", "k2", "k5", "k22", "k104", "k251.5",
    "g1", "g2", "g3", "g6", "g8", "g9", "l45.25", "l59.96", "l97.84", "l125.004", "l3725.5", "x1", "x2", "x3", "x5", "x11", "x22",
    "=Verstappen", "=Eau Rouge", "=GT3", "f0.5", "f1.25", "f2", "f10.04", "i0", "i1", "i2", "i5", "i12", "i25",
};
string[] jackExtra =
{
    "m-3.3", "m4.9", "m5", "m19.6", "m20", "m22.5", "m1000", "m0", "m1", "m1.2", "m2", "s-0.3", "s0.074", "s0.075", "s0.15", "s0.25",
    "s0.949", "s0.96", "s59.96", "s2", "s5", "s22.04", "p0.5", "p1.5", "p2.5", "p-3", "p3", "p14", "p101", "k0", "k1.5", "k2.5", "k3", "k14",
    "k111", "g0", "g-1", "g4", "g5", "g7", "g10", "l0", "l-5", "l60", "l59.95", "l119.96", "l600", "l0.04", "x0", "x-1", "x4", "x6", "x7", "x8",
    "x9", "x10", "x12", "x21", "x25", "f0", "f-3.55", "f1234.5", "f0.05", "f0.25", "i1234567", "i-5", "w0", "w1", "w2", "w3",
    "nSpa-Francorchamps||1|Brake", "nSpa||5|Apex", "nMonza||1|Mistakes", "nMonza||1|Exit", "nNowhere||1|Exit", "=", "t6", "t7",
};
string[] carloPool =
{
    "L0.44", "L1.2", "L2", "L4.7", "L5", "L15", "L62.4", "P0.456", "P2.44", "P12.6", "N1", "N12", "N22", "C0.5", "C1.2", "C2", "C3.4", "C5",
    "C12", "C22", "W62/1/Soft/2.5", "W5/1/Wet/2.5", "W30/0/Unknown/2.5", "W0/1/Unknown/2.5", "W0/0/Unknown/0", "W4/1/Hard/3",
    "W28/1/Medium/2.4", "W12/1/Inter/2", "YSoft", "YMedium", "YHard", "YInter", "YWet", "YUnknown", "DVerstappen", "DJ. Smith",
    "M1", "M2", "M4.6", "M5", "M22", "M45", "c1", "c2", "c3", "c5", "c12", "o1", "o2", "o3", "o5", "r1", "r7", "r22", "X0", "X5", "X17",
    "S0", "S9", "S30", "F2/GT4/-", "F1/LMP2/-", "F0//Max Verstappen", "F5/GT3/-", "F0//-", "p0", "p1", "p2", "p5", "p22", "p99.5",
    "i0", "i3", "i10", "i11", "i86", "i104",
};
string[] carloExtra =
{
    "L0", "L-1", "L0.96", "L0.99", "L1", "L1.24", "L1.25", "L1.5", "L2.5", "L9.74", "L9.76", "L10", "L10.5", "L21.5", "L22", "L112", "P0", "P0.05",
    "P0.5", "P0.999", "P1", "P9.96", "P10", "P22.4", "N0", "N5", "N101", "C0.89", "C0.9", "C1.5", "C2.5", "C4", "C4.5", "C14", "C21", "C25", "C101",
    "W6/0/Unknown/2.5", "W6.5/0/Unknown/2.5", "W7/0/Unknown/2", "W3/1/Soft/0", "W50/1/Inter/3", "W1/0/Wet/0.5", "M0", "M0.4", "M0.5", "M1.5",
    "M2.5", "M3", "M12", "M14", "M101", "c0", "c4", "c9", "c10", "c11", "c22", "o0", "o4", "o10", "o11", "o22", "r0", "F3/Hypercar/Someone",
    "F12/GT3/-", "F22/TCR/-", "F0//Lando Norris Jr.", "F-1/x/y", "p0.5", "p1.5", "p2.5", "p14", "i-1", "i1", "i2", "i4", "i5", "i9", "i1234",
};
string[] talkPool =
{
    "L5", "L41.3", "C17.2", "C2", "N12", "M22", "M2", "DNorris", "r3", "o2", "o1", "W28/1/Medium/2.4", "X3", "p35", "s0.3", "s1.25",
    "l97.84", "i4", "i12", "f1.5", "f12.25", "=soft",
};

// ---- per language ----
ResponseManager rm = null!;
CornerCoachPhrases jack = null!;
CarloPhrases carlo = null!;
var capitalize = typeof(CornerCoachPhrases).GetMethod("CapitalizeSentences", BindingFlags.NonPublic | BindingFlags.Static)!;
var kb = new KnowledgeBase();
kb.Initialize(Path.Combine(Path.GetTempPath(), "pitcrew-golden-no-such-folder"));
Line("KBLOAD", kb.LoadAll().ToString(inv));

void NewRm(int seed)
{
    ReplayMode.Start(seed);
    rm = new ResponseManager();
    jack = new CornerCoachPhrases(rm);
    carlo = new CarloPhrases(rm) { PlaceName = Place };
    Line("RM", seed.ToString(inv), rm.TotalResponses.ToString(inv));
}
void Lang(string lang)
{
    LocalizationService.Instance.SetLanguage(lang);
    rm.SetLanguage(lang);
    Line("LANG", lang, Loc.Lang + "|" + rm.CurrentLanguage);
}
void Speech(string text, string lang) =>
    Line("SH", Hash(SpeechText.ForSpeech(text, lang) + "\n" + SpeechText.ForSupertonic(text, lang)));

Dictionary<string, string> en;
using (var stream = typeof(LocalizationService).Assembly.GetManifestResourceStream(
           typeof(LocalizationService).Assembly.GetManifestResourceNames().First(n => n.EndsWith("Strings.en.json"))))
    en = JsonSerializer.Deserialize<Dictionary<string, string>>(stream!)!;
var enKeys = en.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList();
string[] fullPrefixes = { "speech", "advice", "kb", "coaching", "langpack" };
static string Prefix(string key) => key.Contains('.') ? key[..key.IndexOf('.')] : key;

string[] numValues =
{
    "0", "-0", "0.04", "-0.04", "0.05", "0.25", "0.35", "0.5", "1.5", "2.5", "0.125", "0.045", "1.005", "9.95", "9.995", "12.345", "97.84",
    "99.95", "999.5", "1234.5", "12345.678", "1234567.891", "0.00001", "0.00000015", "123456789", "1000000000000000", "123456789012345680000",
    "-1.5", "-2.5", "-0.5", "-1234.5", "0.30000000000000004", "0.3333333333333333", "NaN", "Infinity", "-Infinity", "0.1", "16777216", "3.4028235E+38",
};
string[] numSpecs = { "", "F0", "F1", "F2", "N0", "N1", "0", "0.0", "0.#", "00.0", "0.00", "0.000", "0.0#" };
string[] intValues = { "0", "7", "-12", "1234", "1234567", "-2147483648" };
string[] intSpecs = { "", "N0", "0", "00", "F1", "0.0" };
(string Template, string[] Args)[] formats =
{
    ("{0}", new[] { "s:abc" }), ("{0} and {1}", new[] { "s:a", "s:b" }), ("{1} {0} {1}", new[] { "s:a", "s:b" }),
    ("{0:F1}", new[] { "d:2.25" }), ("{0:F1}", new[] { "f:2.25" }), ("{0:F0}", new[] { "d:0.5" }), ("{0:F0}", new[] { "d:1.5" }),
    ("{0:F2}", new[] { "d:1.005" }), ("{0:N0}", new[] { "d:1234567.5" }), ("{0:N0}", new[] { "i:1234567" }), ("{0:0.0}", new[] { "d:0.25" }),
    ("{0:0.0}", new[] { "f:0.25" }), ("{0:0.00}", new[] { "d:1.005" }), ("{0:0.000}", new[] { "d:83.4567" }), ("{0:0}", new[] { "d:2.5" }),
    ("{0:0}", new[] { "d:-0.4" }), ("{0}", new[] { "d:1234.5" }), ("{0}", new[] { "f:0.1" }), ("{0}", new[] { "i:-12" }), ("{0}", new[] { "n:" }),
    ("{0:F1}", new[] { "s:text" }), ("{0:F1}", new[] { "i:3" }), ("{{0}}", new[] { "s:x" }), ("{{{0}}}", new[] { "s:x" }),
    ("{0,6}|", new[] { "s:ab" }), ("{0,-6}|", new[] { "s:ab" }), ("{0,6:F1}|", new[] { "d:1.25" }), ("{0", new[] { "s:x" }),
    ("0}", new[] { "s:x" }), ("{}", new[] { "s:x" }), ("{1}", new[] { "s:x" }), ("{a}", new[] { "s:x" }), ("{0:F1", new[] { "d:1" }),
    ("}{", new[] { "s:x" }), ("{0:0.0}%", new[] { "d:12.34" }), ("{0:F1}", new[] { "d:-0.04" }), ("{0:0.#}", new[] { "d:3" }),
    ("{0:0.0#}", new[] { "d:0.456" }), ("no placeholders", new[] { "s:x" }), ("{0}{1}{2}", new[] { "i:1", "d:2.5", "f:3.25" }),
    ("{0:F1} / {1:F2} / {2:N0}", new[] { "d:9.95", "d:9.995", "d:999999.5" }), ("{0:0.0} {0:F0}", new[] { "d:7.25" }),
};
object? FmtObj(string a) => a[..2] switch
{
    "s:" => a[2..],
    "i:" => int.Parse(a[2..], inv),
    "f:" => float.Parse(a[2..], inv),
    "d:" => double.Parse(a[2..], inv),
    _ => null,
};
string[] countKeys =
{
    "speech.litres", "speech.laps", "speech.minutes", "speech.percent", "speech.kph", "speech.meters", "speech.seconds", "speech.tenths",
    "speech.times", "speech.changes", "speech.stops", "speech.traffic_many",
};
double[] countNumbers = { 0, 1, 2, 3, 4, 5, 11, 12, 14, 21, 22, 25, 101, 112, 1.5, 0.5, 1.01, 2.01 };
string?[] numberKeyFor =
{
    null, "speech.laps", "speech.times", "speech.tenths", "speech.changes", "speech.stops", "speech.traffic_many", "speech.minutes",
};
string[] agreeNumbers = { "1", "2", "5", "12", "22", "1,5", "104", "0" };
string[] agreeNouns =
{
    "litr", "litry", "litrów", "litra", "okrążenie", "okrążenia", "okrążeń", "sekunda", "sekundy", "sekund", "metr", "metry", "metrów",
    "pit stop", "procent", "minuta", "minuty", "minut", "razy", "zmiana", "zmiany", "zmian", "kilometr", "kilometry", "kilometrów",
    "литр", "литра", "литров", "круг", "круга", "кругов", "секунда", "секунды", "секунд", "метр", "метра", "метров", "пит-стоп",
    "пит-стопов", "процент", "процента", "процентов", "минута", "минуты", "минут", "раз", "раза", "litres", "laps",
};
string[] speechTexts =
{
    "Lap time 1:37.8, gap 0.3s.", "Box in 2:30.", "Your best is 1:37.", "Fuel 2.5 litres, 12,5 liter", "P3 - 1.234 seconds",
    "Ratio 46:54 brake bias", "Tyres 1.8 bar; 27.5 psi", "Turn 5: brake at 150 m", "At 10:30 we start", "1:05.250 vs 1:04.9", "3.5s", "0,3s sneller",
    "Gap +1.2 / -0.4", "100% throttle, 50 %", "GT3 and LMP2 cars", "DRS, ABS, TC2", "Check the setup. Race pace!", "Eau Rouge – Raidillon",
    "It's 22°C", "km/h 250", "250 km/h", "5 kph", "…", "", "   ", "a  b", "Mid-corner understeer", "pit stop", "undercut",
    "De setup is goed", "Check je brake bias", "Het team wacht", "De race is over; de races", "safety car", "1.000.000", "1,000,000",
    "v1.2.3", "12:34:56", "a:b", "1:2", "01:02", "59:59.999", "0:59", "2x", "x2", "#7", "naïve café", "1:37.8.", "1:37,8", "0.5", "0,5", ".5",
    "5.", "1.5.2", "3,5 seconden en 2.5 seconds", "Lap 12 of 30", "1:23.456, 1:23.4 and 1:23", "12.5s 3s 0.25s", "s", "5 s", "1:60", "99:99",
    "Je pace is top, je racet goed", "De stint is lang", "Boxen, boxen!", "De undercut werkt", "Fuel is laag", "Setup, setups, stints, races",
    "Een flying lap", "tyres en bandendruk", "Dat was een mooie move", "De spotter zegt: clear", "Push nu", "P1", "P 12", "T1", "Turn 1.5",
    "1/2", "3-2", "50/50", "2:1 ratio", "0:00.0", "00:00", "1:02:03.5", "Brake 5m later", "5m", "150m", "10km", "2.5l", "2,5 l", "1.2bar",
};
string[] adviceDocs =
{
    "{}",
    """{"valid_laps":7,"driving_metrics":{"best_lap":124.32,"average_lap":"125.5","worst_lap":131.0004,"lap_consistency_std":1.234,"improvement_trend":-1.5,"throttle_brake_overlap_pct":0.4,"sector_deltas":{"sector1":{"delta":0.2,"best":31.5,"average":31.7},"sector2":{"delta":0.91,"best":45.123,"avg":46.033},"sector3":{"delta":0.91,"best":40,"average":40.91}},"corner_analysis":[{"corner_number":4,"time_delta":0.31,"avg_entry_speed":210,"avg_min_speed":90,"avg_exit_speed":110,"trail_braking_pct":5},{"corner_number":"7a","time_delta":0,"avg_entry_speed":150},{"corner_number":9,"time_delta":0.12,"avg_entry_speed":150.44,"avg_min_speed":120.05,"avg_exit_speed":170.5,"trail_braking_pct":45},{"time_delta":0.05,"avg_entry_speed":0,"avg_min_speed":80},{"corner_number":12,"time_delta":0.9}]},"safety_metrics":{"off_track_pct":7.25},"benchmark_context":{"track_benchmark":{"player_percentile":72.5,"player_position":12,"total_ranked_drivers":43,"delta_to_top10_pct":1.25},"corner_benchmarks":[{"corner_number":3,"community_p90_entry":200,"player_entry_speed":190,"community_p90_exit":150,"player_exit_speed":149},{"corner_number":5,"community_p90_entry":210.5,"player_entry_speed":190,"community_p90_exit":160,"player_exit_speed":150.5,"community_trail_braking":80,"player_trail_braking":10}]},"braking_analysis":{"trail_braking_ratio":65.5,"light_braking_pct":41},"throttle_analysis":{"coasting_pct":18.75,"avg_throttle_when_accelerating":62.5},"steering_analysis":{"max_steering_angle":95.5},"gforce_analysis":{"max_lateral_g":1.25},"car_management":{"tyre_temp_avg":{"fl":85.5,"fr":88,"rl":90.25,"rr":92},"tyre_balance_lr":6.5,"tyre_balance_fr":-7.25,"brake_temp_max":{"fl":850,"fr":"900","rl":600,"rr":null},"fuel_per_lap_liters":2.5,"fuel_capacity_liters":110,"fuel_start_liters":60,"fuel_end_liters":4.5,"tyre_pressure_avg":{"fl":27.5,"fr":27,"rl":23.9,"rr":0}},"tyre_degradation":{"per_lap_tyre_temps":[1,2],"tyre_temp_trend":12.5,"total_wear":{"fl":3.5,"fr":10,"rl":0,"rr":4}},"ride_height_analysis":{"possible_bottoming":true}}""",
    """{"valid_laps":"3","driving_metrics":{"best_lap":59.9996,"average_lap":0,"lap_consistency_std":6.5,"improvement_trend":2.25,"throttle_brake_overlap_pct":3.5,"sector_deltas":{"sector1":{"delta":0.3,"best":20,"average":20.3},"s2":{"delta":0.1,"best":0}},"corner_analysis":[{"corner_number":1,"time_delta":0.2,"avg_entry_speed":100,"avg_min_speed":80,"avg_exit_speed":120,"trail_braking_pct":30},{"corner_number":2,"time_delta":0.2,"avg_entry_speed":100,"avg_min_speed":80,"avg_exit_speed":0},{"corner_number":3,"time_delta":0.2},{"corner_number":4,"time_delta":5}]},"benchmark_context":{"track_benchmark":{"player_percentile":99,"player_position":1,"total_ranked_drivers":2,"delta_to_top10_pct":-0.5},"corner_benchmarks":[{"corner_number":8,"community_p90_entry":100,"player_entry_speed":99,"community_p90_exit":120,"player_exit_speed":110}]},"braking_analysis":{"trail_braking_ratio":35,"light_braking_pct":40},"throttle_analysis":{"coasting_pct":15,"avg_throttle_when_accelerating":70},"steering_analysis":{"max_steering_angle":80},"gforce_analysis":{"max_lateral_g":2.345},"car_management":{"tyre_temp_avg":{"fl":0},"tyre_balance_lr":-5.5,"tyre_balance_fr":9,"brake_temp_max":{"fl":650.5},"fuel_per_lap_liters":3,"fuel_end_liters":40,"tyre_pressure_avg":{"fl":27,"fr":26}},"tyre_degradation":{"per_lap_tyre_temps":[1,2,3],"tyre_temp_trend":7,"total_wear":{"fl":1,"fr":1.5}},"ride_height_analysis":{"possible_bottoming":"true"}}""",
    """{"driving_metrics":{"best_lap":3725.0005,"average_lap":3725.0015,"worst_lap":3725.0025,"lap_consistency_std":2,"improvement_trend":-1,"throttle_brake_overlap_pct":1.5,"sector_deltas":[1,2],"corner_analysis":{"a":1}},"benchmark_context":{"track_benchmark":{"player_percentile":50,"delta_to_top10_pct":4.75}},"braking_analysis":{"trail_braking_ratio":12.5},"gforce_analysis":{"max_lateral_g":0},"car_management":{"brake_temp_max":{},"fuel_per_lap_liters":2,"tyre_pressure_avg":{"fl":20,"fr":24,"rl":21,"rr":22}},"tyre_degradation":{"per_lap_tyre_temps":[1,2],"tyre_temp_trend":-6.5,"total_wear":{"fl":0,"fr":0}}}""",
    """{"valid_laps":null,"driving_metrics":{"best_lap":null,"lap_consistency_std":3,"improvement_trend":0.5},"safety_metrics":[],"benchmark_context":null,"car_management":{"tyre_temp_avg":"hot","brake_temp_max":{"fl":700},"fuel_per_lap_liters":"1.5","fuel_end_liters":"2.9"},"tyre_degradation":{"per_lap_tyre_temps":[1,2],"tyre_temp_trend":1,"total_wear":{"fl":10,"fr":4.5,"rl":4,"rr":0}},"ride_height_analysis":{"possible_bottoming":false},"gforce_analysis":{"max_lateral_g":"2.5"}}""",
};
string[] estimateTexts = { "", "  ", "Brake later, into turn five.", "One", "Go! Go? Go.", "a  b   c", "Tab\tand space" };
string[] capitalizeTexts = { "eau rouge is flat. écoute! «ok»", "", "1 lap. two laps? yes", "ça va... bien", "привет. мир", "  hello", "a.b.c", "x!y" };

int langIndex = 0;
foreach (var lang in langs)
{
    NewRm(langIndex + 1);
    Lang(lang);
    bool full = lang is "en" or "pl";
    var culture = Loc.Culture;

    // The texts of the interface
    foreach (var group in enKeys.GroupBy(Prefix))
    {
        if (fullPrefixes.Contains(group.Key))
            foreach (var key in group) Line("L", key, Loc.Get(key));
        else
            Line("LH", group.Key, group.Count().ToString(inv) + "|" + Hash(string.Concat(group.Select(k => k + "=" + Loc.Get(k) + "\n"))));
    }
    Line("L", "no.such.key", Loc.Get("no.such.key"));
    Line("LA", "speech.work_and", "s:a", Loc.Get("speech.work_and", "a"));
    Line("LA", "speech.lap_n", "i:12", Loc.Get("speech.lap_n", 12));
    Line("LA", "advice.jack.rank", "i:3", "i:40", "d:92.5", Loc.Get("advice.jack.rank", 3, 40, 92.5));

    // Numbers
    if (lang is "en" or "nl" or "fr" or "pl" or "ru")
    {
        foreach (var v in numValues)
            foreach (var spec in numSpecs)
                foreach (var kind in new[] { "f", "d" })
                {
                    if (kind == "f" && v == "123456789012345680000") continue;
                    string r = kind == "f" ? float.Parse(v, inv).ToString(spec, culture) : double.Parse(v, inv).ToString(spec, culture);
                    Line("NUM", kind, v, spec, r);
                }
        foreach (var v in intValues)
            foreach (var spec in intSpecs)
                Line("NUM", "i", v, spec, int.Parse(v, inv).ToString(spec, culture));
    }
    else
    {
        foreach (var v in new[] { "1234567.891", "-1234.5", "0.5", "2.5", "NaN", "Infinity" })
            foreach (var spec in new[] { "", "N0", "N1", "F1", "0.0", "0.#" })
                Line("NUM", "d", v, spec, double.Parse(v, inv).ToString(spec, culture));
    }
    if (lang is "en" or "nl" or "pl")
        foreach (var (template, a) in formats)
        {
            string r;
            try { r = string.Format(culture, template, a.Select(FmtObj).ToArray()); }
            catch (FormatException) { r = "!ERR"; }
            Line(new[] { "FMT", template }.Concat(a).Append(r).ToArray());
        }

    // Counted texts
    foreach (var key in countKeys)
        foreach (var n in countNumbers)
        {
            string shown = n.ToString(culture);
            Line("CNT", key, n.ToString("R", inv), shown, Loc.Count(key, n, shown, "GT4"));
        }
    foreach (var forKey in numberKeyFor)
        for (int n = -1; n <= 12; n++)
            Line("NK", n.ToString(inv), forKey ?? "-", Loc.NumberKey(n, forKey));
    if (lang is "en" or "pl" or "ru")
        foreach (var number in agreeNumbers)
            foreach (var noun in agreeNouns)
            {
                string text = $"Zostało {number} {noun} paliwa, {number} {noun}.";
                Line("AG", text, Loc.Agree(text));
            }

    // Values
    foreach (var t in jackPool.Concat(jackExtra)) Line("V", t, CornerCoachPhrases.Value(JackObj(t)));
    foreach (var t in carloPool.Concat(carloExtra)) Line("CV", t, carlo.Value(CarloObj(t)));
    foreach (var t in talkPool) Line("KV", t, carlo.Value(CarloObj(t)));
    for (int n = -1; n <= 12; n++) Line("W", n.ToString(inv), CarloPhrases.Words(n));
    foreach (var turn in map.Turns) Line("TS", (turn.Number - 1).ToString(inv), CornerCoachPhrases.ShortName(turn) + "|" + CornerCoachPhrases.Describe(turn, map));
    for (int g = -1; g <= 10; g++) Line("GW", g.ToString(inv), CornerCoachPhrases.GearWord(g));

    // The lines
    foreach (var coach in coaches)
    {
        var all = rm.GetTranslatedResponsesForCoach(coach, lang);
        Line("ALL", coach, all.Count.ToString(inv) + "|" + Hash(string.Concat(all.Select(p => p.Key + "\u001f" + string.Join("\u001f", p.Value) + "\n"))));
    }
    if (lang is "en" or "nl" or "pl")
        foreach (var coach in coaches)
            foreach (var key in rm.GetTriggerTypes(coach))
            {
                var picks = new List<string>();
                for (int n = 0; n < 4; n++)
                {
                    rm.GetRandomResponse(coach, key);
                    picks.Add(rm.LastChosenVariantIndex.ToString(inv));
                }
                Line("P", coach, key, "4", string.Join(",", picks));
            }

    foreach (var key in rm.GetTriggerTypes("Jack"))
    {
        var allowed = rm.AllowedPlaceholders("Jack", key);
        int count = allowed.Count == 0 ? 0 : allowed.Max + 1;
        uint h = KeyHash(key) + (uint)langIndex * 7;
        var tokens = Enumerable.Range(0, count).Select(i => jackPool[(h + (uint)i * 31) % jackPool.Length]).ToArray();
        string text = jack.Format(new CoachPhrase(key, tokens.Select(JackObj).ToArray()));
        Emit(full, "J", tokens.Prepend(key), text);
        Speech(text, lang);
    }
    foreach (var key in rm.GetTriggerTypes("Carlo"))
    {
        var allowed = rm.AllowedPlaceholders("Carlo", key);
        int count = allowed.Count == 0 ? 0 : allowed.Max + 1;
        uint h = KeyHash(key) + (uint)langIndex * 7;
        bool talk = key.StartsWith("talk_", StringComparison.Ordinal);
        var pool = talk ? talkPool : carloPool;
        var tokens = Enumerable.Range(0, count).Select(i => pool[(h + (uint)i * 31) % pool.Length]).ToArray();
        string text = carlo.Format(new CoachPhrase(key, tokens.Select(CarloObj).ToArray()));
        Emit(full, talk ? "K" : "C", tokens.Prepend(key), text);
        Speech(text, lang);
    }
    foreach (var key in rm.GetTriggerTypes("Fred"))
    {
        string text = rm.GetRandomResponse("Fred", key);
        Line("F", "Fred", key, rm.LastChosenVariantIndex.ToString(inv) + "|" + Hash(text));
        Speech(text, lang);
    }
    // A guide note without a text in this language: the phrase is left out
    {
        string key = rm.GetTriggerTypes("Jack").First(k => rm.AllowedPlaceholders("Jack", k).SetEquals(new[] { 0 }));
        foreach (var token in new[] { "nNowhere||1|Exit", "nSpa-Francorchamps||1|Brake", "nMonza||1|Apex" })
            Emit(true, "J", new[] { key, token }, jack.Format(new CoachPhrase(key, JackObj(token))));
    }

    // Carlo's setup lines
    for (int i = 0; i < changes.Count; i++)
    {
        Emit(lang is "en" or "pl" or "ru", "CD", new[] { i.ToString(inv) }, carlo.Describe(changes[i]));
        Emit(lang is "en" or "pl" or "ru", "CR", new[] { i.ToString(inv) }, carlo.Reason(changes[i]));
    }
    foreach (var check in new[] { "Tyres;86.4;9.6;104", "Tyres;85.5;86.5;3", "Brakes;384;296;0", "Brakes;385;5;0", "Balance;0;0;0" })
    {
        var f = check.Split(';');
        Line("CK", check, carlo.CheckText(new SetupCheck(Enum.Parse<CheckArea>(f[0]), float.Parse(f[1], inv), float.Parse(f[2], inv), float.Parse(f[3], inv))));
    }

    // Whole messages
    {
        var jackKeys = rm.GetTriggerTypes("Jack");
        string none = jackKeys.First(k => rm.AllowedPlaceholders("Jack", k).Count == 0);
        string one = jackKeys.First(k => rm.AllowedPlaceholders("Jack", k).SetEquals(new[] { 0 }));
        var message = new CoachMessage { Priority = 1, Topic = "x" }.Add(none).Add("no_such_line").Add(one, JackObj("t5")).Add(none);
        Line("JM", none, "|", "no_such_line", "|", one, "t5", "|", none, jack.Text(message));
        Line("MUTE", none, "|", "no_such_line", "|", one, "t5", "|", none, CornerCoachVoice.MuteKey(message));
        var about = new CoachMessage { Priority = 1, Topic = "x" }.Add(one, JackObj("m12.4"), JackObj("T4"), JackObj("t5"));
        Line("MUTE", one, "m12.4", "T4", "t5", CornerCoachVoice.MuteKey(about));

        var carloKeys = rm.GetTriggerTypes("Carlo");
        string cNone = carloKeys.First(k => rm.AllowedPlaceholders("Carlo", k).Count == 0);
        string cOne = carloKeys.First(k => rm.AllowedPlaceholders("Carlo", k).SetEquals(new[] { 0 }));
        var cm = new CoachMessage { Priority = 1, Topic = "x" }.Add(cNone).Add("no_such_line").Add(cOne, CarloObj("X4")).Add(cOne, CarloObj("W0/0/Unknown/0"));
        Line("CM", cNone, "|", "no_such_line", "|", cOne, "X4", "|", cOne, "W0/0/Unknown/0", carlo.Text(cm));
    }

    // Speech text
    foreach (var text in speechTexts)
    {
        Line("SP", text, SpeechText.ForSpeech(text, lang));
        Line("ST", text, SpeechText.ForSupertonic(text, lang));
    }

    // The dashboard's advice
    for (int i = 0; i < adviceDocs.Length; i++)
    {
        using var doc = JsonDocument.Parse(adviceDocs[i]);
        Emit(lang is "en" or "nl" or "pl" or "ja", "ADV", new[] { "jack", adviceDocs[i] }, CoachAdviceBuilder.Jack(doc.RootElement));
        Emit(lang is "en" or "nl" or "pl" or "ja", "ADV", new[] { "carlo", adviceDocs[i] }, CoachAdviceBuilder.Carlo(doc.RootElement));
    }

    // The coaches' knowledge
    if (lang is "en" or "nl" or "ja")
        foreach (var persona in new[] { "jack", "Carlo", "FRED", "ed", "nobody" })
        {
            var names = kb.GetTopicNames(persona);
            Line("KBN", persona, string.Join(",", names));
            int n = 0;
            foreach (var topic in names)
            {
                string? context = kb.GetTopicContext(persona, topic);
                Emit(lang == "en" && n < 2, "KB", new[] { persona, topic }, context ?? "<null>");
                n++;
            }
            var some = names.Take(3).Append("no-such-topic").Append(names.Count > 0 ? names[^1].ToUpperInvariant() : "x").ToList();
            Line("KBM", persona, string.Join(",", some), Hash(kb.GetMultiTopicContext(persona, some)));
            Line("KBT", persona, "no-such-topic", (kb.HasTopic(persona, "no-such-topic") ? "1" : "0") + (kb.GetPersonality(persona) != null ? "1" : "0"));
        }

    foreach (var text in estimateTexts) Line("EST", text, CornerCoachPhrases.EstimateSeconds(text).ToString("R", inv));
    foreach (var text in capitalizeTexts) Line("CAP", text, (string)capitalize.Invoke(null, new object[] { text })!);
    langIndex++;
}

// ---- the editor's sections ----
{
    NewRm(50);
    Lang("en");
    foreach (var coach in new[] { "Jack", "Carlo", "Fred", "Max", "Nobody" })
        Line("GO", coach, string.Join(",", CoachTriggerGroups.Order(coach)));
    Line("GA", string.Join(",", CoachTriggerGroups.AllKeys));
    var triggers = coaches.SelectMany(c => rm.GetTriggerTypes(c)).Distinct().ToList();
    foreach (var coach in new[] { "Jack", "Carlo", "Fred", "Nobody" })
        foreach (var trigger in triggers)
            Line("G", coach, trigger, CoachTriggerGroups.Of(coach, trigger));
    foreach (var trigger in rm.GetTriggerTypes("Fred"))
        Line("G", "Fred", trigger + "_ed", CoachTriggerGroups.Of("Fred", trigger + "_ed"));
}

// ---- the response manager's layers: the user's lines, the server's, the language pack's audio ----
{
    NewRm(99);
    Lang("en");
    string J(IEnumerable<string>? list) => list == null ? "<null>" : string.Join("|", list);
    string Meta(CoachResponseMeta m) =>
        $"{m.VariantIndex}/{(m.IsStatic ? 1 : 0)}/{(m.HasAudio ? 1 : 0)}/{m.AudioFilename ?? "-"}/{m.Language}/{Hash(m.Text)}";
    string Last() =>
        $"{rm.LastChosenVariantIndex}/{(rm.LastChosenIsStatic ? 1 : 0)}/{(rm.LastChosenHasAudio ? 1 : 0)}/{rm.LastChosenCoach}/{rm.LastChosenTrigger}/{rm.LastChosenLanguage}/{Hash(rm.LastChosenText)}";
    var carloKeys = rm.GetTriggerTypes("Carlo");
    string a = carloKeys[0], b = carloKeys[1];
    string spot = carloKeys.First(k => k.StartsWith("spot_", StringComparison.Ordinal));
    string jack0 = rm.GetTriggerTypes("Jack")[0];
    var fredKeys = rm.GetTriggerTypes("Fred");
    long gen = new DateTimeOffset(rm.BuiltInGenerated, TimeSpan.Zero).ToUnixTimeSeconds();
    void Api(string step, string value) => Line("API", step, value);

    Api("names", string.Join(",", rm.GetCoachNames()));
    foreach (var coach in new[] { "Jack", "Carlo", "Fred", "Max" })
        Api("triggers " + coach, rm.GetTriggerTypes(coach).Count.ToString(inv) + "|" + Hash(string.Join("\n", rm.GetTriggerTypes(coach))));
    Api("generated", gen.ToString(inv));
    Api("has", string.Concat(new[] { "en", "nl", "es-ar", "xx", "xx-yy", "ja", "-nl" }.Select(l => rm.HasTranslationsForLanguage(l) ? "1" : "0")));
    Api("notes", Hash(string.Concat(coaches.SelectMany(c => rm.GetTriggerTypes(c).Select(t => c + ":" + t + "=" + rm.Note(c, t) + "\n")))));
    Api("allowed", Hash(string.Concat(coaches.SelectMany(c => rm.GetTriggerTypes(c).Select(t => c + ":" + t + "=" + string.Join(",", rm.AllowedPlaceholders(c, t)) + "\n")))));
    Api("placeholders", string.Join(",", ResponseManager.Placeholders("{0} and {1:F1} {{2}} {10} {x} {3,5} {4:} {05}")));
    Api("coach", ResponseManager.CurrentCoach("Max") + ResponseManager.CurrentCoach("Ed") + ResponseManager.CurrentCoach("Jack") + ResponseManager.CurrentCoach("x"));
    Api("spotter", string.Concat(new[] { "spot_x", "aw_flag_yellow", "aw_fcy_start", "fuel_low", "aw_off", spot }.Select(t => ResponseManager.SpotterLine(t) ? "1" : "0")));

    Api("u1", J(rm.SetUserTexts("Carlo", "en", new Dictionary<string, List<string>>
    {
        [a] = new() { "  My own line.  ", "" }, [b] = new() { "Bad {7} line" }, ["no_such_trigger"] = new() { "x {0}" }, ["brace"] = new() { "x {" },
    })));
    Api("u2", J(rm.GetAllResponses("Carlo", a)) + "~" + J(rm.UserTexts("en", "Carlo", a)) + "~" + J(rm.UserTexts("en", "Carlo", b)) + "~" + J(rm.UserTexts("en", "Carlo", "no_such_trigger")));
    Api("u3", Hash(J(rm.DefaultTexts("en", "Carlo", a))) + "~" + Hash(J(rm.DefaultTexts("es-ar", "Carlo", a))) + "~" + J(rm.DefaultTexts("xx", "Carlo", a)));
    Api("u4", J(rm.SetUserTexts("Max", "en", new Dictionary<string, List<string>> { [spot] = new() { "Car left, mine." } }))
              + "~" + J(rm.GetAllResponses("Carlo", spot)) + "~" + J(rm.GetAllResponses("Jack", spot)) + "~" + J(rm.GetAllResponses("Max", spot)));
    Api("u5", J(rm.SetUserTexts("Max", "en", new Dictionary<string, List<string>> { [jack0] = new() { "Second." } }))
              + "~" + J(rm.UserTexts("en", "Jack", spot)) + "~" + J(rm.UserTexts("en", "Jack", jack0)));
    Api("u6", J(rm.SetUserTexts("Jack", "en", new Dictionary<string, List<string>>())) + "~" + J(rm.UserTexts("en", "Jack", spot)));
    Api("u7", Meta(rm.GetRandomResponseWithMeta("Carlo", a)) + "~" + Last());
    rm.SetLanguage("es-AR");
    Api("r1", rm.CurrentLanguage + "~" + Meta(rm.GetRandomResponseWithMeta("Carlo", b)) + "~" + Last() + "~" + Hash(J(rm.GetAllResponses("Carlo", b))));
    rm.SetLanguage("xx");
    Api("r2", rm.CurrentLanguage + "~" + Meta(rm.GetRandomResponseWithMeta("Carlo", b)) + "~" + Hash(J(rm.GetAllResponses("Carlo", b))));
    rm.SetLanguage("  ");
    Api("r3", rm.CurrentLanguage);

    var rows = new List<CoachTextRow>
    {
        new("Carlo", a, 1, "Tweede", gen + 10), new("Carlo", a, 0, "Eerste", gen - 10), new("Carlo", b, 0, "Oud", gen - 5),
        new("Max", spot, 0, "Auto links", gen + 1), new("Ed", fredKeys[0], 0, "  ", gen + 1), new("Fred", fredKeys[1], 0, "Te veel {9}", gen + 1),
        new("Ed", fredKeys[2], 0, "Van Ed", gen + 1), new("Carlo", b, 1, "Net niet", gen),
    };
    Api("s1", rm.ApplyServerUpdates("nl", rows).ToString(inv));
    rm.SetLanguage("nl");
    Api("s2", J(rm.GetAllResponses("Carlo", a)) + "~" + J(rm.GetAllResponses("Carlo", spot)) + "~" + J(rm.GetAllResponses("Fred", fredKeys[2]))
              + "~" + J(rm.DefaultTexts("nl", "Carlo", a)) + "~" + Hash(J(rm.GetAllResponses("Carlo", b))));
    var translated = rm.GetTranslatedResponsesForCoach("Carlo", "nl");
    Api("s3", translated.Count.ToString(inv) + "|" + Hash(string.Concat(translated.Select(p => p.Key + "\u001f" + string.Join("\u001f", p.Value) + "\n"))));
    Api("s4", rm.ApplyServerUpdates("nl", new List<CoachTextRow>()).ToString(inv) + "~" + Hash(J(rm.GetAllResponses("Carlo", a))));

    var nl = rm.GetAllResponses("Carlo", b);
    var entries = new List<(string Coach, string TriggerType, int VariantIndex, string Text, bool IsStatic, bool HasAudio, string? AudioFilename)>();
    for (int i = 0; i < nl.Count; i++)
        entries.Add(("Carlo", b, i, i % 2 == 0 ? nl[i] : nl[i] + " (old)", true, i != 2, i == 0 ? null : $"Carlo_{b}_{i}.wav"));
    rm.LoadTranslations("nl", entries);
    var metas = new List<string>();
    for (int i = 0; i < 8; i++) metas.Add(Meta(rm.GetRandomResponseWithMeta("Carlo", b)));
    Api("p1", string.Join("~", metas) + "~" + Last());
    rm.ForgetLastChoice();
    Api("p2", Last());
    rm.LoadTranslations("nl", new());
    Api("p3", Meta(rm.GetRandomResponseWithMeta("Carlo", b)));
    rm.ClearUserTexts();
    rm.SetLanguage("en");
    Api("c1", Hash(J(rm.GetAllResponses("Carlo", a))) + "~" + Meta(rm.GetRandomResponseWithMeta("Carlo", "nope")) + "~" + Last()
              + "~" + rm.GetRandomResponse("Nobody", "x") + "~" + rm.GetRandomResponseOrEnglish("Max", jack0).Length.ToString(inv));
}

File.WriteAllText(outPath, o.ToString(), new UTF8Encoding(false));
Console.WriteLine($"{outPath}: {o.Length} characters");
