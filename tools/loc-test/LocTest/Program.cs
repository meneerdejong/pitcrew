using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Documents;
using System.Windows.Media;
using PitCrewSharp.Core.Championship;
using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.Recording;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Core.Setup;
using PitCrewSharp.Core.Strategy;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

// Guards the language of the interface. See LocTest.csproj for what it covers.

var root = FindRoot();
var stringsDir = Path.Combine(root, "PitCrew.Services", "Localization", "Strings");
string[] langs = { "en", "nl", "de", "fr", "es", "it", "pl", "ko", "ru", "pt", "ja" };
// --langs=en,nl checks only those (a language still being written)
if (args.FirstOrDefault(a => a.StartsWith("--langs=")) is { } only)
    langs = only["--langs=".Length..].Split(',', StringSplitOptions.RemoveEmptyEntries);
var data = langs.ToDictionary(l => l, l => Load(Path.Combine(stringsDir, l + ".json")));
var en = data["en"];

var passed = 0;
var failed = 0;

void Section(string name) => Console.WriteLine($"\n== {name}");
static RacePlan WithSource(RacePlan plan, string source) { var copy = plan.Clone(); copy.Source = source; return copy; }

void Check(string name, bool ok, IEnumerable<string>? offenders = null)
{
    if (ok) { passed++; Console.WriteLine($"  PASS  {name}"); return; }
    failed++;
    Console.WriteLine($"  FAIL  {name}");
    if (offenders == null) return;
    var list = offenders.ToList();
    foreach (var o in list.Take(12)) Console.WriteLine($"          {o}");
    if (list.Count > 12) Console.WriteLine($"          ... and {list.Count - 12} more");
}

// ── The language files ───────────────────────────────────────────────────────────────────
Section("Language files");
var placeholder = new Regex(@"\{\d+(?::[^{}]*)?\}");
var neutral = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
{
    "pitcrew", "piper", "elevenlabs", "openai", "anthropic", "claude", "gemini", "openrouter", "ollama", "huggingface",
    "steamvr", "beamng", "assetto", "corsa", "ams2", "lmu", "api", "url", "tts", "hud", "gpt", "jack", "carlo", "fred",
    "max", "onnx", "abs", "ptt", "wav", "json", "http", "https", "localhost", "usb", "pit", "box", "lessac", "safety",
};

bool LanguageNeutral(string text)
{
    var stripped = Regex.Replace(text, @"\{[^{}]*\}", " ");
    return !Regex.Matches(stripped, @"\p{L}{3,}").Any(m => !neutral.Contains(m.Value));
}

// A text that is the same as the English one is only right when it is the same word in that language too (Quiz,
// Delta, DNF, the language names, ...). A person looks at each one and writes it in identical-reviewed.txt
// ("lang<TAB>key"), so a new untranslated text does not slip through. Run with --accept-identical to rewrite
// that file from the current state, and read the diff before committing it.
var reviewedPath = Path.Combine(root, "tools", "loc-test", "LocTest", "identical-reviewed.txt");
var reviewed = File.Exists(reviewedPath)
    ? File.ReadAllLines(reviewedPath).Where(l => l.Length > 0 && l[0] != '#').ToHashSet(StringComparer.Ordinal)
    : new HashSet<string>();
var acceptIdentical = args.Contains("--accept-identical");
var identicalNow = new List<string>();

// Forms only some languages have (see L.Count and L.NumberKey): Polish "_few" (2 litry) and "_frac" (1,5 litra) of a
// counted text, Russian also "_one" (21 литр), "_fem" marking its noun feminine, and a feminine number word
// "speech.num.2_f" (dwie, две). They may only stand next to a key English has, and keep its placeholders.
var languageForm = new Regex(@"^(?<base>.+)_(few|frac|fem|one)$|^(?<base>speech\.num\.\d+)_f$");
string? FormBase(string key) => languageForm.Match(key) is { Success: true } m && en.ContainsKey(m.Groups["base"].Value) ? m.Groups["base"].Value : null;

foreach (var lang in langs.Skip(1))
{
    var d = data[lang];
    var own = d.Keys.Where(k => !en.ContainsKey(k) && FormBase(k) != null).ToHashSet();
    Check($"{lang}: same keys as English", d.Keys.Except(own).ToHashSet().SetEquals(en.Keys),
        en.Keys.Except(d.Keys).Select(k => "missing " + k).Concat(d.Keys.Except(en.Keys).Except(own).Select(k => "extra " + k)));
    var badForms = own.Where(k => !k.EndsWith("_fem") && !k.EndsWith("_f")
            && !placeholder.Matches(en[FormBase(k)!]).Select(m => m.Value).OrderBy(x => x, StringComparer.Ordinal)
                .SequenceEqual(placeholder.Matches(d[k]).Select(m => m.Value).OrderBy(x => x, StringComparer.Ordinal)))
        .Select(k => $"{k}: '{d[k]}'");
    Check($"{lang}: the plural forms keep the placeholders of their English text", !badForms.Any(), badForms);
}

foreach (var lang in langs.Skip(1))
{
    var d = data[lang];
    var bad = en.Keys.Where(d.ContainsKey).Where(k =>
        !placeholder.Matches(en[k]).Select(m => m.Value).OrderBy(x => x, StringComparer.Ordinal)
            .SequenceEqual(placeholder.Matches(d[k]).Select(m => m.Value).OrderBy(x => x, StringComparer.Ordinal)))
        .Select(k => $"{k}: '{en[k]}' -> '{d[k]}'");
    Check($"{lang}: same {{n}} placeholders as English", !bad.Any(), bad);
}

foreach (var lang in langs)
{
    var empty = data[lang].Where(p => string.IsNullOrWhiteSpace(p.Value)).Select(p => p.Key);
    Check($"{lang}: no empty strings", !empty.Any(), empty);
}

foreach (var lang in langs.Skip(1))
{
    var d = data[lang];
    var identical = en.Keys.Where(d.ContainsKey).Where(k => d[k] == en[k] && !LanguageNeutral(en[k])).OrderBy(k => k, StringComparer.Ordinal).ToList();
    identicalNow.AddRange(identical.Select(k => lang + "\t" + k));
    var same = identical.Where(k => !reviewed.Contains(lang + "\t" + k)).Select(k => $"{k} = '{en[k]}'");
    Check($"{lang}: actually translated (an unchanged English text was reviewed)", !same.Any(), same);
}
if (acceptIdentical)
{
    File.WriteAllLines(reviewedPath, new[]
    {
        "# Texts that are the same as the English one and are right that way (loan words, names, terms).",
        "# Format: lang<TAB>key. Rewritten by: dotnet run --project tools/loc-test/LocTest -- --accept-identical",
    }.Concat(identicalNow));
    Console.WriteLine($"  wrote {identicalNow.Count} reviewed entries to {reviewedPath}");
}
var stale = reviewed.Where(r => !identicalNow.Contains(r)).ToList();
if (stale.Count > 0) Console.WriteLine($"  info  {stale.Count} reviewed entries are no longer identical to English (remove them)");

// ── Keys asked for by the code and the XAML ──────────────────────────────────────────────
Section("Keys used in code and XAML");
// .claude holds agent worktrees: other checkouts of the app, not this one
bool InApp(string f) => !f.Contains(@"\obj\") && !f.Contains(@"\bin\") && !f.Contains(@"\tools\") && !f.Contains(@"\.claude\");
var csFiles = Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories).Where(InApp).ToList();
var xamlFiles = Directory.EnumerateFiles(Path.Combine(root, "PitCrew.App"), "*.xaml", SearchOption.TopDirectoryOnly).ToList();

var used = new Dictionary<string, List<string>>();
void Use(string key, string where)
{
    if (!used.TryGetValue(key, out var list)) used[key] = list = new List<string>();
    list.Add(where);
}

var getCall = new Regex(@"(?:\bL|LocalizationService\.Instance)\.Get\(\s*""([^""]+)""");
foreach (var f in csFiles)
{
    if (f.Contains(@"\Localization\")) continue;
    var lines = File.ReadAllLines(f);
    for (var i = 0; i < lines.Length; i++)
        foreach (Match m in getCall.Matches(lines[i]))
            Use(m.Groups[1].Value, $"{Path.GetFileName(f)}:{i + 1}");
}
var locBinding = new Regex(@"\{loc:Loc\s+([^\s}]+)\s*\}");
foreach (var f in xamlFiles)
{
    var text = File.ReadAllText(f);
    foreach (Match m in locBinding.Matches(text))
        Use(m.Groups[1].Value, Path.GetFileName(f));
}

// A key built at run time ("ui.lang." + x) is checked as a prefix.
var missing = used.Where(p => p.Key.EndsWith('.') || p.Key.EndsWith('_') ? !en.Keys.Any(k => k.StartsWith(p.Key)) : !en.ContainsKey(p.Key))
    .Select(p => $"{p.Key}  ({p.Value[0]})");
Check($"all {used.Count} keys used in code and XAML exist", !missing.Any(), missing);

var dynamicPrefixes = used.Keys.Where(k => k.EndsWith('.') || k.EndsWith('_')).ToList();
var unused = en.Keys.Where(k => !used.ContainsKey(k) && !dynamicPrefixes.Any(k.StartsWith)).ToList();
Console.WriteLine($"  info  {unused.Count} of {en.Count} keys are not referenced by a literal (they may be built at run time)");

// ── What the coaches say ─────────────────────────────────────────────────────────────────
Section("Coaching text");
CoachingChecks();

// ── Text typed in a window instead of coming from a key ──────────────────────────────────
Section("No window text typed into the code");
var attrPattern = new Regex(@"\b(Text|Content|ToolTip|Header|Title|Watermark)=""([^""{][^""]*)""");
var literalXaml = new List<string>();
foreach (var f in xamlFiles)
{
    var text = File.ReadAllText(f);
    foreach (Match m in attrPattern.Matches(text))
    {
        var value = System.Net.WebUtility.HtmlDecode(m.Groups[2].Value);
        if (!Regex.IsMatch(value, @"\p{L}{2}") || LanguageNeutral(value) || value.StartsWith("http://") || value.StartsWith("https://")) continue;
        literalXaml.Add($"{Path.GetFileName(f)}: {m.Groups[1].Value}=\"{value}\"");
    }
}
Check("XAML: every text comes from {loc:Loc key}", literalXaml.Count == 0, literalXaml);

// The code-behind: the places that put text in front of the user. A heuristic, but it names the line.
var sink = new Regex(@"(?:\.(?:Text|Content|ToolTip|Header|Title)\s*=\s*|ShowChat\(\s*|MessageBox\.Show\(\s*|ChampStatus\(\s*|ChampServerSays\(\s*)(\$?@?)""((?:[^""\\]|\\.)*)""");
var literalCode = new List<string>();
foreach (var f in csFiles.Where(f => f.Contains(@"\PitCrew.App\")))
{
    var lines = File.ReadAllLines(f);
    for (var i = 0; i < lines.Length; i++)
    {
        var line = lines[i];
        if (line.TrimStart().StartsWith("//")) continue;
        foreach (Match m in sink.Matches(line))
        {
            var raw = m.Groups[2].Value;
            if (raw.Count(c => c == '{') != raw.Count(c => c == '}')) continue; // an interpolation with a quote inside it
            var body = Regex.Replace(raw, @"\{[^{}]*\}", " ");
            if (!Regex.IsMatch(body, @"\p{L}{3}") || LanguageNeutral(body) || body.StartsWith("ui.") || body.StartsWith("bug.")
                || body.StartsWith("http://") || body.StartsWith("https://")) continue;
            literalCode.Add($"{Path.GetFileName(f)}:{i + 1}: {m.Groups[2].Value.Trim()}");
        }
    }
}
Check("code-behind: user-facing text comes from L.Get(key)", literalCode.Count == 0, literalCode);

// ── Voices ─────────────────────────────────────────────────────────────────────
// Supertonic speaks every language with the same voices, built in: a language needs no voice download any more (Italian once
// pointed at a Paola voice that was not listed, and the install failed at its first step).
Section("Voices");
{
    var catalog = VoiceManagerService.CuratedVoices.Select(v => v.Id).ToHashSet();
    Check("Supertonic speaks every language of the app", langs.All(SpeechEngine.SupertonicLanguages.Contains),
        langs.Where(l => !SpeechEngine.SupertonicLanguages.Contains(l)));
    var coaches = new[] { "Jack", "Carlo", "Fred" };   // Max went into Jack, Ed into Fred (23 October 2026)
    var defaultVoices = coaches.Select(TtsService.DefaultVoiceFor).ToList();
    Check("every coach starts with a Supertonic voice of his own",
        defaultVoices.All(v => SpeechEngine.SupertonicSpeaker(v) >= 0) && defaultVoices.Distinct().Count() == coaches.Length, defaultVoices);
    Check("a new TtsService gives the coaches those voices",
        coaches.All(c => new TtsService().Voices[c].ModelFile == TtsService.DefaultVoiceFor(c)));
    Check("Supertonic's speaker ids: F1 is 0, M1 is 5",
        SpeechEngine.SupertonicSpeaker("supertonic:F1") == 0 && SpeechEngine.SupertonicSpeaker("supertonic:M1") == 5
        && SpeechEngine.SupertonicSpeaker("nl_NL-alex-medium.onnx") == -1);
    // Serena (it_IT) was in the list and made no sound: Piper's front end dies on her multi-codepoint phonemes.
    Check("Italian has more than one voice to choose from", VoiceManagerService.CuratedVoices.Count(v => v.Family == "it") >= 2);
    Check("no voice in the catalog is one the bundled Piper cannot load", !catalog.Any(id => id.Contains("serena")));
    Check("Polish Piper voices are offered", VoiceManagerService.CuratedVoices.Count(v => v.Family == "pl") >= 2);

    Check("a voice with a multi-codepoint phoneme is refused",
        !VoiceManagerService.IsPiperCompatible("{\"phoneme_id_map\": {\"a\": [1], \"aɪ\": [2]}}", out var why) && why.Contains("aɪ"));
    Check("an ordinary voice config is accepted",
        VoiceManagerService.IsPiperCompatible("{\"phoneme_id_map\": {\"a\": [1], \"ɪ\": [2], \"^\": [3]}}", out _));

    var voiceDir = Path.Combine(Path.GetTempPath(), "pitcrew-voicetest-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(voiceDir);
    try
    {
        const string bad = "{\"phoneme_id_map\": {\"a\": [1], \"aɪ\": [2]}}";
        const string good = "{\"phoneme_id_map\": {\"a\": [1], \"ɪ\": [2]}}";
        foreach (var (id, json) in new[] { ("it_IT-broken-test", bad), ("it_IT-paola-medium", good) })
        {
            File.WriteAllText(Path.Combine(voiceDir, id + ".onnx"), "x");
            File.WriteAllText(Path.Combine(voiceDir, id + ".onnx.json"), json);
        }
        File.WriteAllText(Path.Combine(voiceDir, "nl_NL-noconfig-test.onnx"), "x");
        var voices = new VoiceManagerService();
        voices.Initialize(voiceDir);
        var installed = voices.GetInstalledVoiceIds();
        Check("an installed voice Piper cannot load is not offered", !installed.Contains("it_IT-broken-test") && installed.Contains("it_IT-paola-medium"),
            installed);
        Check("a voice without its .onnx.json is not offered (it cannot be converted)", !installed.Contains("nl_NL-noconfig-test"), installed);
        Check("Supertonic's voices come first in every language's list",
            langs.All(l => voices.GetVoicesForLanguage(l).Take(10).All(v => SpeechEngine.IsSupertonic(v.Info.Id))));

        // The two Serena files of the development builds are removed when the voices folder is opened.
        File.WriteAllText(Path.Combine(voiceDir, "it_IT-serena-medium.onnx"), "x");
        File.WriteAllText(Path.Combine(voiceDir, "it_IT-serena-medium.onnx.json"), bad);
        voices.Initialize(voiceDir);
        Check("the Serena files of the development builds are removed", !File.Exists(Path.Combine(voiceDir, "it_IT-serena-medium.onnx"))
            && !File.Exists(Path.Combine(voiceDir, "it_IT-serena-medium.onnx.json")));

        // A Piper voice is made usable for sherpa-onnx: metadata appended to the model, tokens.txt next to it, once.
        const string config = "{\"audio\": {\"sample_rate\": 22050}, \"espeak\": {\"voice\": \"nl\"}, \"num_speakers\": 1, " +
                              "\"phoneme_id_map\": {\"_\": [0], \"a\": [1], \" \": [3], \"\\n\": [9]}}";
        var model = Path.Combine(voiceDir, "nl_NL-convert-test.onnx");
        File.WriteAllBytes(model, new byte[] { 0x08, 0x07 });
        File.WriteAllText(model + ".json", config);
        bool converted = PiperVoiceConverter.EnsureConverted(model, out var convertError);
        var bytes = File.ReadAllBytes(model);
        var text = System.Text.Encoding.UTF8.GetString(bytes);
        Check("a Piper voice is converted: metadata appended after the model, tokens written",
            converted && bytes[0] == 0x08 && bytes[1] == 0x07 && bytes[2] == 0x72 && text.Contains("sample_rate") && text.Contains("piper")
            && text.Contains("Dutch") && File.ReadAllText(PiperVoiceConverter.TokensPath(model)) == "_ 0\na 1\n  3\n",
            new[] { convertError, File.Exists(PiperVoiceConverter.TokensPath(model)) ? File.ReadAllText(PiperVoiceConverter.TokensPath(model)) : "(no tokens)" });
        PiperVoiceConverter.EnsureConverted(model, out _);
        Check("converting twice changes nothing", File.ReadAllBytes(model).Length == bytes.Length);
        Check("a voice with a multi-codepoint phoneme is not converted",
            !PiperVoiceConverter.EnsureConverted(Path.Combine(voiceDir, "it_IT-broken-test.onnx"), out var brokenWhy) && brokenWhy.Contains("aɪ"));

        // A coach whose saved voice cannot be used speaks with his Supertonic voice instead of staying silent.
        var tts = new TtsService();
        typeof(TtsService).GetField("_voicesPath", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(tts, voiceDir);
        var resolve = typeof(TtsService).GetMethod("ResolveVoice", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var chosen = (string)resolve.Invoke(tts, new object[] { "Carlo", new VoiceSettings { ModelFile = "it_IT-broken-test.onnx" } })!;
        Check("a voice that cannot be used falls back to the coach's Supertonic voice", chosen == TtsService.DefaultVoiceFor("Carlo"), new[] { chosen });
        var absent = (string)resolve.Invoke(tts, new object[] { "Fred", new VoiceSettings { ModelFile = "nl_NL-pim-medium.onnx" } })!;
        Check("a voice that is not there falls back too", absent == TtsService.DefaultVoiceFor("Fred"), new[] { absent });
        var piper = (string)resolve.Invoke(tts, new object[] { "Jack", new VoiceSettings { ModelFile = "nl_NL-convert-test.onnx" } })!;
        Check("a usable Piper voice is used", piper == model, new[] { piper });
    }
    finally
    {
        try { Directory.Delete(voiceDir, true); } catch (IOException) { }
    }
}

// ── Speech: numbers as Supertonic reads them ─────────────────────────────────────────────
// A Supertonic → Whisper round trip (2026-10-01): "1:53,160" came back as "150-3-160" and "1.5 Samtot 3, 101", "0,3s" as "Notemarais",
// "4,5 litres" in French as "4 suivent à 5". Written out, all came back right.
Section("Speech text");
{
    void Same(string what, string got, string expected) => Check(what, got == expected, new[] { got });
    Same("seconds after a number (nl)", SpeechText.ForSupertonic("Maar 0,3s ertussen!", "nl"), "Maar 0 komma 3 seconden ertussen!");
    // Supertonic gets the line after ForSpeech, as SpeechEngine does
    Same("a lap time (en)", SpeechText.ForSupertonic(SpeechText.ForSpeech("a brilliant 1:53.160!", "en"), "en"), "a brilliant 1 minute 53 point 16!");
    Same("a lap time in Korean, a letter right after it", SpeechText.ForSupertonic(SpeechText.ForSpeech("1:53.160의 기록", "ko"), "ko"), "1 분 53 점 16의 기록");
    Same("a Japanese lap time next to text", SpeechText.ForSpeech("ベストは1:53.160です", "ja"), "ベストは1分53秒16です");
    Same("a Japanese lap time without fractions", SpeechText.ForSpeech("1:37", "ja"), "1分37秒");
    Same("a Japanese decimal", SpeechText.ForSupertonic("差は0.3秒", "ja"), "差は0 点 3秒");
    // The Piper voices read the colon out loud ("Jack still says colon instead of point", 23 October 2026)
    Same("a lap time for every voice (en)", SpeechText.ForSpeech("Your best here with this car is 1:37.8.", "en"), "Your best here with this car is 1 minute 37.8.");
    Same("a lap time for every voice (nl)", SpeechText.ForSpeech("Je beste tijd is 1:37,8.", "nl"), "Je beste tijd is 1 minuut 37,8.");
    Same("a long lap time in Polish", SpeechText.ForSpeech("7:12,4", "pl"), "7 minut 12,4");
    Same("a ratio (en)", SpeechText.ForSpeech("Shorten the final drive a step, it is on 2.88:1 now.", "en"), "Shorten the final drive a step, it is on 2.88 to 1 now.");
    Same("a ratio (de)", SpeechText.ForSpeech("Sie steht auf 2,88:1.", "de"), "Sie steht auf 2,88 zu 1.");
    Same("a decimal (fr)", SpeechText.ForSupertonic("Tu consommes 3,1 litres par tour.", "fr"), "Tu consommes 3 virgule 1 litres par tour.");
    Same("a thousands separator is left alone", SpeechText.ForSupertonic("1,000 metres", "en"), "1,000 metres");
    Same("whole seconds: one", SpeechText.ForSupertonic("1s", "de"), "1 Sekunde");
    Same("Polish seconds: 2-4 and 5+", SpeechText.ForSupertonic("3s, 5s, 12s, 22s", "pl"), "3 sekundy, 5 sekund, 12 sekund, 22 sekundy");
    Same("a position is left alone", SpeechText.ForSupertonic("P3, lap 12 of 22", "en"), "P3, lap 12 of 22");
    Same("Russian seconds: 1, 21, 2-4 and 5+, and a fraction", SpeechText.ForSupertonic("1s, 21s, 3s, 5s, 12s, 0,3s", "ru"),
        "1 секунда, 21 секунда, 3 секунды, 5 секунд, 12 секунд, 0 запятая 3 секунды");
    Same("a lap time in Russian", SpeechText.ForSupertonic(SpeechText.ForSpeech("1:53.160", "ru"), "ru"), "1 минута 53 запятая 16");
    // English racing words in Dutch, spelled as a Dutch voice says them (28 October 2026: "race" sounded as "rase")
    Same("Dutch: race, racen, a race compound, RaceRoom", SpeechText.ForSpeech("Race in RaceRoom: racedag, we racen, racers en races.", "nl"),
        "Reejs in Reejs Roem: reejs-dag, we reejsen, racers en races.");
    Same("Dutch: setup, force feedback, pushen, finish, pole position, kerbs",
        SpeechText.ForSpeech("Setup-analyse en setupadvies. Force feedback lager, blijf pushen tot de finish, pole position, kerbs.", "nl"),
        "Set-up-analyse en set-up-advies. Fors fiedbek lager, blijf poesjen tot de finnisj, pool pozisjun, keurbs.");
    Same("Dutch words that look alike are left alone", SpeechText.ForSpeech("Raceklok? Nee: racisme, spoel, tracé.", "nl"),
        "Reejs-klok? Nee: racisme, spoel, tracé.");
    Same("English keeps its own words", SpeechText.ForSpeech("Race pace and setup.", "en"), "Race pace and setup.");

    // A Polish coach line is written with the noun's form for five and up; the number in front of it picks the form.
    var languageBefore = LocalizationService.Instance.CurrentLanguage;
    LocalizationService.Instance.SetLanguage("pl");
    Same("Polish: a counted noun follows its number", L.Agree("Na 1 okrążeń, 3 okrążeń, 5 okrążeń, 12 okrążeń, 22 okrążeń, 2,5 okrążeń."),
        "Na 1 okrążenie, 3 okrążenia, 5 okrążeń, 12 okrążeń, 22 okrążenia, 2,5 okrążenia.");
    Same("Polish: a right form, a position and a number word are left alone", L.Agree("3 litry, P3 i trzy stopni"), "3 litry, P3 i trzy stopni");
    Same("Polish: a filled-in Carlo line", L.Agree(string.Format(CultureInfo.InvariantCulture, "Dolej {0:F0} litrów. Zjazd za {1:F0} okrążeń.", 24f, 3f)),
        "Dolej 24 litry. Zjazd za 3 okrążenia.");
    // Russian: the same three forms, and 21, 31, ... take the form for one ("21 круг", Polish says "21 okrążeń")
    LocalizationService.Instance.SetLanguage("ru");
    Same("Russian: a counted noun follows its number", L.Agree("1 кругов, 3 кругов, 5 кругов, 11 кругов, 21 кругов, 22 кругов, 2,5 кругов."),
        "1 круг, 3 круга, 5 кругов, 11 кругов, 21 круг, 22 круга, 2,5 круга.");
    Same("Russian: a filled-in Carlo line", L.Agree(string.Format(CultureInfo.InvariantCulture, "Долей {0:F0} литров. Пит-стоп через {1:F0} кругов.", 21f, 3f)),
        "Долей 21 литр. Пит-стоп через 3 круга.");
    Same("Russian: counted texts", string.Join(" | ", L.Count("speech.laps", 21, "21"), L.Count("speech.laps", 3, "3"), L.Count("speech.laps", 5, "5"),
            L.Count("speech.seconds", 2.5, "2,5"), L.Count("speech.percent", 1, "1")),
        "21 круг | 3 круга | 5 кругов | 2,5 секунды | 1 процент");
    Same("Russian: a feminine number word", L.Get(L.NumberKey(2, "speech.traffic_many")) + " / " + L.Get(L.NumberKey(2, "speech.laps")), "две / два");
    LocalizationService.Instance.SetLanguage("pl");
    Same("Polish keeps 21 in the form for five and up", L.Agree("21 okrążeń"), "21 okrążeń");
    LocalizationService.Instance.SetLanguage("en");
    Same("another language is left alone", L.Agree("1 okrążeń"), "1 okrążeń");
    LocalizationService.Instance.SetLanguage(languageBefore);

    var split = typeof(TtsService).GetMethod("SplitSentences", BindingFlags.NonPublic | BindingFlags.Static)!;
    List<string> Split(string t) => (List<string>)split.Invoke(null, new object[] { t })!;
    var two = Split("Great move by Bos into turn one! Now he chases Visser for P2.");
    Check("a line of two sentences is spoken in two parts", two.Count == 2 && two[1] == "Now he chases Visser for P2.", two);
    var shortFirst = Split("Box this lap. Gap to the car behind is 1.2 seconds.");
    Check("a short sentence stays with the next, 1.2 is not split", shortFirst.Count == 1, shortFirst);
    var japanese = Split("コーナーの入り口ではブレーキを少し早めに踏んでください。「次のラップでは落ち着いてもっと滑らかに走りましょう！」コーナーの出口ではゆっくりアクセルを踏みましょう。");
    Check("Japanese sentences split after punctuation and closing quotes", japanese.Count == 3 && japanese[1].EndsWith("！」"), japanese);
}

// ── Speech: a line that was shown is spoken ─────────────────────────────────────────────
// TtsService dropped every line that came less than three seconds after the START of the previous one. Ed answers Fred two seconds
// after Fred begins, so in the third real drive Ed was text in the HUD and silence in the speakers.
Section("Numbers follow the app's language, not the PC");
{
    // On a Dutch PC with English chosen the coaches said "1,5" (the owner, 9 October 2026).
    var before = LocalizationService.Instance.CurrentLanguage;
    var expected = new (string Lang, string Plain, string Lap, string Seconds)[]
    {
        ("en", "1.5", "1:16.8", "1.5"), ("nl", "1,5", "1:16,8", "1,5"), ("de", "1,5", "1:16,8", "1,5"),
        ("ko", "1.5", "1:16.8", "1.5"), ("pt-br", "1,5", "1:16,8", "1,5"),
    };
    foreach (var (lang, plain, lap, seconds) in expected)
    {
        LocalizationService.Instance.SetLanguage(lang);
        float gap = 1.5f;
        Check($"{lang}: a number in a line is {plain}", $"{gap:F1}" == plain, new[] { $"{gap:F1}" });
        string lapText = CornerCoachPhrases.Value(new LapTimeValue(76.84f));
        Check($"{lang}: a lap time is {lap}", lapText == lap, new[] { lapText });
        string secText = CornerCoachPhrases.SecondsText(1.5f);
        Check($"{lang}: one and a half seconds says {seconds}", secText.Contains(seconds), new[] { secText });
    }
    LocalizationService.Instance.SetLanguage(before);

    // 15 October: "I still hear the coaches say comma instead of point". Carlo's tyre, fuel, brake and setup lines and Jack's
    // rally splits were filled with string.Format(msg, ...), so with the culture of the thread: the telemetry and speech
    // threads keep the PC's culture (sync.log: "waited 7,0 s" with English chosen). Every coach line is filled with the
    // coach's culture now, and the voice turns a decimal comma into a point in a point language whatever filled it in.
    var unformatted = new List<string>();
    foreach (var f in csFiles.Where(f => f.Contains(@"\PitCrew.Services\") && (Path.GetFileName(f).StartsWith("CoachingEngine")
                 || Path.GetFileName(f) is "CarloPhrases.cs" or "CornerCoachPhrases.cs" or "RaceCommentary.cs")))
    {
        var lines = File.ReadAllLines(f);
        for (int i = 0; i < lines.Length; i++)
            if (Regex.IsMatch(lines[i], @"string\.Format\((?!L\.Culture|CultureInfo|culture|provider)"))
                unformatted.Add($"{Path.GetFileName(f)}:{i + 1}: {lines[i].Trim()}");
    }
    Check("coach lines: every string.Format names the coach's culture (not the thread's)", unformatted.Count == 0, unformatted);

    var spoken = new List<string>();
    void Spoken(string lang, string text, string expected)
    {
        var got = SpeechText.ForSpeech(text, lang);
        if (got != expected) spoken.Add($"{lang}: '{text}' -> '{got}' (expected '{expected}')");
    }
    Spoken("en", "You're 3,5 metres inside your best line.", "You're 3.5 metres inside your best line.");
    Spoken("en", "8,9 seconds up the road, 0,35 a lap.", "8.9 seconds up the road, 0.35 a lap.");
    Spoken("en", "A lap of 1:53,160 for the lead.", "A lap of 1 minute 53.16 for the lead.");
    Spoken("en", "Behind, Fred: Barnes, 1.8 seconds a lap.", "Behind, Fred: Barnes, 1.8 seconds a lap.");
    Spoken("en", "Turns 3, 4 and 5. 1,000 metres to go.", "Turns 3, 4 and 5. 1,000 metres to go.");
    Spoken("ko", "1,5초", "1.5초");
    Spoken("nl", "Je zit 3,5 meter binnen je beste lijn.", "Je zit 3,5 meter binnen je beste lijn.");
    Spoken("de", "Noch 2,2 Liter pro Runde.", "Noch 2,2 Liter pro Runde.");
    Check("speech: a decimal comma is read as a point in English and Korean, left alone in comma languages",
        spoken.Count == 0, spoken);
}

Section("Speech queue");
{
    var tts = new TtsService();
    var spoken = new List<string>();
    tts.OnSpeak += (_, text) => { lock (spoken) spoken.Add(text); };
    var cts = new CancellationTokenSource();
    typeof(TtsService).GetField("_cts", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(tts, cts);
    var loop = (Task)typeof(TtsService).GetMethod("ProcessSpeechQueue", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(tts, null)!;

    tts.Speak("Fred says something", "Fred");
    Thread.Sleep(2000);
    tts.Speak("Carlo answers", "Carlo");
    Thread.Sleep(300);
    tts.Speak("Jack right behind", "Jack");
    Thread.Sleep(1500);
    List<string> heard;
    lock (spoken) heard = spoken.ToList();
    Check("a line two seconds after the previous one is spoken, not dropped", heard.Contains("Carlo answers"), heard);
    Check("a line 0.3 s after that is spoken too, in order", heard.SequenceEqual(new[] { "Fred says something", "Carlo answers", "Jack right behind" }), heard);
    Check("nothing is left waiting and the speakers are free", !tts.IsBusy);
    Check("the time since the last line ended is known", tts.SecondsSinceSpeechEnded < 30);

    // Queue full: the oldest goes, and it is logged (the coaches must be able to explain a line they showed but nobody heard)
    var diagnostics = new List<string>();
    tts.OnDiagnostic += (_, m) => { lock (diagnostics) diagnostics.Add(m); };
    tts.QueueHeld = true;
    for (int i = 1; i <= 5; i++) tts.SpeakQueued("line " + i, "Fred");
    List<string> logged;
    lock (diagnostics) logged = diagnostics.ToList();
    Check("a full queue drops the oldest and says so", logged.Count(m => m.StartsWith("[TTS] dropped")) == 2, logged);
    tts.QueueHeld = false;
    Thread.Sleep(3000);
    cts.Cancel();
}

// ── Carlo and the length of the race ─────────────────────────────────────────────────────
// On its last lap the third real drive was told "box for a splash of fuel" and "fuel critical, one lap left" thirty seconds before
// the flag: after the clock ran out Carlo counted one lap too many.
Section("Race engineer");
{
    // 30 minutes, 85 s laps, one lap of 120 s (a stop that only changes the tyres): the clock runs out during lap 21 and the flag
    // comes after lap 22. The estimate from the plan alone (1800 / 85, rounded up, plus the extra lap) says 23 and does not know
    // about the stop.
    const float trackLength = 4000f, litresPerLap = 2f;
    var lapEnds = new List<float>();
    for (int lap = 1, at = 0; lap <= 22; lap++) { at += lap == 11 ? 120 : 85; lapEnds.Add(at); }
    const float startFuel = 46f;        // 22 laps at 2 litres and a half-lap of reserve is 45: enough, without a lap to spare
    var s = new EngineerSample { Session = EngineerSession.Race, TrackLength = trackLength, FuelCapacity = 100, InCar = true, RaceStarted = true, Speed = 40f };
    var lapSaid = new List<(int Lap, string Key)>();
    var engineer = new RaceEngineer(new TestEngineerOutput(lapSaid, () => s.LapInProgress));
    engineer.SetPlan(new RacePlan { LengthKind = RaceLength.Minutes, Minutes = 30, RefuellingAllowed = true, Source = "test" });
    engineer.StartSession("Automobilista 2", "TestTrack", "TestCar", "GT3", EngineerSession.Race);
    float lapStart = 0;
    for (int lapsDone = 0; lapsDone < 22; lapsDone++)
    {
        float lapEnd = lapEnds[lapsDone];
        for (float t = lapStart; t < lapEnd; t += 0.5f)
        {
            float progress = (t - lapStart) / (lapEnd - lapStart);
            s.Time = t;
            s.LapsCompleted = lapsDone;
            s.LapDistance = progress * trackLength;
            s.LastLapTime = lapsDone > 0 ? lapEnds[lapsDone - 1] - (lapsDone > 1 ? lapEnds[lapsDone - 2] : 0f) : 0f;
            s.FuelLitres = startFuel - (lapsDone + progress) * litresPerLap;
            s.SessionTimeRemaining = MathF.Max(0f, 1800f - t);
            engineer.Update(s);
        }
        lapStart = lapEnd;
    }
    var afterClock = lapSaid.Where(m => m.Lap >= 21).Select(m => m.Key).ToList();
    Check("no stop, no 'fuel critical' once the clock has run out (lap 21 of 22)",
        !afterClock.Any(k => k is "ce_box_in" or "ce_box_now" or "ce_fuel_critical" or "ce_plan_changed_stop"), afterClock);
    Check("the whole race said nothing about a stop", !lapSaid.Any(m => m.Key is "ce_box_in" or "ce_box_now" or "ce_fuel_critical"),
        lapSaid.Select(m => m.Lap + ":" + m.Key));
}

// ── Carlo: a call for slicks that the driver lets pass ──────────────────────────────────
// Another player's Curitiba race (replayed 26 October 2026): it dried out, and "it is drying out, next lap we box" and "box, box,
// fresh tyres" came on 20 laps in a row. Twice is a call; after that it is the driver's choice.
Section("Race engineer: drying out, the driver stays on wets");
{
    const float trackLength = 4000f, lapTime = 90f;
    var s = new EngineerSample { Session = EngineerSession.Race, TrackLength = trackLength, FuelCapacity = 100, InCar = true,
                                 RaceStarted = true, Speed = 40f, Compound = "Wet", LapsInEvent = 20 };
    var said = new List<(int Lap, string Key)>();
    var engineer = new RaceEngineer(new TestEngineerOutput(said, () => s.LapInProgress));
    engineer.SetPlan(new RacePlan { LengthKind = RaceLength.Laps, Laps = 20, RefuellingAllowed = true, Source = "test" });
    engineer.StartSession("Automobilista 2", "TestTrack", "TestCar", "P3", EngineerSession.Race);
    for (int lapsDone = 0; lapsDone < 20; lapsDone++)
        for (float t = 0; t < lapTime; t += 0.5f)
        {
            s.Time = lapsDone * lapTime + t;
            s.LapsCompleted = lapsDone;
            s.LapDistance = t / lapTime * trackLength;
            s.LastLapTime = lapsDone > 0 ? lapTime : 0f;
            s.FuelLitres = 90f - (lapsDone + t / lapTime) * 2f;
            s.Rain = lapsDone < 2 ? 0.5f : 0f;
            engineer.Update(s);
        }
    var drying = said.Where(m => m.Key == "ce_drying").Select(m => m.Lap).ToList();
    Check("a call for slicks the driver lets pass comes twice, not every other lap", drying.Count is >= 1 and <= 2,
        new[] { "ce_drying on laps " + string.Join(", ", drying) });
}

// AMS2's light rain (0.2) on slicks was as fast as the driver's dry laps in 66 races of other players (27 October 2026);
// the default limits called for wets from 0.12, and from 0.04 when it rose. Other games keep the default limits.
Section("Race engineer: rain limits per game");
{
    List<string> RainCalls(string game, float rainTo)
    {
        const float trackLength = 4000f, lapTime = 90f;
        var s = new EngineerSample { Session = EngineerSession.Race, TrackLength = trackLength, FuelCapacity = 100, InCar = true,
                                     RaceStarted = true, Speed = 40f, Compound = "Soft", LapsInEvent = 15 };
        var said = new List<(int Lap, string Key)>();
        var engineer = new RaceEngineer(new TestEngineerOutput(said, () => s.LapInProgress));
        engineer.SetPlan(new RacePlan { LengthKind = RaceLength.Laps, Laps = 15, RefuellingAllowed = true, Source = "test" });
        engineer.StartSession(game, "TestTrack", "TestCar", "GT3", EngineerSession.Race);
        for (int lapsDone = 0; lapsDone < 15; lapsDone++)
            for (float t = 0; t < lapTime; t += 0.5f)
            {
                s.Time = lapsDone * lapTime + t;
                s.LapsCompleted = lapsDone;
                s.LapDistance = t / lapTime * trackLength;
                s.LastLapTime = lapsDone > 0 ? lapTime : 0f;
                s.FuelLitres = 90f - (lapsDone + t / lapTime) * 2f;
                // dry, then the rain builds up over two laps to rainTo and stays
                s.Rain = MathF.Min(rainTo, MathF.Max(0f, (s.Time - 3 * lapTime) / (2 * lapTime)) * rainTo);
                engineer.Update(s);
            }
        return said.Where(m => m.Key is "ce_rain_front" or "ce_rain_box_now").Select(m => $"{m.Key} lap {m.Lap}").ToList();
    }
    var ams2Light = RainCalls("Automobilista 2", 0.2f);
    Check("AMS2: light rain (0.2) brings no call for wets", ams2Light.Count == 0, ams2Light);
    var lmuLight = RainCalls("Le Mans Ultimate", 0.2f);
    Check("other games keep their limits: wets at 0.2 in LMU", lmuLight.Count >= 1, new[] { "LMU: " + string.Join(", ", lmuLight) });
    var ams2Rain = RainCalls("Automobilista 2", 0.4f);
    Check("AMS2: real rain (0.4) still brings the call", ams2Rain.Count >= 1, new[] { "AMS2 0.4: " + string.Join(", ", ams2Rain) });

    string Choice(string game, float rain, int trend) =>
        TalkBack.CarloAnswer(TalkBackAsk.TyreChoice, new TalkBackFacts
        {
            InCar = true, Rain = rain, RainTrend = trend, Compound = CompoundKind.Soft, RainLimits = RaceEngineer.RainLimitsFor(game),
        }).Phrases[0].Key;
    Check("talk-back: wets or slicks with Carlo's own limits for the game",
        Choice("Automobilista 2", 0.18f, 1) == "talk_choice_damp" && Choice("Le Mans Ultimate", 0.18f, 1) == "talk_choice_wets_soon"
        && Choice("Automobilista 2", 0.45f, 0) == "talk_choice_wets_now",
        new[] { Choice("Automobilista 2", 0.18f, 1), Choice("Le Mans Ultimate", 0.18f, 1), Choice("Automobilista 2", 0.45f, 0) });
}

// ── Carlo and the leader ─────────────────────────────────────────────────────────────────
// Spa, 27 September: P5, the leader crossed the line before the clock ran out and the player after it. The race was 16 laps; Carlo
// counted from the player's own lap (15), said "4.5 litres to spare, push", and the car took the flag with 1.0 litre. At Daytona the
// day before the same count ran the car dry on the last lap. Before the start he said "about 15 laps" because the median of the
// last five practice laps was 136 s (a slow lap and the cool-down) while the laps were 124-126 s.
Section("Race engineer: the leader decides the length");
{
    const float trackLength = 7000f, litresPerLap = 3.9f, playerLap = 130f, leaderLap = 124f, clock = 1800f;
    // Player on lap 14 when the clock runs out (1800 / 130 = 13.8), the leader on lap 15 (1800 / 124 = 14.5): 16 laps for both.
    float TotalAt(bool leaderAhead, float until, out List<float> totals, out List<string> logs)
    {
        var s = new EngineerSample { Session = EngineerSession.Race, TrackLength = trackLength, FuelCapacity = 110, InCar = true, RaceStarted = true, Speed = 55f };
        var said = new List<(int Lap, string Key)>();
        var output = new TestEngineerOutput(said, () => s.LapInProgress);
        var engineer = new RaceEngineer(output);
        engineer.SetPlan(new RacePlan { LengthKind = RaceLength.Minutes, Minutes = 30, RefuellingAllowed = true, Source = "test" });
        engineer.StartSession("Automobilista 2", "SpaFrancorchamps", "Alpine A424", "LMDh", EngineerSession.Race);
        for (float t = 0; t <= until; t += 0.5f)
        {
            float mine = t / playerLap, lead = t / (leaderAhead ? leaderLap : playerLap);
            s.Time = t;
            s.LapsCompleted = (int)mine;
            s.LapDistance = (mine - (int)mine) * trackLength;
            s.LastLapTime = s.LapsCompleted > 0 ? playerLap : 0f;
            s.FuelLitres = 63f - mine * litresPerLap;
            s.SessionTimeRemaining = MathF.Max(0f, clock - t);
            s.Position = leaderAhead ? 5 : 1;
            s.Cars.Clear();
            s.Cars.Add(new EngineerCar("Leader", leaderAhead ? 1 : 2, (int)lead, (lead - (int)lead) * trackLength, false, false));
            s.Cars.Add(new EngineerCar("Player", s.Position, s.LapsCompleted, s.LapDistance, false, true));
            engineer.Update(s);
        }
        totals = output.Snapshots.Where(x => x.Live && x.Result != null).Select(x => x.Result!.TotalLaps).ToList();
        logs = output.Logs;
        return totals.Count > 0 ? totals[^1] : 0f;
    }

    float late = TotalAt(true, 1790f, out var lateTotals, out _);
    Check("P5, leader ahead, ten seconds before zero: 16 laps (the leader's lap at zero plus one), not 15", late == 16f, lateTotals.Select(x => x.ToString("F1")));
    float after = TotalAt(true, 1900f, out var afterTotals, out _);
    Check("after the clock ran out it stays 16", after == 16f, afterTotals.Select(x => x.ToString("F1")));
    float alone = TotalAt(false, 1900f, out var aloneTotals, out _);
    Check("leading the race it is still the player's own count (15)", alone == 15f, aloneTotals.Select(x => x.ToString("F1")));

    // Before the start: the weekend measurement has a slow median (136 s) and a best lap of 124.3 s.
    {
        var said = new List<(int Lap, string Key)>();
        var output = new TestEngineerOutput(said, () => 0);
        var engineer = new RaceEngineer(output);
        engineer.SetPlan(new RacePlan { LengthKind = RaceLength.Minutes, Minutes = 30, RefuellingAllowed = true, Source = "test" });
        engineer.StartSession("Automobilista 2", "SpaFrancorchamps", "Alpine A424", "LMDh", EngineerSession.Race);
        engineer.SetHistory(new EngineerHistory { LitresPerLap = 3.9f, AvgLapTime = 136.2f, BestLapTime = 124.3f, Source = "test" });
        float preRace = output.Snapshots.LastOrDefault()?.Result?.TotalLaps ?? 0f;
        Check("before the start, from the best lap and not a median full of slow laps: 16 laps", preRace == 16f, new[] { preRace.ToString("F1") });
        engineer.SetHistory(new EngineerHistory { LitresPerLap = 3.9f, AvgLapTime = 136.2f, Source = "test" });
        float withoutBest = output.Snapshots.LastOrDefault()?.Result?.TotalLaps ?? 0f;
        Check("without a best lap it is the median as before (15)", withoutBest == 15f, new[] { withoutBest.ToString("F1") });
    }
}

// ── Race engineer: traffic at the pit exit (Spa, 1 October) ─────────────────────────────
// The driver came out of the mandatory stop right behind GT3 cars. Here three GT4 cars (150 s laps against 130) run a few
// seconds behind the player all race: whenever the stop is called, boxing now puts him right behind them, a lap later they are
// twenty seconds further back. Carlo keeps him out one lap, once, and then calls the stop.
Section("Race engineer: traffic at the pit exit");
{
    const float trackLength = 7000f, lap = 130f;
    var s = new EngineerSample { Session = EngineerSession.Race, TrackLength = trackLength, FuelCapacity = 110, InCar = true, RaceStarted = true, Speed = 54f };
    var said = new List<(int Lap, string Key)>();
    var output = new TestEngineerOutput(said, () => s.LapInProgress);
    var engineer = new RaceEngineer(output);
    engineer.SetPlan(new RacePlan { LengthKind = RaceLength.Minutes, Minutes = 30, RefuellingAllowed = true, MandatoryStops = 1,
                                    MandatoryTyreChange = true, Source = "test" });
    engineer.StartSession("Automobilista 2", "SpaFrancorchamps", "Alpine A424", "LMDh", EngineerSession.Race);
    float v = trackLength / lap;
    for (float t = 0; t <= 1500f; t += 0.5f)
    {
        float mine = t / lap;
        s.Time = t;
        s.LapsCompleted = (int)mine;
        s.LapDistance = (mine - (int)mine) * trackLength;
        s.LastLapTime = s.LapsCompleted > 0 ? lap : 0f;
        s.FuelLitres = 70f - mine * 3.9f;
        s.SessionTimeRemaining = MathF.Max(0f, 1800f - t);
        s.Position = 3;
        s.Cars.Clear();
        s.Cars.Add(new EngineerCar("Player", 3, s.LapsCompleted, s.LapDistance, false, true, "LMDh"));
        s.Cars.Add(new EngineerCar("Leader", 1, s.LapsCompleted, (s.LapDistance + 2000f) % trackLength, false, false, "LMDh"));
        for (int k = 0; k < 3; k++)
        {
            float d = s.LapDistance - (10f + k) * v;
            if (d < 0) d += trackLength;
            s.Cars.Add(new EngineerCar($"GT4 {k}", 20 + k, (int)(t / 150f), d, false, false, "GT4"));
        }
        engineer.Update(s);
    }
    int hold = said.FindIndex(x => x.Key == "ce_hold_traffic");
    int box = said.FindIndex(x => x.Key == "ce_box_now");
    Check("box now would put him behind three GT4 cars: Carlo keeps him out one lap", hold >= 0,
        said.Where(x => x.Key.StartsWith("ce_box") || x.Key.StartsWith("ce_hold") || x.Key.StartsWith("ce_rejoin")).Select(x => $"lap {x.Lap}: {x.Key}"));
    // (This driver never boxes, so the stop stays due; still only one hold.)
    Check("... and calls the stop the lap after (no second hold)", hold >= 0 && box > hold && said[box].Lap == said[hold].Lap + 1
        && said.Count(x => x.Key == "ce_hold_traffic") == 1,
        said.Where(x => x.Key.StartsWith("ce_box") || x.Key.StartsWith("ce_hold")).Select(x => $"lap {x.Lap}: {x.Key}"));
}

// ── Jack: the corner formula (pace research, 23 Oct 2026) ─────────────────────────────────
// 33,150 corner passes of all drivers: a km/h at the slowest point is worth 0.027 s, 10 m of brake point 0.018 s, and slower
// drivers brake where the fastest do. So earlier braking is named only when it costs the corner or is worth a twentieth, a
// finding carries its time, and carrying more speed only counts when full throttle comes as early.
Section("Jack: the corner formula");
{
    var fmap = new TrackCornerMap { TrackLength = 3000 };
    var fturn = new TrackTurn { Number = 1, SegmentStart = 900, Start = 1000, Apex = 1050, End = 1100, Braked = true, AngleDeg = 90, MinSpeedKph = 108 };
    fmap.Turns.Add(fturn);
    CornerRun Pass(float brake = 1000, float apexKph = 108, float throttle = 1060, float full = 1080) => new()
    {
        TurnNumber = 1, Valid = true, BrakePoint = brake, PeakBrake = 0.9f, EntrySpeed = 60, MinSpeed = apexKph / 3.6f,
        ThrottleOn = throttle, FullThrottle = full, ExitSpeed = 50, ApexPoint = 1050, TurnIn = 1010, MinThrottle = 0,
    };
    var fbest = Pass();
    List<CornerFinding> Diag(CornerRun r) => CornerDiagnosis.Diagnose(new[] { r }, fbest, fturn, fmap);
    var bad = new List<string>();
    if (Diag(Pass(brake: 988)).Any(f => f.Kind == FindingKind.BrakeEarly)) bad.Add("12 m earlier, same corner: named");
    if (!Diag(Pass(brake: 988, apexKph: 103)).Any(f => f.Kind == FindingKind.BrakeEarly)) bad.Add("12 m earlier and 5 km/h slower: not named");
    if (!Diag(Pass(brake: 988, throttle: 1080, full: 1100)).Any(f => f.Kind == FindingKind.BrakeEarly)) bad.Add("12 m earlier and 20 m later on the throttle: not named");
    if (!Diag(Pass(brake: 960)).Any(f => f.Kind == FindingKind.BrakeEarly)) bad.Add("40 m earlier (0.07 s): not named");
    var slow = Diag(Pass(apexKph: 104)).FirstOrDefault(f => f.Kind == FindingKind.ApexSlow);
    if (slow?.Seconds is not float s4 || s4 is < 0.09f or > 0.12f) bad.Add($"4 km/h slower at 108 km/h: {slow?.Seconds:F3} s, expected about 0.10");
    if (!(CornerTimeModel.SecondsPerKph(70) > CornerTimeModel.SecondsPerKph(110) && CornerTimeModel.SecondsPerKph(110) > CornerTimeModel.SecondsPerKph(190)))
        bad.Add("a km/h is not worth more in slow corners");
    Check("early braking only when it costs the corner or a twentieth; a finding carries its time", bad.Count == 0, bad);

    var exits = new List<string>();
    if (CornerCoach.GaveSpeedBack(Pass(apexKph: 112, full: 1100), fbest, fmap) is not (float m, float l) || MathF.Abs(m - 4) > 0.01f || MathF.Abs(l - 20) > 0.01f)
        exits.Add("4 km/h more, full throttle 20 m later: not caught");
    if (CornerCoach.GaveSpeedBack(Pass(apexKph: 112, full: 1085), fbest, fmap) != null) exits.Add("4 km/h more, full throttle 5 m later: caught");
    if (CornerCoach.GaveSpeedBack(Pass(apexKph: 109, full: 1100), fbest, fmap) != null) exits.Add("1 km/h more: caught");
    if (CornerCoach.GaveSpeedBack(Pass(apexKph: 104, full: 1100), fbest, fmap) != null) exits.Add("slower through the corner: caught");
    Check("exit check: more speed through the middle and full throttle more than 10 m later", exits.Count == 0, exits);

    var rmx = new ResponseManager();
    var lines = new List<string>();
    foreach (var lang in new[] { "en", "nl", "de", "fr", "es", "it", "pl", "ko", "ru", "pt" })
        foreach (var key in new[] { "cc_worth", "cc_worth_most", "cc_fb_exit_check" })
            if (rmx.DefaultTexts(lang, "Jack", key) is not { Count: > 0 } v || v.Any(x => key != "cc_worth_most" && !x.Contains("{0}") || key == "cc_fb_exit_check" && !x.Contains("{1}")))
                lines.Add($"{lang} {key}");
    Check("the new lines exist in every language with their placeholders", lines.Count == 0, lines);
}

// ── Jack: neutral steer is not oversteer (Spa, 1 October) ───────────────────────────────
Section("Jack: neutral steer");
{
    // AMS2 convention: steering positive turns right with a negative yaw rate. First some normal cornering to learn that.
    PitCrewSharp.Core.Coaching.BalanceEvent? Run(PitCrewSharp.Core.Coaching.BalanceDetector d, int samples, float steer, float yaw,
        float slipDeg, float speed = 40f, float throttle = 0.8f)
    {
        PitCrewSharp.Core.Coaching.BalanceEvent? last = null;
        float vz = speed * MathF.Cos(slipDeg * MathF.PI / 180f), vx = speed * MathF.Sin(slipDeg * MathF.PI / 180f);
        for (int i = 0; i < samples; i++)
            if (d.Update(0.05f, speed, steer, yaw, vx, vz, throttle, 0f, 1000f) is { } e) last = e;
        return last;
    }
    var bad = new List<string>();
    var det = new PitCrewSharp.Core.Coaching.BalanceDetector();
    Run(det, 120, 0.15f, -0.45f, 1.5f);
    if (Run(det, 40, 0.07f, -0.50f, 6.5f) is { } n) bad.Add($"neutral steer (6.5° slip, steering in the corner): {n.Kind}");
    if (Run(det, 40, 0.60f, -0.80f, 1.0f, speed: 20f) is { } h) bad.Add($"a hairpin on full lock that rotates: {h.Kind}");
    if (Run(det, 20, -0.15f, -0.60f, 9.0f) is not { Kind: PitCrewSharp.Core.Coaching.BalanceKind.Oversteer }) bad.Add("countersteer with 9° slip: no oversteer");
    Check("neutral steer and a hairpin are left alone; countersteer is oversteer", bad.Count == 0, bad);
}

// ── The car and the track as Fred says them ────────────────────────────────────────────
// Night of 26 October 2026: Fred opened 89 of 904 replayed sessions of other players with a folder name ("tatuusfa1",
// "tcc_renault_laguna_st") or ACC's model key ("bmw_m4_gt3").
Section("Fred: car and track names");
{
    var said = new[] { ("bmw_m4_gt3", "BMW M4 GT3"), ("ks_toyota_gt86", "Toyota GT86"), ("tcc_renault_laguna_st", "TCC Renault Laguna ST"),
                       ("mclaren_mp412c_gt3", "Mclaren MP412C GT3"), ("Porsche 911 GT3 R", "Porsche 911 GT3 R"), ("Formula Trainer", "Formula Trainer") };
    var wrong = said.Where(p => SpokenNames.Car(p.Item1) != p.Item2).Select(p => $"{p.Item1} -> {SpokenNames.Car(p.Item1)}").ToList();
    if (SpokenNames.Car("tatuusfa1", "Tatuus FA01") != "Tatuus FA01") wrong.Add("the display name does not win");
    Check("ids are said as names, names stay as they are", wrong.Count == 0, wrong);

    // A fake Assetto Corsa: Kunos' own ui_car.json is no valid JSON (a tab inside the description)
    var game = Path.Combine(Path.GetTempPath(), "pitcrew-loc-ac-" + Guid.NewGuid().ToString("N")[..8]);
    Directory.CreateDirectory(Path.Combine(game, "content", "cars", "tatuusfa1", "ui"));
    File.WriteAllText(Path.Combine(game, "content", "cars", "tatuusfa1", "ui", "ui_car.json"),
        "{\r\n\t\"name\": \"Tatuus FA01\",\r\n\t\"description\": \"CSAI, with\tAbarth\",\r\n}");
    Directory.CreateDirectory(Path.Combine(game, "content", "tracks", "ks_silverstone", "ui", "gp"));
    File.WriteAllText(Path.Combine(game, "content", "tracks", "ks_silverstone", "ui", "gp", "ui_track.json"), "{ \"name\": \"Silverstone GP\" }");
    var before = AcContentNames.GameFolder;
    AcContentNames.GameFolder = game;
    var names = (Car: AcContentNames.Car("tatuusfa1"), Track: AcContentNames.Track("ks_silverstone", "gp"), Mod: AcContentNames.Car("not_installed"));
    AcContentNames.GameFolder = before;
    try { Directory.Delete(game, true); } catch (IOException) { }
    Check("Assetto Corsa's own names are read, also from a file that is no valid JSON",
        names is { Car: "Tatuus FA01", Track: "Silverstone GP", Mod: null }, new[] { $"{names.Car} | {names.Track} | {names.Mod}" });
}

// ── Multiclass: places and overtakes within the class ───────────────────────────────────
Section("Fred and Ed: multiclass");
{
    var tracker = new ParticipantTracker();
    var start = new DateTime(2026, 10, 1, 9, 0, 0);
    double t = 0;
    tracker.Clock = () => start.AddSeconds(t);
    tracker.StartSession(5000f, isRace: true);
    var overtakes = new List<string>();
    tracker.OnOvertake += (_, e) => overtakes.Add($"{e.OvertakerName} > {e.PassedName} P{e.NewPosition} {e.Class}");
    // An LMDh laps a GT4 (overall P2 -> P1 swap of different classes), then a GT4 passes another GT4.
    TelemetryData Frame(params (string Name, string Class, int Pos, float Dist)[] cars) => new()
    {
        SessionState = SessionState.Race, RaceState = RaceState.Racing, TrackLength = 5000f, PlayerName = "Me", Position = 9,
        Participants = cars.Select(c => new ParticipantData { IsActive = true, Name = c.Name, CarClass = c.Class, RacePosition = c.Pos,
                                                              CurrentLapDistance = c.Dist, RaceState = RaceState.Racing, LapsCompleted = 3 })
                           .Append(new ParticipantData { IsActive = true, Name = "Me", CarClass = "LMDh", RacePosition = 9, CurrentLapDistance = 10, RaceState = RaceState.Racing, LapsCompleted = 3 })
                           .ToArray(),
    };
    var before = Frame(("Proto", "LMDh", 2, 1000), ("Gt4 A", "GT4", 1, 1010), ("Gt4 B", "GT4", 3, 990), ("Gt4 C", "GT4", 4, 980));
    var lapped = Frame(("Proto", "LMDh", 1, 1020), ("Gt4 A", "GT4", 2, 1015), ("Gt4 B", "GT4", 3, 995), ("Gt4 C", "GT4", 4, 985));
    var gt4Pass = Frame(("Proto", "LMDh", 1, 1100), ("Gt4 A", "GT4", 3, 1030), ("Gt4 B", "GT4", 2, 1035), ("Gt4 C", "GT4", 4, 1000));
    foreach (var (frame, until) in new[] { (before, 3.0), (lapped, 7.0), (gt4Pass, 11.0) })
        for (; t < until; t += 0.25) tracker.Update(frame);
    Check("an LMDh lapping a GT4 is no overtake; a GT4 passing a GT4 is, for P1 in GT4",
        overtakes.Count == 1 && overtakes[0] == "Gt4 B > Gt4 A P1 GT4", overtakes);
}

// ── Carlo's page follows the language ───────────────────────────────────────────────────
// The 0.8.2 review on overtake.gg: "in Dashboard, under Carlo, the strategy, summary and everything underneath is still in Dutch".
// Carlo writes his summary in Dutch; the page now words it from his numbers in the chosen language.
Section("Carlo's page follows the language");
{
    var summary = typeof(PitCrewSharp.App.MainWindow).GetMethod("CarloSummary", BindingFlags.NonPublic | BindingFlags.Static)!;
    var profile = typeof(PitCrewSharp.App.MainWindow).GetMethod("DescribeCarProfile", BindingFlags.NonPublic | BindingFlags.Static)!;
    var plan = new RacePlan { LengthKind = RaceLength.Minutes, Minutes = 30, ExtraLap = true, FuelMultiplier = 2f, TyreWearMultiplier = 3f,
                              MandatoryStops = 1, MandatoryTyreChange = true, Weather = WeatherForecast.RainExpected, WeatherChangeLap = 10, Source = "handmatig" };
    var live = new StrategyResult { TotalLaps = 16, LitresPerLap = 3.9f, MarginAtFlag = 1.2f };
    live.Stops.Add(new PlannedStop { Lap = 8, FuelToAdd = 22f, ChangeTyres = true, Compound = CompoundKind.Medium });
    var snapshots = new[]
    {
        new StrategySnapshot { Plan = plan, Result = live, LitresPerLap = 3.9f, FuelSourceKind = FuelSourceKind.Measured, AvgLapTime = 125.4f,
                               TyreWearPerLap = 0.012f, Live = true, FuelNow = 31.5f, NowLap = 7, TotalLaps = 16, PitLoss = 27f },
        new StrategySnapshot { Plan = WithSource(plan, "kampioenschap ronde 3"), Result = new StrategyResult { PreRace = true, TotalLaps = 16, StartFuel = 66f },
                               LitresPerLap = 3.9f, FuelSourceKind = FuelSourceKind.History, TotalLaps = 16 },
        new StrategySnapshot { Plan = new RacePlan { Source = "handmatig" }, FuelSourceKind = FuelSourceKind.None },
    };
    var car = SetupCatalog.For("Automobilista 2", "Alpine A424", "GT3");
    // Case-sensitive: German writes "Klasse" and "Minuten", English and French say "weekend" too.
    string[] dutch = { "ronde", "ronden", "Verbruik", "banden", "minuten", "handmatig", "brandstof", "verplichte", "droog", "regen",
                       "kampioenschap", "gemeten", "klasse", "algemeen", "Nu:" };
    var problems = new List<string>();
    foreach (var lang in new[] { "en", "de", "fr", "es", "it", "nl" })
    {
        LocalizationService.Instance.SetLanguage(lang);
        var texts = snapshots.Select(x => (string)summary.Invoke(null, new object[] { x })!).Append((string)profile.Invoke(null, new object[] { car })!);
        foreach (var text in texts)
        {
            if (text.Contains('{') || text.Contains("ui.carlo")) problems.Add($"{lang}: unfilled: {text}");
            if (lang != "nl")
                foreach (var word in dutch)
                    if (Regex.IsMatch(text, $@"(?<![\p{{L}}]){Regex.Escape(word)}(?![\p{{L}}])"))
                        problems.Add($"{lang}: \"{word}\" in: {text.Replace(Environment.NewLine, " | ")}");
        }
    }
    LocalizationService.Instance.SetLanguage("en");
    Check("Carlo's strategy and car profile have no Dutch outside Dutch, and nothing unfilled", problems.Count == 0, problems);
    LocalizationService.Instance.SetLanguage("en");
    var english = (string)summary.Invoke(null, new object[] { snapshots[0] })!;
    Check("the English summary reads as it should", english.Contains("30 minutes + 1 lap") && english.Contains("lap 7 of 16")
        && english.Contains("22 L fuel + mediums") && english.Contains("Pit stop time loss: 27 s"), new[] { english });
}

// ── Jack's and Carlo's advice on the dashboard ─────────────────────────────────────────
// The server wrote it in Dutch only, and Jack's failed with an HTTP 500 for a session analysed before its laps arrived (every
// lap value null). The app now words it from the analysis in the chosen language (CoachAdviceBuilder).
Section("Jack's and Carlo's advice");
{
    var noLaps = JsonDocument.Parse("""
        {"laps_completed":0,"valid_laps":0,
         "driving_metrics":{"best_lap":null,"average_lap":null,"lap_consistency_std":null,"improvement_trend":null,
                            "throttle_brake_overlap_pct":null,"max_speed_kph":301.2,"sector_deltas":{},"corner_analysis":[]},
         "safety_metrics":{"off_track_pct":1.4,"crash_count":null},"car_management":{}}
        """).RootElement;
    var full = JsonDocument.Parse("""
        {"laps_completed":18,"valid_laps":15,
         "driving_metrics":{"best_lap":124.32,"average_lap":127.91,"worst_lap":161.2,"lap_consistency_std":2.8,"improvement_trend":-1.6,
            "throttle_brake_overlap_pct":2.6,
            "sector_deltas":{"sector1":{"best":32.97,"average":33.4,"delta":0.43},"sector2":{"best":56.9,"average":58.3,"delta":1.4},
                             "sector3":{"best":34.4,"average":35.1,"delta":0.7}},
            "corner_analysis":[{"corner_number":5,"time_delta":0.412,"avg_entry_speed":270,"avg_min_speed":170,"avg_exit_speed":190,
                                "trail_braking_pct":12,"avg_throttle_apex":30},
                               {"corner_number":"12","time_delta":0.2,"avg_entry_speed":200,"avg_min_speed":150,"avg_exit_speed":210,
                                "trail_braking_pct":45}]},
         "safety_metrics":{"off_track_pct":6.2},
         "braking_analysis":{"trail_braking_ratio":22,"light_braking_pct":44},
         "throttle_analysis":{"coasting_pct":17,"avg_throttle_when_accelerating":64},
         "steering_analysis":{"max_steering_angle":84},
         "gforce_analysis":{"max_lateral_g":2.3},
         "benchmark_context":{"track_benchmark":{"player_percentile":35,"player_position":4,"total_ranked_drivers":11,"delta_to_top10_pct":1.2},
            "corner_benchmarks":[{"corner_number":5,"community_p90_entry":282,"player_entry_speed":270,"community_p90_exit":199,
                                  "player_exit_speed":190,"community_trail_braking":75,"player_trail_braking":12}]},
         "car_management":{"tyre_temp_avg":{"fl":88,"fr":93,"rl":84,"rr":90},"tyre_balance_lr":-5.5,"tyre_balance_fr":7.2,
            "brake_temp_max":{"fl":640,"fr":820,"rl":410,"rr":430},"fuel_per_lap_liters":3.9,"fuel_capacity_liters":110,
            "fuel_start_liters":58.1,"fuel_end_liters":1.0,"tyre_pressure_avg":{"fl":170.1,"fr":174.4,"rl":168.0,"rr":169.2}},
         "tyre_degradation":{"per_lap_tyre_temps":[1,2,3],"tyre_temp_trend":11.5,"total_wear":{"fl":3.1,"fr":9.4,"rl":2.2,"rr":2.5}},
         "ride_height_analysis":{"possible_bottoming":true}}
        """).RootElement;
    // Case-sensitive Dutch words that none of the other languages uses.
    string[] dutch = { "Rondetijden", "ronden", "Bocht", "bochten", "banden", "remmen", "Constantheid", "sneller", "brandstof",
                       "Brandstof", "Slijtage", "rijhoogte", "achter" };
    var problems = new List<string>();
    foreach (var lang in new[] { "en", "de", "fr", "es", "it", "nl" })
    {
        LocalizationService.Instance.SetLanguage(lang);
        foreach (var (name, text) in new[] { ("jack/no laps", CoachAdviceBuilder.Jack(noLaps)), ("jack/full", CoachAdviceBuilder.Jack(full)),
                                            ("carlo/no data", CoachAdviceBuilder.Carlo(noLaps)), ("carlo/full", CoachAdviceBuilder.Carlo(full)) })
        {
            if (text.Length == 0 || text.Contains('{') || text.Contains("advice.")) problems.Add($"{lang} {name}: empty or unfilled: {text}");
            if (lang != "nl")
                foreach (var word in dutch)
                    if (Regex.IsMatch(text, $@"(?<![\p{{L}}]){Regex.Escape(word)}(?![\p{{L}}])"))
                        problems.Add($"{lang} {name}: \"{word}\"");
        }
    }
    LocalizationService.Instance.SetLanguage("en");
    Check("Jack's and Carlo's advice: every language, filled in, no Dutch outside Dutch", problems.Count == 0, problems);
    var jack = CoachAdviceBuilder.Jack(full);
    var carlo = CoachAdviceBuilder.Carlo(full);
    Check("Jack without laps says so instead of failing", CoachAdviceBuilder.Jack(noLaps).StartsWith("No valid laps"), new[] { CoachAdviceBuilder.Jack(noLaps) });
    Check("Jack names lap times, the worst sector, the costly corners and the biggest chance",
        jack.Contains("best 2:04.320") && jack.Contains("Sector 2 costs you the most") && jack.Contains("Turn 5: 0.412 s lost")
        && jack.Contains("Turn 12") && jack.Contains("biggest opportunity") && jack.Contains("more trail braking"), new[] { jack });
    Check("Carlo names the hot brakes, low fuel, the tyre trend and bottoming",
        carlo.Contains("critical (820°C)") && carlo.Contains("nearly gone") && carlo.Contains("11.5°C hotter") && carlo.Contains("hits the ground"),
        new[] { carlo });
}

// ── Jack in traffic ────────────────────────────────────────────────────────────────────
// Review of 0.8.2 (multiclass): "that's the 3rd time you've had a moment in T3" while passing backmarkers, and nothing
// about catching the slower class at 10 s a lap. A corner with a car within about a second no longer counts, rivals and
// positions are your own class, and Jack says when you close fast on a slower class or a faster one comes up behind.
Section("Jack in traffic");
{
    // Within about a second: the player itself (by name or, for LMU, by position), the pits and the far side don't count.
    // Behind you counts only in a race (defending); in practice a car you just passed is not in your way (Imola, 2 October:
    // 50 of 78 practice corners were "traffic"), one alongside is.
    TelemetryData At(float me, params (string Name, float D, int Pos, PitMode Pit)[] others) => AtIn(SessionState.Race, me, others);
    TelemetryData AtIn(SessionState session, float me, params (string Name, float D, int Pos, PitMode Pit)[] others) => new()
    {
        TrackLength = 5000, LapDistance = me, Speed = 50, PlayerName = "Me", Position = 3, SessionState = session,
        Participants = others.Select(o => new ParticipantData { IsActive = true, Name = o.Name, CurrentLapDistance = o.D,
                                                                RacePosition = o.Pos, PitMode = o.Pit }).ToArray(),
    };
    var near = new List<string>();
    if (CoachingEngine.TrafficNear(At(1000, ("Me", 1000, 3, PitMode.None), ("B", 1100, 2, PitMode.None)))) near.Add("100 m ahead at 50 m/s");
    if (!CoachingEngine.TrafficNear(At(1000, ("Me", 1000, 3, PitMode.None), ("B", 1040, 2, PitMode.None)))) near.Add("40 m ahead missed");
    if (!CoachingEngine.TrafficNear(At(10, ("Me", 10, 3, PitMode.None), ("B", 4975, 4, PitMode.None)))) near.Add("race: 35 m behind across the line missed");
    if (CoachingEngine.TrafficNear(AtIn(SessionState.Practice, 10, ("Me", 10, 3, PitMode.None), ("B", 4975, 4, PitMode.None)))) near.Add("practice: 35 m behind counted");
    if (!CoachingEngine.TrafficNear(AtIn(SessionState.Practice, 1000, ("Me", 1000, 3, PitMode.None), ("B", 994, 4, PitMode.None)))) near.Add("practice: alongside (6 m behind) missed");
    if (!CoachingEngine.TrafficNear(AtIn(SessionState.Practice, 1000, ("Me", 1000, 3, PitMode.None), ("B", 1040, 2, PitMode.None)))) near.Add("practice: 40 m ahead missed");
    if (CoachingEngine.TrafficNear(At(1000, ("Me", 1000, 3, PitMode.None), ("B", 1010, 2, PitMode.InPit)))) near.Add("a car in the pit lane");
    if (CoachingEngine.TrafficNear(At(1000, ("Me (profile)", 1000, 3, PitMode.None), ("B", 3000, 2, PitMode.None)))) near.Add("the player's own car under another name");
    if (CoachingEngine.TrafficNear(AtIn(SessionState.TimeAttack, 1000, ("Me", 1000, 1, PitMode.None), ("Ghost", 1020, 2, PitMode.None)))) near.Add("time trial: the ghost counted");
    Check("traffic: a car within about a second ahead (behind only in a race), not yourself, the pits, the far side or a time-trial ghost", near.Count == 0, near);

    // With the others' speeds (26 October: "Jack throws corners away too quickly because of traffic"): by the speed you close
    TelemetryData Moving(SessionState session, float other, float speed) => new()
    {
        TrackLength = 5000, LapDistance = 1000, Speed = 50, PlayerName = "Me", Position = 3, SessionState = session,
        Participants = new[]
        {
            new ParticipantData { IsActive = true, Name = "Me", CurrentLapDistance = 1000, RacePosition = 3, Speed = 50 },
            new ParticipantData { IsActive = true, Name = "B", CurrentLapDistance = other, RacePosition = 2, Speed = speed },
        },
    };
    var byClosing = new List<string>();
    if (CoachingEngine.TrafficNear(Moving(SessionState.Practice, 1030, 50))) byClosing.Add("30 m ahead at your speed counted");
    if (CoachingEngine.TrafficNear(Moving(SessionState.Race, 970, 50))) byClosing.Add("race: 30 m behind at your speed counted");
    if (!CoachingEngine.TrafficNear(Moving(SessionState.Practice, 1015, 50))) byClosing.Add("15 m ahead (0.3 s) missed");
    if (!CoachingEngine.TrafficNear(Moving(SessionState.Practice, 1035, 30))) byClosing.Add("closing at 20 m/s from 35 m missed");
    if (CoachingEngine.TrafficNear(Moving(SessionState.Practice, 1045, 45))) byClosing.Add("closing at 5 m/s from 45 m (9 s) counted");
    if (!CoachingEngine.TrafficNear(Moving(SessionState.Race, 980, 65))) byClosing.Add("race: reached at 15 m/s from 20 m behind missed");
    Check("traffic by the speed you close: following or followed at your speed is no traffic, a car you are about to reach is",
        byClosing.Count == 0, byClosing);

    // Technique: a car alongside through turn 1 on lap 2 at your own pace, and again on lap 3 where it holds you up (45 instead
    // of 50 m/s for 200 m, half a second). Only the run that lost time is not counted (15 October: Kansai practice, 337 corners
    // thrown away as "traffic" in 45 minutes, "most of the times the traffic did not hinder my time or line"). The run in
    // traffic that counts is no new best: a car in front may have given a tow.
    var map = new TrackCornerMap { TrackLength = 3000 };
    for (int n = 0; n < 3; n++)
        map.Turns.Add(new TrackTurn { Number = n + 1, SegmentStart = 400 + n * 1000, Start = 500 + n * 1000, Apex = 550 + n * 1000,
                                      End = 600 + n * 1000, Braked = true, Kind = TurnKind.Slow, AngleDeg = 90, MinSpeedKph = 100 });
    CoachSample Sample(float u, float time, bool traffic = false, float speed = 50) =>
        new(u % 3000, time % 60f, speed, 1, 0, 0, 5, MathF.Cos(u / 3000 * MathF.Tau) * 477, MathF.Sin(u / 3000 * MathF.Tau) * 477, false, false, traffic);
    var techOut = new TestCoachOutput();
    var tech = new CornerCoach(techOut);
    tech.StartSession(3000, map, CoachMode.Technique);
    tech.Options.CountdownEnabled = false;
    {
        float u = 0, lapStart = 0;
        for (float time = 0; u < 12500; time += 0.05f)
        {
            float v = u is > 9450 and < 9650 ? 45 : 50;
            tech.Update(Sample(u, time - lapStart, traffic: u is > 6300 and < 6700 or > 9300 and < 9700, speed: v));
            float next = u + v * 0.05f;
            if ((int)(next / 3000) != (int)(u / 3000)) lapStart = time + 0.05f;
            u = next;
        }
    }
    var lap2 = tech.SessionRuns(1).FirstOrDefault(r => r.Lap == 2);
    Check("technique: a car alongside at your own pace counts, one that cost time does not, and neither sets the mark",
        techOut.Logs.Any(l => l.StartsWith("T1 lap 2: traffic, not in the way")) && lap2 is { InTraffic: true }
        && techOut.Logs.Any(l => l.StartsWith("T1 lap 3: traffic, +")) && tech.SessionRuns(1).All(r => r.Lap != 3)
        && tech.SessionRuns(2).Any(r => r.Lap == 3) && tech.BestRun(1) is { InTraffic: false },
        techOut.Logs.Where(l => l.StartsWith("T1")).Append($"T1 runs: {string.Join(",", tech.SessionRuns(1).Select(r => r.Lap))}, best lap {tech.BestRun(1)?.Lap}"));

    // ── Off the track, chicanes, the clock (Spa, 1 October) ──
    // Jack talked through four offs, coached towards a cut across the Les Combes run-off, took the turn-in of the middle
    // of the chicane from the steering of its first part, and started on a new corner six seconds before the practice ended.
    var surface = new List<string>();
    if (TrackSurface.IsOff(new uint[] { 7, 7, 10, 0 })) surface.Add("two wheels on the grass, two on the kerb: off");
    if (!TrackSurface.IsOff(new uint[] { 7, 8, 8, 0 })) surface.Add("three wheels in the gravel: not off");
    if (!TrackSurface.IsOff(new uint[] { 8, 8, 49, 49 })) surface.Add("two in the gravel, two on the outside paint: not off");
    if (!TrackSurface.IsWide(new uint[] { 46, 46, 46, 46 })) surface.Add("four wheels on the run-off: not wide");
    if (TrackSurface.IsWide(new uint[] { 46, 46, 10, 0 })) surface.Add("two wheels on the run-off: wide");
    if (TrackSurface.IsOff(new uint[4]) || TrackSurface.IsWide(new uint[4])) surface.Add("road (every other game): off or wide");
    Check("surface: off, four wheels wide and on the track, from what the wheels are on", surface.Count == 0, surface);

    // A chicane: a right-hander (steering +) straight into a left-hander (steering -). The turn-in of the left-hander is
    // where the steering goes left, not sixty metres earlier while you are still steering right.
    var chicane = new TrackCornerMap { TrackLength = 3000 };
    chicane.Turns.Add(new TrackTurn { Number = 1, SegmentStart = 900, Start = 1000, Apex = 1050, End = 1100, Braked = true, AngleDeg = 70, MinSpeedKph = 120 });
    chicane.Turns.Add(new TrackTurn { Number = 2, Left = true, SegmentStart = 1060, Start = 1110, Apex = 1160, End = 1210, Linked = true, AngleDeg = 70, MinSpeedKph = 120 });
    chicane.Turns.Add(new TrackTurn { Number = 3, SegmentStart = 1900, Start = 2000, Apex = 2050, End = 2100, Braked = true, AngleDeg = 90, MinSpeedKph = 100 });
    var chicaneTrace = new SessionTrace(3000);
    for (float time = 0; time < 130; time += 0.05f)
    {
        float u = time * 50, d = u % 3000;
        float steer = d is > 950 and < 1105 ? 0.3f : d is >= 1108 and < 1210 ? -0.3f : 0f;
        chicaneTrace.Add(new CoachSample(d, time % 60f, 50, 0.5f, 0, steer, 4, 0, 0, false, false));
    }
    var middle = CornerMeasure.Measure(chicaneTrace, chicane, chicane.Turns[1], 1);
    Check("chicane: the turn-in of the second part is where the steering changes direction",
        middle?.TurnIn is float ti && ti is > 1104 and < 1114, new[] { $"turn-in at {middle?.TurnIn:F0} m (1108 expected)" });

    // A cut: all four wheels over the line through the first part on lap 1. That pass is no best to coach towards.
    var cutTrace = new SessionTrace(3000);
    for (float time = 0; time < 130; time += 0.05f)
    {
        float u = time * 50, d = u % 3000;
        bool wide = u is > 4040 and < 4100;
        cutTrace.Add(new CoachSample(d, time % 60f, 50, 0.5f, 0, 0, 4, 0, 0, false, false, Wide: wide));
    }
    var cut = CornerMeasure.Measure(cutTrace, chicane, chicane.Turns[0], 1);
    Check("a pass with four wheels over the line does not count", cut is { Valid: false, InvalidReason: "wide" },
        new[] { $"valid {cut?.Valid}, reason {cut?.InvalidReason}" });

    // RaceRoom: -1 for the lap time from the moment a lap is invalid. The trace stays whole through it (it broke there, and
    // the corner map never came in a practice at Imola, 28 October).
    var rrTrace = new SessionTrace(3000);
    for (float time = 0; time < 190; time += 0.05f)
    {
        float u = time * 50, d = u % 3000, lapTime = time % 60f;
        bool invalid = u is > 3500 and < 6000;   // lap 1 invalid from 500 m
        rrTrace.Add(new CoachSample(d, invalid ? -1f : lapTime, 50, 0.5f, 0, 0, 4, 0, 0, invalid, false));
    }
    bool rrWhole = rrTrace.TryGetWindow(3000, 6000, out var rrLap) && rrTrace.TryGetWindow(6000, 9000, out _);
    Check("RaceRoom: a lap with no lap time (invalid) stays in the trace, with its time bridged",
        rrWhole && MathF.Abs(rrLap.Time[^1] - rrLap.Time[0] - 60f) < 0.5f,
        new[] { $"whole {rrWhole}, lap time {(rrWhole ? rrLap.Time[^1] - rrLap.Time[0] : 0):F2} s (60 expected)" });

    // The clock: a practice of 4 min 50 s with 60-second laps, and the game goes to the menu at the flag (AMS2). "Last
    // lap" once at the line with less than a lap left, no new corner work after it, the wrap-up when the session ends.
    var clockOut = new TestCoachOutput();
    var clockCoach = new CornerCoach(clockOut);
    clockCoach.StartSession(3000, map, CoachMode.Technique);
    clockCoach.Options.CountdownEnabled = false;
    int lastLapNo = -1;
    for (float time = 0; time < 299.5f; time += 0.05f)
    {
        int lapNo = (int)(time / 60);
        if (lapNo != lastLapNo) { if (lastLapNo >= 0) clockCoach.OnLapTime(60f, true, false); lastLapNo = lapNo; }
        clockCoach.SetSessionClock(290 - time);
        clockCoach.Update(Sample(time * 50, time));
    }
    clockCoach.Pause();
    bool Has(CoachMessage m, string key) => m.Phrases.Any(p => p.Key == key);
    int lastLapAt = clockOut.Said.FindIndex(m => Has(m, "cc_last_lap"));
    var clockBad = new List<string>();
    if (clockOut.Said.Count(m => Has(m, "cc_last_lap")) != 1) clockBad.Add($"'last lap' said {clockOut.Said.Count(m => Has(m, "cc_last_lap"))} times");
    if (lastLapAt >= 0 && clockOut.Said.Skip(lastLapAt).Any(m => Has(m, "cc_focus"))) clockBad.Add("new corner work after 'last lap'");
    if (!clockOut.Said.Any(m => Has(m, "cc_wrap_intro"))) clockBad.Add("no wrap-up at the end");
    Check("clock: 'last lap' once, no new corner after it, the wrap-up when the game goes to the menu", clockBad.Count == 0,
        clockBad.Concat(clockOut.Said.Select(m => m.ToString())));

    // Corner work in a race as in practice (16 December 2026), and the "how often" slider: the first laps quick through turn 1,
    // the ones after them slow there. Everything: a count-down and feedback. Left out: no count-down, no feedback, no remark.
    (int Countdowns, int Feedback, int Others) RaceWork(Func<bool>? leaveOut)
    {
        var output = new TestCoachOutput();
        var c = new CornerCoach(output) { LeaveOut = leaveOut };
        c.StartSession(3000, map, CoachMode.Race);
        float u = 0, lapStart = 0;
        bool remark = false;
        for (float time = 0; u < 30000; time += 0.05f)
        {
            int lap = (int)(u / 3000);
            float d = u % 3000, into = d % 1000;
            bool late = lap >= 3 && d < 1000;   // turn 1 from the fourth lap (a best counts once it is driven twice): on the brakes 25 m early and slower through it
            float brakeAt = late ? 425 : 450, slow = late ? 24 : 30;
            bool braking = into >= brakeAt && into < 520;
            float v = into < brakeAt || into > 640 ? 50 : into < 520 ? 50 - (50 - slow) * (into - brakeAt) / (520 - brakeAt)
                : into < 580 ? slow : slow + (50 - slow) * (into - 580) / 60;
            float angle = u / 3000 * MathF.Tau;
            c.Update(new CoachSample(d, time - lapStart, v, into is >= 580 or < 400 || !braking && into < 450 ? 1 : 0, braking ? 0.8f : 0,
                into is > 510 and < 600 ? 0.4f : 0, 4, MathF.Cos(angle) * 477, MathF.Sin(angle) * 477, false, false), clock: time);
            if (!remark && u > 20700)
            {
                remark = true;
                c.Enqueue(new CoachMessage { Priority = 8, Topic = "race-position" }.Add("rc_position_gained"));
            }
            float next = u + v * 0.05f;
            if ((int)(next / 3000) != lap) { c.OnLapTime(time - lapStart, true, false); lapStart = time + 0.05f; }
            u = next;
        }
        return (output.Said.Count(m => m.Topic == "instruction"), output.Logs.Count(l => l.StartsWith("feedback")),
            output.Said.Count(m => m.Topic == "race-position"));
    }
    var workAll = RaceWork(null);
    var workNone = RaceWork(() => true);
    var workDice = new Random(5);
    var workSome = RaceWork(() => workDice.Next(100) >= 50);
    Check("race: Jack counts down to a corner and says how it went, as in practice", workAll is { Countdowns: >= 3, Feedback: >= 3, Others: 1 },
        new[] { workAll.ToString() });
    Check("slider: at half Jack leaves count-downs out, and left out wholly there is no count-down, feedback or remark",
        workSome.Countdowns > 0 && workSome.Countdowns < workAll.Countdowns && workNone is { Countdowns: 0, Feedback: 0, Others: 0 },
        new[] { $"half {workSome}, none {workNone}, all {workAll}" });

    // Race: you in a GT3 at 50 m/s (60 s laps). A GT4 1.2 km up the road at 45 m/s, an LMP2 1.2 km back at 58 m/s,
    // a GT3 rival far behind. You pass the GT4 and the LMP2 passes you; the overall order changes twice, your class order never.
    var raceOut = new TestCoachOutput();
    var coach = new CornerCoach(raceOut);
    coach.StartSession(3000, map, CoachMode.Race);
    var tactics = new RaceTactics(coach);
    tactics.StartSession();
    tactics.SetPlayer("Me (profile)");
    var field = new (string Name, string Class, float Start, float Speed)[]
    {
        ("Me", "GT3", 0, 50), ("Slow", "GT4", 1200, 45), ("Fast", "LMP2", -1200, 58), ("Rival", "GT3", -1500, 50),
    };
    int lapsDone = 0;
    for (float time = 0; time < 360; time += 0.05f)
    {
        var progress = field.Select(c => c.Start + c.Speed * time).ToArray();
        var order = progress.Select((p, i) => (p, i)).OrderByDescending(x => x.p).Select(x => x.i).ToList();
        var cars = field.Select((c, i) => new RaceCar(c.Name, order.IndexOf(i) + 1, ((progress[i] % 3000) + 3000) % 3000, false, i == 0, c.Class)).ToList();
        coach.Update(Sample(progress[0], time));
        tactics.Update(time, cars[0].Position, cars);
        if ((int)(time / 60) > lapsDone) { lapsDone++; tactics.OnLapCompleted(60f, true); }
    }
    var keys = raceOut.Said.SelectMany(m => m.Phrases.Select(p => p.Key)).ToList();
    var slower = raceOut.Said.SelectMany(m => m.Phrases).FirstOrDefault(p => p.Key == "rc_traffic_slower");
    var faster = raceOut.Said.SelectMany(m => m.Phrases).FirstOrDefault(p => p.Key == "rc_traffic_faster");
    Check("race: closing fast on the slower class is announced once, with its class, the gap and about 6.7 s a lap",
        keys.Count(k => k == "rc_traffic_slower") == 1 && slower != null && (string)slower.Args[0] == "GT4"
        && slower.Args[1] is Seconds g1 && g1.Value is >= 2f and <= 10f && slower.Args[2] is Seconds r1 && MathF.Abs(r1.Value - 6.67f) < 0.5f,
        keys.Select(k => k).Append(slower?.ToString() ?? "no rc_traffic_slower"));
    Check("race: the faster class coming up behind is announced once, with about 8.3 s a lap",
        keys.Count(k => k == "rc_traffic_faster") == 1 && faster != null && (string)faster.Args[0] == "LMP2"
        && faster.Args[2] is Seconds r2 && MathF.Abs(r2.Value - 8.28f) < 0.5f,
        keys.Append(faster?.ToString() ?? "no rc_traffic_faster"));
    Check("race: passing a slower class or being lapped by a faster one is no position gained or lost",
        !keys.Contains("rc_position_gained") && !keys.Contains("rc_position_lost"), keys);
    Check("race: no attack or defend calls at another class",
        !raceOut.Said.SelectMany(m => m.Phrases).Any(p => p.Key.StartsWith("rc_attack") || p.Key.StartsWith("rc_defend") || p.Key.StartsWith("rc_closing")),
        keys);

    // ── The end of the race (16 December 2026: "the race was ended and I had no idea") ──
    // A race of 100-second laps: me at P3 a fifth of a lap behind the leader. In laps or on the clock, seen at every line.
    (List<string> Said, int FlagLap, List<string> AfterFlag) RaceEnd(uint laps, float minutes, bool extra, float ownLap = 100f, bool finishedState = true, int flagAfter = 0)
    {
        var said = new TestCoachOutput();
        var c = new CornerCoach(said);
        c.StartSession(3000, map, CoachMode.Race);
        var count = new RaceCountdown();
        var t2 = new RaceTactics(c) { LapsToGo = count.LapsToGo };
        t2.StartSession();
        int done = 0, flag = 0, atFlag = -1;
        float clock = minutes * 60f;
        int leaderEnd = laps > 0 ? (int)laps : (int)MathF.Ceiling(clock / 100f + 0.2f) + (extra ? 1 : 0);
        for (float time = 0; time < 5000 && done < flag + 2 || flag == 0 && time < 5000; time += 0.5f)
        {
            float mine = time / ownLap, lead = time / 100f + 0.2f;
            bool leaderHome = lead >= leaderEnd;
            bool crossed = (int)mine > done;
            if (crossed) done++;
            if (crossed && leaderHome && flag == 0) { flag = done; atFlag = said.Said.Count; }
            var frame = new PitCrewSharp.Core.Models.TelemetryData
            {
                SessionState = SessionState.Race, RaceState = flag > 0 && finishedState ? RaceState.Finished : RaceState.Racing,
                HighestFlag = !finishedState && leaderHome ? FlagColour.Chequered : FlagColour.None,
                TrackLength = 3000, LapDistance = mine % 1f * 3000, LapsCompleted = done, LapsInEvent = laps,
                SessionTimeRemaining = laps > 0 ? 0 : Math.Max(0, clock - time), SessionDuration = clock,
                LastLapTime = done > 0 ? ownLap : 0, BestLapTime = done > 0 ? ownLap : 0, PlayerName = "Me", Position = 3,
                Participants = new[]
                {
                    new PitCrewSharp.Core.Models.ParticipantData { IsActive = true, Name = "Leader", RacePosition = 1, LapsCompleted = (int)lead,
                        CurrentLapDistance = lead % 1f * 3000, LastLapTime = lead >= 1 ? 100f : 0f, RaceState = leaderHome ? RaceState.Finished : RaceState.Racing },
                    new PitCrewSharp.Core.Models.ParticipantData { IsActive = true, Name = "Me", RacePosition = 3, LapsCompleted = done, CurrentLapDistance = mine % 1f * 3000 },
                },
            };
            count.Update(frame, extra);
            if (crossed) t2.OnLapCompleted(ownLap, true, done);
            if (count.Over) c.FinishRace(new CoachMessage { Topic = "race-final" }.Add("rc_finish_place", "P3"));
            c.Update(Sample(mine * 3000, time));
        }
        var all = said.Said.Select(m => m.Phrases[0].Key).Where(k => k.StartsWith("rc_")).ToList();
        return (all, flag, said.Said.Skip(Math.Max(0, atFlag)).Select(m => m.Phrases[0].Key).ToList());
    }
    string Order(List<string> keys) => string.Join(" ", keys.Where(k => k is "rc_halfway" or "rc_ten_laps" or "rc_five_laps" or "rc_final_laps" or "rc_two_laps" or "rc_last_lap" or "rc_finish_place"));
    const string closing = "rc_halfway rc_five_laps rc_final_laps rc_last_lap rc_finish_place";
    var endLaps = RaceEnd(15, 0, false);
    Check("race end: 15 laps, halfway, five, three, the last lap and the flag, each once", Order(endLaps.Said) == closing && endLaps.FlagLap == 15, endLaps.Said);
    Check("race end: after the flag only Jack's word about it", endLaps.AfterFlag.SequenceEqual(new[] { "rc_finish_place" }), endLaps.AfterFlag);
    var endClock = RaceEnd(0, 22.5f, true);   // 1350 s: the leader is in lap 14 at zero, one more: 15 laps
    Check("race end: 22.5 minutes and a lap, the same lines at the same laps", Order(endClock.Said) == closing && endClock.FlagLap == 15, endClock.Said.Append($"flag after {endClock.FlagLap}"));
    var endPlain = RaceEnd(0, 24.2f, false);   // 1452 s: the leader ends lap 15 (14.72 at zero), without the extra lap
    Check("race end: on the clock without the extra lap, the last lap is called while time is left", Order(endPlain.Said) == closing && endPlain.FlagLap == 15, endPlain.Said.Append($"flag after {endPlain.FlagLap}"));
    var endLapped = RaceEnd(30, 0, false, ownLap: 111f);   // lapped three times: 27 laps
    Check("race end: a car that is lapped gets its own laps to go, not the leader's",
        Order(endLapped.Said).EndsWith("rc_final_laps rc_last_lap rc_finish_place"), endLapped.Said.Append($"flag after {endLapped.FlagLap}"));
    var endFlag = RaceEnd(0, 24.2f, false, finishedState: false);
    Check("race end: a game without \"finished\" ends at the chequered flag and the line", Order(endFlag.Said) == closing, endFlag.Said);
    Check("race end: a race without a length says nothing about laps", new RaceCountdown().LapsToGo(3) == null);

    // ── What Jack says about a corner: the one thing that stands out ──
    var jt = map.Turns[0];
    CornerRun Pass(float corner = 10f, float min = 20f, float exit = 45f, float entry = 60f, DownshiftRun? shifts = null, float brake = 440f,
        float? on = 560f, bool lifted = false, int lap = 5) => new()
    {
        TurnNumber = jt.Number, Lap = lap, Valid = true, CornerTime = corner, MinSpeed = min, ExitSpeed = exit, EntrySpeed = entry, BrakePoint = brake,
        PeakBrake = 0.8f, ThrottleOn = on, ApexPoint = jt.Apex, ApexGear = 2, Downshifts = shifts, ThrottleLifted = lifted,
    };
    var quick = new DownshiftRun(4, 0.2f, 1.2f, -0.6f);
    var bestPass = Pass(shifts: quick);
    string[] Judge(CornerRun run, CornerRun? against = null, BrakeZoneResult? zone = null, string? asked = null) =>
        CornerCoach.JudgeCorner(run, against ?? bestPass, against ?? bestPass, jt, map, zone, asked).OrderByDescending(r => r.Score).Select(r => r.Key).ToArray();
    var fastExit = Judge(Pass(exit: 46f));
    Check("corner talk: faster out than the best is praised", fastExit.FirstOrDefault() == "cc_ct_exit_best", fastExit);
    var lateGas = Judge(Pass(10.2f, exit: 43.5f, on: 580f));
    Check("corner talk: slow out with the throttle late says that", lateGas.Contains("cc_ct_exit_late") && !lateGas.Contains("cc_ct_exit_slow"), lateGas);
    var slowShift = Judge(Pass(10.2f, shifts: new DownshiftRun(4, 0.2f, 2.4f, -0.2f)));
    Check("corner talk: heavy stop, slow down the gears", slowShift.Contains("cc_ct_shift_slow"), slowShift);
    var lateShift = Judge(Pass(10.2f, shifts: new DownshiftRun(4, 0.5f, 1.2f, 0.3f)));
    Check("corner talk: still shifting after the turn-in", lateShift.Contains("cc_ct_shift_late"), lateShift);
    var learned = Judge(Pass(shifts: quick), asked: "cc_ct_shift_slow");
    Check("corner talk: the shifts Jack asked for are noticed when they come", learned.FirstOrDefault() == "cc_ct_shift_good", learned);
    var fastBest = Pass(min: 42f, shifts: new DownshiftRun(1, 1.2f, 0f, -0.2f));
    var rushed = Judge(Pass(10.15f, min: 41f, shifts: new DownshiftRun(1, 0.2f, 0f, -1f)), fastBest);
    Check("corner talk: a fast corner, no hurry with the gear, and never \"quicker\"", rushed.Contains("cc_ct_shift_rushed") && !rushed.Contains("cc_ct_shift_slow"), rushed);
    var same = Judge(Pass(10.02f, exit: 44.6f, shifts: new DownshiftRun(4, 0.2f, 1.45f, -0.4f)));
    Check("corner talk: a pass like the best has no correction", !same.Any(k => k is "cc_ct_shift_slow" or "cc_ct_exit_slow" or "cc_ct_exit_late" or "cc_ct_apex_slow"), same);

    // From the back of the grid: five GT3 cars passed, one a minute. "Great move! Now build a gap" came for every pass, 20 s apart
    // (coaching.log, 134 times from two variants); the plain praise is now at most every 90 s, Fred calls the other moves.
    var climbOut = new TestCoachOutput();
    var climbCoach = new CornerCoach(climbOut);
    climbCoach.StartSession(3000, map, CoachMode.Race);
    var climb = new RaceTactics(climbCoach);
    climb.StartSession();
    climb.SetPlayer("Me");
    var grid = new (string Name, float Start, float Speed)[]
    {
        ("Me", 0, 50), ("A", 300, 45), ("B", 600, 45), ("C", 900, 45), ("D", 1200, 45), ("E", 1500, 45),
    };
    int climbLaps = 0;
    for (float time = 0; time < 330; time += 0.05f)
    {
        var progress = grid.Select(c => c.Start + c.Speed * time).ToArray();
        var order = progress.Select((p, i) => (p, i)).OrderByDescending(x => x.p).Select(x => x.i).ToList();
        var cars = grid.Select((c, i) => new RaceCar(c.Name, order.IndexOf(i) + 1, ((progress[i] % 3000) + 3000) % 3000, false, i == 0, "GT3")).ToList();
        climbCoach.Update(Sample(progress[0], time));
        climb.Update(time, cars[0].Position, cars);
        if ((int)(time / 60) > climbLaps) { climbLaps++; climb.OnLapCompleted(60f, true); }
    }
    var climbKeys = climbOut.Said.SelectMany(m => m.Phrases.Select(p => p.Key)).ToList();
    int praised = climbKeys.Count(k => k == "rc_position_gained");
    Check("race: five places in five minutes, the plain praise at most every 90 s (2 or 3 times, not 5)", praised is >= 2 and <= 3,
        climbKeys.Append($"praised {praised} times"));

    // The lines themselves, in every language.
    var lines = new List<string>();
    var sample = new List<CoachMessage>
    {
        new CoachMessage().Add("rc_traffic_slower", "GT4", new Seconds(6.2f), new Seconds(6.7f)),
        new CoachMessage().Add("rc_traffic_faster", "LMP2", new Seconds(4.1f), new Seconds(8.3f)),
    };
    // The corner remarks and the end of the race: filled in, with the corner or the place in them, in every language
    var place = new PitCrewSharp.Core.Strategy.RacePosition(8);
    var remarkLines = new List<CoachMessage>();
    foreach (var key in new[] { "lifted", "exit_good", "exit_lifted", "line_good", "line_better", "shift_slow", "shift_late", "shift_rushed", "shift_good" })
        remarkLines.Add(new CoachMessage().Add("cc_ct_" + key, new TurnRef(jt, map, Short: true)));
    foreach (var key in new[] { "exit_best", "exit_slow", "apex_good", "apex_slow", "ahead_heavy", "ahead_fast" })
        remarkLines.Add(new CoachMessage().Add("cc_ct_" + key, new TurnRef(jt, map, Short: true), new Kph(5)));
    foreach (var key in new[] { "exit_late", "line_in", "line_apex", "line_out", "turnin_early", "turnin_late" })
        remarkLines.Add(new CoachMessage().Add("cc_ct_" + key, new TurnRef(jt, map, Short: true), new Meters(12)));
    remarkLines.Add(new CoachMessage().Add("cc_ct_best", new TurnRef(jt, map, Short: true), new Seconds(0.2f)));
    remarkLines.Add(new CoachMessage().Add("rc_finish_next", new TurnRef(jt, map, Short: true)));
    var endLines = new[] { "rc_halfway", "rc_ten_laps", "rc_five_laps", "rc_final_laps", "rc_two_laps", "rc_last_lap" }.Select(k => new CoachMessage().Add(k, 3)).ToList();
    var finishLines = new[] { "rc_finish_podium", "rc_finish_gained", "rc_finish_lost", "rc_finish_place" }.Select(k => new CoachMessage().Add(k, place, 4)).ToList();
    foreach (var lang in langs)
    {
        LocalizationService.Instance.SetLanguage(lang);
        var rm = new ResponseManager();
        rm.SetLanguage(lang);
        var phrases = new CornerCoachPhrases(rm);
        for (int round = 0; round < 6; round++)
            foreach (var m in sample)
            {
                var text = phrases.Text(m);
                if (text.Length == 0 || text.Contains('{') || !(text.Contains("GT4") || text.Contains("LMP2"))) lines.Add($"{lang}: \"{text}\"");
                if (lang != "en" && Regex.IsMatch(text, @"\b(traffic|ahead|behind|quicker)\b")) lines.Add($"{lang} in English: \"{text}\"");
            }
    }
    var corner = new List<string>();
    foreach (var lang in langs)
    {
        LocalizationService.Instance.SetLanguage(lang);
        var rm = new ResponseManager();
        rm.SetLanguage(lang);
        var phrases = new CornerCoachPhrases(rm);
        string turnName = CornerCoachPhrases.ShortName(jt);
        for (int round = 0; round < 4; round++)
            foreach (var (list, must) in new[] { (remarkLines, turnName), (endLines, ""), (finishLines, "P8") })
                foreach (var m in list)
                {
                    var copy = new CoachMessage();
                    copy.Phrases.AddRange(m.Phrases);
                    var text = phrases.Text(copy);
                    if (text.Length == 0 || text.Contains('{') || !text.Contains(must, StringComparison.OrdinalIgnoreCase)) corner.Add($"{lang} {m.Phrases[0].Key}: \"{text}\"");
                    if (lang != "en" && Regex.IsMatch(text, @"\b(the|you|your|laps)\b")) corner.Add($"{lang} in English: \"{text}\"");
                }
    }
    LocalizationService.Instance.SetLanguage("en");
    Check("race: the corner remarks and the closing laps are filled in, in every language", corner.Count == 0, corner.Distinct());
    Check("race: the traffic lines exist and are filled in, in every language", lines.Count == 0, lines.Distinct());
}

// ── Response templates: sections ───────────────────────────────────────────────────────
// 15 October: "It's not workable" - 230 raw trigger names per coach in one list. The editor folds them into sections by
// subject; every trigger of the four coaches has a section of its own (none left in "Other"), Jack's driving lines are not
// under Carlo and the other way round, and every section has a title in every language.
Section("Response templates: sections");
{
    var rm = new ResponseManager();
    var homeless = new List<string>();
    foreach (var coach in new[] { "Jack", "Carlo", "Fred" })
        foreach (var trigger in rm.GetTriggerTypes(coach))
            if (CoachTriggerGroups.Of(coach, trigger) is var g && (g == "other" || !CoachTriggerGroups.Order(coach).Contains(g)))
                homeless.Add($"{coach}/{trigger} -> {g}");
    Check("sections: every trigger of Jack, Carlo and Fred has a section", homeless.Count == 0, homeless);

    var misfiled = new List<string>();
    if (rm.GetTriggerTypes("Carlo").Contains("wet_adaptation")) misfiled.Add("Carlo still has wet_adaptation (driving technique)");
    if (!rm.GetTriggerTypes("Jack").Contains("wet_adaptation")) misfiled.Add("Jack has no wet_adaptation");
    if (rm.GetTriggerTypes("Jack").Contains("rally_car_critical")) misfiled.Add("Jack still has rally_car_critical (the car's damage)");
    if (rm.GetTriggerTypes("Carlo").Any(t => CoachTriggerGroups.Of("Jack", t) is "corner_plan" or "corner_diag" or "corner_feedback"))
        misfiled.Add("corner coaching under Carlo");
    Check("sections: the wet driving lines are Jack's, the car's damage on a stage is Carlo's", misfiled.Count == 0, misfiled);

    var untitled = new List<string>();
    var keys = CoachTriggerGroups.AllKeys.Select(k => "ui.coach.group." + k)
        .Concat(new[] { "ui.coach.group_count", "ui.coach.group_own", "ui.coach.response_no_match", "x.search_templates" });
    foreach (var lang in new[] { "en", "nl", "de", "fr", "es", "it", "pl", "ko", "ru", "pt" })
    {
        LocalizationService.Instance.SetLanguage(lang);
        foreach (var key in keys)
            if (!LocalizationService.Instance.HasOwn(key)) untitled.Add($"{lang}: {key}");
    }
    LocalizationService.Instance.SetLanguage("en");
    Check("sections: every title, the count, the search hint in all ten languages", untitled.Count == 0, untitled);
}

// ── Max the spotter ────────────────────────────────────────────────────────────────────
// 17 October: a user wants to drive without CrewChief: "car left", "car right", "still there", "clear", three wide, accidents and
// slow cars ahead, rivals into and out of the pits by name; before every other coach, and no two coaches saying the same thing.
// RaceSpotter gets frames as the app does (20 Hz); the player drives along +z, so a car at -x is on the left (forward × other > 0,
// checked on AMS2 and LMU recordings). tools/spotter-sim runs a whole field with the latency against the truth.
Section("The spotter (Carlo since 30 October 2026; Jack, Max before)");
{
    const float V = 50f;
    // One frame: the player at z = V * now, the others given relative to the player (x across, z along, y up)
    TelemetryData SpotFrame(double now, params (string Name, float X, float Z, float Speed, float LapAhead, PitMode Pit, int Pos, float Y)[] others)
    {
        float pz = (float)(V * now);
        var parts = new List<ParticipantData>
        {
            new() { IsActive = true, Name = "Me", WorldPosition = new[] { 0f, 0f, pz }, Speed = V, CurrentLapDistance = 100, RacePosition = 4 },
        };
        foreach (var o in others)
            parts.Add(new ParticipantData
            {
                IsActive = true, Name = o.Name, WorldPosition = new[] { o.X, o.Y, pz + o.Z }, Speed = o.Speed,
                CurrentLapDistance = (100 + o.LapAhead + 4000) % 4000, PitMode = o.Pit, RacePosition = o.Pos, RaceState = RaceState.Racing,
            });
        return new TelemetryData
        {
            GameState = GameState.IngamePlaying, SessionState = SessionState.Race, RaceState = RaceState.Racing, PlayerName = "Me",
            TrackLength = 4000, LapDistance = 100, Speed = V, Position = 4, WorldPosition = new[] { 0f, 0f, pz },
            WorldVelocity = new[] { 0f, 0f, V }, Participants = parts.ToArray(),
        };
    }
    (string, float, float, float, float, PitMode, int, float) Car(string name, float x, float z, float speed = V, float y = 0, PitMode pit = PitMode.None, int pos = 6) =>
        (name, x, z, speed, 2000, pit, pos, y);
    // Run a scenario at 20 Hz: the others' places at each moment; the calls with their times
    List<(double At, string Trigger)> Run(RaceSpotter s, double from, double to, Func<double, (string, float, float, float, float, PitMode, int, float)[]> field)
    {
        var got = new List<(double, string)>();
        for (double now = from; now < to; now += 0.05)
            foreach (var c in s.Update(SpotFrame(now, field(now)), now)) got.Add((now, c.Trigger));
        return got;
    }
    string Calls(List<(double At, string Trigger)> calls) => string.Join(", ", calls.Select(c => $"{c.Trigger} {c.At:F2}"));

    // A car comes up on the left 3 m/s faster and goes by: overlap from z = -4.7 (t = 3.43 s) to z = +4.7 (t = 6.57 s).
    // Called at the overlap again, at most a frame early (23 October: the 0.35 s look-ahead of 22 October was no better in
    // Le Mans Ultimate, whose car positions jump)
    var spotter = new RaceSpotter();
    var pass = Run(spotter, 0, 10, now => new[] { Car("Visser", -3.5f, -15 + 3 * (float)now, V + 3) });
    var passTriggers = pass.Select(c => c.Trigger).Distinct().ToList();
    // "Clear" after 0.5 s of clear (RaceSpotter.ClearSettleSeconds since 23 October: at 0.1 s a car at the edge of the overlap
    // was "car left, clear, car left, clear" in LMU, "the spotter audio is broken")
    Check("spotter: a car passing on the left is 'car left' within 100 ms of the overlap, 'clear left' within 650 ms of its end",
        passTriggers.SequenceEqual(new[] { "spot_car_left", "spot_still_there", "spot_clear_left" })
        && pass[0].At is >= 3.3 and <= 3.53 && pass.Last().At is >= 6.57 and <= 7.22, new[] { Calls(pass) });

    // The mirror (28 October 2026, the owner after RaceRoom: still flickering, "two glow effects going on at the same time",
    // "I want to use the spotter glow as a mirror that shows traffic around me", "3 metres to the sides is not enough"): every
    // car is one glow, as strong as it is close, at its place round the HUD's edge (X -1 left .. 1 right, Y -1 behind .. 1 ahead)
    (float Strength, float X, float Y, int Count) MirrorFor(float x, float z)
    {
        var g = new RaceSpotter();
        g.Update(SpotFrame(0, Car("Visser", x, z)), 0);
        g.Update(SpotFrame(0.05, Car("Visser", x, z)), 0.05);
        if (g.Mirror.Count == 0) return (0, 0, 0, 0);
        var (px, py) = g.MirrorPoint(g.Mirror[0].Lon, g.Mirror[0].Lat);
        return (g.Mirror[0].Strength, px, py, g.Mirror.Count);
    }
    var touch = MirrorFor(-2.1f, 0);         // 0.2 m between the sides, alongside on the left
    var metreOff = MirrorFor(3.0f, 0);       // the next lane on the right, 1.1 m between the sides
    var twoLanes = MirrorFor(-6.5f, 0);      // two lanes out
    var nextLane5 = MirrorFor(-3.0f, -9.7f);     // the next lane on the left, 5 m between the bumpers
    var nextLane10 = MirrorFor(-3.0f, -15.3f);   // 10 m back
    var following = MirrorFor(0.2f, -9.7f);      // in your line, 5 m back
    var farBehind = MirrorFor(0.2f, -20.7f);     // in your line, 16 m back
    var tenAhead = MirrorFor(0f, 14.7f);         // in your line, 10 m ahead
    Check("mirror: red at a hand's breadth, orange a metre off, yellow 5 m back in the next lane, still seen 10 m back; "
          + "nothing two lanes out or 16 m back",
        touch is { Strength: > 0.9f, X: -1 } && MathF.Abs(touch.Y) < 0.1f && metreOff is { Strength: > 0.6f and < 0.85f, X: 1 }
        && twoLanes.Strength < 0.15f && nextLane5 is { Strength: > 0.35f and < 0.6f, Y: -1, X: < -0.3f }
        && nextLane10.Strength is > 0.08f and < 0.3f && following is { Strength: > 0.4f and < 0.65f, Y: -1 }
        && farBehind.Strength < 0.05f && tenAhead.Strength < 0.05f,
        new[] { $"touch {touch}", $"metre off {metreOff}", $"two lanes {twoLanes}", $"next lane 5 m {nextLane5}",
                $"10 m {nextLane10}", $"following {following}", $"16 m back {farBehind}", $"10 m ahead {tenAhead}" });

    // One car is one glow: diagonally behind on the left it lights one place (the corner), not the side and the bottom
    var diagonal = MirrorFor(-3.0f, -7f);
    Check("mirror: a car diagonally behind is one glow, at the bottom-left corner",
        diagonal.Count == 1 && diagonal.X < -0.8f && diagonal.Y < -0.8f, new[] { $"{diagonal}" });

    // Coming by in the next lane from 30 m back to 15 m ahead: round the edge without a jump, bottom, left side, top
    float pathStep = 0, strengthStep = 0, prevX = 0, prevY = 0, prevS = 0;
    bool sawBottom = false, sawSide = false, sawTop = false;
    for (int step = 0; step <= 450; step++)
    {
        var m = MirrorFor(-3.0f, -30f + 0.1f * step);
        if (m.Count == 0) { prevS = 0; continue; }
        if (step > 0 && prevS > 0)
        {
            pathStep = MathF.Max(pathStep, MathF.Abs(m.X - prevX) + MathF.Abs(m.Y - prevY));
            strengthStep = MathF.Max(strengthStep, MathF.Abs(m.Strength - prevS));
        }
        sawBottom |= m.Y == -1 && m.Strength > 0.1f; sawSide |= m.X == -1 && m.Strength > 0.5f; sawTop |= m.Y == 1 && m.Strength > 0.1f;
        (prevX, prevY, prevS) = (m.X, m.Y, m.Strength);
    }
    Check("mirror: a car coming by in the next lane goes round the edge without a jump: bottom, left side, top",
        pathStep < 0.15f && strengthStep < 0.05f && sawBottom && sawSide && sawTop,
        new[] { $"largest step: place {pathStep:F3}, strength {strengthStep:F3}; bottom {sawBottom}, side {sawSide}, top {sawTop}" });

    // Fast traffic from far off (26 October: "from 15 or even 100 metres ... whether it goes by on the left or the right")
    (float Strength, float X) Coming(float x, float startZ, float closing, double seconds)
    {
        var g = new RaceSpotter();
        for (double now = 0; now <= seconds + 1e-6; now += 0.05)
            g.Update(SpotFrame(now, Car("Visser", x, startZ + closing * (float)now, V + closing)), now);
        if (g.Mirror.Count == 0) return (0, 0);
        return (g.Mirror[0].Strength, g.MirrorPoint(g.Mirror[0].Lon, g.Mirror[0].Lat).X);
    }
    var hypercar = Coming(3.5f, -110f, 30, 1.5);    // the next lane on the right, 30 m/s faster, 2 s away by now
    var slowCloser = Coming(3.5f, -45f, 3, 1.0);    // the next lane, 3 m/s faster, 12 s away
    Check("mirror: fast traffic from far off glows yellow on the side it comes by; a slow closer far back does not",
        hypercar.Strength is > 0.35f and < 0.8f && hypercar.X > 0.2f && slowCloser.Strength < 0.05f,
        new[] { $"hypercar {hypercar}, slow closer {slowCloser}" });

    // 28 October 2026, the owner after RaceRoom Imola: the glow "overreacts to the relative speed, especially when there are cars
    // far in front hard braking for a corner"; and a car behind braking a little later than you for one second is no fast traffic
    var brakingAhead = Coming(0.3f, 60f, -18, 1.0);    // in your line 60 m ahead, braking 18 m/s harder than you
    (float Strength, float X) LateBraker()
    {
        var g = new RaceSpotter();
        float z = -40f;
        for (double now = 0; now <= 3.0 + 1e-6; now += 0.05)
        {
            float closing = now is >= 1.0 and < 1.6 ? 12f : 0f;    // 0.6 s closing 12 m/s, then the same pace again
            z += closing * 0.05f;
            g.Update(SpotFrame(now, Car("Visser", 0.3f, z, V + closing)), now);
            if (now >= 1.0 && now < 1.65 && g.Mirror.Count > 0 && g.Mirror[0].Strength > 0.2f) return (g.Mirror[0].Strength, 0);
        }
        return (0, 0);
    }
    var lateBraker = LateBraker();
    Check("mirror: no glow for a car far ahead braking hard, nor for a car behind that brakes a little later than you",
        brakingAhead.Strength < 0.05f && lateBraker.Strength < 0.2f, new[] { $"braking ahead {brakingAhead}, late braker {lateBraker}" });

    // The size follows the distance only (28 October: "the spotter glow needs to get bigger as the car gets closer")
    var sizer = new RaceSpotter();
    float nearDoor = sizer.MirrorNear(0.5f, 2.3f), near5 = sizer.MirrorNear(-9.7f, 3.0f), near20 = sizer.MirrorNear(-25f, 3.0f),
          near40 = sizer.MirrorNear(-45f, 3.0f);
    Check("mirror: the glow grows as the car comes closer: at the door biggest, 5 m back, 20 m back, nothing from 40 m",
        nearDoor > 0.9f && near5 > near20 && near20 > 0.02f && nearDoor > near5 && near40 == 0,
        new[] { $"door {nearDoor:F2}, 5 m {near5:F2}, 20 m {near20:F2}, 40 m {near40:F2}" });

    // The same car stays the same car (RaceRoom lists the field in race order): two cars swapping places in the list keep their
    // glow and their overlap, no second "car left"
    TelemetryData Ordered(double now, bool swapped)
    {
        float pz = (float)(V * now);
        ParticipantData Other(string id, string name, float x, float z) => new()
        {
            IsActive = true, Name = name, VehicleId = id, WorldPosition = new[] { x, 0f, pz + z }, Speed = V,
            CurrentLapDistance = 2100, RaceState = RaceState.Racing,
        };
        var me = new ParticipantData { IsActive = true, Name = "Me", WorldPosition = new[] { 0f, 0f, pz }, Speed = V, CurrentLapDistance = 100 };
        var a = Other("RR:7", "Visser", -3.0f, 0f);
        var b = Other("RR:9", "Bakker", 0f, 60f);
        var frame = SpotFrame(now);
        frame.Participants = swapped ? new[] { b, me, a } : new[] { me, a, b };
        return frame;
    }
    var keeper = new RaceSpotter();
    var keeperCalls = new List<string>();
    var keys = new HashSet<string>();
    for (double now = 0; now < 3; now += 0.05)
    {
        keeperCalls.AddRange(keeper.Update(Ordered(now, swapped: now >= 1.5 && (int)(now * 20) % 2 == 0), now).Select(c => c.Trigger));
        foreach (var m in keeper.Mirror) keys.Add(m.Key);
    }
    Check("mirror: a car keeps its glow and its overlap when the game reorders the field",
        keeperCalls.Count(c => c == "spot_car_left") == 1 && keys.SetEquals(new[] { "RR:7" }),
        keeperCalls.Append("keys " + string.Join(",", keys)));

    // Closing in at 3 m/s, then braking (6 m/s²) to stay a metre short of the overlap, in the next lane: nothing to call
    spotter = new RaceSpotter();
    float ShortZ(double now)
    {
        // at 3 m/s from -15 until -6.45, then 0.5 s of braking (0.75 m): it stops closing at -5.7
        double t0 = (15 - 6.45) / 3;
        if (now < t0) return -15 + 3 * (float)now;
        double b = Math.Min(now - t0, 0.5);
        return -6.45f + (float)(3 * b - 3 * b * b);
    }
    var shortOf = Run(spotter, 0, 8, now => new[] { Car("Visser", -3.5f, ShortZ(now), V) });
    Check("spotter: a car that closes in and stops a metre short of the overlap gets no 'car left'", shortOf.Count == 0, new[] { Calls(shortOf) });

    // Right behind you in your lane, 3 m/s faster, pulling out to the left at 2 m/s from t = 2 s: alongside across at
    // t = 2.67 s (1.33 m out, the car already overlapping lengthwise): called then
    spotter = new RaceSpotter();
    var pullOut = Run(spotter, 0, 6, now => new[] { Car("Visser", -Math.Clamp(2 * ((float)now - 2), 0, 3.5f), -12 + 3 * (float)now, V + 3) });
    Check("spotter: a car pulling out from right behind you is 'car left' as it comes alongside",
        pullOut.Count > 0 && pullOut[0].Trigger == "spot_car_left" && pullOut[0].At is >= 2.6 and <= 2.8, new[] { Calls(pullOut) });

    spotter = new RaceSpotter();
    var right = Run(spotter, 0, 10, now => new[] { Car("Visser", 3.5f, 15 - 3 * (float)now, V - 3) });
    Check("spotter: a car dropping back on the right is 'car right', then 'clear right'",
        right.Select(c => c.Trigger).Where(t => t != "spot_still_there").SequenceEqual(new[] { "spot_car_right", "spot_clear_right" }), new[] { Calls(right) });

    // Three wide: both sides at once, then the left car drops back, then the right one
    spotter = new RaceSpotter();
    var three = Run(spotter, 0, 8, now => new[]
    {
        Car("Left", -3.5f, now < 2 ? 0 : -(float)(now - 2) * 4, now < 2 ? V : V - 4),
        Car("Right", 3.5f, now < 4 ? 1 : -(float)(now - 4) * 4 + 1, now < 4 ? V : V - 4),
    });
    Check("spotter: three wide in the middle, then 'clear left' as the left one drops back, then 'clear right'",
        three.Select(c => c.Trigger).Where(t => t != "spot_still_there").SequenceEqual(new[] { "spot_three_wide_middle", "spot_clear_left", "spot_clear_right" }),
        new[] { Calls(three) });

    // Two cars on the left, a lane apart: three wide with the player on the right
    spotter = new RaceSpotter();
    var outside = Run(spotter, 0, 1, _ => new[] { Car("Inner", -2.1f, 1), Car("Outer", -4.3f, -1) });
    Check("spotter: two cars on the left side by side is 'three wide, you're on the right'",
        outside.Select(c => c.Trigger).SequenceEqual(new[] { "spot_three_wide_right" }), new[] { Calls(outside) });
    // Two cars nose to tail on the left, each half alongside: one lane, just "car left"
    spotter = new RaceSpotter();
    var noseToTail = Run(spotter, 0, 1, _ => new[] { Car("Front", -3.5f, 3), Car("Back", -3.6f, -3) });
    Check("spotter: two cars nose to tail on the left is 'car left', not three wide",
        noseToTail.Select(c => c.Trigger).SequenceEqual(new[] { "spot_car_left" }), new[] { Calls(noseToTail) });

    // Side by side for 10 s: "still there" every 3 s, at most four in a row
    spotter = new RaceSpotter();
    var still = Run(spotter, 0, 20, _ => new[] { Car("Mulder", 3.4f, 0.5f) });
    Check("spotter: alongside for 20 s is 'car right' and four 'still there' (3 s apart), no more",
        still.Count(c => c.Trigger == "spot_still_there") == RaceSpotter.MaxStillThere && still[0].Trigger == "spot_car_right"
        && still.Zip(still.Skip(1), (a, b) => b.At - a.At).All(d => d >= 2.95),
        new[] { Calls(still) });

    // A car hovering at the rear wheel, 5 cm either side of the overlap, for 10 s after it dropped back: no flicker
    spotter = new RaceSpotter();
    var hover = Run(spotter, 0, 12, now => new[] { Car("Bos", -3.5f, now < 2 ? -2 : -4.7f + 0.05f * MathF.Sin((float)now * 3)) });
    Check("spotter: a car hovering at the edge of the overlap makes no 'clear, car left, clear' (at most 2 changes in 10 s)",
        hover.Count(c => c.Trigger != "spot_still_there") <= 3, new[] { Calls(hover) });

    // Not alongside: right behind in your lane, on a bridge above, in the pit lane, or going by 30 m/s faster
    spotter = new RaceSpotter();
    var none = Run(spotter, 0, 3, now => new[]
    {
        Car("Behind", 0.3f, -4.2f), Car("Bridge", -3, 0, y: 8), Car("PitLane", 3.5f, 0, pit: PitMode.DrivingIntoPits),
        Car("Fast", -3.5f, -40 + 30 * (float)now, V + 30),
    });
    Check("spotter: nothing for a car right behind in your lane, one on a bridge, one in the pit lane, one going by 30 m/s faster",
        none.Count == 0, new[] { Calls(none) });

    // The setting: only the hazards, then no side calls
    spotter = new RaceSpotter { Enabled = RaceSpotter.Calls.Hazards };
    var off = Run(spotter, 0, 10, now => new[] { Car("Visser", -3.5f, -15 + 3 * (float)now, V + 3) });
    spotter = new RaceSpotter { Enabled = RaceSpotter.Calls.Sides };
    var noClear = Run(spotter, 0, 10, now => new[] { Car("Visser", -3.5f, -15 + 3 * (float)now, V + 3) });
    Check("spotter: with the sides off nothing is said; with 'still there and clear' off only 'car left'",
        off.Count == 0 && noClear.Select(c => c.Trigger).SequenceEqual(new[] { "spot_car_left" }), new[] { Calls(off), Calls(noClear) });

    // Hazards: the field learns what speed is usual where (a slow corner at 1000-1100 m at 15 m/s), then a car stops at 2500 m.
    // A car at the slow corner is no hazard; the stopped one is called with seconds to spare.
    spotter = new RaceSpotter();
    var hazards = new List<(double At, RaceSpotter.Call Call)>();
    float Usual(float d) => d is > 1000 and < 1100 ? 15f : 55f;
    for (double now = 0; now < 170; now += 0.05)
    {
        float me = (float)(V * now) % 4000;
        var parts = new List<ParticipantData> { new() { IsActive = true, Name = "Me", WorldPosition = new[] { 0f, 0f, 0f }, Speed = V, CurrentLapDistance = me, RacePosition = 1 } };
        for (int i = 0; i < 6; i++)
        {
            float d = (float)((i * 650 + 55 * now) % 4000);
            bool stopped = i == 3 && now > 90;
            if (stopped) d = 2500;
            parts.Add(new ParticipantData
            {
                IsActive = true, Name = "Car " + i, WorldPosition = new[] { 5000f + i * 100, 0f, 0f }, CurrentLapDistance = d,
                Speed = stopped ? 0 : Usual(d), RacePosition = i + 2, RaceState = RaceState.Racing,
            });
        }
        var t = new TelemetryData
        {
            GameState = GameState.IngamePlaying, SessionState = SessionState.Race, RaceState = RaceState.Racing, PlayerName = "Me",
            TrackLength = 4000, LapDistance = me, Speed = V, Position = 1, WorldPosition = new[] { 0f, 0f, 0f },
            WorldVelocity = new[] { 0f, 0f, V }, Participants = parts.ToArray(),
        };
        foreach (var c in spotter.Update(t, now)) hazards.Add((now, c));
    }
    var stop = hazards.FirstOrDefault(h => h.Call.Trigger == "spot_stopped_ahead");
    Check("spotter: a car at the usual speed of a slow corner is no hazard; a stopped car is called, about 7 s before you reach it",
        hazards.All(h => h.Call.Trigger == "spot_stopped_ahead") && stop.Call.Trigger != null && stop.Call.Driver == "Car 3"
        && hazards.Count == 1 && (2500 - (V * stop.At % 4000)) / V is > 5 and < 9,
        hazards.Select(h => $"{h.At:F1} {h.Call.Trigger} {h.Call.Why}"));

    // Pits: the car one place ahead goes in and comes out (called by name); one ten places back is not called; nothing in the
    // first 20 s of the race (pit-lane starters)
    spotter = new RaceSpotter();
    var pits = new List<RaceSpotter.Call>();
    for (double now = 0; now < 60; now += 0.05)
    {
        var rival = now is > 30 and < 45 ? PitMode.InPit : PitMode.None;
        var back = now is > 10 and < 50 ? PitMode.InPit : PitMode.None;
        var early = now < 15 ? PitMode.InPit : PitMode.None;
        pits.AddRange(spotter.Update(SpotFrame(now, new[]
        {
            ("Bas Hendriks", 900f, 0f, V, 600f, rival, 3, 0f), ("Wouter Bos", 950f, 0f, V, 1200f, back, 14, 0f),
            ("Sem Vos", 980f, 0f, V, 1800f, early, 5, 0f),
        }), now));
    }
    Check("spotter: the rival one place ahead is called into the pits and out, by name; a car ten places back and one at the start are not",
        pits.Select(c => $"{c.Trigger} {c.Driver}").SequenceEqual(new[] { "spot_pit_in Bas Hendriks", "spot_pit_out_ahead Bas Hendriks" }),
        pits.Select(c => $"{c.Trigger} {c.Driver} ({c.Why})"));

    // Cost: a 30-car field, every frame
    spotter = new RaceSpotter();
    var field30 = Enumerable.Range(0, 29).Select(i => Car("Car " + i, (i % 3 - 1) * 3.5f, (i / 3 - 5) * 6f)).ToArray();
    var sw = System.Diagnostics.Stopwatch.StartNew();
    for (int i = 0; i < 2000; i++) spotter.Update(SpotFrame(i * 0.05, field30), i * 0.05);
    double perFrame = sw.Elapsed.TotalMilliseconds / 2000;
    Check($"spotter: a frame with 30 cars takes {perFrame:F3} ms (well under a millisecond)", perFrame < 1.0);

    // Who says what: whoever says it first owns it, both ways
    var topics = new SpeechTopics();
    bool maxFirst = topics.TryClaim(SpeechTopics.PitIn("Bas Hendriks"), "Max", 100);
    bool fredTaken = topics.TakenByOther(SpeechTopics.PitIn("Bas Hendriks"), "Fred", 110);
    bool carloAfter = topics.TryClaim(SpeechTopics.PitIn("Bas Hendriks"), "Carlo", 130);
    bool outIsNew = topics.TryClaim(SpeechTopics.PitOut("Bas Hendriks"), "Fred", 130);
    bool later = topics.TryClaim(SpeechTopics.PitIn("Bas Hendriks"), "Carlo", 200);
    bool sameWords = topics.TryClaimText("Slow car ahead.", "Max", 300) && !topics.TryClaimText("slow car ahead", "Carlo", 305)
                     && topics.TryClaimText("Slow car ahead.", "Max", 306) && topics.TryClaimText("Slow car ahead.", "Carlo", 330);
    Check("topics: Max calls a rival in, Fred and Carlo leave it (60 s); coming out is news; the same words from two coaches only once",
        maxFirst && fredTaken && !carloAfter && outIsNew && later && sameWords);

    // The spotter's lines (Carlo's since 30 October 2026, Jack's and Max's before): every call in all ten languages, short, fixed (only the pit calls take the name)
    var rmSpot = new ResponseManager();
    var lineProblems = new List<string>();
    foreach (var lang in new[] { "en", "nl", "de", "fr", "es", "it", "pl", "ko", "ru", "pt" })
    {
        var own = rmSpot.GetTranslatedResponsesForCoach("Carlo", lang);
        foreach (var trigger in CoachingEngine.SpotterTriggers)
        {
            if (!own.TryGetValue(trigger, out var lines) || lines.Count == 0) { lineProblems.Add($"{lang}: {trigger} missing"); continue; }
            if (lang != "en" && lines.SequenceEqual(rmSpot.GetTranslatedResponsesForCoach("Carlo", "en")[trigger])) lineProblems.Add($"{lang}: {trigger} is English");
            bool named = trigger.StartsWith("spot_pit") || trigger == "spot_faster_class_behind";   // the surname; the class
            foreach (var line in lines)
            {
                if (named != line.Contains("{0}") || line.Replace("{0}", "").Contains('{')) lineProblems.Add($"{lang}: {trigger} placeholders: {line}");
                if (trigger is "spot_car_left" or "spot_car_right" or "spot_still_there" or "spot_clear_left" or "spot_clear_right" && line.Length > 22)
                    lineProblems.Add($"{lang}: {trigger} too long for a side call: {line}");
            }
        }
        if (CoachingEngine.SpotterTriggers.Any(t => CoachTriggerGroups.Of("Carlo", t) != "spotter")) lineProblems.Add("a spot_ trigger outside the Spotter section");
    }
    Check("spotter: Carlo has every call in all ten languages, translated, short, the name only in the pit calls", lineProblems.Count == 0, lineProblems);

    // The air: while a car is alongside nothing from the queue sounds but Max; after it, the rest
    var tts = new TtsService();
    var heard = new List<string>();
    tts.OnSpeak += (_, text) => { lock (heard) heard.Add(text); };
    var cts = new CancellationTokenSource();
    typeof(TtsService).GetField("_cts", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(tts, cts);
    _ = (Task)typeof(TtsService).GetMethod("ProcessSpeechQueue", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(tts, null)!;
    tts.SpotterHold = true;
    tts.Speak("Fred about a pass", "Fred");
    tts.SpeakUrgent("Yellow flag", "Carlo");
    tts.SpeakSpotter("Car left.", "Carlo", replaceWaiting: true);
    tts.SpeakSpotter("Three wide, you're in the middle.", "Carlo", replaceWaiting: true);
    Thread.Sleep(900);
    List<string> during;
    lock (heard) during = heard.ToList();
    tts.SpotterHold = false;
    Thread.Sleep(5500);
    List<string> after;
    lock (heard) after = heard.ToList();
    cts.Cancel();
    Check("spotter: alongside only Max sounds (his newest call replaces the one waiting); after it the flag first, then Fred",
        during.SequenceEqual(new[] { "Three wide, you're in the middle." })
        && after.SequenceEqual(new[] { "Three wide, you're in the middle.", "Yellow flag", "Fred about a pass" }),
        during.Select(d => "during: " + d).Concat(after.Select(a => "after: " + a)));
}

// ── Corner passes to the server ────────────────────────────────────────────────────────
// 17 October: the corner detection's passes were saved since March and never sent, so the server's corner benchmarks had
// nothing to read. The sync sends them now (CornerPassUpload): sessions on the server only, in batches, at most a set number
// a round, a refused session not offered again, a failed batch sent again the next sync.
Section("Corner passes to the server");
{
    string dir = Path.Combine(Path.GetTempPath(), "pitcrew-loctest-corners-" + Guid.NewGuid().ToString("N"));
    var store = new LocalTelemetryStore();
    store.Initialize(dir);
    int Session(int passes)
    {
        int id = store.StartSession("Spa", "GT3", "Race", trackLength: 7000, gameName: "Automobilista 2");
        for (int i = 0; i < passes; i++)
            store.SaveCornerPass(new CornerPassData { LapNumber = 1 + i / 20, CornerNumber = 1 + i % 20, EntrySpeed = 60, MinSpeed = 30 });
        store.EndSession();
        return id;
    }
    int a = Session(1200), b = Session(10), c = Session(30), d = Session(5);
    store.MarkSessionSynced(a, 100);
    store.MarkSessionSynced(b, 101);
    store.StoreServerSessionId(c, 102);          // on the server, telemetry not finished: not yet
    // d is not on the server at all
    var sent = new List<(int Server, int Count, int FirstLap)>();
    var answer = new Dictionary<int, PitCrewApiClient.CornerUpload> { [101] = PitCrewApiClient.CornerUpload.Refused };
    bool fail = false;
    Task<PitCrewApiClient.CornerUpload> Send(int server, IReadOnlyList<CornerPassData> passes)
    {
        if (fail) return Task.FromResult(PitCrewApiClient.CornerUpload.Failed);
        sent.Add((server, passes.Count, passes[0].LapNumber));
        return Task.FromResult(answer.GetValueOrDefault(server, PitCrewApiClient.CornerUpload.Sent));
    }
    var log = new List<string>();

    // a round of two batches: the first 1000 of session a
    var first = CornerPassUpload.RunAsync(store, Send, 2, log.Add).Result;
    // the server is away: nothing is marked
    fail = true;
    var down = CornerPassUpload.RunAsync(store, Send, 20, log.Add).Result;
    fail = false;
    // the rest: 200 of a, b refused (marked, not offered again), nothing of c or d
    var rest = CornerPassUpload.RunAsync(store, Send, 20, log.Add).Result;
    var again = CornerPassUpload.RunAsync(store, Send, 20, log.Add).Result;
    var got = sent.Select(s => $"{s.Server}:{s.Count}@{s.FirstLap}").ToList();
    Check("corner passes: in batches of 500 in the order driven, at most the batches a round, a failed batch sent again, a refused session not offered again, a session not (fully) on the server left alone",
        first == (1000, 2) && down.Passes == 0 && rest == (200, 2) && again == (0, 0)
        && got.SequenceEqual(new[] { "100:500@1", "100:500@26", "100:200@51", "101:10@1" })
        && store.GetSessionsWithUnsyncedCornerPasses().Count == 0
        && store.GetUnsyncedCornerPasses(c, 100).Count == 30 && store.GetUnsyncedCornerPasses(d, 100).Count == 5,
        got.Append($"first {first}, down {down}, rest {rest}, again {again}").Concat(log));
    store.Dispose();
    LocalTelemetryStore.ReleaseFileHandles();
    try { Directory.Delete(dir, true); } catch (IOException) { }
}

// ── The coaches' reports from the local data, and the two watches ─────────────────────────
// 17 October: the offline coaching (written in March) is wired in: the dashboard's coach tabs give the coach's report on a
// session the server has nothing on, instead of "log in for advice". Nobody had seen its output, and it was wrong in units:
// speeds in m/s called km/h, kPa called bar, ride height in cm multiplied as if metres, fuel shares called litres, Dutch
// wheel labels in every language. And two lines that were never spoken now have a judge: Carlo on bottoming lap after lap,
// Jack on lock-ups and offs in the rain.
Section("Coach reports from the local data");
{
    string dir = Path.Combine(Path.GetTempPath(), "pitcrew-loctest-offline-" + Guid.NewGuid().ToString("N"));
    var store = new LocalTelemetryStore();
    store.Initialize(dir);
    int sid = store.StartSession("Spa", "GT3", "Race", trackLength: 7000, gameName: "Automobilista 2");
    for (int lap = 0; lap < 4; lap++)
    {
        for (int i = 0; i < 300; i++)
            store.SaveTelemetry(new TelemetryRecord
            {
                Lap = lap, LapDistance = i * 23.3f, LapTime = i * 0.4f, Speed = i % 30 == 0 ? 50f : 40f, Throttle = 0.9f, Brake = i % 10 == 0 ? 0.6f : 0f,
                TyreTemp = new[] { 85f, 85f, 85f, 85f }, TyreTempLeft = new[] { 84f, 84f, 84f, 84f }, TyreTempCenter = new[] { 85f, 85f, 85f, 85f },
                TyreTempRight = new[] { 86f, 86f, 86f, 86f }, TyrePressure = new[] { 180f, 180f, 182f, 182f }, RideHeight = new[] { 5f, 5f, 6f, 6f },
                BrakeTemp = new[] { 400f, 400f, 380f, 380f }, TyreWear = new[] { 0.01f, 0.01f, 0.01f, 0.01f }, FuelLevel = 0.5f - lap * 0.02f,
            });
        store.SaveLapTime(lap + 1, 120f + lap * 0.2f, 40f, 40f, 40f, true);
    }
    store.EndSession();
    LocalizationService.Instance.SetLanguage("en");
    var coaching = new OfflineCoachingService(store, new AiChatService());
    var carlo = coaching.ReportAsync(sid, "Carlo", useAi: false).Result.Text;
    var fred = coaching.ReportAsync(sid, "Fred", useAi: false).Result.Text;
    var problems = new List<string>();
    if (!carlo.Contains("Max speed: 180 km/h")) problems.Add("Carlo's top speed is not 180 km/h (50 m/s)");
    if (!carlo.Contains("1.8 bar")) problems.Add("Carlo's pressure is not 1.8 bar (180 kPa)");
    if (!carlo.Contains("FL 50.0mm")) problems.Add("Carlo's ride height is not 50 mm (5 cm)");
    if (carlo.Contains("VL:") || carlo.Contains("AL:")) problems.Add("Dutch wheel labels in English");
    if (!fred.Contains("180 km/h")) problems.Add("Fred's top speed is not 180 km/h");
    LocalizationService.Instance.SetLanguage("nl");
    var carloNl = coaching.ReportAsync(sid, "Carlo", useAi: false).Result.Text;
    if (!carloNl.Contains("LV:") || !carloNl.Contains("1,8 bar")) problems.Add("the Dutch report has no Dutch wheel labels or decimal comma");
    LocalizationService.Instance.SetLanguage("en");
    bool firstTime = coaching.RecordSessionRatings(sid), secondTime = coaching.RecordSessionRatings(sid);
    var history = new LocalRatingCalculator(store).GetRatingHistory();
    if (!firstTime || secondTime || history.Count(h => h.SessionId == sid) != 1) problems.Add($"ratings: first {firstTime}, again {secondTime}, history {history.Count}");
    if (coaching.KnowledgeTopics != 4) problems.Add($"knowledge files loaded: {coaching.KnowledgeTopics} of 4 (built into the app)");
    Check("offline reports: km/h, bar and mm as they should be, wheel labels in the language, the coaches' knowledge built in, a session's ratings counted once",
        problems.Count == 0, problems.Append(carlo.Length > 600 ? carlo[..600] : carlo));
    store.Dispose();
    LocalTelemetryStore.ReleaseFileHandles();
    try { Directory.Delete(dir, true); } catch (IOException) { }

    // Bottoming: two laps in a row with 5 % of the frames at speed below 5 mm; a kerb now and then is no bottoming
    TelemetryData Frame(int lap, int i, float rideHeight, float rain = 0, float brake = 0, float[]? rps = null) => new()
    {
        LapsCompleted = lap, LapDistance = i * 20, Speed = 50, Brake = brake, RainDensity = rain,
        RideHeight = new[] { rideHeight, 5f, 5f, 5f }, TyreRPS = rps ?? new[] { 150f, 150f, 150f, 150f },
        Terrain = new uint[4], LocalVelocity = new[] { 0f, 0f, -50f },
    };
    int SaidAtLap(Func<int, int, TelemetryData> lapFrame, Func<TelemetryData, bool> watch)
    {
        for (int lap = 0; lap < 6; lap++)
            for (int i = 0; i < 200; i++)
                if (watch(lapFrame(lap, i))) return lap + 1;
        return 0;
    }
    var bottoming = new BottomingWatch();
    int bottomed = SaidAtLap((lap, i) => Frame(lap, i, lap >= 1 && i % 20 == 0 ? 0.2f : 4.5f), bottoming.Update);
    bottoming.Reset();
    int kerbs = SaidAtLap((lap, i) => Frame(lap, i, i == 7 ? 0f : 4.5f), bottoming.Update);
    bottoming.Reset();
    int oneLap = SaidAtLap((lap, i) => Frame(lap, i, lap == 1 && i % 10 == 0 ? 0.2f : 4.5f), bottoming.Update);
    Check("bottoming: Carlo after two laps in a row at 5 % below 5 mm (at lap 4), not for a kerb a lap, not for one bad lap",
        bottomed == 4 && kerbs == 0 && oneLap == 0, new[] { $"bottomed {bottomed}, kerbs {kerbs}, one lap {oneLap}" });

    // Wet: four lock-ups a lap in the rain, two laps; the same in the dry is nothing; one long lock-up is one, not thirty
    float[] locked = { 10f, 150f, 150f, 150f };
    var wet = new WetAdaptationWatch();
    int rain = SaidAtLap((lap, i) => Frame(lap, i, 4.5f, 0.4f, i % 50 < 5 ? 0.9f : 0f, i % 50 < 5 && lap >= 1 ? locked : null), wet.Update);
    wet.Reset();
    int dry = SaidAtLap((lap, i) => Frame(lap, i, 4.5f, 0f, i % 50 < 5 ? 0.9f : 0f, i % 50 < 5 ? locked : null), wet.Update);
    wet.Reset();
    int longLock = SaidAtLap((lap, i) => Frame(lap, i, 4.5f, 0.4f, i < 60 ? 0.9f : 0f, i < 60 ? locked : null), wet.Update);
    Check("wet: Jack after two laps with four lock-ups in the rain (at lap 4), nothing in the dry, one long lock-up is one",
        rain == 4 && dry == 0 && longLock == 0, new[] { $"rain {rain}, dry {dry}, long lock-up {longLock}" });

    // Hypercar front lock-ups (LMU, no ABS): two a lap on warm fronts, two laps; a GT3, AMS2's road Hypercars, cold fronts,
    // all four wheels locking or one long lock-up a lap is nothing. The game's rear bias 0.44 is 56 % front.
    float[] frontLocked = { 20f, 150f, 150f, 150f }, allLocked = { 20f, 20f, 20f, 20f };
    TelemetryData HyperFrame(int lap, int i, float[] lockedWheels, bool twiceALap = true, float frontC = 85f, float migration = -1f)
    {
        bool braking = twiceALap ? i % 100 < 5 : i < 60;
        var f = Frame(lap, i, 4.5f, 0f, braking ? 0.9f : 0f, braking && lap >= 1 ? lockedWheels : null);
        f.TyreTemp = new[] { frontC, frontC, 85f, 85f };
        f.BrakeBias = 0.44f;
        f.BrakeMigration = migration;
        return f;
    }
    float lastMigration = 0;
    int HyperSaid(string game, string carClass, Func<int, int, TelemetryData> lapFrame, out float frontBias)
    {
        var watch = new HypercarLockupWatch();
        watch.Reset(game, carClass);
        int at = SaidAtLap(lapFrame, watch.Update);
        frontBias = watch.FrontBiasPercent;
        lastMigration = watch.Migration;
        return at;
    }
    int hyperFronts = HyperSaid("Le Mans Ultimate", "Hypercar", (lap, i) => HyperFrame(lap, i, frontLocked), out float bias);
    float unknownMigration = lastMigration;
    int withMigration = HyperSaid("Le Mans Ultimate", "Hypercar", (lap, i) => HyperFrame(lap, i, frontLocked, migration: 1.5f), out _);
    float migration = lastMigration;
    int gt3 = HyperSaid("Le Mans Ultimate", "GT3", (lap, i) => HyperFrame(lap, i, frontLocked), out _);
    int ams2 = HyperSaid("Automobilista 2", "Hypercars", (lap, i) => HyperFrame(lap, i, frontLocked), out _);
    int cold = HyperSaid("Le Mans Ultimate", "Hypercar", (lap, i) => HyperFrame(lap, i, frontLocked, frontC: 55f), out _);
    int allFour = HyperSaid("Le Mans Ultimate", "Hypercar", (lap, i) => HyperFrame(lap, i, allLocked), out _);
    int oneLong = HyperSaid("Le Mans Ultimate", "Hypercar", (lap, i) => HyperFrame(lap, i, frontLocked, twiceALap: false), out _);
    Check("hypercar: Carlo after two laps with two front lock-ups (at lap 4, 56 % front, the migration when there is one), not for a GT3, AMS2's road Hypercars, cold fronts, all four locked or one long lock-up a lap",
        hyperFronts == 4 && MathF.Abs(bias - 56f) < 0.01f && unknownMigration < 0 && withMigration == 4 && migration == 1.5f && gt3 == 0 && ams2 == 0 && cold == 0 && allFour == 0 && oneLong == 0,
        new[] { $"hypercar {hyperFronts} ({bias:F1} %, migration {unknownMigration}; with migration {withMigration}, {migration}), GT3 {gt3}, AMS2 {ams2}, cold {cold}, all four {allFour}, one long {oneLong}" });

    // Battery full (LMU hybrids): four braking zones a lap on a full battery, two laps; a car without a hybrid, a battery
    // at 80 %, another game, one full lap or a full battery in only two of the four zones is nothing.
    TelemetryData HybridFrame(int lap, int i, float charge, int motor = 2, int fullZones = 4, int motorMap = -1)
    {
        var f = Frame(lap, i, 4.5f, 0f, i % 50 < 5 ? 0.9f : 0f);
        f.ElectricMotorState = motor;
        f.MotorMap = motorMap;
        f.BatteryCharge = i / 50 < fullZones ? charge : 0.5f;
        return f;
    }
    int lastMotorMap = 0;
    int BatterySaid(string game, Func<int, int, TelemetryData> lapFrame, out int full, out int zones)
    {
        var watch = new BatteryFullWatch();
        watch.Reset(game);
        int at = SaidAtLap(lapFrame, watch.Update);
        (full, zones) = (watch.LastLapFullZones, watch.LastLapZones);
        lastMotorMap = watch.MotorMap;
        return at;
    }
    int hybrid = BatterySaid("Le Mans Ultimate", (lap, i) => HybridFrame(lap, i, lap >= 1 ? 0.99f : 0.5f), out int fullZones, out int zones);
    int unknownMap = lastMotorMap;
    int withMap = BatterySaid("Le Mans Ultimate", (lap, i) => HybridFrame(lap, i, lap >= 1 ? 0.99f : 0.5f, motorMap: 3), out _, out _);
    int motorMap = lastMotorMap;
    int noHybrid = BatterySaid("Le Mans Ultimate", (lap, i) => HybridFrame(lap, i, 0.99f, motor: 0), out _, out _);
    int eighty = BatterySaid("Le Mans Ultimate", (lap, i) => HybridFrame(lap, i, 0.8f), out _, out _);
    int otherGame = BatterySaid("Automobilista 2", (lap, i) => HybridFrame(lap, i, 0.99f), out _, out _);
    int oneFull = BatterySaid("Le Mans Ultimate", (lap, i) => HybridFrame(lap, i, lap == 1 ? 0.99f : 0.5f), out _, out _);
    int twoOfFour = BatterySaid("Le Mans Ultimate", (lap, i) => HybridFrame(lap, i, 0.99f, fullZones: 2), out _, out _);
    Check("battery: Carlo after two laps braking on a full battery (at lap 4, 4 of 4 zones, the motor map when known), not without a hybrid, at 80 %, in another game, for one lap or two zones of four",
        hybrid == 4 && fullZones == 4 && zones == 4 && unknownMap == -1 && withMap == 4 && motorMap == 3 && noHybrid == 0 && eighty == 0 && otherGame == 0 && oneFull == 0 && twoOfFour == 0,
        new[] { $"hybrid {hybrid} ({fullZones}/{zones}, motor map {unknownMap}; with map {withMap}, {motorMap}), no hybrid {noHybrid}, 80 % {eighty}, other game {otherGame}, one lap {oneFull}, two of four {twoOfFour}" });
}

// ── Display name ───────────────────────────────────────────────────────────────────────
// 15 October: "they should also be able to choose a name that is shown online and spoken by the coaches". Fred and Ed say
// the chosen name, in full and as written, where they would say the game's driver name; other drivers keep theirs.
Section("Display name");
{
    var commentary = new RaceCommentary(new ResponseManager(), System.Reflection.DispatchProxy.Create<RaceCommentary.IAir, QuietAir>());
    var flags = BindingFlags.NonPublic | BindingFlags.Instance;
    typeof(RaceCommentary).GetField("_player", flags)!.SetValue(commentary, "André de Jong");
    var name = typeof(RaceCommentary).GetMethod("Name", flags, new[] { typeof(string) })!;
    string Say(string who) => (string)name.Invoke(commentary, new object[] { who })!;
    var said = new List<string>();
    string before = Say("André de Jong");
    commentary.PlayerSpokenName = "The Flying Dutchman";
    string chosen = Say("André de Jong"), again = Say("andré de jong"), other = Say("Max Verstappen");
    commentary.PlayerSpokenName = "";
    string cleared = Say("André de Jong");
    if (before != "André de Jong") said.Add($"before: {before}");
    if (chosen != "The Flying Dutchman" || again != "The Flying Dutchman") said.Add($"chosen: {chosen} / {again}");
    if (other is not ("Verstappen" or "Max Verstappen")) said.Add($"other driver: {other}");
    if (cleared is not ("de Jong" or "André de Jong")) said.Add($"cleared: {cleared}");
    Check("display name: Fred and Ed say the chosen name for the player, the game's names for the others", said.Count == 0, said);
}

// ── Voice chat ─────────────────────────────────────────────────────────────────────────
// Bug report BR-00001 (27 September 2026), "audio chat not working". Besides the proxy that refused the WebSocket, the ICE list from
// the server (Cloudflare TURN) has "urls" as a list; reading it as one string threw, the list was lost, and the peers had no STUN or
// TURN at all, so two drivers on different home networks could never have heard each other.
Section("Voice chat");
{
    var cloudflare = JsonDocument.Parse("""
        [{"urls":["stun:stun.cloudflare.com:3478","turn:turn.cloudflare.com:3478?transport=udp","turn:turn.cloudflare.com:3478?transport=tcp",
                  "turns:turn.cloudflare.com:5349?transport=tcp"],"username":"u","credential":"c"}]
        """).RootElement;
    var parsed = PitCrewApiClient.ParseIceServers(cloudflare);
    Check("Cloudflare's list of URLs gives one ICE server per URL, each with the credentials",
        parsed.Count == 4 && parsed.All(x => x.username == "u" && x.credential == "c"), parsed.Select(x => x.urls));
    var fallback = JsonDocument.Parse("""[{"urls":"stun:stun.l.google.com:19302"},{"urls":"stun:stun1.l.google.com:19302"}]""").RootElement;
    Check("the server's own fallback (one URL as a string) still works", PitCrewApiClient.ParseIceServers(fallback).Count == 2);
    var junk = JsonDocument.Parse("""[{"urls":42},{"nourls":1},"x",{"urls":["", "not a url"]}]""").RootElement;
    Check("anything else is skipped, not thrown", PitCrewApiClient.ParseIceServers(junk).Count == 0);
}

// ── Recording: only live driving ────────────────────────────────────────────────────────
// The recorder took every frame outside the main menu: pause, menus, replays, another car, a frozen feed repeated thousands of
// times; a replay could finish laps (at double speed a lap twice as fast). What all drivers send is what the coaches learn from.
Section("Recording: only live driving");
{
    var clean = new FakeLapGame();
    clean.StartTimer();
    clean.Run(305);
    Check("three clean laps at normal speed: all saved, valid, 100 s each, sectors that add up",
        clean.Completed.Count == 3 && clean.Completed.All(l => l.NotDriven == null && l.Valid && MathF.Abs(l.Time - 100f) < 0.2f
            && l.S1 is { } a && l.S2 is { } b && l.S3 is { } c && MathF.Abs(a + b + c - l.Time) < 0.01f),
        clean.Completed.Select(l => l.ToString()));
    Check("every frame of it recorded, no jumps", clean.Recorded == clean.Frames && clean.Jumps == 0,
        new[] { $"{clean.Recorded} of {clean.Frames}, {clean.Jumps} jumps" });

    var fast = new FakeLapGame();
    fast.StartTimer();
    fast.Run(52, rate: 2f);   // the game says "playing" but runs at double speed: a replay the game does not report
    Check("a lap at double speed is refused even when the game says it is playing",
        fast.Completed.Count == 1 && fast.Completed[0].NotDriven != null, fast.Completed.Select(l => l.ToString()));

    var replay = new FakeLapGame();
    replay.StartTimer();
    replay.Run(40);
    replay.State = GameState.IngameReplay;   // the session stands still, the replay runs laps of its own at double speed
    replay.Run(120, rate: 2f);
    replay.State = GameState.IngamePlaying;
    replay.Run(62);
    Check("nothing of a replay is recorded or becomes a lap; the live lap afterwards is saved",
        replay.Completed.Count == 1 && replay.Completed[0].NotDriven == null && replay.RecordedDuring(GameState.IngameReplay) == 0,
        replay.Completed.Select(l => l.ToString()).Append($"recorded in the replay: {replay.RecordedDuring(GameState.IngameReplay)}"));

    var other = new FakeLapGame { OtherCar = true };
    other.StartTimer();
    other.Run(105);
    Check("another car on screen: nothing recorded, no lap", other.Recorded == 0 && other.Completed.Count == 0);

    var paused = new FakeLapGame();
    paused.StartTimer();
    paused.Run(30);
    paused.State = GameState.IngamePaused;
    paused.Run(45);
    paused.State = GameState.IngamePlaying;
    paused.Run(72);
    Check("a pause in the middle of a lap: the pause is not recorded, the lap is saved",
        paused.Completed.Count == 1 && paused.Completed[0].NotDriven == null && paused.RecordedDuring(GameState.IngamePaused) == 0,
        paused.Completed.Select(l => l.ToString()));

    var frozen = new FakeLapGame();
    frozen.StartTimer();
    frozen.Run(30);
    frozen.Frozen = true;      // "playing", but one frame over and over (loading, the grid before the start)
    frozen.Run(60);
    frozen.Frozen = false;
    frozen.Run(72);
    Check("a frozen feed: the repeated frames are left out, the lap is saved",
        frozen.Frames - frozen.Recorded == 1200 && frozen.Completed.Count == 1 && frozen.Completed[0].NotDriven == null,
        new[] { $"{frozen.Frames - frozen.Recorded} frames left out" }.Concat(frozen.Completed.Select(l => l.ToString())));

    var jump = new FakeLapGame();
    jump.StartTimer();
    jump.Run(30);
    jump.Jump(1500f);          // a reset or a fly-by moves the car 1.5 km at once
    jump.Run(80);
    Check("a car that jumps 1.5 km: that lap is not saved", jump.Jumps > 0 && jump.Completed.Count == 1 && jump.Completed[0].NotDriven != null,
        jump.Completed.Select(l => l.ToString()));

    var cut = new FakeLapGame();
    cut.StartTimer();
    cut.Run(50);
    cut.Invalid = true;        // a track cut halfway; the game keeps the flag to the line and clears it for the next lap
    cut.Run(55);
    Check("a lap the game invalidated is saved as invalid", cut.Completed.Count == 1 && !cut.Completed[0].Valid,
        cut.Completed.Select(l => l.ToString()));
    cut.Run(100);
    Check("... and the lap after it as valid", cut.Completed.Count == 2 && cut.Completed[1].Valid);

    var lmu = new FakeLapGame { EarlyTimerReset = true };
    lmu.StartTimer();
    lmu.Run(50);
    lmu.Invalid = true;
    lmu.Run(155);
    Check("LMU, whose timer restarts a few frames before the lap count: laps saved, the cut one invalid",
        lmu.Completed.Count == 2 && lmu.Completed.All(l => l.NotDriven == null) && !lmu.Completed[0].Valid && lmu.Completed[1].Valid,
        lmu.Completed.Select(l => l.ToString()));

    var start = new FakeLapGame();
    start.Run(20, rate: 0f);   // on the grid, timer stopped
    start.Invalid = true;      // AMS2 flags the lap at the green while the car is still behind the line...
    start.StartTimer();
    start.Run(4);
    start.Invalid = false;     // ...and clears it once the car crosses
    start.Run(98);
    Check("race start: the flag AMS2 raises behind the line does not make lap 1 invalid",
        start.Completed.Count == 1 && start.Completed[0].Valid && start.Completed[0].NotDriven == null,
        start.Completed.Select(l => l.ToString()));

    var garage = new FakeLapGame();
    garage.StartTimer();
    garage.Run(60);
    garage.Invalid = true;     // into the pit lane: AMS2 stops the timer and flags the lap
    garage.StopTimer();
    garage.Run(10);
    garage.State = GameState.IngameInMenuTimeTicking;   // in the garage
    garage.Run(30, rate: 0f);
    garage.State = GameState.IngamePlaying;
    garage.Invalid = false;
    garage.TimerStartsAtLine = true;
    garage.Run(140);           // the out-lap to the line (timer stopped), then a flying lap
    Check("a garage visit in practice: the flying lap after it is saved, valid, 100 s",
        garage.Completed.Count == 1 && garage.Completed[0].Valid && garage.Completed[0].NotDriven == null
        && MathF.Abs(garage.Completed[0].Time - 100f) < 0.2f, garage.Completed.Select(l => l.ToString()));
}

// ── Lap numbers after a restart ──────────────────────────────────────────────────────────
// 17 October: 132 sessions on the server had a lap number twice, 111 because the game's counter went back inside one
// recording (a race restarted, AMS2's return to the garage): the lap traces and corner data of two laps were mixed.
Section("Recording: lap numbers after a restart");
{
    var numbers = new LapNumbering();
    var telemetry = new List<int>();   // telemetry.lap per frame
    var lapTimes = new List<int>();    // lap_times.lap_number per completed lap
    int lastGame = -1;
    void Drive(params int[] gameLaps)
    {
        foreach (int lap in gameLaps)
        {
            numbers.Frame(lap);
            if (lastGame >= 0 && lap == lastGame + 1) lapTimes.Add(numbers.Stored(lap));
            telemetry.Add(numbers.Stored(lap));
            lastGame = lap;
        }
    }
    Drive(0, 1, 2, 3);
    Check("without a restart the game's numbers are stored", telemetry.SequenceEqual(new[] { 0, 1, 2, 3 }) && lapTimes.SequenceEqual(new[] { 1, 2, 3 }),
        telemetry.Select(x => x.ToString()));
    Drive(0, 1, 2, 0, 0, 1, 2, 3);     // a restart, and another one before a lap was done
    Check("after restarts every lap time has its own number, going up", lapTimes.SequenceEqual(lapTimes.Distinct().OrderBy(x => x)) && lapTimes.Count == 8,
        lapTimes.Select(x => x.ToString()));
    Check("a lap time keeps the number after its telemetry (lap_times = telemetry.lap + 1)",
        lapTimes.All(n => telemetry.Contains(n - 1)), lapTimes.Where(n => !telemetry.Contains(n - 1)).Select(x => x.ToString()));
    Check("telemetry before and after a restart never shares a number",
        telemetry.Take(4).Intersect(telemetry.Skip(4)).Count() == 0 && telemetry.Zip(telemetry.Skip(1)).All(p => p.Second >= p.First),
        telemetry.Select(x => x.ToString()));
    Check("the restarts are counted", numbers.Restarts == 2, new[] { numbers.Restarts.ToString() });
    numbers.Reset();
    numbers.Frame(0);
    Check("a new recording starts from the game's numbers again", numbers.Stored(0) == 0 && numbers.Stored(5) == 5 && numbers.Restarts == 0);
}

// ── Driver names as said ─────────────────────────────────────────────────────────────────
// 15 October, races on the PitCrew AMS2 server: every AI driver was "Name (AI)", and Jack said "Stay close to (AI)".
Section("Driver names as said");
{
    Check("the game's AI marker is left out", DriverNames.Clean("Pete Townsend (AI)") == "Pete Townsend"
        && DriverNames.Clean(" Bia Figueiredo [AI] ") == "Bia Figueiredo" && DriverNames.Clean("Max Verstappen") == "Max Verstappen",
        new[] { DriverNames.Clean("Pete Townsend (AI)"), DriverNames.Clean(" Bia Figueiredo [AI] ") });
    Check("the surname of an AI driver is the surname, not the marker", DriverNames.Surname("Pete Townsend (AI)") == "Townsend"
        && DriverNames.Surname("Jacco Molenaar (AI)") == "Molenaar", new[] { DriverNames.Surname("Pete Townsend (AI)") });
    Check("names with a particle and one-word names stay as they were", DriverNames.Surname("André de Jong") == "de Jong"
        && DriverNames.Surname("Dre0ne") == "Dre0ne" && DriverNames.Clean("(AI)") == "(AI)" && DriverNames.Clean(null) == "");
}

// ── Corner names on the right corners ────────────────────────────────────────────────────
// 17 October, the saved corner maps: generic lists fitted at a wrong offset put Pouhon on La Source (LMU Spa), Curva Biassono
// on Monza's first chicane, and the GP circuit's Mercedes Arena on the Nordschleife.
Section("Corner names on the right corners");
{
    var (lmuSpa, lmuExact) = CornerNameCatalog.For("Le Mans Ultimate", "Circuit de Spa-Francorchamps", "");
    Check("LMU Spa: names placed by hand, La Source first and the Bus Stop last", lmuExact
        && lmuSpa[0].Name == "La Source" && lmuSpa[^1].Name == "Bus Stop", lmuSpa.Select(n => $"{n.Name} {n.StartM}"));
    var (monza, monzaExact) = CornerNameCatalog.For("Automobilista 2", "Monza", "Monza_2005");
    Check("AMS2 Monza: Prima Variante, Curva Grande, Seconda Variante in that order, and the Parabolica",
        monzaExact && monza.Select(n => n.Name).Distinct().SequenceEqual(new[] { "Prima Variante", "Curva Grande", "Seconda Variante",
            "Lesmo 1", "Lesmo 2", "Ascari", "Parabolica" }), monza.Select(n => n.Name));
    var (ns, _) = CornerNameCatalog.For("Automobilista 2", "Nurburgring_2020", "Nordschleife_2025_24hr");
    Check("the Nordschleife 24h layout: only names its corner map leaves no doubt about, none of the GP circuit's",
        ns.Count is > 0 and < 12 && ns.Any(n => n.Name == "Karussell") && !ns.Any(n => n.Name is "Mercedes Arena" or "Veedol Chicane"),
        ns.Select(n => n.Name));
    var (gp, gpExact) = CornerNameCatalog.For("Automobilista 2", "Nurburgring_2025", "Nurb_GP_2025");
    Check("the Nürburgring GP keeps its own names", gpExact && gp.Any(n => n.Name == "Mercedes-Arena"));
}

// ── Telemetry that cannot be written as JSON ─────────────────────────────────────────────
// 17 October: one player's 39 sessions reached the server with their laps and no telemetry. An infinity in a stored frame
// makes the JSON serializer throw, and the batch then fails at every sync; a stored number that is not finite is read as 0.
Section("Telemetry that cannot be written as JSON");
{
    string dir = Path.Combine(Path.GetTempPath(), "pitcrew-loctest-inf-" + Guid.NewGuid().ToString("N"));
    var store = new LocalTelemetryStore();
    store.Initialize(dir);
    int sid = store.StartSession("Spa", "GT3", "Race", trackLength: 7000, gameName: "Automobilista 2");
    store.SaveTelemetry(new TelemetryRecord { Lap = 1, LapDistance = 100, Speed = float.PositiveInfinity, Rpm = float.NegativeInfinity,
                                              FuelLevel = float.NaN, Throttle = 0.5f });
    store.SaveTelemetry(new TelemetryRecord { Lap = 1, LapDistance = 120, Speed = 50, Rpm = 7000, Throttle = 1f });
    var batch = store.GetUnsyncedTelemetry(sid, 100);
    string? error = null;
    try { System.Text.Json.JsonSerializer.Serialize(batch); } catch (Exception ex) { error = ex.Message; }
    Check("a frame with an infinity or NaN still goes into a batch that can be sent", batch.Count == 2 && error == null
        && float.IsFinite(batch[0].Speed) && float.IsFinite(batch[0].Rpm) && batch[1].Speed == 50,
        new[] { $"{batch.Count} records, speed {batch.FirstOrDefault()?.Speed}, error {error ?? "none"}" });
    store.EndSession();
    store.Dispose();
    try { Directory.Delete(dir, true); } catch { }
}

// ── Session times to the server ──────────────────────────────────────────────────────────
// 17 October: the server only knew when a session arrived (with sync off, days later); the sync sends when it was driven.
Section("Session times to the server");
{
    Check("the local round-trip time goes as UTC ISO", PitCrewApiClient.IsoUtc("2026-10-15T15:18:49.6939744Z") == "2026-10-15T15:18:49.693Z",
        new[] { PitCrewApiClient.IsoUtc("2026-10-15T15:18:49.6939744Z") ?? "null" });
    Check("an offset is turned into UTC, a time without a zone taken as UTC",
        PitCrewApiClient.IsoUtc("2026-10-15T17:18:49+02:00") == "2026-10-15T15:18:49.000Z"
        && PitCrewApiClient.IsoUtc("2026-10-15 15:18:49") == "2026-10-15T15:18:49.000Z");
    Check("nothing usable: nothing sent", PitCrewApiClient.IsoUtc(null) == null && PitCrewApiClient.IsoUtc("") == null && PitCrewApiClient.IsoUtc("soon") == null);
}

// ── Sebring, 18 October: own spins, Max's flags, faster cars behind, the quiet spells ───────────
// The owner's laps at Sebring: two spins on the run-off at turn 16 with AMS2's crash state at none, and Carlo called the yellow
// for them ("Yellow, yellow. Careful, no passing") while Jack and Fred said nothing. The flags go to Max now, only for a yellow
// that is someone else's; Max also calls a faster car coming from behind; Fred and Ed fill a quiet race with the track's history,
// its lap records and banter.
Section("Sebring 18 October: own spins, Max's flags, faster cars");
{
    TelemetryData Own(float speed, float slipDeg, FlagColour flag = FlagColour.None, int gear = 3) => new()
    {
        GameState = GameState.IngamePlaying, SessionState = SessionState.Race, RaceState = RaceState.Racing,
        Speed = speed, Gear = gear, HighestFlag = flag, Terrain = new uint[4], LapDistance = 4300,
        // AMS2 axes: +z backwards, +x left
        LocalVelocity = new[] { speed * MathF.Sin(slipDeg * MathF.PI / 180), 0f, -speed * MathF.Cos(slipDeg * MathF.PI / 180) },
    };
    var aw = new RaceAwareness();
    var got = new List<RaceAwareness.Call>();
    double now = 0;
    for (; now < 5; now += 0.05) got.AddRange(aw.Update(Own(50, 2), now, _ => null, race: true));
    // sideways at 70° for a second (the game says nothing), then backwards, then the game shows the yellow while he stands
    for (; now < 6; now += 0.05) got.AddRange(aw.Update(Own(20, 70), now, _ => null, race: true));
    for (; now < 7; now += 0.05) got.AddRange(aw.Update(Own(6, 175), now, _ => null, race: true));
    for (; now < 12; now += 0.05) got.AddRange(aw.Update(Own(1, 0, FlagColour.Yellow), now, _ => null, race: true));
    for (; now < 20; now += 0.05) got.AddRange(aw.Update(Own(40, 2), now, _ => null, race: true));
    Check("own spin: found from the slip when the game says nothing; Jack and Fred call it, nobody calls the yellow it caused",
        got.Any(c => c.Coach == "Jack" && c.Trigger == "aw_spin") && got.Any(c => c.Coach == "Fred" && c.Trigger == "spin")
        && !got.Any(c => c.Trigger.StartsWith("aw_flag")), got.Select(c => $"{c.Coach} {c.Trigger} ({c.Why})"));

    // Long after: a yellow for someone else is the spotter's (Carlo's; Jack's, Max's before), and the green after it
    got.Clear();
    for (; now < 40; now += 0.05) got.AddRange(aw.Update(Own(50, 2), now, _ => null, race: true));
    for (; now < 45; now += 0.05) got.AddRange(aw.Update(Own(50, 2, FlagColour.DoubleYellow), now, _ => null, race: true));
    for (; now < 50; now += 0.05) got.AddRange(aw.Update(Own(50, 2, FlagColour.Green), now, _ => null, race: true));
    Check("someone else's yellow and the green after it are called by the spotter",
        got.Select(c => $"{c.Coach} {c.Trigger}").SequenceEqual(new[] { "Carlo aw_flag_double_yellow", "Carlo aw_flag_green" }),
        got.Select(c => $"{c.Coach} {c.Trigger}"));

    // Stopped on the track (stalled, stuck): a yellow then is his own too
    var stop = new RaceAwareness();
    got.Clear();
    now = 0;
    for (; now < 5; now += 0.05) got.AddRange(stop.Update(Own(50, 0), now, _ => null, race: true));
    for (; now < 8; now += 0.05) got.AddRange(stop.Update(Own(0.5f, 0, FlagColour.Yellow), now, _ => null, race: true));
    Check("stopped on the track: the yellow is his own, not called", !got.Any(c => c.Trigger.StartsWith("aw_flag")),
        got.Select(c => $"{c.Coach} {c.Trigger}"));

    // Not a spin: a drift car at 70°, reversing on purpose, a slow kart in a hairpin
    var drift = new RaceAwareness { DriftCar = true };
    got.Clear();
    for (now = 0; now < 3; now += 0.05) got.AddRange(drift.Update(Own(20, 70), now, _ => null, race: true));
    bool reversing = RaceAwareness.IsSpinning(Own(4, 180, gear: -1));
    bool slowKart = RaceAwareness.IsSpinning(Own(4, 70));
    Check("no spin: a drift car sideways, reversing in reverse gear, a few km/h at any angle",
        !got.Any(c => c.Trigger == "aw_spin") && !reversing && !slowKart);

    var rmFlags = new ResponseManager();
    var flagLines = new List<string>();
    foreach (var lang in new[] { "en", "nl", "de", "fr", "es", "it", "pl", "ko", "ru", "pt" })
    {
        var carlo = rmFlags.GetTranslatedResponsesForCoach("Carlo", lang);   // the spotter's since 30 October (Jack's, Max's before)
        var jack = rmFlags.GetTranslatedResponsesForCoach("Jack", lang);
        foreach (var t in new[] { "aw_flag_yellow", "aw_flag_double_yellow", "aw_flag_green", "aw_flag_blue", "aw_flag_slow_car", "aw_flag_red", "aw_fcy", "aw_fcy_last_lap", "aw_fcy_resume" })
        {
            if (!carlo.TryGetValue(t, out var l) || l.Count == 0) flagLines.Add($"{lang}: the spotter (Carlo) has no {t}");
            if (jack.ContainsKey(t)) flagLines.Add($"{lang}: Jack still has {t}");
        }
        foreach (var t in new[] { "aw_track_limits", "aw_penalty_drive_through", "aw_flag_black" })
            if (!carlo.ContainsKey(t)) flagLines.Add($"{lang}: Carlo lost {t}");
    }
    Check("the flags are the spotter's (Carlo's) lines in all ten languages; warnings and penalties stay Carlo's", flagLines.Count == 0, flagLines);

    // Faster car behind: the player at 50 m/s; an LMDh 2.5 s back gaining 10 m/s, a GT3 of the same pace 1 s back
    TelemetryData Field(double t, float lmdhGap, float gt3Gap)
    {
        float track = 4000, me = (float)(100 + 50 * t) % track;
        ParticipantData Car(string name, string cls, float gap, float speed) => new()
        {
            IsActive = true, Name = name, CarClass = cls, RaceState = RaceState.Racing, RacePosition = 3, Speed = speed,
            CurrentLapDistance = ((me - gap) % track + track) % track, LapsCompleted = 0, WorldPosition = new[] { 0f, 0f, (float)(100 + 50 * t) - gap },
        };
        return new TelemetryData
        {
            GameState = GameState.IngamePlaying, SessionState = SessionState.Race, RaceState = RaceState.Racing, PlayerName = "Me",
            TrackLength = track, LapDistance = me, Speed = 50, Position = 4, CarClass = "GT3", WorldPosition = new[] { 0f, 0f, (float)(100 + 50 * t) },
            WorldVelocity = new[] { 0f, 0f, 50f },
            Participants = new[]
            {
                new ParticipantData { IsActive = true, Name = "Me", CarClass = "GT3", RaceState = RaceState.Racing, RacePosition = 4, Speed = 50,
                                      CurrentLapDistance = me, WorldPosition = new[] { 0f, 0f, (float)(100 + 50 * t) } },
                Car("Proto", "LMDh", lmdhGap, 60), Car("Same", "GT3", gt3Gap, 50),
            },
        };
    }
    var sp = new RaceSpotter();
    var behind = new List<RaceSpotter.Call>();
    for (double t = 0; t < 60; t += 0.05)
    {
        // the LMDh holds 400 m back for 40 s (the start quiet), then closes at 10 m/s from 125 m
        float lmdh = t < 40 ? 400 : MathF.Max(15, 125 - 10 * (float)(t - 40));
        behind.AddRange(sp.Update(Field(t, lmdh, 50), t).Where(c => c.Kind == RaceSpotter.Kind.Behind));
    }
    // 22 October: after an off of your own every car behind gains on you, and Max called them "faster" (the owner, and 42 of
    // 174 calls of 18-21 October). Practice (any car may be called), a 3 km lap at 50 m/s: on lap 3 you go over the grass
    // (down to 20 m/s for 4 s, back up at 5 m/s²); a GT3 of your pace 2 s behind comes up on you, an LMDh 15% quicker 3 s back
    // goes by while you recover (the sides take it, no "faster car" then), another LMDh comes from far back later.
    {
        const float Lap = 3000;
        double me = 0, gt3 = -100, proto = -1500, proto2 = -1125, mySpeed = 50;
        var offSp = new RaceSpotter();
        var offCalls = new List<RaceSpotter.Call>();
        ParticipantData Other(string name, string cls, double d, float speed) => new()
        {
            IsActive = true, Name = name, CarClass = cls, RaceState = RaceState.Racing, Speed = speed,
            CurrentLapDistance = (float)(((d % Lap) + Lap) % Lap), LapsCompleted = (int)Math.Floor(d / Lap), WorldPosition = new[] { 0f, 0f, (float)d },
        };
        for (double t = 0; t < 200; t += 0.05)
        {
            double off = t - 130;
            mySpeed = off < 0 ? 50 : off < 1 ? 50 - 30 * off : off < 5 ? 20 : Math.Min(50, 20 + 5 * (off - 5));
            me += mySpeed * 0.05; gt3 += 50 * 0.05; proto += 57.5 * 0.05; proto2 += 57.5 * 0.05;
            var frame = new TelemetryData
            {
                GameState = GameState.IngamePlaying, SessionState = SessionState.Practice, RaceState = RaceState.Racing, PlayerName = "Me",
                TrackLength = Lap, LapDistance = (float)(me % Lap), LapsCompleted = (int)(me / Lap), Speed = (float)mySpeed, CarClass = "GT3",
                WorldPosition = new[] { 0f, 0f, (float)me }, WorldVelocity = new[] { 0f, 0f, (float)mySpeed },
                Participants = new[]
                {
                    new ParticipantData { IsActive = true, Name = "Me", CarClass = "GT3", RaceState = RaceState.Racing, Speed = (float)mySpeed,
                                          CurrentLapDistance = (float)(me % Lap), WorldPosition = new[] { 0f, 0f, (float)me } },
                    Other("Same", "GT3", gt3, 50), Other("Proto", "LMDh", proto, 57.5f), Other("Near", "LMDh", proto2, 57.5f),
                },
            };
            offCalls.AddRange(offSp.Update(frame, t).Where(c => c.Kind == RaceSpotter.Kind.Behind));
        }
        Check("faster car behind: after your own off a car of your pace is not 'faster', nothing while you recover; a faster LMDh later is called, by its class",
            !offCalls.Any(c => c.Why.StartsWith("Same")) && !offCalls.Any(c => c.Since is >= 130 and <= 145)
            && offCalls.Any(c => c.Why.StartsWith("Proto") && c.Trigger == "spot_faster_class_behind" && c.Since > 145),
            offCalls.Select(c => $"{c.Trigger} {c.Driver} ({c.Why})"));
    }
    Check("faster car behind: the other class closing fast is called once, by its class; a car of the same pace behind is not",
        behind.Count == 1 && behind[0].Trigger == "spot_faster_class_behind" && behind[0].Driver == "LMDh",
        behind.Select(c => $"{c.Trigger} {c.Driver} ({c.Why})"));

    // The quiet spells: history for every circuit with a guide, in all ten languages
    var historyProblems = new List<string>();
    foreach (var (id, facts) in TrackHistory.All())
    {
        if (facts.Count == 0) historyProblems.Add($"{id}: no facts");
        foreach (var f in facts)
            foreach (var lang in new[] { "en", "nl", "de", "fr", "es", "it", "pl", "ko", "ru", "pt" })
                if (!f.TryGetValue(lang, out var text) || string.IsNullOrWhiteSpace(text) || text.Contains('{'))
                    historyProblems.Add($"{id}/{lang}: missing or bad");
    }
    foreach (var (track, lang) in new[] { ("Sebring", "en"), ("Kansai", "de"), ("Spa-Francorchamps", "ko"), ("Jacarepagua", "pt"), ("Buenos Aires", "es") })
        if (TrackHistory.Facts(track, null, lang).Count == 0) historyProblems.Add($"{track} in {lang}: none found");
    if (TrackHistory.Facts("Speedland", null, "en").Count != 0) historyProblems.Add("Speedland (made up) got facts");
    Check("track history: every circuit has facts in all ten languages; found by the game's name", historyProblems.Count == 0, historyProblems);

    var rmQuiet = new ResponseManager();
    var quietProblems = new List<string>();
    var quietTriggers = new[] { ("Fred", "history_fact"), ("Fred", "history_fact_ed"), ("Fred", "record_track"), ("Fred", "record_track_field"),
        ("Fred", "record_car_ed"), ("Fred", "record_same_ed") }
        .Concat(new[] { "banter_rhythm", "banter_mirrors", "banter_coffee", "banter_track", "banter_strategy", "banter_lapping", "banter_cockpit", "banter_crowd" }
            .SelectMany(b => new[] { ("Fred", b), ("Fred", b + "_ed") }));
    foreach (var lang in new[] { "en", "nl", "de", "fr", "es", "it", "pl", "ko", "ru", "pt" })
        foreach (var (coach, trigger) in quietTriggers)
            if (!rmQuiet.GetTranslatedResponsesForCoach(coach, lang).TryGetValue(trigger, out var l) || l.Count == 0)
                quietProblems.Add($"{lang}: {coach} {trigger} missing");
    Check("quiet spells: Fred's history, record and banter lines (with what Ed used to answer) in all ten languages", quietProblems.Count == 0, quietProblems);
}

// ── The PitCrew server's AI drivers into AMS2's custom AI files ───────────────────────────
// 18 October: "add these AI drivers to the online races". The server only fills the grid with AI; the names and skills come
// from UserData\CustomAIDrivers\<class>.xml, which the app writes from the admin page's list. Never someone else's file.
Section("Server AI drivers: custom AI files");
{
    string dir = Path.Combine(Path.GetTempPath(), "pitcrew-serverai-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    File.WriteAllText(Path.Combine(dir, "KartGX390.xml"), "<custom_ai_drivers><driver livery_name=\"x\"><name>Champ</name></driver></custom_ai_drivers>");
    File.WriteAllText(Path.Combine(dir, "GT4.xml"), "<!-- " + ServerAiFiles.Marker + " --><custom_ai_drivers/>");
    var skills = new Dictionary<string, double> { ["race_skill"] = 0.91, ["aggression"] = 0.4, ["unknown"] = 3 };
    var classes = new Dictionary<string, List<ServerAiFiles.Entry>>
    {
        ["GT3_Gen2"] = new() { new("Lars van der Berg", "NLD", "Porsche 992 GT3 R #12", skills), new("Émile Durand", "FRA", "BMW M4 GT3 #5", skills) },
        ["KartGX390"] = new() { new("Server Kart", "NLD", "Kart #1", skills) },
        ["../evil"] = new() { new("x", "", "y", skills) },
    };
    var r1 = ServerAiFiles.Write(dir, classes);
    var r2 = ServerAiFiles.Write(dir, classes);
    var drivers = XmlImporter.Import(Path.Combine(dir, "GT3_Gen2.xml"));
    string kart = File.ReadAllText(Path.Combine(dir, "KartGX390.xml"));
    Check("server AI: the class file is written in AMS2's format and reads back (names, liveries, skills)",
        drivers.Count == 2 && drivers[0].Name == "Lars van der Berg" && drivers[0].LiveryName == "Porsche 992 GT3 R #12"
        && Math.Abs(drivers[0].RaceSkill - 0.91f) < 0.001 && drivers[1].Name == "Émile Durand"
        && !File.ReadAllText(Path.Combine(dir, "GT3_Gen2.xml")).Contains("unknown"),
        new[] { string.Join(", ", drivers.Select(d => $"{d.Name}/{d.LiveryName}/{d.RaceSkill}")) });
    Check("server AI: a file it did not write is kept, its own for a class that left is removed, nothing outside the folder",
        r1.KeptOwn.Contains("KartGX390") && kart.Contains("Champ") && r1.Removed.Contains("GT4") && !File.Exists(Path.Combine(dir, "GT4.xml"))
        && !r1.Written.Contains("../evil") && !File.Exists(Path.Combine(Path.GetDirectoryName(dir)!, "evil.xml")),
        new[] { $"written [{string.Join(",", r1.Written)}] kept [{string.Join(",", r1.KeptOwn)}] removed [{string.Join(",", r1.Removed)}]" });
    Check("server AI: written again only when it changed", r2.Written.Count == 0 && r2.Unchanged.Contains("GT3_Gen2"));
    try { Directory.Delete(dir, true); } catch { }
}

// ── Review 21 October: a locked database, the offline report, the safety rating ─────────────────────────────────────────
// Bug report #6 (19 October, 0.8.5): "database is locked" from SaveTelemetry reached the crash handler, an error box on top of
// the game. The review of all players' laps: the offline report counted kerbs as off track and every AMS2 off as a crash, the
// rating gave the games that report neither a perfect score, consistency counted out-laps and pit laps, crashes per hour
// was always 0 and fuel per lap was divided by the valid laps only.
Section("Review 21 October: locked database, offline report, safety rating");
{
    string dir = Path.Combine(Path.GetTempPath(), "pitcrew-loctest-review-" + Guid.NewGuid().ToString("N"));
    var store = new LocalTelemetryStore();
    store.Initialize(dir);
    var dbLog = new List<string>();
    store.WriteLog = dbLog.Add;
    int sid = store.StartSession("Cascais", "Mercedes 190E", "Practice", trackLength: 4000, gameName: "Automobilista 2");
    store.SaveTelemetry(new TelemetryRecord { Lap = 0, LapDistance = 1, Speed = 30 });
    Exception? thrown = null;
    long lockedMs;
    using (var locker = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(dir, "telemetry.db")}"))
    {
        locker.Open();
        using (var begin = locker.CreateCommand()) { begin.CommandText = "BEGIN IMMEDIATE"; begin.ExecuteNonQuery(); }
        var watch = System.Diagnostics.Stopwatch.StartNew();
        try { for (int i = 0; i < 50; i++) store.SaveTelemetry(new TelemetryRecord { Lap = 0, LapDistance = 10 + i, Speed = 30 }); }
        catch (Exception ex) { thrown = ex; }
        lockedMs = watch.ElapsedMilliseconds;
        using (var end = locker.CreateCommand()) { end.CommandText = "COMMIT"; end.ExecuteNonQuery(); }
    }
    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    Check("a locked database: SaveTelemetry does not throw and the 50 saves take about a second, not 30 per row",
        thrown == null && lockedMs < 3000, new[] { $"{thrown?.GetType().Name}: {thrown?.Message}", $"{lockedMs} ms" });
    store.EndSession();
    long rows, ordered;
    using (var conn = store.CreateReadConnection())
    {
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*), SUM(CASE WHEN lap_distance = 10 + (id - (SELECT MIN(id) FROM telemetry WHERE session_id = @s) - 1) THEN 1 ELSE 0 END) FROM telemetry WHERE session_id = @s";
        cmd.Parameters.AddWithValue("@s", sid);
        using var r = cmd.ExecuteReader();
        r.Read();
        rows = r.GetInt64(0);
        ordered = r.IsDBNull(1) ? 0 : r.GetInt64(1);
    }
    Check("once the lock is free the held rows are saved, in their order, and the log says so",
        rows == 51 && ordered == 50 && dbLog.Any(l => l.StartsWith("database locked")) && dbLog.Any(l => l.Contains("held rows saved")),
        dbLog.Append($"rows {rows}, in order {ordered}"));

    // An AMS2 session: kerbs and painted concrete all lap, one real off with crash state 1, one spin, an out-lap and a refuel
    int s2 = store.StartSession("Interlagos", "GT3", "Practice", trackLength: 4000, gameName: "Automobilista 2");
    uint[] kerbs = { 40, 40, 0, 0 }, paint = { 48, 3, 48, 3 }, grass = { 7, 7, 7, 40 }, road = { 0, 0, 0, 0 };
    float fuel = 0.5f;
    for (int lap = 0; lap < 5; lap++)
    {
        if (lap == 3) fuel = 0.9f;                                   // a refuel: no consumption
        for (int i = 0; i < 200; i++)
        {
            bool off = lap == 2 && i >= 100 && i < 130;
            bool spin = lap == 4 && i >= 50 && i < 60;
            fuel -= 0.0001f;
            store.SaveTelemetry(new TelemetryRecord
            {
                Lap = lap, LapDistance = i * 20f, LapTime = i * 0.46f, Speed = 40f, Throttle = 0.8f, FuelLevel = fuel,
                Terrain = off ? grass : i % 3 == 0 ? kerbs : i % 3 == 1 ? paint : road,
                CrashState = off ? 1 : spin ? 3 : 0,
            });
        }
    }
    float[] times = { 101.0f, 92.0f, 92.2f, 92.1f, 91.9f };      // the first is the out-lap, valid for the game
    for (int lap = 0; lap < 5; lap++) store.SaveLapTime(lap + 1, times[lap], null, null, null, true);
    store.EndSession();
    var a = new PostSessionAnalyzer(store).AnalyzeSession(s2);
    var sm = a.SafetyMetrics!;
    var problems = new List<string>();
    if (!sm.SurfaceKnown) problems.Add("AMS2 surface not known");
    if (sm.OffTrackEvents != 1) problems.Add($"offs {sm.OffTrackEvents} (one: kerbs and paint are the track)");
    if (MathF.Abs(sm.OffTrackPct - 3.0f) > 0.05f) problems.Add($"off-track {sm.OffTrackPct:F2} % (30 of 1000 frames)");
    if (sm.CrashCount != 1) problems.Add($"crashes {sm.CrashCount} (one spin; crash state 1 is the off)");
    if (!(sm.CrashesPerHour > 0)) problems.Add($"crashes per hour {sm.CrashesPerHour} (was always 0)");
    if (a.ConsistencyLaps != 4 || a.LapTimeMAD > 0.11f) problems.Add($"consistency over {a.ConsistencyLaps} laps, MAD {a.LapTimeMAD:F3} (the out-lap left out)");
    if (float.IsNaN(a.LapTimeTrendSeconds) || a.TrendDeteriorating) problems.Add($"trend {a.LapTimeTrendSeconds:F2} s");
    float burned = 1000 * 0.0001f;
    if (a.FuelAnalysis == null || MathF.Abs(a.FuelAnalysis.FuelPerLap - burned / 5) > 0.002f)
        problems.Add($"fuel per lap {a.FuelAnalysis?.FuelPerLap:F4}, expected {burned / 5:F4} (refuel left out, every lap counted)");
    Check("offline report: kerbs are no off, an off is no crash, the out-lap is not consistency, fuel over every lap", problems.Count == 0, problems);

    // A game that reports neither: unknown, not perfect; the rating is fair across games
    int s3 = store.StartSession("Monza", "GT3", "Practice", trackLength: 5800, gameName: "Le Mans Ultimate");
    for (int i = 0; i < 300; i++) store.SaveTelemetry(new TelemetryRecord { Lap = 0, LapDistance = i * 19f, LapTime = i * 0.36f, Speed = 50f, Throttle = 1f });
    store.SaveLapTime(1, 108f, null, null, null, true);
    store.SaveLapTime(2, 109f, null, null, null, false);
    store.EndSession();
    var lmu = new PostSessionAnalyzer(store).AnalyzeSession(s3);
    var calc = new LocalRatingCalculator(store);
    float lmuRating = calc.CalculateSessionSafetyRating(lmu), ams2Rating = calc.CalculateSessionSafetyRating(a);
    Check("a game without surface data: offs and crashes unknown, the rating judges the valid laps (one of two) instead of a free 5",
        lmu.SafetyMetrics?.SurfaceKnown == false && lmuRating < 4.5f && lmuRating > 3.0f, new[] { $"LMU {lmuRating}, AMS2 {ams2Rating}" });

    // Carlo's fuel: the lap count goes back without a refuel (a restart): measuring goes on from there
    var fm = new PitCrewSharp.Core.FuelModel();
    fm.Update(50f, 0, 0f);
    foreach (var (litres, lap) in new[] { (48f, 1), (46f, 2), (44f, 3), (43.5f, 0), (40.5f, 1), (37.5f, 2) })
        fm.Update(litres, lap, 100f);
    Check("fuel: after a restart without a refuel the laps are measured again (3 l a lap after it, 2 before)",
        MathF.Abs(fm.LitresPerLap - 7f / 3f) < 0.01f, new[] { $"{fm.LitresPerLap:F3} l a lap" });
    store.Dispose();
    LocalTelemetryStore.ReleaseFileHandles();
    try { Directory.Delete(dir, true); } catch (IOException) { }
}

// ── Night of 21 October: Carlo's fuel in a multiclass race ─────────────────────────────────────────────────────────────────
// Laguna Seca, 21 October: a GT3 (95 s laps) in a 30-minute race led by an LMDh (80 s). Carlo counted the leader's laps minus
// the laps the GT3 was down at that moment, and the prototypes kept lapping it: "3.5 litres short", "new plan, box in lap 24",
// then "we make the end, 3.5 litres to spare". The race ends when the LMDh takes the flag (lap 24 at 1920 s), the GT3 is then on
// its 21st lap: 21 laps at 2.1 litres, 47.5 litres in the tank is enough.
Section("Night 21 October: fuel in a multiclass race");
{
    const float trackLength = 3602f, mineLap = 95f, leaderLap = 80f, perLap = 2.1f;
    var s = new EngineerSample { Session = EngineerSession.Race, TrackLength = trackLength, FuelCapacity = 120, InCar = true, RaceStarted = true, Speed = 40f };
    var said = new List<(int Lap, string Key)>();
    var engineer = new RaceEngineer(new TestEngineerOutput(said, () => s.LapInProgress));
    engineer.SetPlan(new RacePlan { LengthKind = RaceLength.Minutes, Minutes = 30, RefuellingAllowed = true, Source = "test" });
    engineer.StartSession("Automobilista 2", "Laguna_Seca", "Porsche 911 GT3 R", "GT3", EngineerSession.Race);
    for (float t = 0; t <= 1990f; t += 0.5f)
    {
        float mine = t / mineLap, lead = 0.3f + t / leaderLap;
        s.Time = t;
        s.LapsCompleted = (int)mine;
        s.LapDistance = (mine - (int)mine) * trackLength;
        s.LastLapTime = s.LapsCompleted > 0 ? mineLap : 0f;
        s.FuelLitres = 47.5f - mine * perLap;
        s.SessionTimeRemaining = MathF.Max(0f, 1800f - t);
        s.Position = 17;
        s.Cars.Clear();
        s.Cars.Add(new EngineerCar("Player", 17, s.LapsCompleted, s.LapDistance, false, true, "GT3"));
        s.Cars.Add(new EngineerCar("Leader", 1, (int)lead, (lead - (int)lead) * trackLength, false, false, "LMDh"));
        engineer.Update(s);
    }
    var fuelTalk = said.Where(x => x.Key is "ce_plan_changed_stop" or "ce_fuel_skip_stop" or "ce_fuel_save" or "ce_box_now" or "ce_fuel_critical")
                       .Select(x => $"lap {x.Lap}: {x.Key}").ToList();
    Check("a GT3 in an LMDh-led timed race: its own laps are counted, no stop and no saving for fuel it has", fuelTalk.Count == 0,
        fuelTalk.Concat(said.Where(x => x.Key.StartsWith("ce_plan")).Select(x => $"lap {x.Lap}: {x.Key}")));
}

// ── Night of 21 October: the coaches' memory of earlier sessions ─────────────────────────────────────────────────────────────
// The owner: "let the coaches have memory of previous sessions". From what every session keeps (lap times, where the car went
// off, the spins) and a note at the end (the place in the class, Carlo's last setup step).
Section("Night 21 October: memory of earlier sessions");
{
    var mmap = new TrackCornerMap { TrackLength = 3000 };
    mmap.Turns.Add(new TrackTurn { Number = 1, SegmentStart = 400, Start = 500, Apex = 550, End = 600, Braked = true, Kind = TurnKind.Slow, AngleDeg = 90, MinSpeedKph = 100 });
    mmap.Turns.Add(new TrackTurn { Number = 2, SegmentStart = 610, Start = 640, Apex = 670, End = 700, Braked = true, Kind = TurnKind.Slow, AngleDeg = 60, MinSpeedKph = 110 });
    mmap.Turns.Add(new TrackTurn { Number = 3, SegmentStart = 2400, Start = 2500, Apex = 2550, End = 2600, Braked = true, Kind = TurnKind.Slow, AngleDeg = 90, MinSpeedKph = 100 });
    var where = new List<string>();
    int? T(float d) => SessionRecall.TurnFor(mmap, d)?.Number;
    if (T(560) != 1) where.Add($"560 m (in turn 1): {T(560)}");
    if (T(620) != 1) where.Add($"620 m (out of turn 1, 20 m before turn 2): {T(620)}");
    if (T(680) != 2) where.Add($"680 m (in turn 2): {T(680)}");
    if (T(2470) != 3) where.Add($"2470 m (30 m before turn 3): {T(2470)}");
    if (T(1500) != null) where.Add($"1500 m (between corners): {T(1500)}");
    Check("memory: an off belongs to the corner it happened in, the exit of one corner not to the next", where.Count == 0, where);

    SessionMemory M(int id, string car, float best, bool wet = false, string type = "Practice", float[]? offs = null, int? finish = null,
        string? cls = null, string? setup = null) =>
        new() { SessionId = id, Car = car, BestLap = best, Wet = wet, SessionType = type, Laps = 10, OffDistances = offs ?? Array.Empty<float>(),
                FinishRank = finish, ClassName = cls, SetupStep = setup };
    var recall = new SessionRecall(new[]
    {
        M(9, "GT3 A", 100.0f, offs: new[] { 560f, 620f, 2550f }),
        M(8, "GT3 A", 100.5f, type: "Race", finish: 4, cls: "GT3"),
        M(7, "GT3 A", 101.0f),
        M(6, "GT3 A", 98.0f, wet: true),
        M(5, "LMP3 B", 95.0f),
    }, "GT3 A");
    var facts = new List<string>();
    if (MathF.Abs(recall.BestSameCar - 100.0f) > 0.001f) facts.Add($"best with this car in the dry {recall.BestSameCar} (the wet 98 and the other car's 95 do not count)");
    if (recall.ImprovingSessions != 3) facts.Add($"improving sessions {recall.ImprovingSessions}, expected 3 (101.0, 100.5, 100.0)");
    if (recall.TroubleTurn(mmap) is not { Turn.Number: 1, Count: 2 }) facts.Add($"trouble turn {recall.TroubleTurn(mmap)?.Turn.Number}x{recall.TroubleTurn(mmap)?.Count}");
    if (recall.LastRace?.FinishRank != 4) facts.Add("last race P4 not found");
    if (recall.FirstVisit || recall.NewCar || !new SessionRecall(Array.Empty<SessionMemory>(), "X").FirstVisit
        || !new SessionRecall(new[] { M(1, "Other", 90) }, "X").NewCar) facts.Add("first visit / new car wrong");
    Check("memory: the best and the progress compare like with like, the corner that caught you out last time", facts.Count == 0, facts);

    // From the database: a practice with one off at 650 m and a spin, a race with the note of its end
    string mdir = Path.Combine(Path.GetTempPath(), "pitcrew-loctest-memory-" + Guid.NewGuid().ToString("N"));
    var mstore = new LocalTelemetryStore();
    mstore.Initialize(mdir);
    int p1 = mstore.StartSession("Spa", "GT3 A", "Practice", trackLength: 3000, gameName: "Automobilista 2");
    uint[] road4 = { 0, 0, 0, 0 }, grass3 = { 7, 7, 7, 10 };
    for (int i = 0; i < 400; i++)
    {
        bool off = i >= 100 && i < 130, spin = i >= 300 && i < 320;
        mstore.SaveTelemetry(new TelemetryRecord { Lap = 0, LapDistance = 500 + i * 5, Speed = 40, Terrain = off ? grass3 : road4, CrashState = spin ? 3 : 0 });
    }
    mstore.SaveLapTime(1, 101.5f, null, null, null, true);
    mstore.SaveLapTime(2, 100.2f, null, null, null, true);
    mstore.EndSession();
    int r1 = mstore.StartSession("Spa", "GT3 A", "Race", trackLength: 3000, gameName: "Automobilista 2");
    mstore.SaveTelemetry(new TelemetryRecord { Lap = 0, LapDistance = 10, Speed = 40 });
    mstore.SaveLapTime(1, 102f, null, null, null, true);
    mstore.SaveCoachNote(r1, 4, 7, 12, "GT3", CoachingEngine.FormatSetupStep(new SetupChange(SetupParam.AntiRollBar, Axle.Rear, Adjust.Down, Symptom.ExitOversteer, 0, 1)));
    mstore.EndSession();
    var mems = mstore.GetSessionMemories("Automobilista 2", "Spa", "", 0);
    var read = new List<string>();
    if (mems.Count != 2 || mems[0].SessionId != r1 || mems[1].SessionId != p1) read.Add($"sessions {string.Join(",", mems.Select(m => m.SessionId))}");
    else
    {
        var race = mems[0]; var practice = mems[1];
        if (race.FinishRank != 4 || race.GridRank != 7 || race.FieldSize != 12 || race.ClassName != "GT3") read.Add($"race note {race.FinishRank}/{race.GridRank}/{race.FieldSize}/{race.ClassName}");
        if (CoachingEngine.ParseSetupStep(race.SetupStep ?? "") is not { Param: SetupParam.AntiRollBar, Axle: Axle.Rear, Direction: Adjust.Down }) read.Add($"setup step '{race.SetupStep}'");
        if (practice.OffDistances.Count != 1 || MathF.Abs(practice.OffDistances[0] - 1000) > 6) read.Add($"offs [{string.Join(",", practice.OffDistances)}], expected one at 1000 m");
        if (practice.Spins != 1) read.Add($"spins {practice.Spins}");
        if (MathF.Abs(practice.BestLap - 100.2f) > 0.001f || practice.Laps != 2) read.Add($"best {practice.BestLap}, laps {practice.Laps}");
    }
    if (mstore.GetSessionMemories("Automobilista 2", "Spa", "", r1).Select(m => m.SessionId).SequenceEqual(new[] { p1 }) == false) read.Add("before the race: only the practice");
    Check("memory: read from the database, with the offs and spins from the telemetry and the note of the race's end", read.Count == 0, read);
    mstore.Dispose();
    LocalTelemetryStore.ReleaseFileHandles();
    try { Directory.Delete(mdir, true); } catch (IOException) { }

    // Jack: the line he picks, and a lap that beats every earlier session said once
    var memOut = new TestCoachOutput();
    var memCoach = new CornerCoach(memOut);
    memCoach.StartSession(3000, mmap, CoachMode.Technique);
    memCoach.Recall = recall;
    memCoach.OnLapTime(99.8f, true, true);
    bool first = memCoach.LastLapBeatMemory;
    memCoach.OnLapTime(99.5f, true, true);
    bool second = memCoach.LastLapBeatMemory;
    var picks = new List<string>();
    var lines = new List<(string Name, SessionRecall R, int? Pref, string Expect)>
    {
        ("trouble corner", recall, 3, "mem_trouble_turn"),
        ("focus from last time", new SessionRecall(new[] { M(9, "GT3 A", 100f), M(8, "GT3 A", 99f) }, "GT3 A"), 3, "mem_focus_again"),
        ("best to beat", new SessionRecall(new[] { M(9, "GT3 A", 100f), M(8, "GT3 A", 99f) }, "GT3 A"), null, "mem_last_best"),
        ("new car", new SessionRecall(new[] { M(9, "Other", 100f) }, "GT3 A"), null, "mem_new_car"),
        ("first visit", new SessionRecall(Array.Empty<SessionMemory>(), "GT3 A"), null, "mem_first_visit"),
        ("known from another game", new SessionRecall(Array.Empty<SessionMemory>(), "GT3 A")
            { OtherGames = new[] { new SessionMemory { SessionId = 3, Game = "Automobilista 2", Car = "Other", Laps = 12, BestLap = 101f } } },
            null, "mem_known_other_game"),
    };
    foreach (var (name, r, pref, expect) in lines)
    {
        var o = new TestCoachOutput();
        var c = new CornerCoach(o);
        c.StartSession(3000, mmap, CoachMode.Technique);
        c.PreferredTurn = pref;
        c.Recall = r;
        if (!o.Logs.Any(l => l.StartsWith("memory: " + expect))) picks.Add($"{name}: {o.Logs.FirstOrDefault(l => l.StartsWith("memory")) ?? "nothing"}");
    }
    var raceOutM = new TestCoachOutput();
    var raceCoachM = new CornerCoach(raceOutM);
    raceCoachM.StartSession(3000, mmap, CoachMode.Race);
    raceCoachM.Recall = recall;
    if (raceOutM.Logs.Any(l => l.StartsWith("memory"))) picks.Add("a memory line in a race (Fred and Ed have the race)");
    // The other PitCrew drivers (CommunityInsights): a named corner counts from every game, an unnamed one only from this
    // game's track; one driver is no pattern. Jack names the corner with the most time left, once, when the map is final.
    var community = new List<string>();
    InsightDriver Dr(int d, float left, float brake) => new(d, left, brake);
    var merged = CommunityInsights.Merge(new[]
    {
        new InsightSource(true, new[]
        {
            new InsightCorner(3, "Parabolica", new[] { Dr(1, 0.10f, 3f), Dr(2, 0.30f, 6f) }),
            new InsightCorner(2, null, new[] { Dr(1, 0.50f, 9f), Dr(3, 0.70f, 9f) }),
            new InsightCorner(1, null, new[] { Dr(1, 0.90f, 9f) }),
        }),
        new InsightSource(false, new[]
        {
            new InsightCorner(11, "parabolica ", new[] { Dr(3, 0.40f, 5f) }),
            new InsightCorner(2, null, new[] { Dr(4, 2.0f, 30f), Dr(5, 2.0f, 30f) }),
        }),
    });
    var para = merged.FirstOrDefault(c => c.Name == "Parabolica");
    if (para is not { Drivers: 3 } || MathF.Abs(para.TimeLeft - 0.30f) > 0.001f) community.Add($"Parabolica over two games: {para}");
    var t2 = merged.FirstOrDefault(c => c.Name == null && c.Turn == 2);
    if (t2 is not { Drivers: 2 } || MathF.Abs(t2.TimeLeft - 0.60f) > 0.001f) community.Add($"turn 2 from this game only: {t2}");
    if (merged.Any(c => c.Turn == 1)) community.Add("one driver's turn 1 counted");
    var cmap = new TrackCornerMap { TrackLength = 3000 };
    foreach (var t in mmap.Turns) cmap.Turns.Add(new TrackTurn { Number = t.Number, SegmentStart = t.SegmentStart, Start = t.Start, Apex = t.Apex,
        End = t.End, Braked = true, Kind = t.Kind, AngleDeg = t.AngleDeg, MinSpeedKph = t.MinSpeedKph, Name = t.Number == 3 ? "Parabolica" : null });
    var comOut = new TestCoachOutput();
    var comCoach = new CornerCoach(comOut);
    comCoach.StartSession(3000, cmap, CoachMode.Technique);
    comCoach.Community = merged;
    comCoach.Community = merged;
    var comLines = comOut.Logs.Where(l => l.StartsWith("community:")).ToList();
    if (comLines.Count != 1 || !comLines[0].StartsWith("community: T2")) community.Add($"Jack's line: {string.Join(" | ", comLines)}");
    var raceCom = new TestCoachOutput();
    var raceComCoach = new CornerCoach(raceCom);
    raceComCoach.StartSession(3000, cmap, CoachMode.Race);
    raceComCoach.Community = merged;
    if (raceCom.Logs.Any(l => l.StartsWith("community:"))) community.Add("a community line in a race");
    Check("community: other drivers' corners merged over games, and Jack's one line in a practice", community.Count == 0, community);

    // The same circuit across games: by the guide's name and the length (Monza GP 5755-5789 m, RaceRoom's Imola name)
    var sameCircuit = new List<string>();
    if (!CircuitIdentity.SameCircuit("Autodromo di Monza", "Grand Prix", 5778.8f, "Monza", "Monza_2005", 5789.3f)) sameCircuit.Add("RR Monza = AMS2 Monza");
    if (!CircuitIdentity.SameCircuit("monza", "", 5755f, "Autodromo Nazionale Monza", "", 5780.6f)) sameCircuit.Add("AC Monza = LMU Monza");
    if (!CircuitIdentity.SameCircuit("Autódromo Internazionale Enzo e Dino Ferrari", "Grand Prix", 4897.4f, "ImolaAMS2", "Imola_GP_2018", 4909f)) sameCircuit.Add("RR Imola = AMS2 Imola");
    if (CircuitIdentity.SameCircuit("ks_nurburgring", "layout_sprint_a", 3566f, "Nurburgring_2025", "Nurb_GP_2025", 5134f)) sameCircuit.Add("Nürburgring sprint is not the GP");
    if (CircuitIdentity.SameCircuit("Monza", "Monza_2005", 5789f, "Imola", "GP", 4909f)) sameCircuit.Add("Monza is not Imola");
    if (CircuitIdentity.SpokenGame("RaceRoom Racing Experience") != "RaceRoom") sameCircuit.Add("RaceRoom spoken");
    Check("memory: the same circuit in other games (guide name + length within 3%)", sameCircuit.Count == 0, sameCircuit);

    Check("memory: Jack's line at the start (trouble corner, last focus, best to beat, new car, first visit, known from another game) and 'best ever here' once",
        picks.Count == 0 && first && !second, picks.Append($"beat once: {first}, again: {second}"));
}

// ── Night of 21 October: one incident, one call, and the safety call when it gets worse ─────────────────────────────────────
// Daytona, 26 September (replayed): wheels in the grass at turn 4 at 244 km/h ("settle it down"), then 3 s later off at West
// Horseshoe down to 5 km/h. The second off counted as the same incident and the "check your mirrors before you rejoin" never
// came.
Section("Night 21 October: incidents");
{
    TelemetryData Car(float speed, float d, bool grass, float slipDeg = 0) => new()
    {
        GameState = GameState.IngamePlaying, SessionState = SessionState.Race, RaceState = RaceState.Racing,
        Speed = speed, Gear = 4, LapDistance = d, Terrain = grass ? new uint[] { 7, 7, 7, 7 } : new uint[4],
        LocalVelocity = new[] { speed * MathF.Sin(slipDeg * MathF.PI / 180), 0f, -speed * MathF.Cos(slipDeg * MathF.PI / 180) },
    };
    string? CornerAt(float d) => d < 1650 ? "Turn 4" : "West Horseshoe";
    var aw = new RaceAwareness();
    var got = new List<RaceAwareness.Call>();
    double now = 0;
    float dist = 1400;
    void Drive(double until, float speed, bool grass, float slip = 0)
    {
        for (; now < until; now += 0.05) { dist += speed * 0.05f; got.AddRange(aw.Update(Car(speed, dist, grass, slip), now, CornerAt, race: true)); }
    }
    Drive(3, 66, false);
    Drive(4, 66, true);          // a second in the grass at full speed
    Drive(6.3, 60, false);       // back on, 2.3 s
    Drive(7, 30, true);          // off again 150 m on, braking hard
    Drive(9.5, 2, true);         // down to walking pace in the gravel
    Drive(15, 30, false);
    var jack = got.Where(c => c.Coach == "Jack").Select(c => $"{c.Trigger} {c.Corner}").ToList();
    Check("a small off, then a big one seconds later: the small line, then the rejoin warning at the second corner",
        jack.SequenceEqual(new[] { "aw_off_short Turn 4", "aw_off_rejoin West Horseshoe" }), jack);

    // A spin, then sliding onto the grass slowly: still the one spin call
    var spin = new RaceAwareness();
    aw = spin;
    got.Clear();
    now = 0;
    Drive(3, 50, false);
    Drive(4, 20, false, 70);     // sideways
    Drive(4.6, 10, false, 150);  // backwards, on the track
    Drive(6.0, 10, false, 0);    // stopped spinning: the incident ends after a second
    Drive(9, 5, true);           // then rolls onto the grass, slow, well within the same-incident time
    Drive(15, 30, false);
    jack = got.Where(c => c.Coach == "Jack").Select(c => c.Trigger).ToList();
    Check("a spin and then sliding onto the grass: one call", jack.SequenceEqual(new[] { "aw_spin" }), jack);

    // The corner coach's "caught you out three times" right after the awareness line named the off there: only the cause. The
    // text was made when the message was queued (to know how long it takes) and the trimmed phrases still came out whole.
    var vmap = new TrackCornerMap { TrackLength = 5700 };
    var horseshoe = new TrackTurn { Number = 5, Name = "West Horseshoe", SegmentStart = 1600, Start = 1700, Apex = 1750, End = 1800, Braked = true, Kind = TurnKind.Slow, AngleDeg = 120, MinSpeedKph = 90 };
    vmap.Turns.Add(horseshoe);
    var shown = new List<string>();
    var vphrases = new CornerCoachPhrases(new ResponseManager());
    var voice = new CornerCoachVoice(new TtsService(), new CuePlayer(), vphrases)
    {
        Show = shown.Add,
        CanTalk = () => false,
    };
    var repeat = new CoachMessage { Priority = 6, Topic = "incident" };
    repeat.Add("cc_repeat_incident", new TurnRef(horseshoe, vmap, Short: true), new Times(3)).Add("cc_cause_turn_in").Add("cc_margin");
    voice.Estimate(repeat);
    string queued = vphrases.Text(repeat);
    voice.QuietRepeatUntil = DateTime.Now.AddSeconds(30);
    voice.QuietRepeatCorner = "West Horseshoe";
    voice.Say(repeat);
    Check("right after 'off at West Horseshoe': the repeat line comes down to its cause, in the words picked when it was queued",
        shown.Count == 1 && !shown[0].Contains("West Horseshoe") && shown[0].Length > 10 && queued.Contains(shown[0]), shown.Append(queued));

    // "Stop telling me that" (talk-back, 24 October 2026) mutes a line at its corner: the same line at another corner, and a
    // line about no corner, are still said. (The first try took a missing corner for a corner and threw on every such line.)
    var corkscrew = new TrackTurn { Number = 8, Name = "Corkscrew", SegmentStart = 2600, Start = 2700, Apex = 2750, End = 2800, Braked = true, Kind = TurnKind.Slow, AngleDeg = 90, MinSpeedKph = 70 };
    var vmap2 = new TrackCornerMap { TrackLength = 5700 };
    vmap2.Turns.Add(horseshoe); vmap2.Turns.Add(corkscrew);
    var mutedKeys = new HashSet<string>();
    voice.Muted = mutedKeys.Contains;
    voice.QuietRepeatUntil = DateTime.MinValue;
    CoachMessage Off(TrackTurn turn) => new CoachMessage { Priority = 6, Topic = "incident" }.Add("cc_repeat_incident", new TurnRef(turn, vmap2), new Times(3));
    shown.Clear();
    voice.Say(Off(horseshoe));
    string? key = voice.LastKey;
    mutedKeys.Add(key ?? "");
    voice.Say(Off(horseshoe));
    voice.Say(Off(corkscrew));
    voice.Say(new CoachMessage { Priority = 3, Topic = "incident" }.Add("cc_cause_turn_in"));
    Check("a muted line is not said again at its corner; at another corner, and without a corner, lines still come",
        key == "cc_repeat_incident@West Horseshoe" && shown.Count == 3 && shown[1].Contains("Corkscrew") && voice.LastKey == "cc_cause_turn_in",
        shown.Append(key ?? "(no key)").Append(voice.LastKey ?? "(no key)"));
}

// ── RaceRoom, 28 October: what its API gave that no coach used ──────────────────────────────
// The car's own tyre and brake windows for Carlo, race control (track-limit warnings, places to give back, slow-down and time
// penalties, incident points, where the yellow is), the pit window, the gearbox and the suspension as one number, and how much
// of a lap the wheel clips for Jack.
Section("RaceRoom 28 October: windows, race control, damage, clipping");
{
    var windows = new List<string>();
    if (TyreWindow.FromGame([60f, 85f, 110f]) is not { } tw || tw.Cold != 72.5f || tw.AxleHot != 97.5f || tw.Overheating != 122.5f)
        windows.Add("tyres 60/85/110: not cold under 72.5, axle hot from 97.5, overheating over 122.5");
    if (TyreWindow.FromGame([85f, 60f, 110f]) != null || TyreWindow.FromGame([0f, 0f, 0f]) != null || TyreWindow.FromGame(null) != null)
        windows.Add("tyres: a window out of order, all zero or missing was used");
    if (TyreWindow.Default is not { Cold: 70f, AxleHot: 102f, Overheating: 125f, AxleCool: 98f, Recovered: 105f })
        windows.Add("tyres: Carlo's own limits changed");
    if (BrakeWindow.FromGame(false, [250f, 550f, 850f]) is not { Cold: 250f, Hot: 850f, Danger: 1000f, Carbon: false })
        windows.Add("brakes 250/550/850: not cold under 250, hot from 850, danger over 1000");
    if (BrakeWindow.FromGame(false, [50f, 80f, 120f]) != null) windows.Add("brakes: a hot of 120 degrees was used");
    Check("the game's windows: limits halfway between its cold, optimal and hot; nonsense is not used", windows.Count == 0, windows);

    TelemetryData Frame(Action<TelemetryData>? set = null)
    {
        var f = new TelemetryData
        {
            GameState = GameState.IngamePlaying, SessionState = SessionState.Race, RaceState = RaceState.Racing,
            Speed = 50, Gear = 4, Terrain = new uint[4], LapDistance = 1200, TrackLength = 4000,
            LocalVelocity = new[] { 0f, 0f, -50f }, TrackLimitWarnings = 0, IncidentPoints = 0, MaxIncidentPoints = 20,
        };
        set?.Invoke(f);
        return f;
    }
    string? CornerAt(float d) => d is >= 1100 and < 1300 ? "Tarzan" : d is >= 2900 and < 3100 ? "Hugenholtz" : null;
    var aw = new RaceAwareness();
    var calls = new List<RaceAwareness.Call>();
    double now = 0;
    void Run(double until, Func<TelemetryData> frame) { for (; now < until; now += 0.05) calls.AddRange(aw.Update(frame(), now, CornerAt, race: true)); }
    Run(2, () => Frame());
    Run(3, () => Frame(f => f.TrackLimitWarnings = 1));
    Run(4, () => Frame(f => { f.TrackLimitWarnings = 1; f.YellowPlacesGained = 1; }));
    Run(5, () => Frame(f => { f.TrackLimitWarnings = 1; f.OpenPenalty = RacePenalty.SlowDown; }));
    Run(6, () => Frame(f => { f.TrackLimitWarnings = 1; f.IncidentPoints = 10; }));
    Run(7, () => Frame(f => { f.TrackLimitWarnings = 1; f.IncidentPoints = 12; }));
    Run(8, () => Frame(f => { f.TrackLimitWarnings = 1; f.IncidentPoints = 15; }));
    var said = calls.Select(c => $"{c.Coach} {c.Trigger}{(c.Corner != null ? " " + c.Corner : "")}{(c.Args != null ? " " + string.Join("/", c.Args) : "")}").ToList();
    Check("race control: a warning with its corner, a place to give back, a slow-down, the incident points at half and three quarters",
        said.SequenceEqual(new[]
        {
            "Carlo aw_track_limits Tarzan", "Carlo aw_yellow_give_back", "Carlo aw_penalty_slow_down",
            "Carlo aw_incident_points 10/20", "Carlo aw_incident_points 15/20",
        }), said);

    // A yellow: the corner of the incident, not where the player is; none when the player caused it
    var yellow = new RaceAwareness();
    var ycalls = new List<RaceAwareness.Call>();
    for (now = 0; now < 3; now += 0.05) ycalls.AddRange(yellow.Update(Frame(), now, CornerAt, race: true));
    for (; now < 5; now += 0.05) ycalls.AddRange(yellow.Update(Frame(f => { f.HighestFlag = FlagColour.Yellow; f.YellowAtLapDistance = 3000; }), now, CornerAt, race: true));
    var own = new RaceAwareness();
    var ocalls = new List<RaceAwareness.Call>();
    for (now = 0; now < 3; now += 0.05) ocalls.AddRange(own.Update(Frame(), now, CornerAt, race: true));
    for (; now < 5; now += 0.05) ocalls.AddRange(own.Update(Frame(f => { f.HighestFlag = FlagColour.Yellow; f.YellowCausedByPlayer = true; }), now, CornerAt, race: true));
    Check("a yellow names the corner of the incident (Hugenholtz at 3000 m, the player at Tarzan); the player's own yellow is not called",
        ycalls.Count == 1 && ycalls[0] is { Trigger: "aw_flag_yellow", Corner: "Hugenholtz" } && ocalls.Count == 0,
        ycalls.Concat(ocalls).Select(c => $"{c.Trigger} {c.Corner} ({c.Why})"));

    // Car health: the gearbox, the suspension as one number, the pit window opening and its last lap
    var health = new CarHealth { DamagePerPart = true };
    var hcalls = new List<string>();
    double t0 = 0;
    void Health(Action<TelemetryData> set, double seconds) { for (double end = t0 + seconds; t0 < end; t0 += 0.05) hcalls.AddRange(health.Update(Frame(set), t0, race: true).Select(c => c.Trigger)); }
    Health(f => { f.PitWindow = PitWindowState.Closed; f.PitWindowEnd = 12; f.EnforcedPitStopLap = 12; f.LapsCompleted = 5; }, 1);
    Health(f => { f.PitWindow = PitWindowState.Open; f.PitWindowEnd = 12; f.EnforcedPitStopLap = 12; f.LapsCompleted = 6; }, 1);
    Health(f => { f.PitWindow = PitWindowState.Open; f.EnforcedPitStopLap = 12; f.LapsCompleted = 6; f.GearboxDamage = 0.4f; }, 3);
    Health(f => { f.PitWindow = PitWindowState.Open; f.EnforcedPitStopLap = 12; f.LapsCompleted = 6; f.GearboxDamage = 0.4f; f.PitMode = PitMode.InPit; }, 1);
    Health(f => { f.PitWindow = PitWindowState.Open; f.EnforcedPitStopLap = 12; f.LapsCompleted = 10; f.GearboxDamage = 0.4f; f.SuspensionDamageOverall = 0.1f; }, 3);
    Check("RaceRoom car health: the window opening, heavy gearbox damage and the box call, light suspension without a corner, "
          + "and the window's last lap after a stop that was no mandatory one",
        hcalls.SequenceEqual(new[] { "ch_pit_window_open", "ch_damage_gearbox_heavy", "ch_damage_box", "ch_mandatory_next", "ch_damage_suspension_car_light" }),
        hcalls);

    // Jack's clipping: 10% of a lap past full scale at Tarzan is reported once the lap is done; a moment of 1% is not
    FfbClipping.Report? Lap(float clippedShare)
    {
        var clip = new FfbClipping();
        FfbClipping.Report? report = null;
        double clock = 0;
        for (int lap = 0; lap < 2; lap++)
            for (int i = 0; i < 1600; i++, clock += 0.05)
            {
                float d = i * 2.5f;
                bool clipping = i < 1600 * clippedShare;
                var f = Frame(x => { x.LapsCompleted = lap; x.LapDistance = clipping ? 1200 + d % 50 : 1500 + d % 2400; x.SteeringForceOutput = clipping ? 1.2f : 0.6f; });
                report ??= clip.Update(f, clock);
            }
        report ??= clip.Update(Frame(x => x.LapsCompleted = 2), clock);
        return report;
    }
    var heavy = Lap(0.10f);
    var light = Lap(0.01f);
    Check("clipping: 10% of the lap reported with where it clipped most (Tarzan), 1% not",
        heavy is { Share: > 0.09 and < 0.11 } h && CornerAt(h.WorstAt) == "Tarzan" && light == null,
        new[] { $"10%: {heavy}", $"1%: {light}" });

    var rmRr = new ResponseManager();
    var rrLines = new List<string>();
    var withArgs = new Dictionary<string, string[]>
    {
        ["Carlo:aw_flag_yellow_at"] = ["{0}"], ["Carlo:ffb_clipping_at"] = ["{0}"], ["Carlo:ffb_clipping"] = [],
        ["Carlo:aw_yellow_give_back"] = [], ["Carlo:aw_penalty_slow_down"] = [], ["Carlo:aw_penalty_time"] = [],
        ["Carlo:aw_incident_points"] = ["{0}", "{1}"], ["Carlo:ch_pit_window_open"] = [],
        ["Carlo:ch_damage_gearbox_light"] = [], ["Carlo:ch_damage_gearbox_heavy"] = [],
        ["Carlo:ch_damage_suspension_car_light"] = [], ["Carlo:ch_damage_suspension_car_heavy"] = [],
    };
    foreach (var lang in new[] { "en", "nl", "de", "fr", "es", "it", "pl", "ko", "ru", "pt" })
        foreach (var (key, holders) in withArgs)
        {
            var (coach, trigger) = (key.Split(':')[0], key.Split(':')[1]);
            if (rmRr.DefaultTexts(lang, coach, trigger) is not { Count: > 0 } v) { rrLines.Add($"{lang} {key}: missing"); continue; }
            foreach (var line in v)
                if (holders.Any(h => !line.Contains(h)) || line.Replace("{0}", "").Replace("{1}", "").Contains('{'))
                    rrLines.Add($"{lang} {key}: {line}");
        }
    Check("the RaceRoom lines exist in every language with their placeholders", rrLines.Count == 0, rrLines);
}

// ── The interface follows the language ───────────────────────────────────────────────────
Section("Runtime");
var runtimeFailures = new List<string>();
var thread = new Thread(() =>
{
    try { RuntimeChecks(); }
    catch (Exception ex) { runtimeFailures.Add(ex.ToString()); }
});
thread.SetApartmentState(ApartmentState.STA);
thread.Start();
thread.Join();
Check("runtime checks ran without an exception", runtimeFailures.Count == 0, runtimeFailures);

if (args.Contains("--layout"))
{
    Section("Layout (informational, --layout)");
    var layoutThread = new Thread(() =>
    {
        try { LayoutChecks(); }
        catch (Exception ex) { Console.WriteLine("  layout check failed: " + ex); }
    });
    layoutThread.SetApartmentState(ApartmentState.STA);
    layoutThread.Start();
    layoutThread.Join();
}

Console.WriteLine($"\n{passed} passed, {failed} failed");
return failed == 0 ? 0 : 1;

// Loads MainWindow.xaml without its code-behind and reports, per language, the labels with a fixed width whose text
// no longer fits (it would be cut off or run over its neighbour). Informational: it shows where a longer word in
// German or French needs a wider control; it does not fail the run.
void LayoutChecks()
{
    var xamlPath = Path.Combine(root, "PitCrew.App", "MainWindow.xaml");
    var appXaml = File.ReadAllText(Path.Combine(root, "PitCrew.App", "App.xaml"));
    var text = File.ReadAllText(xamlPath);
    text = Regex.Replace(text, @"\sx:Class=""[^""]*""", "");
    text = text.Replace("xmlns:loc=\"clr-namespace:PitCrewSharp.App\"", "xmlns:loc=\"clr-namespace:PitCrewSharp.App;assembly=PitCrew\"");
    text = text.Replace("assembly=PitCrew.Core\"", "assembly=PitCrew.Core\"");
    text = Regex.Replace(text, @"\s(?:Click|Checked|Unchecked|Indeterminate|TextChanged|SelectionChanged|Loaded|Unloaded|Initialized|Activated|Deactivated|Closing|Closed|StateChanged|SizeChanged|LocationChanged|MouseDown|MouseUp|MouseMove|MouseEnter|MouseLeave|MouseLeftButtonDown|MouseLeftButtonUp|MouseRightButtonDown|MouseRightButtonUp|MouseWheel|MouseDoubleClick|PreviewMouseDown|PreviewMouseUp|PreviewMouseLeftButtonDown|PreviewMouseLeftButtonUp|PreviewMouseWheel|KeyDown|KeyUp|PreviewKeyDown|PreviewKeyUp|GotFocus|LostFocus|ValueChanged|DragOver|DragEnter|DragLeave|Drop|PasswordChanged|DropDownOpened|DropDownClosed|Expanded|Collapsed|Opened|ToolTipOpening|ContextMenuOpening|Sorting|ScrollChanged|SelectedItemChanged|CellEditEnding|AutoGeneratingColumn|LoadingRow|TextInput|SelectedDateChanged)=""[^""]*""", "");
    var app = Application.Current ?? new Application();
    var resStart = appXaml.IndexOf("<Application.Resources>", StringComparison.Ordinal) + "<Application.Resources>".Length;
    var resEnd = appXaml.IndexOf("</Application.Resources>", StringComparison.Ordinal);
    var dict = (ResourceDictionary)XamlReader.Parse(appXaml[resStart..resEnd].Replace("<ResourceDictionary>",
        "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\">"));
    app.Resources = dict;

    LocalizationService.Instance.SetLanguage("en");
    var window = (Window)XamlReader.Parse(text);
    var content = (FrameworkElement)window.Content;
    content.Measure(new Size(1400, 900));
    content.Arrange(new Rect(0, 0, 1400, 900));

    IEnumerable<DependencyObject> Descendants(DependencyObject d)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(d).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var deeper in Descendants(child)) yield return deeper;
        }
    }

    double TextWidth(string s, FrameworkElement fe)
    {
        var typeface = new Typeface(TextElement.GetFontFamily(fe), TextElement.GetFontStyle(fe), TextElement.GetFontWeight(fe), TextElement.GetFontStretch(fe));
        return new FormattedText(s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, typeface, TextElement.GetFontSize(fe), Brushes.White, 1.0).WidthIncludingTrailingWhitespace;
    }

    var all = Descendants(window).OfType<FrameworkElement>().ToList();
    // Every panel is laid out (the pages are collapsed until opened), so each label gets the width its place gives it.
    foreach (var fe in all) if (fe.Visibility != Visibility.Visible) fe.Visibility = Visibility.Visible;
    Console.WriteLine($"  info  {all.Count} elements in MainWindow.xaml");

    // The settings panel opens at a fixed window height (HudOnlyHeight + DefaultSettingsHeight). How tall does each
    // tab really want to be? Only one tab (and, in Coach settings, one sub-tab) is shown at a time, as in the app.
    {
        var panel = (FrameworkElement)window.FindName("SettingsPanel");
        var tabs = new[] { 0, 2, 3, 4, 5, 6 };
        var tabNames = new Dictionary<int, string> { [0] = "Account & Sync", [2] = "AI", [3] = "Coach settings", [4] = "Sound", [5] = "VR", [6] = "Championship" };
        FrameworkElement Named(string n) => (FrameworkElement)window.FindName(n);
        double Needs()
        {
            panel.InvalidateMeasure();
            panel.Measure(new Size(1200, double.PositiveInfinity));
            return Math.Ceiling(panel.DesiredSize.Height);
        }
        foreach (var lang in new[] { "en", "nl", "de" })
        {
            LocalizationService.Instance.SetLanguage(lang);
            var line = new List<string>();
            foreach (var t in tabs)
            {
                foreach (var u in tabs.Append(1)) Named("TabContent" + u).Visibility = u == t ? Visibility.Visible : Visibility.Collapsed;
                if (t == 3)
                {
                    var subs = new[] { "CoachTtsPanel", "CoachResponsesPanel", "CoachPromptPanel" };
                    var worst = 0.0;
                    foreach (var s in subs)
                    {
                        foreach (var o in subs) Named(o).Visibility = o == s ? Visibility.Visible : Visibility.Collapsed;
                        worst = Math.Max(worst, Needs());
                    }
                    line.Add($"{tabNames[t]} {worst:0}");
                }
                else line.Add($"{tabNames[t]} {Needs():0}");
            }
            Console.WriteLine($"  info  settings panel needs (DIP, the window gives 350 below the HUD) [{lang}]: " + string.Join(" | ", line));
        }
        foreach (var fe in all) if (fe.Visibility != Visibility.Visible) fe.Visibility = Visibility.Visible;
    }

    List<string> Tight(string lang)
    {
        LocalizationService.Instance.SetLanguage(lang);
        content.InvalidateMeasure();
        content.Measure(new Size(1200, 4000));
        content.Arrange(new Rect(0, 0, 1200, content.DesiredSize.Height));
        content.UpdateLayout();
        var result = new List<string>();
        var considered = 0;
        foreach (var fe in all)
        {
            string? label = fe switch
            {
                TextBlock tb when tb.TextWrapping == TextWrapping.NoWrap => tb.Text,
                ContentControl { Content: string s } => s,
                _ => null,
            };
            if (string.IsNullOrWhiteSpace(label) || fe.ActualWidth <= 0) continue;
            considered++;
            var pad = fe switch
            {
                Control c => c.Padding.Left + c.Padding.Right + c.BorderThickness.Left + c.BorderThickness.Right,
                TextBlock t => t.Padding.Left + t.Padding.Right,
                _ => 0,
            };
            var needs = TextWidth(label, fe);
            if (needs > fe.ActualWidth - pad + 1.0)
                result.Add($"{(string.IsNullOrEmpty(fe.Name) ? fe.GetType().Name : fe.Name),-30} has {fe.ActualWidth,4:0}  needs {needs,4:0}  '{label}'");
        }
        Console.WriteLine($"  info  {lang}: {considered} labels measured");
        return result;
    }

    var reference = Tight("nl");
    var referenceIds = reference.Select(r => r[..30]).ToHashSet();
    Console.WriteLine($"  nl (the reference, the window was drawn in Dutch): {reference.Count} labels are tight already");
    foreach (var lang in langs.Where(l => l != "nl"))
    {
        var worse = Tight(lang).Where(r => !referenceIds.Contains(r[..30])).ToList();
        Console.WriteLine($"  {lang}: {worse.Count} more labels do not fit than in nl");
        foreach (var t in worse.Take(30)) Console.WriteLine("        " + t);
        if (worse.Count > 30) Console.WriteLine($"        ... and {worse.Count - 30} more");
    }
    LocalizationService.Instance.SetLanguage("en");
}

// The coaches (Jack, Carlo, Fred, Ed, Max) speak from templates the ResponseManager holds: English in the code,
// the other languages in coaching_responses.json. A trigger without a translation is heard in English, a
// translation that lost a {n} drops a name or a number, so both are caught here.
void CoachingChecks()
{
    var toolDir = Path.Combine(root, "tools", "loc-test", "LocTest");
    var legacyPath = Path.Combine(toolDir, "coaching-legacy.txt");
    var identicalPath = Path.Combine(toolDir, "coaching-identical-reviewed.txt");
    // Triggers nobody in the code asks for any more (the old corner coach): they may keep an old translation.
    var legacy = File.Exists(legacyPath)
        ? File.ReadAllLines(legacyPath).Where(l => l.Length > 0 && l[0] != '#').ToHashSet(StringComparer.Ordinal)
        : new HashSet<string>();
    var reviewedIdentical = File.Exists(identicalPath)
        ? File.ReadAllLines(identicalPath).Where(l => l.Length > 0 && l[0] != '#').ToHashSet(StringComparer.Ordinal)
        : new HashSet<string>();
    var identicalNowCoaching = new List<string>();

    var manager = new ResponseManager();
    var english = manager.GetCoachNames().ToDictionary(c => c, c => manager.GetTranslatedResponsesForCoach(c, "en"));
    // Each coach can pick different Japanese lines in the real response manager, not just in the JSON.
    manager.SetLanguage("ja");
    foreach (var (coach, trigger) in new[] { ("Jack", "session_intro_race"), ("Carlo", "ce_box_now"), ("Fred", "lead_change") })
    {
        var variants = manager.GetAllResponses(coach, trigger);
        var first = manager.GetRandomResponse(coach, trigger);
        var second = manager.GetRandomResponse(coach, trigger);
        Check($"Japanese {coach} offers fresh variants", variants.Count >= 2 && variants.Contains(first)
            && variants.Contains(second) && first != second);
    }
    var triggerCount = english.Sum(c => c.Value.Count);
    var variantCount = english.Sum(c => c.Value.Sum(t => t.Value.Count));
    Console.WriteLine($"  info  {triggerCount} triggers, {variantCount} English variants; {legacy.Count} legacy triggers are not checked");

    static List<string> Holes(string text) =>
        Regex.Matches(text, @"\{\d+(?::[^{}]*)?\}").Select(m => m.Value).OrderBy(x => x, StringComparer.Ordinal).ToList();

    foreach (var lang in langs.Skip(1))
    {
        var missingTriggers = new List<string>();
        var badHoles = new List<string>();
        var empty = new List<string>();
        var copies = new List<string>();
        var orphans = new List<string>();
        foreach (var (coach, triggers) in english)
        {
            var translated = manager.GetTranslatedResponsesForCoach(coach, lang);
            // A translation for a trigger that has no English text can never be asked for.
            orphans.AddRange(translated.Keys.Where(t => !triggers.ContainsKey(t)).Select(t => $"{coach}|{t}"));
            foreach (var (trigger, enText) in triggers)
            {
                if (legacy.Contains($"{coach}|{trigger}")) continue;
                if (!translated.TryGetValue(trigger, out var tr) || tr.Count == 0)
                {
                    missingTriggers.Add($"{coach}|{trigger}");
                    continue;
                }
                var allowed = enText.SelectMany(Holes).ToHashSet();
                for (var i = 0; i < tr.Count; i++)
                {
                    var here = Holes(tr[i]);
                    if (string.IsNullOrWhiteSpace(tr[i])) { empty.Add($"{coach}|{trigger}[{i}]"); continue; }
                    // The same number of variants: each one has the placeholders of its English one. Otherwise the
                    // translation may not use a placeholder the English never gets.
                    var ok = tr.Count == enText.Count ? here.SequenceEqual(Holes(enText[i])) : here.All(allowed.Contains);
                    if (!ok) badHoles.Add($"{coach}|{trigger}[{i}]: {string.Join(",", here)} instead of {string.Join(",", i < enText.Count ? Holes(enText[i]) : allowed)}");
                    if (i < enText.Count && tr[i] == enText[i] && Regex.IsMatch(Regex.Replace(tr[i], @"\{[^{}]*\}", ""), @"\p{L}{4}"))
                    {
                        var id = $"{lang}\t{coach}|{trigger}|{i}";
                        identicalNowCoaching.Add(id);
                        if (!reviewedIdentical.Contains(id)) copies.Add($"{coach}|{trigger}[{i}] = '{tr[i]}'");
                    }
                }
            }
        }
        Check($"{lang}: every coach trigger has a translation", missingTriggers.Count == 0, missingTriggers);
        Check($"{lang}: the translations keep the {{n}} values of the English text", badHoles.Count == 0, badHoles);
        Check($"{lang}: no empty coach text", empty.Count == 0, empty);
        Check($"{lang}: no coach text left in English", copies.Count == 0, copies);
        Check($"{lang}: no translation for a trigger without English text", orphans.Count == 0, orphans);
    }
    if (acceptIdentical)
        File.WriteAllLines(identicalPath, new[]
        {
            "# Coach texts that are the same as the English one and are right that way (a cue like 'Box, box, box!').",
            "# Format: lang<TAB>Coach|trigger|variant. Rewritten by: dotnet run --project tools/loc-test/LocTest -- --accept-identical",
        }.Concat(identicalNowCoaching));

    // The spoken pieces the coaches put into those templates ("12 metres", "three tenths", "lap 22", "a fresh pair
    // of softs"): every one of them in the language, none in English, and English unchanged.
    var english_markers = new Regex(@"\b(metres|seconds|tenths?|laps?|percent|kilometres|fuel|tyres?|the|turn|and|front|rear|left|right|first|third|fourth|fifth|sixth|seventh|eighth)\b", RegexOptions.IgnoreCase);
    var change = new SetupChange(SetupParam.TyrePressure, Axle.Front, Adjust.Up, Symptom.PressureHigh, 6f, 1) { Current = "2" };
    foreach (var lang in langs)
    {
        LocalizationService.Instance.SetLanguage(lang);
        manager.SetLanguage(lang);
        var carlo = new CarloPhrases(manager);
        var jack = new CornerCoachPhrases(manager);
        var box = new CoachMessage().Add("ce_box_in", new LapNumber(22), new StopWork(62f, true, CompoundKind.Soft, 2.4f));
        var box2 = new CoachMessage().Add("ce_plan_stops", new StopCount(2), new LapNumber(12), new StopWork(4f, true, CompoundKind.Wet, 2.4f));
        var samples = new Dictionary<string, string>
        {
            ["Meters"] = CornerCoachPhrases.Value(new Meters(12f)),
            ["Meters (small)"] = CornerCoachPhrases.Value(new Meters(3.5f)),
            ["Seconds"] = CornerCoachPhrases.Value(new Seconds(1.5f)),
            ["tenths"] = CornerCoachPhrases.Value(new Seconds(0.3f)),
            ["half a tenth"] = CornerCoachPhrases.Value(new Seconds(0.05f)),
            ["Percent"] = CornerCoachPhrases.Value(new Percent(60f)),
            ["Kph"] = CornerCoachPhrases.Value(new Kph(12f)),
            ["gear"] = CornerCoachPhrases.Value(new GearNo(2)),
            ["gear (high)"] = CornerCoachPhrases.Value(new GearNo(9)),
            ["once"] = CornerCoachPhrases.Value(new Times(1)),
            ["times"] = CornerCoachPhrases.Value(new Times(4)),
            ["litres"] = CarloPhrases.LitresText(62f),
            ["a litre"] = CarloPhrases.LitresText(1f),
            ["per lap"] = CarloPhrases.PerLapText(2.4f),
            ["laps"] = CarloPhrases.LapsText(5f),
            ["a lap"] = CarloPhrases.LapsText(1f),
            ["less than a lap"] = CarloPhrases.LapsText(0.5f),
            ["a stop"] = carlo.Value(new StopCount(1)),
            ["stops"] = carlo.Value(new StopCount(3)),
            ["changes"] = carlo.Value(new ChangeCount(3)),
            ["lap number"] = carlo.Value(new LapNumber(22)),
            ["minutes"] = carlo.Value(new Minutes(45f)),
            ["tyres: soft"] = CarloPhrases.TyreText(CompoundKind.Soft),
            ["tyres: medium"] = CarloPhrases.TyreText(CompoundKind.Medium),
            ["tyres: hard"] = CarloPhrases.TyreText(CompoundKind.Hard),
            ["tyres: inter"] = CarloPhrases.TyreText(CompoundKind.Inter),
            ["tyres: wet"] = CarloPhrases.TyreText(CompoundKind.Wet),
            ["pit work"] = CarloPhrases.WorkText(new StopWork(62f, true, CompoundKind.Medium, 2.4f)),
            ["pit work: splash"] = CarloPhrases.WorkText(new StopWork(3f, false, CompoundKind.Soft, 2.4f)),
            ["pit work: tyres only"] = CarloPhrases.WorkText(new StopWork(0f, true, CompoundKind.Hard, 2.4f)),
            ["pit work: nothing"] = CarloPhrases.WorkText(new StopWork(0f, false, CompoundKind.Soft, 2.4f)),
            ["pit call"] = carlo.Text(box),
            ["pit plan"] = carlo.Text(box2),
            ["setup change"] = carlo.Describe(change),
            ["setup reason"] = carlo.Reason(change),
            ["corner call"] = jack.Format(new CoachPhrase("cc_diag_brake_early", new Meters(12f))),
            ["straight cost"] = jack.Format(new CoachPhrase("cc_straight_cost", new Seconds(0.2f))),
            ["corner cue"] = jack.CueText(CueWord.TurnIn),
        };
        var bad = new List<string>();
        if (args.Contains("--samples"))
        {
            Console.WriteLine($"  -- {lang}");
            foreach (var (name, text) in samples) Console.WriteLine($"     {name,-22} {text}");
        }
        foreach (var (name, text) in samples)
        {
            if (string.IsNullOrWhiteSpace(text)) { bad.Add($"{name}: empty"); continue; }
            if (text.Contains('{') || text.Contains('}')) bad.Add($"{name}: a placeholder is left in '{text}'");
            else if (lang != "en" && english_markers.IsMatch(text)) bad.Add($"{name}: English in '{text}'");
        }
        Check($"{lang}: spoken pieces and coach sentences come out in the language", bad.Count == 0, bad);
        if (lang == "en")
        {
            Check("en: spoken pieces unchanged", samples["Meters"] == "12 metres" && samples["tenths"] == "three tenths"
                && samples["pit work"] == "62 litres of fuel and a fresh set of mediums"
                && samples["pit work: splash"] == "a splash of fuel, the tyres stay on"
                && samples["pit call"].Contains("lap 22") && samples["pit call"].Contains("62 litres of fuel and a fresh pair of softs")
                && samples["gear"] == "second" && samples["a stop"] == "one stop" && samples["stops"] == "three stops",
                samples.Where(s => s.Key is "Meters" or "tenths" or "pit work" or "pit work: splash" or "pit call" or "gear" or "a stop" or "stops").Select(s => $"{s.Key}: '{s.Value}'"));
        }
    }
    LocalizationService.Instance.SetLanguage("en");
    manager.SetLanguage("en");
    var reusePhrases = new CornerCoachPhrases(manager);
    var reuseMsg = new CoachMessage().Add("cc_straight_cost", new Seconds(0.2f));
    var enTextCached = reusePhrases.Text(reuseMsg);
    LocalizationService.Instance.SetLanguage("nl");
    manager.SetLanguage("nl");
    var nlTextAfterSwitch = reusePhrases.Text(reuseMsg);
    Check("CornerCoachPhrases invalidates cached message text when language changes mid-session",
        enTextCached != nlTextAfterSwitch && nlTextAfterSwitch.Contains("tiende"),
        new[] { enTextCached, nlTextAfterSwitch });
    LocalizationService.Instance.SetLanguage("en");
    manager.SetLanguage("en");
}

void RuntimeChecks()
{
    // A XAML text bound with {loc:Loc key} switches when the language changes, without being rebuilt.
    const string xaml = "<TextBlock xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' " +
                        "xmlns:loc='clr-namespace:PitCrewSharp.App;assembly=PitCrew' Text='{loc:Loc ui.lang.dutch}'/>";
    LocalizationService.Instance.SetLanguage("en");
    var block = (TextBlock)XamlReader.Parse(xaml);
    Check("XAML binding: shows the English string", block.Text == en["ui.lang.dutch"]);
    foreach (var lang in langs.Skip(1))
    {
        LocalizationService.Instance.SetLanguage(lang);
        Check($"XAML binding: follows a change to {lang}", block.Text == data[lang]["ui.lang.dutch"]);
    }
    LocalizationService.Instance.SetLanguage("en");
    Check("XAML binding: a missing key shows the key, so it is noticed",
        ((TextBlock)XamlReader.Parse(xaml.Replace("ui.lang.dutch", "no.such.key"))).Text == "no.such.key");

    // The other places the window uses: a DataGrid column header (not a FrameworkElement), a tooltip set by a
    // style, the content of a combo item, and a tab header.
    const string ns = "xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' " +
                      "xmlns:loc='clr-namespace:PitCrewSharp.App;assembly=PitCrew'";
    LocalizationService.Instance.SetLanguage("en");
    var grid = (DataGrid)XamlReader.Parse($"<DataGrid {ns}><DataGrid.Columns><DataGridTextColumn Header='{{loc:Loc ui.lang.dutch}}'/></DataGrid.Columns></DataGrid>");
    var styled = (TextBlock)XamlReader.Parse($"<TextBlock {ns}><TextBlock.Style><Style TargetType='TextBlock'><Setter Property='ToolTip' Value='{{loc:Loc ui.lang.german}}'/></Style></TextBlock.Style></TextBlock>");
    var combo = (ComboBox)XamlReader.Parse($"<ComboBox {ns}><ComboBoxItem Content='{{loc:Loc ui.lang.french}}'/></ComboBox>");
    var tabs = (TabControl)XamlReader.Parse($"<TabControl {ns}><TabItem Header='{{loc:Loc ui.lang.spanish}}'/></TabControl>");
    var button = (Button)XamlReader.Parse($"<Button {ns} ToolTip='{{loc:Loc ui.lang.italian}}' Content='{{loc:Loc ui.lang.dutch}}'/>");
    string Header() => grid.Columns[0].Header?.ToString() ?? "";
    Check("DataGrid column header binds", Header() == data["en"]["ui.lang.dutch"]);
    Check("style tooltip binds", (styled.ToolTip?.ToString() ?? "") == data["en"]["ui.lang.german"]);
    Check("combo item content binds", ((ComboBoxItem)combo.Items[0]).Content?.ToString() == data["en"]["ui.lang.french"]);
    Check("tab header binds", ((TabItem)tabs.Items[0]).Header?.ToString() == data["en"]["ui.lang.spanish"]);
    LocalizationService.Instance.SetLanguage("de");
    Check("all of them follow a change of language",
        Header() == data["de"]["ui.lang.dutch"]
        && styled.ToolTip?.ToString() == data["de"]["ui.lang.german"]
        && ((ComboBoxItem)combo.Items[0]).Content?.ToString() == data["de"]["ui.lang.french"]
        && ((TabItem)tabs.Items[0]).Header?.ToString() == data["de"]["ui.lang.spanish"]
        && button.ToolTip?.ToString() == data["de"]["ui.lang.italian"]);
    LocalizationService.Instance.SetLanguage("en");

    // What the coaches say is data in three layers: built in, server updates newer than the built-in lines, the user's
    // own edits. A language pack only brings the audio of a line it recorded; it used to replace the built-in text.
    var responses = new ResponseManager();
    var embedded = LoadEmbedded(Path.Combine(root, "PitCrew.Services", "Resources", "coaching_responses.json"));
    var english = embedded["en"];
    var dutch = embedded["nl"];
    var (coach, trigger) = dutch.Keys.First(k => english.ContainsKey(k) && dutch[k].Count == 1 && !english[k].Intersect(dutch[k]).Any()
        && ResponseManager.Placeholders(dutch[k][0]).Count > 0);
    var builtIn = dutch[(coach, trigger)][0];
    responses.SetLanguage("nl");
    Check("coach: the lines come from the data file, English included", responses.TotalResponses == english.Values.Sum(v => v.Count)
        && responses.BuiltInGenerated > new DateTime(2026, 1, 1));
    Check("coach: Dutch text without a pack", responses.GetRandomResponse(coach, trigger) == builtIn);

    var pack = new List<(string Coach, string TriggerType, int VariantIndex, string Text, bool IsStatic, bool HasAudio, string? AudioFilename)>
    {
        (coach, trigger, 0, "OLDER WORDING FROM THE PACK", false, true, "old.wav"),
        ("Carlo", "pack_only_trigger", 0, "TEXT FROM THE PACK", false, true, "x.wav"),
    };
    responses.LoadTranslations("nl", pack);
    Check("coach: a pack does not change the text", responses.GetRandomResponse(coach, trigger) == builtIn && !responses.LastChosenHasAudio
        && responses.GetRandomResponse("Carlo", "pack_only_trigger") == "");
    responses.LoadTranslations("nl", new() { (coach, trigger, 0, builtIn, false, true, "same.wav") });
    var withAudio = responses.GetRandomResponseWithMeta(coach, trigger);
    Check("coach: a pack's audio plays for the very line it recorded", withAudio.HasAudio && withAudio.AudioFilename == "same.wav");
    Check("coach: the language still counts as translated", responses.HasTranslationsForLanguage("nl"));
    responses.LoadTranslations("nl", new());

    long newer = new DateTimeOffset(responses.BuiltInGenerated, TimeSpan.Zero).ToUnixTimeSeconds() + 3600;
    long older = newer - 7200;
    var holes = string.Join(" ", ResponseManager.Placeholders(builtIn).Select(n => $"{{{n}}}"));
    responses.ApplyServerUpdates("nl", new[] { new CoachTextRow(coach, trigger, 0, "OLD SERVER " + holes, older) });
    Check("coach: a server line older than the app's is not used", responses.GetRandomResponse(coach, trigger) == builtIn);
    responses.ApplyServerUpdates("nl", new[] { new CoachTextRow(coach, trigger, 0, "NEW SERVER " + holes, newer) });
    Check("coach: a newer server line is used", responses.GetRandomResponse(coach, trigger) == "NEW SERVER " + holes
        && responses.DefaultTexts("nl", coach, trigger)![0] == "NEW SERVER " + holes);
    responses.ApplyServerUpdates("nl", new[] { new CoachTextRow(coach, trigger, 0, "BAD {9}", newer + 5) });
    Check("coach: a server line with a {n} the code does not fill is refused", responses.GetRandomResponse(coach, trigger) == builtIn);

    var refused = responses.SetUserTexts(coach, "nl", new Dictionary<string, List<string>> { [trigger] = new() { "MY OWN " + holes } });
    Check("coach: the user's own line is spoken", refused.Count == 0 && responses.GetRandomResponse(coach, trigger) == "MY OWN " + holes);
    responses.ApplyServerUpdates("nl", new[] { new CoachTextRow(coach, trigger, 0, "NEW SERVER " + holes, newer) });
    Check("coach: the user's line wins over a server update", responses.GetRandomResponse(coach, trigger) == "MY OWN " + holes);
    refused = responses.SetUserTexts(coach, "nl", new Dictionary<string, List<string>> { [trigger] = new() { "BROKEN {7}" } });
    Check("coach: a user line with an unknown {n} is refused", refused.SequenceEqual(new[] { trigger })
        && responses.GetRandomResponse(coach, trigger) == "NEW SERVER " + holes);
    responses.SetUserTexts(coach, "nl", new Dictionary<string, List<string>> { [trigger] = new() { "  " } });
    Check("coach: a user who empties a trigger silences it", responses.GetRandomResponse(coach, trigger) == "");
    responses.SetUserTexts(coach, "nl", new Dictionary<string, List<string>>());
    responses.ApplyServerUpdates("nl", Array.Empty<CoachTextRow>());
    Check("coach: without edits and updates the built-in line is back", responses.GetRandomResponse(coach, trigger) == builtIn);

    responses.SetLanguage("xx");
    Check("coach: a language without the trigger falls back to English", english[(coach, trigger)].Contains(responses.GetRandomResponse(coach, trigger)));
    LocalizationService.Instance.SetLanguage("en");

    // The night's proposals (Coach settings > Proposals): the file as night.py writes it, and taking one changes that line only
    using var night = JsonDocument.Parse("""
        {"date": "2026-11-01", "status": "voorgesteld", "debrief": "Een rustige nacht.",
         "aandachtspunten": [{"game": "AMS2", "baan": "Monza", "auto": "GT1", "punt": "Later remmen", "waarom": "4 herhalingen"}],
         "tekstvoorstellen": [
           {"coach": "Jack", "trigger": "cc_instr_brake", "taal": "nl", "huidige_tekst": "{0}. {1} op de rem.", "voorstel": "{0}. Rem {1}.", "waarom": "korter"},
           {"coach": "Max", "trigger": "spot_clear", "taal": "EN", "huidige_tekst": "Clear.", "voorstel": "Clear.", "waarom": "gelijk: valt weg"},
           {"coach": "Fred", "trigger": "", "taal": "nl", "huidige_tekst": "a", "voorstel": "b", "waarom": "geen trigger: valt weg"}],
         "afgewezen": [], "observaties": ["Carlo zei niets."]}
        """);
    var set = NightProposalStore.Parse("2026-11-01", night.RootElement);
    Check("night: a proposals file is read, with its debrief and points", set != null && set.Debrief == "Een rustige nacht." && set.Points.Count == 1
        && set.Observations.Count == 1 && set.DateLabel(CultureInfo.GetCultureInfo("nl")) == "zondag 1 november 2026");
    Check("night: an unchanged or incomplete proposal is left out, the rest keyed per night", set!.Texts.Count == 1
        && set.Texts[0].Id == "2026-11-01|Jack|cc_instr_brake|nl|0" && set.Texts[0].Coach == "Jack" && set.Texts[0].Lang == "nl");
    Check("night: taking a proposal replaces that one line and keeps the others",
        NightProposalStore.Apply(new[] { "Eerste.", "{0}. {1} op de rem.", "Derde." }, "{0}. {1} op de rem.", "{0}. Rem {1}.")!
            .SequenceEqual(new[] { "Eerste.", "{0}. Rem {1}.", "Derde." }));
    Check("night: a proposal for a line that is gone is not applied", NightProposalStore.Apply(new[] { "Eerste." }, "{0}. {1} op de rem.", "{0}. Rem {1}.") == null);
    Check("night: nothing to read without the folder", !new NightProposalStore(Path.Combine(Path.GetTempPath(), "pitcrew-no-night")).Available);
}

static Dictionary<string, Dictionary<(string Coach, string Trigger), List<string>>> LoadEmbedded(string path)
{
    using var doc = JsonDocument.Parse(File.ReadAllText(path));
    var result = new Dictionary<string, Dictionary<(string, string), List<string>>>();
    foreach (var lang in doc.RootElement.EnumerateObject())
    {
        if (lang.Name.StartsWith('_')) continue;
        var map = new Dictionary<(string, string), List<string>>();
        foreach (var coach in lang.Value.EnumerateObject())
            foreach (var trigger in coach.Value.EnumerateObject())
                map[(coach.Name, trigger.Name)] = trigger.Value.EnumerateArray().Select(e => e.GetString() ?? "").ToList();
        result[lang.Name] = map;
    }
    return result;
}

static Dictionary<string, string> Load(string path) =>
    JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path)) ?? new();

static string FindRoot()
{
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir != null && !File.Exists(Path.Combine(dir.FullName, "PitCrew.sln"))) dir = dir.Parent;
    return dir?.FullName ?? throw new InvalidOperationException("PitCrew.sln not found above " + AppContext.BaseDirectory);
}

/// <summary>Carlo's output in a test: which phrase keys were said on which lap.</summary>
/// <summary>
/// A car on a 4 km loop at 40 m/s (a 100-second lap), three equal sectors timed the AMS2 way, 20 frames a second, fed through the
/// recorder's LiveFrameFilter and LapTracker in the order MainWindow uses them.
/// </summary>
sealed class FakeLapGame
{
    const float Length = 4000f, Speed = 40f, Step = 0.05f;
    readonly LiveFrameFilter _filter = new();
    readonly LapTracker _tracker = new();
    readonly Dictionary<GameState, int> _recordedIn = new();
    DateTime _now = new(2026, 9, 28, 12, 0, 0, DateTimeKind.Utc);
    float _dist, _clock = -1f, _s1, _s2, _s3, _lastLapTime;
    float _replayDist, _replayClock, _replayLast;   // a replay shows laps of its own while the session stands still
    int _laps, _lastLap, _pendingLap = -1, _replayLaps;
    uint _seq;

    public GameState State = GameState.IngamePlaying;
    public bool OtherCar, Invalid, Frozen, EarlyTimerReset, TimerStartsAtLine;
    public int Recorded, Frames, Jumps;
    public readonly List<(int Lap, float Time, bool Valid, string? NotDriven, float? S1, float? S2, float? S3)> Completed = new();

    public void StartTimer() => _clock = 0f;
    public void StopTimer() => _clock = -1f;
    public void Jump(float metres) => _dist += metres;
    public int RecordedDuring(GameState state) => _recordedIn.TryGetValue(state, out var n) ? n : 0;

    /// <summary>Real seconds pass; the game moves on `rate` times as fast while it runs (not paused, not frozen).</summary>
    public void Run(float realSeconds, float rate = 1f)
    {
        for (int i = 0, n = (int)MathF.Round(realSeconds / Step); i < n; i++) Tick(rate);
    }

    void Tick(float rate)
    {
        _now = _now.AddSeconds(Step);
        if (State == GameState.IngameReplay)
        {
            _seq++;
            _replayClock += Step * rate;
            _replayDist += Speed * Step * rate;
            if (_replayDist >= Length) { _replayDist -= Length; _replayLaps++; _replayLast = _replayClock; _replayClock = 0f; }
            float rr = Length / (2f * MathF.PI), ra = 2f * MathF.PI * _replayDist / Length;
            Feed(new TelemetryData
            {
                SequenceNumber = _seq, GameState = State, LapsCompleted = _laps + 5 + _replayLaps,
                CurrentLapTime = _replayClock, LastLapTime = _replayLast, Speed = Speed, RPM = 6000f, Throttle = 1f,
                WorldPosition = new[] { rr * MathF.Cos(ra), 0f, rr * MathF.Sin(ra) },
            });
            return;
        }

        bool runs = !Frozen && State is GameState.IngamePlaying or GameState.IngameInMenuTimeTicking;
        bool moves = runs && rate > 0f;
        if (moves)
        {
            float dt = Step * rate;
            _seq++;
            if (_clock >= 0f) _clock += dt;
            _dist += Speed * dt;
            if (_pendingLap > 0 && --_pendingLap == 0) { _laps++; _pendingLap = -1; }
            if (_dist >= Length)
            {
                _dist -= Length;
                float over = _dist / Speed;
                if (_clock >= 0f)
                {
                    _lastLapTime = _clock - over;
                    _s3 = _lastLapTime - _s1 - _s2;
                    _clock = over;
                }
                else if (TimerStartsAtLine) { _clock = over; TimerStartsAtLine = false; }
                if (EarlyTimerReset) _pendingLap = 3; else _laps++;
                Invalid = false;
            }
            float into = _clock >= 0f ? _clock : 0f;
            if (_dist < Length / 3f) _s1 = into;
            else if (_dist < 2f * Length / 3f) _s2 = into - _s1;
        }
        else if (runs) _seq++;

        float r = Length / (2f * MathF.PI), a = 2f * MathF.PI * _dist / Length;
        Feed(new TelemetryData
        {
            SequenceNumber = _seq, GameState = State, ViewingOtherCar = OtherCar,
            LapsCompleted = _laps, CurrentLapTime = _clock, LastLapTime = _lastLapTime, LapInvalidated = Invalid,
            Sector1Time = _s1, Sector2Time = _s2, Sector3Time = _s3,
            Speed = moves ? Speed : 0f, RPM = 6000f, Throttle = 1f,
            WorldPosition = new[] { r * MathF.Cos(a), 0f, r * MathF.Sin(a) },
        });
    }

    /// <summary>As MainWindow: classify, stop at a replay, the lap-completed check, then the tracker.</summary>
    void Feed(TelemetryData t)
    {
        Frames++;
        _filter.Classify(t, _now);
        if (_filter.Recordable) { Recorded++; _recordedIn[State] = RecordedDuring(State) + 1; }
        if (_filter.Teleport) Jumps++;
        if (_filter.NotPlayer) { _tracker.Hold(); return; }
        if (t.LapsCompleted > _lastLap && t.LastLapTime > 0f)
        {
            var (s1, s2, s3) = _tracker.Sectors(t);
            Completed.Add((t.LapsCompleted, t.LastLapTime, _tracker.Valid, _tracker.NotDriven(t), s1, s2, s3));
            _tracker.LapCompleted();
        }
        _lastLap = t.LapsCompleted;
        _tracker.Track(t, _filter.Fresh, _filter.Teleport, _now);
    }
}

sealed class TestEngineerOutput : IEngineerOutput
{
    private readonly List<(int Lap, string Key)> _said;
    private readonly Func<int> _lap;

    public TestEngineerOutput(List<(int Lap, string Key)> said, Func<int> lap)
    {
        _said = said;
        _lap = lap;
    }

    public void Say(CoachMessage message)
    {
        foreach (var phrase in message.Phrases) _said.Add((_lap(), phrase.Key));
    }

    public List<StrategySnapshot> Snapshots { get; } = new();
    public List<string> Logs { get; } = new();

    public void AdviceReady(SetupAdvice advice) { }
    public void StrategyReady(StrategySnapshot snapshot) => Snapshots.Add(snapshot);
    public void Log(string text) => Logs.Add(text);
}

sealed class TestCoachOutput : ICornerCoachOutput
{
    public List<CoachMessage> Said { get; } = new();
    public List<string> Logs { get; } = new();
    public float Estimate(CoachMessage message) => 3f;
    public void Prepare(CoachMessage message) { }
    public void Say(CoachMessage message) => Said.Add(message);
    public void Cue(CueWord word) { }
    public void CueWindow(bool active) { }
    public void MapReady(TrackCornerMap map) { }
    public void Log(string text) => Logs.Add(text);
}

/// <summary>An air that never speaks: every question answered with the default (for the commentary's name test).</summary>
public class QuietAir : System.Reflection.DispatchProxy
{
    protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args) =>
        method != null && method.ReturnType.IsValueType && method.ReturnType != typeof(void)
            ? Activator.CreateInstance(method.ReturnType) : null;
}
