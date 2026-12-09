using System.IO;
using PitCrewSharp.Core.Install;

namespace PitCrewSharp.Core.Setup.Files;

/// <summary>Where a game keeps its setups, and whether PitCrew can read and write them.</summary>
public sealed record GameSetupSupport(string Game, SetupFormat? Format, string Extension, bool CanWrite, string Note);

/// <summary>
/// Reads and writes the setup files of the games PitCrew supports.
///
/// Writing never touches the game's file in place unless asked: <see cref="SaveAs"/> puts a new setup next to it, which the
/// game lists in its setup screen the next time it is opened; <see cref="Overwrite"/> keeps a <c>.pitcrew.bak</c> of the
/// file first. Both write to a temporary file and move it over, so a crash never leaves half a setup.
/// </summary>
public static class SetupFiles
{
    public static readonly IReadOnlyList<GameSetupSupport> Support = new[]
    {
        new GameSetupSupport("Assetto Corsa", SetupFormat.AcIni, ".ini", true,
            @"Documents\Assetto Corsa\setups\<car>\<track>\*.ini; values are clicks or units per car (the car's setup.ini says which)."),
        new GameSetupSupport("Assetto Corsa Competizione", SetupFormat.AccJson, ".json", true,
            @"Documents\Assetto Corsa Competizione\Setups\<car>\<track>\*.json; every number is a click of the garage list."),
        new GameSetupSupport("Assetto Corsa EVO", SetupFormat.AcEvoProto, ".carsetup", true,
            @"Documents\ACE\Car Setups\<car>\<track>\*.carsetup; protobuf, values by field path, meaning not mapped yet."),
        new GameSetupSupport("Le Mans Ultimate", SetupFormat.LmuSvm, ".svm", true,
            @"<game>\UserData\player\Settings\<track>\*.svm (saved) and UserData\player\TempModFile.svm (the car you sit in, read only); values are steps of the garage list."),
        new GameSetupSupport("Richard Burns Rally", SetupFormat.RbrLsp, ".lsp", true,
            @"<game>\SavedGames\<car>\*.lsp; physical units (N/m, Pa, m)."),
        new GameSetupSupport("BeamNG.drive", SetupFormat.BeamNgPc, ".pc", true,
            @"%LOCALAPPDATA%\BeamNG\BeamNG.drive\current\vehicles\<model>\*.pc; parts and tuning vars."),
        new GameSetupSupport("Automobilista 2", null, ".vts", false,
            @"Documents\Automobilista 2\savegame\<id>\automobilista 2\vehiclesetups_1_6\*.vts are encrypted; not readable."),
        new GameSetupSupport("RaceRoom Racing Experience", null, ".svm", false,
            @"Documents\My Games\SimBin\RaceRoom Racing Experience\UserData\CarSetups\<track>\<layout>\*.svm are encrypted; the .uvm next to them holds only the seat."),
        new GameSetupSupport("DiRT Rally 2.0", null, "", false,
            "Setups live inside the profile save (Steam userdata 690790); no setup files."),
        new GameSetupSupport("Assetto Corsa Rally", null, "", false,
            @"Setups live inside %LOCALAPPDATA%\acr\Saved\SaveGames\*.sav; no setup files."),
    };

    public static string GameName(SetupFormat f) => Support.First(s => s.Format == f).Game;

    /// <summary>The format of a setup file from where it is and what it is called, or null when PitCrew cannot read it.</summary>
    public static SetupFormat? FormatFor(string path)
    {
        var ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
        var p = path.Replace('/', '\\');
        return ext switch
        {
            ".ini" => SetupFormat.AcIni,
            ".json" => SetupFormat.AccJson,
            ".carsetup" => SetupFormat.AcEvoProto,
            // RaceRoom's .svm has the same name but is encrypted.
            ".svm" when !p.Contains(@"\SimBin\", StringComparison.OrdinalIgnoreCase) => SetupFormat.LmuSvm,
            ".lsp" => SetupFormat.RbrLsp,
            ".pc" => SetupFormat.BeamNgPc,
            _ => null,
        };
    }

    public static SetupFile Load(string path)
    {
        var format = FormatFor(path) ?? throw new SetupFormatException($"{System.IO.Path.GetFileName(path)}: not a setup PitCrew can read.");
        var data = File.ReadAllBytes(path);
        var (car, track) = CarAndTrack(format, path);
        var file = Parse(data, format, path, car, track);
        return file;
    }

    public static SetupFile Parse(byte[] data, SetupFormat format, string? path = null, string car = "", string track = "")
    {
        var values = format switch
        {
            SetupFormat.AcIni => TextSetupCodecs.ReadAcIni(data),
            SetupFormat.LmuSvm => TextSetupCodecs.ReadSvm(data),
            SetupFormat.RbrLsp => TextSetupCodecs.ReadLsp(data),
            SetupFormat.AccJson or SetupFormat.BeamNgPc => JsonSetupCodec.Read(data, format),
            SetupFormat.AcEvoProto => ProtoSetupCodec.Read(data),
            _ => throw new ArgumentOutOfRangeException(nameof(format)),
        };
        // The car name inside the file beats the folder when the file has one.
        var inFile = values.FirstOrDefault(v => v.Key is "CAR/MODEL" or "carName" or "model" or "VehicleClassSetting")?.Raw.Trim('"');
        return new SetupFile(format, data, values)
        {
            Path = path,
            Car = string.IsNullOrEmpty(inFile) ? car : inFile,
            Track = track,
            Name = path == null ? "" : System.IO.Path.GetFileNameWithoutExtension(path),
        };
    }

    /// <summary>Car and track from the folders: most games keep <c>&lt;car&gt;\&lt;track&gt;\file</c>.</summary>
    private static (string Car, string Track) CarAndTrack(SetupFormat format, string path)
    {
        var dir = new DirectoryInfo(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path)) ?? ".");
        return format switch
        {
            SetupFormat.AcIni or SetupFormat.AccJson or SetupFormat.AcEvoProto => (dir.Parent?.Name ?? "", dir.Name),
            SetupFormat.LmuSvm => dir.Name.Equals("player", StringComparison.OrdinalIgnoreCase) ? ("", "") : ("", dir.Name),
            SetupFormat.RbrLsp or SetupFormat.BeamNgPc => (dir.Name, ""),
            _ => ("", ""),
        };
    }

    /// <summary>
    /// Writes the setup, with its changes, as a new file next to the one it came from (or in <paramref name="folder"/>),
    /// and returns its path. An existing file of that name is never replaced.
    /// </summary>
    public static string SaveAs(SetupFile setup, string name, string? folder = null)
    {
        if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0 || name.Contains(".."))
            throw new SetupFormatException($"'{name}' cannot be a file name.");
        folder ??= System.IO.Path.GetDirectoryName(setup.Path) ?? throw new SetupFormatException("No folder to save in.");
        if (IsGameTempFile(setup.Path) && folder == System.IO.Path.GetDirectoryName(setup.Path))
            folder = LmuSettingsFolder(setup.Path!, setup.Track);
        var ext = Support.First(s => s.Format == setup.Format).Extension;
        var target = System.IO.Path.Combine(folder, name + ext);
        if (File.Exists(target)) throw new SetupFormatException($"{target} already exists.");
        Directory.CreateDirectory(folder);
        WriteAtomic(target, setup.ToBytes(), overwrite: false);
        return target;
    }

    /// <summary>Writes the changes into the file itself, after keeping the first original as <c>.pitcrew.bak</c>.</summary>
    public static void Overwrite(SetupFile setup)
    {
        var path = setup.Path ?? throw new SetupFormatException("This setup has no file.");
        if (IsGameTempFile(path)) throw new SetupFormatException("TempModFile.svm is the game's own working copy; save a new setup instead.");
        var current = File.ReadAllBytes(path);
        if (!current.AsSpan().SequenceEqual(setup.OriginalBytes))
            throw new SetupFormatException($"{path} changed since it was read (the game saved it?); read it again first.");
        var backup = path + ".pitcrew.bak";
        if (!File.Exists(backup)) File.Copy(path, backup);
        WriteAtomic(path, setup.ToBytes(), overwrite: true);
    }

    private static void WriteAtomic(string target, byte[] data, bool overwrite)
    {
        var temp = target + ".pitcrew.tmp";
        File.WriteAllBytes(temp, data);
        try { File.Move(temp, target, overwrite); }
        catch { try { File.Delete(temp); } catch (IOException) { } throw; }
    }

    private static bool IsGameTempFile(string? path) =>
        path != null && System.IO.Path.GetFileName(path).Equals("TempModFile.svm", StringComparison.OrdinalIgnoreCase);

    private static string LmuSettingsFolder(string tempFile, string track)
    {
        if (string.IsNullOrWhiteSpace(track)) throw new SetupFormatException("Say which track's folder the LMU setup goes in.");
        return System.IO.Path.Combine(System.IO.Path.GetDirectoryName(tempFile)!, "Settings", track);
    }

    /// <summary>The folders each game keeps its setups in, those that exist on this computer.</summary>
    public static IEnumerable<(SetupFormat Format, string Folder)> Roots(string? rbrFolder = null)
    {
        var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var list = new List<(SetupFormat, string)>
        {
            (SetupFormat.AcIni, System.IO.Path.Combine(docs, "Assetto Corsa", "setups")),
            (SetupFormat.AccJson, System.IO.Path.Combine(docs, "Assetto Corsa Competizione", "Setups")),
            (SetupFormat.AcEvoProto, System.IO.Path.Combine(docs, "ACE", "Car Setups")),
            (SetupFormat.BeamNgPc, System.IO.Path.Combine(local, "BeamNG", "BeamNG.drive", "current", "vehicles")),
        };
        foreach (var dir in SteamLibrary.GameFolders(@"steamapps\common\Le Mans Ultimate"))
            list.Add((SetupFormat.LmuSvm, System.IO.Path.Combine(dir, "UserData", "player")));
        foreach (var dir in new[] { rbrFolder, @"C:\Richard Burns Rally" }.Concat(SteamLibrary.GameFolders(@"steamapps\common\Richard Burns Rally")))
            if (!string.IsNullOrEmpty(dir)) list.Add((SetupFormat.RbrLsp, System.IO.Path.Combine(dir, "SavedGames")));
        return list.Where(r => Directory.Exists(r.Item2)).Distinct();
    }

    /// <summary>Every setup file of every game on this computer, newest first per game.</summary>
    public static IEnumerable<string> FindAll(string? rbrFolder = null)
    {
        foreach (var (format, folder) in Roots(rbrFolder))
        {
            var ext = Support.First(s => s.Format == format).Extension;
            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(folder, "*" + ext, SearchOption.AllDirectories)
                                 .OrderByDescending(File.GetLastWriteTimeUtc).ToList();
            }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }
            foreach (var f in files) yield return f;
        }
    }
}
