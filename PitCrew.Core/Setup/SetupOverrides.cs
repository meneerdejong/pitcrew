using System.Text.Json;
using System.Text.Json.Serialization;
using PitCrewSharp.Core.Strategy;

namespace PitCrewSharp.Core.Setup;

/// <summary>
/// The player's own additions to what a car can adjust, per car (or class): { "cars": { "&lt;car or class&gt;": { "add":
/// ["RearWing"], "remove": ["Abs"], "compounds": ["Soft","Medium","Wet"], "limits": { "Camber:Rear": "AtMax" } } } }. Names are
/// the <see cref="SetupParam"/>, <see cref="Axle"/> and <see cref="SetupLimit"/> names.
///
/// Since 23 October 2026 the driver fills it by talking to Carlo in the car's setup screen ("Carlo, rear camber is at the
/// maximum", "no traction control on this car"): AC EVO shares no setup at all, and Carlo kept asking for negative camber that
/// was already on its last step. Before that the file could only be written by hand.
/// </summary>
public static class SetupOverrides
{
    public sealed class CarEntry
    {
        public List<string> Add { get; set; } = new();
        public List<string> Remove { get; set; } = new();
        public List<string> Compounds { get; set; } = new();
        public Dictionary<string, string> Limits { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>The ticks on Carlo's tab (SetupOptions): "AntiRollBar:Rear" to "adjustable" or "fixed".</summary>
        public Dictionary<string, string> Options { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>The lowest and highest step typed on Carlo's tab, as the garage shows them ("-3.5", "1.50 bar").</summary>
        public Dictionary<string, string> Lows { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> Highs { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class FileModel
    {
        public Dictionary<string, CarEntry> Cars { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    private static readonly object FileLock = new();

    /// <summary>Lay what the player added for this car or its class over the profile.</summary>
    public static void Apply(CarSetupProfile profile, string path)
    {
        var file = Load(path);
        foreach (var (name, entry) in file.Cars)
        {
            bool match = string.Equals(name, profile.Car, StringComparison.OrdinalIgnoreCase)
                         || string.Equals(name, profile.CarClass, StringComparison.OrdinalIgnoreCase);
            if (!match) continue;
            foreach (var p in entry.Add)
                if (Enum.TryParse<SetupParam>(p, true, out var sp))
                {
                    profile.Adjustable.Add(sp);
                    ClearEvidence(profile, sp);
                }
            foreach (var p in entry.Remove)
                if (Enum.TryParse<SetupParam>(p, true, out var sp))
                {
                    profile.Adjustable.Remove(sp);
                    ClearEvidence(profile, sp);
                }
            foreach (var c in entry.Compounds)
                if (TyreCompounds.Classify(c) is var k && k != CompoundKind.Unknown) profile.Compounds.Add(k);
            foreach (var (key, value) in entry.Limits)
                if (ParseKey(key) is { } at && Enum.TryParse<SetupLimit>(value, true, out var limit)) profile.Limits[at] = limit;
        }
    }

    /// <summary>
    /// The driver's ticks from Carlo's tab, last and over everything else (the game's own screen included): what the
    /// driver sees in the garage is the car. Called after all other evidence is laid on (CoachingEngine.CarProfile).
    /// </summary>
    public static void ApplyOptions(CarSetupProfile profile, string path)
    {
        var file = Load(path);
        if (!file.Cars.TryGetValue(profile.Car, out var entry) || entry.Options.Count == 0) return;
        var settings = new Dictionary<(SetupParam, Axle), SetupCapabilityState>();
        foreach (var (key, value) in entry.Options)
            if (ParseKey(key) is { } at)
                settings[at] = value.Equals("fixed", StringComparison.OrdinalIgnoreCase) ? SetupCapabilityState.Fixed : SetupCapabilityState.Adjustable;
        SetupCapabilities.Apply(profile, SetupCapabilitySource.Own, settings);
        // The typed range against what the game says the setting is on now: on an end, Carlo keeps to that side.
        foreach (var key in entry.Lows.Keys.Union(entry.Highs.Keys, StringComparer.OrdinalIgnoreCase))
        {
            if (ParseKey(key) is not { } at) continue;
            var current = SetupOptions.Current(profile, new SetupOptionRow(at.P, at.A, ""));
            if (SetupOptions.LimitAt(current, entry.Lows.GetValueOrDefault(key, ""), entry.Highs.GetValueOrDefault(key, "")) is { } limit)
                profile.Limits[at] = limit;
        }
        // A tick back on is the driver's word too: a "fixed" said to Carlo earlier for that axle no longer holds.
        foreach (var ((param, axle), state) in settings)
            if (state == SetupCapabilityState.Adjustable)
                foreach (var a in axle == Axle.Both ? new[] { Axle.Both, Axle.Front, Axle.Rear } : new[] { axle, Axle.Both })
                    if (profile.Limits.GetValueOrDefault((param, a)) == SetupLimit.Fixed) profile.Limits.Remove((param, a));
    }

    /// <summary>The lowest and highest steps saved for this car (SetupOptions.Read).</summary>
    public static (IReadOnlyDictionary<string, string> Lows, IReadOnlyDictionary<string, string> Highs) Ranges(string path, string car) =>
        Load(path).Cars.TryGetValue(car, out var entry) ? (entry.Lows, entry.Highs)
            : (new Dictionary<string, string>(), new Dictionary<string, string>());

    /// <summary>
    /// One line of Carlo's tab changed: the tick (has it or not) and the lowest and highest step typed in. Whether the setting
    /// is on an end is worked out against the game's current value each time the car is read (ApplyOptions).
    /// </summary>
    public static void SetOption(string path, string car, SetupParam param, Axle axle, bool available, string low, string high)
    {
        Change(path, car, entry =>
        {
            var key = Key(param, axle);
            entry.Options[key] = available ? "adjustable" : "fixed";
            if (available)
            {
                entry.Remove.RemoveAll(x => x.Equals(param.ToString(), StringComparison.OrdinalIgnoreCase));
                if (entry.Limits.TryGetValue(key, out var was) && was.Equals(nameof(SetupLimit.Fixed), StringComparison.OrdinalIgnoreCase))
                    entry.Limits.Remove(key);
            }
            low = (low ?? "").Trim();
            high = (high ?? "").Trim();
            if (low.Length > 0) entry.Lows[key] = low[..Math.Min(low.Length, 40)]; else entry.Lows.Remove(key);
            if (high.Length > 0) entry.Highs[key] = high[..Math.Min(high.Length, 40)]; else entry.Highs.Remove(key);
        });
    }

    public static void ClearEvidence(CarSetupProfile profile, SetupParam parameter)
    {
        foreach (var axle in Enum.GetValues<Axle>()) profile.Capabilities.Remove((parameter, axle));
    }

    /// <summary>
    /// What the driver just told Carlo about these settings of this car: on a limit, not adjustable (a whole setting: out of
    /// the car's list; one axle: a limit there), or adjustable after all (into the list, its limits gone).
    /// </summary>
    public static void Remember(string path, string car, SetupLimit? limit, bool adjustable, IEnumerable<(SetupParam P, Axle A)> settings)
    {
        Change(path, car, entry =>
        {
            foreach (var (p, a) in settings)
            {
                string name = p.ToString();
                if (adjustable)
                {
                    entry.Remove.RemoveAll(x => x.Equals(name, StringComparison.OrdinalIgnoreCase));
                    if (!entry.Add.Contains(name, StringComparer.OrdinalIgnoreCase)) entry.Add.Add(name);
                    foreach (var key in entry.Limits.Keys.Where(k => ParseKey(k)?.P == p).ToList()) entry.Limits.Remove(key);
                }
                else if (limit == SetupLimit.Fixed && a == Axle.Both)
                {
                    entry.Add.RemoveAll(x => x.Equals(name, StringComparison.OrdinalIgnoreCase));
                    if (!entry.Remove.Contains(name, StringComparer.OrdinalIgnoreCase)) entry.Remove.Add(name);
                }
                else if (limit is { } l)
                {
                    entry.Limits[Key(p, a)] = l.ToString();
                }
            }
        });
    }

    /// <summary>The car's limits as they are now (one let go because Carlo advised the other way).</summary>
    public static void SaveLimits(string path, string car, IReadOnlyDictionary<(SetupParam, Axle), SetupLimit> limits) =>
        Change(path, car, entry =>
        {
            entry.Limits.Clear();
            foreach (var ((p, a), l) in limits) entry.Limits[Key(p, a)] = l.ToString();
        });

    private static void Change(string path, string car, Action<CarEntry> change)
    {
        if (string.IsNullOrWhiteSpace(car)) return;
        lock (FileLock)
        {
            var file = Load(path);
            if (!file.Cars.TryGetValue(car, out var entry)) file.Cars[car] = entry = new CarEntry();
            change(entry);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, JsonSerializer.Serialize(file, Json));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Debug.WriteLine($"[Carlo] setup additions not saved: {ex.Message}");
            }
        }
    }

    private static FileModel Load(string path)
    {
        try
        {
            if (!File.Exists(path)) return new FileModel();
            var file = JsonSerializer.Deserialize<FileModel>(File.ReadAllText(path), Json) ?? new FileModel();
            // Case-insensitive car names also after reading (the deserialiser makes its own dictionary)
            file.Cars = new Dictionary<string, CarEntry>(file.Cars, StringComparer.OrdinalIgnoreCase);
            return file;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine($"[Carlo] setup additions not read: {ex.Message}");
            return new FileModel();
        }
    }

    public static string Key(SetupParam p, Axle a) => $"{p}:{a}";

    private static (SetupParam P, Axle A)? ParseKey(string key)
    {
        var parts = key.Split(':');
        return parts.Length == 2 && Enum.TryParse<SetupParam>(parts[0], true, out var p) && Enum.TryParse<Axle>(parts[1], true, out var a)
            ? (p, a) : null;
    }
}
