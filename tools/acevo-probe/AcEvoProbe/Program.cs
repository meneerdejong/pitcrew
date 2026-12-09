// Reads Assetto Corsa EVO's shared memory (Local\acevo_pmf_physics, acevo_pmf_graphics, acevo_pmf_static), read only, to see
// what the game really fills before PitCrew gets a reader for it. The layout is Kunos's own documentation (Layout.cs). For AC
// Rally the documented fields and the filled ones were far apart (tools/acr-probe), so this records a real session and checks
// it: laps, flags, pit, units and axes, the other cars, and which documented fields never change.
//
//   dotnet run --project tools\acevo-probe\AcEvoProbe -- processes           AC EVO's process (exe name) and path
//   dotnet run --project tools\acevo-probe\AcEvoProbe -- status              every documented field, once
//   dotnet run --project tools\acevo-probe\AcEvoProbe -- record 900 evo.bin  15 minutes, 10 times a second
//   dotnet run --project tools\acevo-probe\AcEvoProbe -- analyze evo.bin     what the recording shows
//   dotnet run --project tools\acevo-probe\AcEvoProbe -- replay a.bin b.bin  through PitCrew's reader: sessions, laps, pit, flags
//                                                    (ACEVO_TRACE=1040-1042: every frame in that time with the lap clock and verdict)
//   dotnet run --project tools\acevo-probe\AcEvoProbe -- cars a.bin b.bin    the other cars: ids per row, left/right, alongside in the race
//   dotnet run --project tools\acevo-probe\AcEvoProbe -- coaches a.bin b.bin through the reader into every coach, as the app (Coaches.cs)
using System.Diagnostics;
using System.Globalization;
using System.IO.MemoryMappedFiles;
using System.Text;
using AcEvoProbe;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
Console.OutputEncoding = Encoding.UTF8;

// ACEVO_PROBE_PREFIX only for a dry run against made-up memory.
var prefix = Environment.GetEnvironmentVariable("ACEVO_PROBE_PREFIX");
string[] names = prefix == null
    ? new[] { Layout.PhysicsName, Layout.GraphicsName, Layout.StaticName }
    : new[] { prefix + "physics", prefix + "graphics", prefix + "static" };
// More than documented: what the game writes past the documented end shows up in analyze.
int[] maxBytes = { 4096, 8192, 2048 };
string[] blockNames = { "physics", "graphics", "static" };
Field[][] tables = { Layout.PhysicsFields, Layout.GraphicsFields, Layout.StaticFields };
int[] documented = { Layout.PhysicsSize, Layout.GraphicsSize, Layout.StaticSize };
var byName = tables.Select(t => t.ToDictionary(f => f.Name)).ToArray();

switch (args.FirstOrDefault())
{
    case "processes": Processes(); break;
    case "status": return Status();
    case "record": return Record(args.Length > 1 ? int.Parse(args[1]) : 900, args.Length > 2 ? args[2] : "acevo-run.bin");
    case "analyze": return Analyze(args.Length > 1 ? args[1] : "acevo-run.bin");
    case "replay": return Replay(args.Length > 1 ? args[1..] : new[] { "acevo-run.bin" });
    case "cars": return Cars(args.Length > 1 ? args[1..] : new[] { "acevo-run.bin" });
    case "coaches": return Coaches.Run(args[1..], Frames);
    default:
        Console.WriteLine("processes | status | record [seconds] [file] | analyze [file] | replay [file...] | cars [file...] | coaches [file...]");
        break;
}
return 0;

void Processes()
{
    foreach (var p in Process.GetProcesses().OrderBy(p => p.ProcessName))
    {
        using (p)
        {
            if (p.Id == Environment.ProcessId) continue;
            if (!System.Text.RegularExpressions.Regex.IsMatch(p.ProcessName, "assetto|evo|AC2-|^acs|kunos",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase)) continue;
            string path;
            try { path = p.MainModule?.FileName ?? ""; } catch { path = "(no access)"; }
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
            var size = (int)Math.Min(view.Capacity, maxBytes[i]);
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

double Num(byte[] b, Field f, int i = 0)
{
    int o = f.Offset + i * f.ElementSize;
    if (o + f.ElementSize > b.Length) return double.NaN;
    return f.Kind switch
    {
        Kind.I32 => BitConverter.ToInt32(b, o),
        Kind.F32 => BitConverter.ToSingle(b, o),
        Kind.U32 => BitConverter.ToUInt32(b, o),
        Kind.U64 => BitConverter.ToUInt64(b, o),
        Kind.I16 => BitConverter.ToInt16(b, o),
        Kind.U16 => BitConverter.ToUInt16(b, o),
        Kind.I8 => (sbyte)b[o],
        _ => b[o],
    };
}

string Text(byte[] b, Field f)
{
    if (f.Offset + f.Count > b.Length) return "";
    var s = Encoding.UTF8.GetString(b, f.Offset, f.Count);
    int end = s.IndexOf('\0');
    return (end >= 0 ? s[..end] : s).Trim();
}

string Show(byte[] b, Field f)
{
    if (f.Kind == Kind.Text) return $"'{Text(b, f)}'";
    if (f.Count == 1) return Fmt(Num(b, f), f.Kind);
    if (f.Count <= 12) return "[" + string.Join(", ", Enumerable.Range(0, f.Count).Select(i => Fmt(Num(b, f, i), f.Kind))) + "]";
    int nonZero = Enumerable.Range(0, f.Count).Count(i => Num(b, f, i) != 0);
    return $"{f.Count} values, {nonZero} not zero";
}

static string Fmt(double v, Kind k) => k == Kind.F32 ? v.ToString("G5") : v.ToString("0");
static string Name(string[] list, double v) => v >= 0 && v < list.Length ? list[(int)v] : v.ToString("0");

double P(byte[][] b, string name, int i = 0) => Num(b[0], byName[0][name], i);
double G(byte[][] b, string name, int i = 0) => Num(b[1], byName[1][name], i);
double S(byte[][] b, string name) => Num(b[2], byName[2][name]);
string GT(byte[][] b, string name) => Text(b[1], byName[1][name]);
string ST(byte[][] b, string name) => Text(b[2], byName[2][name]);

int Status()
{
    var b = Snapshot();
    if (b == null) { Console.WriteLine("No acevo_pmf_* memory: AC EVO is not running (or runs as another user)."); return 1; }
    for (int blk = 0; blk < 3; blk++)
    {
        Console.WriteLine($"── {blockNames[blk]}: {b[blk].Length} bytes read (documented {documented[blk]})");
        foreach (var f in tables[blk]) Console.WriteLine($"  @{f.Offset,4} {f.Name,-46} {Show(b[blk], f)}");
    }
    return 0;
}

void PrintStatic(byte[][] b)
{
    Console.WriteLine($"static: sm_version '{ST(b, "sm_version")}', ac_evo_version '{ST(b, "ac_evo_version")}', " +
                      $"session {Layout.Session((int)S(b, "session"))} '{ST(b, "session_name")}' ({S(b, "number_of_sessions")} in the event), " +
                      $"online {S(b, "is_online")}, timed {S(b, "is_timed_race")}");
    Console.WriteLine($"  track '{ST(b, "track")}' layout '{ST(b, "track_configuration")}' {S(b, "track_length_m"):F1} m, " +
                      $"nation '{ST(b, "nation")}', grip {S(b, "starting_grip")}, air {S(b, "starting_ambient_temperature_c"):F1} °C, " +
                      $"road {S(b, "starting_ground_temperature_c"):F1} °C");
    Console.WriteLine($"  car '{GT(b, "car_model")}', driver '{GT(b, "driver_name")} {GT(b, "driver_surname")}', " +
                      $"compound '{GT(b, "tyre_lf.tyre_compound_front")}', max fuel {G(b, "max_fuel"):F1} l, gears {G(b, "max_gears")}");
}

string Line(byte[][] b) =>
    $"phys#{P(b, "packetId"),-8} {P(b, "speedKmh"),6:F1} km/h gear {P(b, "gear"),2} rpm {P(b, "rpms"),5}/{P(b, "currentMaxRpm"),-5} | " +
    $"gfx#{G(b, "packetId"),-7} {Name(Layout.Status, G(b, "status")),-6} lap {G(b, "total_lap_count")} cur {G(b, "current_lap_time_ms")} " +
    $"last {G(b, "last_laptime_ms")} best {G(b, "best_laptime_ms")} npos {G(b, "npos"):F4} pos {G(b, "current_pos")}/{G(b, "total_drivers")} " +
    $"cars {G(b, "active_cars")} flag {Name(Layout.Flag, G(b, "flag"))} loc {Name(Layout.CarLocation, G(b, "car_location"))} " +
    $"valid {G(b, "is_valid_lap")} fuel {G(b, "fuel_liter_current_quantity"):F1}/{G(b, "max_fuel"):F0} '{GT(b, "session_state.phase_name")}'";

int Record(int seconds, string file)
{
    Console.WriteLine("Waiting for the shared memory (start AC EVO)...");
    byte[][]? first = null;
    for (int i = 0; i < 1200 && (first = Snapshot()) == null; i++) Thread.Sleep(500);
    if (first == null) { Console.WriteLine("No acevo_pmf_* found."); return 1; }
    Console.WriteLine($"physics {first[0].Length} bytes, graphics {first[1].Length} bytes, static {first[2].Length} bytes");
    // The memory can exist (another program holds it open) without the game writing: wait for the physics packet to move.
    Console.WriteLine("Waiting for the game to write (physics packet moving; drive out of the pits)...");
    for (int i = 0; i < 36000; i++)
    {
        var next = Snapshot();
        if (next != null && P(next, "packetId") != P(first, "packetId")) { first = next; break; }
        if (next != null) first = next;
        Thread.Sleep(100);
    }
    PrintStatic(first);
    var lastStatic = first[2];

    // Shared for reading: analyze can run on the file while it is being recorded.
    using var output = new BinaryWriter(new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.Read));
    var clock = Stopwatch.StartNew();
    int frames = 0;
    bool waiting = false;
    while (clock.Elapsed.TotalSeconds < seconds)
    {
        var b = Snapshot();
        if (b == null)
        {
            // Between sessions the game may drop its memory: wait for it to come back, and stop only when the game is gone.
            if (!Process.GetProcessesByName("AssettoCorsaEVO").Any() && prefix == null) { Console.WriteLine("game closed"); break; }
            if (!waiting) Console.WriteLine($"{clock.Elapsed.TotalSeconds,6:F1}s shared memory gone, waiting for it to come back");
            waiting = true;
            Thread.Sleep(500);
            continue;
        }
        if (waiting) { Console.WriteLine($"{clock.Elapsed.TotalSeconds,6:F1}s shared memory back"); waiting = false; }
        output.Write(clock.Elapsed.TotalSeconds);
        foreach (var block in b) { output.Write(block.Length); output.Write(block); }
        output.Flush(); // stopping the program keeps everything up to the last frame
        if (!b[2].AsSpan().SequenceEqual(lastStatic)) { lastStatic = b[2]; PrintStatic(b); }
        if (frames++ % 10 == 0) Console.WriteLine($"{clock.Elapsed.TotalSeconds,6:F1}s {Line(b)}");
        Thread.Sleep(100);
    }
    Console.WriteLine($"{frames} frames in {file}");
    return 0;
}

(List<double> Times, List<byte[][]> Frames) Load(string file)
{
    var times = new List<double>();
    var frames = new List<byte[][]>();
    foreach (var (t, b) in Frames(file))
    {
        times.Add(t);
        frames.Add(b);
    }
    return (times, frames);
}

// One frame at a time, so a long recording (half a gigabyte for an hour) need not fit in memory.
IEnumerable<(double Time, byte[][] Blocks)> Frames(string file)
{
    using var input = new BinaryReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
    while (input.BaseStream.Position < input.BaseStream.Length)
    {
        double t;
        var b = new byte[3][];
        try
        {
            t = input.ReadDouble();
            for (int i = 0; i < 3; i++)
            {
                int n = input.ReadInt32();
                b[i] = input.ReadBytes(n);
                if (b[i].Length != n) throw new EndOfStreamException();
            }
        }
        catch (EndOfStreamException)
        {
            yield break; // a recording that was cut off: the last half frame is dropped
        }
        yield return (t, b);
    }
}

// A recording through PitCrew's reader, frame by frame as the app gets them: sessions, laps, pit, flags, the finish.
int Replay(string[] files)
{
    var state = new AcEvoSharedMemoryReader.EvoState();
    // The lap's verdict as the app stores it (LapTracker keeps a lap that ended before the count went up).
    var tracker = new PitCrewSharp.Core.Recording.LapTracker();
    TelemetryData? last = null;
    int session = -1, frames = 0, otherCar = 0;
    // Files of one drive in a row: the next file may overlap the last (its recorder started before the other stopped) and its
    // clock starts at 0; frames the game had already sent are skipped and the clock runs on.
    long lastPhysics = -1;
    double offset = 0, clock = 0;
    var laps = new List<(int Lap, float Time, bool Valid)>();
    static string Lap(float s) => s > 0 ? TimeSpan.FromMilliseconds(Math.Round(s * 1000.0)).ToString(@"m\:ss\.fff") : "-";
    void Summary(TelemetryData t)
    {
        var valid = laps.Where(l => l.Valid).ToList();
        Console.WriteLine($"   {laps.Count} laps, best valid {(valid.Count > 0 ? Lap(valid.Min(l => l.Time)) : "-")}, " +
                          $"the game's best {Lap(t.BestLapTime)}" + (t.SessionState == SessionState.Race ? $", finished P{t.Position}/{t.NumParticipants}" : ""));
        laps.Clear();
    }
    foreach (var file in files)
    {
        Console.WriteLine($"══ {file}");
        bool firstOfFile = true;
        foreach (var (time, b) in Frames(file))
        {
            long physics = (uint)BitConverter.ToInt32(b[0], 0);
            if (firstOfFile && lastPhysics >= 0)
            {
                if (physics <= lastPhysics) continue;
                offset = clock + 0.1 - time;
            }
            firstOfFile = false;
            lastPhysics = physics;
            clock = time + offset;
            frames++;
            var t = AcEvoSharedMemoryReader.Map(b[0][..AcEvoSharedMemoryReader.PhysicsBytes], b[1][..AcEvoSharedMemoryReader.GraphicsBytes],
                b[2][..AcEvoSharedMemoryReader.StaticBytes], state);
            string at = $"{time,8:F1}s";
            if (t == null)
            {
                if (last != null) { Summary(last); Console.WriteLine($"{at} menu (no session)"); }
                last = null;
                tracker.Reset();
                session = -1;
                continue;
            }
            if (t.ViewingOtherCar) otherCar++;
            if (state.SessionIndex != session || last == null)
            {
                if (last != null) Summary(last);
                tracker.Reset();
                session = state.SessionIndex;
                Console.WriteLine($"{at} ── session {session}: {t.SessionState}, {t.TrackName} {t.TrackVariation} ({t.TrackLength:F0} m), " +
                                  $"{t.CarName}, {t.PlayerName}" + (t.LapsInEvent > 0 ? $", {t.LapsInEvent} laps" : ""));
                last = null;
            }
            else if (t.SessionState != last.SessionState)
                Console.WriteLine($"{at} session kind {last.SessionState} -> {t.SessionState}");
            if (last != null)
            {
                if (t.LapsCompleted > last.LapsCompleted)
                {
                    bool valid = tracker.Valid;
                    string? refused = tracker.NotDriven(t);
                    tracker.LapCompleted();
                    laps.Add((t.LapsCompleted, t.LastLapTime, valid));
                    Console.WriteLine($"{at} lap {t.LapsCompleted}: {Lap(t.LastLapTime)} {(valid ? "valid" : "invalid")}, " +
                                      $"P{t.Position}/{t.NumParticipants}, fuel {t.FuelLiters:F1} l, pit {t.PitMode}" +
                                      (refused != null ? $", NOT DRIVEN: {refused}" : ""));
                }
                else if (t.LapsCompleted < last.LapsCompleted) Console.WriteLine($"{at} laps back to {t.LapsCompleted} (restart)");
                if (t.GameState != last.GameState) Console.WriteLine($"{at} game {last.GameState} -> {t.GameState}");
                if (t.RaceState != last.RaceState) Console.WriteLine($"{at} race {last.RaceState} -> {t.RaceState}");
                if (t.PitMode != last.PitMode) Console.WriteLine($"{at} pit {last.PitMode} -> {t.PitMode}");
                if (t.HighestFlag != last.HighestFlag) Console.WriteLine($"{at} flag {last.HighestFlag} -> {t.HighestFlag}");
                if (t.FuelLiters > last.FuelLiters + 1f) Console.WriteLine($"{at} fuel {last.FuelLiters:F1} -> {t.FuelLiters:F1} l");
                if (t.AeroDamage > last.AeroDamage + 0.05f || t.AeroDamage < last.AeroDamage - 0.05f)
                    Console.WriteLine($"{at} damage {last.AeroDamage:F2} -> {t.AeroDamage:F2}");
            }
            tracker.Track(t, fresh: true, teleport: false, DateTime.UnixEpoch.AddSeconds(clock));
            if (Environment.GetEnvironmentVariable("ACEVO_TRACE") is { } tr && tr.Split('-') is [var from, var to] && time >= double.Parse(from) && time <= double.Parse(to))
                Console.WriteLine($"{at} TRACE clock {t.CurrentLapTime:F3} laps {t.LapsCompleted} invalid {t.LapInvalidated} trackerValid {tracker.Valid}");
            last = t;
        }
    }
    if (last != null) Summary(last);
    Console.WriteLine($"{frames} frames, {otherCar} with another car on screen");
    return 0;
}

string EventValue(byte[][] b, string name) => name switch
{
    "status" => Name(Layout.Status, G(b, name)),
    "flag" or "global_flag" => Name(Layout.Flag, G(b, name)),
    "car_location" => Name(Layout.CarLocation, G(b, name)),
    "session_state.phase_name" => $"'{GT(b, name)}'",
    "static.session" => Layout.Session((int)S(b, "session")),
    "static.session_name" => $"'{ST(b, "session_name")}'",
    "static.track" => $"'{ST(b, "track")}' '{ST(b, "track_configuration")}'",
    _ => G(b, name).ToString("0"),
};

int Analyze(string file)
{
    var (times, frames) = Load(file);
    if (frames.Count < 2) { Console.WriteLine($"{frames.Count} frames: too few to look at."); return 1; }
    Console.WriteLine($"{frames.Count} frames, {times[^1]:F1} s, blocks {frames[0][0].Length}/{frames[0][1].Length}/{frames[0][2].Length} bytes");
    PrintStatic(frames[0]);
    if (!frames[^1][2].AsSpan().SequenceEqual(frames[0][2])) { Console.WriteLine("at the end:"); PrintStatic(frames[^1]); }

    // Distance from the speed: the yardstick for npos, the track length and the laps.
    var driven = new double[frames.Count];
    for (int k = 1; k < frames.Count; k++)
        driven[k] = driven[k - 1] + Math.Max(0, P(frames[k], "speedKmh")) / 3.6 * (times[k] - times[k - 1]);
    Console.WriteLine($"driven according to the speed: {driven[^1]:F0} m");

    Events(times, frames, driven);
    FieldUse(frames);
    Units(times, frames, driven);
    OtherCars(frames);
    return 0;
}

void Events(List<double> times, List<byte[][]> frames, double[] driven)
{
    Console.WriteLine("\n── events (what changes, and when)");
    string[] watched =
    {
        "static.session", "static.session_name", "static.track", "status", "session_state.phase_name", "total_lap_count",
        "session_state.current_lap", "session_state.total_lap", "current_pos", "total_drivers", "active_cars", "flag",
        "global_flag", "car_location", "is_in_pit_lane", "is_in_pit_box", "is_valid_lap", "timing_state.is_invalid", "is_last_lap",
        "session_state.lights_on", "session_state.end_session_flag",
    };
    var last = watched.ToDictionary(n => n, n => EventValue(frames[0], n));
    Console.WriteLine("  at the start: " + string.Join(", ", watched.Select(n => $"{n} {last[n]}")));
    int printed = 0, skipped = 0;
    int lapStart = 0;
    double lastNpos = G(frames[0], "npos");
    for (int k = 1; k < frames.Count; k++)
    {
        var b = frames[k];
        var lines = new List<string>();
        foreach (var n in watched)
        {
            var v = EventValue(b, n);
            if (v == last[n]) continue;
            lines.Add($"{n} {last[n]} -> {v}");
            last[n] = v;
        }
        double npos = G(b, "npos");
        if (lastNpos > 0.9 && npos < 0.1)
            lines.Add($"npos wraps ({lastNpos:F4} -> {npos:F4}), current lap {G(b, "current_lap_time_ms")} ms");
        lastNpos = npos;
        if (G(b, "total_lap_count") != G(frames[k - 1], "total_lap_count"))
        {
            lines.Add($"LAP: last {G(b, "last_laptime_ms")} ms ('{GT(b, "timing_state.last_laptime")}'), best {G(b, "best_laptime_ms")} ms, " +
                      $"{driven[k] - driven[lapStart]:F0} m driven since the previous one (track {S(b, "track_length_m"):F0} m), " +
                      $"fuel {G(frames[lapStart], "fuel_liter_current_quantity") - G(b, "fuel_liter_current_quantity"):F2} l, " +
                      $"fuel_liter_per_lap {G(b, "fuel_liter_per_lap"):F2}, npos {npos:F4}, current lap {G(b, "current_lap_time_ms")} ms");
            lapStart = k;
        }
        foreach (var line in lines)
        {
            if (printed++ < 400) Console.WriteLine($"  {times[k],7:F1}s {line}");
            else skipped++;
        }
    }
    if (skipped > 0) Console.WriteLine($"  ... and {skipped} more");
}

void FieldUse(List<byte[][]> frames)
{
    for (int blk = 0; blk < 3; blk++)
    {
        Console.WriteLine($"\n── {blockNames[blk]}: documented fields");
        var still = new List<string>();
        foreach (var f in tables[blk])
        {
            if (f.Kind == Kind.Text)
            {
                var texts = frames.Select(b => Text(b[blk], f)).Distinct().ToList();
                if (texts.Count == 1) still.Add($"{f.Name} '{texts[0]}'");
                else Console.WriteLine($"  {f.Name,-46} {texts.Count} texts: " + string.Join(", ", texts.Take(6).Select(t => $"'{t}'")));
                continue;
            }
            int changing = 0;
            double min = double.MaxValue, max = double.MinValue;
            for (int i = 0; i < f.Count; i++)
            {
                var v = frames.Select(b => Num(b[blk], f, i)).Where(x => !double.IsNaN(x)).ToArray();
                if (v.Length == 0) continue;
                if (v.Distinct().Count() > 1) changing++;
                min = Math.Min(min, v.Min());
                max = Math.Max(max, v.Max());
            }
            if (changing == 0) still.Add($"{f.Name} {Show(frames[^1][blk], f)}");
            else Console.WriteLine($"  {f.Name,-46} {Fmt(min, f.Kind),12} .. {Fmt(max, f.Kind),-12}" +
                                   (f.Count > 1 ? $" ({changing} of {f.Count} change)" : ""));
        }
        Console.WriteLine($"  never changes ({still.Count}):");
        var row = new StringBuilder("   ");
        foreach (var item in still)
        {
            if (row.Length + item.Length > 160) { Console.WriteLine(row.ToString().TrimEnd(';')); row.Clear().Append("   "); }
            row.Append(' ').Append(item).Append(';');
        }
        if (row.Length > 3) Console.WriteLine(row.ToString().TrimEnd(';'));

        // Past the documented end: anything the game writes there that the documentation does not name.
        int size = frames.Min(b => b[blk].Length);
        var extra = new List<string>();
        for (int o = (documented[blk] + 3) / 4 * 4; o + 4 <= size; o += 4)
        {
            var ints = frames.Select(b => BitConverter.ToInt32(b[blk], o)).ToArray();
            if (ints.Distinct().Count() > 1 || ints[0] != 0) extra.Add($"@{o} {ints.Min()}..{ints.Max()}");
        }
        Console.WriteLine($"  past byte {documented[blk]}: " + (extra.Count == 0 ? "all zero" : string.Join(", ", extra.Take(40))));
    }
}

void Units(List<double> times, List<byte[][]> frames, double[] driven)
{
    Console.WriteLine("\n── units and axes (live frames above 20 km/h)");
    var live = Enumerable.Range(1, frames.Count - 1)
        .Where(k => G(frames[k], "status") == 2 && P(frames[k], "speedKmh") > 20 && P(frames[k], "packetId") != P(frames[k - 1], "packetId"))
        .ToList();
    Console.WriteLine($"  {live.Count} frames");
    if (live.Count < 20) return;

    void Range(int blk, string name)
    {
        var f = byName[blk][name];
        var v = live.SelectMany(k => Enumerable.Range(0, f.Count).Select(i => Num(frames[k][blk], f, i))).Where(x => !double.IsNaN(x)).ToArray();
        Console.WriteLine($"  {name,-40} {v.Min(),10:G5} .. {v.Max(),-10:G5} (median {v.OrderBy(x => x).ElementAt(v.Length / 2):G5})");
    }
    foreach (var n in new[] { "tyreCoreTemperature", "tyreTemp", "tyreTempI", "tyreTempM", "tyreTempO", "brakeTemp", "waterTemp",
                 "airTemp", "roadTemp", "wheelsPressure", "rideHeight", "suspensionTravel", "carDamage", "suspensionDamage", "tyreWear",
                 "padLife", "discLife", "fuel", "brakeBias", "wheelSlip", "slipAngle", "slipRatio", "numberOfTyresOut", "kerbVibration" })
        Range(0, n);
    foreach (var n in new[] { "tyre_lf.tyre_pression", "tyre_lf.tyre_temperature_c", "tyre_lf.tyre_temperature_left",
                 "tyre_lf.tyre_normalized_pressure", "tyre_lf.tyre_normalized_temperature_core", "car_damage.damage_front",
                 "car_damage.damage_suspension_lf", "fuel_liter_current_quantity", "fuel_liter_per_lap", "oil_temperature_c",
                 "water_temperature_c", "air_temperature_c", "gap_ahead", "gap_behind", "delta_time_ms", "electronics.brake_bias" })
        Range(1, n);

    double[] Series(Func<int, double> f) => live.Select(f).ToArray();
    var speed = Series(k => P(frames[k], "speedKmh") / 3.6);
    // Change in speed per second over the frame before: the longitudinal acceleration as the speed shows it.
    var dvdt = Series(k => (P(frames[k], "speedKmh") - P(frames[k - 1], "speedKmh")) / 3.6 / Math.Max(0.01, times[k] - times[k - 1]) / 9.81);
    var accLat = Series(k => P(frames[k], "accG", 0));
    var accLong = Series(k => P(frames[k], "accG", 2));
    var yawRate = Series(k => P(frames[k], "localAngularVel", 1));
    var steer = Series(k => P(frames[k], "steerAngle"));
    Console.WriteLine($"  accG[2] vs change in speed: r = {Correlation(accLong, dvdt):F3} (positive = accG[2] positive when accelerating)");
    Console.WriteLine($"  accG[1] vs change in speed: r = {Correlation(Series(k => P(frames[k], "accG", 1)), dvdt):F3}");
    Console.WriteLine($"  accG[0] vs steering: r = {Correlation(accLat, steer):F3} (steering +1 = full right per the docs; negative r = accG[0] positive to the left)");
    Console.WriteLine($"  accG[0] vs speed × yaw rate (localAngularVel[1]): r = {Correlation(accLat, speed.Zip(yawRate, (a, b) => a * b).ToArray()):F3}");
    Console.WriteLine($"  g_forces_x vs accG[0]: r = {Correlation(Series(k => G(frames[k], "g_forces_x")), accLat):F3}, " +
                      $"g_forces_y vs accG[2]: r = {Correlation(Series(k => G(frames[k], "g_forces_y")), accLong):F3}");
    var lv = Series(k => P(frames[k], "localVelocity", 2));
    Console.WriteLine($"  localVelocity[2] vs speed: r = {Correlation(lv, speed):F3}, mean ratio {lv.Zip(speed, (a, b) => a / b).Average():F3}");

    // Heading against the direction of travel (the spotter takes the direction from the world velocity, RaceSpotter).
    foreach (var (label, sign) in new[] { ("heading", 1.0), ("-heading", -1.0) })
    {
        double sumSin = 0, sumCos = 0;
        foreach (var k in live)
        {
            double travel = Math.Atan2(P(frames[k], "velocity", 0), P(frames[k], "velocity", 2));
            double d = sign * P(frames[k], "heading") - travel;
            sumSin += Math.Sin(d);
            sumCos += Math.Cos(d);
        }
        double r = Math.Sqrt(sumSin * sumSin + sumCos * sumCos) / live.Count;
        Console.WriteLine($"  {label} - atan2(velocity x, z): mean {Math.Atan2(sumSin, sumCos) * 180 / Math.PI:F1}°, " +
                          $"spread R = {r:F3} (1 = always the same offset)");
    }

    // npos against the distance driven: does it run 0..1 over the track length?
    var npos = live.Select(k => G(frames[k], "npos")).ToArray();
    Console.WriteLine($"  npos {npos.Min():F4} .. {npos.Max():F4}");
    double length = S(frames[^1], "track_length_m");
    var pairs = new List<(double, double)>();
    for (int j = 1; j < live.Count; j++)
    {
        int a = live[j - 1], b = live[j];
        double dn = G(frames[b], "npos") - G(frames[a], "npos");
        if (Math.Abs(dn) < 0.5) pairs.Add((dn * length, driven[b] - driven[a]));
    }
    if (pairs.Count > 10 && length > 0)
        Console.WriteLine($"  npos × track length vs distance driven, frame to frame: ratio {pairs.Sum(p => p.Item1) / pairs.Sum(p => p.Item2):F3} " +
                          "(1 = npos runs over track_length_m)");
}

void OtherCars(List<byte[][]> frames)
{
    Console.WriteLine("\n── the other cars");
    var ids = byName[1]["car_ids"];
    int maxActive = frames.Max(b => (int)G(b, "active_cars"));
    int maxRows = 0, foundById = 0;
    var playerDistance = new List<double>();
    var nearest = new List<(int Index, double Distance)>();
    var indexes = new Dictionary<int, int>();
    foreach (var b in frames)
    {
        if (G(b, "status") != 2) continue;
        int rows = Enumerable.Range(0, 60).Count(i => G(b, "car_coordinates", i * 3) != 0 || G(b, "car_coordinates", i * 3 + 2) != 0);
        maxRows = Math.Max(maxRows, rows);
        // The player's own place in the world: the middle of the four tyre contact points (physics).
        var mid = new double[3];
        for (int w = 0; w < 4; w++)
            for (int ax = 0; ax < 3; ax++) mid[ax] += P(b, "tyreContactPoint", w * 3 + ax) / 4;
        double Dist(int i) => Math.Sqrt(Enumerable.Range(0, 3).Sum(ax => Math.Pow(G(b, "car_coordinates", i * 3 + ax) - mid[ax], 2)));
        ulong pa = BitConverter.ToUInt64(b[1], byName[1]["player_car_id_a"].Offset);
        ulong pb = BitConverter.ToUInt64(b[1], byName[1]["player_car_id_b"].Offset);
        int player = -1;
        for (int i = 0; i < 60 && ids.Offset + (i * 2 + 2) * 8 <= b[1].Length; i++)
            if (BitConverter.ToUInt64(b[1], ids.Offset + i * 16) == pa && BitConverter.ToUInt64(b[1], ids.Offset + i * 16 + 8) == pb && (pa | pb) != 0)
                player = i;
        if (player >= 0)
        {
            foundById++;
            indexes[player] = indexes.GetValueOrDefault(player) + 1;
            playerDistance.Add(Dist(player));
        }
        if (rows > 0)
        {
            var best = Enumerable.Range(0, 60).Select(i => (i, Dist(i))).MinBy(x => x.Item2);
            nearest.Add(best);
        }
    }
    int liveFrames = frames.Count(b => G(b, "status") == 2);
    Console.WriteLine($"  active_cars up to {maxActive}, total_drivers up to {frames.Max(b => G(b, "total_drivers"))}, " +
                      $"car_coordinates rows filled up to {maxRows}");
    Console.WriteLine($"  player found in car_ids by player_car_id: {foundById} of {liveFrames} live frames" +
                      (indexes.Count > 0 ? ", index " + string.Join(", ", indexes.Select(x => $"{x.Key} ({x.Value}×)")) : ""));
    if (playerDistance.Count > 0)
        Console.WriteLine($"  that row against the tyre contact points: median {playerDistance.OrderBy(x => x).ElementAt(playerDistance.Count / 2):F2} m apart");
    if (nearest.Count > 0)
        Console.WriteLine($"  nearest row to the contact points: median {nearest.Select(x => x.Distance).OrderBy(x => x).ElementAt(nearest.Count / 2):F2} m, " +
                          "index " + string.Join(", ", nearest.GroupBy(x => x.Index).OrderByDescending(g => g.Count()).Take(3).Select(g => $"{g.Key} ({g.Count()}×)")));
    // Rows that move: real cars, not leftovers.
    var moving = Enumerable.Range(0, 60).Count(i =>
        frames.Where(b => G(b, "status") == 2).Select(b => (G(b, "car_coordinates", i * 3), G(b, "car_coordinates", i * 3 + 2))).Distinct().Count() > 10);
    Console.WriteLine($"  rows that move: {moving}");
}

// The other cars as the spotter would see them, from one or more recordings of a drive: does each row keep its car (car_ids),
// how often do the positions change, is "left" in the world the same side as RaceSpotter takes it (the path bends to the left
// when the lateral g points left), and when was a car really alongside in the race (the truth for Max's side calls).
int Cars(string[] files)
{
    var ids = byName[1]["car_ids"];
    var coords = byName[1]["car_coordinates"];
    int race = -1, session = 0, idChanges = 0, frames = 0;
    string lastPhase = "";
    var rowId = new Dictionary<int, (ulong, ulong)>();
    long moved = 0, still = 0;
    var lastPos = new Dictionary<int, (double X, double Z)>();
    var curvature = new List<double>();
    var lateral = new List<double>();
    double[]? lastVel = null;
    (double X, double Z, double At)? lastMe = null;
    double? raceAt = null;
    List<double> stepX = new(), velX = new(), stepZ = new(), velZ = new();
    long lastPhysics = -1;
    double offset = 0, clock = 0;
    // An episode of a car alongside: from when to when, which row, which side, closest across
    var open = new Dictionary<int, (double From, int Side, double MinLat)>();
    var episodes = new List<(double From, double To, int Row, int Side, double MinLat)>();
    foreach (var file in files)
    {
        bool firstOfFile = true;
        foreach (var (time, b) in Frames(file))
        {
            long physics = (uint)BitConverter.ToInt32(b[0], 0);
            if (firstOfFile && lastPhysics >= 0)
            {
                if (physics <= lastPhysics) continue;
                offset = clock + 0.1 - time;
            }
            firstOfFile = false;
            bool fresh = physics != lastPhysics;
            lastPhysics = physics;
            clock = time + offset;
            if (G(b, "status") != 2) continue;
            string phase = GT(b, "session_state.phase_name");
            if (lastPhase == "Ended" && phase != "Ended") { session++; rowId.Clear(); lastPos.Clear(); }
            lastPhase = phase;
            if (G(b, "session_state.total_lap") > 0) race = session;
            frames++;

            ulong pa = BitConverter.ToUInt64(b[1], byName[1]["player_car_id_a"].Offset);
            ulong pb = BitConverter.ToUInt64(b[1], byName[1]["player_car_id_b"].Offset);
            int me = -1;
            for (int i = 0; i < 60; i++)
            {
                var id = (BitConverter.ToUInt64(b[1], ids.Offset + i * 16), BitConverter.ToUInt64(b[1], ids.Offset + i * 16 + 8));
                if (id == (pa, pb) && (pa | pb) != 0) me = i;
                if ((id.Item1 | id.Item2) == 0) continue;
                if (rowId.TryGetValue(i, out var was) && was != id) idChanges++;
                rowId[i] = id;
            }
            if (me < 0 || !fresh) continue;

            double X(int i) => Num(b[1], coords, i * 3);
            double Y(int i) => Num(b[1], coords, i * 3 + 1);
            double Z(int i) => Num(b[1], coords, i * 3 + 2);
            var vel = new[] { P(b, "velocity", 0), P(b, "velocity", 2) };
            double speed = Math.Sqrt(vel[0] * vel[0] + vel[1] * vel[1]);
            for (int i = 0; i < 60; i++)
            {
                if (i == me || (X(i) == 0 && Z(i) == 0)) continue;
                if (lastPos.TryGetValue(i, out var p)) { if (p.X == X(i) && p.Z == Z(i)) still++; else moved++; }
                lastPos[i] = (X(i), Z(i));
            }
            // The path bends left (cross product of two velocities > 0 in RaceSpotter's sense) when accG[0] (left) is positive
            if (lastVel != null && speed > 15)
            {
                curvature.Add(lastVel[0] * vel[1] - lastVel[1] * vel[0]);
                lateral.Add(P(b, "accG", 0));
            }
            lastVel = speed > 2 ? vel : null;
            // The player's own row moving against the physics velocity: the same frame for both?
            if (lastMe is { } lm && speed > 15 && clock - lm.At is > 0.05 and < 0.3)
            {
                stepX.Add((X(me) - lm.X) / (clock - lm.At)); velX.Add(vel[0]);
                stepZ.Add((Z(me) - lm.Z) / (clock - lm.At)); velZ.Add(vel[1]);
            }
            lastMe = (X(me), Z(me), clock);

            // ACEVO_START=40: the nearest cars every second of the race's first 40 s (also standing on the grid)
            if (session == race && Environment.GetEnvironmentVariable("ACEVO_START") is { } st && (raceAt ??= clock) is double r0
                && clock - r0 <= double.Parse(st) && Math.Floor(clock * 2) != Math.Floor((clock - 0.1) * 2))
            {
                double hx = speed > 2 ? vel[0] / speed : Math.Sin(-P(b, "heading")), hz = speed > 2 ? vel[1] / speed : Math.Cos(-P(b, "heading"));
                var near = Enumerable.Range(0, 60).Where(i => i != me && (X(i) != 0 || Z(i) != 0))
                    .Select(i => (Row: i, Lon: hx * (X(i) - X(me)) + hz * (Z(i) - Z(me)), Lat: hx * (Z(i) - Z(me)) - hz * (X(i) - X(me))))
                    .OrderBy(c => c.Lon * c.Lon + c.Lat * c.Lat).Take(3);
                Console.WriteLine($"  {clock,7:F1}s {GT(b, "session_state.phase_name"),-28} {speed * 3.6,5:F0} km/h  " +
                                  string.Join("  ", near.Select(c => $"row {c.Row}: {c.Lon,6:F1} m ahead, {c.Lat,5:F1} m across")) + "  (across: + is left by x and z, before the mirror check)");
            }
            if (session != race || speed < 8) { foreach (var row in open.Keys.ToList()) Close(row, clock); continue; }
            double fx = vel[0] / speed, fz = vel[1] / speed;
            var seen = new HashSet<int>();
            for (int i = 0; i < 60; i++)
            {
                if (i == me || (X(i) == 0 && Z(i) == 0)) continue;
                double rx = X(i) - X(me), rz = Z(i) - Z(me), ry = Y(i) - Y(me);
                double lon = fx * rx + fz * rz, lat = fx * rz - fz * rx;
                bool alongside = Math.Abs(lon) < 4.7 && Math.Abs(lat) is >= 1.33 and <= 4.37 && Math.Abs(ry) < 4;
                if (!alongside) continue;
                seen.Add(i);
                int side = lat > 0 ? 1 : -1;
                if (open.TryGetValue(i, out var e)) open[i] = (e.From, e.Side, Math.Min(e.MinLat, Math.Abs(lat)));
                else open[i] = (clock, side, Math.Abs(lat));
            }
            foreach (var row in open.Keys.Where(r => !seen.Contains(r)).ToList()) Close(row, clock);
        }
    }
    foreach (var row in open.Keys.ToList()) Close(row, clock);
    void Close(int row, double at)
    {
        var e = open[row];
        open.Remove(row);
        episodes.Add((e.From, at, row, e.Side, e.MinLat));
    }

    Console.WriteLine($"{frames} live frames, {session + 1} sessions, the race is session {race}");
    Console.WriteLine($"  a row's car id changed within a session: {idChanges} times");
    Console.WriteLine($"  other cars' positions, frame to frame (new physics packet): moved {moved}, unchanged {still}");
    double handed = Correlation(curvature.ToArray(), lateral.ToArray());
    int mirror = handed < 0 ? -1 : 1;
    Console.WriteLine($"  path bending left (velocity cross product > 0) vs accG[0]: r = {handed:F3} " +
                      "(positive: left in the world is left for RaceSpotter; negative: the world is mirrored, TelemetryData.WorldMirrored)");
    Console.WriteLine($"  the player's row moving vs physics velocity: x r = {Correlation(stepX.ToArray(), velX.ToArray()):F3}, " +
                      $"z r = {Correlation(stepZ.ToArray(), velZ.ToArray()):F3} (1, 1: one frame)");
    Console.WriteLine($"  cars alongside in the race (centres < 4.7 m lengthwise, 1.33-4.37 m across, player above 8 m/s): {episodes.Count}");
    foreach (var e in episodes.OrderBy(e => e.From))
        Console.WriteLine($"    {e.From,7:F1}s - {e.To,7:F1}s  row {e.Row,2}  {(e.Side * mirror > 0 ? "left " : "right")}  closest {e.MinLat:F1} m across");
    return 0;
}

static double Correlation(double[] a, double[] b)
{
    var pairs = a.Zip(b).Where(p => double.IsFinite(p.First) && double.IsFinite(p.Second)).ToArray();
    if (pairs.Length < 3) return 0;
    double ma = pairs.Average(p => p.First), mb = pairs.Average(p => p.Second), sab = 0, saa = 0, sbb = 0;
    foreach (var (x, y) in pairs) { sab += (x - ma) * (y - mb); saa += (x - ma) * (x - ma); sbb += (y - mb) * (y - mb); }
    return saa > 0 && sbb > 0 ? sab / Math.Sqrt(saa * sbb) : 0;
}
