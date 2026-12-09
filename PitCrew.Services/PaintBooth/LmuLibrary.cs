using System.Text.RegularExpressions;

namespace PitCrewSharp.Services.PaintBooth;

/// <summary>
/// Le Mans Ultimate: de officiele livery-templates (.psd) uit <c>Support\LiveryTemplates</c> van de gebruiker, en het wegschrijven van
/// een klaar gemaakte livery als <c>UserData\Liveries\customskin.tga</c> en <c>customskin_region.tga</c> (de vaste plek die de showroom
/// laadt met RELOAD). De modellen van LMU zijn niet leesbaar, dus PaintBooth schildert hier in 2D op de template. Het PSD wordt door de
/// webpagina gelezen; de helper levert alleen de bytes en schrijft de twee bestanden. Aan de spelbestanden zelf verandert niets.
/// </summary>
public sealed class LmuLibrary
{
    private static string DirFile => Path.Combine(PaintBoothPaths.Root, "lmu.dir.txt");

    private static bool IsLmu(string? d) => !string.IsNullOrEmpty(d) && Directory.Exists(Path.Combine(d, "Support", "LiveryTemplates"));

    public string? FindLmuDir()
    {
        var candidates = new List<string>();
        var env = Environment.GetEnvironmentVariable("LMU_DIR");
        if (!string.IsNullOrEmpty(env)) candidates.Add(env);
        try { candidates.Add(File.ReadAllText(DirFile).Trim()); } catch { /* niet ingesteld */ }
        foreach (var lib in Ams2Library.SteamLibraryRoots()) candidates.Add(Path.Combine(lib, "steamapps", "common", "Le Mans Ultimate"));
        return candidates.FirstOrDefault(IsLmu);
    }

    public string SetLmuDir(string dir)
    {
        if (!IsLmu(dir)) throw new PaintBoothException("That folder does not look like a Le Mans Ultimate install (no Support\\LiveryTemplates).");
        Directory.CreateDirectory(PaintBoothPaths.Root);
        File.WriteAllText(DirFile, dir);
        return dir;
    }

    private static string IdOf(string file) => Regex.Replace(Regex.Replace(Path.GetFileNameWithoutExtension(file), "^Template_", "", RegexOptions.IgnoreCase), "[^A-Za-z0-9]+", "_").Trim('_').ToLowerInvariant();

    private static string Pretty(string file)
    {
        var stem = Regex.Replace(Path.GetFileNameWithoutExtension(file), "^Template_", "", RegexOptions.IgnoreCase);
        var words = stem.Split(['_', ' '], StringSplitOptions.RemoveEmptyEntries)
            .SelectMany(w => Regex.Split(w, "(?<=[a-z])(?=[A-Z])"))
            .Where(w => w.Length > 0);
        return string.Join(' ', words);
    }

    public List<CarEntry> ListCars(string dir) =>
        Directory.GetFiles(Path.Combine(dir, "Support", "LiveryTemplates"), "*.psd")
            .Select(f => new CarEntry(IdOf(f), Pretty(f), Path.GetFileName(f), true))
            .OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

    public string TemplatePath(string dir, string id)
    {
        if (!Regex.IsMatch(id, "^[a-z0-9_]+$")) throw new PaintBoothException($"Unknown template \"{id}\"", "UNKNOWN_CAR");
        var f = Directory.GetFiles(Path.Combine(dir, "Support", "LiveryTemplates"), "*.psd").FirstOrDefault(x => IdOf(x) == id);
        return f ?? throw new PaintBoothException($"Unknown template \"{id}\"", "UNKNOWN_CAR");
    }

    public sealed class InstallRequest
    {
        public List<InstallFile> Files { get; set; } = [];
    }
    public sealed class InstallFile { public string Name { get; set; } = ""; public string B64 { get; set; } = ""; }

    /// <summary>Schrijft customskin.tga en/of customskin_region.tga naar UserData\Liveries; een bestaand bestand krijgt eenmalig een back-up.</summary>
    public System.Text.Json.Nodes.JsonObject Install(string dir, InstallRequest req)
    {
        if (req.Files.Count == 0 || req.Files.Count > 2) throw new PaintBoothException("Invalid file list.", "BAD_REQUEST");
        var target = Path.Combine(dir, "UserData", "Liveries");
        Directory.CreateDirectory(target);
        var written = new List<string>();
        var backedUp = new List<string>();
        foreach (var f in req.Files)
        {
            if (f.Name is not ("customskin.tga" or "customskin_region.tga")) throw new PaintBoothException($"Refusing odd file name: {f.Name}", "BAD_REQUEST");
            var bytes = Convert.FromBase64String(f.B64);
            if (bytes.Length < 18 + 4 || bytes[2] != 2 || bytes[16] != 32) throw new PaintBoothException($"{f.Name} is not an uncompressed 32-bit TGA.", "BAD_REQUEST");
            var path = Path.Combine(target, f.Name);
            var bak = path + ".paintbooth-backup";
            if (File.Exists(path) && !File.Exists(bak)) { File.Copy(path, bak); backedUp.Add(f.Name); }
            File.WriteAllBytes(path, bytes);
            written.Add(f.Name);
        }
        return new System.Text.Json.Nodes.JsonObject
        {
            ["ok"] = true, ["folder"] = target,
            ["files"] = new System.Text.Json.Nodes.JsonArray(written.Select(w => (System.Text.Json.Nodes.JsonNode?)System.Text.Json.Nodes.JsonValue.Create(w)).ToArray()),
            ["message"] = backedUp.Count > 0 ? $"Wrote {string.Join(", ", written)}. Your earlier file was kept as *.paintbooth-backup." : $"Wrote {string.Join(", ", written)}.",
        };
    }
}
