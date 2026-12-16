// Writes what the C# (PitCrew.Core, TalkBack) gives for the sentences the Rust tests of `coaching::talk_back` replay:
// talkback_golden.txt here. Every section ("== name") is compared line for line by a Rust test that makes the same
// calls (talk_back/tests.rs). With --tables it writes talk_back/unicode_tables.rs instead: the Unicode data
// TalkBack.Normalize gets from .NET (lower case, categories, the canonical forms), read out of .NET itself.
//
// Not part of any build; to run it again, put it in a console project outside the repository that references
// PitCrew.Core:
//
//   <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework>
//     <ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup>
//     <ItemGroup><Compile Include="<repo>/rust/crates/pitcrew-core/src/coaching/testdata/TalkBackGoldenGenerator.cs" />
//     <ProjectReference Include="<repo>/PitCrew.Core/PitCrew.Core.csproj" /></ItemGroup></Project>
//
//   dotnet run -c Release -- <repo> [--tables]
//
// The sentences: the cases of tools/talkback-sim (read out of its Program.cs), each in its own language and in two
// others; sentences made from every pattern of every phrase table (read by reflection, one or two sentences for each
// alternative of each pattern), bare and in a carrier (a coach's name in front or behind, a greeting, "everyone", a
// filler, a question mark, another pattern's words behind it, said three times over, too long); settings times limits,
// corners by number and ordinal, race lengths, weather and multipliers; and a list written by hand for the letters
// outside ASCII.
using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Setup;
using PitCrewSharp.Core.Strategy;

var repo = args.Length > 0 ? args[0] : Directory.GetCurrentDirectory();
var coaching = Path.Combine(repo, "rust", "crates", "pitcrew-core", "src", "coaching");
// The culture the app runs in on the owner's machines; nothing in TalkBack may depend on it
CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("nl-NL");
if (args.Contains("--tables"))
{
    UnicodeTables.Write(Path.Combine(coaching, "talk_back", "unicode_tables.rs"));
    return;
}

var inv = CultureInfo.InvariantCulture;
var o = new StringBuilder();
void H(string name) => o.Append("== ").Append(name).Append('\n');
void L(params string[] fields) => o.Append(string.Join('\t', fields)).Append('\n');
string F(float v) => v.ToString("R", inv);

// A field of a line: tabs, line ends and other characters a text file does not show as \uXXXX
static string Esc(string s)
{
    var sb = new StringBuilder(s.Length);
    foreach (char c in s)
    {
        if (c == '\\') sb.Append("\\\\");
        else if (c < 0x20 || c is >= (char)0x7F and <= (char)0x9F || c is '\u2028' or '\u2029' || char.IsSurrogate(c) && false) sb.Append("\\u").Append(((int)c).ToString("X4"));
        else sb.Append(c);
    }
    return sb.ToString();
}

string Arg(object a) => a switch
{
    Litres v => "Litres=" + F(v.Value),
    LapCount v => "LapCount=" + F(v.Value),
    LapNumber v => "LapNumber=" + v.Value.ToString(inv),
    PitCrewSharp.Core.Strategy.Minutes v => "Minutes=" + F(v.Value),
    DriverName v => "DriverName=" + v.Value,
    RacePosition v => "RacePosition=" + v.Value.ToString(inv),
    StopCount v => "StopCount=" + v.Value.ToString(inv),
    StopWork w => $"StopWork={F(w.Fuel)}/{w.Tyres}/{w.Compound}/{F(w.LitresPerLap)}",
    ChangeRef c => $"ChangeRef={c.Change.Param}/{c.Change.Axle}/{c.Change.Direction}/{c.Change.Why}",
    Percent v => "Percent=" + F(v.Value),
    Seconds v => "Seconds=" + F(v.Value),
    LapTimeValue v => "LapTimeValue=" + F(v.Value),
    int i => "Int=" + i.ToString(inv),
    float f => "Float=" + F(f),
    string s => "Text=" + s,
    _ => "?" + a.GetType().Name,
};
string Message(CoachMessage m) =>
    $"p{m.Priority} {m.Topic} {F(m.MaxDelay)}: " + string.Join(" | ", m.Phrases.Select(p => p.Key + "(" + string.Join(", ", p.Args.Select(Arg)) + ")"));

string RaceText(RaceFacts r) => string.Join(";", new[]
{
    r.Laps is int l ? "laps=" + l : "", r.Minutes is int m ? "minutes=" + m : "", r.MandatoryStops is int s ? "stops=" + s : "",
    r.TyreChange is bool t ? "tyres=" + t : "", r.Refuelling is bool rf ? "refuel=" + rf : "", r.Weather is { } w ? "weather=" + w : "",
    r.WeatherLap is int wl ? "wlap=" + wl : "", r.FuelMultiplier is float fm ? "fuel=" + F(fm) : "", r.TyreWearMultiplier is float tw ? "wear=" + F(tw) : "",
}.Where(x => x.Length > 0));

string Describe(TalkBackRequest? r)
{
    if (r == null) return "note";
    var sb = new StringBuilder(r.Ask.ToString());
    if (r.Coach.Length > 0) sb.Append(" to ").Append(r.Coach);
    if (r.Everyone) sb.Append(" everyone");
    if (r.Setup is { } f) sb.Append(" setup=").Append(f.Kind).Append(':').Append(string.Join("+", f.Params)).Append(':').Append(f.Axle);
    if (r.Corner is { } c) sb.Append(" corner=").Append(c.Kind).Append(c.Number is int n ? ":" + n : "").Append(c.Words.Length > 0 ? " words=[" + c.Words + "]" : "");
    if (r.Race is { } race)
    {
        var plan = new RacePlan();
        race.ApplyTo(plan);
        sb.Append(" race=").Append(RaceText(race)).Append(" confirm=[").Append(Message(race.Confirmation())).Append("] plan=[").Append(plan.Describe()).Append(']');
    }
    return sb.ToString();
}

// One sentence in one language: what it asks, what was kept as heard (when not the sentence itself), the coach spoken
// to, and the coach the AI would answer as
var seen = new HashSet<string>();
int lines = 0;
var perLang = new Dictionary<string, int>();
void U(string lang, string text)
{
    text = text.Replace('\t', ' ').Replace('\n', ' ').Replace('\r', ' ');
    if (!seen.Add(lang + "\t" + text)) return;
    string result, heard = "";
    try
    {
        var r = TalkBack.Understand(text, lang);
        result = Describe(r);
        if (r != null && r.Heard != text.Trim()) heard = r.Heard;
    }
    catch (FormatException) { result = "throws"; }
    string spoken = TalkBack.CoachSpokenTo(text, lang) ?? "-";
    string ai = TalkBack.AiQuestion(text, lang) is { } coach ? "=" + coach : "-";
    L(lang, Esc(text), Esc(result), Esc(heard), spoken, ai);
    lines++;
    perLang[lang] = perLang.GetValueOrDefault(lang) + 1;
}

string[] langs = { "en", "nl", "de", "fr", "es", "it", "pt", "pl", "ru", "ja", "ko" };

// ───────────────────────────────────────────── the small things ─────────────────────────────────────────────

H("languages");
L(string.Join(",", TalkBack.Languages));
foreach (var code in new[] { "en", "en-US", "PT_br", "pt-BR", "xx", "", "JA", "ko-KR", "nl_NL", "zh", "De", "tr-TR", "İT" })
    L(Esc(code), TalkBack.Understands(code) ? "true" : "false");

H("asks");
foreach (TalkBackAsk ask in Enum.GetValues<TalkBackAsk>())
    L(ask.ToString(), TalkBack.IsReaction(ask) ? "true" : "false", TalkBack.ForJack(ask) ? "true" : "false",
        new TalkBackRequest(ask, "", false, "").ForCarlo ? "true" : "false", new TalkBackRequest(ask, "Fred", false, "").ForCarlo ? "true" : "false");

// Letters outside ASCII: ß, the Turkish İ and ı, Cyrillic, Korean (whole and in its letters), kana (whole and with the
// voicing mark apart), full-width, and marks in an order Unicode puts right
string[] unicode =
{
    "Das weiß ich", "DAS WEISS ICH", "das weiss ich schon", "Hör auf damit!", "HÖR AUF DAMIT ZU SAGEN", "Maße, Straße, GROẞ", "Wie groß ist der Abstand?",
    "İstanbul", "ısı", "QUİET", "quıet", "Jack, QUIET", "JACK, SİLENCE", "SILENCE", "sılence", "DİYARBAKIR ı I i İ", "Carlo, TITLE fıne İİ",
    "КАРЛО, СКОЛЬКО ТОПЛИВА?", "Карло, сколько топлива?", "Ещё раз", "ЕЩЁ РАЗ", "еще раз", "еще\u0308 раз", "Джек, тихо", "ДЖЕК, ТИХО!", "и\u0306 й Й", "Фрэд, как идёт гонка?", "Фред, как идет гонка",
    "잭, 조용히 해", "\u110C\u1162\u11A8, \u110C\u1169\u110B\u116D\u11BC\u1112\u1175 \u1112\u1162", "카를로, 연료 얼마나 남았어?", "프레드야 레이스 어때", "책, 조용", "젝 다시 말해줘",
    "ジャック、燃料はあとどれくらい？", "シ\u3099ャック、静かにして", "ｼﾞｬｯｸ 静かに", "カルロ、タイヤの温度はどう?", "フレッド、レースの状況は", "ターン５を練習したい", "ターン5を練習したい", "第３コーナー", "じゃく調子はどう",
    "Ｃａｒｌｏ， ｈｏｗ ｍｕｃｈ ｆｕｅｌ？", "How much fuel？", "how much fuel ?", "ΟΔΥΣΣΕΥΣ ς σ Σ", "ǅ ǆ Ǆ ǈ", "K K Å Å Ω Ω", "ſtop ſaying that", "ﬁre ﬂag ﬀ",
    "e\u0323\u0302 ệ e\u0302\u0323 Ệ", "a\u0301\u0328 a\u0328\u0301 ą\u0301", "o\u031B\u0301\u0323 ợ", "x\u0301 q\u0308 \u0301start", "。\u3099 、\u0301", "u\u0308\u0304 ǖ Ǖ", "ά ᾴ ᾅ Ά",
    "What’s the gap?", "what‘s the gap", "what's the gap", "don't say that", "l'écart devant ?", "Qu'est-ce que tu as dit ?", "d’essence", "Combien d'essence il reste ?",
    "¿Cuánta gasolina queda?", "¡Silencio!", "Répète, s'il te plaît.", "Proszę?", "Żółć gęślą jaźń ŁÓDŹ", "Ile paliwa zostało?", "Słucham?", "słucham cię", "Quão longe está o líder?", "Você pode falar de novo", "Já que, quanto combustível?",
    "Ja, ik wil bocht 5 oefenen", "Hé Carlo, hoeveel brandstof?", "Übersetzung ist schon am kürzesten", "Größe", "naïve coöperatie", "Ångström Æsir Øl œuvre ðð þþ đ ħ ł ø",
    "\u00A0Carlo,\u00A0fuel?\u00A0", "\u3000カルロ\u3000燃料は残りどれくらい\u3000", "fuel\u200Bcheck", "fuel\u00ADcheck", "１２３ laps ４５", "٥ laps", "lap ٣", "5\u20E3 laps", "🙂 fuel 🙂", "𝒻𝓊ℯ𝓁", "𠮷野家 の ピット", "😀",
    "", " ", "?", "...", "- - -", "1.5", "1,5 x", "T5", "t10", "T100", "5th", "a", "Carlo", "Jack.", "Fred!",
};

H("normalize");
foreach (var s in unicode) L(Esc(s), Esc(TalkBack.Normalize(s)));

// Every character of Unicode through Normalize, 256 (the first 65,536) or 4,096 at a time: a hash of what comes out.
// Each alone after a Latin letter, after a Cyrillic one, and between two marks on a Cyrillic letter.
H("normalize blocks");
for (int block = 0; block < 0x110000; block += block < 0x10000 ? 0x100 : 0x1000)
{
    var probe = new StringBuilder();
    int size = block < 0x10000 ? 0x100 : 0x1000;
    for (int cp = block; cp < block + size; cp++)
    {
        if (cp is >= 0xD800 and <= 0xDFFF or 0xFFFE) continue;   // U+FFFE: .NET's Normalize throws on it
        string c = char.ConvertFromUtf32(cp);
        probe.Append('a').Append(c).Append('и').Append(c).Append(" и\u0301").Append(c).Append("\u0323 ");
    }
    L(block.ToString("X"), Fnv(TalkBack.Normalize(probe.ToString())));
}
static string Fnv(string s)
{
    ulong h = 14695981039346656037UL;
    foreach (char c in s)
    {
        h = (h ^ (byte)(c & 0xFF)) * 1099511628211UL;
        h = (h ^ (byte)(c >> 8)) * 1099511628211UL;
    }
    return h.ToString("X16");
}

H("without repeats");
foreach (var s in new[]
{
    "Traffic did not hinder me. Traffic did not hinder me. Traffic did not hinder me. Traffic", "How much fuel? How much fuel?", "How much fuel?  How much fuel? how MUCH fuel",
    "Box now. Box now! Box", "One. Two. Three.", "A. B. A.", "Fuel.Fuel.", "Fuel. Fuel", "Fuel", "", "  ", "Fuel. ", " Fuel. fuel ", "Yes! Yes! Yes!", "Wat zei je? Wat zei je?",
    "燃料はあとどれくらい。 燃料はあとどれくらい。 燃料", "燃料。燃料。", "Quiet. Quiet. Qui", "Quiet. Quiet. Quiet please", "a. \t\n a.", "The gap is 1.5 seconds. The gap", "No. 5 is ahead. No. 5", "... ... ...", "Fuel. . Fuel.",
    "Carlo, fuel? Carlo, fuel? Jack, quiet.", "Fuel!\u00A0Fuel!", "Fuel。 Fuel。", "Fuel？ Fuel？", "x.  ", ". x", "Why? Because. Why?", "Stop. Stop it. Stop",
}) L(Esc(s), Esc(TalkBack.WithoutRepeats(s)));

H("first sentences");
foreach (var (text, count) in new[]
{
    ("The record is 1:32.4. It was set in 2019. Anything else?", 2), ("The record is 1:32.4. It was set in 2019. Anything else?", 1), ("The record is 1:32.4. It was set in 2019. Anything else?", 5),
    ("The record is 1:32.4. It was set in 2019. Anything else?", 0), ("\"Box this lap. Tyres are gone.\"", 1), ("“Box this lap. Tyres are gone.”", 2), ("„Box diese Runde. Reifen sind hin.“", 1), ("«Rentre ce tour. Les pneus sont morts.»", 1),
    ("\"", 2), ("\"\"", 2), ("\"a\"", 2), ("“a", 2), ("  One.\r\nTwo.\nThree.  ", 2), ("One!Two!Three!", 2), ("周回記録は1分32秒です。 2019年に出ました。 他には？", 2), ("No full stop here", 3), ("", 2), ("   ", 1),
    ("A.  B.   C.", 2), ("\" A. B. \"", 1), ("»A. B.«", 1), ("Dr. No is here. Second.", 1),
}) L(count.ToString(inv), Esc(text), Esc(TalkBack.FirstSentences(text, count)));

H("without phrase");
foreach (var phrase in new[] { "radio Carlo", "hey engineer", "pit wall", "ok", "Jack", "ラジオ", "Hé Carlo", "box box box", "ingenieur" })
    foreach (var heard in new[]
    {
        "Radio Carlo, how much fuel?", "Radiocarlo how much fuel", "Radio car lo, fuel", "Radio Karlo. Fuel?", "Ready o Carlo fuel", "How much fuel?", "radio", "Radio Carlo", "",
        "Hey engineer, box?", "Hay engineer box", "He injineer when do I box", "Pit wall, gap ahead?", "Pitwall gap", "Bit wall! gap", "ok fuel", "Jack, quiet", "Jak quiet", "Jacques, quiet", "ラジオ、燃料は", "ラジオ 燃料",
        "E Carlo, quanto?", "Hekarlo fuel", "Box box box, tyres?", "Boxbox box tyres", "Ingenieur, hoeveel brandstof?", "In genieur hoeveel", "  Radio   Carlo ,  fuel  ", "Radio Carlo?! fuel",
    }) L(Esc(phrase), Esc(heard), Esc(TalkBack.WithoutPhrase(heard, phrase)));

H("without wake phrase");
var names = ((string Coach, string[] Forms)[])Private("Names");
{
    var wake = new List<(string Heard, string Coach)>
    {
        ("Hekarlo, resplan aanpassen lengte 20 gronden.", "Carlo"), ("Hekarlow, set-resplan denkde op 20 gronden.", "Carlo"), ("Hek alho, hoe is het weer?", "Carlo"),
        ("Ej Jack, hoe gaat vandaag?", "Jack"), ("Hef Red, ik bedoel de echte laatste race die Max gereden heeft.", "Fred"), ("Hey Fred, hoe heeft Max verstappen uitgedaan?", "Fred"),
        ("hekalo", "Carlo"), ("Hoeveel brandstof hebben we nog?", "Carlo"), ("Hey Carlo, bij volgende race heeft een lengte van 20 gronden.", "Carlo"),
        ("", "Carlo"), ("  ", "Jack"), ("Hey Max, fuel?", "Max"), ("Carlo", "Carlo"), ("a b c d", "Jack"), ("He, Jack! fuel", "Jack"), ("A Fred. How is the race?", "Fred"), ("Hi, Carlos... fuel", "Carlo"),
    };
    foreach (var (coach, forms) in names)
        foreach (var form in forms)
        {
            wake.Add(($"{form}, hoeveel brandstof?", coach));
            wake.Add(($"Hey {form}, hoeveel brandstof?", coach));
            wake.Add(($"he{form} hoeveel brandstof", coach));
            if (form.Length >= 4) wake.Add(($"E {form[..2]} {form[2..]} hoeveel", coach));
            if (form.Length >= 4) wake.Add(($"hej {form[..^1]}. hoeveel", coach));
            wake.Add(($"x{form}x hoeveel brandstof", coach));
            wake.Add(($"{form}", coach == "Jack" ? "Carlo" : "Jack"));
        }
    foreach (var (heard, coach) in wake) L(coach, Esc(heard), Esc(TalkBack.WithoutWakePhrase(heard, coach, "nl")));
}

// ───────────────────────────────────────────── Carlo's answers ─────────────────────────────────────────────

// A situation as "Field=value;Field=value" on TalkBackFacts (the Rust test reads the same line), then Carlo's answer to
// every question in it.
H("carlo answers");
{
    const string race = "InCar=true;Race=true;FuelLitres=42.5;LitresPerLap=2.8;LapsToGo=12.4;TimeLeft=1500;LapInProgress=8;PlanKnown=true;Position=4;Cars=20;" +
        "GapAhead=1.2;GapBehind=0.8;NameAhead=Verstappen;NameBehind=Norris;TyreFront=85;TyreRear=92.5;Rain=0;TrackTemp=31.4;AirTemp=22.6;" +
        "LastLap=92.345;BestLap=91.8;RecentAverage=92.1;AheadLastLap=92.6;Leader=Hamilton;FastestTime=91.2;FastestName=Leclerc;FastestFullName=Charles Leclerc;" +
        "PressureFront=172.4;PressureRear=168.6;BrakeFront=455;BrakeRear=512;DamageAero=0;DamageEngine=0;DamageSuspension=0;DamageBrakes=0;TyreWear=0.12";
    const string practice = "InCar=true;FuelLitres=30;LitresPerLap=2.5;TimeLeft=600;LapInProgress=5;TyreFront=70;TyreRear=75;LastLap=95.2;BestLap=94.9;RecentAverage=95.3";
    var specs = new List<string> { "", "InCar=true", race, practice };
    foreach (var change in new[]
    {
        "FuelLitres=-1", "LitresPerLap=0", "FuelLitres=10", "FuelLitres=35.28", "FuelLitres=34.7", "LapsToGo=-1", "NextStop=12/20.5", "NextStop=8/20.5", "NextStop=7/0;NextStopWork=0/true/Soft/2.8",
        "NextStop=14/31.5;NextStopWork=31.5/true/Medium/2.8", "NextStop=20/12;NextStopWork=12/false/Unknown/2.8;FuelLitres=5", "PlanKnown=false", "Race=false", "TimeLeft=89.9", "TimeLeft=90", "TimeLeft=150", "TimeLeft=210",
        "TimeLeft=0;LapsToGo=-1", "TimeLeft=45;LapsToGo=-1", "TimeLeft=630;LapsToGo=-1", "Race=false;TimeLeft=0", "Position=1", "Position=0", "Position=20", "Cars=1", "Cars=0;Position=3", "Position=20;GapBehind=NaN",
        "GapAhead=NaN", "GapBehind=NaN", "GapAhead=NaN;GapBehind=NaN;Position=0;Cars=0", "NameAhead=", "NameBehind=", "NameAhead=;NameBehind=;GapAhead=12.345;GapBehind=0.05",
        "TyreFront=NaN", "TyreRear=NaN", "TyreFront=0", "TyreFront=45;TyreRear=52", "TyreFront=118;TyreRear=104", "TyreFront=110;TyreRear=110", "TyreFront=60;TyreRear=59.9", "TyreFront=84.5;TyreRear=85.5",
        "TyresCold=40;TyresHot=90", "TyreWorkLow=70;TyreWorkHigh=95", "TyreWorkLow=70.5;TyreWorkHigh=70.5", "TyreWear=NaN", "TyreWear=0.019", "TyreWear=0.02", "TyreWear=0.555",
        "PressureFront=NaN", "PressureFront=0", "PressureFront=26.45;PressureRear=25.95", "PressureFront=26.45;PressureRear=NaN", "PressureFront=59.96;PressureRear=60.5",
        "PressureWorkFrontLow=170.4;PressureWorkFrontHigh=176.5;PressureWorkRearLow=165.5;PressureWorkRearHigh=171.2", "PressureWorkFrontLow=25.5;PressureWorkFrontHigh=26.5;PressureWorkRearLow=24.5;PressureWorkRearHigh=25.5",
        "PressureFront=26;PressureRear=25;PressureWorkFrontLow=25.55;PressureWorkFrontHigh=26.45;PressureWorkRearLow=24.5;PressureWorkRearHigh=25.25", "PressureWorkFrontLow=170;PressureWorkRearLow=0",
        "CarGripSlow=1.84", "CarGripSlow=1.85;CarGripFast=2.65;CarDownforce=true", "CarGripSlow=1.25;CarGripFast=1.3;CarDownforce=false", "CarGripSlow=1.45;CarDownforce=true", "CarGripSlow=1.15;CarGripFast=NaN;CarDownforce=false",
        "CarGripSlow=1.8;CarBrakeSlow=1.6;CarBrakeFast=1.85", "CarGripSlow=1.8;CarBrakeSlow=1.6;CarBrakeFast=1.75", "CarGripSlow=1.8;CarBrakeSlow=1.65;CarBrakeFast=1.85", "CarGripSlow=1.8;CarBrakeSlow=1.2",
        "CarGripSlow=2.05;CarGripFast=3.15;CarDownforce=true;CarBrakeSlow=1.9;CarBrakeFast=2.9;TyreWorkLow=75;TyreWorkHigh=98;CarTrackLap=88.4;CarTrackQuick=89.9", "CarGripSlow=1.5;CarTrackLap=90;CarTrackQuick=90", "CarGripSlow=1.5;CarTrackLap=0;CarTrackQuick=90",
        "Shift=Limiter/0/0/0", "Shift=One/0/7200/0", "Shift=FromGear/4/7400/0", "Shift=Spread/0/6800/7600", "Shift=Unknown/3/7000/7100",
        "BrakeFront=NaN", "BrakeFront=0", "BrakeFront=455;BrakeRear=NaN", "BrakeFront=855;BrakeRear=640", "BrakeFront=640;BrakeRear=850", "BrakeFront=295;BrakeRear=305", "BrakeFront=445;BrakeRear=435", "BrakeFront=444.9;BrakeRear=1234.5",
        "BrakeCold=200;BrakeHot=600;BrakeFront=250;BrakeRear=600", "Rain=NaN", "Rain=0.019", "Rain=0.02", "Rain=0.149;RainTrend=1", "Rain=0.15;RainTrend=-1", "Rain=0.449", "Rain=0.45;RainTrend=1", "Rain=1", "Rain=0;RainTrend=1",
        "TrackTemp=NaN", "TrackTemp=0", "AirTemp=NaN", "TrackTemp=30.5;AirTemp=21.5", "ForecastRainLap=12", "ForecastRainLap=8", "ForecastRainLap=12;Rain=0.3",
        "DamageAero=NaN;DamageEngine=NaN;DamageSuspension=NaN;DamageBrakes=NaN", "DamageAero=0.049", "DamageAero=0.05", "DamageAero=0.3;DamageEngine=0.3;DamageSuspension=0.3;DamageBrakes=0.3",
        "DamageAero=0.12;DamageEngine=0.62;DamageSuspension=0.37;DamageBrakes=0.01", "DamageAero=0.125;DamageSuspension=NaN", "DamageEngine=0.25", "DamageBrakes=0.249", "DamageSuspension=0.975",
        "LastLap=0", "BestLap=0", "LastLap=91.804", "LastLap=91.806", "LastLap=91.8;BestLap=91.8", "RecentAverage=0", "RecentAverage=91.85", "RecentAverage=91.9", "AheadLastLap=0", "AheadLastLap=92.49", "AheadLastLap=92.5",
        "AheadLastLap=92.2", "AheadLastLap=91.9", "Race=false;RecentAverage=95;BestLap=0", "Leader=", "Leader=Hamilton;Position=0",
        "SetupChange=Camber/Front/Down/CamberTooMuch", "SetupChange=RearWing/Rear/Up/EntryOversteer;SetupAdviceReady=true", "SetupAdviceReady=true",
        "FastestTime=0", "FastestTime=0;LapInProgress=2", "FastestTime=0;LapInProgress=3", "FastestIsYou=true", "FastestTime=91.8", "FastestTime=92.5", "BestLap=0;FastestTime=90",
        "Compound=Wet;Rain=0.01", "Compound=Wet;Rain=0.02", "Compound=Inter;Rain=0.3", "Compound=Soft;Rain=0.25", "Compound=Soft;Rain=0.249", "Compound=Hard;Rain=0.12", "Rain=0.119", "Rain=0.04;RainTrend=1", "Rain=0.04;RainTrend=0",
        "Rain=0.039;RainTrend=1", "Rain=0.02", "Rain=0.019;ForecastRainLap=20", "RainLimits=ams2;Rain=0.4", "RainLimits=ams2;Rain=0.3", "RainLimits=ams2;Rain=0.25;RainTrend=0", "RainLimits=ams2;Rain=0.2;RainTrend=1", "RainLimits=ams2;Compound=Wet;Rain=0.019",
        "NextStop=8/0", "NextStop=3/10", "FuelLitres=20", "FuelLitres=20;NextStop=12/30", "FuelLitres=34.72", "TyreFront=111", "TyreFront=111;DamageEngine=0.9", "DamageSuspension=0.25", "DamageSuspension=0.25;TyreFront=40;TyreRear=40",
        "TyreFront=40;TyreRear=59", "GapAhead=1.49;AheadLastLap=92.445", "GapAhead=1.49;AheadLastLap=92.44", "GapAhead=1.5", "GapAhead=1.49;Position=1", "GapAhead=1.49;NameAhead=", "GapAhead=3;GapBehind=0.99", "GapAhead=3;GapBehind=1",
        "GapAhead=3;GapBehind=0.5;NameBehind=", "GapAhead=3;GapBehind=5;LapsToGo=3", "GapAhead=3;GapBehind=5;LapsToGo=3.01;FuelLitres=50", "GapAhead=3;GapBehind=5", "GapAhead=3;GapBehind=5;LitresPerLap=0", "GapAhead=3;GapBehind=5;TyreFront=NaN",
        "GapAhead=NaN;GapBehind=NaN;TyreFront=NaN;TyreRear=NaN;LapsToGo=2;FuelLitres=40",
    }) specs.Add(race + ";" + change);
    foreach (var change in new[] { "TimeLeft=0", "TimeLeft=59", "TimeLeft=90", "TimeLeft=5400", "FuelLitres=-1", "LitresPerLap=0", "Position=3;Cars=12", "Race=true", "RecentAverage=94.95", "RecentAverage=95", "BestLap=0" })
        specs.Add(practice + ";" + change);
    // And situations thrown together: every field from a short list of values, by a counter that walks through them
    {
        var choices = new (string Field, string[] Values)[]
        {
            ("Race", new[] { "true", "false" }), ("FuelLitres", new[] { "-1", "0", "8.5", "44.25", "101" }), ("LitresPerLap", new[] { "0", "2.15", "3.6" }), ("LapsToGo", new[] { "-1", "0", "2.5", "3", "18.75" }),
            ("TimeLeft", new[] { "0", "75", "95", "3599" }), ("LapInProgress", new[] { "1", "2", "9", "30" }), ("PlanKnown", new[] { "true", "false" }), ("NextStop", new[] { "", "9/0", "9/25.5", "15/40" }),
            ("Position", new[] { "0", "1", "2", "12" }), ("Cars", new[] { "0", "1", "12", "30" }), ("GapAhead", new[] { "NaN", "0.4", "1.45", "22.5" }), ("GapBehind", new[] { "NaN", "0.3", "0.99", "9.25" }),
            ("NameAhead", new[] { "", "Alonso" }), ("NameBehind", new[] { "", "Pérez" }), ("TyreFront", new[] { "NaN", "0", "52.4", "88.5", "115.5" }), ("TyreRear", new[] { "NaN", "48.6", "91.5", "121" }),
            ("TyreWear", new[] { "NaN", "0.01", "0.335" }), ("PressureFront", new[] { "NaN", "27.25", "181.5" }), ("PressureRear", new[] { "NaN", "26.85", "179.5" }), ("BrakeFront", new[] { "NaN", "280", "505", "900" }),
            ("BrakeRear", new[] { "NaN", "265", "495", "870" }), ("Rain", new[] { "NaN", "0", "0.03", "0.13", "0.3", "0.6" }), ("RainTrend", new[] { "-1", "0", "1" }), ("TrackTemp", new[] { "NaN", "18.5", "41.5" }),
            ("AirTemp", new[] { "NaN", "14.5", "29.5" }), ("ForecastRainLap", new[] { "0", "5", "25" }), ("DamageAero", new[] { "NaN", "0", "0.07", "0.4" }), ("DamageEngine", new[] { "NaN", "0", "0.26" }),
            ("DamageSuspension", new[] { "NaN", "0", "0.15" }), ("DamageBrakes", new[] { "NaN", "0", "0.55" }), ("LastLap", new[] { "0", "88.123", "90.5" }), ("BestLap", new[] { "0", "88.12", "89.95" }),
            ("RecentAverage", new[] { "0", "88.2", "90.05" }), ("AheadLastLap", new[] { "0", "88.3", "91" }), ("Leader", new[] { "", "Sainz" }), ("Compound", new[] { "Unknown", "Medium", "Inter", "Wet" }),
            ("FastestTime", new[] { "0", "87.5", "89.95" }), ("FastestName", new[] { "Piastri" }), ("FastestIsYou", new[] { "false", "true" }), ("RainLimits", new[] { "default", "ams2" }),
            ("CarGripSlow", new[] { "NaN", "1.35", "2.25" }), ("CarGripFast", new[] { "NaN", "1.4", "3.05" }), ("CarDownforce", new[] { "null", "true", "false" }), ("CarBrakeSlow", new[] { "NaN", "1.45" }),
            ("CarBrakeFast", new[] { "NaN", "1.55", "2.45" }), ("Shift", new[] { "Unknown/0/0/0", "Limiter/0/0/0", "One/0/8100/0", "FromGear/3/6900/0", "Spread/0/7100/7900" }),
        };
        uint seed = 20261201;
        for (int i = 0; i < 60; i++)
        {
            var sb = new StringBuilder("InCar=true");
            foreach (var (field, values) in choices)
            {
                seed = seed * 1664525u + 1013904223u;
                string value = values[(int)((seed >> 16) % (uint)values.Length)];
                if (value.Length > 0 || field is "NameAhead" or "NameBehind" or "Leader") sb.Append(';').Append(field).Append('=').Append(value);
            }
            specs.Add(sb.ToString());
        }
    }
    foreach (var spec in specs)
    {
        L("facts", spec);
        var facts = Facts(spec);
        foreach (TalkBackAsk ask in Enum.GetValues<TalkBackAsk>())
        {
            if (ask is TalkBackAsk.Quiet or TalkBackAsk.TalkAgain or TalkBackAsk.SetupFact or TalkBackAsk.Corner or TalkBackAsk.Traffic or TalkBackAsk.NoTraffic or TalkBackAsk.RaceInfo
                or TalkBackAsk.Gear or TalkBackAsk.HowAmIDoing or TalkBackAsk.WhereLosing or TalkBackAsk.BrakePoint or TalkBackAsk.HowWasLap or TalkBackAsk.WhatToWorkOn
                or TalkBackAsk.TrackLimits or TalkBackAsk.RaceStatus or TalkBackAsk.MuteThat or TalkBackAsk.Thanks or TalkBackAsk.RadioCheck or TalkBackAsk.Frustrated
                or TalkBackAsk.Tired or TalkBackAsk.Happy or TalkBackAsk.Sorry) continue;   // all "talk_no_data"; Repeat stands for them
            L(ask.ToString(), Message(TalkBack.CarloAnswer(ask, facts)));
        }
    }
}

TalkBackFacts Facts(string spec)
{
    var facts = new TalkBackFacts();
    foreach (var part in spec.Split(';', StringSplitOptions.RemoveEmptyEntries))
    {
        int eq = part.IndexOf('=');
        string field = part[..eq], value = part[(eq + 1)..];
        var p = typeof(TalkBackFacts).GetProperty(field)!;
        string[] v = value.Split('/');
        object? set = field switch
        {
            "NextStop" => new PlannedStop { Lap = int.Parse(v[0], inv), FuelToAdd = float.Parse(v[1], inv) },
            "NextStopWork" => new StopWork(float.Parse(v[0], inv), bool.Parse(v[1]), Enum.Parse<CompoundKind>(v[2]), float.Parse(v[3], inv)),
            "Shift" => new ShiftPlan(Enum.Parse<ShiftPlanKind>(v[0]), int.Parse(v[1], inv), int.Parse(v[2], inv), int.Parse(v[3], inv)),
            "SetupChange" => new SetupChange(Enum.Parse<SetupParam>(v[0]), Enum.Parse<Axle>(v[1]), Enum.Parse<Adjust>(v[2]), Enum.Parse<Symptom>(v[3]), 0.8f, 2),
            "RainLimits" => value == "ams2" ? RaceEngineer.Ams2Rain : RaceEngineer.DefaultRain,
            "CarDownforce" => value == "null" ? null : bool.Parse(value),
            _ when p.PropertyType == typeof(bool) => bool.Parse(value),
            _ when p.PropertyType == typeof(int) => int.Parse(value, inv),
            _ when p.PropertyType == typeof(float) => float.Parse(value, inv),
            _ when p.PropertyType.IsEnum => Enum.Parse(p.PropertyType, value),
            _ => value,
        };
        p.SetValue(facts, set);
    }
    return facts;
}

// ───────────────────────────────────────────── a corner on the map ─────────────────────────────────────────────

// A map as "number/official/kind/name;..." (official empty for none), then what TurnFor finds for each request:
// kind, number, words -> the turn's own number
H("turn for");
{
    var maps = new[]
    {
        "",
        "1/1/Hairpin/La Source;2/3/Fast/Eau Rouge;3/4/Fast/Raidillon;4/5/Fast/;5/7/Medium/Les Combes;6/9/Slow/Bruxelles;7/10/Medium/;8/12/Fast/Pouhon;9/15/Medium/Stavelot;10/17/Fast/Blanchimont;11/18/Slow/Bus Stop;12//Slow/Bus Stop",
        "1//Medium/Turn 1;2//Hairpin/The Hairpin;3//Hairpin/Curva do Sol;4//Fast/S;5//Slow/  ;6//Medium/Corkscrew;7//Slow/Rainey Curve;8//Medium/Curva Parabolica;9//Fast/Großer Bogen;10//Slow/Virage de la Chapelle",
        "5/2/Slow/Senna S;6/1/Medium/Descida do Lago;7//Hairpin/Bico de Pato;8/1/Fast/Mergulho",
        "2//Medium/;3//Medium/",
    };
    var requests = new (CornerAskKind Kind, int? Number, string Words)[]
    {
        (CornerAskKind.Another, null, ""), (CornerAskKind.First, null, ""), (CornerAskKind.Last, null, ""), (CornerAskKind.Hairpin, null, ""), (CornerAskKind.Turn, null, ""),
        (CornerAskKind.Turn, 1, ""), (CornerAskKind.Turn, 2, ""), (CornerAskKind.Turn, 3, ""), (CornerAskKind.Turn, 5, ""), (CornerAskKind.Turn, 12, ""), (CornerAskKind.Turn, 18, ""), (CornerAskKind.Turn, 99, ""), (CornerAskKind.Turn, 0, ""),
        (CornerAskKind.Named, null, ""), (CornerAskKind.Named, null, "lets work on eau rouge"), (CornerAskKind.Named, null, "practise o rouge"), (CornerAskKind.Named, null, "raidilon"), (CornerAskKind.Named, null, "radillion please"),
        (CornerAskKind.Named, null, "work on the la source hairpin"), (CornerAskKind.Named, null, "les combes"), (CornerAskKind.Named, null, "combes"), (CornerAskKind.Named, null, "do bruxelles and pouhon"), (CornerAskKind.Named, null, "blanchimon"),
        (CornerAskKind.Named, null, "blanchimo"), (CornerAskKind.Named, null, "stavelo"), (CornerAskKind.Named, null, "stavel"), (CornerAskKind.Named, null, "bus stop"), (CornerAskKind.Named, null, "stop bus"), (CornerAskKind.Named, null, "bus"),
        (CornerAskKind.Named, null, "the corkscrew"), (CornerAskKind.Named, null, "korkscrew"), (CornerAskKind.Named, null, "curva do sol"), (CornerAskKind.Named, null, "sol"), (CornerAskKind.Named, null, "practise the hairpin"), (CornerAskKind.Named, null, "hairpen"),
        (CornerAskKind.Named, null, "rainey"), (CornerAskKind.Named, null, "rainy curve"), (CornerAskKind.Named, null, "parabolica"), (CornerAskKind.Named, null, "parabolika"), (CornerAskKind.Named, null, "paraboliqa curva"), (CornerAskKind.Named, null, "Großer Bogen"),
        (CornerAskKind.Named, null, "grosser bogen"), (CornerAskKind.Named, null, "groser bogen"), (CornerAskKind.Named, null, "virage de la chapelle"), (CornerAskKind.Named, null, "chapel"), (CornerAskKind.Named, null, "chapele"), (CornerAskKind.Named, null, "s"),
        (CornerAskKind.Named, null, "turn 1"), (CornerAskKind.Named, null, "senna"), (CornerAskKind.Named, null, "senna s"), (CornerAskKind.Named, null, "descida lago"), (CornerAskKind.Named, null, "descida do lago mergulho"), (CornerAskKind.Named, null, "bico pato"),
        (CornerAskKind.Named, null, "mergulio"), (CornerAskKind.Named, null, "lago descida"),
    };
    foreach (var spec in maps)
    {
        L("map", spec);
        var map = new TrackCornerMap();
        foreach (var part in spec.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var v = part.Split('/');
            map.Turns.Add(new TrackTurn { Number = int.Parse(v[0], inv), Official = v[1].Length > 0 ? int.Parse(v[1], inv) : null, Kind = Enum.Parse<TurnKind>(v[2]), Name = v[3].Length > 0 ? v[3] : null });
        }
        foreach (var (kind, number, words) in requests)
            L(kind.ToString(), number?.ToString(inv) ?? "", Esc(words), TalkBack.TurnFor(new CornerAsk(kind, number, words), map)?.Number.ToString(inv) ?? "-");
    }
}

// ───────────────────────────────────────────── the sentences ─────────────────────────────────────────────

// The cases of tools/talkback-sim, each in its own language and in the next two of the list
H("understand");
{
    string sim = File.ReadAllText(Path.Combine(repo, "tools", "talkback-sim", "TalkBackSim", "Program.cs"));
    int from = sim.IndexOf("static class Cases", StringComparison.Ordinal);
    foreach (Match m in Regex.Matches(sim[from..], "new\\(\"(\\w\\w)\", \"((?:[^\"\\\\]|\\\\.)*)\", "))
    {
        string lang = m.Groups[1].Value, text = Regex.Unescape(m.Groups[2].Value);
        int at = Array.IndexOf(langs, lang);
        U(lang, text);
        if (at < 0) continue;
        U(langs[(at + 1) % langs.Length], text);
        U(langs[(at + 4) % langs.Length], text);
    }
    foreach (var (lang, text) in new[]
    {
        ("en", "What's the track record here?"), ("en", "Carlo, which car is fastest in a straight line?"), ("en", "Jack, should I use more kerb in the chicane?"), ("en", "Why did Carlo call me in?"),
        ("en", "Did Fred see that overtake?"), ("en", "You said box but I had fuel?"), ("en", "The spotter audio is broken."), ("en", "What?"), ("en", string.Join(' ', Enumerable.Repeat("and then", 21))),
        ("en", string.Join(' ', Enumerable.Repeat("and then", 20))), ("nl", "Wat is het baanrecord hier?"), ("nl", "Waarom zei Carlo dat?"), ("nl", "Fred, hoef hij is vijf, gevijf."), ("nl", "Goorlo, hoeveel is 5?"), ("nl", "Jack, hoeveel is VVV?"),
        ("pl", "Jak było w pierwszym zakręcie"), ("de", "Wie ist der Streckenrekord hier?"), ("fr", "Quel est le record de la piste ?"), ("ko", "여기 코스 레코드가 뭐야?"), ("nl", "Carlo, wat gaan we vandaag doen?"),
        ("nl", "Carlos, Carlos, wat gaan we vandaag doen?"), ("nl", "Jack, wat heb jij gisteren gedaan?"), ("nl", "Jack, wat heb jij geestegd aan?"), ("nl", "Vret, heb je nog mooie wedstrijden gezien aan Vloep weekend?"),
        ("en", "Carlo, what are we doing today?"), ("nl", "Carlo, resplan aanpassen lengte 20 gronden."), ("nl", "Carlo, set-resplan denkde op 20 gronden."), ("nl", "Carlo, hoe is het weer?"), ("nl", "Jack, hoe gaat vandaag?"),
        ("nl", "Carlo, bij volgende race heeft een lengte van 20 gronden."), ("it", "gia, quanto carburante?"), ("it", "ed, silenzio"), ("pl", "jak daleko jest lider"), ("pl", "jak cisza"), ("ko", "제게 다시 말해줘"),
    }) U(lang, text);
    // The letters outside ASCII, in a few languages each
    foreach (var s in unicode)
        foreach (var lang in new[] { "en", "de", "ru", "ko", "ja", "fr", "pl" }) U(lang, s);
    // Digits that are no 0-9 where a number is read: the C# throws on some of them
    foreach (var (lang, text) in new[]
    {
        ("ja", "ターン５を練習したい"), ("ja", "第３コーナーを練習"), ("ja", "コーナー１２"), ("ko", "５번 코너 연습하자"), ("ko", "코너 ٣"), ("en", "practise turn ５"), ("en", "practise turn ٥"), ("en", "the ５th corner"), ("en", "t５"),
        ("en", "work on turn 5١"), ("en", "the race is ２０ laps"), ("en", "the race is 2０ laps"), ("en", "the race is 20 point ５ hours long"), ("en", "the race is 1.５ hours"), ("en", "fuel is ２ times"), ("en", "fuel is 2.５ times"),
        ("en", "２ times fuel"), ("ko", "레이스는 １2랩"), ("ja", "レースは２０周"), ("ja", "レースは2０周です"), ("ja", "燃料 2 point ５倍"), ("en", "rain around lap １２"), ("nl", "de race is ２０ ronden"), ("ru", "гонка ２０ кругов"),
        ("en", "where do I brake for turn ５"), ("en", "the race is 1.5 hours"), ("en", "the race is 1,5 hours long and fuel is 1.5 times"), ("en", "tyre wear is x 2"), ("en", "3x tyre wear and 2 x fuel usage"), ("en", "fuel 8 times"),
    }) U(lang, text);

    // Made from the phrase tables
    foreach (var lang in langs) new Sentences(lang, U).All();
}

// What the golden holds, per language: on the console, for the report
Console.WriteLine($"understand: {lines} sentences");
foreach (var lang in langs) Console.WriteLine($"  {lang}: {perLang.GetValueOrDefault(lang)}");
File.WriteAllText(Path.Combine(coaching, "testdata", "talkback_golden.txt"), o.ToString(), new UTF8Encoding(false));
Console.WriteLine($"{o.Length} characters written");

static object Private(string name) => typeof(TalkBack).GetField(name, BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;

/// <summary>The sentences of one language, made from its phrase tables.</summary>
sealed class Sentences
{
    private readonly string _lang;
    private readonly Action<string, string> _say;
    private readonly object _words;
    private readonly List<(string Table, string Path, string Pattern)> _patterns = new();
    private readonly string[] _greetings, _fillers, _everyone, _nameForms;
    private readonly (string, string)[] _namesInTwo;
    private readonly List<string> _base = new();
    private int _turn;

    private static object Private(string name) => typeof(TalkBack).GetField(name, BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
    private static object? Of(string dictionary, string lang) => ((IDictionary)Private(dictionary))[lang];
    private static T Get<T>(object o, string property) => (T)o.GetType().GetProperty(property)!.GetValue(o)!;

    public Sentences(string lang, Action<string, string> say)
    {
        _lang = lang;
        _say = say;
        _words = Of("Words", lang)!;
        _greetings = Get<string[]>(_words, "Greetings");
        _fillers = Get<string[]>(_words, "Fillers");
        _everyone = Get<string[]>(_words, "Everyone");
        _namesInTwo = Get<(string, string)[]>(_words, "NamesInTwo");
        _nameForms = ((ValueTuple<string, string[]>[])Private("Names")).SelectMany(n => n.Item2).ToArray();
        foreach (var table in new[] { "Words", "ChatVocabulary", "JackVocabulary", "GearQuestions", "QuestionWords", "SetupVocabulary", "RaceVocabulary" })
            foreach (var (path, leaf) in Leaves(Of(table, lang), ""))
                if (leaf is Regex re) _patterns.Add((table, path, re.ToString()));
    }

    /// <summary>Every pattern (and every word list) under an object of a phrase table.</summary>
    private static IEnumerable<(string Path, object Leaf)> Leaves(object? o, string path)
    {
        switch (o)
        {
            case null: yield break;
            case Regex or string: yield return (path, o); yield break;
            case ITuple t:
                for (int i = 0; i < t.Length; i++)
                    foreach (var x in Leaves(t[i], path + "." + (t[i] is Enum e ? e.ToString() : i.ToString()))) yield return x;
                yield break;
            case IEnumerable list:
                int n = 0;
                foreach (var item in list)
                    foreach (var x in Leaves(item, path + "[" + n++ + "]")) yield return x;
                yield break;
        }
        if (o.GetType().IsPrimitive || o is Enum) yield break;
        foreach (var p in o.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
            foreach (var x in Leaves(p.GetValue(o), path + "." + p.Name)) yield return x;
    }

    private string Pick(string[] from) => from.Length == 0 ? "" : from[_turn % from.Length];
    private static string Tidy(string s) => Regex.Replace(s, " +", " ").Trim();
    private void Say(string text) { if (Tidy(text).Length > 0) _say(_lang, Tidy(text)); }
    private List<string> Of(string table, string pathStart, int perBranch = 1, int cap = 6) =>
        _patterns.Where(p => p.Table == table && p.Path.StartsWith(pathStart, StringComparison.Ordinal)).SelectMany(p => Sampler.Samples(p.Pattern, perBranch, cap)).Select(Tidy).Where(s => s.Length > 0).Distinct().ToList();

    public void All()
    {
        // One or two sentences for every alternative of every pattern, bare and in a carrier
        foreach (var (table, path, pattern) in _patterns)
        {
            // The settings and the question words are short words: fewer of each (they come back in the combinations)
            int cap = table is "SetupVocabulary" ? 5 : table is "QuestionWords" or "GearQuestions" ? 6 : 14;
            foreach (var s in Sampler.Samples(pattern, 2, cap))
            {
                string sample = Tidy(s);
                if (sample.Length == 0) continue;
                _base.Add(sample);
                Say(sample);
                Carrier(sample);
            }
        }
        Names();
        Setup();
        Corners();
        Race();
    }

    private void Carrier(string x)
    {
        _turn++;
        string name = _nameForms[_turn % _nameForms.Length], other = _base[(_turn * 7919) % _base.Count];
        string cap = char.ToUpperInvariant(x[0]) + x[1..];
        switch (_turn % 16)
        {
            case 0: Say($"{name}, {x}"); break;
            case 1: Say($"{cap}, {name}."); break;
            case 2: Say($"{Pick(_greetings)} {name}, {x}?"); break;
            case 3: Say($"{Pick(_everyone)}, {x}"); break;
            case 4: Say($"{x} {Pick(_fillers)}"); break;
            case 5: Say($"{cap}?"); break;
            case 6: Say($"{Pick(_fillers)} {x} {Pick(_everyone)}"); break;
            case 7: Say($"{x} {other}"); break;
            case 8: Say($"{other} {x}?"); break;
            case 9: Say($"{cap}. {cap}. {cap}"); break;
            case 10: Say($"{x} {string.Join(' ', Enumerable.Repeat(other, 4))}"); break;
            case 11: Say($"{name[..^1]}x {x}"); break;   // a name a letter off
            case 12: Say($"{name}{x}"); break;            // a name glued on
            case 13: Say($"{Pick(_greetings)} {x.ToUpperInvariant()}!"); break;
            case 14: Say(_namesInTwo.Length > 0 ? $"{_namesInTwo[0].Item1}, {x}" : $"{x}, {Pick(_greetings)} {name}"); break;
            case 15: Say($"{name} {name} {x} {Pick(_fillers)} {Pick(_fillers)}"); break;
        }
    }

    /// <summary>Every form of every name, alone, in front, behind, a letter off, glued on; and "everyone".</summary>
    private void Names()
    {
        var commands = Of("Words", ".Commands", 1, 3);
        var questions = Of("Words", ".Questions", 1, 2);
        var thanks = Of("ChatVocabulary", "[" , 1, 2).Take(0).ToList();
        int i = 0;
        foreach (var form in _nameForms)
        {
            string c = commands[i % commands.Count], q = questions[i % questions.Count];
            i++;
            Say(form);
            Say($"{form} {c}");
            Say($"{q} {form}");
            Say($"{Pick(_greetings)} {form} {q}");
            Say($"{form}{c}");
            if (form.Length >= 3)
            {
                Say($"{form[..^1]} {q}");
                Say($"{form[1..]} {c}");
                Say($"{form[..1]}{form} {q}");
                Say($"{q} {form[..^1]}e");
            }
            Say($"{form} {form}");
            Say($"{form} {_nameForms[(i * 5) % _nameForms.Length]} {q}");
        }
        foreach (var all in _everyone)
            foreach (var c in commands.Take(4))
            {
                Say($"{all} {c}");
                Say($"{c} {all}");
                Say($"{all}, {Pick(_greetings)} {c}");
            }
        foreach (var filler in _fillers)
        {
            Say(filler);
            Say($"{filler} {filler}");
            Say($"{commands[0]} {filler}");
            Say($"{filler}, {_nameForms[0]}, {questions[0]} {filler}?");
        }
        foreach (var greeting in _greetings)
        {
            Say(greeting);
            Say($"{greeting} {_nameForms[i++ % _nameForms.Length]}");
            Say($"{greeting} {greeting} {questions[i % questions.Count]}");
        }
        _ = thanks;
    }

    /// <summary>Every setting with every thing said about it, an axle now and then; and the limits without a setting.</summary>
    private void Setup()
    {
        var kinds = new[] { "AtMax", "AtMin", "Fixed", "Adjustable" }.Select(k => Of("SetupVocabulary", "." + k, 1, 8)).ToArray();
        var axles = new[] { Of("SetupVocabulary", ".Front", 1, 3), Of("SetupVocabulary", ".Rear", 1, 3) };
        var refer = Of("SetupVocabulary", ".Refer", 1, 6);
        var wing = Of("SetupVocabulary", ".Wing", 1, 4);
        var settings = _patterns.Where(p => p.Table == "SetupVocabulary" && p.Path.StartsWith(".Params", StringComparison.Ordinal)).Select(p => Sampler.Samples(p.Pattern, 1, 3).Select(Tidy).Where(s => s.Length > 0).ToList()).ToList();
        int i = 0;
        foreach (var setting in settings.Append(wing))
            for (int k = 0; k < kinds.Length; k++)
            {
                if (setting.Count == 0 || kinds[k].Count == 0) continue;
                string s = setting[i % setting.Count], said = kinds[k][i % kinds[k].Count];
                string axle = (i % 3) switch { 0 => "", 1 => axles[0][i % axles[0].Count], _ => axles[1][i % axles[1].Count] };
                i++;
                Say($"{axle} {s} {said}");
                if (i % 4 == 0) Say($"{said} {s} {axle}");
                if (i % 5 == 0) Say($"{_nameForms[i % _nameForms.Length]}, {s} {axle} {said}?");
                if (i % 7 == 0) Say($"{s} {settings[(i * 3) % settings.Count].FirstOrDefault() ?? ""} {said}");
            }
        for (int k = 0; k < kinds.Length; k++)
            foreach (var said in kinds[k])
            {
                i++;
                Say(said);
                Say($"{refer[i % refer.Count]} {said}");
                Say($"{refer[i % refer.Count]} {said} {string.Join(' ', Enumerable.Repeat(refer[0], 6))}");
            }
    }

    /// <summary>Corners by number, by ordinal, first, last, the hairpin, another one; with and without a verb.</summary>
    private void Corners()
    {
        var jack = Of("JackVocabulary", _lang)!;
        var practice = Of("JackVocabulary", ".Practice", 1, 20);
        var corner = Of("JackVocabulary", ".CornerWord", 1, 6);
        var instead = Of("JackVocabulary", ".Instead", 1, 4);
        string[] numbers = Get<string[]>(jack, "Numbers"), ordinals = Get<string[]>(jack, "Ordinals");
        string[] numberWord = { "number", "nummer", "numero", "numer", "nr", "no", "номер" };
        int i = 0;
        string Verb() => practice.Count == 0 ? "" : practice[i++ % practice.Count];
        string Corner() => corner.Count == 0 ? "" : corner[i % corner.Count];
        for (int n = 0; n <= 21; n++)
        {
            if (_lang == "ko")
            {
                Say($"{n}번 코너 {Verb()}"); Say($"코너 {n}"); Say($"{n}번째 커브 {Verb()}"); Say($"턴{n} {Verb()}"); Say($"{n}번"); Say($"이번 코너 {n}");
                continue;
            }
            if (_lang == "ja")
            {
                Say($"第{n}コーナーを{Verb()}"); Say($"{n}番目のカーブ"); Say($"ターン{n}を{Verb()}"); Say($"{n}番コーナー"); Say($"{n}コーナー{Verb()}したい");
                continue;
            }
            Say($"{Verb()} {Corner()} {n}");
            Say($"{Corner()} {n}");
            Say($"{Corner()} {numberWord[n % numberWord.Length]} {n}");
            Say($"{Verb()} t{n}");
            Say($"{Verb()} {n}e {Corner()}");
            Say($"{n}th {Corner()} {(instead.Count > 0 ? instead[n % instead.Count] : "")}");
            Say($"{Corner()} {n}{new[] { "st", "nd", "rd", "th", "e", "de", "ste", "er", "eme", "o", "a", "x" }[n % 12]}");
            if (n >= 1 && n <= numbers.Length)
                foreach (var word in numbers[n - 1].Split('|'))
                {
                    Say($"{Verb()} {Corner()} {word}");
                    Say($"{Corner()} {word}");
                    Say($"{Corner()} {word} {(instead.Count > 0 ? instead[n % instead.Count] : "")}");
                    Say($"{_nameForms[n % _nameForms.Length]}, {Corner()} {numberWord[n % numberWord.Length]} {word} {Verb()}?");
                    Say($"{Corner()} {word} {word} {word} {word}");
                }
            if (n >= 1 && n <= ordinals.Length)
                foreach (var word in Sampler.Samples(ordinals[n - 1], 3, 6))
                {
                    Say($"{Verb()} {word} {Corner()}");
                    Say($"{word} {Corner()}");
                    Say($"{word} {word} {Corner()} {Verb()}");
                    Say($"{Corner()} {word}");
                }
        }
        foreach (var what in new[] { ".Another", ".First", ".Last", ".Hairpin", ".Traffic" })
            foreach (var s in Of("JackVocabulary", what, 2, 12))
            {
                Say($"{Verb()} {s}");
                Say($"{s} {Verb()}?");
                foreach (var no in Of("JackVocabulary", ".NoTraffic", 1, 3).Take(what == ".Traffic" ? 3 : 0)) Say($"{no} {s}");
            }
        foreach (var q in Of("QuestionWords", "", 1, 12))
            foreach (var verb in practice.Take(3))
            {
                Say($"{q} {verb} eau rouge");
                Say($"{verb} eau rouge {q}?");
                Say($"carlo {verb} eau rouge");
            }
        foreach (var verb in practice) { Say($"{verb} eau rouge"); Say($"{Pick(_greetings)} jack {verb} raidillon"); Say($"fred, {verb} les combes"); }
    }

    /// <summary>The race: lengths in laps, minutes and hours, stops, the weather and its lap, multipliers.</summary>
    private void Race()
    {
        var race = Of("RaceVocabulary", _lang)!;
        var jack = Of("JackVocabulary", _lang)!;
        var context = Of("RaceVocabulary", ".Context", 1, 10);
        string[] numbers = Get<string[]>(jack, "Numbers");
        var units = new[] { "Laps", "Minutes", "Hours" }.Select(u => Sampler.Samples(Get<string>(race, u), 2, 6)).ToArray();
        string[] amounts = { "0", "1", "5", "20", "45", "90", "120", "500", "501", "1440", "1441", "999", "1.5", "2,5", "0.5", "12.25" };
        int i = 0;
        string Context() => context.Count == 0 ? "" : context[i++ % context.Count];
        foreach (var amount in amounts.Concat(numbers.SelectMany(n => n.Split('|'))))
            for (int u = 0; u < units.Length; u++)
            {
                string unit = units[u][i % units[u].Count];
                Say($"{Context()} {amount} {unit}");
                if (i % 3 == 0) Say($"{amount}{unit} {Context()}");
                if (i % 4 == 0) Say($"{amount} {unit}");
                if (i % 5 == 0) Say($"{Context()} {amount} {unit}?");
                if (i % 6 == 0) Say($"{_nameForms[i % _nameForms.Length]}, {Context()} {amount} {unit} {Pick(_fillers)}");
            }
        // The weather, with the lap it turns on
        string lapPattern = Get<string>(race, "WeatherLap");
        var weather = new[] { ".Dry", ".Drying", ".Rain", ".Wet" }.SelectMany(w => Of("RaceVocabulary", w, 2, 10)).ToList();
        foreach (var said in weather)
        {
            i++;
            string n = i % 2 == 0 ? (3 + i % 40).ToString() : numbers.Length > 0 ? numbers[i % numbers.Length].Split('|')[0] : (i % 30).ToString();
            var lap = Sampler.Samples(lapPattern.Replace("(N)", Regex.Escape(n)), 3, 6);
            Say($"{said} {lap[i % lap.Count]}");
            if (i % 2 == 0) Say($"{Context()} 30 {units[0][0]} {said} {lap[i % lap.Count]}");
            if (i % 3 == 0) Say($"{lap[i % lap.Count]} {said}?");
        }
        // Stops, with a number in front
        foreach (var said in Of("RaceVocabulary", ".Stops", 2, 12).Concat(Of("RaceVocabulary", ".NoStops", 2, 12)))
        {
            i++;
            Say($"{(numbers.Length > 0 ? numbers[i % 6].Split('|')[0] : (i % 6).ToString())} {said}");
            Say($"{i % 6} {said}");
            foreach (var twice in Of("RaceVocabulary", ".Twice", 1, 2).Take(i % 3 == 0 ? 1 : 0)) Say($"{said} {twice}");
            foreach (var tyres in Of("RaceVocabulary", ".TyreChange", 1, 2).Take(i % 4 == 0 ? 1 : 0)) Say($"{said} {tyres}");
            if (_lang == "ja") { Say($"{i % 6}回の{said}"); Say($"{said}は{i % 6}回"); }
        }
        // Fuel use and tyre wear, as a word and as a number of times
        string[] times = "x|times|keer|maal|mal|fois|veces|volte|razy|vezes|раза|раз|배".Split('|');
        foreach (var what in new[] { "Fuel", "TyreWear" })
            foreach (var thing in Sampler.Samples(Get<string>(race, what), 2, 4))
            {
                foreach (var word in Sampler.Samples(Get<string>(race, "Double"), 4, 4).Concat(Sampler.Samples(Get<string>(race, "Triple"), 4, 4)))
                {
                    Say($"{word} {thing}");
                    Say($"{thing} {word}");
                    Say($"{thing} is {word}");
                }
                foreach (var n in new[] { "0", "1", "2", "3", "1.5", "2,5", "7", "7.1", "8", "10" })
                {
                    i++;
                    string t = times[i % times.Length];
                    Say($"{n} {t} {thing}");
                    Say($"{n}{t} {thing}");
                    Say($"{thing} {n} {t}");
                    Say($"{thing} is x {n}{t}");
                    if (i % 3 == 0) Say($"{n} {t} quite {thing}");
                }
            }
        foreach (var what in new[] { ".NoRefuel", ".Refuel", ".TyreChange" })
            foreach (var said in Of("RaceVocabulary", what, 2, 10)) { Say(said); Say($"{Context()} 45 {units[1][0]} {said}"); }
    }
}

/// <summary>
/// Sentences a pattern matches: one for each choice in it. Reads the part of the regex language the tables use (groups,
/// alternatives, classes, \b \w \d, the quantifiers); look-arounds are left out.
/// </summary>
static class Sampler
{
    private abstract record Node;
    private sealed record Lit(string Text) : Node;
    private sealed record Word : Node;
    private sealed record Digit : Node;
    private sealed record Any : Node;
    private sealed record Cls(List<string> Options) : Node;
    private sealed record Alt(List<Node> Options) : Node;
    private sealed record Seq(List<Node> Parts) : Node;
    private sealed record Rep(Node Inner, int Min, int Max) : Node;

    private const int Cap = 12;

    /// <summary>Up to <paramref name="perBranch"/> sentences for each alternative of the pattern, <paramref name="cap"/> in all.</summary>
    public static List<string> Samples(string pattern, int perBranch, int cap)
    {
        int at = 0;
        var root = ParseAlt(pattern, ref at);
        var branches = root is Alt alt ? alt.Options : new List<Node> { root };
        var lists = branches.Select(b => Of(b).Distinct().Take(perBranch).ToList()).ToList();
        var all = new List<string>();
        for (int i = 0; i < perBranch; i++)
            foreach (var list in lists)
                if (i < list.Count && !all.Contains(list[i])) all.Add(list[i]);
        if (all.Count <= cap) return all;
        // Spread over the alternatives rather than the first few
        var spread = new List<string>();
        for (int i = 0; i < cap; i++) spread.Add(all[(int)((long)i * all.Count / cap)]);
        return spread;
    }

    private static List<string> Of(Node node)
    {
        switch (node)
        {
            case Lit l: return new() { l.Text };
            case Word: return new() { "e" };
            case Digit: return new() { "5" };
            case Any: return new() { "x" };
            case Cls c: return c.Options;
            case Alt a:
            {
                var lists = a.Options.Select(Of).ToList();
                var all = new List<string>();
                for (int i = 0; all.Count < Cap && lists.Any(l => i < l.Count); i++)
                    foreach (var list in lists)
                        if (i < list.Count && all.Count < Cap) all.Add(list[i]);
                return all;
            }
            case Seq s:
            {
                var lists = s.Parts.Select(Of).ToList();
                int n = Math.Min(Cap, lists.Count == 0 ? 1 : lists.Max(l => l.Count));
                var all = new List<string>();
                for (int i = 0; i < n; i++) all.Add(string.Concat(lists.Select(l => l.Count == 0 ? "" : l[i % l.Count])));
                return all;
            }
            case Rep r:
            {
                if (r.Inner is Word) return r.Min == 0 ? new() { "", "en" } : new() { r.Max == 1 ? "e" : "en" };
                if (r.Inner is Digit) return r.Max == 2 ? new() { "5", "12" } : r.Max == 3 ? new() { "5", "20", "120" } : new() { "7" };
                if (r.Inner is Any) return r.Min == 0 ? new() { " ", " x " } : new() { " x " };
                var inner = Of(r.Inner);
                var all = new List<string>();
                if (r.Max == 1) { all.AddRange(inner); all.Add(""); return all; }
                if (r.Min == 0) all.Add("");
                string one = inner.Count > 0 ? inner[0] : "";
                all.Add(string.Concat(Enumerable.Repeat(one, Math.Max(1, r.Min))));
                if (r.Max < 0 || r.Max > Math.Max(1, r.Min)) all.Add(string.Concat(Enumerable.Repeat(one, Math.Max(1, r.Min) + 1)));
                return all;
            }
        }
        return new() { "" };
    }

    private static Node ParseAlt(string p, ref int at)
    {
        var options = new List<Node> { ParseSeq(p, ref at) };
        while (at < p.Length && p[at] == '|')
        {
            at++;
            options.Add(ParseSeq(p, ref at));
        }
        return options.Count == 1 ? options[0] : new Alt(options);
    }

    private static Node ParseSeq(string p, ref int at)
    {
        var parts = new List<Node>();
        while (at < p.Length && p[at] != '|' && p[at] != ')')
        {
            var atom = ParseAtom(p, ref at);
            if (at < p.Length)
            {
                if (p[at] == '?') { at++; atom = new Rep(atom, 0, 1); }
                else if (p[at] == '*') { at++; atom = new Rep(atom, 0, -1); }
                else if (p[at] == '+') { at++; atom = new Rep(atom, 1, -1); }
                else if (p[at] == '{')
                {
                    int close = p.IndexOf('}', at);
                    var bounds = p[(at + 1)..close].Split(',');
                    atom = new Rep(atom, int.Parse(bounds[0]), bounds.Length == 1 ? int.Parse(bounds[0]) : bounds[1].Length == 0 ? -1 : int.Parse(bounds[1]));
                    at = close + 1;
                }
            }
            parts.Add(atom);
        }
        return parts.Count == 1 ? parts[0] : new Seq(parts);
    }

    private static Node ParseAtom(string p, ref int at)
    {
        char c = p[at++];
        switch (c)
        {
            case '(':
            {
                bool look = false;
                if (at < p.Length && p[at] == '?')
                {
                    if (p[at + 1] == ':') at += 2;
                    else if (p[at + 1] == '<' && p[at + 2] is not ('=' or '!')) at = p.IndexOf('>', at) + 1;
                    else { look = true; at += p[at + 1] == '<' ? 3 : 2; }
                }
                var inner = ParseAlt(p, ref at);
                at++;   // the closing bracket
                return look ? new Lit("") : inner;
            }
            case '[':
            {
                bool not = p[at] == '^';
                if (not) at++;
                var options = new List<string>();
                while (p[at] != ']')
                {
                    char x = p[at++];
                    if (x == '\\') x = p[at++];
                    if (p[at] == '-' && p[at + 1] != ']') { at += 2; }   // a range: its first character
                    options.Add(x.ToString());
                }
                at++;
                return not ? new Lit("x") : new Cls(options.Take(4).ToList());
            }
            case '\\':
            {
                char x = p[at++];
                return x switch { 'b' => new Lit(""), 'w' => new Word(), 'd' => new Digit(), 's' => new Lit(" "), _ => new Lit(x.ToString()) };
            }
            case '^' or '$': return new Lit("");
            case '.': return new Any();
            default: return new Lit(c.ToString());
        }
    }
}

/// <summary>The Unicode data TalkBack.Normalize gets from .NET, as Rust tables.</summary>
static class UnicodeTables
{
    public static void Write(string path)
    {
        var sb = new StringBuilder();
        sb.Append("//! The Unicode data `TalkBack.Normalize` gets from .NET, read out of .NET ").Append(Environment.Version).Append(" itself by\n");
        sb.Append("//! testdata/TalkBackGoldenGenerator.cs (`--tables`). Not written by hand: run the generator to make it again.\n\n");

        // Lower case: char.ToLowerInvariant, where it changes the character
        var lower = new List<(int, int)>();
        for (int c = 0x80; c <= 0xFFFF; c++)
        {
            if (c is >= 0xD800 and <= 0xDFFF) continue;
            char l = char.ToLowerInvariant((char)c);
            if (((char)c).ToString().ToLowerInvariant() != l.ToString()) throw new InvalidOperationException($"lower case of a string and of a character differ at {c:X}");
            if (l != c) lower.Add((c, l));
        }
        sb.Append("/// `char.ToLowerInvariant`: the characters it changes, and what they become.\n");
        Pairs(sb, "LOWER", "(u32, u32)", lower.Select(x => $"(0x{x.Item1:X}, 0x{x.Item2:X})"));

        sb.Append("/// `char.IsLetterOrDigit` from U+0080: the ranges for which it holds.\n");
        Pairs(sb, "LETTER_OR_DIGIT", "(u32, u32)", Ranges(c => c >= 0x80 && char.IsLetterOrDigit((char)c)).Select(x => $"(0x{x.Item1:X}, 0x{x.Item2:X})"));
        sb.Append("/// `UnicodeCategory.NonSpacingMark`: the ranges.\n");
        Pairs(sb, "NONSPACING_MARK", "(u32, u32)", Ranges(c => CharUnicodeInfo.GetUnicodeCategory((char)c) == UnicodeCategory.NonSpacingMark).Select(x => $"(0x{x.Item1:X}, 0x{x.Item2:X})"));

        // Form D of every character that has one (Korean syllables are worked out, not listed)
        var decompose = new List<string>();
        var compose = new List<(int, int, int)>();
        var stable = new List<int>();
        for (int cp = 0; cp <= 0x10FFFF; cp++)
        {
            if (cp is >= 0xD800 and <= 0xDFFF) continue;
            string s = char.ConvertFromUtf32(cp), d;
            try { d = s.Normalize(NormalizationForm.FormD); }
            catch (ArgumentException) { continue; }
            if (d == s) { stable.Add(cp); continue; }
            if (cp is >= 0xAC00 and <= 0xD7A3) continue;
            var parts = d.EnumerateRunes().Select(r => r.Value).ToList();
            decompose.Add($"(0x{cp:X}, &[{string.Join(", ", parts.Select(x => $"0x{x:X}"))}])");
            // The pair that makes it again in form C: what the parts before the last become, and the last
            if (cp > 0xFFFF || d.Normalize(NormalizationForm.FormC) != s || parts.Count < 2) continue;
            string before = string.Concat(parts.Take(parts.Count - 1).Select(char.ConvertFromUtf32)).Normalize(NormalizationForm.FormC);
            var first = before.EnumerateRunes().Select(r => r.Value).ToList();
            if (first.Count != 1) { Console.Error.WriteLine($"U+{cp:X}: its parts before the last do not join to one character"); continue; }
            compose.Add((first[0], parts[^1], cp));
        }
        sb.Append("/// `Normalize(NormalizationForm.FormD)` of one character, for every character it changes (Korean syllables apart).\n");
        Pairs(sb, "DECOMPOSE", "(u32, &[u32])", decompose, 4);
        compose.Sort();
        sb.Append("/// Form C: the first and the second character, and the one they become.\n");
        Pairs(sb, "COMPOSE", "(u32, u32, u32)", compose.Select(x => $"(0x{x.Item1:X}, 0x{x.Item2:X}, 0x{x.Item3:X})"), 6);

        // The order of the marks on a letter (the canonical combining classes, as an order: .NET does not give the numbers).
        // A mark has a class when form D moves it across U+0334 (the lowest class) or U+0345 (the highest).
        static bool Swaps(string x, string y) { try { return ("a" + x + y).Normalize(NormalizationForm.FormD) == "a" + y + x && x != y; } catch (ArgumentException) { return false; } }
        var marks = new List<string>();
        foreach (int cp in stable)
        {
            string m = char.ConvertFromUtf32(cp);
            if (cp is 0x334 or 0x345 || Swaps(m, "\u0334") || Swaps("\u0345", m)) marks.Add(m);
        }
        marks.Sort((x, y) => Swaps(x, y) ? 1 : Swaps(y, x) ? -1 : 0);
        var rank = new SortedDictionary<int, int>();
        int r = 0;
        for (int i = 0; i < marks.Count; i++)
        {
            if (i == 0 || Swaps(marks[i], marks[i - 1])) r++;
            rank[char.ConvertToUtf32(marks[i], 0)] = r;
        }
        if (r > 255) throw new InvalidOperationException("more classes than a byte holds");
        var order = new List<string>();
        int from = -1, to = -1, was = 0;
        foreach (var (cp, value) in rank)
        {
            if (cp == to + 1 && value == was) { to = cp; continue; }
            if (from >= 0) order.Add($"(0x{from:X}, 0x{to:X}, {was})");
            (from, to, was) = (cp, cp, value);
        }
        if (from >= 0) order.Add($"(0x{from:X}, 0x{to:X}, {was})");
        sb.Append("/// The marks that sit on a letter, as ranges, with their place in the canonical order (1 is nearest the letter in form D).\n");
        Pairs(sb, "ORDER", "(u32, u32, u8)", order, 6);

        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
        Console.WriteLine($"{lower.Count} lower, {decompose.Count} decompositions, {compose.Count} pairs, {marks.Count} marks in {r} classes");
    }

    private static List<(int, int)> Ranges(Func<int, bool> holds)
    {
        var ranges = new List<(int, int)>();
        int from = -1;
        for (int c = 0; c <= 0x10000; c++)
        {
            bool on = c <= 0xFFFF && c is not (>= 0xD800 and <= 0xDFFF) && holds(c);
            if (on && from < 0) from = c;
            if (!on && from >= 0) { ranges.Add((from, c - 1)); from = -1; }
        }
        return ranges;
    }

    private static void Pairs(StringBuilder sb, string name, string type, IEnumerable<string> items, int perLine = 8)
    {
        sb.Append("#[rustfmt::skip]\npub(super) static ").Append(name).Append(": &[").Append(type).Append("] = &[\n");
        int n = 0;
        foreach (var item in items)
        {
            sb.Append(n % perLine == 0 ? "    " : " ").Append(item).Append(',');
            if (++n % perLine == 0) sb.Append('\n');
        }
        if (n % perLine != 0) sb.Append('\n');
        sb.Append("];\n\n");
    }
}
