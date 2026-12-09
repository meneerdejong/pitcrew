using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PitCrewSharp.Services.PaintBooth;

public sealed record CarEntry(string Id, string Name, string Folder, bool Available);

/// <summary>
/// De autobibliotheek: vindt de AMS2-installatie van de gebruiker, somt de auto's op, bouwt op verzoek een .glb (en de
/// bijbehorende info) en bewaart die in de cache. Alles komt tijdens het draaien uit de eigen spelbestanden van de
/// gebruiker; er zit niets van het spel in PitCrew. Port van app/server/library.js van PaintBooth.
/// </summary>
public sealed class Ams2Library
{
    private const int CacheVersion = 7;

    private static readonly Dictionary<string, string> Aliases = new()
    {
        ["bmw_m1_procar"] = "bmw_m1", ["bmw_m3_e30_a"] = "bmw_m3_e30_groupa", ["brabham_bt46"] = "brabham_bt46b",
        ["corvette_73"] = "chevrolet_corvette_73", ["corvette_c5r"] = "chevrolet_corvette_c5r", ["corvette_c8_sc"] = "chevrolet_corvette_c8_sc",
        ["corvette_c8r"] = "chevrolet_corvette_c8r", ["corvette_z06_gt3r"] = "chevrolet_corvette_z06_gt3r",
        ["ligier_js2r"] = "ligier_js2_r", ["milano_gt55"] = "milano_55gt", ["mini_coopers_1965b"] = "mini_coopers_1965_b",
    };

    private static readonly Regex SkipPart = new("caliper|disc|wheel|tire|tyre|shadow|lightglow|wiper|steering|interior|cockpit|driver|helmet|seat|_dmg|_blur",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly Dictionary<string, SemaphoreSlim> _locks = new();

    // ---- de installatie ----
    private static bool IsAms2(string? d) =>
        !string.IsNullOrEmpty(d) && Directory.Exists(Path.Combine(d, "Pakfiles", "Vehicles"))
        && Directory.Exists(Path.Combine(d, "Vehicles", "Textures", "CustomLiveries", "Overrides"));

    private static IEnumerable<string> SteamLibraries()
    {
        var roots = new List<string>();
        var steamDirs = new List<string>();
        foreach (var p in new[] { Environment.GetEnvironmentVariable("ProgramFiles(x86)"), Environment.GetEnvironmentVariable("ProgramFiles"), @"C:\Program Files (x86)", @"C:\Program Files" })
            if (!string.IsNullOrEmpty(p)) steamDirs.Add(Path.Combine(p, "Steam"));
        if (OperatingSystem.IsWindows())
        {
            try
            {
                var reg = Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string;
                if (!string.IsNullOrEmpty(reg)) steamDirs.Add(reg.Replace('/', '\\'));
            }
            catch { /* geen register: dan de vaste plekken */ }
        }
        else steamDirs.AddRange(PitCrewSharp.Core.Install.SteamLibrary.InstallPaths());   // Linux: Steam's own folders
        foreach (var s in steamDirs.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(s)) continue;
            roots.Add(s);
            try
            {
                var vdf = File.ReadAllText(Path.Combine(s, "steamapps", "libraryfolders.vdf"));
                foreach (Match m in Regex.Matches(vdf, "\"path\"\\s+\"([^\"]+)\""))
                    roots.Add(m.Groups[1].Value.Replace(@"\\", @"\"));
            }
            catch { /* geen vdf */ }
        }
        return roots.Distinct(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>De Steam-bibliotheken op deze pc (ook gebruikt voor Assetto Corsa).</summary>
    internal static IEnumerable<string> SteamLibraryRoots() => SteamLibraries();

    public string? FindAms2Dir()
    {
        var candidates = new List<string>();
        var env = Environment.GetEnvironmentVariable("AMS2_DIR");
        if (!string.IsNullOrEmpty(env)) candidates.Add(env);
        try { candidates.Add(File.ReadAllText(PaintBoothPaths.DirFile).Trim()); } catch { /* niet ingesteld */ }
        foreach (var lib in SteamLibraries()) candidates.Add(Path.Combine(lib, "steamapps", "common", "Automobilista 2"));
        return candidates.FirstOrDefault(IsAms2);
    }

    public string SetAms2Dir(string dir)
    {
        if (!IsAms2(dir))
            throw new PaintBoothException("That folder does not look like an Automobilista 2 install (no Pakfiles\\Vehicles and CustomLiveries\\Overrides).");
        Directory.CreateDirectory(PaintBoothPaths.Root);
        File.WriteAllText(PaintBoothPaths.DirFile, dir);
        return dir;
    }

    private static Dictionary<string, string> BffMap(string dir) =>
        Directory.GetFiles(Path.Combine(dir, "Pakfiles", "Vehicles")).Select(Path.GetFileName).Where(f => f != null)
            .GroupBy(f => f!.ToLowerInvariant()).ToDictionary(g => g.Key, g => g.First()!);

    private static (string Base, string File)? ArchiveFor(Dictionary<string, string> bffs, string id)
    {
        foreach (var b in new[] { id, Aliases.GetValueOrDefault(id) })
            if (b != null && bffs.TryGetValue(b + ".bff", out var file)) return (b, file);
        return null;
    }

    private static string Pretty(string id) =>
        string.Join(' ', id.Split('_').Select(w => w.Length <= 3 && w.Any(char.IsDigit) ? w.ToUpperInvariant() : char.ToUpperInvariant(w[0]) + w[1..]));

    /// <summary>Elke map in CustomLiveries\Overrides is een auto met eigen liveries; hij moet ook een .bff hebben.</summary>
    public List<CarEntry> ListCars(string dir)
    {
        var overrides = Path.Combine(dir, "Vehicles", "Textures", "CustomLiveries", "Overrides");
        var bffs = BffMap(dir);
        return Directory.GetDirectories(overrides).Select(Path.GetFileName)
            .Where(n => !string.IsNullOrEmpty(n) && n![0] != '.')
            .Select(n =>
            {
                var id = n!.ToLowerInvariant();
                return new CarEntry(id, Pretty(id), n, ArchiveFor(bffs, id) != null);
            })
            .OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    // ---- een auto bouwen ----
    private static List<(int I, string Name, string Base)> ChooseMebEntries(Ams2Pak pak)
    {
        var all = pak.Find(new Regex(@"\.meb$", RegexOptions.IgnoreCase))
            .Select(i => (I: i, Name: pak.Names[i], Base: pak.Names[i].Split('/').Last())).ToList();
        var lodA = all.Where(e => Regex.IsMatch(e.Base, @"lod_?a\.meb$", RegexOptions.IgnoreCase)).ToList();
        var pool = lodA.Count > 0 ? lodA : all.Where(e => !Regex.IsMatch(e.Base, @"lod_?[b-z]\.meb$", RegexOptions.IgnoreCase)).ToList();
        return pool.Where(e => !SkipPart.IsMatch(e.Base)).ToList();
    }

    /// <summary>Breedte en hoogte van de grootste texture in &lt;auto&gt;_Livery.bff: dat is de body-livery.</summary>
    private static (int W, int H, string Source)? LiveryTextureSize(string dir, string baseName)
    {
        var file = Directory.GetFiles(Path.Combine(dir, "Pakfiles", "Vehicles"))
            .FirstOrDefault(f => Path.GetFileName(f).Equals($"{baseName}_livery.bff", StringComparison.OrdinalIgnoreCase));
        if (file == null) return null;
        try
        {
            using var pak = new Ams2Pak(file);
            var dds = pak.Find(new Regex(@"\.dds$", RegexOptions.IgnoreCase)).OrderByDescending(i => pak.Entries[i].Size).ToList();
            if (dds.Count == 0) return null;
            var buf = pak.Read(dds[0]);
            if (Encoding.Latin1.GetString(buf, 0, 4) != "DDS ") return null;
            return ((int)BitConverter.ToUInt32(buf, 16), (int)BitConverter.ToUInt32(buf, 12), pak.Names[dds[0]]);
        }
        catch (Exception ex) when (ex is not PaintBoothException || ((PaintBoothException)ex).Code != "KEYS_MISSING") { return null; }
    }

    private static string BaseFileName(string p) => p.Replace('\\', '/').Split('/').Last().ToLowerInvariant();

    /// <summary>Het .rcf van de auto: basisliveries (finishes), welke textureslots te overschrijven zijn en de livery-slots van het spel.</summary>
    private static (List<string> Base, JsonObject Slots, JsonArray LiverySlots, string? OverridesFile, int ReplaceTags) ParseRcfText(string text)
    {
        var baseLiveries = Regex.Matches(text, @"<BASELIVERY\b[^>]*?\bNAME\s*=\s*""([^""]+)""", RegexOptions.IgnoreCase)
            .Select(m => m.Groups[1].Value).Distinct().ToList();
        var slots = new JsonObject();
        int replaceTags = 0;
        foreach (Match tag in Regex.Matches(text, @"<REPLACE\b[^>]*>", RegexOptions.IgnoreCase))
        {
            replaceTags++;
            var tex = Regex.Match(tag.Value, @"(?<![A-Za-z])TEXTURE\s*=\s*""([^""]*)""", RegexOptions.IgnoreCase);
            var name = Regex.Match(tag.Value, @"(?<![A-Za-z])NAME\s*=\s*""([^""]*)""", RegexOptions.IgnoreCase);
            if (tex.Success && name.Success && !slots.ContainsKey(name.Groups[1].Value.ToUpperInvariant()))
                slots[name.Groups[1].Value.ToUpperInvariant()] = new JsonObject { ["texture"] = tex.Groups[1].Value.Replace('\\', '/').ToLowerInvariant() };
        }

        // Bij welke finish (BASELIVERY) hoort elk generiek verfmateriaal? bijvoorbeeld livery_matte_black.mtx -> Matte
        var materialToFinish = new Dictionary<string, string>();
        foreach (Match b in Regex.Matches(text, @"<BASELIVERY\b[^>]*?\bNAME\s*=\s*""([^""]+)""[^>]*>([\s\S]*?)</BASELIVERY>", RegexOptions.IgnoreCase))
            foreach (Match m in Regex.Matches(b.Groups[2].Value, @"NEWMATERIAL\s*=\s*""([^""]+)""", RegexOptions.IgnoreCase))
                materialToFinish.TryAdd(BaseFileName(m.Groups[1].Value), b.Groups[1].Value);

        // De livery-slots die het spel kent. Een eigen livery kan er alleen één VERVANGEN.
        var names = new Dictionary<string, string>();
        var nameBlock = Regex.Match(text, @"<NAMES\s+INPUT\s*=\s*""LIVERY""\s*>([\s\S]*?)</NAMES>", RegexOptions.IgnoreCase);
        if (nameBlock.Success)
            foreach (Match m in Regex.Matches(nameBlock.Groups[1].Value, @"<NAME\b[^>]*?\bLIVERY\s*=\s*""(\d+)""[^>]*?\bNAME\s*=\s*""([^""]*)""", RegexOptions.IgnoreCase))
                names[m.Groups[1].Value] = m.Groups[2].Value;
        var defaultFinish = new Dictionary<string, string>();
        var slotBody = new Dictionary<string, string>();
        var bannerTo = new Dictionary<string, string>();
        var bannerTex = slots["BANNER"]?["texture"]?.GetValue<string>();
        foreach (Match c in Regex.Matches(text, @"<CONDITION\s+LIVERY\s*=\s*""(\d+)""\s*>([\s\S]*?)</CONDITION>", RegexOptions.IgnoreCase))
        {
            var finish = "Default";
            foreach (Match m in Regex.Matches(c.Groups[2].Value, @"NEWMATERIAL\s*=\s*""([^""]+)""", RegexOptions.IgnoreCase))
                if (materialToFinish.TryGetValue(BaseFileName(m.Groups[1].Value), out var f)) { finish = f; break; }
            defaultFinish[c.Groups[1].Value] = finish;
            foreach (Match rp in Regex.Matches(c.Groups[2].Value, @"<REPLACE\b[^>]*>", RegexOptions.IgnoreCase))
            {
                var from = Regex.Match(rp.Value, @"(?<![A-Za-z])TEXTURE\s*=\s*""([^""]*)""", RegexOptions.IgnoreCase);
                var to = Regex.Match(rp.Value, @"NEWTEXTURE\s*=\s*""([^""]*)""", RegexOptions.IgnoreCase);
                if (from.Success && to.Success && Regex.IsMatch(from.Groups[1].Value, @"common_paint\.dds$", RegexOptions.IgnoreCase))
                    slotBody[c.Groups[1].Value] = to.Groups[1].Value.Replace('\\', '/').ToLowerInvariant();
                if (from.Success && to.Success && bannerTex != null && from.Groups[1].Value.Replace('\\', '/').ToLowerInvariant() == bannerTex)
                {
                    var nt = to.Groups[1].Value.Replace('\\', '/').ToLowerInvariant();
                    if (nt != bannerTex) bannerTo[c.Groups[1].Value] = nt;
                }
            }
        }
        var ids = names.Keys.Concat(defaultFinish.Keys).Distinct().Select(int.Parse).OrderBy(i => i).ToList();
        var liverySlots = new JsonArray();
        foreach (var id in ids)
        {
            var k = id.ToString();
            liverySlots.Add(new JsonObject
            {
                ["id"] = id,
                ["name"] = names.GetValueOrDefault(k) is { Length: > 0 } nm ? nm : $"Livery {id}",
                ["finish"] = defaultFinish.GetValueOrDefault(k) ?? "Default",
                ["texture"] = slotBody.TryGetValue(k, out var tx) ? tx : null,
                ["bannerLocked"] = bannerTo.ContainsKey(k),
            });
        }
        var ov = Regex.Match(text, @"USEROVERRIDESFILE\s+VALUE\s*=\s*""([^""]+)""", RegexOptions.IgnoreCase);
        return (baseLiveries, slots, liverySlots, ov.Success ? ov.Groups[1].Value : null, replaceTags);
    }

    private static JsonObject ReadRcf(Ams2Pak pak)
    {
        var tried = new JsonArray();
        List<string> bestBase = new();
        JsonObject bestSlots = new();
        JsonArray bestLivery = new();
        string? bestOverrides = null;
        foreach (var i in pak.Find(new Regex(@"\.rcf$", RegexOptions.IgnoreCase)))
        {
            string text;
            try { text = Encoding.Latin1.GetString(pak.Read(i)); }
            catch (Exception ex) { tried.Add($"{pak.Names[i]}: {ex.Message}"); continue; }
            var r = ParseRcfText(text);
            tried.Add($"{pak.Names[i]}: {text.Length} chars, {r.ReplaceTags} REPLACE tags, {r.Slots.Count} slots, {r.Base.Count} base liveries, {r.LiverySlots.Count} livery slots");
            if (r.Slots.Count > bestSlots.Count || (bestBase.Count == 0 && r.Base.Count > 0))
                (bestBase, bestSlots, bestLivery, bestOverrides) = (r.Base, r.Slots, r.LiverySlots, r.OverridesFile);
        }
        var result = new JsonObject
        {
            ["baseLiveries"] = new JsonArray(bestBase.Select(b => (JsonNode?)JsonValue.Create(b)).ToArray()),
            ["slots"] = bestSlots,
            ["liverySlots"] = bestLivery,
            ["overridesFile"] = bestOverrides,
            ["rcfDebug"] = tried,
        };
        return result;
    }

    /// <summary>Welke livery-slots vervangt het eigen overrides-.xml van de gebruiker al? (leest alleen dat tekstbestand)</summary>
    public List<JsonObject> GetOverrides(string dir, string id)
    {
        var car = ListCars(dir).FirstOrDefault(c => c.Id == id);
        var result = new List<JsonObject>();
        if (car == null) return result;
        var folderPath = Path.Combine(dir, "Vehicles", "Textures", "CustomLiveries", "Overrides", car.Folder);
        var xmlPath = Path.Combine(folderPath, car.Folder + ".xml");
        if (!File.Exists(xmlPath))
        {
            var alt = Directory.Exists(folderPath)
                ? Directory.GetFiles(folderPath, "*.xml").FirstOrDefault(f => !Regex.IsMatch(Path.GetFileName(f), @"_dist\.xml$", RegexOptions.IgnoreCase))
                : null;
            if (alt == null) return result;
            xmlPath = alt;
        }
        var text = Regex.Replace(File.ReadAllText(xmlPath), "<!--[\\s\\S]*?-->", "");
        foreach (Match m in Regex.Matches(text, @"<LIVERY_OVERRIDE\b([^>]*)>", RegexOptions.IgnoreCase))
        {
            var idMatch = Regex.Match(m.Groups[1].Value, @"\bLIVERY\s*=\s*""(\d+)""", RegexOptions.IgnoreCase);
            if (!idMatch.Success) continue;
            string Attr(string a) => Regex.Match(m.Groups[1].Value, $@"\b{a}\s*=\s*""([^""]*)""", RegexOptions.IgnoreCase) is { Success: true } x ? x.Groups[1].Value : "";
            result.Add(new JsonObject { ["id"] = int.Parse(idMatch.Groups[1].Value), ["name"] = Attr("NAME"), ["base"] = Attr("BASELIVERY") });
        }
        return result;
    }

    /// <summary>Bouwt de auto bij het eerste gebruik en serveert hem daarna uit de cache tot het spelbestand verandert.</summary>
    public async Task<(string GlbPath, JsonObject Info)> BuildCarAsync(string dir, string id)
    {
        SemaphoreSlim gate;
        lock (_locks) { if (!_locks.TryGetValue(id, out gate!)) _locks[id] = gate = new SemaphoreSlim(1, 1); }
        await gate.WaitAsync();
        try { return await Task.Run(() => DoBuild(dir, id)); }
        finally { gate.Release(); }
    }

    private (string, JsonObject) DoBuild(string dir, string id)
    {
        var car = ListCars(dir).FirstOrDefault(c => c.Id == id)
            ?? throw new PaintBoothException($"Unknown car \"{id}\"", "UNKNOWN_CAR");
        if (!car.Available) throw new PaintBoothException($"{car.Name}: no model archive found in your install.", "NO_BFF");
        var archive = ArchiveFor(BffMap(dir), id)!.Value;
        var bffPath = Path.Combine(dir, "Pakfiles", "Vehicles", archive.File);
        var st = new FileInfo(bffPath);
        var sig = $"{CacheVersion}:{st.Length}:{new DateTimeOffset(st.LastWriteTimeUtc).ToUnixTimeMilliseconds()}";
        Directory.CreateDirectory(PaintBoothPaths.Cache);
        var glbPath = Path.Combine(PaintBoothPaths.Cache, id + ".glb");
        var infoPath = Path.Combine(PaintBoothPaths.Cache, id + ".json");
        try
        {
            if (File.Exists(glbPath) && JsonNode.Parse(File.ReadAllText(infoPath)) is JsonObject cached && cached["sig"]?.GetValue<string>() == sig)
                return (glbPath, cached);
        }
        catch { /* niet in de cache */ }

        using var pak = new Ams2Pak(bffPath);
        var parts = new List<(string Name, Meb Meb)>();
        var skipped = new JsonArray();
        foreach (var e in ChooseMebEntries(pak))
        {
            try { parts.Add((Regex.Replace(e.Base, @"\.meb$", "", RegexOptions.IgnoreCase), Ams2Meb.Parse(pak.Read(e.I), e.Base))); }
            catch (Exception ex) when (ex is not PaintBoothException { Code: "KEYS_MISSING" }) { skipped.Add($"{e.Base}: {ex.Message}"); }
        }
        if (parts.Count == 0) throw new PaintBoothException($"{car.Name}: could not read any mesh ({(skipped.Count > 0 ? skipped[0]!.ToString() : "no .meb files")})");
        int PaintCount(Meb m) => m.Groups.Where(g => g.Material.Contains("PAINT", StringComparison.OrdinalIgnoreCase)).Sum(g => g.Faces.Length);
        var body = parts.Aggregate((a, b) => PaintCount(b.Meb) > PaintCount(a.Meb) ? b : a);
        if (PaintCount(body.Meb) == 0) throw new PaintBoothException($"{car.Name}: no livery (PAINT) surfaces found in the model");
        var uv = Ams2Meb.RankLiveryUVs(body.Meb).Take(4).ToList();
        if (uv.Count == 0) throw new PaintBoothException($"{car.Name}: could not identify the livery UV layout");

        var tex = LiveryTextureSize(dir, archive.Base);
        var info = new JsonObject
        {
            ["id"] = id, ["name"] = car.Name, ["folder"] = car.Folder, ["sig"] = sig,
            ["texW"] = tex?.W ?? 4096, ["texH"] = tex?.H ?? 4096, ["texFrom"] = tex?.Source ?? "default",
            ["uvSet"] = uv[0].Sidx,
            ["uvSets"] = new JsonArray(uv.Select(c => (JsonNode?)new JsonObject { ["sidx"] = c.Sidx, ["frac"] = c.Frac, ["area"] = c.Area }).ToArray()),
            ["parts"] = new JsonArray(parts.Select(p => (JsonNode?)JsonValue.Create(p.Name)).ToArray()),
            ["skipped"] = skipped,
        };
        foreach (var kv in ReadRcf(pak)) info[kv.Key] = kv.Value?.DeepClone();
        File.WriteAllBytes(glbPath, Ams2Meb.BuildGlb(parts, uv.Select(c => c.Sidx).ToList()));
        File.WriteAllText(infoPath, info.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        return (glbPath, info);
    }

    private string? ArchivePath(string dir, string id)
    {
        var a = ArchiveFor(BffMap(dir), id);
        return a == null ? null : Path.Combine(dir, "Pakfiles", "Vehicles", a.Value.File);
    }

    private static byte[]? FindTexture(IEnumerable<string?> candidates, string want)
    {
        foreach (var file in candidates.Where(f => f != null && File.Exists(f)))
        {
            using var pak = new Ams2Pak(file!);
            var i = Array.FindIndex(pak.Names, n => n.Equals(want, StringComparison.OrdinalIgnoreCase));
            if (i >= 0) return pak.Read(i);
        }
        return null;
    }

    /// <summary>De ruwe .dds van een standaardtextureslot (WHEELDIFF, TIREBLURDIFF ...), uit de spelbestanden gelezen.</summary>
    public async Task<byte[]> GetCarTextureAsync(string dir, string id, string slot)
    {
        var (_, info) = await BuildCarAsync(dir, id);
        var want = info["slots"]?[slot]?["texture"]?.GetValue<string>()
            ?? throw new PaintBoothException($"This car has no {slot} slot.", "NO_SLOT");
        var cachePath = Path.Combine(PaintBoothPaths.Cache, $"{id}_{slot}.dds");
        if (File.Exists(cachePath)) return File.ReadAllBytes(cachePath);
        var main = ArchivePath(dir, id);
        var buf = FindTexture([main, main == null ? null : Regex.Replace(main, @"\.bff$", "_Livery.bff", RegexOptions.IgnoreCase),
            Path.Combine(dir, "Pakfiles", "CommonVehicleTextures.bff")], want)
            ?? throw new PaintBoothException($"Default texture for {slot} ({want}) was not found in the game files.", "NO_TEXTURE");
        File.WriteAllBytes(cachePath, buf);
        return buf;
    }

    /// <summary>De eigen body-texture van het spel voor één livery-slot (de standaardlivery), om mee te beginnen.</summary>
    public async Task<byte[]> GetSlotTextureAsync(string dir, string id, string slotId)
    {
        var (_, info) = await BuildCarAsync(dir, id);
        var slot = (info["liverySlots"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(s => s["id"]?.ToString() == slotId);
        var want = slot?["texture"]?.GetValue<string>();
        if (slot == null || want == null) throw new PaintBoothException($"Slot {slotId} has no default livery texture.", "NO_SLOT");
        var cachePath = Path.Combine(PaintBoothPaths.Cache, $"{id}_livery{slotId}.dds");
        if (File.Exists(cachePath)) return File.ReadAllBytes(cachePath);
        var main = ArchivePath(dir, id);
        var buf = FindTexture([main == null ? null : Regex.Replace(main, @"\.bff$", "_Livery.bff", RegexOptions.IgnoreCase), main,
            Path.Combine(dir, "Pakfiles", "CommonVehicleTextures.bff")], want)
            ?? throw new PaintBoothException($"The default livery texture ({want}) was not found in the game files.", "NO_TEXTURE");
        File.WriteAllBytes(cachePath, buf);
        return buf;
    }

    // ---- een klaar gemaakte livery in de Overrides-map van het spel zetten (een browser mag daar niet schrijven) ----
    private static (int Start, int End)? OverrideBlockRange(string xml, int id)
    {
        var comments = Regex.Matches(xml, "<!--[\\s\\S]*?-->").Select(m => (m.Index, End: m.Index + m.Length)).ToList();
        bool InComment(int i) => comments.Any(c => i >= c.Index && i < c.End);
        foreach (Match m in Regex.Matches(xml, @"<LIVERY_OVERRIDE\b[^>]*\bLIVERY\s*=\s*""(\d+)""[^>]*>[\s\S]*?</LIVERY_OVERRIDE>", RegexOptions.IgnoreCase))
            if (!InComment(m.Index) && int.Parse(m.Groups[1].Value) == id) return (m.Index, m.Index + m.Length);
        return null;
    }

    public sealed record InstallFile(string Name, string B64);
    public sealed record InstallRequest(string Slug, JsonElement LiveryId, string Block, List<InstallFile> Files);

    /// <summary>
    /// Schrijft de .dds-bestanden naar Overrides\&lt;auto&gt;\&lt;slug&gt;\ en zet (of vervangt) het LIVERY_OVERRIDE-blok voor dat slot in het
    /// .xml van de auto (het vorige .xml blijft staan als &lt;naam&gt;.bak-liverypaint). Raakt alleen de Overrides-map van die auto.
    /// </summary>
    public JsonObject InstallLivery(string dir, string id, InstallRequest req)
    {
        var car = ListCars(dir).FirstOrDefault(c => c.Id == id)
            ?? throw new PaintBoothException($"Unknown car \"{id}\"", "UNKNOWN_CAR");
        var liveryText = req.LiveryId.ValueKind == JsonValueKind.Number ? req.LiveryId.GetInt64().ToString() : req.LiveryId.ToString();
        if (!Regex.IsMatch(req.Slug ?? "", "^[a-z0-9_]{1,60}$")) throw new PaintBoothException("Invalid livery folder name.");
        if (!Regex.IsMatch(liveryText, "^[0-9]{1,4}$")) throw new PaintBoothException("Invalid livery ID.");
        int liveryId = int.Parse(liveryText);
        var carDir = Path.Combine(dir, "Vehicles", "Textures", "CustomLiveries", "Overrides", car.Folder);
        var slugDir = Path.Combine(carDir, req.Slug!);
        Directory.CreateDirectory(slugDir);
        var written = new List<string>();
        foreach (var f in req.Files)
        {
            if (!Regex.IsMatch(f.Name ?? "", @"^[A-Za-z0-9_.-]{1,80}\.dds$")) throw new PaintBoothException($"Refusing odd file name: {f.Name}");
            var target = Path.Combine(slugDir, f.Name!);
            File.WriteAllBytes(target, Convert.FromBase64String(f.B64));
            written.Add(target);
        }
        var xmlName = $"{car.Folder}.xml";
        try
        {
            if (JsonNode.Parse(File.ReadAllText(Path.Combine(PaintBoothPaths.Cache, id + ".json")))?["overridesFile"]?.GetValue<string>() is { Length: > 0 } of)
                xmlName = of.Split('\\').Last();
        }
        catch { /* niet in de cache: de standaardnaam */ }
        if (xmlName.Contains('/') || xmlName.Contains("..")) xmlName = $"{car.Folder}.xml";
        var xmlPath = Path.Combine(carDir, xmlName);
        string message;
        if (!File.Exists(xmlPath))
        {
            File.WriteAllText(xmlPath, $"<?xml version=\"1.0\" encoding=\"utf-8\" ?>\n<USER_OVERRIDES>\n\n  {req.Block}\n\n</USER_OVERRIDES>\n");
            message = $"Created {xmlName}.";
        }
        else
        {
            var existing = File.ReadAllText(xmlPath);
            var range = OverrideBlockRange(existing, liveryId);
            if (range == null && !existing.Contains("</USER_OVERRIDES>")) throw new PaintBoothException($"{xmlName} has no </USER_OVERRIDES> tag; not touching it.");
            File.WriteAllText(xmlPath + ".bak-liverypaint", existing);
            var merged = range is { } r
                ? existing[..r.Start] + req.Block + existing[r.End..]
                : existing.Replace("</USER_OVERRIDES>", $"  {req.Block}\n\n</USER_OVERRIDES>");
            File.WriteAllText(xmlPath, merged);
            message = (range != null ? $"Replaced your earlier livery for slot {liveryId} in {xmlName}" : $"Added slot {liveryId} to {xmlName}")
                + $" (backup: {xmlName}.bak-liverypaint).";
        }
        return new JsonObject
        {
            ["message"] = message, ["folder"] = slugDir,
            ["files"] = new JsonArray(written.Select(p => (JsonNode?)JsonValue.Create(Path.GetFileName(p))).ToArray()),
            ["xml"] = xmlName,
        };
    }
}
