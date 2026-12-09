// Front lock-ups and the hybrid's regen in recorded Le Mans Ultimate Hypercar sessions, with HypercarLockupWatch's own
// detection: how many lock-ups started while the motor regenerated, held against the share of all hard braking in regen.
// Only a lock-up share clearly above the braking share says the regen plays a part (on a car with the motor on the front
// axle the regen brakes the fronts too); then Carlo may say so, per car. The same for the battery: per charge band (low,
// middle, full, where the regen stops) the lock-ups per 100 frames of hard braking, so a full battery is held against an
// empty one on the same footing. Sessions recorded before the hybrid was (23 October
// 2026) have no motor state and are left out.
//
//   LockupRegen [<id>[,<id>...]] [--db telemetry.db]
//
// Without ids: every LMU Hypercar session in the database. Without --db: the user's own database (read only).

using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Services.Replay;

Console.OutputEncoding = Encoding.UTF8;
string? Arg(string name) { int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
string db = Arg("--db") ?? UserDatabase();
var sessions = Sessions(db, args.Length > 0 && !args[0].StartsWith("--")
    ? args[0].Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToHashSet() : null);
Console.WriteLine($"{db}: {sessions.Count} LMU Hypercar sessions");

var cars = new SortedDictionary<string, Tally>();
foreach (var (id, car, track) in sessions)
{
    var tally = Read(db, id);
    string line = $"session {id} | {car} | {track}: ";
    Console.WriteLine(line + (tally.Known == 0 ? "no hybrid data (recorded before 23 October 2026)" : tally.ToString()));
    if (tally.Known == 0) continue;
    if (!cars.TryGetValue(car, out var sum)) cars[car] = sum = new Tally();
    sum.Add(tally);
}
Console.WriteLine("== per car");
foreach (var (car, tally) in cars) Console.WriteLine($"{car}: {tally}");
SqliteConnection.ClearAllPools();
return 0;

static Tally Read(string db, int id)
{
    var tally = new Tally();
    var reader = new RecordedSessionReader(db, new[] { id });
    bool inLockup = false;
    while (!reader.Finished && reader.ReadTelemetry() is { } t)
    {
        var (braking, locked) = HypercarLockupWatch.Look(t);
        if (!braking) { inLockup = false; continue; }
        if (t.ElectricMotorState == 0) continue;   // no motor state: before it was recorded, or no hybrid
        bool regen = t.ElectricMotorState == HypercarLockupWatch.Regenerating;
        int band = Tally.Band(t.BatteryCharge);
        tally.Known++;
        if (regen) tally.RegenBraking++;
        if (band >= 0) tally.BandBraking[band]++;
        if (locked && !inLockup)
        {
            tally.Lockups++;
            if (regen) tally.RegenLockups++;
            if (band >= 0) tally.BandLockups[band]++;
        }
        inLockup = locked || inLockup;
    }
    return tally;
}

static List<(int Id, string Car, string Track)> Sessions(string db, HashSet<int>? only)
{
    var list = new List<(int, string, string)>();
    using var c = new SqliteConnection($"Data Source={db};Mode=ReadOnly");
    c.Open();
    using var cmd = c.CreateCommand();
    cmd.CommandText = "SELECT id, IFNULL(game_name, ''), IFNULL(car_class, ''), car, track FROM sessions ORDER BY id";
    using var r = cmd.ExecuteReader();
    while (r.Read())
        if ((only == null || only.Contains(r.GetInt32(0))) && HypercarLockupWatch.Applies(r.GetString(1), r.GetString(2)))
            list.Add((r.GetInt32(0), r.GetString(3), r.GetString(4)));
    return list;
}

static string UserDatabase()
{
    var users = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PitCrew", "Users");
    return Directory.EnumerateFiles(users, "telemetry.db", SearchOption.AllDirectories).OrderByDescending(File.GetLastWriteTimeUtc).First();
}

sealed class Tally
{
    /// <summary>Battery bands: under 40 %, 40 % up to full, full (BatteryFullWatch.FullAt: the regen has nowhere to go).</summary>
    static readonly string[] Bands = { "low", "middle", "full" };

    public int Known, RegenBraking, Lockups, RegenLockups;
    public readonly int[] BandBraking = new int[3], BandLockups = new int[3];

    public static int Band(float charge) => charge < 0 ? -1 : charge < 0.4f ? 0 : charge < BatteryFullWatch.FullAt ? 1 : 2;

    public void Add(Tally o)
    {
        Known += o.Known; RegenBraking += o.RegenBraking; Lockups += o.Lockups; RegenLockups += o.RegenLockups;
        for (int b = 0; b < 3; b++) { BandBraking[b] += o.BandBraking[b]; BandLockups[b] += o.BandLockups[b]; }
    }

    static string Share(int part, int whole) => whole == 0 ? "-" : ((double)part / whole).ToString("P0", CultureInfo.InvariantCulture);

    static string Rate(int lockups, int frames) => frames == 0 ? "-" : (100.0 * lockups / frames).ToString("0.0", CultureInfo.InvariantCulture);

    public override string ToString() =>
        $"{Lockups} front lock-ups, {RegenLockups} in regen ({Share(RegenLockups, Lockups)}); " +
        $"hard braking in regen {Share(RegenBraking, Known)} of {Known} frames; battery " +
        string.Join(", ", Enumerable.Range(0, 3).Select(b =>
            $"{Bands[b]} {Share(BandBraking[b], Known)} of braking, {BandLockups[b]} lock-ups ({Rate(BandLockups[b], BandBraking[b])} per 100 frames)"));
}
