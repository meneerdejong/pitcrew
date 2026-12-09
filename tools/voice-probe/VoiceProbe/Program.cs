// A voice model that is not in the app yet, tried with the app's own sherpa-onnx: does it load, how fast does it speak on
// this PC, and what does it make of a coach line (numbers, lap times, English names in a Chinese sentence)?
//
//   VoiceProbe kokoro <model dir> <out dir> [threads]
//
// And how an installed Piper voice says a line, heard back by Whisper (28 October 2026, English words in Dutch lines: "race"):
//
//   VoiceProbe piper <voice .onnx> <espeak-ng-data dir> <whisper dir> <lang> <lines file> <out dir>
//
// Each line of the file is spoken as written and, when it has " => ", the right-hand side too; Whisper writes down both.
using System.Diagnostics;
using SherpaOnnx;

if (args.Length >= 7 && args[0] == "piper") return Piper(args[1], args[2], args[3], args[4], args[5], args[6]);
if (args.Length < 3 || args[0] != "kokoro")
{
    Console.WriteLine("usage: VoiceProbe kokoro <model dir> <out dir> [threads]");
    Console.WriteLine("       VoiceProbe piper <voice .onnx> <espeak-ng-data dir> <whisper dir> <lang> <lines file> <out dir>");
    return 1;
}
string dir = args[1], outDir = args[2];
int threads = args.Length > 3 && int.TryParse(args[3], out var th) ? th : 1;
Directory.CreateDirectory(outDir);

var config = new OfflineTtsConfig();
config.Model.Kokoro.Model = Path.Combine(dir, args.Contains("--fp32") ? "model.fp32.onnx" : "model.int8.onnx");
config.Model.Kokoro.Voices = Path.Combine(dir, "voices.bin");
config.Model.Kokoro.Tokens = Path.Combine(dir, "tokens.txt");
config.Model.Kokoro.DataDir = Path.Combine(dir, "espeak-ng-data");
config.Model.Kokoro.DictDir = Path.Combine(dir, "dict");
config.Model.Kokoro.Lexicon = Path.Combine(dir, "lexicon-us-en.txt") + "," + Path.Combine(dir, "lexicon-zh.txt");
config.Model.NumThreads = threads;
config.Model.Provider = "cpu";
config.RuleFsts = string.Join(",", new[] { "date-zh.fst", "phone-zh.fst", "number-zh.fst" }.Select(f => Path.Combine(dir, f)));

var sw = Stopwatch.StartNew();
using var tts = new OfflineTts(config);
Console.WriteLine($"loaded in {sw.ElapsedMilliseconds} ms: {tts.NumSpeakers} voices, {tts.SampleRate} Hz, {threads} thread(s)");

var lines = args.Contains("--english") ? new[] { "Three, two, one, brake!", "You are braking twelve metres too early into turn three." } : new[]
{
    "三，二，一，刹车！",
    "你在第三弯道的刹车点提前了十二米。",
    "你在第3弯道的刹车点提前了12米。",
    "燃油还够跑12圈，建议在第20圈进站，加24升油。",
    "Max Verstappen 跑出了全场最快圈，1分53秒160！",
    "Lewis Hamilton 和 Charles Leclerc 正在争夺第四名，差距只有0.4秒！",
    "后轮胎温度106度，比前轮高7度。转向过度就是从这里来的。",
};
int[] speakers = { 3, 30, 57, 60, 80, 100 };
foreach (int sid in speakers.Where(s => s < tts.NumSpeakers))
{
    for (int i = 0; i < lines.Length; i++)
    {
        if (sid != speakers[0] && i > 1) break;   // every voice: two lines; the first voice: all of them
        sw.Restart();
        var audio = tts.Generate(lines[i], 1.0f, sid);
        long ms = sw.ElapsedMilliseconds;
        double secs = audio.Samples.Length / (double)audio.SampleRate;
        string file = Path.Combine(outDir, $"zh-sid{sid:000}-{i + 1}.wav");
        audio.SaveToWaveFile(file);
        Console.WriteLine($"sid {sid,3} line {i + 1}: {secs:F2} s audio in {ms} ms (x{secs * 1000 / Math.Max(1, ms):F1} real time)  {lines[i]}");
    }
}
return 0;

static int Piper(string voice, string espeak, string whisperDir, string lang, string linesFile, string outDir)
{
    Directory.CreateDirectory(outDir);
    var config = new OfflineTtsConfig();
    config.Model.Vits.Model = voice;
    string tokens = Path.ChangeExtension(voice, null) + ".tokens.txt";
    config.Model.Vits.Tokens = File.Exists(tokens) ? tokens : Path.Combine(Path.GetDirectoryName(voice)!, "tokens.txt");
    config.Model.Vits.DataDir = espeak;
    config.Model.NumThreads = 2;
    config.Model.Provider = "cpu";
    using var tts = new OfflineTts(config);

    var asr = new OfflineRecognizerConfig();
    string Pick(string pattern) => Directory.GetFiles(whisperDir, pattern).OrderBy(f => f.Contains("int8") ? 0 : 1).First();
    asr.ModelConfig.Whisper.Encoder = Pick("*encoder*.onnx");
    asr.ModelConfig.Whisper.Decoder = Pick("*decoder*.onnx");
    asr.ModelConfig.Whisper.Language = lang;
    asr.ModelConfig.Whisper.Task = "transcribe";
    asr.ModelConfig.Tokens = Pick("*tokens.txt");
    asr.ModelConfig.NumThreads = 4;
    using var recognizer = new OfflineRecognizer(asr);

    string Hear(string text, string file)
    {
        var audio = tts.Generate(text, 1.0f, 0);
        audio.SaveToWaveFile(file);
        // Whisper wants 16 kHz; the voice speaks 22.05 kHz: nearest sample is plenty for words
        int rate = 16000;
        var samples = new float[(int)((long)audio.Samples.Length * rate / audio.SampleRate)];
        for (int i = 0; i < samples.Length; i++) samples[i] = audio.Samples[(int)((long)i * audio.SampleRate / rate)];
        using var stream = recognizer.CreateStream();
        stream.AcceptWaveform(rate, samples);
        recognizer.Decode(stream);
        return stream.Result.Text.Trim();
    }

    int n = 0;
    foreach (var raw in File.ReadAllLines(linesFile).Where(l => l.Trim().Length > 0 && !l.StartsWith('#')))
    {
        n++;
        var parts = raw.Split(" => ");
        Console.WriteLine($"{n,2} as written: {parts[0]}");
        Console.WriteLine($"   heard:      {Hear(parts[0], Path.Combine(outDir, $"{n:00}-a.wav"))}");
        if (parts.Length > 1)
        {
            Console.WriteLine($"   respelled:  {parts[1]}");
            Console.WriteLine($"   heard:      {Hear(parts[1], Path.Combine(outDir, $"{n:00}-b.wav"))}");
        }
    }
    return 0;
}
