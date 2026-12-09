using System.Text.Json;
using PitCrewSharp.Core.Championship;
using PitCrewSharp.Core.Install;

namespace PitCrewSharp.Services.Desktop;

/// <summary>What Windows' MainWindow.AssettoCorsaAi keeps around the Content Manager export: the remembered car and where the preset belongs.</summary>
public static class DesktopAcAiGrid
{
    private const string AssettoCorsaAppId = "244210";
    private const string ContentManager = "AcTools Content Manager";

    public static string ChoicePath(string dataRoot) => Path.Combine(dataRoot, "assetto-corsa-ai.json");

    public static string LoadChoice(string dataRoot)
    {
        try { return JsonSerializer.Deserialize<string>(File.ReadAllText(ChoicePath(dataRoot))) ?? ""; }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return ""; }
    }

    public static void SaveChoice(string dataRoot, string carId) => File.WriteAllText(ChoicePath(dataRoot), JsonSerializer.Serialize(carId));

    /// <summary>Content Manager runs inside the game's Proton prefix, so its presets are there. Without one the folder Windows names, which the save dialog can leave.</summary>
    public static string PresetDirectory() => ProtonPaths.LocalAppData(AssettoCorsaAppId)
        .Select(local => Path.Combine(local, ContentManager))
        .Where(Directory.Exists).Select(root => Path.Combine(root, "Presets", "Race Grids", "PitCrew"))
        .FirstOrDefault() ?? AssettoCorsaGrid.DefaultPresetDirectory;

    public static string PresetName(string language, string carId) => $"PitCrew-{language}-{carId}.cmpreset";
}
