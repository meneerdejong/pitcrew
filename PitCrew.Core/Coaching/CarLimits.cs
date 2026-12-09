using System.Globalization;
using System.Text.Json;
using PitCrewSharp.Core.Setup;

namespace PitCrewSharp.Core.Coaching;

/// <summary>How much the measurement behind a <see cref="CarLimit"/> can carry.</summary>
public enum LimitConfidence { Low, Medium, High }

/// <summary>
/// What one car holds in one game, measured: the cornering force and the braking it reaches at every speed, from the
/// telemetry of every PitCrew driver who drove it (Server/tools/archive/car_limits.py, run by the night on the archive).
///
/// The coaches compare a driver with his own best pass, so a driver who never trusts the downforce never hears it: his
/// best is as careful as his worst. This is the other half, what the car itself can do as the game simulates it. No game
/// file is read for it; it is what the tyres did under the drivers, so a mod car has one as soon as it has been driven.
///
/// Two measures, in m/s²:
///  - the stint measure per <see cref="GripBand"/>, made exactly like <see cref="GripEnvelope"/> makes the driver's own
///    (per lap the 90th percentile, the median over the laps), so one can be divided by the other;
///  - a curve over the speed for cornering (<see cref="LatAt"/>) and braking (<see cref="BrakeAt"/>): how the grip grows
///    with the air over the car.
/// </summary>
public sealed class CarLimit
{
    public string Game { get; init; } = "";
    /// <summary>The car, or empty for the record of a whole class.</summary>
    public string Car { get; init; } = "";
    public string Class { get; init; } = "";
    public int Drivers { get; init; }
    public int Sessions { get; init; }
    public LimitConfidence Confidence { get; init; }
    /// <summary>Not this car's own record but its class's (the car has been driven by too few).</summary>
    public bool FromClass { get; init; }
    /// <summary>The top speed seen (m/s), 0 when unknown.</summary>
    public float TopSpeed { get; init; }

    private readonly float[] _stint = { float.NaN, float.NaN, float.NaN, float.NaN };
    private readonly int[] _stintSessions = new int[4];
    public IReadOnlyList<(float Kph, float Accel)> Lat { get; init; } = Array.Empty<(float, float)>();
    public IReadOnlyList<(float Kph, float Accel)> Brake { get; init; } = Array.Empty<(float, float)>();

    /// <summary>Where the car runs when its tyres work (temperatures, pressures), or null when too few laps were measured.</summary>
    public CarWorkingRange? Working { get; init; }

    /// <summary>The car's engine (power against engine speed, where to shift), or null when it was not measured well enough. Never on a class record.</summary>
    public CarPower? Power { get; init; }

    /// <summary>The stint measure in this band (m/s²), NaN when too few sessions got there.</summary>
    public float Value(GripBand band) => _stint[(int)band];

    /// <summary>How many sessions the stint measure of this band rests on.</summary>
    public int SessionsIn(GripBand band) => _stintSessions[(int)band];

    internal void SetStint(GripBand band, float value, int sessions)
    {
        _stint[(int)band] = value;
        _stintSessions[(int)band] = sessions;
    }

    /// <summary>The cornering force the car holds at this speed (m/s²), NaN without a curve.</summary>
    public float LatAt(float kph) => At(Lat, kph);

    /// <summary>
    /// The cornering force the car holds at this speed where the road pushes back harder or less hard than on the flat:
    /// <paramref name="vertAccel"/> is the car's vertical acceleration (m/s², up, without gravity: positive in a compression
    /// or on a banking, negative over a crest). The tyres hold in proportion to the load on them, so the flat-road limit
    /// grows by the car's grip without air (its low-speed limit over g) for every m/s² the road adds. Measured on the
    /// archive (10 November 2026): without this the compressions of Laguna Seca and Brands Hatch showed up to 124% of what
    /// the car holds, with it every corner of three circuits stays under 96%.
    /// </summary>
    public float HoldsAt(float kph, float vertAccel)
    {
        float flat = LatAt(kph);
        if (float.IsNaN(flat) || float.IsNaN(vertAccel) || vertAccel == 0f) return flat;
        float withoutAir = MathF.Min(flat, LatAt(MathF.Min(kph, 90f)));
        return MathF.Max(0.3f * flat, flat + withoutAir / 9.81f * vertAccel);
    }

    /// <summary>The deceleration the car reaches on the brakes at this speed (m/s²), NaN without a curve.</summary>
    public float BrakeAt(float kph) => At(Brake, kph);

    /// <summary>The fastest speed the cornering curve was measured at (km/h), 0 without a curve.</summary>
    public float LatMeasuredTo => Lat.Count > 0 ? Lat[^1].Kph : 0f;

    /// <summary>
    /// What the air adds: how much more the car corners at <paramref name="fastKph"/> than at 100 km/h, as a share of the
    /// latter (0.15 = 15% more). NaN when the car was not measured that fast. A car with wings is known by this, not by
    /// its class name: a Formula Vee has none, a Group C car a lot.
    /// </summary>
    public float AeroGain(float fastKph = 200f)
    {
        if (Lat.Count < 3 || LatMeasuredTo < fastKph - 15f) return float.NaN;
        float slow = LatAt(100f), fast = LatAt(fastKph);
        return slow > 1f ? fast / slow - 1f : float.NaN;
    }

    /// <summary>The same for the brakes: how much harder the car stops at speed than at 100 km/h.</summary>
    public float BrakeAeroGain(float fastKph = 200f)
    {
        if (Brake.Count < 3 || Brake[^1].Kph < fastKph - 15f) return float.NaN;
        float slow = BrakeAt(100f), fast = BrakeAt(fastKph);
        return slow > 1f ? fast / slow - 1f : float.NaN;
    }

    /// <summary>From this much more cornering at 200 than at 100 km/h the car counts as one with downforce.</summary>
    public const float AeroCarFrom = 0.08f;

    /// <summary>The car gains real grip from the air (true), does not (false), or was never measured fast enough (null).</summary>
    public bool? HasDownforce => AeroGain() is var gain && !float.IsNaN(gain) ? gain >= AeroCarFrom : null;

    /// <summary>The table straight between its points, flat outside them.</summary>
    private static float At(IReadOnlyList<(float Kph, float Accel)> table, float kph)
    {
        if (table.Count == 0) return float.NaN;
        if (kph <= table[0].Kph) return table[0].Accel;
        for (int i = 1; i < table.Count; i++)
        {
            if (kph > table[i].Kph) continue;
            var (k0, y0) = table[i - 1];
            var (k1, y1) = table[i];
            return k1 > k0 ? y0 + (y1 - y0) * (kph - k0) / (k1 - k0) : y1;
        }
        return table[^1].Accel;
    }

    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture,
            $"{Game} / {(Car.Length > 0 ? Car : "class " + Class)}{(FromClass ? " (class)" : "")}: {Drivers} drivers, {Sessions} sessions, {Confidence}; " +
            $"slow {Value(GripBand.Slow):0.0} medium {Value(GripBand.Medium):0.0} fast {Value(GripBand.Fast):0.0} braking {Value(GripBand.Braking):0.0} m/s²");
}

/// <summary>The spread of a measure over the laps on which the tyres worked: a tenth of them below Low, half below Typical, a tenth above High.</summary>
public readonly record struct WorkingSpread(float Low, float Typical, float High);

/// <summary>
/// Where a car runs when it is working: the tyre temperature in the corners and the pressure on the laps that came within
/// 3% of the session's best grip, in the units the game gives them (the same the driver's own telemetry is in). A road
/// tyre on a Caterham works at 40-55 degrees, a GT3 slick at 65-85, a Formula 1 tyre near 100: one "cold under 70" for all
/// of them was wrong for most (measured over the archive, 10 November 2026).
/// </summary>
/// <param name="Laps">How many working laps this rests on.</param>
/// <param name="ColdBelow">Under this front temperature the grip is clearly gone (NaN: no cold edge found in the laps).</param>
/// <param name="ColdCosts">What it costs just under that edge, in percent of the grip.</param>
public sealed record CarWorkingRange(int Laps, WorkingSpread? TempFront, WorkingSpread? TempRear,
    WorkingSpread? PressureFront, WorkingSpread? PressureRear, float ColdBelow, float ColdCosts)
{
    /// <summary>Both axles' tyre temperature spreads are known.</summary>
    public bool HasTemps => TempFront != null && TempRear != null;
}

/// <summary>
/// The car limits the app knows: the set it ships with (embedded, Coaching/CarLimits/car_limits.json) and, when there is
/// one, a newer file from the night (<see cref="UseFile"/>: %LOCALAPPDATA%/PitCrew/Reference/car-limits.json, written by the
/// archive on the owner's PC and by a player's own PitCrew.Night). The newer of the two by its 'generated' stamp is used.
/// </summary>
public static class CarLimits
{
    private static readonly object Gate = new();
    private static Dictionary<string, CarLimit>? _cars, _classes;
    private static string? _file;
    private static DateTime _fileStamp;
    private static string _generated = "";

    /// <summary>When the set in use was made (ISO date and time), empty without one.</summary>
    public static string Generated { get { Load(); return _generated; } }

    /// <summary>How many cars the set in use holds.</summary>
    public static int Count { get { Load(); return _cars!.Count; } }

    /// <summary>A file that may hold a newer set than the one the app ships with; read again when it changes. Null: only the shipped set.</summary>
    public static void UseFile(string? path)
    {
        lock (Gate)
        {
            if (string.Equals(_file, path, StringComparison.OrdinalIgnoreCase)) return;
            _file = path;
            _cars = null;
        }
    }

    /// <summary>
    /// The limit of this car in this game: its own record when enough drove it, else its class's, else null. A class record
    /// is the mean car of that class, so it says less about one car (the app only uses it for what a whole class shares:
    /// whether it has downforce, roughly how hard it brakes).
    /// </summary>
    public static CarLimit? Find(string? game, string? car, string? carClass)
    {
        Load();
        lock (Gate)
        {
            if (_cars!.TryGetValue(Key(game, car), out var own) && own.Confidence >= LimitConfidence.Medium) return own;
            if (!string.IsNullOrWhiteSpace(carClass) && _classes!.TryGetValue(Key(game, carClass), out var klass)
                && klass.Confidence >= LimitConfidence.Medium) return klass;
            return own;
        }
    }

    /// <summary>
    /// The engine of this car in this game, or null when it has none. Always the car's own record: an engine is not shared
    /// by a class, and it can be well measured (many full-throttle frames) on a car too few drove for a grip limit.
    /// </summary>
    public static CarPower? Power(string? game, string? car)
    {
        Load();
        lock (Gate) return _cars!.TryGetValue(Key(game, car), out var own) ? own.Power : null;
    }

    /// <summary>Every car of the set in use (for the tests and the tools).</summary>
    public static IReadOnlyList<CarLimit> All()
    {
        Load();
        lock (Gate) return _cars!.Values.ToList();
    }

    /// <summary>The records of a set given as text (the format car_limits.py writes), cars first, then classes: for the tools.</summary>
    public static IReadOnlyList<CarLimit> ReadSet(string json)
    {
        var cars = new Dictionary<string, CarLimit>();
        var classes = new Dictionary<string, CarLimit>();
        using var doc = JsonDocument.Parse(json);
        Parse(doc.RootElement, cars, classes);
        return cars.Values.Concat(classes.Values).ToList();
    }

    private static string Key(string? a, string? b) =>
        (a ?? "").Trim().ToLowerInvariant() + "\n" + (b ?? "").Trim().ToLowerInvariant();

    private static void Load()
    {
        lock (Gate)
        {
            if (_cars != null && (_file == null || !File.Exists(_file) || File.GetLastWriteTimeUtc(_file) == _fileStamp)) return;
            var cars = new Dictionary<string, CarLimit>();
            var classes = new Dictionary<string, CarLimit>();
            string generated = "";
            try
            {
                using var stream = typeof(CarLimits).Assembly.GetManifestResourceStream("PitCrew.Core.car_limits.json");
                if (stream != null)
                {
                    using var doc = JsonDocument.Parse(stream);
                    generated = Parse(doc.RootElement, cars, classes);
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException or InvalidOperationException)
            {
                System.Diagnostics.Debug.WriteLine($"[CarLimits] shipped set unreadable: {ex.Message}");
            }
            if (_file != null && File.Exists(_file))
            {
                _fileStamp = File.GetLastWriteTimeUtc(_file);
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(_file));
                    var newCars = new Dictionary<string, CarLimit>();
                    var newClasses = new Dictionary<string, CarLimit>();
                    string stamp = Parse(doc.RootElement, newCars, newClasses);
                    // ISO stamps compare as text. A file older than the shipped set (an old night after an app update) loses.
                    if (newCars.Count > 0 && string.CompareOrdinal(stamp, generated) >= 0)
                    {
                        cars = newCars;
                        classes = newClasses;
                        generated = stamp;
                    }
                }
                catch (Exception ex) when (ex is JsonException or IOException or InvalidOperationException)
                {
                    System.Diagnostics.Debug.WriteLine($"[CarLimits] {_file}: {ex.Message}");
                }
            }
            _cars = cars;
            _classes = classes;
            _generated = generated;
        }
    }

    /// <summary>Reads a set (the format car_limits.py writes) into the two tables; returns its 'generated' stamp.</summary>
    internal static string Parse(JsonElement root, Dictionary<string, CarLimit> cars, Dictionary<string, CarLimit> classes)
    {
        string generated = root.TryGetProperty("generated", out var g) && g.ValueKind == JsonValueKind.String ? g.GetString() ?? "" : "";
        if (root.TryGetProperty("cars", out var list) && list.ValueKind == JsonValueKind.Array)
            foreach (var e in list.EnumerateArray())
                if (Record(e, fromClass: false) is { Car.Length: > 0 } limit) cars[Key(limit.Game, limit.Car)] = limit;
        if (root.TryGetProperty("classes", out list) && list.ValueKind == JsonValueKind.Array)
            foreach (var e in list.EnumerateArray())
                if (Record(e, fromClass: true) is { Class.Length: > 0 } limit) classes[Key(limit.Game, limit.Class)] = limit;
        return generated;
    }

    private static CarWorkingRange? WorkingRange(JsonElement e)
    {
        if (!e.TryGetProperty("working", out var w) || w.ValueKind != JsonValueKind.Object) return null;
        WorkingSpread? Spread(string key) =>
            w.TryGetProperty(key, out var s) && s.ValueKind == JsonValueKind.Array && s.GetArrayLength() >= 3
            && s[0].GetSingle() is var low && s[1].GetSingle() is var mid && s[2].GetSingle() is var high
            && float.IsFinite(low) && float.IsFinite(high) && low > 0 && mid >= low && high >= mid
                ? new WorkingSpread(low, mid, high) : null;
        float Number(string key) => w.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetSingle() : float.NaN;
        int laps = w.TryGetProperty("laps", out var n) && n.ValueKind == JsonValueKind.Number ? n.GetInt32() : 0;
        return new CarWorkingRange(laps, Spread("temp_front"), Spread("temp_rear"), Spread("pressure_front"), Spread("pressure_rear"),
            Number("cold_below"), Number("cold_costs"));
    }

    /// <summary>The 'power' record of a car (car_power.py): the curve as two lists, the ratios and the night's shift points per gear.</summary>
    private static CarPower? Engine(JsonElement e)
    {
        if (!e.TryGetProperty("power", out var p) || p.ValueKind != JsonValueKind.Object) return null;
        if (!p.TryGetProperty("rpm", out var rpm) || !p.TryGetProperty("wkg", out var wkg)
            || rpm.ValueKind != JsonValueKind.Array || wkg.ValueKind != JsonValueKind.Array || rpm.GetArrayLength() != wkg.GetArrayLength())
            return null;
        var curve = new List<(float, float)>(rpm.GetArrayLength());
        for (int i = 0; i < rpm.GetArrayLength(); i++)
        {
            if (rpm[i].ValueKind != JsonValueKind.Number || wkg[i].ValueKind != JsonValueKind.Number) continue;
            float r = rpm[i].GetSingle(), w = wkg[i].GetSingle();
            if (float.IsFinite(r) && float.IsFinite(w) && w > 0 && (curve.Count == 0 || r > curve[^1].Item1)) curve.Add((r, w));
        }
        if (curve.Count < 6) return null;
        static float F(JsonElement e, string key) => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetSingle() : 0f;
        var gears = new Dictionary<int, float>();
        if (p.TryGetProperty("gears", out var g) && g.ValueKind == JsonValueKind.Object)
            foreach (var item in g.EnumerateObject())
                if (int.TryParse(item.Name, NumberStyles.Integer, CultureInfo.InvariantCulture, out int gear)
                    && item.Value.ValueKind == JsonValueKind.Number && item.Value.GetSingle() is var k && float.IsFinite(k) && k > 0)
                    gears[gear] = k;
        var shift = new Dictionary<int, int>();
        if (p.TryGetProperty("shift", out var s) && s.ValueKind == JsonValueKind.Object)
            foreach (var item in s.EnumerateObject())
                if (int.TryParse(item.Name, NumberStyles.Integer, CultureInfo.InvariantCulture, out int gear) && item.Value.ValueKind == JsonValueKind.Number)
                    shift[gear] = (int)MathF.Round(item.Value.GetSingle());
        float to = F(p, "rpm_to");
        return new CarPower
        {
            Curve = curve,
            RpmTo = to > 0 ? to : curve[^1].Item1,
            PeakRpm = F(p, "peak_rpm"),
            PeakWkg = F(p, "peak_wkg"),
            FromGame = p.TryGetProperty("source", out var src) && src.ValueKind == JsonValueKind.String && src.GetString() == "torque",
            Sessions = p.TryGetProperty("sessions", out var n) && n.ValueKind == JsonValueKind.Number ? n.GetInt32() : 0,
            Confidence = p.TryGetProperty("confidence", out var c) && c.ValueKind == JsonValueKind.String
                ? c.GetString() switch { "high" => LimitConfidence.High, "medium" => LimitConfidence.Medium, _ => LimitConfidence.Low }
                : LimitConfidence.Low,
            Gears = gears,
            NightShift = shift,
        };
    }

    private static CarLimit? Record(JsonElement e, bool fromClass)
    {
        static string S(JsonElement e, string key) => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        static int I(JsonElement e, string key) => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;
        static float F(JsonElement e, string key) => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetSingle() : 0f;
        static List<(float, float)> Table(JsonElement e, string key)
        {
            var table = new List<(float, float)>();
            if (!e.TryGetProperty(key, out var rows) || rows.ValueKind != JsonValueKind.Array) return table;
            foreach (var row in rows.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() < 2) continue;
                float kph = row[0].GetSingle(), accel = row[1].GetSingle();
                if (float.IsFinite(kph) && float.IsFinite(accel) && accel > 0 && (table.Count == 0 || kph > table[^1].Item1))
                    table.Add((kph, accel));
            }
            return table;
        }

        string game = S(e, "game");
        if (game.Length == 0) return null;
        var limit = new CarLimit
        {
            Game = game,
            Car = fromClass ? "" : S(e, "car"),
            Class = S(e, "class"),
            Drivers = I(e, "drivers"),
            Sessions = I(e, "sessions"),
            Confidence = S(e, "confidence") switch { "high" => LimitConfidence.High, "medium" => LimitConfidence.Medium, _ => LimitConfidence.Low },
            FromClass = fromClass,
            TopSpeed = F(e, "top_speed"),
            Lat = Table(e, "lat"),
            Brake = Table(e, "brake"),
            Working = WorkingRange(e),
            Power = fromClass ? null : Engine(e),
        };
        if (e.TryGetProperty("stint", out var stint) && stint.ValueKind == JsonValueKind.Object)
            foreach (var (name, band) in new[] { ("slow", GripBand.Slow), ("medium", GripBand.Medium), ("fast", GripBand.Fast), ("braking", GripBand.Braking) })
                if (stint.TryGetProperty(name, out var pair) && pair.ValueKind == JsonValueKind.Array && pair.GetArrayLength() >= 2
                    && pair[0].GetSingle() is var value && float.IsFinite(value) && value > 0)
                    limit.SetStint(band, value, pair[1].GetInt32());
        return limit;
    }
}
