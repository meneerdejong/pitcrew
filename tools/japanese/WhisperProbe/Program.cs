// Offline synthetic-speech comparison. It is not a substitute for real microphone recordings.
// dotnet run --project tools/japanese/WhisperProbe -- VOICES BASE_MODEL SMALL_MODEL [--onset | --expanded | --holdout | --named | --human FOLDER]
using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Services;
using SherpaOnnx;
using System.Text;
using System.Text.Json;

if (args.Length != 3 && !(args.Length == 4 && (args[3] == "--onset" || args[3] == "--expanded" || args[3] == "--holdout" || args[3] == "--named")) && !(args.Length == 5 && args[3] == "--human")) { Console.Error.WriteLine("Usage: WhisperProbe VOICES BASE_MODEL SMALL_MODEL [--onset | --expanded | --holdout | --named | --human FOLDER]"); return 2; }
if (args.Length == 5)
{
    // manifest.json: [{"id": 0, "text": "...", "rate": 48000}], plus <id>.f32 (mono IEEE float).
    using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(args[4], "manifest.json")));
    var records = manifest.RootElement.EnumerateArray().Take(100).ToArray();
    static string Clean(string text) => new(text.Normalize(NormalizationForm.FormKC).Where(char.IsLetterOrDigit).ToArray());
    static int Distance(string a, string b)
    {
        var row = Enumerable.Range(0, b.Length + 1).ToArray();
        for (int i = 1; i <= a.Length; i++)
        {
            int diagonal = row[0]; row[0] = i;
            for (int j = 1; j <= b.Length; j++)
            {
                int previous = row[j];
                row[j] = Math.Min(Math.Min(row[j] + 1, row[j - 1] + 1), diagonal + (a[i - 1] == b[j - 1] ? 0 : 1));
                diagonal = previous;
            }
        }
        return row[b.Length];
    }
    foreach (var (name, folder) in new[] { ("base", args[1]), ("small", args[2]) })
    using (var recognizer = new SpeechRecognizer(folder))
    {
        int errors = 0, chars = 0;
        foreach (var record in records)
        {
            int id = record.GetProperty("id").GetInt32(), rate = record.GetProperty("rate").GetInt32();
            var path = Path.Combine(args[4], id + ".f32");
            long size = new FileInfo(path).Length;
            if (rate < 8000 || rate > 96000 || size % 4 != 0 || size > rate * 30L * 4) throw new Exception("Invalid audio");
            var bytes = File.ReadAllBytes(path);
            var samples = new float[bytes.Length / 4]; Buffer.BlockCopy(bytes, 0, samples, 0, bytes.Length);
            string expected = record.GetProperty("text").GetString() ?? "";
            string heard = recognizer.Transcribe(samples, rate, "ja");
            if (expected.Length > 2000 || heard.Length > 2000) throw new Exception("Transcript too long");
            errors += Distance(Clean(expected), Clean(heard)); chars += Clean(expected).Length;
            Console.WriteLine($"{name} #{id}: expected {expected} | heard {heard}");
        }
        Console.WriteLine($"{name} human: {errors}/{chars} character edits (orthography differences included)");
    }
    return 0;
}
if (args.Length == 4 && args[3] == "--onset")
{
    // Compare the identical deterministic utterance before and after SpeechEngine's silence trimming.
    var dir = Path.Combine(args[0], "supertonic-3");
    var cfg = new OfflineTtsConfig();
    cfg.Model.Supertonic.DurationPredictor = Path.Combine(dir, "duration_predictor.int8.onnx");
    cfg.Model.Supertonic.TextEncoder = Path.Combine(dir, "text_encoder.int8.onnx");
    cfg.Model.Supertonic.VectorEstimator = Path.Combine(dir, "vector_estimator.int8.onnx");
    cfg.Model.Supertonic.Vocoder = Path.Combine(dir, "vocoder.int8.onnx");
    cfg.Model.Supertonic.TtsJson = Path.Combine(dir, "tts.json");
    cfg.Model.Supertonic.UnicodeIndexer = Path.Combine(dir, "unicode_indexer.bin");
    cfg.Model.Supertonic.VoiceStyle = Path.Combine(dir, "voice.bin");
    cfg.Model.NumThreads = 1;
    using var rawTts = new OfflineTts(cfg);
    using var engine = new SpeechEngine(dir, Path.Combine(args[0], "espeak-ng-data"));
    using var asr = new SpeechRecognizer(args[2]);
    foreach (var text in new[] { "燃料はあと十周分です。落ち着いて走りましょう。", "燃料はどれくらい残ってる？", "ええと、燃料はどれくらい残ってる？" })
    {
        var generation = new OfflineTtsGenerationConfig { Speed = 1f, Sid = SpeechEngine.SupertonicSpeaker("supertonic:M1"), NumSteps = SpeechEngine.SupertonicSteps };
        generation.Extra["lang"] = "ja"; generation.Extra["seed"] = SpeechEngine.SupertonicSeed;
        string prepared = SpeechText.ForSupertonic(SpeechText.ForSpeech(text, "ja"), "ja");
        var raw = rawTts.GenerateWithConfig(prepared, generation, null);
        var trimmed = await engine.SynthesizeAsync(text, "supertonic:M1", "ja", 1f) ?? throw new Exception("No speech");
        Console.WriteLine($"SOURCE: {text}");
        Console.WriteLine($"RAW: {asr.Transcribe(raw.Samples, raw.SampleRate, "ja")}");
        Console.WriteLine($"TRIMMED: {asr.Transcribe(trimmed.Samples, trimmed.SampleRate, "ja")}");
        raw.Dispose();
    }
    return 0;
}
var basicCases = new (string Text, TalkBackAsk? Expected)[] {
    ("燃料はどれくらい残ってる？", TalkBackAsk.Fuel),
    ("あと何周？", TalkBackAsk.LapsLeft),
    ("もう一度言って", TalkBackAsk.Repeat),
    ("タイヤの温度はどう？", TalkBackAsk.Tyres),
    ("いつピットイン？", TalkBackAsk.NextStop),
    ("プッシュしたほうがいい？", TalkBackAsk.PushOrSave),
    ("トップは誰？", TalkBackAsk.Leader),
    ("燃料が足りないと言った", null),
};
var expandedCases = new (string Text, TalkBackAsk? Expected)[] {
    ("あと何周？", TalkBackAsk.LapsLeft),
    ("残り何周ですか？", TalkBackAsk.LapsLeft),
    ("燃料はあとどれくらい？", TalkBackAsk.Fuel),
    ("ガソリンは足りる？", TalkBackAsk.Fuel),
    ("ピットにはいつ入る？", TalkBackAsk.NextStop),
    ("前との差は何秒？", TalkBackAsk.GapAhead),
    ("後ろとの差は何秒？", TalkBackAsk.GapBehind),
    ("今の順位は何位？", TalkBackAsk.Position),
    ("もう一度言って", TalkBackAsk.Repeat),
    ("静かにして", TalkBackAsk.Quiet),
    ("また話していいよ", TalkBackAsk.TalkAgain),
    ("タイヤの温度はどう？", TalkBackAsk.Tyres),
    ("タイヤの空気圧は？", TalkBackAsk.TyrePressures),
    ("いつシフトすればいい？", TalkBackAsk.ShiftPoints),
    ("雨の予報はある？", TalkBackAsk.Weather),
    ("ダメージは大丈夫？", TalkBackAsk.Damage),
    ("今のラップはどうだった？", TalkBackAsk.HowWasLap),
    ("何を練習すればいい？", TalkBackAsk.WhatToWorkOn),
    ("トップは誰？", TalkBackAsk.Leader),
    ("ありがとう", TalkBackAsk.Thanks),
    ("燃料が足りないと言った", null),
    ("タイヤの温度が高いと言った", null),
    ("ピットインです", null),
    ("あと何週間かかる", null),
};
var namedCases = new (string Text, TalkBackAsk? Expected)[] {
    ("カルロ、燃料はあとどれくらい？", TalkBackAsk.Fuel),
    ("ジャック、調子はどう？", TalkBackAsk.HowAmIDoing),
    ("フレッド、レースの状況は？", TalkBackAsk.RaceStatus),
};
bool named = args.Length == 4 && args[3] == "--named";
bool expanded = args.Length == 4 && (args[3] == "--expanded" || args[3] == "--holdout" || named);
var cases = named ? namedCases : expanded ? expandedCases : basicCases;
using var tts = new SpeechEngine(Path.Combine(args[0], "supertonic-3"), Path.Combine(args[0], "espeak-ng-data"));
var clips = new List<(string Voice, string Text, TalkBackAsk? Expected, float[] Samples, int Rate)>();
foreach (var voice in args.Length == 4 && args[3] == "--holdout" ? new[] { "M3", "F1" } : new[] { "M1", "F2" })
foreach (var (text, expected) in cases)
{
    var audio = await tts.SynthesizeAsync(text, "supertonic:" + voice, "ja", 1f);
    if (audio == null) throw new InvalidOperationException("Missing synthesized audio for " + text);
    // A quarter-second before speech reflects pressing the button before speaking.
    var padded = new float[audio.Samples.Length + audio.SampleRate / 4 + audio.SampleRate / 5];
    Array.Copy(audio.Samples, 0, padded, audio.SampleRate / 4, audio.Samples.Length);
    clips.Add((voice, text, expected, padded, audio.SampleRate));
}
foreach (var (name, folder) in (expanded ? new[] { ("small", args[2]) } : new[] { ("base", args[1]), ("small", args[2]) }))
using (var recognizer = new SpeechRecognizer(folder))
{
    if (!recognizer.IsInstalled("ja")) throw new InvalidOperationException("Missing model " + name);
    foreach (bool noisy in new[] { false, true })
    {
        int right = 0, falseActivations = 0, notes = 0;
        foreach (var clip in clips)
        {
            var samples = (float[])clip.Samples.Clone();
            if (noisy)
            {
                // Deterministic low-frequency noise, RMS 10 dB below this utterance.
                var rng = new Random(7); double brown = 0, sum = 0;
                var noise = new float[samples.Length];
                for (int i = 0; i < noise.Length; i++) { brown = .995 * brown + .005 * (rng.NextDouble() * 2 - 1); noise[i] = (float)brown; sum += brown * brown; }
                double speechRms = Math.Sqrt(samples.Select(x => (double)x * x).Average());
                double factor = speechRms * Math.Pow(10, -10.0 / 20) / Math.Sqrt(sum / noise.Length);
                for (int i = 0; i < samples.Length; i++) samples[i] = Math.Clamp(samples[i] + (float)(noise[i] * factor), -1f, 1f);
            }
            string heard = recognizer.Transcribe(samples, clip.Rate, "ja");
            var request = TalkBack.Understand(heard, "ja");
            var actual = request?.Ask;
            string expectedCoach = named ? (clip.Text.StartsWith("カルロ") ? "Carlo" : clip.Text.StartsWith("ジャック") ? "Jack" : "Fred") : "";
            bool coachCorrect = !named || request?.Coach == expectedCoach;
            if (clip.Expected == null) { notes++; if (actual != null) falseActivations++; }
            if (actual == clip.Expected && coachCorrect) right++;
            if (named || actual != clip.Expected || !coachCorrect) Console.WriteLine($"{name} {(noisy ? "noise" : "clean")} {clip.Voice}: {clip.Text} -> {heard} [{actual?.ToString() ?? "note"} to {request?.Coach ?? ""}; expected {clip.Expected?.ToString() ?? "note"} to {expectedCoach}]");
        }
        Console.WriteLine($"{name} {(noisy ? "noise" : "clean")}: {right}/{clips.Count} intentions correct" + (notes > 0 ? $"; {falseActivations}/{notes} false activations" : ""));
    }
}
return 0;
