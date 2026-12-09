using System.IO;
using System.Text.Json;

namespace PitCrewSharp.Core.Setup.Screen;

/// <summary>
/// What the setup screen of each car showed, kept between sessions (<c>%LOCALAPPDATA%\PitCrew\carlo_setup_screens.json</c>):
/// per game and car, per setting and axle, the value the screen gave and whether it said Fixed. The setup screen has tabs
/// and the driver opens a few of them, so every reading adds to what was known; a setting is never forgotten because a
/// later picture showed another tab.
/// </summary>
public sealed class SetupScreenMemory
{
    public sealed class Seen
    {
        public string Value { get; set; } = "";
        public bool Fixed { get; set; }
        public DateTime When { get; set; }
    }

    public sealed class CarEntry
    {
        /// <summary>"AntiRollBar:Front" to what was seen.</summary>
        public Dictionary<string, Seen> Settings { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public int Readings { get; set; }
        public DateTime LastSeen { get; set; }
    }

    private sealed class FileModel
    {
        /// <summary>
        /// 3 since 22 November 2026. Version 1 was read by the first reader, which ran AMS2's panels together; version 2 by one
        /// that did not know RaceRoom's arrows and took every RaceRoom value for adjustable (the BMW's fixed gear ratios).
        /// </summary>
        public int Version { get; set; }
        public Dictionary<string, CarEntry> Cars { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private const int CurrentVersion = 3;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private readonly string _path;
    private readonly object _lock = new();
    private FileModel _model;

    /// <summary>Settings seen before this many are known count as the car's own list, not a class guess.</summary>
    public const int VerifiedAt = 8;

    public SetupScreenMemory(string path)
    {
        _path = path;
        _model = Load(path);
    }

    private static FileModel Load(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var model = JsonSerializer.Deserialize<FileModel>(File.ReadAllText(path), Json);
                if (model != null && model.Version == CurrentVersion) return model;
            }
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
        return new FileModel { Version = CurrentVersion };
    }

    private static string Key(string game, string car, string carClass = "") =>
        carClass.Length == 0 ? $"{GameKey(game)}|{car.Trim()}" : $"{GameKey(game)}|{car.Trim()}|{carClass.Trim()}";

    private static string GameKey(string game) =>
        SetupCatalog.IsAms2(game) ? "AMS2" : SetupCatalog.IsRaceRoom(game) ? "RaceRoom" : game;

    public CarEntry? For(string game, string car, string carClass = "", bool allowLegacy = true)
    {
        lock (_lock)
            return _model.Cars.GetValueOrDefault(Key(game, car, carClass))
                ?? (allowLegacy ? _model.Cars.GetValueOrDefault(Key(game, car)) : null);
    }

    /// <summary>
    /// Adds a reading of the setup screen; true when it taught something new (then it is saved). Whether the picture was the
    /// setup screen at all is the caller's to decide (<see cref="SetupScreenReading.IsSetupScreen"/>, or a short tab just
    /// after one that was).
    /// </summary>
    public bool Merge(string game, string car, SetupScreenReading reading, DateTime now, string carClass = "")
    {
        if (reading.Items.Count == 0 || string.IsNullOrWhiteSpace(car)) return false;
        bool changed = false;
        lock (_lock)
        {
            var key = Key(game, car, carClass);
            if (!_model.Cars.TryGetValue(key, out var entry)) _model.Cars[key] = entry = new CarEntry();
            foreach (var item in reading.Items)
            {
                var k = $"{item.Param}:{item.Axle}";
                if (!entry.Settings.TryGetValue(k, out var seen))
                {
                    entry.Settings[k] = seen = new Seen();
                    changed = true;
                }
                // Seen with a value once, it can be adjusted: a later picture that shows it empty (another panel, a moment
                // the screen was still drawing) does not take that back.
                if (item.Fixed && !seen.Fixed && seen.Value.Length > 0) continue;
                if (seen.Value != item.Value || seen.Fixed != item.Fixed) changed = true;
                seen.Value = item.Value;
                seen.Fixed = item.Fixed;
                seen.When = now;
            }
            entry.Readings++;
            entry.LastSeen = now;
            if (changed) Save();
        }
        return changed;
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temp = _path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(_model, Json));
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// Lays what the screen showed over a profile from the class table: what the screen showed adjustable is added with its
    /// value, what it showed Fixed is blocked on that axle (and dropped when it is fixed everywhere it was seen). Settings
    /// on tabs never opened keep what the class table said. Returns false when nothing is known of this car.
    /// </summary>
    public bool Apply(CarSetupProfile profile, string game, string car, out CarSetupProfile result,
        string carClass = "", bool allowLegacy = true)
    {
        result = profile;
        var entry = For(game, car, carClass, allowLegacy);
        if (entry == null || entry.Settings.Count == 0) return false;

        var parsed = entry.Settings
            .Select(kv => (Ok: TryParse(kv.Key, out var p, out var a), P: p, A: a, S: kv.Value))
            .Where(x => x.Ok).ToList();
        var adjustable = new HashSet<SetupParam>(profile.Adjustable);
        var current = new Dictionary<(SetupParam, Axle), string>(profile.Current);
        var limits = new Dictionary<(SetupParam, Axle), SetupLimit>(profile.Limits);
        foreach (var group in parsed.GroupBy(x => x.P))
        {
            foreach (var x in group)
            {
                if (x.S.Fixed) limits[(x.P, x.A)] = SetupLimit.Fixed;
                else if (x.S.Value.Length > 0) current[(x.P, x.A)] = x.S.Value;
            }
        }

        var label = GameKey(game);
        bool verified = parsed.Select(x => x.P).Distinct().Count() >= VerifiedAt;
        result = new CarSetupProfile
        {
            Game = profile.Game, Car = profile.Car, CarClass = profile.CarClass,
            Adjustable = adjustable, Current = current, Steps = profile.Steps, Compounds = profile.Compounds, Limits = limits,
            Verified = verified || profile.Verified,
            Source = $"{label}-setupscherm", SourceKey = "ui.carlo.src.setup_screen", SourceArgs = new[] { label },
            GameBrakes = profile.GameBrakes,
        };
        foreach (var (slot, evidence) in profile.Capabilities) result.Capabilities[slot] = evidence;
        SetupCapabilities.Apply(result, SetupCapabilitySource.Game, parsed.Select(x =>
            new KeyValuePair<(SetupParam, Axle), SetupCapabilityState>((x.P, x.A),
                x.S.Fixed ? SetupCapabilityState.Fixed : SetupCapabilityState.Adjustable)));
        return true;
    }

    private static bool TryParse(string key, out SetupParam p, out Axle a)
    {
        p = default; a = default;
        var parts = key.Split(':');
        return parts.Length == 2 && Enum.TryParse(parts[0], out p) && Enum.IsDefined(p)
            && Enum.TryParse(parts[1], out a) && Enum.IsDefined(a);
    }
}
