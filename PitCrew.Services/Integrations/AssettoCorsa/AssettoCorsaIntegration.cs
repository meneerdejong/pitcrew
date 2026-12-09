using System.Reflection;
using System.Security.Cryptography;
using PitCrewSharp.Core.Install;

namespace PitCrewSharp.Services.Integrations.AssettoCorsa;

/// <summary>
/// Installeert de PitCrew-koppeling als CSP-app in Assetto Corsa.
///
/// Anders dan bij BeamNG is dit geen zip maar drie bestanden in apps\lua\pitcrew\:
/// het script, het manifest en een icoon. Ze worden alleen daar neergezet;
/// instellingen van AC blijven onaangeroerd.
///
/// Dit is een CSP-app, geen Python-app: hij staat dus NIET in de lijst onder
/// Instellingen > Assetto Corsa > Python apps, maar in de appbalk in het spel zelf.
/// Het script draait sowieso (LAZY = NONE in het manifest); het venster is alleen om
/// te zien of de verbinding staat.
///
/// De koppeling draait op Custom Shaders Patch: die levert physics.raycastTrack en
/// ac.getCar, en zonder CSP bestaat de map extension\ niet. Daarom is "CSP ontbreekt"
/// een eigen toestand - dan helpt installeren niet.
/// </summary>
public static class AssettoCorsaIntegration
{
    public const string AppFolderName = "pitcrew";
    private const string RelativeGameDir = @"steamapps\common\assettocorsa";
    private const string LuaResource = "PitCrew.AssettoCorsa.pitcrew.lua";
    private const string ManifestResource = "PitCrew.AssettoCorsa.manifest.ini";
    // Zonder icoon staat de app niet in de balk in het spel; elke andere Lua-app heeft er ook een.
    private const string IconResource = "PitCrew.AssettoCorsa.icon.png";

    public enum InstallState { GameNotFound, CspMissing, NotInstalled, Outdated, Installed }

    public sealed record InstallResult(bool Success, IReadOnlyList<string> Paths, string? Error);

    /// <summary>De Assetto Corsa-map op deze pc, of null.</summary>
    public static string? FindGameFolder()
    {
        foreach (var dir in SteamLibrary.GameFolders(RelativeGameDir))
        {
            if (Directory.Exists(dir) && File.Exists(Path.Combine(dir, "acs.exe")))
                return Path.GetFullPath(dir);
        }
        return null;
    }

    /// <summary>True als Custom Shaders Patch geïnstalleerd is.</summary>
    public static bool HasCsp(string gameFolder) =>
        Directory.Exists(Path.Combine(gameFolder, "extension", "lua"));

    /// <summary>De map waar de app terechtkomt, of null als AC niet gevonden is.</summary>
    public static string? AppFolder()
    {
        var game = FindGameFolder();
        return game == null ? null : Path.Combine(game, "apps", "lua", AppFolderName);
    }

    public static InstallState GetState()
    {
        var game = FindGameFolder();
        if (game == null) return InstallState.GameNotFound;
        if (!HasCsp(game)) return InstallState.CspMissing;

        var folder = Path.Combine(game, "apps", "lua", AppFolderName);
        var lua = Path.Combine(folder, "pitcrew.lua");
        var manifest = Path.Combine(folder, "manifest.ini");
        var icon = Path.Combine(folder, "icon.png");
        if (!File.Exists(lua) || !File.Exists(manifest) || !File.Exists(icon))
            return InstallState.NotInstalled;

        return Same(lua, LoadResource(LuaResource))
               && Same(manifest, LoadResource(ManifestResource))
               && Same(icon, LoadResource(IconResource))
            ? InstallState.Installed
            : InstallState.Outdated;
    }

    /// <summary>Schrijft de app-bestanden (nieuw of bijgewerkt).</summary>
    public static InstallResult Install()
    {
        var game = FindGameFolder();
        if (game == null)
            return new InstallResult(false, Array.Empty<string>(), "Assetto Corsa niet gevonden");
        if (!HasCsp(game))
            return new InstallResult(false, Array.Empty<string>(),
                "Custom Shaders Patch ontbreekt; de koppeling heeft die nodig");

        var folder = Path.Combine(game, "apps", "lua", AppFolderName);
        var written = new List<string>();
        try
        {
            Directory.CreateDirectory(folder);
            Write(Path.Combine(folder, "pitcrew.lua"), LoadResource(LuaResource), written);
            Write(Path.Combine(folder, "manifest.ini"), LoadResource(ManifestResource), written);
            Write(Path.Combine(folder, "icon.png"), LoadResource(IconResource), written);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Draait AC, dan kan CSP het bestand vasthouden.
            return new InstallResult(false, written, ex.Message);
        }
        return new InstallResult(true, written, null);
    }

    // Eerst volledig wegschrijven, dan pas vervangen: AC mag nooit een half bestand zien.
    private static void Write(string target, byte[] content, List<string> written)
    {
        var temp = target + ".tmp";
        try
        {
            File.WriteAllBytes(temp, content);
            File.Move(temp, target, overwrite: true);
            written.Add(target);
        }
        catch
        {
            try { File.Delete(temp); } catch (Exception) { /* opruimen mag mislukken */ }
            throw;
        }
    }

    private static bool Same(string path, byte[] expected)
    {
        try
        {
            return SHA256.HashData(File.ReadAllBytes(path)).SequenceEqual(SHA256.HashData(expected));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static byte[] LoadResource(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Resource {name} ontbreekt");
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }
}
