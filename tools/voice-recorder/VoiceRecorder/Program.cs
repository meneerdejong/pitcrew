// Records the lines of an own PitCrew voice, one wav per line, for Piper training (29 October 2026).
//
//   VoiceRecorder <list.csv> <out dir> [--device N]
//
// The list is "id|text" per line (Docs/opnames/eigen-stem-<lang>.csv); each recording is <out dir>/<id>.wav, 22050 Hz
// mono 16-bit as Piper trains. Lines that already have a wav are skipped, so a session can stop and go on later.
// Keys: Space or Enter starts and stops a take, P plays the last take, R records it again, S skips a line, Q quits.
using NAudio.Wave;

if (args.Length < 2)
{
    Console.WriteLine("usage: VoiceRecorder <list.csv> <out dir> [--device N]");
    for (int i = 0; i < WaveInEvent.DeviceCount; i++) Console.WriteLine($"  device {i}: {WaveInEvent.GetCapabilities(i).ProductName}");
    return 1;
}
string listFile = args[0], outDir = args[1];
int device = args.Contains("--device") ? int.Parse(args[Array.IndexOf(args, "--device") + 1]) : 0;
Directory.CreateDirectory(outDir);
Console.OutputEncoding = System.Text.Encoding.UTF8;

var rows = File.ReadAllLines(listFile)
    .Where(l => l.Contains('|'))
    .Select(l => (Id: l[..l.IndexOf('|')], Text: l[(l.IndexOf('|') + 1)..]))
    .ToList();
int done = rows.Count(r => File.Exists(Path.Combine(outDir, r.Id + ".wav")));
Console.WriteLine($"Microphone: {WaveInEvent.GetCapabilities(device).ProductName}. {done} of {rows.Count} lines recorded.");
Console.WriteLine("Space/Enter = start and stop, P = play back, R = again, S = skip, Q = quit.\n");

var format = new WaveFormat(22050, 16, 1);
for (int n = 0; n < rows.Count; n++)
{
    var (id, text) = rows[n];
    string file = Path.Combine(outDir, id + ".wav");
    if (File.Exists(file)) continue;

    Console.ForegroundColor = id.Contains("_fred_") ? ConsoleColor.Yellow : id.Contains("_carlo_") ? ConsoleColor.Cyan : ConsoleColor.White;
    Console.WriteLine($"[{n + 1}/{rows.Count}] {id}");
    Console.WriteLine($"    {text}");
    Console.ResetColor();

    while (true)
    {
        var key = Console.ReadKey(true).Key;
        if (key == ConsoleKey.Q) return 0;
        if (key == ConsoleKey.S) { Console.WriteLine("    skipped\n"); break; }
        if (key == ConsoleKey.P && File.Exists(file)) { Play(file); continue; }
        if (key is not (ConsoleKey.Spacebar or ConsoleKey.Enter or ConsoleKey.R)) continue;

        float peak = Record(file, device, format);
        string warn = peak > 0.98f ? "  TOO LOUD, clipping: move back or turn the gain down"
                    : peak < 0.1f ? "  very quiet: closer to the microphone" : "";
        Console.WriteLine($"    saved, peak {peak:P0}{warn}   (P = listen, R = again, any other key = next)");
        var next = Console.ReadKey(true).Key;
        while (next == ConsoleKey.P) { Play(file); next = Console.ReadKey(true).Key; }
        if (next == ConsoleKey.R) { File.Delete(file); Console.WriteLine("    again: Space to start"); continue; }
        if (next == ConsoleKey.Q) return 0;
        Console.WriteLine();
        break;
    }
}
Console.WriteLine("All lines recorded.");
return 0;

static float Record(string file, int device, WaveFormat format)
{
    using var input = new WaveInEvent { DeviceNumber = device, WaveFormat = format, BufferMilliseconds = 50 };
    using var writer = new WaveFileWriter(file, format);
    float peak = 0;
    input.DataAvailable += (_, e) =>
    {
        writer.Write(e.Buffer, 0, e.BytesRecorded);
        for (int i = 0; i + 1 < e.BytesRecorded; i += 2)
            peak = Math.Max(peak, Math.Abs(BitConverter.ToInt16(e.Buffer, i) / 32768f));
    };
    var stopped = new ManualResetEventSlim();
    input.RecordingStopped += (_, _) => stopped.Set();
    input.StartRecording();
    Console.Write("    ● recording... (Space/Enter to stop)");
    while (Console.ReadKey(true).Key is not (ConsoleKey.Spacebar or ConsoleKey.Enter)) { }
    Thread.Sleep(250);   // the last syllable is still on its way in
    input.StopRecording();
    stopped.Wait(2000);
    Console.WriteLine();
    return peak;
}

static void Play(string file)
{
    using var reader = new AudioFileReader(file);
    using var output = new WaveOutEvent();
    output.Init(reader);
    output.Play();
    while (output.PlaybackState == PlaybackState.Playing) Thread.Sleep(50);
}
