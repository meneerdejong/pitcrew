using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PitCrewSharp.Services.Integrations.BeamNG;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services.PaintBooth;

/// <summary>
/// BeamNG.drive: leest de auto's uit <c>content\vehicles\&lt;auto&gt;.zip</c> (gewone Collada-modellen, geen versleuteling) en
/// schrijft een skin als een echte mod-zip in <c>%LocalAppData%\BeamNG.drive\&lt;versie&gt;\mods\paintbooth_&lt;auto&gt;_&lt;naam&gt;.zip</c>
/// (intern dezelfde structuur als het spel: <c>vehicles\&lt;auto&gt;\...</c>): een jbeam-onderdeel (slotType paint_design)
/// in de automap, en in een submap een materiaal "&lt;materiaal&gt;.skin.&lt;naam&gt;" en de texture.
/// Eerder schreven we een "unpacked mod" (losse mappen onder mods\unpacked\...): dat is GEEN officieel gedocumenteerde vorm
/// (de BeamNG-documentatie noemt alleen "zet de .zip in mods\, niet uitpakken") en bleek in de praktijk niet betrouwbaar
/// door de spel-eigen Mods-lijst opgepikt te worden (de gebruiker zag de mod nergens in de Mods manager, ondanks dat de
/// bestanden wel op de juiste plek stonden). Een echte .zip is wel de gedocumenteerde, betrouwbare weg.
/// Aan de spelbestanden zelf verandert niets. Alles komt uit de eigen installatie van de gebruiker.
/// </summary>
public sealed class BngLibrary
{
    private const int CacheVersion = 3;

    private static readonly JsonDocumentOptions Lenient = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };

    // onderdelen die mechanisch zijn en niet meeschilderen in het 3D-voorbeeld
    private static readonly Regex SkipNode = new(
        @"strut|spring|arm_|_arm|lowerarm|upperarm|shock|subframe|swaybar|halfshaft|driveshaft|hub_|_hub|tierod|steeringbox|_diff|diff_|transfercase|fueltank|heatshield|radiator|radsupport|intercooler|exhaust|hinge|engine|gearbox|interior|seat|wheel|tire|rim|brake|caliper|disc|axle|suspension|rollcage|_lod|dash|steering|pedal|gauge",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex GlassMat = new("glass", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly Dictionary<string, SemaphoreSlim> _locks = new();

    private static string DirFile => Path.Combine(PaintBoothPaths.Root, "bng.dir.txt");
    private static string CacheDir => Path.Combine(PaintBoothPaths.Root, "bng");

    // ---- de installatie ----
    private static bool IsBng(string? d) => !string.IsNullOrEmpty(d) && Directory.Exists(Path.Combine(d, "content", "vehicles"));

    public string? FindBngDir()
    {
        var candidates = new List<string>();
        var env = Environment.GetEnvironmentVariable("BNG_DIR");
        if (!string.IsNullOrEmpty(env)) candidates.Add(env);
        try { candidates.Add(File.ReadAllText(DirFile).Trim()); } catch { /* niet ingesteld */ }
        foreach (var lib in Ams2Library.SteamLibraryRoots()) candidates.Add(Path.Combine(lib, "steamapps", "common", "BeamNG.drive"));
        return candidates.FirstOrDefault(IsBng);
    }

    public string SetBngDir(string dir)
    {
        if (!IsBng(dir)) throw new PaintBoothException("That folder does not look like a BeamNG.drive install (no content\\vehicles).");
        Directory.CreateDirectory(PaintBoothPaths.Root);
        File.WriteAllText(DirFile, dir);
        return dir;
    }

    /// <summary>
    /// De actieve gebruikersmap van BeamNG (of BNG_USER_DIR). De nieuwere zelf-updatende launcher bewaart die onder
    /// <c>%LocalAppData%\BeamNG\BeamNG.drive\current</c> (met oudere versies ernaast in datum-mappen, en een eigen
    /// <c>BeamNG.drive.ini</c> een map hoger met de actieve "version"/"installPath") - "current" is altijd de map die het
    /// spel nu gebruikt, ongeacht welk versienummer. Een oudere BeamNG-installatie (zonder die launcher) gebruikt nog
    /// <c>%LocalAppData%\BeamNG.drive\&lt;versie&gt;</c> rechtstreeks; die vorm blijft als terugval bestaan.
    /// Eerder keek dit alleen naar de oude vorm - op een PC met de nieuwe launcher (zoals hier: v0.39.4.0) bestond die oude
    /// map nog wel (van een eerdere, allang niet meer actieve installatie) maar het spel las hem niet meer: alles wat we
    /// daar schreven kwam nergens aan, ook al zag het er intern volledig correct uit.
    /// </summary>
    public static string? UserDir()
    {
        return BeamNGIntegration.FindUserFolders().FirstOrDefault();
    }

    // ---- skins van de auto ----
    private sealed class SkinVariant
    {
        public string Material = "";       // basismateriaal, bv. etk800
        public string Skin = "";           // skinnaam, bv. carabinieri
        public JsonObject Json = new();
        public int Stage;                  // fase met de skin-texture
        public string TextureKey = "baseColorMap";
        public string? TexturePath;
        public int UseUv;
        public bool Palette;
    }

    private static List<SkinVariant> ReadSkins(ZipArchive zip)
    {
        var list = new List<SkinVariant>();
        foreach (var e in zip.Entries.Where(e => e.FullName.EndsWith(".materials.json", StringComparison.OrdinalIgnoreCase)))
        {
            JsonNode? root;
            try { using var s = e.Open(); using var r = new StreamReader(s); root = JsonNode.Parse(r.ReadToEnd(), null, Lenient); }
            catch { continue; }
            if (root is not JsonObject obj) continue;
            foreach (var kv in obj)
            {
                var m = Regex.Match(kv.Key, @"^(.+?)\.skin\.(.+)$");
                if (!m.Success || kv.Value is not JsonObject mat) continue;
                var v = new SkinVariant { Material = m.Groups[1].Value, Skin = m.Groups[2].Value, Json = mat };
                if (mat["Stages"] is JsonArray stages)
                    for (int si = 0; si < stages.Count; si++)
                    {
                        if (stages[si] is not JsonObject st) continue;
                        foreach (var key in new[] { "baseColorMap", "colorMap", "diffuseMap" })
                        {
                            var p = (string?)st[key];
                            if (p == null || !Regex.IsMatch(p, "skin|_livery|_design", RegexOptions.IgnoreCase) || Regex.IsMatch(p, "palette", RegexOptions.IgnoreCase)) continue;
                            v.Stage = si; v.TextureKey = key; v.TexturePath = p;
                            v.UseUv = (int?)st[key + "UseUV"] ?? (int?)st["diffuseMapUseUV"] ?? (int?)st["baseColorMapUseUV"] ?? (int?)st["colorMapUseUV"] ?? 0;
                            v.Palette = st["colorPaletteMap"] != null;
                        }
                    }
                if (v.TexturePath != null) list.Add(v);
            }
        }
        return list;
    }

    // ---- de auto's ----

    private static string CarName(ZipArchive zip, string id)
    {
        try
        {
            var e = zip.GetEntry($"vehicles/{id}/info.json");
            if (e != null)
            {
                using var s = e.Open(); using var r = new StreamReader(s);
                var j = JsonNode.Parse(r.ReadToEnd(), null, Lenient);
                var name = (string?)j?["Name"]; var brand = (string?)j?["Brand"];
                // vertaalsleutels ("vehiclesData.etk800.Name") zijn geen naam: dan de map-naam
                if (!string.IsNullOrWhiteSpace(name) && !name!.Contains("vehiclesData", StringComparison.OrdinalIgnoreCase) && !name.EndsWith(".Name", StringComparison.Ordinal))
                    return string.IsNullOrWhiteSpace(brand) || brand!.Contains('.') || name.StartsWith(brand, StringComparison.OrdinalIgnoreCase) ? name : $"{brand} {name}";
                if (!string.IsNullOrWhiteSpace(brand) && !brand!.Contains('.')) return $"{brand} {id}";
            }
        }
        catch { /* geen info */ }
        return id;
    }

    public List<CarEntry> ListCars(string dir)
    {
        var cacheFile = Path.Combine(CacheDir, "list.json");
        var files = Directory.GetFiles(Path.Combine(dir, "content", "vehicles"), "*.zip").Where(f => !Path.GetFileName(f).Equals("common.zip", StringComparison.OrdinalIgnoreCase)).OrderBy(f => f).ToArray();
        var sig = $"{CacheVersion}|" + string.Join(",", files.Select(f => Path.GetFileName(f) + ":" + new FileInfo(f).Length));
        try
        {
            var cached = JsonNode.Parse(File.ReadAllText(cacheFile))!.AsObject();
            if ((string?)cached["sig"] == sig)
                return cached["cars"]!.AsArray().Select(c => new CarEntry((string)c!["id"]!, (string)c["name"]!, (string)c["folder"]!, (bool)c["available"]!)).ToList();
        }
        catch { /* geen of stuk cachebestand */ }

        var list = new List<CarEntry>();
        foreach (var f in files)
        {
            var id = Path.GetFileNameWithoutExtension(f);
            try
            {
                using var zip = ZipFile.OpenRead(f);
                if (!zip.Entries.Any(e => e.FullName.EndsWith(".dae", StringComparison.OrdinalIgnoreCase))) continue;
                if (ReadSkins(zip).Count == 0) continue;                       // alleen wat een eigen skin kan krijgen
                list.Add(new CarEntry(id.ToLowerInvariant(), CarName(zip, id), id, true));
            }
            catch (InvalidDataException) { /* stuk archief: overslaan */ }
        }
        list = list.OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        try
        {
            Directory.CreateDirectory(CacheDir);
            var node = new JsonObject { ["sig"] = sig, ["cars"] = new JsonArray(list.Select(c => (JsonNode?)new JsonObject { ["id"] = c.Id, ["name"] = c.Name, ["folder"] = c.Folder, ["available"] = c.Available }).ToArray()) };
            File.WriteAllText(cacheFile, node.ToJsonString());
        }
        catch { /* cache is een extra */ }
        return list;
    }

    private static void CheckId(string id)
    {
        if (string.IsNullOrEmpty(id) || id.Contains("..", StringComparison.Ordinal) || !Regex.IsMatch(id, @"\A[a-z0-9_.-]+\z")) throw new PaintBoothException($"Unknown car \"{id}\"", "UNKNOWN_CAR");
    }

    private static string RealZip(string dir, string id)
    {
        CheckId(id);
        var f = Directory.GetFiles(Path.Combine(dir, "content", "vehicles"), "*.zip").FirstOrDefault(x => Path.GetFileNameWithoutExtension(x).Equals(id, StringComparison.OrdinalIgnoreCase));
        return f ?? throw new PaintBoothException($"Unknown car \"{id}\"", "UNKNOWN_CAR");
    }

    // ---- een auto bouwen ----
    private sealed record Part(DaeInstance Inst, DaeGeometry Geo, DaePrim Prim, string MatName, string NodeName, int Tris, double[] Min, double[] Max);

    public async Task<(string GlbPath, JsonObject Info)> BuildCarAsync(string dir, string id, string? material, CancellationToken token = default)
    {
        var zipPath = RealZip(dir, id);
        var fi = new FileInfo(zipPath);
        var sig = $"{CacheVersion}:{fi.Length}:{fi.LastWriteTimeUtc.Ticks}";
        var key = material == null ? "auto" : Regex.Replace(material.ToLowerInvariant(), "[^a-z0-9]+", "_");
        var glbPath = Path.Combine(CacheDir, $"{id.ToLowerInvariant()}__{key}.glb");
        var infoPath = Path.ChangeExtension(glbPath, ".json");
        SemaphoreSlim gate;
        lock (_locks) { if (!_locks.TryGetValue(glbPath, out gate!)) _locks[glbPath] = gate = new SemaphoreSlim(1, 1); }
        await gate.WaitAsync(token);
        try
        {
            if (File.Exists(glbPath) && File.Exists(infoPath))
            {
                try { var c = JsonNode.Parse(File.ReadAllText(infoPath))!.AsObject(); if ((string?)c["sig"] == sig) return (glbPath, c); }
                catch { /* opnieuw bouwen */ }
            }
            return await Task.Run(() => Build(id, zipPath, material, sig, glbPath, infoPath), token);
        }
        finally { gate.Release(); }
    }

    private static (string Name, ZipArchiveEntry Entry) MainDae(ZipArchive zip, string id)
    {
        var daes = zip.Entries.Where(e => e.FullName.EndsWith(".dae", StringComparison.OrdinalIgnoreCase)).ToList();
        var exact = daes.FirstOrDefault(e => Path.GetFileName(e.FullName).Equals(id + ".dae", StringComparison.OrdinalIgnoreCase));
        var pick = exact ?? daes.OrderByDescending(e => e.Length).FirstOrDefault() ?? throw new PaintBoothException($"{id}: no model (.dae) in the car archive.", "NO_MODEL");
        return (pick.FullName, pick);
    }

    private (string, JsonObject) Build(string id, string zipPath, string? material, string sig, string glbPath, string infoPath)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        var skins = ReadSkins(zip);
        var (daeName, daeEntry) = MainDae(zip, id);
        DaeModel model;
        using (var s = daeEntry.Open()) model = DaeModel.Load(s);

        // welke DAE-instanties gebruiken welk materiaal
        var parts = new List<Part>();
        foreach (var inst in model.Instances)
        {
            if (!model.Geometries.TryGetValue(inst.Geometry, out var geo)) continue;
            foreach (var prim in geo.Prims)
            {
                var mid = inst.Bind.GetValueOrDefault(prim.Material) ?? prim.Material;
                var mname = model.Materials.GetValueOrDefault(mid) ?? mid;
                var (min, max) = Bounds(model, geo, prim, inst.World);
                parts.Add(new Part(inst, geo, prim, mname, inst.Node, prim.P.Length / prim.Stride / 3, min, max));
            }
        }

        // het materiaal dat geschilderd wordt: de skin-materialen van de auto, het grootste (in driehoeken) wint
        var skinMats = skins.Where(v => !v.Skin.Equals("dynamicTextures", StringComparison.OrdinalIgnoreCase)).Select(v => v.Material).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var candidates = skinMats.Select(m => (Name: m, Tris: parts.Where(p => p.MatName.Equals(m, StringComparison.OrdinalIgnoreCase) && !SkipNode.IsMatch(p.NodeName)).Sum(p => p.Tris)))
            .Where(c => c.Tris > 0).OrderByDescending(c => c.Tris).ToList();
        var chosen = material != null && candidates.Any(c => c.Name.Equals(material, StringComparison.OrdinalIgnoreCase))
            ? candidates.First(c => c.Name.Equals(material, StringComparison.OrdinalIgnoreCase)).Name
            : candidates.FirstOrDefault().Name;
        if (chosen == null) throw new PaintBoothException($"{id}: no paintable surface found in this car.", "NO_LIVERY_TEXTURE");

        var template = PickTemplate(skins, chosen) ?? throw new PaintBoothException($"{id}: no skin template for {chosen}.", "NO_TEMPLATE");
        var (tw, th, fmt) = TextureSize(zip, skins.Where(s => s.Material.Equals(chosen, StringComparison.OrdinalIgnoreCase)).ToList());

        // welke onderdelen komen in het 3D-voorbeeld: de geschilderde (zonder mechanica), plus glas; varianten die op elkaar liggen worden uitgedund
        var paint = Dedupe(parts.Where(p => p.MatName.Equals(chosen, StringComparison.OrdinalIgnoreCase) && !SkipNode.IsMatch(p.NodeName) && p.Tris >= 8).ToList());
        var glass = Dedupe(parts.Where(p => GlassMat.IsMatch(p.MatName) && !p.MatName.Contains("invisible", StringComparison.OrdinalIgnoreCase) && !SkipNode.IsMatch(p.NodeName) && p.Tris >= 8).ToList());
        var glb = new List<GlbPart>();
        int idx = 0;
        foreach (var (list, role) in new[] { (paint, "PAINT_"), (glass, "GLASS_") })
            foreach (var p in list)
            {
                var mesh = DaeModel.Flatten(p.Geo, p.Prim, p.Inst.World, template.UseUv, 1 - Math.Clamp(template.UseUv, 0, 1), p.NodeName, idx++);
                if (mesh == null || mesh.Index.Length < 3) continue;
                ToYUp(mesh, model.Up);
                for (int i = 0; i < mesh.Uv.Length / 2; i++) mesh.Uv[2 * i + 1] = 1f - mesh.Uv[2 * i + 1];   // Collada: v omhoog
                if (mesh.Uv2 != null) for (int i = 0; i < mesh.Uv2.Length / 2; i++) mesh.Uv2[2 * i + 1] = 1f - mesh.Uv2[2 * i + 1];
                glb.Add(new GlbPart(mesh, role + AcLibrary.Sanitize(p.MatName), role == "PAINT_"));
            }
        if (glb.Count(g => g.IsLivery) == 0) throw new PaintBoothException($"{id}: no paintable surface found in this car.", "NO_LIVERY_TEXTURE");
        Directory.CreateDirectory(CacheDir);
        File.WriteAllBytes(glbPath, AcGlb.Build(glb, flipZ: false, shiftV: false));

        var info = new JsonObject
        {
            ["game"] = "beamng", ["id"] = id, ["name"] = CarName(zip, id), ["folder"] = id, ["sig"] = sig,
            ["texW"] = tw, ["texH"] = th,
            // twee indelingen: de eerste is die van het officiele skin-materiaal, de tweede de andere (de gebruiker kan wisselen; de export volgt die keuze)
            ["uvSets"] = new JsonArray(new JsonObject { ["sidx"] = template.UseUv, ["frac"] = 1, ["area"] = 1 }, new JsonObject { ["sidx"] = 1 - Math.Clamp(template.UseUv, 0, 1), ["frac"] = 1, ["area"] = 1 }),
            ["texture"] = new JsonObject { ["name"] = chosen, ["w"] = tw, ["h"] = th, ["format"] = fmt },
            ["candidates"] = new JsonArray(candidates.Take(8).Select(c => (JsonNode?)new JsonObject { ["name"] = c.Name, ["tris"] = c.Tris }).ToArray()),
            ["skins"] = new JsonArray(skins.Where(s => s.Material.Equals(chosen, StringComparison.OrdinalIgnoreCase)).Select(s => s.Skin).Distinct().Select(s => (JsonNode?)JsonValue.Create(s)).ToArray()),
            ["baseLiveries"] = new JsonArray(), ["liverySlots"] = new JsonArray(),
            ["template"] = template.Skin, ["uvIndex"] = template.UseUv, ["dae"] = daeName,
            ["parts"] = new JsonArray(glb.Select(g => (JsonNode?)JsonValue.Create(g.Mesh.Path)).Distinct().Take(60).ToArray()),
        };
        File.WriteAllText(infoPath, info.ToJsonString());
        return (glbPath, info);
    }

    /// <summary>De skin waarvan we de materiaalinstellingen overnemen: liefst een volledige livery zonder kleurenpalet.</summary>
    private static SkinVariant? PickTemplate(List<SkinVariant> skins, string material)
    {
        var mine = skins.Where(s => s.Material.Equals(material, StringComparison.OrdinalIgnoreCase) && !s.Skin.Equals("dynamicTextures", StringComparison.OrdinalIgnoreCase)).ToList();
        return mine.Where(s => !s.Palette).OrderBy(s => s.Stage == 1 ? 0 : 1).ThenBy(s => s.Skin).FirstOrDefault() ?? mine.OrderBy(s => s.Skin).FirstOrDefault();
    }

    private static (int W, int H, string Format) TextureSize(ZipArchive zip, List<SkinVariant> variants)
    {
        foreach (var v in variants)
        {
            var p = (v.TexturePath ?? "").TrimStart('/').Replace('\\', '/');
            foreach (var cand in new[] { p, Path.ChangeExtension(p, ".dds"), Path.ChangeExtension(p, ".DDS") })
            {
                var e = zip.Entries.FirstOrDefault(x => x.FullName.Equals(cand, StringComparison.OrdinalIgnoreCase));
                if (e == null) continue;
                try
                {
                    using var s = e.Open(); var h = new byte[128];
                    if (s.Read(h, 0, 128) == 128 && h[0] == 'D' && h[1] == 'D' && h[2] == 'S')
                        return (BitConverter.ToInt32(h, 16), BitConverter.ToInt32(h, 12), Encoding.ASCII.GetString(h, 84, 4).Trim('\0'));
                }
                catch (IOException) { /* volgende */ }
            }
        }
        return (4096, 2048, "?");
    }

    private static (double[] Min, double[] Max) Bounds(DaeModel model, DaeGeometry geo, DaePrim prim, double[] w)
    {
        var min = new[] { double.MaxValue, double.MaxValue, double.MaxValue }; var max = new[] { double.MinValue, double.MinValue, double.MinValue };
        var pos = prim.Inputs.FirstOrDefault(i => i.Semantic == "VERTEX");
        if (pos == null || !geo.VertexPosition.TryGetValue(pos.Source, out var sid) || !geo.Sources.TryGetValue(sid, out var src)) return (min, max);
        var seen = new HashSet<int>();
        for (int c = 0; c < prim.P.Length / prim.Stride; c++)
        {
            int pi = prim.P[c * prim.Stride + pos.Offset];
            if (!seen.Add(pi)) continue;
            double x = src.Data[pi * src.Stride], y = src.Data[pi * src.Stride + 1], z = src.Data[pi * src.Stride + 2];
            var p = new[] { w[0] * x + w[1] * y + w[2] * z + w[3], w[4] * x + w[5] * y + w[6] * z + w[7], w[8] * x + w[9] * y + w[10] * z + w[11] };
            for (int k = 0; k < 3; k++) { min[k] = Math.Min(min[k], p[k]); max[k] = Math.Max(max[k], p[k]); }
        }
        return (min, max);
    }

    /// <summary>Een BeamNG-model bevat alle varianten (sedan en wagon, verschillende bumpers ...). Van onderdelen die op elkaar liggen blijft de eenvoudigste (kortste naam) over.</summary>
    private static List<Part> Dedupe(List<Part> parts)
    {
        var kept = new List<Part>();
        foreach (var p in parts.OrderBy(p => p.NodeName.Length).ThenBy(p => p.NodeName, StringComparer.Ordinal))
        {
            if (kept.Any(k => Iou(k, p) >= 0.8)) continue;
            kept.Add(p);
        }
        return kept;
    }

    private static double Iou(Part a, Part b)
    {
        double inter = 1, va = 1, vb = 1;
        for (int k = 0; k < 3; k++)
        {
            var ea = Math.Max(a.Max[k] - a.Min[k], 0.02); var eb = Math.Max(b.Max[k] - b.Min[k], 0.02);   // een vlak heeft toch wat dikte
            inter *= Math.Max(0, Math.Min(a.Min[k] + ea, b.Min[k] + eb) - Math.Max(a.Min[k], b.Min[k]));
            va *= ea; vb *= eb;
        }
        var union = va + vb - inter;
        return union <= 0 ? 0 : inter / union;
    }

    /// <summary>BeamNG: Z omhoog, neus op -y, links +x. glTF: Y omhoog, neus op -z, rechts +x: (x, y, z) wordt (-x, z, y), een gewone draaiing.</summary>
    private static void ToYUp(Kn5Mesh m, string up)
    {
        if (!up.StartsWith("Z", StringComparison.OrdinalIgnoreCase)) return;
        for (int i = 0; i < m.Position.Length; i += 3)
        {
            float x = m.Position[i], y = m.Position[i + 1], z = m.Position[i + 2];
            m.Position[i] = -x; m.Position[i + 1] = z; m.Position[i + 2] = y;
            float nx = m.Normal[i], ny = m.Normal[i + 1], nz = m.Normal[i + 2];
            m.Normal[i] = -nx; m.Normal[i + 1] = nz; m.Normal[i + 2] = ny;
        }
    }

    // ---- een skin installeren ----
    public sealed class InstallRequest
    {
        public string Skin { get; set; } = "";
        public string? SkinName { get; set; }
        public string? Material { get; set; }
        public int? UvSet { get; set; }
        public List<InstallFile> Files { get; set; } = [];
    }
    public sealed class InstallFile { public string Name { get; set; } = ""; public string B64 { get; set; } = ""; }

    private static readonly object InstallLock = new();
#if DEBUG
    private static Action<string>? InstallTestHook = null;
    private static void InstallCheckpoint(string point) => InstallTestHook?.Invoke(point);
#else
    private static void InstallCheckpoint(string point) { }
#endif

    public JsonObject InstallSkin(string dir, string id, InstallRequest req)
    {
        lock (InstallLock) return InstallSkinLocked(dir, id, req);
    }

    private JsonObject InstallSkinLocked(string dir, string id, InstallRequest req)
    {
        var zipPath = RealZip(dir, id);
        if (req == null || req.Skin == null || !Regex.IsMatch(req.Skin, @"\A[a-z0-9_]{1,40}\z")) throw new PaintBoothException("Invalid skin name.", "BAD_REQUEST");
        var user = UserDir() ?? throw new PaintBoothException("The BeamNG.drive user folder was not found (start the game once).", "NO_USER_DIR");
        if (req.Files == null || req.Files.Count != 1 || req.Files[0] == null || req.Files[0].Name == null || !Regex.IsMatch(req.Files[0].Name, @"\A[A-Za-z0-9_. -]{1,80}\.dds\z") || req.Files[0].Name.Contains("..", StringComparison.Ordinal)) throw new PaintBoothException("Expected one .dds file.", "BAD_REQUEST");
        byte[] texture;
        try { texture = Convert.FromBase64String(req.Files[0].B64); }
        catch (Exception error) when (error is FormatException or ArgumentNullException)
        { throw new PaintBoothException(L.Get("ui.paintbooth.bng_invalid_data"), "BAD_REQUEST"); }

        using var zip = ZipFile.OpenRead(zipPath);
        var skins = ReadSkins(zip);
        var mat = req.Material != null && skins.Any(s => s.Material.Equals(req.Material, StringComparison.OrdinalIgnoreCase)) ? req.Material : null;
        if (mat == null) mat = skins.Where(s => !s.Skin.Equals("dynamicTextures", StringComparison.OrdinalIgnoreCase)).Select(s => s.Material).FirstOrDefault() ?? throw new PaintBoothException("No skin template.", "NO_TEMPLATE");
        var template = PickTemplate(skins, mat) ?? throw new PaintBoothException("No skin template.", "NO_TEMPLATE");

        var modName = $"paintbooth_{id}_{req.Skin}";
        var modsDir = Path.Combine(user, "mods");
        Directory.CreateDirectory(modsDir);
        var zipTarget = Path.Combine(modsDir, modName + ".zip");
        RefuseLink(zipTarget);
        bool replaced = File.Exists(zipTarget);
        if (Directory.Exists(zipTarget) || replaced && !IsOurExport(zipTarget, id, req.Skin))
            throw new PaintBoothException(L.Get("ui.paintbooth.bng_collision"), "EXISTS");

        var texFile = $"{id}_skin_{req.Skin}.color.dds";
        var texPath = $"vehicles/{id}/paintbooth_{req.Skin}/{texFile}";

        // materiaal: de instellingen van een officiele skin, met onze texture
        var m = (JsonObject)JsonNode.Parse(template.Json.ToJsonString())!;
        var skinMat = $"{mat}.skin.{req.Skin}";
        m["name"] = skinMat; m["mapTo"] = skinMat;
        if (m["Stages"] is JsonArray stages && template.Stage < stages.Count && stages[template.Stage] is JsonObject st)
        {
            st[template.TextureKey] = texPath;
            if (req.UvSet is 0 or 1) st[st.ContainsKey("diffuseMapUseUV") ? "diffuseMapUseUV" : template.TextureKey + "UseUV"] = req.UvSet;
            st.Remove("colorPaletteMap"); st.Remove("colorPaletteMapUseUV"); st.Remove("instanceDiffuse");
        }
        var materials = new JsonObject { [skinMat] = m };
        var opts = new JsonSerializerOptions { WriteIndented = true };

        var display = string.IsNullOrWhiteSpace(req.SkinName) ? req.Skin : req.SkinName!.Replace("\"", "'");
        var jbeam = new JsonObject
        {
            [$"{id}_skin_{req.Skin}"] = new JsonObject
            {
                ["information"] = new JsonObject { ["authors"] = "PaintBooth", ["name"] = display, ["value"] = 0 },
                // skinName (zoals de auto's die het spel zelf meelevert) en globalSkin (zoals de officiele handleiding voor mods
                // voorschrijft) allebei zetten: onbekende velden worden genegeerd, en zo werkt het via beide paden.
                ["slotType"] = "paint_design", ["skinName"] = req.Skin, ["globalSkin"] = req.Skin,
            },
        };

        // Een echte .zip direct in mods\ (nooit uitpakken): dit is de enige vorm die de BeamNG-documentatie zelf noemt
        // ("place the ZIP file directly into the mods folder. Do not extract."). Een eerdere versie schreef een "unpacked
        // mod" (losse mappen onder mods\unpacked\...); dat werkte niet betrouwbaar - de mod verscheen niet in de
        // spel-eigen Mods manager, ook al stonden de bestanden op de juiste plek.
        var tmp = Path.Combine(modsDir, ".paintbooth-" + Guid.NewGuid().ToString("N") + ".tmp");
        string? backup = null;
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var archive = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                void WriteEntry(string entryPath, byte[] bytes)
                {
                    var entry = archive.CreateEntry(entryPath, CompressionLevel.Optimal);
                    using var es = entry.Open();
                    es.Write(bytes, 0, bytes.Length);
                }
                WriteEntry($"vehicles/{id}/{id}_skin_{req.Skin}.jbeam", Encoding.UTF8.GetBytes(jbeam.ToJsonString(opts)));
                WriteEntry($"vehicles/{id}/paintbooth_{req.Skin}/skin.materials.json", Encoding.UTF8.GetBytes(materials.ToJsonString(opts)));
                WriteEntry(texPath, texture);
            }
            InstallCheckpoint("before-publish");
            RefuseLink(zipTarget);
            if (replaced && !IsOurExport(zipTarget, id, req.Skin))
                throw new PaintBoothException(L.Get("ui.paintbooth.bng_collision"), "EXISTS");
            if (replaced)
            {
                // A recognizable archive can still contain edits to its original files. Keep its
                // complete previous contents outside the .zip extension that BeamNG loads as a mod.
                backup = Path.Combine(modsDir, ".paintbooth-backup-" + Guid.NewGuid().ToString("N") + ".zip.bak");
                File.Copy(zipTarget, backup, overwrite: false);
                InstallCheckpoint("after-backup");
            }
            File.Move(tmp, zipTarget, overwrite: replaced);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }

        return new JsonObject
        {
            ["ok"] = true, ["folder"] = zipTarget, ["files"] = new JsonArray(new[] { $"vehicles/{id}/{id}_skin_{req.Skin}.jbeam", $"vehicles/{id}/paintbooth_{req.Skin}/skin.materials.json", texPath }.Select(f => (JsonNode?)JsonValue.Create(f)).ToArray()),
            ["backup"] = backup,
            ["message"] = replaced
                ? L.Get("ui.paintbooth.bng_replaced_backup", req.Skin, Path.GetFileName(backup), template.Skin, mat)
                : L.Get("ui.paintbooth.bng_created", req.Skin, template.Skin, mat),
        };
    }

    private static bool IsOurExport(string path, string id, string skin)
    {
        try
        {
            using var archive = ZipFile.OpenRead(path);
            var prefix = $"vehicles/{id}/";
            var jbeam = prefix + $"{id}_skin_{skin}.jbeam";
            var expected = new HashSet<string>(StringComparer.Ordinal)
            {
                jbeam, prefix + $"paintbooth_{skin}/skin.materials.json",
                prefix + $"paintbooth_{skin}/{id}_skin_{skin}.color.dds"
            };
            if (archive.Entries.Count != expected.Count || archive.Entries.Any(e => !expected.Remove(e.FullName)) || expected.Count != 0) return false;
            var entry = archive.GetEntry(jbeam);
            if (entry == null || entry.Length > 64 * 1024) return false;
            using var stream = entry.Open();
            var part = JsonNode.Parse(stream)?[$"{id}_skin_{skin}"];
            return (string?)part?["information"]?["authors"] == "PaintBooth" && (string?)part?["slotType"] == "paint_design"
                && (string?)part?["skinName"] == skin && (string?)part?["globalSkin"] == skin;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or InvalidOperationException)
        { return false; }
    }

    private static void RefuseLink(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new PaintBoothException(L.Get("ui.paintbooth.bng_link"), "BAD_REQUEST");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }
}
