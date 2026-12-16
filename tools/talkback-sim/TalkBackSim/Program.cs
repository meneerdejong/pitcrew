// Talking back to the coaches on the voice-note button (TalkBack, SpeechRecognizer, CoachingEngine.TalkBack).
//
//   TalkBackSim --check                      the sentences as text: each must be understood as written below (exit 1 if not)
//   TalkBackSim --speech [--langs en,nl] [--voices M1,F2] [--noise 10] [--tail 0.2] [--threads 2] [--model DIR] [--keep DIR] [--only Ask1,Ask2]
//                                            the same sentences spoken by Supertonic, heard by Whisper, then understood:
//                                            how many come through, and how long Whisper takes (clean, and with engine noise
//                                            at --noise dB below the speech)
//   TalkBackSim --notes [--folder DIR] [--model DIR] [--lang nl]
//                                            the driver's own voice notes: none of them may be taken for a question (as heard
//                                            by Whisper in the app's language, and as the .txt the voice-notes tool wrote)
//   TalkBackSim --answers [--lang en]        Carlo's answer to every question in a few race situations
//   TalkBackSim --welcome [--db PATH] [--name NAME] [--langs en,nl]
//                                            Jack's welcome at start-up from a profile's database (read-only; default the
//                                            owner's profile), in each language
//   TalkBackSim "how much fuel?" [--lang en] one sentence
//   TalkBackSim --wake [--threshold 0.25] [--score 1.0] [--notes-folder DIR] [--quick]
//                                            the wake word: "hey Carlo, how much fuel?" spoken by Supertonic (clean and in engine
//                                            noise) through WakeWordService as a microphone would give it, the note it makes
//                                            heard by Whisper; and the false wakes on the driver's own notes, the coaches' lines
//                                            and a minute of engine noise (PITCREW_LOG_DIR set: the notes go to its folder)
//   TalkBackSim --ask "Jack, wat heb je gisteren gedaan?" [--lang nl] [--provider codex] [--name NAME]
//                                            a question for the AI as the app sends it: routing, the wait line, the answer
//                                            with the coach's tools and the time it took (real provider: costs its tokens)
//
// Whisper: the model the app uses for the language (SpeechRecognizer.ModelFor: small for French and Korean, base for the
// rest), from Debug\whisper\sherpa-onnx-whisper-base (or -small) next to the App folder, else the app's own download
// (%LOCALAPPDATA%\PitCrew\Speech\whisper-base). --model DIR: that folder for every language (base-encoder.int8.onnx,
// base-decoder.int8.onnx, base-tokens.txt or another Whisper's).
using System.Diagnostics;
using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Setup;
using PitCrewSharp.Core.Strategy;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

string? Arg(string name) { int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }

Console.OutputEncoding = System.Text.Encoding.UTF8;
if (args.Contains("--check")) return Check();
if (args.Contains("--speech")) return await Speech();
if (args.Contains("--notes")) return Notes();
if (args.Contains("--answers")) return Answers(Arg("--lang") ?? "en");
if (args.Contains("--engine")) return Engine();
if (args.Contains("--welcome")) return Welcome();
if (args.Contains("--button")) return await Button();
if (args.Contains("--wake")) return await Wake();
if (Arg("--ask") is { } asked) return await AskAi(asked, Arg("--lang") ?? "en", Arg("--provider"));
if (args.Length > 0 && !args[0].StartsWith("--"))
{
    var r = TalkBack.Understand(args[0], Arg("--lang") ?? "en");
    Console.WriteLine($"\"{TalkBack.Normalize(args[0])}\" -> {Describe(r)}");
    return 0;
}
Console.WriteLine("usage: TalkBackSim --check | --speech | --notes | --answers | \"sentence\" [--lang en]");
return 1;

static string Describe(TalkBackRequest? r) =>
    r == null ? "note"
    : r.Ask == TalkBackAsk.BrakePoint
        ? $"BrakePoint{(r.Corner is { } bc ? $" {bc.Kind}{(bc.Number is int bn ? " " + bn : "")}" : "")}{(r.Coach.Length > 0 ? " to " + r.Coach : "")}"
    : r.Setup is { } f ? $"Setup {f.Kind} {(f.Params.Count == 0 ? "last" : string.Join("+", f.Params))}{(f.Axle != PitCrewSharp.Core.Setup.Axle.Both ? " " + f.Axle : "")}"
    : r.Corner is { } c ? $"Corner {c.Kind}{(c.Number is int n ? " " + n : "")}{(r.Coach.Length > 0 ? " to " + r.Coach : "")}"
    : r.Race is { } race ? "Race" + string.Concat(new[]
        {
            race.Laps is int l ? $" laps={l}" : "", race.Minutes is int m ? $" minutes={m}" : "",
            race.MandatoryStops is int s ? $" stops={s}" : "", race.TyreChange == true ? " tyres" : "",
            race.Refuelling is bool rf ? $" refuel={rf.ToString().ToLowerInvariant()}" : "",
            race.Weather is { } w ? $" {w}{(race.WeatherLap is int wl ? "@" + wl : "")}" : "",
            race.FuelMultiplier is float fm ? $" fuel={fm.ToString(System.Globalization.CultureInfo.InvariantCulture)}" : "",
            race.TyreWearMultiplier is float tw ? $" wear={tw.ToString(System.Globalization.CultureInfo.InvariantCulture)}" : "",
        })
    : $"{r.Ask}{(r.Coach.Length > 0 ? " to " + r.Coach : "")}{(r.Everyone ? " to everyone" : "")}";

// ── The sentences ───────────────────────────────────────────────────────────────────────────

int Check()
{
    int bad = 0, n = 0;
    foreach (var c in Cases.All)
    {
        n++;
        var r = TalkBack.Understand(c.Text, c.Lang);
        string got = Describe(r), want = c.Expect;
        if (got == want) continue;
        bad++;
        Console.WriteLine($"FAIL [{c.Lang}] \"{c.Text}\": {got}, expected {want}");
    }
    // The examples the settings hint gives (x.talkback_hint), in every language: each one must be understood as it is written
    foreach (var lang in new[] { "en", "nl", "de", "fr", "es", "it", "pl", "ko", "ru", "pt" })
    {
        LocalizationService.Instance.SetLanguage(lang);
        var hint = L.Get("x.talkback_hint");
        foreach (System.Text.RegularExpressions.Match ex in System.Text.RegularExpressions.Regex.Matches(hint, "[\"„«“]\\s?([^\"“”»]+?)\\s?[\"“”»]"))
        {
            n++;
            string example = ex.Groups[1].Value.Trim();
            if (TalkBack.Understand(example, lang) != null) continue;
            bad++;
            Console.WriteLine($"FAIL [{lang}] the hint's example \"{example}\" is not understood");
        }
    }
    LocalizationService.Instance.SetLanguage("en");

    // Anything no rule answers goes to the AI when a provider is set (24 October 2026, the owner: a note only without one);
    // a coach talked about answers; a single word or a ramble stays a note
    var aiCases = new (string Lang, string Text, string? Coach)[]
    {
        ("en", "What's the track record here?", ""),
        ("en", "Carlo, which car is fastest in a straight line?", "Carlo"),
        ("en", "Jack, should I use more kerb in the chicane?", "Jack"),
        ("en", "Why did Carlo call me in?", "Carlo"),
        ("en", "Did Fred see that overtake?", "Fred"),
        ("en", "You said box but I had fuel?", ""),
        ("en", "The spotter audio is broken.", ""),
        ("en", "What?", null),
        ("en", string.Join(' ', Enumerable.Repeat("and then", 21)), null),
        ("nl", "Wat is het baanrecord hier?", ""),
        ("nl", "Waarom zei Carlo dat?", "Carlo"),
        ("nl", "Fred, hoef hij is vijf, gevijf.", "Fred"),
        ("nl", "Goorlo, hoeveel is 5?", ""),
        ("nl", "Jack, hoeveel is VVV?", "Jack"),
        ("pl", "Jak było w pierwszym zakręcie", ""),
        ("de", "Wie ist der Streckenrekord hier?", ""),
        ("fr", "Quel est le record de la piste ?", ""),
        ("ko", "여기 코스 레코드가 뭐야?", ""),
        // What the owner asked on 24 October 2026 (in the menu, Codex set up), as Whisper heard it
        ("nl", "Carlo, wat gaan we vandaag doen?", "Carlo"),
        ("nl", "Carlos, Carlos, wat gaan we vandaag doen?", "Carlo"),
        ("nl", "Jack, wat heb jij gisteren gedaan?", "Jack"),
        ("nl", "Jack, wat heb jij geestegd aan?", "Jack"),
        ("nl", "Vret, heb je nog mooie wedstrijden gezien aan Vloep weekend?", "Fred"),
        ("en", "Carlo, what are we doing today?", "Carlo"),
    };
    foreach (var (lang, text, coach) in aiCases)
    {
        n++;
        string? got = TalkBack.AiQuestion(text, lang);
        if (got == coach) continue;
        bad++;
        Console.WriteLine($"FAIL [{lang}] AI \"{text}\": {got ?? "note"}, expected {coach ?? "note"}");
    }

    // A note a wake word started: the wake phrase as Whisper wrote it goes (the owner's notes of 24 October 2026), and what is
    // left is understood with the coach's name in front, as MainWindow.TalkBack does it
    var wakeCases = new (string Heard, string Coach, string Left, string? Expect)[]
    {
        ("Hekarlo, resplan aanpassen lengte 20 gronden.", "Carlo", "resplan aanpassen lengte 20 gronden.", "Race laps=20"),
        ("Hekarlow, set-resplan denkde op 20 gronden.", "Carlo", "set-resplan denkde op 20 gronden.", "Race laps=20"),
        ("Hek alho, hoe is het weer?", "Carlo", "hoe is het weer?", "Weather to Carlo"),
        ("Ej Jack, hoe gaat vandaag?", "Jack", "hoe gaat vandaag?", null),
        ("Hef Red, ik bedoel de echte laatste race die Max gereden heeft.", "Fred", "ik bedoel de echte laatste race die Max gereden heeft.", null),
        ("Hey Fred, hoe heeft Max verstappen uitgedaan?", "Fred", "hoe heeft Max verstappen uitgedaan?", null),
        ("hekalo", "Carlo", "", null),
        ("Hoeveel brandstof hebben we nog?", "Carlo", "Hoeveel brandstof hebben we nog?", "Fuel to Carlo"),
        ("Hey Carlo, bij volgende race heeft een lengte van 20 gronden.", "Carlo", "bij volgende race heeft een lengte van 20 gronden.", "Race laps=20"),
    };
    foreach (var (heard, coach, rest, expect) in wakeCases)
    {
        n++;
        string got = TalkBack.WithoutWakePhrase(heard, coach, "nl");
        string said = got.Length == 0 ? coach : TalkBack.CoachSpokenTo(got, "nl") == null ? $"{coach}, {got}" : got;
        string? understood = expect == null ? null : Describe(TalkBack.Understand(said, "nl"));
        if (got == rest && understood == expect) continue;
        bad++;
        Console.WriteLine($"FAIL wake \"{heard}\": left \"{got}\" (expected \"{rest}\"), understood {understood ?? "-"} (expected {expect ?? "-"})");
    }
    n++;
    if (TalkBack.FirstSentences("The record is 1:32.4. It was set in 2019. Anything else?", 2) != "The record is 1:32.4. It was set in 2019.")
    {
        bad++;
        Console.WriteLine("FAIL an AI answer cut to two sentences");
    }
    Console.WriteLine(bad == 0 ? $"OK: all {n} sentences understood as expected" : $"{bad} of {n} wrong");
    return bad == 0 ? 0 : 1;
}

// ── Spoken by Supertonic, heard by Whisper ─────────────────────────────────────────────────

async Task<int> Speech()
{
    var langs = (Arg("--langs") ?? "en,nl").Split(',');
    var voices = (Arg("--voices") ?? "M1,F2").Split(',');
    float noiseDb = float.TryParse(Arg("--noise"), System.Globalization.CultureInfo.InvariantCulture, out var nd) ? nd : 10f;
    // Silence after the speech, in seconds: the driver lets go of the button a moment after the last word (or right on it).
    // SpeechRecognizer puts a second of its own after it, as in the app.
    float tail = float.TryParse(Arg("--tail"), System.Globalization.CultureInfo.InvariantCulture, out var tl) ? tl : 0.2f;
    int threads = int.TryParse(Arg("--threads"), out var th) ? th : 2;
    string? keep = Arg("--keep");
    if (keep != null) Directory.CreateDirectory(keep);

    var voicesDir = FindUp("Voices", d => Directory.Exists(Path.Combine(d, "supertonic-3")))
                    ?? throw new DirectoryNotFoundException("No Voices folder with supertonic-3");
    using var tts = new SpeechEngine(Path.Combine(voicesDir, "supertonic-3"), Path.Combine(voicesDir, "espeak-ng-data"));

    var rng = new Random(7);
    int total = 0;
    foreach (var lang in langs)
    {
        // --only Ask1,Ask2: just the cases expected as those (TextOnly ones too), for a new set of sentences
        var only = Arg("--only")?.Split(',');
        var cases = Cases.All.Where(c => c.Lang == lang && (only == null ? !c.TextOnly : only.Any(o => c.Expect.StartsWith(o)))).ToList();
        if (cases.Count == 0) continue;
        using var asr = new SpeechRecognizer(ModelFolder(lang)) { Threads = threads };
        asr.OnDiagnostic += m => { if (m.Contains("loaded") || m.Contains("not loaded")) Console.WriteLine("  " + m); };
        if (!asr.IsInstalled(lang)) { Console.WriteLine($"No Whisper in {asr.FolderFor(lang)}"); return 1; }
        foreach (var noisy in new[] { false, true })
        {
            int right = 0, count = 0, falseAsk = 0, missed = 0;
            var times = new List<long>();
            foreach (var voice in voices)
                foreach (var c in cases)
                {
                    var audio = await tts.SynthesizeAsync(c.Text, SpeechEngine.SupertonicVoice(voice), lang, 1.0f);
                    if (audio == null) { Console.WriteLine($"  no audio for \"{c.Text}\""); continue; }
                    var samples = WithLeadIn(audio.Samples, audio.SampleRate, tail);
                    if (noisy) samples = AddEngineNoise(samples, audio.SampleRate, noiseDb, rng);
                    if (keep != null)
                        File.WriteAllBytes(Path.Combine(keep, $"{lang}_{voice}_{(noisy ? "noise" : "clean")}_{count:00}.wav"),
                            new SpeechAudio(samples, audio.SampleRate).ToWav());
                    var sw = Stopwatch.StartNew();
                    var heard = asr.Transcribe(samples, audio.SampleRate, lang);
                    times.Add(sw.ElapsedMilliseconds);
                    var got = Describe(TalkBack.Understand(heard, lang));
                    count++;
                    if (got == c.Expect) { right++; continue; }
                    if (c.Expect == "note") falseAsk++;
                    else if (got == "note") missed++;
                    Console.WriteLine($"  [{lang} {voice}{(noisy ? " noise" : "")}] \"{c.Text}\" heard \"{heard}\": {got}, expected {c.Expect}");
                }
            times.Sort();
            Console.WriteLine($"{lang} {(noisy ? $"noise {noiseDb:0} dB" : "clean")}: {right}/{count} right ({missed} questions became a note, " +
                              $"{falseAsk} notes became a question; {count - right - missed - falseAsk} other), Whisper median " +
                              $"{times[times.Count / 2]} ms, max {times[^1]} ms");
            total += count - right;
        }
    }
    return 0;
}

/// <summary>A quarter of a second of nothing first: the button goes down a moment before the driver speaks.</summary>
static float[] WithLeadIn(float[] samples, int rate, float tail = 0.2f)
{
    var result = new float[samples.Length + rate / 4 + (int)(rate * tail)];
    Array.Copy(samples, 0, result, rate / 4, samples.Length);
    return result;
}

/// <summary>
/// An engine and the road in the microphone: brown noise (most of its energy low, like a car) plus a hum that follows the
/// revs, <paramref name="belowDb"/> below the loudness of the speech.
/// </summary>
static float[] AddEngineNoise(float[] speech, int rate, float belowDb, Random rng)
{
    double rms = Math.Sqrt(speech.Select(s => (double)s * s).Where(v => v > 1e-6).DefaultIfEmpty(1e-4).Average());
    var noise = new float[speech.Length];
    double brown = 0, phase = 0;
    for (int i = 0; i < noise.Length; i++)
    {
        brown = Math.Clamp(brown * 0.995 + (rng.NextDouble() * 2 - 1) * 0.1, -1, 1);
        double hz = 110 + 30 * Math.Sin(2 * Math.PI * i / (rate * 1.7));
        phase += 2 * Math.PI * hz / rate;
        noise[i] = (float)(brown + 0.3 * Math.Sin(phase) + 0.15 * Math.Sin(2 * phase));
    }
    double nrms = Math.Sqrt(noise.Select(s => (double)s * s).Average());
    double gain = rms / nrms * Math.Pow(10, -belowDb / 20);
    var mixed = new float[speech.Length];
    for (int i = 0; i < mixed.Length; i++) mixed[i] = Math.Clamp((float)(speech[i] + noise[i] * gain), -1f, 1f);
    return mixed;
}

// ── The driver's own notes ──────────────────────────────────────────────────────────────

int Notes()
{
    string folder = Arg("--folder") ?? VoiceNoteService.Folder;
    string lang = Arg("--lang") ?? "nl";
    var wavs = Directory.Exists(folder) ? Directory.GetFiles(folder, "*.wav").OrderBy(f => f).ToList() : new List<string>();
    if (wavs.Count == 0) { Console.WriteLine($"No notes in {folder}"); return 1; }
    using var asr = new SpeechRecognizer(ModelFolder(lang));
    if (!asr.IsInstalled(lang)) { Console.WriteLine($"No Whisper in {asr.FolderFor(lang)}"); return 1; }

    int asked = 0;
    var times = new List<long>();
    foreach (var wav in wavs)
    {
        var (rate, samples) = ReadWav(wav);
        string turbo = File.Exists(Path.ChangeExtension(wav, ".txt")) ? File.ReadAllText(Path.ChangeExtension(wav, ".txt")).Trim() : "";
        var results = new List<string>();
        foreach (var l in new[] { "nl", "en" })
        {
            var sw = Stopwatch.StartNew();
            // As the app does it: only a note of a few seconds is listened to (VoiceNoteService.AskMaxLength).
            string heard = samples.Length <= rate * VoiceNoteService.AskMaxLength.TotalSeconds ? asr.Transcribe(samples, rate, l) : "(too long to be a question)";
            times.Add(sw.ElapsedMilliseconds);
            var r = TalkBack.Understand(heard, l);
            if (r != null) asked++;
            results.Add($"{l}: \"{heard}\" -> {Describe(r)}");
        }
        foreach (var l in new[] { "nl", "en" })
        {
            var r = TalkBack.Understand(turbo, l);
            if (r != null) asked++;
            results.Add($"turbo as {l} -> {Describe(r)}");
        }
        Console.WriteLine($"── {Path.GetFileNameWithoutExtension(wav)} ({samples.Length / (double)rate:0.0} s) turbo: \"{turbo}\"");
        foreach (var line in results) Console.WriteLine("   " + line);
    }
    times.Sort();
    Console.WriteLine(asked == 0 ? $"OK: none of the {wavs.Count} notes became a question" : $"{asked} readings of a note became a question");
    Console.WriteLine($"Whisper on a note: median {times[times.Count / 2]} ms, max {times[^1]} ms");
    return asked == 0 ? 0 : 1;
}

static (int Rate, float[] Samples) ReadWav(string path)
{
    using var reader = new NAudio.Wave.AudioFileReader(path);
    var all = new List<float>();
    var buffer = new float[reader.WaveFormat.SampleRate * reader.WaveFormat.Channels];
    int n;
    while ((n = reader.Read(buffer, 0, buffer.Length)) > 0)
        for (int i = 0; i < n; i += reader.WaveFormat.Channels) all.Add(buffer[i]);
    return (reader.WaveFormat.SampleRate, all.ToArray());
}

// ── Carlo's answers ─────────────────────────────────────────────────────────────────────

int Answers(string lang)
{
    LocalizationService.Instance.SetLanguage(lang);
    var responses = new ResponseManager();
    responses.SetLanguage(lang);
    var phrases = new CarloPhrases(responses);
    var stop = new PlannedStop { Lap = 14, FuelToAdd = 32, ChangeTyres = true, Compound = CompoundKind.Medium };
    var situations = new (string Name, TalkBackFacts Facts)[]
    {
        ("race, lap 9 of 20, a stop to come", new TalkBackFacts
        {
            InCar = true, Race = true, FuelLitres = 23.4f, LitresPerLap = 2.6f, LapsToGo = 11.4f, LapInProgress = 9,
            PlanKnown = true, NextStop = stop, NextStopWork = new StopWork(32, true, CompoundKind.Medium, 2.6f),
            Position = 4, Cars = 18, GapAhead = 1.43f, NameAhead = "Lars Hendriks", GapBehind = 0.62f, NameBehind = "Tom Smith",
            // The chat questions (TalkBack.Chat): tyres, brakes, weather, damage, laps, the leader, the setup
            TyreFront = 84.6f, TyreRear = 91.2f, TyreWear = 0.12f, PressureFront = 182.4f, PressureRear = 178.9f,
            // "what can this car do?": a GT3 with downforce (CarLimits)
            CarGripSlow = 1.79f, CarGripFast = 1.94f, CarBrakeSlow = 1.58f, CarBrakeFast = 1.76f, CarDownforce = true,
            // ...and on this track: the lap its limits allow next to the quick laps (IdealLap, 11 Nov 2026)
            CarTrackLap = 95.84f, CarTrackQuick = 97.31f,
            // "when do I shift?": the low gears to the limiter, from fourth up at 8700 (CarPower)
            Shift = new ShiftPlan(ShiftPlanKind.FromGear, 4, 8700, 0),
            BrakeFront = 612, BrakeRear = 488, Rain = 0.08f, RainTrend = 1, TrackTemp = 27.4f, AirTemp = 18.2f,
            DamageAero = 0.11f, DamageSuspension = 0.31f, DamageEngine = 0, DamageBrakes = 0,
            LastLap = 97.814f, BestLap = 97.402f, RecentAverage = 97.9f, AheadLastLap = 98.3f, Leader = "Max Verstappen",
            SetupChange = new PitCrewSharp.Core.Setup.SetupChange(PitCrewSharp.Core.Setup.SetupParam.AntiRollBar,
                PitCrewSharp.Core.Setup.Axle.Front, PitCrewSharp.Core.Setup.Adjust.Down, PitCrewSharp.Core.Setup.Symptom.Understeer, 1.5f, 1),
            SetupAdviceReady = true,
        }),
        // The car's own numbers (CarLimits, 10 Nov 2026): a road tyre at 52 degrees is at work, and Carlo knows where this car runs
        ("practice in a car with its own measured range: road tyres at 52 degrees are not cold", new TalkBackFacts
        {
            InCar = true, FuelLitres = 30, LitresPerLap = 2.6f, LapInProgress = 5, Position = 1, Cars = 1,
            TyreFront = 52, TyreRear = 55, TyresCold = 35, TyresHot = 110, TyreWorkLow = 38.5f, TyreWorkHigh = 62.4f,
            PressureFront = 204.1f, PressureRear = 206.3f, PressureWorkFrontLow = 190.8f, PressureWorkFrontHigh = 225.8f,
            PressureWorkRearLow = 192.9f, PressureWorkRearHigh = 226.2f, LastLap = 101.2f, BestLap = 100.8f, RecentAverage = 101.6f,
            // "what can this car do?": a road car without downforce, not measured at 200 km/h on the brakes
            CarGripSlow = 1.04f, CarGripFast = 1.05f, CarBrakeSlow = 1.11f, CarDownforce = false,
            // "when do I shift?": an engine past its best before the limiter, one number for every gear
            Shift = new ShiftPlan(ShiftPlanKind.One, 0, 6300, 0),
        }),
        ("race, leading, cold tyres, hot brakes, heavy rain easing, no damage", new TalkBackFacts
        {
            InCar = true, Race = true, FuelLitres = 40, LitresPerLap = 2.4f, LapsToGo = 14, LapInProgress = 3, Position = 1, Cars = 12,
            GapBehind = 2.1f, NameBehind = "Anna de Vries", TyreFront = 52, TyreRear = 55, PressureFront = 26.4f, PressureRear = 25.9f,
            BrakeFront = 940, BrakeRear = 700, Rain = 0.62f, RainTrend = -1, TrackTemp = 14, AirTemp = 12, Compound = CompoundKind.Wet,
            DamageAero = 0, DamageSuspension = 0, DamageEngine = 0, DamageBrakes = 0, LastLap = 101.2f, BestLap = 101.2f, RecentAverage = 101.6f,
            Shift = new ShiftPlan(ShiftPlanKind.Limiter, 0, 0, 0),
        }),
        ("practice, dry, rain told for lap 12, nothing measured for the setup", new TalkBackFacts
        {
            InCar = true, FuelLitres = 30, LitresPerLap = 2.6f, TimeLeft = 900, LapInProgress = 4, Position = 2, Cars = 9,
            TyreFront = 120, TyreRear = 98, Rain = 0, TrackTemp = 31, AirTemp = 24, ForecastRainLap = 12,
            LastLap = 98.9f, BestLap = 97.6f, RecentAverage = 98.4f, FastestTime = 97.1f, FastestName = "Okafor",
            Shift = new ShiftPlan(ShiftPlanKind.Spread, 0, 7300, 7000),
        }),
        ("race, timed, 6 min left, enough fuel, leading", new TalkBackFacts
        {
            InCar = true, Race = true, FuelLitres = 9.8f, LitresPerLap = 2.4f, LapsToGo = 3.6f, TimeLeft = 350, LapInProgress = 21,
            PlanKnown = true, Position = 1, Cars = 12, GapBehind = 3.2f, NameBehind = "Anna de Vries", FastestTime = 96.8f, FastestIsYou = true,
        }),
        ("race, short of fuel, rain coming", new TalkBackFacts
        {
            InCar = true, Race = true, FuelLitres = 10, LitresPerLap = 2.5f, LapsToGo = 5.2f, LapInProgress = 15, Position = 5, Cars = 12,
            GapAhead = 0.9f, NameAhead = "Ruiz", AheadLastLap = 98.6f, LastLap = 98.2f, Rain = 0.14f,
        }),
        ("race, chasing a slower car, drying on inters", new TalkBackFacts
        {
            InCar = true, Race = true, FuelLitres = 30, LitresPerLap = 2.5f, LapsToGo = 8, LapInProgress = 12, Position = 3, Cars = 12,
            GapAhead = 0.9f, NameAhead = "Ruiz", AheadLastLap = 98.6f, LastLap = 98.2f, GapBehind = 0.7f, NameBehind = "Smith",
            Rain = 0.01f, Compound = CompoundKind.Inter, FastestTime = 97.9f, FastestName = "Ruiz", BestLap = 98.1f,
        }),
        ("race, defending, damp", new TalkBackFacts
        {
            InCar = true, Race = true, FuelLitres = 30, LitresPerLap = 2.5f, LapsToGo = 10, LapInProgress = 10, Position = 6, Cars = 12,
            GapAhead = 3f, NameAhead = "Ruiz", GapBehind = 0.5f, NameBehind = "Smith", Rain = 0.03f,
        }),
        ("race, box this lap", new TalkBackFacts
        {
            InCar = true, Race = true, FuelLitres = 3.1f, LitresPerLap = 2.6f, LapsToGo = 6.5f, LapInProgress = 14,
            PlanKnown = true, NextStop = stop, NextStopWork = new StopWork(18, false, CompoundKind.Unknown, 2.6f),
            Position = 7, Cars = 7, GapAhead = 4.0f,
        }),
        ("race, first lap, nothing measured", new TalkBackFacts { InCar = true, Race = true, FuelLitres = 60, LapsToGo = 19.8f, LapInProgress = 1, Position = 9, Cars = 20 }),
        ("practice, 12 minutes left", new TalkBackFacts { InCar = true, FuelLitres = 40, LitresPerLap = 2.8f, TimeLeft = 725, LapInProgress = 5, Position = 3, Cars = 9 }),
        ("in the menu", new TalkBackFacts()),
    };
    var asks = new[] { TalkBackAsk.Fuel, TalkBackAsk.LapsLeft, TalkBackAsk.NextStop, TalkBackAsk.Gap, TalkBackAsk.GapAhead, TalkBackAsk.GapBehind, TalkBackAsk.Position,
        TalkBackAsk.Tyres, TalkBackAsk.TyrePressures, TalkBackAsk.CarLimits, TalkBackAsk.ShiftPoints, TalkBackAsk.Brakes, TalkBackAsk.Weather, TalkBackAsk.Damage, TalkBackAsk.LastLap,
        TalkBackAsk.BestLap, TalkBackAsk.Pace, TalkBackAsk.Leader, TalkBackAsk.SetupAdvice, TalkBackAsk.PushOrSave, TalkBackAsk.FastestLap,
        TalkBackAsk.TyreChoice };
    int empty = 0;
    foreach (var (name, facts) in situations)
    {
        Console.WriteLine($"── {name}");
        foreach (var ask in asks)
        {
            var msg = TalkBack.CarloAnswer(ask, facts);
            var text = phrases.Text(msg);
            if (text.Length == 0) empty++;
            Console.WriteLine($"   {ask,-10} {string.Join("+", msg.Phrases.Select(p => p.Key)),-40} {(text.Length > 0 ? text : "(NO TEXT)")}");
        }
    }
    foreach (var coach in new[] { "Jack", "Carlo", "Fred" })
        foreach (var key in new[] { "talk_quiet", "talk_again", "talk_thanks", "talk_radio_check", "talk_happy", "talk_mute_ok", "talk_mute_none", "talk_mute_cant", "talk_ai_wait" })
        {
            var text = responses.GetRandomResponse(coach, key);
            if (string.IsNullOrEmpty(text)) empty++;
            Console.WriteLine($"   {coach,-6} {key,-12} {text}");
        }
    Console.WriteLine(empty == 0 ? "OK: every answer has a text" : $"{empty} answers without a text");
    return empty == 0 ? 0 : 1;
}

// ── The coaching engine: a race frame, the answers and a quiet lap ─────────────────────

int Engine()
{
    LocalizationService.Instance.SetLanguage("en");
    // What the driver tells Carlo about the setup is saved per car: into a scratch file, not the driver's own.
    var overrides = Path.Combine(Path.GetTempPath(), $"talkback-sim-overrides-{Guid.NewGuid():N}.json");
    CoachingEngine.CarloOverridesPath = overrides;
    var responses = new ResponseManager();
    responses.SetLanguage("en");
    var engine = new CoachingEngine(responses, new TtsService()) { TtsEnabled = true };
    var said = new List<(string Persona, string Text)>();
    engine.OnCoachMessage += (_, e) => said.Add((e.Persona, e.Message));
    int bad = 0;
    void Expect(bool ok, string what) { if (!ok) bad++; Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}"); }

    var t = new PitCrewSharp.Core.Models.TelemetryData
    {
        GameState = PitCrewSharp.Core.SharedMemory.GameState.IngamePlaying,
        SessionState = PitCrewSharp.Core.SharedMemory.SessionState.Race,
        RaceState = PitCrewSharp.Core.SharedMemory.RaceState.Racing,
        TrackName = "Spa", CarName = "Test GT3", CarClass = "GT3", TrackLength = 7000, LapDistance = 1400,
        LapsCompleted = 8, CurrentLap = 9, LapsInEvent = 20, FuelLevel = 0.234f, FuelCapacity = 100, Position = 4, NumParticipants = 3,
        SplitTimeAhead = 1.43f, SplitTimeBehind = 0.62f, PlayerName = "Driver",
        Participants = new[]
        {
            new PitCrewSharp.Core.Models.ParticipantData { IsActive = true, Name = "Lars Hendriks", RacePosition = 3 },
            new PitCrewSharp.Core.Models.ParticipantData { IsActive = true, Name = "Driver", RacePosition = 4 },
            new PitCrewSharp.Core.Models.ParticipantData { IsActive = true, Name = "Tom Smith", RacePosition = 5 },
        },
    };
    engine.OnSessionStart(t, "Automobilista 2");
    engine.AnalyzeTelemetry(t);
    said.Clear();

    // Japanese text must reach the intended coach and produce a localized answer using the race frame.
    LocalizationService.Instance.SetLanguage("ja");
    responses.SetLanguage("ja");
    bool Japanese(string text) => System.Text.RegularExpressions.Regex.IsMatch(text, @"[\u3040-\u30ff\u3400-\u9fff]");
    var jaFuel = TalkBack.Understand("カルロ燃料はあとどれくらい？", "ja");
    var jaFuelAnswer = jaFuel is { Ask: TalkBackAsk.Fuel, Coach: "Carlo" } ? engine.AnswerQuestion(jaFuel.Ask) : "";
    Expect(Japanese(jaFuelAnswer) && said.LastOrDefault().Persona == "Carlo", "Japanese fuel question reaches Carlo and gets a Japanese answer");
    var jaJack = TalkBack.Understand("ジャック調子はどう？", "ja");
    var jaJackAnswer = jaJack is { Ask: TalkBackAsk.HowAmIDoing, Coach: "Jack" } ? engine.AskJack(jaJack) : "";
    Console.WriteLine($"     Japanese Jack request: {jaJack}; answer: {jaJackAnswer}");
    Expect(Japanese(jaJackAnswer) && said.LastOrDefault().Persona == "Jack", "Japanese driving question reaches Jack and gets a Japanese answer");
    var jaFred = TalkBack.Understand("フレッドレースの況は？", "ja");
    var jaFredAnswer = jaFred is { Ask: TalkBackAsk.RaceStatus, Coach: "Fred" } ? engine.AskFred(jaFred) : "";
    Expect(Japanese(jaFredAnswer) && said.LastOrDefault().Persona == "Fred", "Japanese race question reaches Fred and gets a Japanese answer");
    LocalizationService.Instance.SetLanguage("en");
    responses.SetLanguage("en");
    said.Clear();

    var fuel = engine.AnswerQuestion(TalkBackAsk.Fuel);
    Console.WriteLine($"     Carlo on fuel: {fuel}");
    Expect(fuel.Contains("23 litres"), "Carlo says the litres in the tank (usage not measured yet)");
    var gap = engine.AnswerQuestion(TalkBackAsk.Gap);
    Console.WriteLine($"     Carlo on the gaps: {gap}");
    Expect(gap.Contains("Hendriks") && gap.Contains("Smith") && !gap.Contains("Lars"), "the gaps by surname, from the game's split times");
    // Last: no split behind (LMU gives -1), nobody with a higher position.
    var (pos, behindGap) = (t.Position, t.SplitTimeBehind);
    t.Position = 6; t.SplitTimeBehind = -1;
    t.Participants[1].RacePosition = 6;
    engine.AnalyzeTelemetry(t);
    var last = engine.AnswerQuestion(TalkBackAsk.GapBehind);
    Console.WriteLine($"     Carlo in last place: {last}");
    Expect(last.StartsWith("Nobody behind"), "nobody behind in last place");
    (t.Position, t.SplitTimeBehind, t.Participants[1].RacePosition) = (pos, behindGap, pos);
    engine.AnalyzeTelemetry(t);
    var laps = engine.AnswerQuestion(TalkBackAsk.LapsLeft);
    Console.WriteLine($"     Carlo on laps: {laps}");
    Expect(laps.Contains("11") || laps.Contains("12"), "laps to go from the game's race length");
    Expect(said.Count == 4 && said.All(s => s.Persona == "Carlo"), "every answer is shown as Carlo's line");

    said.Clear();
    var ack = engine.SetQuiet(new[] { "Jack" }, quiet: true);
    Console.WriteLine($"     Jack: {ack}");
    Expect(ack.Length > 0 && engine.IsQuiet("Jack") && !engine.IsQuiet("Carlo"), "Jack keeps quiet, Carlo does not");
    Expect(engine.QuietCoaches().SequenceEqual(new[] { "Jack" }), "the quiet coaches: Jack");
    t.LapDistance = 6900;
    engine.AnalyzeTelemetry(t);
    Expect(engine.IsQuiet("Jack"), "still quiet at the end of the lap");
    t.LapsCompleted = 9; t.LapDistance = 1500;
    engine.AnalyzeTelemetry(t);
    Expect(!engine.IsQuiet("Jack"), "talking again one lap later");

    engine.SetQuiet(new[] { "Fred" }, quiet: true);
    Expect(engine.IsQuiet("Fred"), "Fred keeps quiet");
    var back = engine.SetQuiet(engine.QuietCoaches(), quiet: false);
    Console.WriteLine($"     Fred: {back}");
    Expect(back.Length > 0 && !engine.IsQuiet("Fred"), "Fred may talk again");

    Expect(engine.SayAgain("Jack", "Brake at the 100 board.") && said.Last() == ("Jack", "Brake at the 100 board."), "a line said again in its coach's voice");

    // Talking with the coaches (TalkBack.Chat, 23-24 October 2026): reactions, Fred on the race, Jack and Carlo on questions
    TalkBackRequest Ask(TalkBackAsk a, string coach = "") => new(a, coach, false, a.ToString());
    said.Clear();
    var thanks = engine.React(Ask(TalkBackAsk.Thanks), lastCoach: "Carlo");
    Console.WriteLine($"     thanks after Carlo spoke: {said.LastOrDefault()}");
    Expect(thanks.Length > 0 && said.Last().Persona == "Carlo", "\"thanks\" goes to the coach who spoke last");
    var check = engine.React(Ask(TalkBackAsk.RadioCheck, "Fred"), lastCoach: "Carlo");
    Console.WriteLine($"     radio check to Fred: {said.LastOrDefault()}");
    Expect(check.Length > 0 && said.Last().Persona == "Fred", "a radio check to Fred: Fred answers");
    var tired = engine.React(Ask(TalkBackAsk.Tired, "Fred"), lastCoach: "");
    Console.WriteLine($"     tired, to Fred: {said.LastOrDefault()}");
    Expect(tired.Length > 0 && said.Last().Persona == "Jack", "\"I'm tired\" to Fred: Fred has no line for it, Jack takes it");
    var race = engine.AskFred(Ask(TalkBackAsk.RaceStatus, "Fred"));
    Console.WriteLine($"     Fred on the race: {race}");
    Expect(race.Length > 0 && said.Last().Persona == "Fred", "Fred on how the race goes");
    var doing = engine.AskJack(Ask(TalkBackAsk.HowAmIDoing, "Jack"));
    Console.WriteLine($"     Jack, how am I doing (no lap yet): {doing}");
    Expect(doing.Length > 0 && said.Last().Persona == "Jack", "Jack answers \"how am I doing?\" before the first lap");
    t.TyreTempCenter = new[] { 84f, 86f, 92f, 90f };
    t.BrakeTemp = new[] { 610f, 620f, 480f, 470f };
    t.RainDensity = 0.3f; t.TrackTemp = 24; t.AmbientTemp = 17;
    engine.AnalyzeTelemetry(t);
    var tyres = engine.AnswerQuestion(TalkBackAsk.Tyres);
    Console.WriteLine($"     Carlo on the tyres: {tyres}");
    Expect(tyres.Contains("85") && tyres.Contains("91"), "Carlo's tyre answer from the frame (front and rear average)");
    var weather = engine.AnswerQuestion(TalkBackAsk.Weather);
    Console.WriteLine($"     Carlo on the weather: {weather}");
    Expect(weather.Contains("rain", StringComparison.OrdinalIgnoreCase) && weather.Contains("24"), "Carlo's weather answer: rain now and the track temperature");
    engine.OnLapCompleted(98.4f, 98.4f, 9, true);
    engine.OnLapCompleted(97.9f, 97.9f, 10, true);
    var lastLap = engine.AnswerQuestion(TalkBackAsk.LastLap);
    Console.WriteLine($"     Carlo on the last lap: {lastLap}");
    Expect(lastLap.Contains("1:37.9") || lastLap.Contains("1:37,9"), "the last lap from the laps the engine was told");
    var leader = engine.AnswerQuestion(TalkBackAsk.Leader);
    Console.WriteLine($"     Carlo on the leader: {leader}");
    Expect(leader.Length > 0, "Carlo names the leader (or says he can't see it)");
    Expect(engine.SetQuiet(new[] { "Max" }, quiet: true).Length == 0, "Max is gone (23 October 2026): nobody to keep quiet");
    // The fastest lap from the game's list (24 October 2026), Carlo and Fred
    t.Participants[0].FastestLapTime = 97.52f; t.Participants[1].FastestLapTime = 97.9f; t.Participants[2].FastestLapTime = 98.4f;
    engine.AnalyzeTelemetry(t);
    var fastest = engine.AnswerQuestion(TalkBackAsk.FastestLap);
    Console.WriteLine($"     Carlo on the fastest lap: {fastest}");
    Expect(fastest.Contains("Hendriks") && fastest.Contains("1:37.5") && fastest.Contains("1:37.9"), "Carlo: Hendriks has the fastest lap, the driver's own best after it");
    var fredFastest = engine.AskFred(Ask(TalkBackAsk.FastestLap, "Fred"));
    Console.WriteLine($"     Fred on the fastest lap: {fredFastest}");
    Expect(fredFastest.Contains("Hendriks") && said.Last().Persona == "Fred", "Fred names the fastest lap");
    var push = engine.AnswerQuestion(TalkBackAsk.PushOrSave);
    Console.WriteLine($"     Carlo, should I push: {push}");
    Expect(push.Length > 0, "Carlo answers \"should I push?\"");
    var wets = engine.AnswerQuestion(TalkBackAsk.TyreChoice);
    Console.WriteLine($"     Carlo, wets or slicks (rain 0.3 on slicks): {wets}");
    Expect(wets.Contains("wet", StringComparison.OrdinalIgnoreCase), "rain 0.3 on slicks: wets now");

    // "Stop telling me that" (24 October 2026): the last line of a coach is muted for the session, a box call is not, Fred only
    // when named. Speak is private: the lines are said through it as the engine itself would.
    // (Speak has a fourth argument since the essential lines; this look-up still asked for three and found nothing.)
    var speak = typeof(CoachingEngine).GetMethod("Speak", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance,
                                                 new[] { typeof(string), typeof(string), typeof(string), typeof(bool) })!;
    bool Say(string text, string coach, string trigger) => (bool)speak.Invoke(engine, new object[] { text, coach, trigger, false })!;
    said.Clear();
    Expect(Say("Push now, the tyres are ready.", "Carlo", "carlo_ce_final_push"), "Carlo says a push call");
    var muted = engine.MuteLast("");
    Console.WriteLine($"     \"I know\" after Carlo's push call: {muted}");
    Expect(muted.Length > 0 && said.Last().Persona == "Carlo", "Carlo answers the mute");
    Expect(!Say("Push now, everything is ready.", "Carlo", "carlo_ce_final_push"), "the push call is not said again");
    Expect(Say("Box this lap.", "Carlo", "carlo_ce_box_now"), "Carlo calls the stop");
    var cant = engine.MuteLast("Carlo");
    Console.WriteLine($"     \"stop saying that\" after the box call: {cant}");
    Expect(cant.Length > 0 && Say("Box, box, this lap.", "Carlo", "carlo_ce_box_now"), "a box call stays");
    Expect(Say("What a move by Hendriks!", "Fred", "commentary_overtake"), "Fred commentates");
    said.Clear();
    var unnamed = engine.MuteLast("");
    var unnamedBy = said.LastOrDefault().Persona;
    Console.WriteLine($"     \"I know\" after Fred: {said.LastOrDefault()}");
    Expect(unnamedBy == "Carlo" && unnamed.Length > 0, "unnamed, it is about Carlo's box call before Fred's line (and that stays)");
    Expect(Say("Another move by Smith!", "Fred", "commentary_overtake"), "unnamed, Fred's commentary is not muted");
    var fredMute = engine.MuteLast("Fred");
    Console.WriteLine($"     \"Fred, stop saying that\": {fredMute}");
    Expect(fredMute.Length > 0 && said.Last().Persona == "Fred" && !Say("And Hendriks again!", "Fred", "commentary_overtake"), "named, Fred mutes it");

    // The setup screen (23 October 2026): what the driver says the car can do is kept per car and used by the advice.
    said.Clear();
    var which = engine.TellSetup(new SetupFact(SetupFactKind.AtMax, Array.Empty<SetupParam>(), Axle.Both));
    Console.WriteLine($"     Carlo, nothing advised yet: {which}");
    Expect(which.StartsWith("Which setting") && !File.Exists(overrides), "\"it's at the max\" with nothing advised: Carlo asks which setting, saves nothing");
    var camber = engine.TellSetup(new SetupFact(SetupFactKind.AtMax, new[] { SetupParam.Camber }, Axle.Rear));
    Console.WriteLine($"     Carlo on rear camber: {camber}");
    Expect(camber.Contains("rear camber") && (camber.Contains("maximum") || camber.Contains("maxed")), "rear camber at the maximum, said back with the axle");
    var tc = engine.TellSetup(new SetupFact(SetupFactKind.Fixed, new[] { SetupParam.TractionControl }, Axle.Front));
    Console.WriteLine($"     Carlo on TC: {tc}");
    Expect(tc.Contains("TC") && !tc.Contains("front"), "no TC on this car: one setting, whatever axle was said");
    var saved = File.ReadAllText(overrides);
    Console.WriteLine("     " + saved.ReplaceLineEndings(" ").Replace("  ", ""));
    Expect(saved.Contains("\"Test GT3\"") && saved.Contains("\"Camber:Rear\": \"AtMax\"") && saved.Contains("\"TractionControl\""), "both kept for this car in the additions file");
    var next = new CarSetupProfile { Car = "Test GT3", CarClass = "GT3", Adjustable = { SetupParam.Camber, SetupParam.TractionControl } };
    SetupOverrides.Apply(next, overrides);
    Expect(next.Blocked(SetupParam.Camber, Axle.Rear, Adjust.Up) && !next.Blocked(SetupParam.Camber, Axle.Rear, Adjust.Down)
           && !next.Blocked(SetupParam.Camber, Axle.Front, Adjust.Up) && !next.Has(SetupParam.TractionControl),
           "the next session: no more negative rear camber (less is fine, the front is free), no TC");
    next.Advised(SetupParam.Camber, Axle.Rear, Adjust.Down);
    Expect(next.LimitsChanged && !next.Blocked(SetupParam.Camber, Axle.Rear, Adjust.Up), "once Carlo advises less rear camber, it is off its limit again");
    // The advice itself: a wet stint asks for a softer bar, a higher car, more wing, more TC; with the ride height at its
    // maximum Carlo skips that one and goes on to the next.
    var stint = new StintData();
    for (int i = 0; i <= 1500; i++)
    {
        var s = new EngineerSample { Time = i * 0.1f, InCar = true, Speed = 40, Throttle = 0.5f, LapsCompleted = i < 750 ? 0 : 1, Rain = 0.6f };
        for (int w = 0; w < 4; w++) s.BrakeTemp[w] = 400;
        stint.Add(s);
    }
    var wetCar = new CarSetupProfile { Car = "Test GT3", CarClass = "GT3", Adjustable = { SetupParam.AntiRollBar, SetupParam.RideHeight, SetupParam.RearWing, SetupParam.TractionControl } };
    var free = SetupAdvisor.Analyse(stint, wetCar, "Spa", wetNow: true).Changes;
    wetCar.Limits[(SetupParam.RideHeight, Axle.Both)] = SetupLimit.AtMax;
    var limited = SetupAdvisor.Analyse(stint, wetCar, "Spa", wetNow: true).Changes;
    Console.WriteLine($"     wet advice: {string.Join(", ", free.Select(c => $"{c.Param} {c.Direction}"))} -> ride height at max: {string.Join(", ", limited.Select(c => $"{c.Param} {c.Direction}"))}");
    Expect(free.Any(c => c.Param == SetupParam.RideHeight) && !limited.Any(c => c.Param == SetupParam.RideHeight && c.Direction == Adjust.Up)
           && limited.Any(c => c.Param == SetupParam.TractionControl), "ride height at its maximum: not asked for, TC instead");
    var back2 = engine.TellSetup(new SetupFact(SetupFactKind.Adjustable, new[] { SetupParam.TractionControl }, Axle.Both));
    var entry = System.Text.Json.JsonDocument.Parse(File.ReadAllText(overrides)).RootElement.GetProperty("cars").GetProperty("Test GT3");
    bool Lists(string list) => entry.GetProperty(list).EnumerateArray().Any(x => x.GetString() == "TractionControl");
    Expect(back2.Length > 0 && Lists("add") && !Lists("remove"), "\"TC is adjustable\" takes it back");
    Expect(said.Count == 4 && said.All(s => s.Persona == "Carlo"), "every setup reply is Carlo's line");
    File.Delete(overrides);

    // Talking to Jack in a race (23 October 2026): corner work as in practice since 16 December (here without a corner map), a traffic report leaves the lap out of the pace
    said.Clear();
    var raceCorner = engine.TellJack(new TalkBackRequest(TalkBackAsk.Corner, "Jack", false, "", Corner: new CornerAsk(CornerAskKind.Another)));
    Console.WriteLine($"     Jack, another corner in the race: {raceCorner}");
    Expect(raceCorner.Length > 0 && !raceCorner.StartsWith("In the race we race"), "another corner in a race: not refused because it is a race");
    var raceTraffic = engine.TellJack(new TalkBackRequest(TalkBackAsk.Traffic, "Jack", false, ""));
    Console.WriteLine($"     Jack on traffic in the race: {raceTraffic}");
    Expect(raceTraffic.Contains("pace") && said.All(s => s.Persona == "Jack"), "traffic in a race: the lap does not count for the pace, said by Jack");

    // Race info told to Carlo (23 October 2026): into the race plan, said back
    said.Clear();
    var told = TalkBack.Understand("Carlo, the race is 20 laps with one mandatory stop, rain expected around lap 12.", "en")?.Race;
    var racePlan = new RacePlan();
    told?.ApplyTo(racePlan);
    engine.SetRacePlan(racePlan);
    var readBack = told == null ? "" : engine.ConfirmRaceInfo(told);
    Console.WriteLine($"     Carlo on the race info: {readBack}");
    Expect(racePlan is { LengthKind: RaceLength.Laps, Laps: 20, MandatoryStops: 1, Weather: WeatherForecast.RainExpected, WeatherChangeLap: 12 }
           && engine.Engineer?.Plan.Laps == 20, "20 laps, one stop, rain around lap 12: in Carlo's plan");
    Expect(readBack.Contains("20 laps") && readBack.Contains("one stop") && readBack.Contains("lap 12") && said.Last().Persona == "Carlo",
           "Carlo says it back");
    var everything = new RaceFacts { Minutes = 90, MandatoryStops = 2, TyreChange = true, Refuelling = false, Weather = WeatherForecast.DryingExpected,
                                     WeatherLap = 30, FuelMultiplier = 1.5f, TyreWearMultiplier = 2f };
    foreach (var lang in new[] { "en", "nl", "de", "fr", "es", "it", "pl", "pt", "ru", "ko" })
    {
        LocalizationService.Instance.SetLanguage(lang);
        var langResponses = new ResponseManager();
        langResponses.SetLanguage(lang);
        var text = new CarloPhrases(langResponses).Text(everything.Confirmation());
        Console.WriteLine($"     [{lang}] {text}");
        Expect(text.Length > 40 && !text.Contains('{') && text.Contains("90") && text.Contains("30"), $"race info read-back in {lang}");
    }
    LocalizationService.Instance.SetLanguage("en");

    // The welcome at start-up: one suggestion from the last time, the first that fits
    var now = DateTime.UtcNow;
    SessionMemory S(string type, int daysAgo = 1, string car = "Test GT3", int laps = 10, float best = 100f, int spins = 0,
        int? finish = null, int? grid = null) =>
        new() { SessionType = type, StartedUtc = now.AddDays(-daysAgo), Car = car, Laps = laps, BestLap = best, Spins = spins, FinishRank = finish, GridRank = grid };
    var turn = new TrackTurn { Number = 4, Name = "Corkscrew" };
    var welcomes = new (string Want, WelcomeFacts Facts)[]
    {
        ("jack_welcome_long_break", Facts(S("Practice", daysAgo: 20))),
        ("jack_welcome_race_won", Facts(S("Race", finish: 1, grid: 3))),
        ("jack_welcome_race_gained", Facts(S("Race", finish: 4, grid: 9))),
        ("jack_welcome_race_lost", Facts(S("Race", finish: 9, grid: 4))),
        ("jack_welcome_race", Facts(S("Race", finish: 5, grid: 5))),
        ("jack_welcome_focus", Facts(S("Practice"), focus: turn)),
        ("jack_welcome_calm", Facts(S("Practice", spins: 4))),
        ("jack_welcome_improving", Facts(S("Practice", best: 99.0f), S("Practice", 3, best: 99.6f), S("Practice", 5, best: 100.4f))),
        ("jack_welcome_plateau", Facts(S("Practice", best: 100.05f), S("Practice", 3, best: 100.1f), S("Practice", 5, best: 99.95f))),
        ("jack_welcome_race_ready", Facts(S("Practice", best: 100f), S("Qualify", 3, best: 99.5f), S("Practice", 5, best: 101f))),
        ("jack_welcome_last", Facts(S("Practice", laps: 2))),
    };
    foreach (var (want, facts) in welcomes)
    {
        var lines = WelcomeBack.Lines(facts, now);
        said.Clear();
        engine.SpeakWelcome(facts);
        string text = said.LastOrDefault().Text ?? "";
        Console.WriteLine($"     {want}: {text}");
        Expect(lines.Count == 2 && lines[0].Trigger == "jack_welcome_back" && lines[1].Trigger == want && (text.StartsWith("Welcome back, Sam") || text.StartsWith("Good to see you again, Sam")),
               $"welcome: {want}, by name");
    }
    said.Clear();
    engine.SpeakWelcome(null);
    Expect(said.Count == 1 && !said[0].Text.Contains("back"), "nothing driven yet: the first-time line");
    Expect(WelcomeBack.SpokenName("André de Jong") == "André" && WelcomeBack.SpokenName("The Stig") == "The Stig"
           && WelcomeBack.SpokenTrack("SpaFrancorchamps") == "Spa Francorchamps" && WelcomeBack.SpokenTrack("Laguna_Seca") == "Laguna Seca"
           && WelcomeBack.SpokenTrack("ImolaAMS2") == "Imola", "names and tracks as Jack says them");

    WelcomeFacts Facts(SessionMemory last, SessionMemory? b = null, SessionMemory? c = null, TrackTurn? focus = null) => new()
    {
        Name = "Sam", Sessions = 12, Track = "Laguna Seca", FocusTurn = focus,
        Recall = new SessionRecall(new[] { last, b, c }.Where(x => x != null).Select(x => x!).ToList(), "Test GT3"),
    };

    // The engine and where to shift (CoachingEngine.ShiftPoints, 11 November 2026): a practice in the Formula Trainer, whose
    // engine is past its best some 500 rpm before the top, with a driver who takes second and third to 6900.
    {
        said.Clear();
        var notes = new List<string>();
        engine.OnAwareness += notes.Add;
        float simClock = 1000f;
        engine.CornerClock = () => simClock;
        var ft = new PitCrewSharp.Core.Models.TelemetryData
        {
            GameState = PitCrewSharp.Core.SharedMemory.GameState.IngamePlaying,
            SessionState = PitCrewSharp.Core.SharedMemory.SessionState.Practice,
            TrackName = "Spa", CarName = "Formula Trainer", CarClass = "F-Trainer", TrackLength = 7000, LapDistance = 100,
            LapsCompleted = 0, CurrentLap = 1, MaxRPM = 7000, NumGears = 4, FuelLevel = 0.5f, FuelCapacity = 40, PlayerName = "Driver",
        };
        engine.OnSessionStart(ft, "Automobilista 2");
        var power = engine.CarPower;
        Expect(power != null && notes.Any(n => n.StartsWith("Engine: peak")), "the Formula Trainer's engine is known when the session starts");
        if (power != null)
        {
            float k2 = power.Gears[2], k3 = power.Gears[3], k4 = power.Gears[4];
            float? night2 = power.ShiftRpm(k3 / k2);
            Console.WriteLine($"     {notes.LastOrDefault(n => n.StartsWith("Engine:"))}");
            Expect(night2 is > 6000 and < 6700 && engine.UpshiftRpm(2) == night2, "the HUD has second gear's shift point from the usual ratios before a metre is driven");
            Expect(engine.UpshiftRpm(4) == null && engine.UpshiftRpm(0) == null && engine.UpshiftRpm(-1) == null && engine.UpshiftRpm(99) == null,
                "no shift point for top gear, neutral, reverse or a gear that is not there");
            var early = engine.AnswerQuestion(TalkBackAsk.ShiftPoints);
            Console.WriteLine($"     Carlo on shifting: {early}");
            Expect(early.Contains("rpm") && System.Text.RegularExpressions.Regex.IsMatch(early, @"\b6[0-6]00\b"), "Carlo says where to shift, to the hundred");

            // This driver's third gear is 5% taller than the usual one: the step from second is wider, so second is held longer
            float k3mine = k3 * 0.95f;
            void Drive(int gear, float k, float fromRpm, float toRpm, float seconds, float throttle = 1f, float brake = 0f)
            {
                int n = (int)(seconds * 20f);
                for (int i = 0; i < n; i++)
                {
                    simClock += 0.05f;
                    ft.Gear = gear;
                    ft.RPM = fromRpm + (toRpm - fromRpm) * i / Math.Max(1, n - 1);
                    ft.Speed = ft.RPM / k;
                    ft.Throttle = throttle;
                    ft.Brake = brake;
                    ft.LapDistance = (ft.LapDistance + ft.Speed * 0.05f) % ft.TrackLength;
                    engine.AnalyzeTelemetry(ft);
                }
            }
            for (int lap = 0; lap < 2; lap++)
            {
                for (int run = 0; run < 5; run++)
                {
                    Drive(2, k2, 5200, 6900, 1.5f);
                    Drive(3, k3mine, 6900 * k3mine / k2, 6900, 2.0f);
                    Drive(4, k4, 6900 * k4 / k3mine, 6400, 1.5f);
                    Drive(3, k3mine, 6400, 5200, 1.0f, throttle: 0f, brake: 0.8f);
                }
                ft.LapsCompleted++;
                ft.CurrentLap++;
                Drive(2, k2, 5200, 5400, 0.2f);
            }
            float? mine2 = power.ShiftRpm(k3mine / k2);
            Expect(mine2 != null && night2 != null && mine2 > night2 + 40f && engine.UpshiftRpm(2) is { } hud && MathF.Abs(hud - mine2.Value) <= 26f,
                $"the HUD follows the ratios as driven: second is now left at {engine.UpshiftRpm(2):0} (usual ratios {night2:0})");
            var advice = notes.LastOrDefault(n => n.StartsWith("Carlo shift advice"));
            Console.WriteLine($"     {advice ?? "(no shift advice)"}");
            Expect(advice != null && advice.Contains("Late") && notes.Count(n => n.StartsWith("Carlo shift advice")) == 1, "held to 6900: Carlo finds the gears held too long, once");
            var line = engine.CarloPhrases?.Text(new CoachMessage().Add("ce_shift_late", 6400, 6900)) ?? "";
            Console.WriteLine($"     Carlo: {line}");
            Expect(line.Contains("6400") && line.Contains("6900"), "his line names where the engine is past its best and where the driver takes it");
            var soon = engine.CarloPhrases?.Text(new CoachMessage().Add("ce_shift_early", 7300, 6000)) ?? "";
            Expect(soon.Contains("7300") && soon.Contains("6000"), "and the other way: shifting too early");
        }
        // A car without a measured engine: nothing for the HUD, and Carlo says so
        notes.Clear();
        ft.CarName = "A car nobody drove yet";
        ft.LapsCompleted = 0;
        engine.OnSessionStart(ft, "Automobilista 2");
        Expect(engine.CarPower == null && engine.UpshiftRpm(2) == null && notes.Any(n => n.StartsWith("Engine: none")), "an unknown car has no engine: the HUD keeps its own rule");
        var none = engine.AnswerQuestion(TalkBackAsk.ShiftPoints);
        Console.WriteLine($"     Carlo without an engine: {none}");
        Expect(none.Contains("not measured"), "and Carlo says he has not measured it");
        engine.OnAwareness -= notes.Add;
        engine.CornerClock = null;
    }

    Console.WriteLine(bad == 0 ? "OK: the engine answers and keeps quiet as it should" : $"{bad} checks failed");
    return bad == 0 ? 0 : 1;
}

// ── A question for the AI, as the app sends it from the button (MainWindow.TalkBack.AnswerWithAiAsync) ─────────
// The provider saved in PitCrew's AI tab, or --provider codex (Codex with its own login); the coach's tools over the owner's
// database, read-only; PitCrew.Mcp from the app's Release build. It costs that provider's tokens (Codex: the subscription).

async Task<int> AskAi(string question, string lang, string? provider)
{
    LocalizationService.Instance.SetLanguage(lang);
    string userFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PitCrew", "Users",
        Arg("--name") ?? "André de Jong");
    var request = TalkBack.Understand(question, lang);
    string? named = request == null ? TalkBack.AiQuestion(question, lang) : null;
    Console.WriteLine($"\"{question}\" -> {Describe(request)}"
        + (named != null ? $", for the AI as {(named.Length > 0 ? named : "the coach heard last")}" : request == null ? ", stays a note" : ""));
    if (named == null) return request == null ? 1 : 0;
    string coach = named.Length > 0 ? named : "Jack";
    var ai = new AiChatService();
    if (provider != null) ai.Configure(provider, null);
    else if (!await ai.LoadSettingsAsync(Path.Combine(userFolder, "ai_settings.json")) || !ai.IsConfigured)
    {
        Console.WriteLine("No AI provider saved in PitCrew's AI tab: pass --provider codex (or another)");
        return 2;
    }
    ai.McpServerPath = FindUp(Path.Combine("PitCrew.App", "bin", "Release", "net10.0-windows", "PitCrew.Mcp.exe"), File.Exists);
    var responses = new ResponseManager();
    responses.SetLanguage(lang);
    if (ai.Provider == "codex") Console.WriteLine($"     {coach} first: {responses.GetRandomResponse(coach, "talk_ai_wait")}");
    var tools = new PitCrewSharp.Services.Ai.CoachTools(LocalTelemetryStore.OpenForReading(Path.Combine(userFolder, "Data", "telemetry.db"))).For(coach);
    using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
    var watch = Stopwatch.StartNew();
    try
    {
        var reply = await ai.ChatWithToolsAsync(coach, L.Get("chat.radio_question", question), tools, answerTokens: 160, ct: limit.Token, remember: false);
        Console.WriteLine($"     {ai.Provider}, {watch.Elapsed.TotalSeconds:0.0} s, {reply.Rounds} round(s), tools: {string.Join(" ", reply.Calls.Select(c => c.Name))}"
            + (reply.Unbacked.Count > 0 ? $", number guard left out {string.Join(" ", reply.Unbacked)}" : ""));
        Console.WriteLine(reply.Failed ? $"     failed: {reply.Text}" : $"     {coach}: {TalkBack.FirstSentences(reply.Text, 2)}");
        return reply.Failed ? 1 : 0;
    }
    catch (OperationCanceledException)
    {
        Console.WriteLine($"     no answer within 45 s ({watch.Elapsed.TotalSeconds:0.0} s): not said");
        return 1;
    }
}

// ── The button: a recording through VoiceNoteService's save, heard, answered, kept ─────────
// Run with PITCREW_LOG_DIR set to a scratch folder: the notes go to its VoiceNotes folder, not the driver's. The microphone is
// left out: the recording is a Supertonic sentence put where the service writes its own.

async Task<int> Button()
{
    if (Environment.GetEnvironmentVariable("PITCREW_LOG_DIR") is not { Length: > 0 }) { Console.WriteLine("Set PITCREW_LOG_DIR to a scratch folder first."); return 1; }
    LocalizationService.Instance.SetLanguage("en");
    var voicesDir = FindUp("Voices", d => Directory.Exists(Path.Combine(d, "supertonic-3")))!;
    using var tts = new SpeechEngine(Path.Combine(voicesDir, "supertonic-3"), Path.Combine(voicesDir, "espeak-ng-data"));
    using var asr = new SpeechRecognizer(ModelFolder("en"));
    var responses = new ResponseManager();
    responses.SetLanguage("en");
    var engine = new CoachingEngine(responses, new TtsService()) { TtsEnabled = true };
    var said = new List<string>();
    engine.OnCoachMessage += (_, e) => said.Add($"{e.Persona}: {e.Message}");

    using var notes = new VoiceNoteService();
    notes.Listener = (samples, rate, context) =>
    {
        // As MainWindow.TalkBack does it, without the window.
        var heard = asr.Transcribe(samples, rate, "en");
        var r = TalkBack.Understand(heard, "en");
        string? answered = r is { ForCarlo: true } && engine.AnswerQuestion(r.Ask).Length > 0 ? $"{r.Ask} by Carlo" : null;
        return new VoiceNoteHeard(heard, answered);
    };
    var saved = new List<(string Path, TimeSpan Length, string? Answered)>();
    notes.OnSaved += (_, e) => { lock (saved) saved.Add(e); };
    var save = typeof(VoiceNoteService).GetMethod("Save", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;

    int bad = 0;
    void Expect(bool ok, string what) { if (!ok) bad++; Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}"); }
    Directory.CreateDirectory(VoiceNoteService.Folder);
    foreach (var (text, answers) in new[] { ("Carlo, how much fuel do we have?", true), ("Jack braked too late into turn one there, that was wrong.", false) })
    {
        var audio = (await tts.SynthesizeAsync(text, SpeechEngine.SupertonicVoice("M1"), "en", 1.0f))!;
        var temp = Path.Combine(VoiceNoteService.Folder, $"recording-{Guid.NewGuid():N}.tmp");
        File.WriteAllBytes(temp, new SpeechAudio(WithLeadIn(audio.Samples, audio.SampleRate), audio.SampleRate).ToWav());
        saved.Clear();
        save.Invoke(notes, new object?[] { temp, TimeSpan.FromSeconds(audio.Seconds + 0.45), new VoiceNoteContext { Track = "Spa", Lap = 9 }, DateTime.Now });
        var s = saved.Single();
        var json = File.ReadAllText(Path.ChangeExtension(s.Path, ".json"));
        Console.WriteLine($"     \"{text}\" -> {Path.GetFileName(s.Path)}, answered: {s.Answered ?? "no"}");
        Expect(File.Exists(s.Path) && !File.Exists(temp), "the recording is kept as a note");
        Expect(json.Contains("\"heard\"") && json.Contains("\"Spa\""), "the note's JSON has what was heard and the context");
        Expect((s.Answered != null) == answers, answers ? "a question: Carlo answered it" : "a note about a line: nobody answered");
    }
    Console.WriteLine("     " + string.Join(" | ", said));
    Console.WriteLine(bad == 0 ? "OK: the button keeps every note and answers the question" : $"{bad} checks failed");
    return bad == 0 ? 0 : 1;
}

// ── The wake word: "hey Jack / Carlo / Fred" without the button ─────────────────────────────

async Task<int> Wake()
{
    if (Environment.GetEnvironmentVariable("PITCREW_LOG_DIR") is not { Length: > 0 }) { Console.WriteLine("Set PITCREW_LOG_DIR to a scratch folder first."); return 1; }
    var inv = System.Globalization.CultureInfo.InvariantCulture;
    var voicesDir = FindUp("Voices", d => Directory.Exists(Path.Combine(d, "supertonic-3")))!;
    string folder = Arg("--wake-folder") ?? Path.Combine(voicesDir, WakeWordService.FolderName);
    if (!WakeWordService.IsInstalled(folder)) { Console.WriteLine($"No wake word model in {folder}"); return 1; }
    using var tts = new SpeechEngine(Path.Combine(voicesDir, "supertonic-3"), Path.Combine(voicesDir, "espeak-ng-data"));
    using var asrEn = new SpeechRecognizer(ModelFolder("en"));
    using var asrNl = new SpeechRecognizer(ModelFolder("nl"));
    using var notes = new VoiceNoteService { Beeps = false };
    using var wake = new WakeWordService(notes, folder);
    if (Arg("--threshold") is { } th) wake.Threshold = float.Parse(th, inv);
    if (Arg("--score") is { } sc) wake.Score = float.Parse(sc, inv);
    if (args.Contains("--hey-only")) wake.Keywords = string.Join("\n", WakeWordService.DefaultKeywords.Split('\n').Where(k => k.Contains("▁HE Y")));
    // Other phrases than the shipped ones need a copy of the model folder with its own keywords.txt (--wake-folder): the spotter
    // listens for the file's phrases as well as the stream's
    if (Arg("--paths") is { } paths) wake.MaxActivePaths = int.Parse(paths, inv);
    // --diag: many forms of each phrase, each with its own label, to see which part the spotter misses
    if (args.Contains("--diag"))
    {
        var names = new[] { ("Jack", "▁JA CK"), ("Carlo", "▁C AR LO"), ("Fred", "▁F RE D") };
        var lead = new[] { ("hey", "▁HE Y "), ("he", "▁HE "), ("hi", "▁HI "), ("a", "▁A "), ("name", "") };
        wake.Keywords = string.Join("\n", names.SelectMany(n => lead.Select(l => $"{l.Item2}{n.Item2} @{l.Item1}-{n.Item1}")));
    }
    wake.Load();
    bool quick = args.Contains("--quick");

    string lang = "en";
    string? woken = null, heard = null;
    var saved = new SemaphoreSlim(0);
    wake.OnWoken += coach => woken = coach;
    notes.Listener = (samples, rate, context) =>
    {
        heard = (lang == "nl" ? asrNl : asrEn).Transcribe(samples, rate, lang);
        return new VoiceNoteHeard(heard, null);
    };
    notes.OnSaved += (_, _) => saved.Release();
    long clock = Stopwatch.GetTimestamp();

    // A clip through the listener in 50 ms pieces, as a microphone gives them, with silence before and after
    void Play(float[] samples16k)
    {
        var bytes = new byte[1600];
        for (int at = 0; at < samples16k.Length; at += 800)
        {
            int n = Math.Min(800, samples16k.Length - at);
            for (int i = 0; i < n; i++)
            {
                short v = (short)Math.Clamp(samples16k[at + i] * 32767f, -32768f, 32767f);
                bytes[i * 2] = (byte)v;
                bytes[i * 2 + 1] = (byte)(v >> 8);
            }
            clock += (long)(n / 16000.0 * Stopwatch.Frequency);
            wake.Hear(bytes, n * 2, clock);
        }
    }
    float[] Silence(double seconds) => new float[(int)(16000 * seconds)];
    (string? Woken, string? Heard) Run(float[] clip16k)
    {
        woken = null;
        heard = null;
        Play(Silence(1.0));
        Play(clip16k);
        Play(Silence(3.5));
        if (woken != null) saved.Wait(TimeSpan.FromSeconds(15));
        return (woken, heard);
    }
    async Task<float[]> Say(string text, string voice, string l)
    {
        var audio = (await tts.SynthesizeAsync(text, SpeechEngine.SupertonicVoice(voice), l, 1.0f))!;
        return To16k(audio.Samples, audio.SampleRate);
    }

    // What must wake, and whom (a "|" is a second of silence: the wake word, a pause, then the question)
    var hits = new (string Lang, string Text, string Coach)[]
    {
        ("en", "Hey Carlo, how much fuel do we have?", "Carlo"),
        ("en", "Hey Jack, where am I losing time?", "Jack"),
        ("en", "Hey Fred, how is the race going?", "Fred"),
        ("en", "Hey Carlo.|When do I box?", "Carlo"),
        ("en", "Hey Jack, what about the gear in turn six?", "Jack"),
        ("nl", "Hé Carlo, hoeveel brandstof hebben we nog?", "Carlo"),
        ("nl", "Hey Jack, waar verlies ik tijd?", "Jack"),
        ("nl", "Hé Fred, hoe gaat de race?", "Fred"),
        ("en", "Hey Fred, who won the last real race?", "Fred"),
        ("nl", "Hey Fred, wie heeft de laatste race gewonnen?", "Fred"),
    };
    var voices = quick ? new[] { "M1", "F2" } : new[] { "M1", "M2", "F1", "F2" };
    var rng = new Random(7);
    int total = 0, found = 0, right = 0, kept = 0;
    foreach (bool noisy in new[] { false, true })
    {
        int n = 0, w = 0, ok = 0, q = 0;
        foreach (var (l, text, coach) in hits)
            foreach (var voice in voices)
            {
                lang = l;
                var parts = new List<float>();
                foreach (var part in text.Split('|'))
                {
                    if (parts.Count > 0) parts.AddRange(Silence(1.0));
                    parts.AddRange(await Say(part, voice, l));
                }
                var clip = parts.ToArray();
                if (noisy) clip = AddEngineNoise(clip, 16000, 10f, rng);
                var (got, said) = Run(clip);
                n++;
                if (got != null) w++;
                if (got == coach) ok++;
                // The question after the wake word survived into the note: its last word was heard
                string lastWord = TalkBack.Normalize(text.Split('|').Last()).Split(' ').Last();
                bool question = said != null && TalkBack.Normalize(said).Contains(lastWord);
                if (question) q++;
                if (got != coach || !question)
                    Console.WriteLine($"  [{l} {voice}{(noisy ? " noise" : "")}] \"{text}\": woke {got ?? "nobody"}, note heard \"{said}\"");
            }
        Console.WriteLine($"{(noisy ? "engine noise 10 dB" : "clean")}: woke the right coach {ok}/{n} (woke anyone {w}), the question in the note {q}/{n}");
        total += n; found += w; right += ok; kept += q;
    }

    // What must not wake: the driver's own notes, the coaches' lines, engine noise alone
    int falseWakes = 0;
    lang = "nl";
    string notesFolder = Arg("--notes-folder") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PitCrew", "VoiceNotes");
    var own = Directory.Exists(notesFolder) ? Directory.GetFiles(notesFolder, "*.wav").OrderBy(f => f).ToList() : new List<string>();
    if (quick) own = own.Take(40).ToList();
    double ownSeconds = 0;
    int addressed = 0;
    foreach (var wav in own)
    {
        using var reader = new NAudio.Wave.WaveFileReader(wav);
        var provider = NAudio.Wave.WaveExtensionMethods.ToSampleProvider(reader);
        var samples = new float[reader.SampleCount * reader.WaveFormat.Channels];
        int read = provider.Read(samples, 0, samples.Length);
        var clip = To16k(samples[..read], reader.WaveFormat.SampleRate, reader.WaveFormat.Channels);
        ownSeconds += clip.Length / 16000.0;
        var (got, said) = Run(clip);
        if (got == null) continue;
        // A note that begins with that coach's name was said to him (the button habit, "Carlo, ..."), or with a wake phrase as
        // Whisper writes it ("Hekarlo", "Hef Red"): woken as meant
        if (said != null && (TalkBack.CoachSpokenTo(said, "nl") == got || TalkBack.WithoutWakePhrase(said, got, "nl") != said))
        { addressed++; Console.WriteLine($"  woke {got} as meant on {Path.GetFileName(wav)}: \"{said}\""); continue; }
        falseWakes++;
        Console.WriteLine($"  false wake ({got}) on {Path.GetFileName(wav)}: note heard \"{said}\"");
    }
    Console.WriteLine($"the driver's own notes: {own.Count} ({ownSeconds / 60:0.0} min), woke {addressed} times on a note said to that coach, {falseWakes} other times");

    lang = "en";
    var responses = new ResponseManager();
    responses.SetLanguage("en");
    var lines = new List<string>();
    foreach (var coach in new[] { "Jack", "Carlo", "Fred" })
        foreach (var trigger in new[] { "startup", "talk_thanks", "talk_radio_check", "talk_quiet", "talk_again", "talk_mute_ok", "talk_ai_wait",
                                        "talk_happy", "talk_tired_race", "talk_race_status", "intro_player", "intro_car" })
            if (responses.GetRandomResponse(coach, trigger) is { Length: > 0 } line)
                lines.Add(line.Replace("{0}", "Hendriks").Replace("{1}", "Smith").Replace("{2}", "P4"));
    lines.AddRange(new[] { "Carlo here, box this lap.", "Jack, your coach. Brake later into turn one.", "Fred and the race: Hendriks leads.",
                           "Hey, nice move there. Jack will like that.", "Carlo says the tyres are fine. Fred, over to you." });
    int lineWakes = 0;
    foreach (var line in quick ? lines.Take(12) : lines)
    {
        var (got, _) = Run(await Say(line, "M1", "en"));
        if (got == null) continue;
        lineWakes++;
        Console.WriteLine($"  false wake ({got}) on the coach line \"{line}\"");
    }
    falseWakes += lineWakes;
    Console.WriteLine($"the coaches' own lines (if they reach the microphone): {(quick ? Math.Min(12, lines.Count) : lines.Count)}, woke {lineWakes} times");

    var engineNoise = AddEngineNoise(Silence(quick ? 20 : 60).Select(_ => 0.05f).ToArray(), 16000, 0f, rng);
    var (noiseWoke, _) = Run(engineNoise);
    if (noiseWoke != null) falseWakes++;
    Console.WriteLine($"{(quick ? 20 : 60)} s of engine noise alone: {(noiseWoke == null ? "nobody woke" : $"woke {noiseWoke}")}");

    Console.WriteLine($"threshold {wake.Threshold.ToString(inv)}, score {wake.Score.ToString(inv)}: right coach {right}/{total}, questions kept {kept}/{total}, false wakes {falseWakes}");
    return 0;
}

/// <summary>Any rate and channel count to 16 kHz mono (what the microphone gives the wake word listener).</summary>
static float[] To16k(float[] samples, int rate, int channels = 1)
{
    if (channels > 1)
    {
        var mono = new float[samples.Length / channels];
        for (int i = 0; i < mono.Length; i++) mono[i] = samples[i * channels];
        samples = mono;
    }
    if (rate == 16000) return samples;
    var source = new FloatSamples(samples, rate);
    var resampler = new NAudio.Wave.SampleProviders.WdlResamplingSampleProvider(source, 16000);
    var result = new List<float>();
    var buffer = new float[4096];
    int n;
    while ((n = resampler.Read(buffer, 0, buffer.Length)) > 0) result.AddRange(buffer.Take(n));
    return result.ToArray();
}

// ── Jack's welcome at start-up, from a real profile ─────────────────────────────────────────

int Welcome()
{
    string db = Arg("--db") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PitCrew", "Users", "André de Jong", "Data", "telemetry.db");
    using var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={db};Mode=ReadOnly");
    conn.Open();
    var facts = LocalTelemetryStore.ReadWelcomeFacts(conn, Arg("--name") ?? "André de Jong");
    if (facts == null) { Console.WriteLine("Nothing driven yet: Jack's first-time line."); return 0; }
    var last = facts.Recall!.Sessions[0];
    Console.WriteLine($"{facts.Sessions} sessions; last: {facts.Track} ({last.SessionType}, {last.Car}, {last.StartedUtc:yyyy-MM-dd HH:mm}, " +
                      $"{last.Laps} laps, best {last.BestLap:F3}, {last.Spins} spins, {last.OffDistances.Count} offs" +
                      $"{(last.FinishRank is int f ? $", P{f} from P{last.GridRank}" : "")}); focus corner {facts.FocusTurn?.Label.ToString() ?? "-"}");
    Console.WriteLine($"lines: {string.Join(" + ", WelcomeBack.Lines(facts, DateTime.UtcNow).Select(l => l.Trigger))}");
    foreach (var lang in (Arg("--langs") ?? "en,nl").Split(','))
    {
        LocalizationService.Instance.SetLanguage(lang);
        var responses = new ResponseManager();
        responses.SetLanguage(lang);
        var engine = new CoachingEngine(responses, new TtsService()) { TtsEnabled = true };
        engine.OnCoachMessage += (_, e) => Console.WriteLine($"  [{lang}] {e.Persona}: {e.Message}");
        engine.SpeakWelcome(facts);
    }
    return 0;
}

// ── Helpers ─────────────────────────────────────────────────────────────────────────────

/// <summary>The Whisper the app uses for a language (its dev copy if there is one), or --model for every language.</summary>
string ModelFolder(string lang)
{
    if (Arg("--model") is { } m) return m;
    var model = SpeechRecognizer.ModelFor(lang);
    return FindUp(Path.Combine("Debug", "whisper", "sherpa-onnx-whisper-" + model.Name), Directory.Exists) ?? model.Folder;
}

static string? FindUp(string relative, Func<string, bool> ok)
{
    for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
    {
        var candidate = Path.Combine(dir.FullName, relative);
        if (ok(candidate)) return candidate;
    }
    return null;
}

/// <summary>
/// A sentence and what it must be understood as: "Fuel to Carlo", "Quiet to everyone", or "note". TextOnly: a sentence as
/// Whisper misheard it, for --check only (Supertonic saying it would test nothing).
/// </summary>
sealed record Case(string Lang, string Text, string Expect, bool TextOnly = false);

/// <summary>Samples in memory as NAudio's sample provider (for its resampler).</summary>
sealed class FloatSamples : NAudio.Wave.ISampleProvider
{
    private readonly float[] _samples;
    private int _at;
    public FloatSamples(float[] samples, int rate) { _samples = samples; WaveFormat = NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(rate, 1); }
    public NAudio.Wave.WaveFormat WaveFormat { get; }
    public int Read(float[] buffer, int offset, int count)
    {
        int n = Math.Min(count, _samples.Length - _at);
        Array.Copy(_samples, _at, buffer, offset, n);
        _at += n;
        return n;
    }
}

static class Cases
{
    public static readonly List<Case> All = new()
    {
        // English: questions for Carlo
        new("en", "Carlo, how much fuel do we have?", "Fuel to Carlo"),
        new("en", "How much fuel?", "Fuel"),
        new("en", "Fuel check.", "Fuel"),
        new("en", "Carlo, how many laps of fuel do we have left?", "Fuel to Carlo"),
        new("en", "Will we make it to the end?", "Fuel"),
        new("en", "How many laps to go?", "LapsLeft"),
        new("en", "Laps left?", "LapsLeft"),
        new("en", "How much time is left?", "LapsLeft"),
        new("en", "When do I box?", "NextStop"),
        new("en", "Carlo, when is the next stop?", "NextStop to Carlo"),
        new("en", "Should I box this lap?", "NextStop"),
        new("en", "What's the gap?", "Gap"),
        new("en", "Gap to the car ahead?", "GapAhead"),
        new("en", "How far behind is the next car?", "GapBehind"),
        new("en", "Who's behind me?", "GapBehind"),
        new("en", "Hey Carlo, what's the gap to the leader?", "GapAhead to Carlo"),
        new("en", "What position am I in?", "Position"),
        // English: commands
        new("en", "Repeat that, please.", "Repeat"),
        new("en", "Jack, say that again.", "Repeat to Jack"),
        new("en", "What did you say?", "Repeat"),
        new("en", "Jack, quiet.", "Quiet to Jack"),
        new("en", "Quiet for a lap, please.", "Quiet"),
        new("en", "Everyone, be quiet.", "Quiet to everyone"),
        new("en", "Shut up, Fred.", "Quiet to Fred"),
        new("en", "Jack, you can talk again.", "TalkAgain to Jack"),
        new("en", "Talk to me.", "TalkAgain"),
        // English: notes, never a question
        new("en", "Carlo said box this lap, but I had fuel for two more laps.", "note"),
        new("en", "What Jack just said, that is too long.", "note"),
        new("en", "That fuel call was wrong.", "note"),
        new("en", "Jack keeps telling me to brake earlier in turn five.", "note"),
        new("en", "Thank you.", "Thanks"),
        new("en", "The gap Fred mentioned was not right.", "note"),
        new("en", "Why did Carlo call me in for tyres?", "note"),
        new("en", "Turn eight, I was not off track.", "note"),
        new("en", "Stop telling me that.", "MuteThat"),
        new("en", "Too many lines about the fuel.", "note"),
        new("en", "I want Carlo to tell me the gap every lap.", "note"),
        new("en", "Remember to check the brake bias.", "note"),
        new("en", "Jack.", "note"),
        // English as Whisper base wrote it in the --speech runs (22 October)
        new("en", "Shut up, Red.", "Quiet to Fred", TextOnly: true),
        // The setup screen (23 October 2026): what the car can do, told to Carlo
        new("en", "Carlo, the rear camber is at the maximum.", "Setup AtMax Camber Rear", TextOnly: true),
        new("en", "Carlo, it's already at the max.", "Setup AtMax last", TextOnly: true),
        new("en", "Carlo, there is no traction control on this car.", "Setup Fixed TractionControl", TextOnly: true),
        new("en", "Carlo, the rear anti roll bar can't be adjusted.", "Setup Fixed AntiRollBar Rear", TextOnly: true),
        new("en", "Carlo, the front tyre pressure can't go any lower.", "Setup AtMin TyrePressure Front", TextOnly: true),
        new("en", "Carlo, the car has adjustable brake ducts.", "Setup Adjustable BrakeDucts", TextOnly: true),
        new("en", "Carlo, is the rear wing at max?", "note", TextOnly: true),
        new("en", "Jack, maximum attack.", "note", TextOnly: true),
        new("en", "Carlos, Gamers already on the max.", "Setup AtMax Camber", TextOnly: true),    // the voice notes of 23 October
        new("en", "Carlo Gambres already on the max", "Setup AtMax Camber", TextOnly: true),
        new("nl", "Carlos, de bandendruk kan niet lager.", "Setup AtMin TyrePressure", TextOnly: true),
        new("nl", "Carlo, geen tractiecontrole op deze auto.", "Setup Fixed TractionControl", TextOnly: true),
        new("nl", "Carlo, dat kan niet hoger.", "Setup AtMax last", TextOnly: true),
        new("de", "Carlo, der Sturz hinten ist am Anschlag.", "Setup AtMax Camber Rear", TextOnly: true),
        new("fr", "Carlo, l'aileron arrière n'est pas réglable.", "Setup Fixed RearWing Rear", TextOnly: true),
        new("es", "Carlo, la presión no se puede bajar más.", "Setup AtMin TyrePressure", TextOnly: true),
        new("it", "Carlo, l'altezza anteriore è al minimo.", "Setup AtMin RideHeight Front", TextOnly: true),
        new("pl", "Carlo, nie ma kontroli trakcji.", "Setup Fixed TractionControl", TextOnly: true),
        new("pt", "Carlo, a cambagem traseira está no máximo.", "Setup AtMax Camber Rear", TextOnly: true),
        new("ru", "Карло, развал сзади на максимуме.", "Setup AtMax Camber Rear", TextOnly: true),
        new("ko", "카를로, 트랙션 컨트롤은 조절할 수 없어요.", "Setup Fixed TractionControl", TextOnly: true),
        new("en", "Hey Carla, what's the gap to the leader?", "GapAhead", TextOnly: true),
        new("en", "Lapse left", "LapsLeft", TextOnly: true),
        new("en", "Stop pulling me that.", "MuteThat", TextOnly: true),   // "stop telling me that", a command since 24 October
        new("en", "Back on the radio.", "TalkAgain", TextOnly: true),
        // Talking to Jack (23 October 2026): another corner, a corner by number, name or kind, and traffic
        new("en", "Jack, I want to practise a different corner.", "Corner Another to Jack"),
        new("en", "Jack, let's work on turn five.", "Corner Turn 5 to Jack"),
        new("en", "Jack, there was traffic.", "Traffic to Jack"),
        new("en", "Jack, can we work on another corner?", "Corner Another to Jack", TextOnly: true),
        new("en", "Skip this corner.", "Corner Another", TextOnly: true),
        new("en", "Jack, I want to practise turn 12.", "Corner Turn 12 to Jack", TextOnly: true),
        new("en", "Let's do the hairpin instead.", "Corner Hairpin", TextOnly: true),
        new("en", "Jack, the last corner please.", "Corner Last to Jack", TextOnly: true),
        new("en", "Jack, can we try the fifth corner?", "Corner Turn 5 to Jack", TextOnly: true),
        new("en", "Jack, turn five.", "Corner Turn 5 to Jack", TextOnly: true),
        new("en", "Jack, I want to work on Eau Rouge.", "Corner Named to Jack", TextOnly: true),
        new("en", "I got held up by a backmarker.", "Traffic", TextOnly: true),
        new("en", "Jack, I had to let him by.", "Traffic to Jack", TextOnly: true),
        new("en", "Blue flag, I had to let a car through.", "Traffic", TextOnly: true),
        new("en", "There was no car in the neighborhood Max.", "note", TextOnly: true),   // a voice note of 23 October
        new("en", "Jack said traffic but there was none.", "note", TextOnly: true),
        new("en", "The traffic did not hinder my time.", "NoTraffic", TextOnly: true),
        new("en", "Was there traffic?", "note", TextOnly: true),
        new("en", "Jack, brake later into turn five.", "note", TextOnly: true),
        new("en", "Turn five, I braked too late.", "note", TextOnly: true),
        new("en", "Carlo, do we have enough fuel?", "Fuel to Carlo", TextOnly: true),
        new("en", "Carlo, how much fuel do I lose in turn five?", "Fuel to Carlo", TextOnly: true),
        new("nl", "Jack, ik wil een andere bocht oefenen.", "Corner Another to Jack"),
        new("nl", "Jack, laten we bocht vijf doen.", "Corner Turn 5 to Jack"),
        new("nl", "Jack, er was verkeer.", "Traffic to Jack"),
        new("nl", "Kunnen we aan de laatste bocht werken?", "Corner Last", TextOnly: true),
        new("nl", "Ik werd opgehouden door een achterblijver.", "Traffic", TextOnly: true),
        new("nl", "Er was geen verkeer.", "NoTraffic", TextOnly: true),
        new("nl", "Jack zei verkeer maar er was niemand.", "note", TextOnly: true),
        new("de", "Jack, ich möchte eine andere Kurve üben.", "Corner Another to Jack", TextOnly: true),
        new("de", "Lass uns Kurve fünf machen.", "Corner Turn 5", TextOnly: true),
        new("de", "Jack, da war Verkehr.", "Traffic to Jack", TextOnly: true),
        new("de", "Kein Verkehr, das war mein Fehler.", "NoTraffic", TextOnly: true),
        new("fr", "Jack, je veux travailler un autre virage.", "Corner Another to Jack", TextOnly: true),
        new("fr", "On peut travailler le virage cinq ?", "Corner Turn 5", TextOnly: true),
        new("fr", "Jack, il y avait du trafic.", "Traffic to Jack", TextOnly: true),
        new("fr", "J'ai dû laisser passer une voiture.", "Traffic", TextOnly: true),
        new("es", "Jack, quiero practicar otra curva.", "Corner Another to Jack", TextOnly: true),
        new("es", "Vamos a trabajar la curva cinco.", "Corner Turn 5", TextOnly: true),
        new("es", "Jack, había tráfico.", "Traffic to Jack", TextOnly: true),
        new("it", "Jack, voglio provare un'altra curva.", "Corner Another to Jack", TextOnly: true),
        new("it", "Lavoriamo sulla curva cinque.", "Corner Turn 5", TextOnly: true),
        new("it", "Jack, c'era traffico.", "Traffic to Jack", TextOnly: true),
        new("pl", "Jack, chcę poćwiczyć inny zakręt.", "Corner Another to Jack", TextOnly: true),
        new("pl", "Popracujmy nad piątym zakrętem.", "Corner Turn 5", TextOnly: true),
        new("pl", "Jack, był duży ruch.", "Traffic to Jack", TextOnly: true),
        new("pt", "Jack, quero treinar outra curva.", "Corner Another to Jack", TextOnly: true),
        new("pt", "Vamos trabalhar a curva cinco.", "Corner Turn 5", TextOnly: true),
        new("pt", "Jack, tinha trânsito.", "Traffic to Jack", TextOnly: true),
        new("ru", "Джек, хочу потренировать другой поворот.", "Corner Another to Jack", TextOnly: true),
        new("ru", "Давай поработаем над пятым поворотом.", "Corner Turn 5", TextOnly: true),
        new("ru", "Джек, мне мешал трафик.", "Traffic to Jack", TextOnly: true),
        new("ko", "잭, 다른 코너 연습하고 싶어.", "Corner Another to Jack", TextOnly: true),
        new("ko", "5번 코너 연습하자.", "Corner Turn 5", TextOnly: true),
        new("ko", "잭, 트래픽에 막혔어.", "Traffic to Jack", TextOnly: true),
        // The drive of 23 October evening (LMU Monza), as Whisper base heard the notes in the app
        new("en", "color the garing is already set to the shortest ratio set", "Setup AtMin FinalDrive+GearRatios", TextOnly: true),
        new("en", "Carlo, my gearing is already at its lowest.", "Setup AtMin FinalDrive+GearRatios", TextOnly: true),
        new("en", "I already told you Carlow, the final driver at its lowest as it can get.", "Setup AtMin FinalDrive", TextOnly: true),
        new("en", "Anti-roll bar is detached now.", "Setup AtMin AntiRollBar", TextOnly: true),
        new("en", "that slow car is in the pit", "note", TextOnly: true),
        new("en", "I don't see no slow curve", "note", TextOnly: true),
        new("en", "Traffic did not hinder me. Traffic did not hinder me. Traffic did not hinder me. Traffic", "NoTraffic", TextOnly: true),
        new("en", "Jack, there was no traffic.", "NoTraffic to Jack", TextOnly: true),
        new("en", "I did not wait", "note", TextOnly: true),
        new("en", "That pass was not my choice.", "note", TextOnly: true),
        new("en", "The spotter audio is broken.", "note", TextOnly: true),
        new("nl", "Carlo, de gearing staat al op de kortste verhouding.", "Setup AtMin FinalDrive+GearRatios", TextOnly: true),
        new("nl", "Jack, het verkeer hinderde me niet.", "NoTraffic to Jack", TextOnly: true),
        new("de", "Jack, der Verkehr hat mich nicht behindert.", "NoTraffic to Jack", TextOnly: true),
        new("fr", "Carlo, la barre anti-roulis est déconnectée.", "Setup AtMin AntiRollBar", TextOnly: true),
        // Asking Jack about the gear (Monza, 23 October 2026: "What about the gear?" was a note nobody answered)
        new("en", "What about the gear?", "Gear", TextOnly: true),
        new("en", "Jack, which gear should I use here?", "Gear to Jack", TextOnly: true),
        new("en", "Was I in the right gear?", "Gear", TextOnly: true),
        new("en", "what gear for turn six", "Gear", TextOnly: true),
        new("en", "Carlo, the gearing is already at the shortest.", "Setup AtMin FinalDrive+GearRatios", TextOnly: true),
        new("en", "I was in the wrong gear there.", "note", TextOnly: true),
        new("en", "You keep saying the gear every lap.", "note", TextOnly: true),
        new("nl", "Welke versnelling moet ik hier gebruiken?", "Gear", TextOnly: true),
        new("nl", "Jack, zat ik in de goede versnelling?", "Gear to Jack", TextOnly: true),
        new("de", "Welchen Gang soll ich hier nehmen?", "Gear", TextOnly: true),
        new("de", "Jack, war ich im richtigen Gang?", "Gear to Jack", TextOnly: true),
        new("fr", "Quel rapport je dois prendre ici ?", "Gear", TextOnly: true),
        new("fr", "Jack, j'étais en troisième ou en deuxième ?", "Gear to Jack", TextOnly: true),
        new("es", "¿Qué marcha uso aquí?", "Gear", TextOnly: true),
        new("es", "Jack, ¿iba en la marcha correcta?", "Gear to Jack", TextOnly: true),
        new("it", "Che marcia devo usare qui?", "Gear", TextOnly: true),
        new("it", "Jack, ero nella marcia giusta?", "Gear to Jack", TextOnly: true),
        new("pt", "Que marcha eu uso aqui?", "Gear", TextOnly: true),
        new("pt", "Jack, eu estava na marcha certa?", "Gear to Jack", TextOnly: true),
        new("pl", "Jaki bieg tutaj?", "Gear", TextOnly: true),
        new("pl", "Jack, czy byłem na dobrym biegu?", "Gear to Jack", TextOnly: true),
        new("ru", "Какую передачу здесь брать?", "Gear", TextOnly: true),
        new("ru", "Джек, я был на правильной передаче?", "Gear to Jack", TextOnly: true),
        new("ko", "여기서 몇 단 기어 써야 해요?", "Gear", TextOnly: true),
        new("ko", "잭, 기어 맞았어요?", "Gear to Jack", TextOnly: true),
        // The coaches as people to talk to (TalkBack.Chat, 23-24 October 2026): questions about the car, the weather, the laps,
        // the race and the driving, and what a driver says on the radio
        new("en", "Carlo, how are the tyres?", "Tyres to Carlo", TextOnly: true),
        new("en", "What are my tyre temps?", "Tyres", TextOnly: true),
        new("en", "What are the pressures?", "TyrePressures", TextOnly: true),
        new("en", "How are the brakes?", "Brakes", TextOnly: true),
        new("en", "Is it going to rain?", "Weather", TextOnly: true),
        new("en", "What's the track temp?", "Weather", TextOnly: true),
        new("en", "Do I have damage?", "Damage", TextOnly: true),
        new("en", "Is the car ok?", "Damage", TextOnly: true),
        new("en", "What was my last lap?", "LastLap", TextOnly: true),
        new("en", "What's my best lap?", "BestLap", TextOnly: true),
        new("en", "How's my pace?", "Pace", TextOnly: true),
        new("en", "Am I catching him?", "Pace", TextOnly: true),
        new("en", "Who's leading?", "Leader", TextOnly: true),
        new("en", "Fred, who's leading?", "Leader to Fred", TextOnly: true),
        new("en", "Any setup changes?", "SetupAdvice", TextOnly: true),
        new("en", "What should I change on the car?", "SetupAdvice", TextOnly: true),
        new("en", "Jack, how am I doing?", "HowAmIDoing to Jack", TextOnly: true),
        new("en", "Where am I losing time?", "WhereLosing", TextOnly: true),
        new("en", "What's my weakest corner?", "WhereLosing", TextOnly: true),
        new("en", "Where do I brake for turn five?", "BrakePoint Turn 5", TextOnly: true),
        new("en", "Where should I brake here?", "BrakePoint", TextOnly: true),
        new("en", "How was that lap?", "HowWasLap", TextOnly: true),
        new("en", "What should I work on?", "WhatToWorkOn", TextOnly: true),
        new("en", "Any tips?", "WhatToWorkOn", TextOnly: true),
        // Where the game takes the lap (TrackVerdicts, 13 November 2026): a question for Jack, before "where do I lose";
        // a remark about track limits stays a note
        new("en", "Where does the game take the lap?", "TrackLimits", TextOnly: true),
        new("en", "Jack, where are the track limits strict?", "TrackLimits to Jack", TextOnly: true),
        new("en", "Where do I lose my lap?", "TrackLimits", TextOnly: true),
        new("en", "Track limits?", "TrackLimits", TextOnly: true),
        new("en", "The track limits here are a joke.", "note", TextOnly: true),
        new("nl", "Waar keurt het spel de ronde af?", "TrackLimits", TextOnly: true),
        new("nl", "Jack, waar zijn de baanlimieten streng?", "TrackLimits to Jack", TextOnly: true),
        new("nl", "Waar raak ik mijn ronde kwijt?", "TrackLimits", TextOnly: true),
        new("nl", "De baanlimieten zijn hier belachelijk.", "note", TextOnly: true),
        new("de", "Wo streicht das Spiel die Runde?", "TrackLimits", TextOnly: true),
        new("de", "Wo sind die Streckenlimits streng?", "TrackLimits", TextOnly: true),
        new("fr", "Où est-ce que le jeu annule le tour ?", "TrackLimits", TextOnly: true),
        new("fr", "Où sont les limites de piste ?", "TrackLimits", TextOnly: true),
        new("es", "¿Dónde anula el juego la vuelta?", "TrackLimits", TextOnly: true),
        new("es", "¿Dónde están los límites de pista?", "TrackLimits", TextOnly: true),
        new("it", "Dove annulla il giro il gioco?", "TrackLimits", TextOnly: true),
        new("it", "Dove sono i limiti della pista?", "TrackLimits", TextOnly: true),
        new("pt", "Onde o jogo anula a volta?", "TrackLimits", TextOnly: true),
        new("pt", "Onde ficam os limites da pista?", "TrackLimits", TextOnly: true),
        new("pl", "Gdzie gra anuluje okrążenie?", "TrackLimits", TextOnly: true),
        new("pl", "Gdzie są limity toru?", "TrackLimits", TextOnly: true),
        new("ru", "Где игра аннулирует круг?", "TrackLimits", TextOnly: true),
        new("ru", "Где границы трассы строгие?", "TrackLimits", TextOnly: true),
        new("ko", "어디서 랩이 무효가 돼?", "TrackLimits", TextOnly: true),
        new("ko", "트랙 리밋은 어디가 엄격해?", "TrackLimits", TextOnly: true),
        new("ja", "どこでラップが無効になる？", "TrackLimits", TextOnly: true),
        new("ja", "Jack、トラックリミットはどこが厳しい？", "TrackLimits to Jack", TextOnly: true),
        new("en", "Thanks Jack.", "Thanks to Jack", TextOnly: true),
        new("en", "Cheers Carlo.", "Thanks to Carlo", TextOnly: true),
        new("en", "Radio check.", "RadioCheck", TextOnly: true),
        new("en", "Can you hear me?", "RadioCheck", TextOnly: true),
        new("en", "This is so frustrating, I keep spinning.", "Frustrated", TextOnly: true),
        new("en", "I'm getting tired.", "Tired", TextOnly: true),
        new("en", "Yes! What a lap!", "Happy", TextOnly: true),
        new("en", "My bad.", "Sorry", TextOnly: true),
        new("en", "Fred, how's the race going?", "RaceStatus to Fred", TextOnly: true),
        // "Stop telling me that" (MuteThat): the line just said is not said again; a remark with more in it stays a note
        new("en", "Stop telling me that.", "MuteThat", TextOnly: true),
        new("en", "I know.", "MuteThat", TextOnly: true),
        new("en", "Jack, I know.", "MuteThat to Jack", TextOnly: true),
        new("en", "Carlo, stop saying that.", "MuteThat to Carlo", TextOnly: true),
        new("en", "You already said that.", "MuteThat", TextOnly: true),
        new("en", "I know where to brake but the car won't turn in.", "note", TextOnly: true),
        new("nl", "Dat weet ik.", "MuteThat", TextOnly: true),
        new("nl", "Hou op met dat te zeggen.", "MuteThat", TextOnly: true),
        new("nl", "Jack, dat zei je al.", "MuteThat to Jack", TextOnly: true),
        new("de", "Das weiß ich schon.", "MuteThat", TextOnly: true),
        new("de", "Das hast du schon gesagt.", "MuteThat", TextOnly: true),
        new("fr", "Je sais.", "MuteThat", TextOnly: true),
        new("fr", "Arrête de dire ça.", "MuteThat", TextOnly: true),
        new("es", "Ya lo sé.", "MuteThat", TextOnly: true),
        new("es", "Deja de decir eso.", "MuteThat", TextOnly: true),
        new("it", "Lo so.", "MuteThat", TextOnly: true),
        new("it", "Me l'hai già detto.", "MuteThat", TextOnly: true),
        new("pt", "Eu sei.", "MuteThat", TextOnly: true),
        new("pt", "Você já disse isso.", "MuteThat", TextOnly: true),
        new("pl", "Wiem.", "MuteThat", TextOnly: true),
        new("pl", "Już to mówiłeś.", "MuteThat", TextOnly: true),
        new("ru", "Я знаю.", "MuteThat", TextOnly: true),
        new("ru", "Ты уже это говорил.", "MuteThat", TextOnly: true),
        new("ko", "알아.", "MuteThat", TextOnly: true),
        new("ko", "이미 말했잖아.", "MuteThat", TextOnly: true),
        // Push or save, the fastest lap, wets or slicks (24 October 2026)
        new("en", "Should I push?", "PushOrSave", TextOnly: true),
        new("en", "Carlo, can I push now?", "PushOrSave to Carlo", TextOnly: true),
        new("en", "Push or save?", "PushOrSave", TextOnly: true),
        new("en", "Do I need to save the tyres?", "PushOrSave", TextOnly: true),
        new("en", "Who has the fastest lap?", "FastestLap", TextOnly: true),
        new("en", "Fred, who has the fastest lap?", "FastestLap to Fred", TextOnly: true),
        new("en", "What's my fastest lap?", "BestLap", TextOnly: true),
        new("en", "Should I go to wets?", "TyreChoice", TextOnly: true),
        new("en", "Should I box for slicks?", "TyreChoice", TextOnly: true),
        new("en", "Is it time for wet tyres?", "TyreChoice", TextOnly: true),
        new("nl", "Moet ik pushen?", "PushOrSave", TextOnly: true),
        new("nl", "Wie heeft de snelste ronde?", "FastestLap", TextOnly: true),
        new("nl", "Moet ik naar regenbanden?", "TyreChoice", TextOnly: true),
        new("de", "Soll ich pushen?", "PushOrSave", TextOnly: true),
        new("de", "Wer hat die schnellste Runde?", "FastestLap", TextOnly: true),
        new("de", "Brauche ich Regenreifen?", "TyreChoice", TextOnly: true),
        new("fr", "Est-ce que je peux attaquer ?", "PushOrSave", TextOnly: true),
        new("fr", "Qui a le meilleur tour ?", "FastestLap", TextOnly: true),
        new("fr", "Je passe en pneus pluie ?", "TyreChoice", TextOnly: true),
        new("es", "¿Puedo apretar?", "PushOrSave", TextOnly: true),
        new("es", "¿Quién tiene la vuelta más rápida?", "FastestLap", TextOnly: true),
        new("es", "¿Pongo neumáticos de lluvia?", "TyreChoice", TextOnly: true),
        new("it", "Posso spingere?", "PushOrSave", TextOnly: true),
        new("it", "Chi ha il giro più veloce?", "FastestLap", TextOnly: true),
        new("it", "Qual è il mio giro più veloce?", "BestLap", TextOnly: true),
        new("it", "Metto le gomme da pioggia?", "TyreChoice", TextOnly: true),
        new("pt", "Posso acelerar?", "PushOrSave", TextOnly: true),
        new("pt", "Quem tem a volta mais rápida?", "FastestLap", TextOnly: true),
        new("pt", "Coloco pneus de chuva?", "TyreChoice", TextOnly: true),
        new("pl", "Czy mogę cisnąć?", "PushOrSave", TextOnly: true),
        new("pl", "Kto ma najszybsze okrążenie?", "FastestLap", TextOnly: true),
        new("pl", "Zakładamy opony deszczowe?", "TyreChoice", TextOnly: true),
        new("ru", "Можно атаковать?", "PushOrSave", TextOnly: true),
        new("ru", "У кого лучший круг?", "FastestLap", TextOnly: true),
        new("ru", "Ставить дождевые?", "TyreChoice", TextOnly: true),
        new("ko", "푸시해도 돼?", "PushOrSave", TextOnly: true),
        new("ko", "누가 가장 빠른 랩이야?", "FastestLap", TextOnly: true),
        new("ko", "레인 타이어로 바꿔?", "TyreChoice", TextOnly: true),
        // How Whisper base heard them (talkback-sim --speech --only ..., 24 October 2026)
        new("en", "Where should I break here?", "BrakePoint", TextOnly: true),
        new("en", "Where do I break the turn 5?", "BrakePoint Turn 5", TextOnly: true),
        new("en", "Carlos stops saying that.", "MuteThat to Carlo", TextOnly: true),
        new("en", "Stop pulling me that!", "MuteThat", TextOnly: true),
        new("en", "Who has the fastest life?", "FastestLap", TextOnly: true),
        new("en", "Fred, who is the fastest lap?", "FastestLap to Fred", TextOnly: true),
        new("en", "Push her save.", "PushOrSave", TextOnly: true),
        new("en", "Should I go to wet?", "TyreChoice", TextOnly: true),
        new("en", "Should I box for Flix?", "TyreChoice", TextOnly: true),
        new("en", "Radio kick", "RadioCheck", TextOnly: true),
        new("en", "Thanks, Chuck.", "Thanks to Jack", TextOnly: true),
        new("en", "What are my tear temps?", "Tyres", TextOnly: true),
        new("en", "How was that wrap?", "HowWasLap", TextOnly: true),
        new("en", "I need a break.", "Tired", TextOnly: true),
        new("nl", "Hau op met dat te zeggen.", "MuteThat", TextOnly: true),
        // A question to Carlo is no corner for Jack (24 October 2026: "wat gaan we vandaag doen" became "work on a corner named...")
        new("nl", "Carlo, wat gaan we vandaag doen?", "note", TextOnly: true),
        new("nl", "Carlos, Carlos, wat gaan we vandaag doen?", "note", TextOnly: true),
        new("nl", "Hek al los wat gaan we vandaag doen?", "note", TextOnly: true),
        new("nl", "Jack, wat heb jij geestegd aan?", "note", TextOnly: true),
        new("en", "Carlo, what are we doing today?", "note", TextOnly: true),
        new("nl", "Laten we aan de Lesmo werken.", "Corner Named", TextOnly: true),
        new("nl", "Jack, laten we aan de Lesmo werken.", "Corner Named to Jack", TextOnly: true),
        new("nl", "We heeft de snelste ronde.", "FastestLap", TextOnly: true),
        new("nl", "Moet ik naar de regen banden?", "TyreChoice", TextOnly: true),
        new("nl", "Hoe was die Ron?", "HowWasLap", TextOnly: true),
        // ...and what stays a note: remarks about the app or a coach, with a word of the questions in them
        new("en", "Why did Carlo tell me the tyres were cold?", "note", TextOnly: true),
        new("en", "The weather radar was wrong.", "note", TextOnly: true),
        new("en", "Jack said my pace was bad but it was my best lap.", "note", TextOnly: true),
        new("en", "The tyres were cold after the safety car and I lost the rear going into turn three.", "note", TextOnly: true),
        new("en", "When do we box for tyres?", "NextStop", TextOnly: true),
        new("nl", "Carlo, hoe zijn de banden?", "Tyres to Carlo", TextOnly: true),
        new("nl", "Wat is de bandenspanning?", "TyrePressures", TextOnly: true),
        // What this car can do (CarLimits, 10 Nov 2026), and a note that mentions the car and is no question
        new("en", "What can this car do?", "CarLimits", TextOnly: true),
        new("en", "How much grip does this car have?", "CarLimits", TextOnly: true),
        new("en", "Does this car have downforce?", "CarLimits", TextOnly: true),
        new("en", "Carlo, what is this car like?", "CarLimits to Carlo", TextOnly: true),
        new("nl", "Wat kan deze auto?", "CarLimits", TextOnly: true),
        new("nl", "Hoeveel grip heeft deze auto?", "CarLimits", TextOnly: true),
        new("de", "Was kann dieses Auto?", "CarLimits", TextOnly: true),
        new("de", "Hat dieses Auto viel Abtrieb?", "CarLimits", TextOnly: true),
        new("fr", "Que peut faire cette voiture ?", "CarLimits", TextOnly: true),
        new("fr", "Comment est cette voiture ?", "CarLimits", TextOnly: true),
        new("es", "¿Qué puede hacer este coche?", "CarLimits", TextOnly: true),
        new("es", "¿Cuánto agarre tiene este coche?", "CarLimits", TextOnly: true),
        new("it", "Cosa può fare questa macchina?", "CarLimits", TextOnly: true),
        new("it", "Quanto grip ha questa macchina?", "CarLimits", TextOnly: true),
        new("pt", "O que este carro consegue fazer?", "CarLimits", TextOnly: true),
        new("pt", "Este carro tem downforce?", "CarLimits", TextOnly: true),
        new("pl", "Co potrafi to auto?", "CarLimits", TextOnly: true),
        new("pl", "Ile przyczepności ma to auto?", "CarLimits", TextOnly: true),
        new("ru", "Что может эта машина?", "CarLimits", TextOnly: true),
        new("ru", "Сколько сцепления у этой машины?", "CarLimits", TextOnly: true),
        new("ko", "이 차는 뭘 할 수 있어?", "CarLimits", TextOnly: true),
        new("ko", "이 차 그립이 얼마나 돼?", "CarLimits", TextOnly: true),
        new("en", "This car felt nervous on the brakes today and I never found the limit in the fast corners.", "note", TextOnly: true),
        // Where to shift up (CarPower, 11 Nov 2026); questions about tyres and the stop that say "change" stay what they were
        new("en", "When do I shift?", "ShiftPoints", TextOnly: true),
        new("en", "When should I shift up?", "ShiftPoints", TextOnly: true),
        new("en", "Carlo, at what rpm should I shift?", "ShiftPoints to Carlo", TextOnly: true),
        new("en", "What are the shift points?", "ShiftPoints", TextOnly: true),
        new("en", "When should I change gear?", "ShiftPoints", TextOnly: true),
        new("nl", "Wanneer moet ik schakelen?", "ShiftPoints", TextOnly: true),
        new("nl", "Wanneer schakel ik op?", "ShiftPoints", TextOnly: true),
        new("nl", "Bij welk toerental moet ik schakelen?", "ShiftPoints", TextOnly: true),
        new("nl", "Carlo, wat is het schakelpunt?", "ShiftPoints to Carlo", TextOnly: true),
        new("de", "Wann soll ich schalten?", "ShiftPoints", TextOnly: true),
        new("de", "Bei welcher Drehzahl soll ich schalten?", "ShiftPoints", TextOnly: true),
        new("de", "Wann schalte ich hoch?", "ShiftPoints", TextOnly: true),
        new("fr", "Quand est-ce que je passe la vitesse ?", "ShiftPoints", TextOnly: true),
        new("fr", "À quel régime je passe le rapport ?", "ShiftPoints", TextOnly: true),
        new("fr", "Quand dois-je passer le rapport ?", "ShiftPoints", TextOnly: true),
        new("es", "¿Cuándo cambio de marcha?", "ShiftPoints", TextOnly: true),
        new("es", "¿A qué revoluciones cambio?", "ShiftPoints", TextOnly: true),
        new("es", "¿Cuándo debo subir de marcha?", "ShiftPoints", TextOnly: true),
        new("it", "Quando cambio marcia?", "ShiftPoints", TextOnly: true),
        new("it", "A che giri cambio?", "ShiftPoints", TextOnly: true),
        new("it", "Quando devo cambiare marcia?", "ShiftPoints", TextOnly: true),
        new("pt", "Quando troco de marcha?", "ShiftPoints", TextOnly: true),
        new("pt", "Com quantos giros devo trocar?", "ShiftPoints", TextOnly: true),
        new("pt", "Quando devo subir de marcha?", "ShiftPoints", TextOnly: true),
        new("pl", "Kiedy zmieniać bieg?", "ShiftPoints", TextOnly: true),
        new("pl", "Przy jakich obrotach mam zmieniać bieg?", "ShiftPoints", TextOnly: true),
        new("pl", "Kiedy mam zmienić bieg?", "ShiftPoints", TextOnly: true),
        new("ru", "Когда переключаться?", "ShiftPoints", TextOnly: true),
        new("ru", "На каких оборотах переключаться?", "ShiftPoints", TextOnly: true),
        new("ru", "Когда мне нужно переключать передачу?", "ShiftPoints", TextOnly: true),
        new("ko", "언제 변속해?", "ShiftPoints", TextOnly: true),
        new("ko", "몇 rpm에서 변속해?", "ShiftPoints", TextOnly: true),
        new("ko", "변속 타이밍이 언제야?", "ShiftPoints", TextOnly: true),
        new("nl", "Gaat het regenen?", "Weather", TextOnly: true),
        new("nl", "Heb ik schade?", "Damage", TextOnly: true),
        new("nl", "Wat was mijn laatste ronde?", "LastLap", TextOnly: true),
        new("nl", "Wat is mijn snelste ronde?", "BestLap", TextOnly: true),
        new("nl", "Wie ligt er aan de leiding?", "Leader", TextOnly: true),
        new("nl", "Jack, hoe doe ik het?", "HowAmIDoing to Jack", TextOnly: true),
        new("nl", "Waar verlies ik tijd?", "WhereLosing", TextOnly: true),
        new("nl", "Waar moet ik remmen in bocht vijf?", "BrakePoint Turn 5", TextOnly: true),
        new("nl", "Hoe was die ronde?", "HowWasLap", TextOnly: true),
        new("nl", "Heb je nog tips?", "WhatToWorkOn", TextOnly: true),
        new("nl", "Bedankt Jack.", "Thanks to Jack", TextOnly: true),
        new("nl", "Hoor je me?", "RadioCheck", TextOnly: true),
        new("nl", "Ik ben moe.", "Tired", TextOnly: true),
        new("nl", "Mijn fout.", "Sorry", TextOnly: true),
        new("nl", "Waarom zei Carlo dat de banden koud waren?", "note", TextOnly: true),
        new("de", "Carlo, wie sind die Reifen?", "Tyres to Carlo", TextOnly: true),
        new("de", "Wie ist der Reifendruck?", "TyrePressures", TextOnly: true),
        new("de", "Wird es regnen?", "Weather", TextOnly: true),
        new("de", "Habe ich einen Schaden?", "Damage", TextOnly: true),
        new("de", "Was war meine letzte Runde?", "LastLap", TextOnly: true),
        new("de", "Wer führt?", "Leader", TextOnly: true),
        new("de", "Jack, wie schlage ich mich?", "HowAmIDoing to Jack", TextOnly: true),
        new("de", "Wo verliere ich Zeit?", "WhereLosing", TextOnly: true),
        new("de", "Wo soll ich in Kurve fünf bremsen?", "BrakePoint Turn 5", TextOnly: true),
        new("de", "Wie war die Runde?", "HowWasLap", TextOnly: true),
        new("de", "Danke Carlo.", "Thanks to Carlo", TextOnly: true),
        new("de", "Ich bin müde.", "Tired", TextOnly: true),
        new("fr", "Carlo, comment sont les pneus ?", "Tyres to Carlo", TextOnly: true),
        new("fr", "Est-ce qu'il va pleuvoir ?", "Weather", TextOnly: true),
        new("fr", "Quel est mon meilleur tour ?", "BestLap", TextOnly: true),
        new("fr", "Qui est en tête ?", "Leader", TextOnly: true),
        new("fr", "Où est-ce que je perds du temps ?", "WhereLosing", TextOnly: true),
        new("fr", "Comment était ce tour ?", "HowWasLap", TextOnly: true),
        new("fr", "Merci Jack.", "Thanks to Jack", TextOnly: true),
        new("fr", "Je suis fatigué.", "Tired", TextOnly: true),
        new("es", "Carlo, ¿cómo están los neumáticos?", "Tyres to Carlo", TextOnly: true),
        new("es", "¿Va a llover?", "Weather", TextOnly: true),
        new("es", "¿Cuál es mi mejor vuelta?", "BestLap", TextOnly: true),
        new("es", "¿Quién va primero?", "Leader", TextOnly: true),
        new("es", "¿Dónde pierdo tiempo?", "WhereLosing", TextOnly: true),
        new("es", "¿Qué tal esa vuelta?", "HowWasLap", TextOnly: true),
        new("es", "Gracias Jack.", "Thanks to Jack", TextOnly: true),
        new("es", "Estoy cansado.", "Tired", TextOnly: true),
        new("it", "Carlo, come sono le gomme?", "Tyres to Carlo", TextOnly: true),
        new("it", "Pioverà?", "Weather", TextOnly: true),
        new("it", "Qual è il mio miglior giro?", "BestLap", TextOnly: true),
        new("it", "Chi è in testa?", "Leader", TextOnly: true),
        new("it", "Dove perdo tempo?", "WhereLosing", TextOnly: true),
        new("it", "Com'era quel giro?", "HowWasLap", TextOnly: true),
        new("it", "Grazie Jack.", "Thanks to Jack", TextOnly: true),
        new("it", "Sono stanco.", "Tired", TextOnly: true),
        new("pt", "Carlo, como estão os pneus?", "Tyres to Carlo", TextOnly: true),
        new("pt", "Vai chover?", "Weather", TextOnly: true),
        new("pt", "Qual é a minha melhor volta?", "BestLap", TextOnly: true),
        new("pt", "Quem está liderando?", "Leader", TextOnly: true),
        new("pt", "Onde estou perdendo tempo?", "WhereLosing", TextOnly: true),
        new("pt", "Como foi essa volta?", "HowWasLap", TextOnly: true),
        new("pt", "Valeu Jack.", "Thanks to Jack", TextOnly: true),
        new("pt", "Estou cansado.", "Tired", TextOnly: true),
        new("pl", "Carlo, jak opony?", "Tyres to Carlo", TextOnly: true),
        new("pl", "Czy będzie padać?", "Weather", TextOnly: true),
        new("pl", "Jakie jest moje najlepsze okrążenie?", "BestLap", TextOnly: true),
        new("pl", "Kto prowadzi?", "Leader", TextOnly: true),
        new("pl", "Gdzie tracę czas?", "WhereLosing", TextOnly: true),
        new("pl", "Jak było to okrążenie?", "HowWasLap", TextOnly: true),
        new("pl", "Dzięki Jack.", "Thanks to Jack", TextOnly: true),
        new("pl", "Jestem zmęczony.", "Tired", TextOnly: true),
        new("ru", "Карло, как шины?", "Tyres to Carlo", TextOnly: true),
        new("ru", "Будет дождь?", "Weather", TextOnly: true),
        new("ru", "Какой мой лучший круг?", "BestLap", TextOnly: true),
        new("ru", "Кто лидирует?", "Leader", TextOnly: true),
        new("ru", "Где я теряю время?", "WhereLosing", TextOnly: true),
        new("ru", "Как прошёл круг?", "HowWasLap", TextOnly: true),
        new("ru", "Спасибо, Джек.", "Thanks to Jack", TextOnly: true),
        new("ru", "Я устал.", "Tired", TextOnly: true),
        new("ko", "카를로, 타이어 어때?", "Tyres to Carlo", TextOnly: true),
        new("ko", "비 와?", "Weather", TextOnly: true),
        new("ko", "베스트 랩이 뭐야?", "BestLap", TextOnly: true),
        new("ko", "누가 선두야?", "Leader", TextOnly: true),
        new("ko", "어디서 시간을 잃고 있어?", "WhereLosing", TextOnly: true),
        new("ko", "방금 랩 어땠어?", "HowWasLap", TextOnly: true),
        new("ko", "고마워 잭.", "Thanks to Jack", TextOnly: true),
        new("ko", "피곤해.", "Tired", TextOnly: true),
        // Telling Carlo about the race (23 October 2026): length, stops, tyres, refuelling, weather, multipliers
        new("en", "Carlo, the race is 20 laps.", "Race laps=20"),
        new("en", "Carlo, it's a 45 minute race with one mandatory stop.", "Race minutes=45 stops=1"),
        new("en", "Carlo, rain is expected around lap 12.", "Race RainExpected@12"),
        new("en", "Carlo, the race lasts 1.5 hours, no refuelling.", "Race minutes=90 refuel=false", TextOnly: true),
        // The owner's own words for it (24 October 2026), and what Whisper made of them
        new("nl", "Carlo, de volgende race heeft een lengte van 20 ronden.", "Race laps=20", TextOnly: true),
        new("nl", "Carlo, raceplan aanpassen, lengte 20 ronden.", "Race laps=20", TextOnly: true),
        new("nl", "Carlo, zet het raceplan op 20 ronden.", "Race laps=20", TextOnly: true),
        new("nl", "Carlo, bij volgende race heeft een lengte van 20 gronden.", "Race laps=20", TextOnly: true),
        new("en", "Carlo, set the race plan to 20 laps.", "Race laps=20", TextOnly: true),
        new("en", "Carlo, the race length is 25 laps.", "Race laps=25", TextOnly: true),
        new("en", "Carlo, two mandatory pit stops and tyre change is mandatory.", "Race stops=2 tyres", TextOnly: true),
        new("en", "Carlo, double fuel usage and triple tyre wear.", "Race fuel=2 wear=3", TextOnly: true),
        new("en", "Carlo, fuel usage is 1.5x.", "Race fuel=1.5", TextOnly: true),
        new("en", "Carlo, it will stay dry.", "Race Dry", TextOnly: true),
        new("en", "Carlo, the race is an hour.", "Race minutes=60", TextOnly: true),
        new("en", "How long is the race?", "note", TextOnly: true),
        new("en", "Carlo, ten laps to go.", "LapsLeft to Carlo", TextOnly: true),
        new("en", "Carlo said rain is expected but it stayed dry.", "note", TextOnly: true),
        new("en", "Carlo, when is my next stop?", "NextStop to Carlo", TextOnly: true),
        // The owner's own words in an ACC race (11 November 2026), after Carlo kept calling him in; they were taken for a setup
        // fact ("which setting do you mean?"), then for a question about the next stop
        new("en", "Carlo, there is no pit stop in this race.", "Race stops=0", TextOnly: true),
        new("en", "Hello, there is no pit stop in this race.", "Race stops=0", TextOnly: true),
        new("en", "Carlo, we are not going to pit.", "Race stops=0", TextOnly: true),
        new("en", "Carlo, there is no ABS on this car.", "Setup Fixed Abs", TextOnly: true),
        new("nl", "Carlo, er is geen pitstop in deze race.", "Race stops=0", TextOnly: true),
        new("de", "Carlo, es gibt keinen Boxenstopp in diesem Rennen.", "Race stops=0", TextOnly: true),
        new("pl", "Carlo, nie ma pit stopu w tym wyścigu.", "Race stops=0", TextOnly: true),
        new("ru", "Карло, в этой гонке нет пит-стопов.", "Race stops=0", TextOnly: true),
        // "What's my time?" went to the AI (Assetto Corsa, 11 November 2026), and "the fastest time on the track" was heard as
        // "the fastest type on the strike"
        new("en", "Jack, what's my time?", "LastLap to Jack", TextOnly: true),
        new("en", "What time did I do?", "LastLap", TextOnly: true),
        new("en", "Jack, what's the fastest time on the track?", "FastestLap to Jack", TextOnly: true),
        new("en", "Jack, what's the fastest type on the strike?", "FastestLap to Jack", TextOnly: true),
        new("en", "What is the lap record?", "FastestLap", TextOnly: true),
        new("nl", "Wat is mijn tijd?", "LastLap", TextOnly: true),
        new("de", "Was ist meine Zeit?", "LastLap", TextOnly: true),
        new("fr", "Quel est mon temps ?", "LastLap", TextOnly: true),
        new("es", "¿Cuál es mi tiempo?", "LastLap", TextOnly: true),
        new("it", "Qual è il mio tempo?", "LastLap", TextOnly: true),
        new("pt", "Qual é o meu tempo?", "LastLap", TextOnly: true),
        new("pl", "Jaki mam czas?", "LastLap", TextOnly: true),
        new("ru", "Какое у меня время?", "LastLap", TextOnly: true),
        new("ko", "내 기록이 뭐야?", "LastLap", TextOnly: true),
        new("nl", "Carlo, de race is 20 rondes met een verplichte stop.", "Race laps=20 stops=1"),
        new("nl", "Carlo, er wordt regen verwacht rond ronde 15.", "Race RainExpected@15", TextOnly: true),
        new("de", "Carlo, das Rennen dauert 60 Minuten, Pflichtstopp.", "Race minutes=60 stops=1", TextOnly: true),
        new("fr", "Carlo, la course dure 30 tours, pas de ravitaillement.", "Race laps=30 refuel=false", TextOnly: true),
        new("es", "Carlo, la carrera es de 25 vueltas y va a llover.", "Race laps=25 RainExpected", TextOnly: true),
        new("it", "Carlo, la gara dura un'ora e mezza.", "Race minutes=90", TextOnly: true),
        new("pl", "Carlo, wyścig trwa 40 minut, obowiązkowy pit stop.", "Race minutes=40 stops=1", TextOnly: true),
        new("pt", "Carlo, a corrida tem 30 voltas, vai chover.", "Race laps=30 RainExpected", TextOnly: true),
        new("ru", "Карло, гонка 20 кругов, дождь ожидается на 10-м круге.", "Race laps=20 RainExpected@10", TextOnly: true),
        new("ko", "카를로, 레이스는 20랩이고 의무 피트 스톱이 있어.", "Race laps=20 stops=1", TextOnly: true),

        // Dutch: questions for Carlo
        new("nl", "Carlo, hoeveel brandstof hebben we nog?", "Fuel to Carlo"),
        new("nl", "Brandstof?", "Fuel"),
        new("nl", "Halen we het einde?", "Fuel"),
        new("nl", "Hoeveel rondes nog?", "LapsLeft"),
        new("nl", "Hoe lang nog?", "LapsLeft"),
        new("nl", "Wanneer moet ik naar binnen?", "NextStop"),
        new("nl", "Carlo, wanneer moet ik pitten?", "NextStop to Carlo"),
        new("nl", "Wat is het gat met de auto voor me?", "GapAhead"),
        new("nl", "Hoe groot is het verschil met de auto achter me?", "GapBehind"),
        new("nl", "Wie zit er achter me?", "GapBehind"),
        new("nl", "Wat is het gat?", "Gap"),
        new("nl", "Hoeveelste lig ik?", "Position"),
        new("nl", "Op welke plek sta ik?", "Position"),
        // Dutch: commands
        new("nl", "Herhaal dat even.", "Repeat"),
        new("nl", "Wat zei je?", "Repeat"),
        new("nl", "Jack, stil.", "Quiet to Jack"),
        new("nl", "Iedereen even stil.", "Quiet to everyone"),
        new("nl", "Hou je mond, Fred.", "Quiet to Fred"),
        new("nl", "Jack, je mag weer praten.", "TalkAgain to Jack"),
        // Dutch: notes (the first two are the driver's own, 9 October)
        new("nl", "Carlos zegt no passing yellow, maar de yellow komt omdat ik zelf van de baan af lig.", "note"),
        new("nl", "Dat was slecht advies.", "note"),
        new("nl", "Ik hoef niet te horen dat ik van de baan af ga, want dat weet ik wel.", "note"),
        new("nl", "Carlo riep te vroeg box.", "note"),
        new("nl", "De brandstofmelding klopte niet.", "note"),
        new("nl", "Ik wil dat Carlo elke ronde het gat zegt.", "note"),
        new("nl", "Volgens mij wordt er nu vergeleken met de snelste rit met droog asfalt.", "note"),
        // Dutch as Whisper base wrote it
        new("nl", "Kallo, stil.", "Quiet to Carlo", TextOnly: true),
        new("nl", "Ja, ik stil.", "Quiet to Jack", TextOnly: true),
        new("nl", "Jakstill", "Quiet to Jack", TextOnly: true),
        new("nl", "Hoe je mond vred.", "Quiet to Fred", TextOnly: true),
        new("nl", "Kallo, hoe veel brandstofs hebben we nog", "Fuel", TextOnly: true),
        new("nl", "Ja, je mag weer praten.", "TalkAgain", TextOnly: true),
        new("nl", "De brandstofmelding klopt een nieuw.", "note", TextOnly: true),

        // German: questions for Carlo
        new("de", "Carlo, wie viel Sprit haben wir noch?", "Fuel to Carlo"),
        new("de", "Sprit?", "Fuel"),
        new("de", "Reicht es bis zum Ende?", "Fuel"),
        new("de", "Wie viele Runden noch?", "LapsLeft"),
        new("de", "Wie lange noch?", "LapsLeft"),
        new("de", "Wann muss ich an die Box?", "NextStop"),
        new("de", "Carlo, wann ist der nächste Boxenstopp?", "NextStop to Carlo"),
        new("de", "Soll ich diese Runde reinkommen?", "NextStop"),
        new("de", "Wie groß ist der Abstand?", "Gap"),
        new("de", "Abstand nach vorne?", "GapAhead"),
        new("de", "Wer ist hinter mir?", "GapBehind"),
        new("de", "Hey Carlo, wie groß ist der Rückstand auf den Führenden?", "GapAhead to Carlo"),
        new("de", "Auf welcher Position bin ich?", "Position"),
        // German: commands
        new("de", "Wiederhol das bitte.", "Repeat"),
        new("de", "Jack, sag das nochmal.", "Repeat to Jack"),
        new("de", "Was hast du gesagt?", "Repeat"),
        new("de", "Jack, Ruhe.", "Quiet to Jack"),
        new("de", "Eine Runde Ruhe, bitte.", "Quiet"),
        new("de", "Alle mal still.", "Quiet to everyone"),
        new("de", "Halt die Klappe, Fred.", "Quiet to Fred"),
        new("de", "Jack, du kannst wieder reden.", "TalkAgain to Jack"),
        // German: notes
        new("de", "Carlo hat gesagt, ich soll diese Runde reinkommen, aber ich hatte noch Sprit für zwei Runden.", "note"),
        new("de", "Die Spritansage war falsch.", "note"),
        new("de", "Jack sagt mir ständig, ich soll in Kurve fünf früher bremsen.", "note"),
        new("de", "Warum hat Carlo mich wegen der Reifen reingeholt?", "note"),
        new("de", "Der Abstand, den Fred genannt hat, stimmte nicht.", "note"),
        new("de", "Hör auf, mir das zu sagen.", "note"),
        new("de", "Ich will, dass Carlo mir jede Runde den Abstand sagt.", "note"),
        new("de", "Zu viele Ansagen über den Sprit.", "note"),
        new("de", "Das Boxensignal kam zu spät.", "note"),
        new("de", "Kurve acht, ich war nicht neben der Strecke.", "note"),
        new("de", "Danke.", "Thanks"),
        new("de", "Jack.", "note"),

        // French: questions for Carlo
        new("fr", "Carlo, combien d'essence il nous reste ?", "Fuel to Carlo"),
        new("fr", "Combien d'essence ?", "Fuel"),
        new("fr", "Est-ce qu'on tient jusqu'à la fin ?", "Fuel"),
        new("fr", "Combien de tours restants ?", "LapsLeft"),
        new("fr", "Il reste combien de temps ?", "LapsLeft"),
        new("fr", "Quand est-ce que je rentre au stand ?", "NextStop"),
        new("fr", "Carlo, c'est quand le prochain arrêt ?", "NextStop to Carlo"),
        new("fr", "Quel est l'écart ?", "Gap"),
        new("fr", "L'écart avec la voiture devant ?", "GapAhead"),
        new("fr", "Qui est derrière moi ?", "GapBehind"),
        new("fr", "Hé Carlo, quel est l'écart avec le leader ?", "GapAhead to Carlo"),
        new("fr", "Je suis en quelle position ?", "Position"),
        // French: commands
        new("fr", "Répète, s'il te plaît.", "Repeat"),
        new("fr", "Jack, redis-le.", "Repeat to Jack"),
        new("fr", "Qu'est-ce que tu as dit ?", "Repeat"),
        new("fr", "Jack, silence.", "Quiet to Jack"),
        new("fr", "Silence pendant un tour, s'il te plaît.", "Quiet"),
        new("fr", "Tout le monde, silence.", "Quiet to everyone"),
        new("fr", "Tais-toi, Fred.", "Quiet to Fred"),
        new("fr", "Jack, tu peux reparler.", "TalkAgain to Jack"),
        // French: notes
        new("fr", "Carlo a dit de rentrer ce tour, mais j'avais de l'essence pour deux tours.", "note"),
        new("fr", "Cette annonce d'essence était fausse.", "note"),
        new("fr", "Jack me dit toujours de freiner plus tôt au virage cinq.", "note"),
        new("fr", "Pourquoi Carlo m'a fait rentrer pour les pneus ?", "note"),
        new("fr", "L'écart que Fred a donné n'était pas bon.", "note"),
        new("fr", "Arrête de me dire ça.", "note"),
        new("fr", "Je veux que Carlo me donne l'écart à chaque tour.", "note"),
        new("fr", "Trop de messages sur l'essence.", "note"),
        new("fr", "L'appel au stand est venu trop tard.", "note"),
        new("fr", "Virage huit, je n'étais pas hors piste.", "note"),
        new("fr", "Et ça, c'était le bon moment pour rentrer ?", "note"),
        new("fr", "Merci.", "Thanks"),
        new("fr", "Répète trop souvent les mêmes messages.", "note"),

        // Spanish: questions for Carlo
        new("es", "Carlo, ¿cuánto combustible nos queda?", "Fuel to Carlo"),
        new("es", "¿Combustible?", "Fuel"),
        new("es", "¿Llegamos al final?", "Fuel"),
        new("es", "¿Cuántas vueltas quedan?", "LapsLeft"),
        new("es", "¿Cuánto tiempo queda?", "LapsLeft"),
        new("es", "¿Cuándo entro a boxes?", "NextStop"),
        new("es", "Carlo, ¿cuándo es la próxima parada?", "NextStop to Carlo"),
        new("es", "¿Cuál es la diferencia?", "Gap"),
        new("es", "¿Diferencia con el de delante?", "GapAhead"),
        new("es", "¿Quién va detrás de mí?", "GapBehind"),
        new("es", "¿A qué distancia está el coche de atrás?", "GapBehind"),
        new("es", "¿En qué posición voy?", "Position"),
        // Spanish: commands
        new("es", "Repite eso, por favor.", "Repeat"),
        new("es", "Jack, dilo otra vez.", "Repeat to Jack"),
        new("es", "¿Qué has dicho?", "Repeat"),
        new("es", "Jack, silencio.", "Quiet to Jack"),
        new("es", "Silencio una vuelta, por favor.", "Quiet"),
        new("es", "Todos, silencio.", "Quiet to everyone"),
        new("es", "Cállate, Fred.", "Quiet to Fred"),
        new("es", "Jack, ya puedes hablar.", "TalkAgain to Jack"),
        // Spanish: notes
        new("es", "Carlo dijo que entrara en esta vuelta, pero tenía combustible para dos más.", "note"),
        new("es", "Ese aviso de combustible estaba mal.", "note"),
        new("es", "Jack siempre me dice que frene antes en la curva cinco.", "note"),
        new("es", "¿Por qué Carlo me llamó a boxes por los neumáticos?", "note"),
        new("es", "La diferencia que dio Fred no era correcta.", "note"),
        new("es", "Deja de decirme eso.", "MuteThat"),
        new("es", "Quiero que Carlo me diga la diferencia cada vuelta.", "note"),
        new("es", "Demasiados mensajes sobre el combustible.", "note"),
        new("es", "La llamada a boxes llegó demasiado tarde.", "note"),
        new("es", "Curva ocho, no me salí de la pista.", "note"),
        new("es", "Gracias.", "Thanks"),
        new("es", "Repite siempre lo mismo.", "note"),

        // Italian: questions for Carlo
        new("it", "Carlo, quanto carburante abbiamo?", "Fuel to Carlo"),
        new("it", "Carburante?", "Fuel"),
        new("it", "Arriviamo alla fine?", "Fuel"),
        new("it", "Quanti giri mancano?", "LapsLeft"),
        new("it", "Quanto tempo manca?", "LapsLeft"),
        new("it", "Quando rientro ai box?", "NextStop"),
        new("it", "Carlo, quando è la prossima sosta?", "NextStop to Carlo"),
        new("it", "Qual è il distacco?", "Gap"),
        new("it", "Distacco dalla macchina davanti?", "GapAhead"),
        new("it", "Chi c'è dietro di me?", "GapBehind"),
        new("it", "In che posizione sono?", "Position"),
        // Italian: commands
        new("it", "Ripeti, per favore.", "Repeat"),
        new("it", "Jack, ripetilo.", "Repeat to Jack"),
        new("it", "Cosa hai detto?", "Repeat"),
        new("it", "Jack, silenzio.", "Quiet to Jack"),
        new("it", "Silenzio per un giro, per favore.", "Quiet"),
        new("it", "Tutti zitti.", "Quiet to everyone"),
        new("it", "Stai zitto, Fred.", "Quiet to Fred"),
        new("it", "Jack, puoi parlare di nuovo.", "TalkAgain to Jack"),
        // Italian: notes
        new("it", "Carlo ha detto di rientrare questo giro, ma avevo benzina per altri due.", "note"),
        new("it", "Quella chiamata sul carburante era sbagliata.", "note"),
        new("it", "Jack continua a dirmi di frenare prima alla curva cinque.", "note"),
        new("it", "Perché Carlo mi ha chiamato ai box per le gomme?", "note"),
        new("it", "Il distacco che ha dato Fred non era giusto.", "note"),
        new("it", "Smettila di dirmelo.", "note"),
        new("it", "Voglio che Carlo mi dica il distacco ogni giro.", "note"),
        new("it", "Troppi messaggi sul carburante.", "note"),
        new("it", "La chiamata ai box è arrivata troppo tardi.", "note"),
        new("it", "Curva otto, non sono uscito di pista.", "note"),
        new("it", "Grazie.", "Thanks"),

        // Portuguese (Brazil): questions for Carlo
        new("pt", "Carlo, quanto combustível nós temos?", "Fuel to Carlo"),
        new("pt", "Combustível?", "Fuel"),
        new("pt", "Dá pra chegar até o final?", "Fuel"),
        new("pt", "Quantas voltas faltam?", "LapsLeft"),
        new("pt", "Quanto tempo falta?", "LapsLeft"),
        new("pt", "Quando eu paro nos boxes?", "NextStop"),
        new("pt", "Carlo, quando é a próxima parada?", "NextStop to Carlo"),
        new("pt", "Qual é a diferença?", "Gap"),
        new("pt", "Diferença para o carro da frente?", "GapAhead"),
        new("pt", "Quem está atrás de mim?", "GapBehind"),
        new("pt", "Em que posição eu estou?", "Position"),
        // Portuguese: commands
        new("pt", "Repete, por favor.", "Repeat"),
        new("pt", "Jack, fala de novo.", "Repeat to Jack"),
        new("pt", "O que você disse?", "Repeat"),
        new("pt", "Jack, silêncio.", "Quiet to Jack"),
        new("pt", "Silêncio por uma volta, por favor.", "Quiet"),
        new("pt", "Todo mundo quieto.", "Quiet to everyone"),
        new("pt", "Cala a boca, Fred.", "Quiet to Fred"),
        new("pt", "Jack, pode falar de novo.", "TalkAgain to Jack"),
        // Portuguese: notes
        new("pt", "O Carlo disse para parar nesta volta, mas eu tinha combustível para mais duas.", "note"),
        new("pt", "Aquele aviso de combustível estava errado.", "note"),
        new("pt", "O Jack fica me dizendo para frear mais cedo na curva cinco.", "note"),
        new("pt", "Por que o Carlo me chamou para os boxes por causa dos pneus?", "note"),
        new("pt", "A diferença que o Fred deu não estava certa.", "note"),
        new("pt", "Para de me dizer isso.", "note"),
        new("pt", "Eu quero que o Carlo me diga a diferença toda volta.", "note"),
        new("pt", "Mensagens demais sobre o combustível.", "note"),
        new("pt", "A chamada para o box veio tarde demais.", "note"),
        new("pt", "Curva oito, eu não saí da pista.", "note"),
        new("pt", "Obrigado.", "Thanks"),
        new("pt", "Repete sempre a mesma coisa.", "note"),

        // Polish: questions for Carlo
        new("pl", "Carlo, ile paliwa nam zostało?", "Fuel to Carlo"),
        new("pl", "Paliwo?", "Fuel"),
        new("pl", "Czy dojedziemy do końca?", "Fuel"),
        new("pl", "Ile okrążeń zostało?", "LapsLeft"),
        new("pl", "Ile czasu zostało?", "LapsLeft"),
        new("pl", "Kiedy zjazd do boksu?", "NextStop"),
        new("pl", "Carlo, kiedy następny pit stop?", "NextStop to Carlo"),
        new("pl", "Jaki jest odstęp?", "Gap"),
        new("pl", "Odstęp do auta z przodu?", "GapAhead"),
        new("pl", "Kto jest za mną?", "GapBehind"),
        new("pl", "Jak daleko jest auto za mną?", "GapBehind"),
        new("pl", "Na której pozycji jestem?", "Position"),
        // Polish: commands
        new("pl", "Powtórz, proszę.", "Repeat"),
        new("pl", "Jack, powtórz to.", "Repeat to Jack"),
        new("pl", "Co powiedziałeś?", "Repeat"),
        new("pl", "Proszę?", "Repeat"),
        new("pl", "Jack, cisza.", "Quiet to Jack"),
        new("pl", "Wszyscy cicho.", "Quiet to everyone"),
        new("pl", "Zamknij się, Fred.", "Quiet to Fred"),
        new("pl", "Jack, możesz znowu mówić.", "TalkAgain to Jack"),
        // Polish: notes
        new("pl", "Carlo powiedział, żeby zjechać na tym okrążeniu, ale miałem paliwo na jeszcze dwa.", "note"),
        new("pl", "Ten komunikat o paliwie był błędny.", "note"),
        new("pl", "Jack ciągle mi mówi, żebym hamował wcześniej w piątym zakręcie.", "note"),
        new("pl", "Dlaczego Carlo wezwał mnie do boksu po opony?", "note"),
        new("pl", "Odstęp, który podał Fred, był zły.", "note"),
        new("pl", "Przestań mi to mówić.", "note"),
        new("pl", "Chcę, żeby Carlo co okrążenie podawał mi odstęp.", "note"),
        new("pl", "Za dużo komunikatów o paliwie.", "note"),
        new("pl", "Wezwanie do boksu przyszło za późno.", "note"),
        new("pl", "Ósmy zakręt, nie wypadłem z toru.", "note"),
        new("pl", "Dziękuję.", "Thanks"),

        // Russian: questions for Carlo
        new("ru", "Карло, сколько у нас топлива?", "Fuel to Carlo"),
        new("ru", "Топливо?", "Fuel"),
        new("ru", "Хватит до финиша?", "Fuel"),
        new("ru", "Сколько кругов осталось?", "LapsLeft"),
        new("ru", "Сколько времени осталось?", "LapsLeft"),
        new("ru", "Когда мне в боксы?", "NextStop"),
        new("ru", "Карло, когда следующий пит-стоп?", "NextStop to Carlo"),
        new("ru", "Какой отрыв?", "Gap"),
        new("ru", "Какое отставание от машины впереди?", "GapAhead"),
        new("ru", "Кто сзади?", "GapBehind"),
        new("ru", "Какая у меня позиция?", "Position"),
        new("ru", "Какое я место?", "Position"),
        // Russian: commands
        new("ru", "Повтори, пожалуйста.", "Repeat"),
        new("ru", "Джек, повтори ещё раз.", "Repeat to Jack"),
        new("ru", "Что ты сказал?", "Repeat"),
        new("ru", "Джек, тихо.", "Quiet to Jack"),
        new("ru", "Помолчи один круг, пожалуйста.", "Quiet"),
        new("ru", "Все, замолчите.", "Quiet to everyone"),
        new("ru", "Заткнись, Фред.", "Quiet to Fred"),
        new("ru", "Джек, можешь снова говорить.", "TalkAgain to Jack"),
        // Russian: notes
        new("ru", "Карло сказал заехать на этом круге, но у меня было топлива ещё на два.", "note"),
        new("ru", "Это сообщение о топливе было неправильным.", "note"),
        new("ru", "Джек всё время говорит мне тормозить раньше в пятом повороте.", "note"),
        new("ru", "Почему Карло позвал меня в боксы за шинами?", "note"),
        new("ru", "Отрыв, который назвал Фред, был неверный.", "note"),
        new("ru", "Перестань мне это говорить.", "note"),
        new("ru", "Хочу, чтобы Карло каждый круг говорил мне отрыв.", "note"),
        new("ru", "Слишком много сообщений о топливе.", "note"),
        new("ru", "Вызов в боксы был слишком поздно.", "note"),
        new("ru", "Восьмой поворот, я не вылетал с трассы.", "note"),
        new("ru", "Спасибо.", "Thanks"),
        new("ru", "Повторил это дважды.", "note"),
        new("ru", "Повторите.", "Repeat"),

        // Korean: questions for Carlo
        new("ko", "카를로, 연료 얼마나 남았어?", "Fuel to Carlo"),
        new("ko", "연료는?", "Fuel"),
        new("ko", "끝까지 갈 수 있어?", "Fuel"),
        new("ko", "몇 랩 남았어?", "LapsLeft"),
        new("ko", "시간 얼마나 남았어?", "LapsLeft"),
        new("ko", "언제 피트인해?", "NextStop"),
        new("ko", "카를로, 다음 피트스톱은 언제야?", "NextStop to Carlo"),
        new("ko", "간격은?", "Gap"),
        new("ko", "앞차와 간격은?", "GapAhead"),
        new("ko", "뒤에 누가 있어?", "GapBehind"),
        new("ko", "몇 위야?", "Position"),
        // Korean: commands
        new("ko", "다시 말해 줘.", "Repeat"),
        new("ko", "잭, 다시 한 번.", "Repeat to Jack"),
        new("ko", "뭐라고?", "Repeat"),
        new("ko", "잭, 조용히 해.", "Quiet to Jack"),
        new("ko", "한 랩 동안 조용히 해 줘.", "Quiet"),
        new("ko", "모두 조용히 해.", "Quiet to everyone"),
        new("ko", "프레드, 닥쳐.", "Quiet to Fred"),
        new("ko", "잭, 다시 말해도 돼.", "TalkAgain to Jack"),
        // Korean: notes
        new("ko", "카를로가 이번 랩에 들어오라고 했는데 연료가 두 랩 더 있었어.", "note"),
        new("ko", "그 연료 콜은 틀렸어.", "note"),
        new("ko", "잭이 5번 코너에서 더 일찍 브레이크 하라고 계속 말해.", "note"),
        new("ko", "왜 카를로가 타이어 때문에 나를 불렀어?", "note"),
        new("ko", "프레드가 말한 간격은 맞지 않았어.", "note"),
        new("ko", "그 말 그만해.", "note"),
        new("ko", "카를로가 매 랩 간격을 말해 줬으면 좋겠어.", "note"),
        new("ko", "연료 얘기가 너무 많아.", "note"),
        new("ko", "피트 콜이 너무 늦었어.", "note"),
        new("ko", "8번 코너, 나 트랙 밖으로 안 나갔어.", "note"),
        new("ko", "고마워.", "Thanks"),

        // As Whisper base wrote them in the --speech runs of 22 October (Supertonic M1/F2, clean and with engine noise)
        new("de", "Kalo, wieviel Sprit haben wir noch?", "Fuel to Carlo", TextOnly: true),
        new("de", "Abständig vorne.", "GapAhead", TextOnly: true),
        new("de", "Wiederholt das bitter.", "Repeat", TextOnly: true),
        new("de", "Wiederhör das bitte.", "Repeat", TextOnly: true),
        new("de", "Ja, sagt das nochmal.", "Repeat", TextOnly: true),
        new("de", "soll ich diese Runde einkommen?", "NextStop", TextOnly: true),
        new("de", "Wie lang er noch?", "LapsLeft", TextOnly: true),
        new("de", "Wie lange?", "LapsLeft", TextOnly: true),
        new("fr", "Répète si de play.", "Repeat", TextOnly: true),
        new("fr", "Répète si je te plaît.", "Repeat", TextOnly: true),
        new("fr", "Qu'est ce que tu as", "Repeat", TextOnly: true),
        new("fr", "Tout le monde se lance.", "Quiet to everyone", TextOnly: true),
        new("fr", "Tout le monde s'ilense", "Quiet to everyone", TextOnly: true),
        new("fr", "Carlo combien de sens s'il nous reste ?", "Fuel to Carlo", TextOnly: true),
        new("fr", "combien de coups restants ?", "LapsLeft", TextOnly: true),
        new("fr", "Les car avec la voiture devant ?", "GapAhead", TextOnly: true),
        new("fr", "Quel est le car ?", "Gap", TextOnly: true),
        // French as Whisper small wrote it (the app's French model), with a second of silence after the recording. "Car le",
        // "Car là" for Carlo stays without the name (a question Carlo answers anyway).
        new("fr", "Combien descense ?", "Fuel", TextOnly: true),
        new("fr", "Combien de sources ?", "Fuel", TextOnly: true),
        new("fr", "Combien des sens ?", "Fuel", TextOnly: true),
        new("fr", "Car le comien de sens si nous reste.", "Fuel", TextOnly: true),
        new("fr", "Car là, combien de descents s'il nous reste ?", "Fuel", TextOnly: true),
        new("fr", "Est-ce qu'on tire jusqu'à la fin?", "Fuel", TextOnly: true),
        new("fr", "Combien de tout le reste ?", "LapsLeft", TextOnly: true),
        new("fr", "Combien de tout est-ce qu'on reste ?", "LapsLeft", TextOnly: true),
        new("fr", "Carlos est quand le prochain rêve.", "NextStop to Carlo", TextOnly: true),
        new("fr", "Écarde devant.", "GapAhead", TextOnly: true),
        new("fr", "Écarte devant.", "GapAhead", TextOnly: true),
        new("fr", "Et quart devant.", "GapAhead", TextOnly: true),
        new("fr", "Quel est les cartes?", "Gap", TextOnly: true),
        new("fr", "Et Carlo, quel est l'écart avec l'idée ?", "GapAhead to Carlo", TextOnly: true),
        new("fr", "Et carlotte, quel est l'écart avec l'idée ?", "GapAhead to Carlo", TextOnly: true),
        new("fr", "Et car, donc, quelle est l'écart avec l'idée ?", "GapAhead", TextOnly: true),
        new("fr", "Jacques Roddille", "Repeat to Jack", TextOnly: true),
        new("fr", "Jacques Rodidile.", "Repeat to Jack", TextOnly: true),
        new("fr", "Répétit-je de plaît.", "Repeat", TextOnly: true),
        new("fr", "Répétit, je te plaît.", "Repeat", TextOnly: true),
        new("fr", "Célance pendant un tour s'il te plaît.", "Quiet", TextOnly: true),
        new("fr", "s'élance pendant un tour s'il te plaît.", "Quiet", TextOnly: true),
        new("fr", "T'es toi Fred ?", "Quiet to Fred", TextOnly: true),
        new("es", "todo silencio", "Quiet to everyone", TextOnly: true),
        new("es", "silenci una vuelta por favor", "Quiet", TextOnly: true),
        new("es", "¡Cálate, Fred!", "Quiet to Fred", TextOnly: true),
        new("es", "Jack ya puede hablar", "TalkAgain to Jack", TextOnly: true),
        new("es", "cuando entre voxes", "NextStop", TextOnly: true),
        new("es", "repite eso por cador", "Repeat", TextOnly: true),
        new("it", "quella chiamata sul carburante erasbagliata.", "note", TextOnly: true),
        new("it", "La chiamata i box è arrivata il proportardi", "note", TextOnly: true),
        new("it", "carborante", "Fuel", TextOnly: true),
        new("it", "Jack ripetelo", "Repeat to Jack", TextOnly: true),
        new("it", "già ripetelo", "Repeat to Jack", TextOnly: true),
        new("it", "cos'hai detto?", "Repeat", TextOnly: true),
        new("it", "Silenzo per un giro per favore", "Quiet", TextOnly: true),
        new("it", "di stacco della macchina davanti", "GapAhead", TextOnly: true),
        new("it", "Quanti ci rimancano?", "LapsLeft", TextOnly: true),
        new("pl", "Wezwanie do Boksu przyszło zapuśno.", "note", TextOnly: true),
        new("pl", "Odstęp który podaw rytmów z wy.", "note", TextOnly: true),
        new("pl", "ile okrążony zostało.", "LapsLeft", TextOnly: true),
        new("pl", "I le czasu zostało.", "LapsLeft", TextOnly: true),
        new("pl", "Karlo ile paniwa nam zostało?", "Fuel to Carlo", TextOnly: true),
        new("pl", "Odstęp do auta sprzadu", "GapAhead", TextOnly: true),
        new("pl", "Kto jest ze mną?", "GapBehind", TextOnly: true),
        new("pl", "Jak może znowu mówić?", "TalkAgain to Jack", TextOnly: true),
        new("pl", "Zamknij się w ed.", "note", TextOnly: true),   // "shut up, Ed": Ed is gone since 23 October 2026
        new("pl", "Czy dojdziemy do końca?", "Fuel", TextOnly: true),
        new("ru", "Хватит дофиниса.", "Fuel", TextOnly: true),
        new("ru", "Хватит до finish", "Fuel", TextOnly: true),
        new("ru", "Карла, когда следующий пидстоп.", "NextStop to Carlo", TextOnly: true),
        new("ru", "Какая у меня полиция?", "Position", TextOnly: true),
        new("ru", "Забкнись, Фред", "Quiet to Fred", TextOnly: true),
        new("ru", "Затнись Фред", "Quiet to Fred", TextOnly: true),
        new("ru", "Жек тиха", "Quiet to Jack", TextOnly: true),
        new("ru", "Джек повтори, шо раз", "Repeat to Jack", TextOnly: true),
        new("ru", "Что ты с казал?", "Repeat", TextOnly: true),
        new("ru", "Когда мне сбоксы", "NextStop", TextOnly: true),
        new("ko", "책 다시 말해도 돼", "TalkAgain to Jack", TextOnly: true),
        new("ko", "색 다시 한 번", "Repeat to Jack", TextOnly: true),
        new("ko", "적 조용하게", "Quiet to Jack", TextOnly: true),
        new("ko", "뭐고?", "Repeat", TextOnly: true),
        new("ko", "한  동안 조용히 해", "Quiet", TextOnly: true),
        new("ko", "언제 피팅이?", "NextStop", TextOnly: true),
        new("ko", "로 열 얼마나 남았어?", "Fuel", TextOnly: true),
        new("ko", "열는", "Fuel", TextOnly: true),
        new("ja", "燃料はどれくらい残ってる？", "Fuel", TextOnly: true),
        new("ja", "カルロ、燃料はどれくらい残ってる？", "Fuel to Carlo", TextOnly: true),
        new("ja", "カルロ燃料はどれくらい残ってる？", "Fuel to Carlo", TextOnly: true),
        new("ja", "ジャック調子はどう?", "HowAmIDoing to Jack", TextOnly: true),
        new("ja", "じゃく調子はどう?", "HowAmIDoing to Jack", TextOnly: true),
        new("ja", "フレッドレースの況は?", "RaceStatus to Fred", TextOnly: true),
        new("ja", "レースの況はと言った", "note", TextOnly: true),
        new("ja", "ジャックポットは何位?", "Position", TextOnly: true),
        new("ja", "ジャック調子が悪いと言った", "note", TextOnly: true),
        new("ja", "あと何周？", "LapsLeft", TextOnly: true),
        new("ja", "もう一度言って", "Repeat", TextOnly: true),
        new("ja", "タイヤの温度はどう？", "Tyres", TextOnly: true),
        new("ja", "いつシフトすればいい？", "ShiftPoints", TextOnly: true),
        new("ja", "ありがとう", "Thanks", TextOnly: true),
        new("ja", "タイヤの温度が高いと言った", "note", TextOnly: true),
        new("ja", "5コーナーを練習したい", "Corner Turn 5", TextOnly: true),
        new("ja", "別のコーナーを練習したい", "Corner Another", TextOnly: true),
        new("ja", "リアウイングは最大です", "Setup AtMax RearWing Rear", TextOnly: true),
        new("ja", "リアウイングは最大ですか？", "note", TextOnly: true),
        new("ja", "レースは20周です", "Race laps=20", TextOnly: true),
        new("ja", "レースは20周、雨の予報は10周目です", "Race laps=20 RainExpected@10", TextOnly: true),
        new("ja", "レースは20周ですか？", "note", TextOnly: true),
        new("ja", "レースは20周ですか", "note", TextOnly: true),
        new("ja", "レースは20周で義務ピットストップはない", "Race laps=20 stops=0", TextOnly: true),
        new("ja", "レースは20周で3回の義務ピットストップ", "Race laps=20 stops=3", TextOnly: true),
        new("ja", "レースで給油は許可されていない", "Race refuel=false", TextOnly: true),
        new("ja", "タイヤ交換は義務ではない", "note", TextOnly: true),
        new("ja", "Carlo、燃料はあとどれくらい？", "Fuel to Carlo", TextOnly: true),
        new("ja", "いつピットイン？", "NextStop", TextOnly: true),
        new("ja", "タイヤの状態は？", "Tyres", TextOnly: true),
        new("ja", "プッシュしたほうがいい？", "PushOrSave", TextOnly: true),
        new("ja", "トップは誰？", "Leader", TextOnly: true),
        new("ja", "Jack、どこでタイムを失ってる？", "WhereLosing to Jack", TextOnly: true),
        new("ja", "ターン5はどこでブレーキ？", "BrakePoint Turn 5", TextOnly: true),
        new("ja", "今のラップはどうだった？", "HowWasLap", TextOnly: true),
        new("ja", "それはもう言わないで", "MuteThat", TextOnly: true),
        new("ja", "Jack、静かに", "Quiet to Jack", TextOnly: true),
        new("ja", "また話していいよ", "TalkAgain", TextOnly: true),
        new("ja", "燃料が足りないと言った", "note", TextOnly: true),
        // Whisper small heard 周 as 週 and プッシュ as ブッシュ in a synthetic Japanese probe.
        new("ja", "あと何週?", "LapsLeft", TextOnly: true),
        new("ja", "ブッシュした方がいい?", "PushOrSave", TextOnly: true),
        new("ja", "あと何週間かかる", "note", TextOnly: true),
        new("ja", "ブッシュを交換した方がいい", "note", TextOnly: true),
        new("ja", "ブッシュした方がいいと言った", "note", TextOnly: true),
        new("ja", "料はどれくらいってる?", "note", TextOnly: true),
        // Observed incomplete and homophonic Whisper transcripts; avoid interpreting an ambiguous material as laps.
        new("ja", "料はあとどれくらい?", "note", TextOnly: true),
        new("ja", "材料はあとどれくらい?", "note", TextOnly: true),
        new("ja", "燃料はあとどれくらい?", "Fuel", TextOnly: true),
        new("ja", "今の位は何?", "Position", TextOnly: true),
        new("ja", "今の位はない", "note", TextOnly: true),
        new("ja", "タイヤの空気は?", "TyrePressures", TextOnly: true),
        new("ja", "タイヤの空気は抜けたと言った", "note", TextOnly: true),
        new("ja", "イッツシフトすればいい?", "ShiftPoints", TextOnly: true),
        new("ja", "イッツシフトすればいいと言った", "note", TextOnly: true),
        new("ja", "いつチフトすればいい?", "ShiftPoints", TextOnly: true),
        new("ja", "いつチフトすればいいと言った", "note", TextOnly: true),
        new("ja", "ビットにはいつ入る?", "NextStop", TextOnly: true),
        new("ja", "ビットにはいつ入ると言った", "note", TextOnly: true),
        new("ko", "남았어?", "LapsLeft", TextOnly: true),
        new("ko", "카가 매일  간격을 말해 으면 좋", "note", TextOnly: true),
        new("ko", "피트이 나 었어", "note", TextOnly: true),
        new("ko", "카로 열 얼마나 남았어?", "Fuel to Carlo", TextOnly: true),
        new("ko", "카로 다음 피트 스은 언제야?", "NextStop to Carlo", TextOnly: true),
        new("ko", "제크 조용히 해", "Quiet to Jack", TextOnly: true),
        new("ko", "제크 다시 말해도 돼", "TalkAgain to Jack", TextOnly: true),
        // Korean as Whisper small wrote it (the app's Korean model), with a second of silence after the recording.
        new("ko", "몇  남았어?", "LapsLeft", TextOnly: true),
        new("ko", "자신 말해", "Repeat", TextOnly: true),
        new("ko", "제게 다시 말해도 돼", "TalkAgain to Jack", TextOnly: true),
        new("ko", "제게 다시 말해터 해", "TalkAgain to Jack", TextOnly: true),
        new("ko", "한 도 한 조용히 해", "Quiet", TextOnly: true),
        new("pt", "mensagens de mais sobre o combustível.", "note", TextOnly: true),
        new("pt", "mensagens do mais sobre o combustível.", "note", TextOnly: true),
        new("pt", "Diferência para o carro da frente.", "GapAhead", TextOnly: true),
        new("pt", "Quanto as voltas falto?", "LapsLeft", TextOnly: true),
        new("pt", "Quanto é o falta?", "LapsLeft", TextOnly: true),
        new("pt", "Dá para chegar até o final?", "Fuel", TextOnly: true),
        new("pt", "Já que fala de novo.", "Repeat to Jack", TextOnly: true),
        new("pt", "Já que pode falar de novo.", "TalkAgain to Jack", TextOnly: true),
        new("pt", "Jack o Silêncio", "Quiet to Jack", TextOnly: true),
        new("pt", "Repete, sovo.", "Repeat", TextOnly: true),
        new("pt", "O que você diz?", "Repeat", TextOnly: true),
        new("pt", "Todo mundo queto.", "Quiet to everyone", TextOnly: true),
        new("pt", "Comestível", "Fuel", TextOnly: true),

        // The examples the settings page gives (x.talkback_hint), in each language: they must all work
        new("de", "Carlo, wie viel Sprit?", "Fuel to Carlo"), new("de", "Wann komme ich rein?", "NextStop"), new("de", "Welche Position?", "Position"),
        new("de", "Wiederhol das.", "Repeat"), new("de", "Jack, ruhig.", "Quiet to Jack"), new("de", "Du kannst wieder reden.", "TalkAgain"),
        new("fr", "Quand est-ce que je rentre ?", "NextStop"), new("fr", "Écart devant ?", "GapAhead"), new("fr", "Quelle position ?", "Position"),
        new("fr", "Répète.", "Repeat"), new("fr", "Tu peux reparler.", "TalkAgain"),
        new("es", "Carlo, ¿cuánto combustible?", "Fuel to Carlo"), new("es", "¿Cuándo entro?", "NextStop"), new("es", "Ya puedes hablar.", "TalkAgain"),
        new("it", "Carlo, quanto carburante?", "Fuel to Carlo"), new("it", "Quando rientro?", "NextStop"), new("it", "Distacco davanti?", "GapAhead"),
        new("it", "Che posizione?", "Position"), new("it", "Ripeti.", "Repeat"), new("it", "Puoi parlare di nuovo.", "TalkAgain"),
        new("pt", "Carlo, quanto combustível?", "Fuel to Carlo"), new("pt", "Quando eu paro?", "NextStop"), new("pt", "Diferença para a frente?", "GapAhead"),
        new("pt", "Que posição?", "Position"), new("pt", "Pode falar de novo.", "TalkAgain"),
        new("pl", "Carlo, ile paliwa?", "Fuel to Carlo"), new("pl", "Kiedy zjazd?", "NextStop"), new("pl", "Odstęp do przodu?", "GapAhead"),
        new("pl", "Która pozycja?", "Position"), new("pl", "Możesz znowu mówić.", "TalkAgain"),
        new("ru", "Карло, сколько топлива?", "Fuel to Carlo"), new("ru", "Когда в боксы?", "NextStop"), new("ru", "Отрыв впереди?", "GapAhead"),
        new("ru", "Какая позиция?", "Position"), new("ru", "Повтори.", "Repeat"), new("ru", "Можешь снова говорить.", "TalkAgain"),
        new("ko", "언제 피트인해?", "NextStop"), new("ko", "앞차와 간격?", "GapAhead"), new("ko", "잭, 조용히.", "Quiet to Jack"), new("ko", "다시 말해도 돼.", "TalkAgain"),
    };
}
