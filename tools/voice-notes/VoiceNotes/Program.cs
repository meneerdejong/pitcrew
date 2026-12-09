// The driver's voice notes (VoiceNoteService) as text, with what was going on: transcribes every WAV in
// %LOCALAPPDATA%\PitCrew\VoiceNotes that has no .txt yet (Whisper through sherpa-onnx, offline), saves the text next to it,
// and prints each note with its game, track, lap and the coach lines heard just before it.
//
//   VoiceNotes [--model DIR] [--folder DIR] [--since yyyy-MM-dd] [--again] [--lang nl]
//
// --model: a sherpa-onnx Whisper model folder (*-encoder*.onnx, *-decoder*.onnx, *-tokens.txt); default
//          Debug\whisper\sherpa-onnx-whisper-turbo next to the App folder, else -base. --lang: the spoken language (default: Whisper
//          detects it). --again: transcribe notes that already have a .txt.
using System.Text.Json;
using SherpaOnnx;

string? Arg(string name) { int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }

string folder = Arg("--folder") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PitCrew", "VoiceNotes");
string model = Arg("--model") ?? FindModel();
string lang = Arg("--lang") ?? "";
bool again = args.Contains("--again");
DateTime since = DateTime.TryParse(Arg("--since"), out var s) ? s : DateTime.MinValue;

if (!Directory.Exists(folder)) { Console.WriteLine($"No voice notes yet ({folder})."); return; }
var notes = Directory.GetFiles(folder, "*.wav").OrderBy(f => f).Where(f => File.GetLastWriteTime(f) >= since).ToList();
if (notes.Count == 0) { Console.WriteLine("No voice notes."); return; }

OfflineRecognizer? recognizer = null;
OfflineRecognizer Recognizer()
{
    if (recognizer != null) return recognizer;
    string Pick(string pattern) =>
        Directory.GetFiles(model, pattern).OrderBy(f => f.Contains("int8") ? 0 : 1).FirstOrDefault()
        ?? throw new FileNotFoundException($"{pattern} not in {model}");
    var config = new OfflineRecognizerConfig();
    config.ModelConfig.Whisper.Encoder = Pick("*encoder*.onnx");
    config.ModelConfig.Whisper.Decoder = Pick("*decoder*.onnx");
    config.ModelConfig.Whisper.Language = lang;
    config.ModelConfig.Whisper.Task = "transcribe";
    config.ModelConfig.Tokens = Pick("*tokens.txt");
    config.ModelConfig.NumThreads = Math.Max(1, Environment.ProcessorCount / 2);
    config.ModelConfig.Provider = "cpu";
    config.DecodingMethod = "greedy_search";
    return recognizer = new OfflineRecognizer(config);
}

foreach (var wav in notes)
{
    string txt = Path.ChangeExtension(wav, ".txt");
    string text;
    if (File.Exists(txt) && !again) text = File.ReadAllText(txt).Trim();
    else
    {
        var (rate, samples) = ReadWav(wav);
        // Whisper hears 30 seconds at a time; a note can be two minutes.
        var parts = new List<string>();
        int chunk = rate * 28;
        for (int at = 0; at < samples.Length; at += chunk)
        {
            var piece = samples.AsSpan(at, Math.Min(chunk, samples.Length - at)).ToArray();
            using var stream = Recognizer().CreateStream();
            stream.AcceptWaveform(rate, piece);
            Recognizer().Decode(stream);
            parts.Add(stream.Result.Text.Trim());
        }
        text = string.Join(" ", parts.Where(p => p.Length > 0));
        File.WriteAllText(txt, text);
    }

    Console.WriteLine($"── {Path.GetFileNameWithoutExtension(wav)}");
    string json = Path.ChangeExtension(wav, ".json");
    if (File.Exists(json))
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(json));
            var root = doc.RootElement;
            // Talking back (TalkBack): what the app heard on the button, and the coach who answered it.
            if (root.TryGetProperty("heard", out var h) && h.ValueKind == JsonValueKind.String)
                Console.WriteLine($"   app heard: \"{h.GetString()}\"" + (root.TryGetProperty("answered", out var a) && a.ValueKind == JsonValueKind.String
                    ? $" -> answered: {a.GetString()}" : " -> kept as a note"));
            if (root.TryGetProperty("context", out var c) && c.ValueKind == JsonValueKind.Object)
            {
                string Str(string n) => c.TryGetProperty(n, out var v) ? v.ToString() : "";
                Console.WriteLine($"   {Str("Game")} | {Str("Track")} | {Str("Car")} | {Str("Session")} | lap {Str("Lap")} at {Str("LapDistance").Split('.')[0]} m | P{Str("Position")}");
                if (c.TryGetProperty("RecentLines", out var lines))
                    foreach (var l in lines.EnumerateArray())
                        Console.WriteLine($"   -{l.GetProperty("SecondsBefore")} s  {l.GetProperty("Coach").GetString(),-6} {l.GetProperty("Text").GetString()}");
            }
        }
        catch (Exception ex) { Console.WriteLine($"   (context unreadable: {ex.Message})"); }
    }
    Console.WriteLine($"   NOTE: {(text.Length > 0 ? text : "(nothing heard)")}");
}

recognizer?.Dispose();

string FindModel()
{
    for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
    {
        // Turbo first: the driver talks English and Dutch, and base gets Dutch wrong more often.
        foreach (var name in new[] { "sherpa-onnx-whisper-turbo", "sherpa-onnx-whisper-base" })
        {
            var candidate = Path.Combine(dir.FullName, "Debug", "whisper", name);
            if (Directory.Exists(candidate)) return candidate;
        }
    }
    throw new DirectoryNotFoundException("No Whisper model: pass --model DIR");
}

// The notes are 16-bit PCM (VoiceNoteService); mono, or the first channel.
static (int Rate, float[] Samples) ReadWav(string path)
{
    using var r = new BinaryReader(File.OpenRead(path));
    if (new string(r.ReadChars(4)) != "RIFF") throw new InvalidDataException("not a WAV");
    r.ReadInt32();
    if (new string(r.ReadChars(4)) != "WAVE") throw new InvalidDataException("not a WAV");
    int rate = 16000, channels = 1, bits = 16;
    while (r.BaseStream.Position < r.BaseStream.Length)
    {
        string id = new(r.ReadChars(4));
        int size = r.ReadInt32();
        if (id == "fmt ")
        {
            r.ReadInt16();
            channels = r.ReadInt16();
            rate = r.ReadInt32();
            r.ReadInt32();
            r.ReadInt16();
            bits = r.ReadInt16();
            r.BaseStream.Position += size - 16;
        }
        else if (id == "data")
        {
            if (bits != 16) throw new InvalidDataException($"{bits}-bit WAV");
            int frames = size / (2 * channels);
            var samples = new float[frames];
            for (int i = 0; i < frames; i++)
            {
                samples[i] = r.ReadInt16() / 32768f;
                for (int c = 1; c < channels; c++) r.ReadInt16();
            }
            return (rate, samples);
        }
        else r.BaseStream.Position += size + (size & 1);
    }
    throw new InvalidDataException("no data in the WAV");
}
