// Kijkt in de shared memory van Assetto Corsa Rally, die de indeling van Assetto Corsa Competizione gebruikt
// (Local\acpmf_physics, acpmf_graphics, acpmf_static). Alleen lezen. Welke velden ACR tijdens een proef echt vult,
// staat nergens beschreven: dit programma neemt alles op en zoekt daarna de tijd, de afstand en de voortgang.
//
//   dotnet run --project tools\acr-probe\AcrProbe -- processes          welke rally/AC-processen draaien er (exe-naam)
//   dotnet run --project tools\acr-probe\AcrProbe -- record 180 run.bin  3 minuten opnemen (10 keer per seconde)
//   dotnet run --project tools\acr-probe\AcrProbe -- analyze run.bin    velden zoeken in een opname
//
// De bekende velden (gelijk in AC, ACC en ACR tot normalizedCarPosition) staan hieronder met hun offset.
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Text;

// ACR_PROBE_PREFIX alleen voor een droge test met nagemaakt geheugen (de echte namen kunnen bezet zijn).
var prefix = Environment.GetEnvironmentVariable("ACR_PROBE_PREFIX") ?? "Local\\acpmf_";
string[] names = { prefix + "physics", prefix + "graphics", prefix + "static" };
const int MaxBlock = 4096;

switch (args.FirstOrDefault())
{
    case "processes": Processes(); break;
    case "record": return Record(args.Length > 1 ? int.Parse(args[1]) : 120, args.Length > 2 ? args[2] : "acr-run.bin");
    case "analyze": return Analyze(args.Length > 1 ? args[1] : "acr-run.bin");
    case "replay": return Replay(args.Length > 1 ? args[1] : "acr-run.bin");
    default:
        Console.WriteLine("processes | record [seconds] [file] | analyze [file] | replay [file]");
        break;
}
return 0;

void Processes()
{
    foreach (var p in Process.GetProcesses().OrderBy(p => p.ProcessName))
    {
        using (p)
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(p.ProcessName, "rally|acr|assetto|AC2-|^acs|kunos|shipping",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase)) continue;
            string path;
            try { path = p.MainModule?.FileName ?? ""; } catch { path = "(geen toegang)"; }
            Console.WriteLine($"{p.ProcessName,-40} pid {p.Id,-7} {path}");
        }
    }
}

byte[][]? Snapshot()
{
    var blocks = new byte[3][];
    for (int i = 0; i < 3; i++)
    {
        try
        {
            using var mmf = MemoryMappedFile.OpenExisting(names[i], MemoryMappedFileRights.Read);
            using var view = mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
            var size = (int)Math.Min(view.Capacity, MaxBlock);
            blocks[i] = new byte[size];
            view.ReadArray(0, blocks[i], 0, size);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }
    return blocks;
}

int I(byte[] b, int o) => o + 4 <= b.Length ? BitConverter.ToInt32(b, o) : 0;
float F(byte[] b, int o) => o + 4 <= b.Length ? BitConverter.ToSingle(b, o) : float.NaN;
string W(byte[] b, int o, int chars)
{
    if (o + chars * 2 > b.Length) return "";
    var s = Encoding.Unicode.GetString(b, o, chars * 2);
    int end = s.IndexOf('\0');
    return end >= 0 ? s[..end] : s;
}

void PrintStatic(byte[] s)
{
    Console.WriteLine($"static: {s.Length} bytes, smVersion '{W(s, 0, 15)}', acVersion '{W(s, 30, 15)}', sessions {I(s, 60)}, cars {I(s, 64)}");
    Console.WriteLine($"  car '{W(s, 68, 33)}', track '{W(s, 134, 33)}', player '{W(s, 200, 33)} {W(s, 266, 33)}'");
    Console.WriteLine($"  sectorCount {I(s, 400)}, maxRpm {I(s, 412)}, maxFuel {F(s, 416):F1}, trackSPlineLength {F(s, 520):F1}, " +
                      $"trackConfiguration '{W(s, 524, 15)}'");
}

string Line(byte[][] b)
{
    var (p, g) = (b[0], b[1]);
    return $"phys#{I(p, 0),-8} spd {F(p, 28),6:F1} gear {I(p, 16),2} rpm {I(p, 20),5} | gfx#{I(g, 0),-7} status {I(g, 4)} " +
           $"session {I(g, 8)} laps {I(g, 132)} pos {I(g, 136)} cur {I(g, 140),7} last {I(g, 144),7} best {I(g, 148),7} " +
           $"left {F(g, 152),8:F1} dist {F(g, 156),8:F1} sector {I(g, 164)} nLaps {I(g, 172)} norm {F(g, 248):F4} " +
           $"'{W(g, 12, 15)}'";
}

int Record(int seconds, string file)
{
    Console.WriteLine("Wachten op de shared memory (start een proef)...");
    byte[][]? first = null;
    for (int i = 0; i < 600 && (first = Snapshot()) == null; i++) Thread.Sleep(500);
    if (first == null) { Console.WriteLine("Geen acpmf_* gevonden."); return 1; }
    Console.WriteLine($"physics {first[0].Length} bytes, graphics {first[1].Length} bytes, static {first[2].Length} bytes");
    // Het geheugen kan al bestaan (een ander programma houdt het open) zonder dat de game schrijft:
    // wachten tot het physics-pakketnummer loopt.
    Console.WriteLine("Wachten tot de game schrijft (pakketnummer loopt)...");
    for (int i = 0; i < 36000; i++)
    {
        var next = Snapshot();
        if (next != null && I(next[0], 0) != I(first[0], 0)) { first = next; break; }
        if (next != null) first = next;
        Thread.Sleep(100);
    }
    PrintStatic(first[2]);

    using var output = new BinaryWriter(File.Create(file));
    var clock = Stopwatch.StartNew();
    int frames = 0;
    while (clock.Elapsed.TotalSeconds < seconds)
    {
        var b = Snapshot();
        if (b == null) { Console.WriteLine("shared memory weg (game dicht?)"); break; }
        output.Write(clock.Elapsed.TotalSeconds);
        foreach (var block in b) { output.Write(block.Length); output.Write(block); }
        output.Flush(); // wie het programma afbreekt, houdt alles tot het laatste frame
        if (frames++ % 10 == 0) Console.WriteLine($"{clock.Elapsed.TotalSeconds,6:F1}s {Line(b)}");
        Thread.Sleep(100);
    }
    Console.WriteLine($"{frames} frames in {file}");
    return 0;
}

int Replay(string file)
{
    var (times, frames) = Load(file);
    var stage = new PitCrewSharp.Core.SharedMemory.AcrSharedMemoryReader.AcrStageState();
    var tracker = new PitCrewSharp.Core.Rally.RallyStageTracker();
    double now = 0;
    tracker.Event += (_, e) => Console.WriteLine($"{now,7:F1}s  {e.Kind,-15} tijd {e.Time,8:F3}  waarde {e.Value,8:F1}" +
                                                 (float.IsNaN(e.Delta) ? "" : $"  verschil {e.Delta:F2}"));
    double last = double.NaN;
    int inCar = 0;
    const int P = PitCrewSharp.Core.SharedMemory.AcrSharedMemoryReader.PhysicsBytes;
    const int G = PitCrewSharp.Core.SharedMemory.AcrSharedMemoryReader.GraphicsBytes;
    const int S = PitCrewSharp.Core.SharedMemory.AcrSharedMemoryReader.StaticBytes;
    for (int k = 0; k < frames.Count; k++)
    {
        now = times[k];
        var b = frames[k];
        var t = PitCrewSharp.Core.SharedMemory.AcrSharedMemoryReader.Map(b[0][..P], b[1][..G], b[2][..S], stage);
        if (t == null) { last = double.NaN; continue; }
        inCar++;
        float dt = double.IsNaN(last) ? 0f : (float)(now - last);
        last = now;
        // Zoals MainWindow.UpdateRally een frame van een game die zelf timet opbouwt.
        tracker.Update(new PitCrewSharp.Core.Rally.RallyFrame(dt, t.SpeedKph, t.CurrentLapTime, t.LapDistance,
            t.TrackLength > 0 ? t.TrackLength : float.NaN, t.LapsCompleted >= 1, t.LastLapTime > 0 ? t.LastLapTime : float.NaN,
            t.LastCollisionMagnitude, PitCrewSharp.Core.Rally.CarCondition.Good, PitCrewSharp.Core.Rally.ConditionArea.None));
    }
    var st = tracker.Stats;
    Console.WriteLine($"{inCar} frames in de auto; proef: {tracker.Phase}, tijd {st.Time:F3} s, afstand {st.Distance:F0} m, " +
                      $"lengte {st.Length:F0} m, gemiddeld {st.AverageSpeedKmh:F1} km/h, top {st.TopSpeedKmh:F1} km/h, " +
                      $"klappen {st.Hits}, compleet {st.Complete}");
    Console.WriteLine("tussentijden: " + string.Join(" ", st.Splits.Select(x => x.ToString("F1"))));
    return 0;
}

(List<double> Times, List<byte[][]> Frames) Load(string file)
{
    var times = new List<double>();
    var frames = new List<byte[][]>();
    using var input = new BinaryReader(File.OpenRead(file));
    try
    {
        while (input.BaseStream.Position < input.BaseStream.Length)
        {
            double t = input.ReadDouble();
            var b = new byte[3][];
            for (int i = 0; i < 3; i++)
            {
                int n = input.ReadInt32();
                b[i] = input.ReadBytes(n);
                if (b[i].Length != n) throw new EndOfStreamException();
            }
            times.Add(t);
            frames.Add(b);
        }
    }
    catch (EndOfStreamException)
    {
        // Afgebroken opname: het laatste halve frame valt weg.
    }
    return (times, frames);
}

int Analyze(string file)
{
    var (times, frames) = Load(file);
    if (frames.Count < 2) { Console.WriteLine($"{frames.Count} frames: te weinig om te zoeken."); return 1; }
    Console.WriteLine($"{frames.Count} frames, {times[^1]:F1} s");
    PrintStatic(frames[^1][2]);

    // Afstand uit de snelheid (physics speedKmh op offset 28): daarmee zijn afstandsvelden te herkennen.
    var driven = new double[frames.Count];
    for (int k = 1; k < frames.Count; k++)
        driven[k] = driven[k - 1] + Math.Max(0, F(frames[k][0], 28)) / 3.6 * (times[k] - times[k - 1]);
    Console.WriteLine($"gereden volgens de snelheid: {driven[^1]:F0} m");

    string[] blockNames = { "physics", "graphics", "static" };
    for (int blk = 0; blk < 3; blk++)
    {
        int size = frames.Min(f => f[blk].Length);
        Console.WriteLine($"\n── {blockNames[blk]} ({size} bytes): velden die veranderen");
        for (int o = 0; o + 4 <= size; o += 4)
        {
            var ints = frames.Select(f => I(f[blk], o)).ToArray();
            if (ints.Distinct().Count() < 2) continue;
            var floats = frames.Select(f => (double)F(f[blk], o)).ToArray();
            // Een geheel getal als float gelezen is piepklein (denormaal): dat is een int.
            bool floatLike = floats.All(v => double.IsFinite(v) && Math.Abs(v) < 1e7) && floats.Any(v => v != Math.Round(v))
                             && !floats.Any(v => v != 0 && Math.Abs(v) < 1e-20);
            var v = floatLike ? floats : ints.Select(x => (double)x).ToArray();
            double min = v.Min(), max = v.Max();
            int up = 0, down = 0;
            for (int k = 1; k < v.Length; k++) { if (v[k] > v[k - 1]) up++; else if (v[k] < v[k - 1]) down++; }
            string hint = "";
            double corrDist = Correlation(v, driven), corrTime = Correlation(v, times.ToArray());
            double perSecond = (v[^1] - v[0]) / (times[^1] - times[0]);
            if (corrDist > 0.98 && max - min > 50) hint += $" ≈afstand (r={corrDist:F3}, +{v[^1] - v[0]:F0} vs {driven[^1]:F0} m gereden)";
            if (corrTime > 0.98 && max - min > 5) hint += $" ≈tijd (r={corrTime:F3}, {perSecond:G4} per seconde)";
            if (floatLike && min >= 0 && max <= 1.0001 && up > down * 5) hint += " ≈voortgang 0..1";
            Console.WriteLine($"  @{o,4} {(floatLike ? "float" : "int  ")} {min,12:G6} .. {max,-12:G6} {v.Select(x => x).Distinct().Count(),5} waarden, " +
                              $"op {up,4} neer {down,4}{hint}");
        }
    }
    return 0;
}

static double Correlation(double[] a, double[] b)
{
    double ma = a.Average(), mb = b.Average(), sab = 0, saa = 0, sbb = 0;
    for (int i = 0; i < a.Length; i++) { sab += (a[i] - ma) * (b[i] - mb); saa += (a[i] - ma) * (a[i] - ma); sbb += (b[i] - mb) * (b[i] - mb); }
    return saa > 0 && sbb > 0 ? sab / Math.Sqrt(saa * sbb) : 0;
}
