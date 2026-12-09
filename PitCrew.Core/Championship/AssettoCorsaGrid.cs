using System.Globalization;
using System.Text;
using System.Text.Json;
using PitCrewSharp.Core.SharedMemory;

namespace PitCrewSharp.Core.Championship;

public sealed record AssettoCorsaGridCar(string Id, string DisplayName, IReadOnlyList<string> SkinIds)
{
    /// <summary>The name, wherever a list shows the car as text: the app's ComboBox style ignored DisplayMemberPath and showed
    /// "AssettoCorsaGridCar { Id = bdc_streetspec_350z_v4, DisplayName = ..., SkinIds = System.String[] }".</summary>
    public override string ToString() => DisplayName;
}

/// <summary>
/// A Content Manager custom Race Grids preset, using its public SaveableData contract:
/// gro-ove/actools, AcManager.Controls/ViewModels/RaceGridViewModel.cs and RaceGridMode.cs.
/// The game's current race and the AMS2 championship remain independent of this export.
/// </summary>
public static class AssettoCorsaGrid
{
    public static string DefaultPresetDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AcTools Content Manager", "Presets", "Race Grids", "PitCrew");

    /// <summary>Only installed cars with at least one actual skin can be put on the grid.</summary>
    public static IReadOnlyList<AssettoCorsaGridCar> ReadCars(string gameDirectory)
    {
        var directory = Path.Combine(gameDirectory, "content", "cars");
        if (!Directory.Exists(directory)) return Array.Empty<AssettoCorsaGridCar>();
        var cars = new List<AssettoCorsaGridCar>();
        foreach (var path in Directory.EnumerateDirectories(directory))
        {
            try
            {
                var id = Path.GetFileName(path);
                if (!ValidId(id)) continue;
                var skinPath = Path.Combine(path, "skins");
                if (!Directory.Exists(skinPath)) continue;
                var skins = Directory.EnumerateDirectories(skinPath)
                    .Select(Path.GetFileName).Where(s => s != null && ValidId(s)).Select(s => s!)
                    .OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToArray();
                if (skins.Length == 0) continue;
                // Kunos' own ui_car.json is no valid JSON (a tab in the description): AcContentNames still finds the name, so
                // the grid shows "Tatuus FA01" and not "tatuusfa1". A broken file does not make an installed car unusable.
                var name = AcContentNames.NameIn(Path.Combine(path, "ui", "ui_car.json")) ?? id;
                cars.Add(new AssettoCorsaGridCar(id, name, skins));
            }
            catch (IOException) { /* A mod may be removed while the list is being read. */ }
            catch (UnauthorizedAccessException) { /* Other installed cars remain selectable. */ }
        }
        return cars.OrderBy(c => c.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    public static string Serialize(IEnumerable<Driver> field, AssettoCorsaGridCar car)
    {
        ArgumentNullException.ThrowIfNull(car);
        if (!ValidId(car.Id) || car.SkinIds.Count == 0 || car.SkinIds.Any(s => !ValidId(s)))
            throw new ArgumentException("The selected AC car needs a valid id and installed skins.", nameof(car));
        var drivers = field.OrderBy(d => d.Id).ToArray();
        if (drivers.Length == 0 || drivers.Any(d => string.IsNullOrWhiteSpace(d.Name)))
            throw new ArgumentException("An AC grid needs named drivers.", nameof(field));

        // AC/CM's normal opponent range is 70..100; map the full PitCrew 0..1 scale into it,
        // instead of letting CM clamp every beginner to the same minimum. Aggression is 0..100.
        var levels = drivers.Select(d => Math.Round(70 + 30 * Unit(d.RaceSkill), 2)).ToArray();
        var aggressions = drivers.Select(d => Math.Round(100 * Unit(d.Aggression), 2)).ToArray();
        return JsonSerializer.Serialize(new
        {
            ModeId = "custom",
            CarIds = drivers.Select(_ => car.Id).ToArray(),
            Names = drivers.Select(d => d.Name).ToArray(),
            Nationalities = drivers.Select(d => Nationality(d.Country)).ToArray(),
            SkinIds = drivers.Select((_, i) => car.SkinIds[i % car.SkinIds.Count]).ToArray(),
            AiLevels = levels,
            AiAggressions = aggressions,
            OpponentsNumber = drivers.Length,
            StartingPosition = drivers.Length + 1,
            AiLevel = levels.Max(),
            AiLevelMin = levels.Min(),
            AiAggression = aggressions.Max(),
            AiAggressionMin = aggressions.Min(),
            AiLevelArrangeRandom = 0,
            // CM's file-open importer identifies a race grid by this key, even when its value is false.
            AiLevelArrangeReverse = false,
            AiAggressionArrangeRandom = 0,
            AiAggressionArrangeReverse = false,
            ShuffleCandidates = false,
        }, new JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>Write a complete preset atomically, retaining the previous version beside it.</summary>
    public static void Export(IEnumerable<Driver> drivers, AssettoCorsaGridCar car, string path)
    {
        var json = Serialize(drivers, car);
        path = Path.GetFullPath(path);
        if (!string.Equals(Path.GetExtension(path), ".cmpreset", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("A Content Manager preset must use .cmpreset.", nameof(path));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, json, new UTF8Encoding(false));
            if (File.Exists(path)) File.Copy(path, path + ".bak", overwrite: true);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static bool ValidId(string? id) => !string.IsNullOrWhiteSpace(id)
        && id is not "." and not ".." && id.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
        && id.IndexOfAny(new[] { '/', '\\', '\r', '\n' }) < 0;

    private static double Unit(float value) => float.IsFinite(value) ? Math.Clamp((double)value, 0, 1) : 0;

    private static string Nationality(string country)
    {
        foreach (var culture in CultureInfo.GetCultures(CultureTypes.SpecificCultures))
        {
            var region = new RegionInfo(culture.Name);
            if (region.ThreeLetterISORegionName.Equals(country, StringComparison.OrdinalIgnoreCase))
                return region.EnglishName;
        }
        return country;
    }
}
