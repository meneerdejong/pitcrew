using System.Text.Json;
using PitCrewSharp.Core.Championship;

// File-boundary tests: installed AC content -> CM's public RaceGridViewModel.SaveableData contract.
// Run from App: dotnet run --project tools/ac-grid-test/AcGridTest
var root = Path.Combine(Path.GetTempPath(), "pitcrew-ac-grid-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
int checks = 0;
void Check(bool condition, string name)
{
    if (!condition) throw new Exception(name);
    checks++;
}
try
{
    var carPath = Path.Combine(root, "content", "cars", "test_gt3");
    Directory.CreateDirectory(Path.Combine(carPath, "skins", "01_red"));
    Directory.CreateDirectory(Path.Combine(carPath, "skins", "02_blue"));
    Directory.CreateDirectory(Path.Combine(carPath, "ui"));
    File.WriteAllText(Path.Combine(carPath, "ui", "ui_car.json"), "{\"name\":\"Test GT3\"}");
    Directory.CreateDirectory(Path.Combine(root, "content", "cars", "uninstalled_car"));
    var cars = AssettoCorsaGrid.ReadCars(root);
    Check(cars.Count == 1 && cars[0].Id == "test_gt3" && cars[0].DisplayName == "Test GT3", "Only usable installed cars are offered");
    Check(cars[0].SkinIds.SequenceEqual(new[] { "01_red", "02_blue" }), "The grid uses actual installed skins");
    Check(cars[0].ToString() == "Test GT3", "A car in a list reads as its name, not as the record");
    Check(AssettoCorsaGrid.ReadCars(Path.Combine(root, "missing-game")).Count == 0, "Missing game yields an empty selection");
    // Kunos' own ui_car.json is no valid JSON (a tab inside the description of tatuusfa1): the name is still found
    var kunos = Path.Combine(root, "content", "cars", "tatuusfa1");
    Directory.CreateDirectory(Path.Combine(kunos, "skins", "00_official"));
    Directory.CreateDirectory(Path.Combine(kunos, "ui"));
    File.WriteAllText(Path.Combine(kunos, "ui", "ui_car.json"), "{\"name\": \"Tatuus FA01\", \"description\": \"An open\twheeler\"}");
    Check(AssettoCorsaGrid.ReadCars(root).Any(c => c.Id == "tatuusfa1" && c.DisplayName == "Tatuus FA01"),
        "A Kunos car with an invalid ui_car.json shows its name, not its folder");
    Directory.Delete(kunos, true);

    foreach (var language in new[] { "nl", "en", "de", "fr", "es", "es-AR", "it", "pl", "ko", "ru", "pt" })
    {
        var drivers = ChampionshipEngine.GenerateField(language, 24, 5, new Random(42));
        var serialized = AssettoCorsaGrid.Serialize(drivers, cars[0]);
        using var preset = JsonDocument.Parse(serialized);
        var data = preset.RootElement;
        // CM ArgumentsHandler.Shared.GuessEntryType uses this literal discriminator when opening a .cmpreset file.
        // A preset can load from the Race Grids menu yet fail the file-open path without it.
        Check(serialized.Contains("\"AiLevelArrangeReverse\":", StringComparison.Ordinal), language + " is recognised by CM's file-open importer");
        Check(!data.GetProperty("AiLevelArrangeReverse").GetBoolean()
              && !data.GetProperty("AiAggressionArrangeReverse").GetBoolean(), language + " retains explicit non-reversed AI arrangement");
        // The CM importer only reads the explicit list when ModeId is "custom".
        Check(data.GetProperty("ModeId").GetString() == "custom", language + " uses CM custom mode");
        var carIds = data.GetProperty("CarIds").EnumerateArray().Select(x => x.GetString()).ToArray();
        var names = data.GetProperty("Names").EnumerateArray().Select(x => x.GetString()).ToArray();
        Check(data.GetProperty("OpponentsNumber").GetInt32() == 24 && carIds.Length == 24 && carIds.All(x => x == cars[0].Id), language + " can create all 24 opponents");
        Check(names.SequenceEqual(drivers.Select(d => d.Name)), language + " retains exact driver identity");
        Check(data.GetProperty("Nationalities").EnumerateArray().All(x => !string.IsNullOrWhiteSpace(x.GetString()) && x.GetString() != drivers[0].Country), language + " supplies CM's full country names");
        Check(data.GetProperty("SkinIds").EnumerateArray().All(x => cars[0].SkinIds.Contains(x.GetString()!)), language + " does not invent skins");
        var levels = data.GetProperty("AiLevels").EnumerateArray().Select(x => x.GetDouble()).ToArray();
        Check(levels.All(x => x >= 70 && x <= 100) && levels.Distinct().Count() > 1, language + " retains variation within normal CM bounds");
        Check(data.GetProperty("AiAggressions").EnumerateArray().All(x => x.GetDouble() >= 0 && x.GetDouble() <= 100), language + " supplies CM percentage aggression");
    }

    var field = new[]
    {
        new Driver { Id = 2, Name = "Zoë van Dijk", Country = "NLD", RaceSkill = 1, Aggression = 1 },
        new Driver { Id = 1, Name = "José Ruiz", Country = "ESP", RaceSkill = 0, Aggression = 0 },
    };
    var path = Path.Combine(root, "Presets", "Race Grids", "PitCrew.cmpreset");
    AssettoCorsaGrid.Export(field, cars[0], path);
    var original = File.ReadAllText(path);
    using (var saved = JsonDocument.Parse(original))
    {
        Check(saved.RootElement.GetProperty("Names")[0].GetString() == "José Ruiz", "Grid ordering is stable by driver id, independent of standings");
        Check(saved.RootElement.GetProperty("AiLevels")[0].GetDouble() == 70 && saved.RootElement.GetProperty("AiLevels")[1].GetDouble() == 100, "Full skill range maps to distinct driveable levels");
    }
    field[0].RaceSkill = .6f;
    AssettoCorsaGrid.Export(field, cars[0], path);
    Check(File.ReadAllText(path + ".bak") == original && File.ReadAllText(path) != original, "Replacing a field keeps the previous preset recoverable");
    Check(!Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp").Any(), "A completed export leaves no temporary preset behind");
    var current = File.ReadAllText(path);
    try
    {
        AssettoCorsaGrid.Export(field, new AssettoCorsaGridCar("../other", "Invalid", new[] { "01_red" }), path);
        throw new Exception("An invalid car id was accepted");
    }
    catch (ArgumentException) { }
    Check(File.ReadAllText(path) == current, "An invalid replacement leaves the working preset intact");
    try
    {
        AssettoCorsaGrid.Export(Array.Empty<Driver>(), cars[0], path);
        throw new Exception("An empty field was accepted");
    }
    catch (ArgumentException) { }
    Check(File.ReadAllText(path) == current, "An empty replacement leaves the working preset intact");
    Console.WriteLine($"PASS: {checks} AC grid checks across 11 driver rosters.");
}
finally
{
    // This unique directory was created by this test and is its only deletion target.
    Directory.Delete(root, recursive: true);
}
