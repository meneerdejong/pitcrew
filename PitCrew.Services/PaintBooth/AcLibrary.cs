using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PitCrewSharp.Services.PaintBooth;

/// <summary>
/// Assetto Corsa: vindt de installatie, somt de auto's op, bouwt op verzoek een .glb uit het .kn5-model en schrijft een
/// klaar gemaakte skin in <c>content\cars\&lt;auto&gt;\skins\&lt;naam&gt;\</c>. Een skin vervangt textures op bestandsnaam, dus
/// er wordt niets in de spelbestanden zelf aangepast. Alles komt uit de eigen installatie van de gebruiker.
/// </summary>
public sealed class AcLibrary
{
    private const int CacheVersion = 5;   // 27-09-2026: rotatie i.p.v. spiegeling (zie AcGlb) - oude .glb's in de cache waren gespiegeld

    private static readonly Regex SkipMesh = new(
        @"wheel|tyre|tire|_rim|rim_|disc|caliper|brake|interior|cockpit|driver|helmet|seat|steer|dash|shadow|collider|_dmg|blur|suspension|mirror_int|\bint_",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // textures die nooit de livery zijn
    private static readonly Regex NotLivery = new(
        @"plate|banner|tyre|tire|wheel|rim|light|glass|interior|^int_|seat|dash|leather|cuciture|logo|crew|driver|mirror|caliper|brake|cockpit|steer|belt|sponsor|decal|_map|_nm|_ao|blur|numb|helmet|suit|number",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SkinName = new("skin", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex BodyName = new("body|paint|livery|exterior|^ext_|carpaint", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex GlassName = new("glass|window|windscreen|windshield", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly Dictionary<string, SemaphoreSlim> _locks = new();

    private static string DirFile => Path.Combine(PaintBoothPaths.Root, "ac.dir.txt");
    private static string CacheDir => Path.Combine(PaintBoothPaths.Root, "ac");

    // ---- de installatie ----
    private static bool IsAc(string? d) => !string.IsNullOrEmpty(d) && Directory.Exists(Path.Combine(d, "content", "cars"));

    public string? FindAcDir()
    {
        var candidates = new List<string>();
        var env = Environment.GetEnvironmentVariable("AC_DIR");
        if (!string.IsNullOrEmpty(env)) candidates.Add(env);
        try { candidates.Add(File.ReadAllText(DirFile).Trim()); } catch { /* niet ingesteld */ }
        foreach (var lib in Ams2Library.SteamLibraryRoots()) candidates.Add(Path.Combine(lib, "steamapps", "common", "assettocorsa"));
        return candidates.FirstOrDefault(IsAc);
    }

    public string SetAcDir(string dir)
    {
        if (!IsAc(dir)) throw new PaintBoothException("That folder does not look like an Assetto Corsa install (no content\\cars).");
        Directory.CreateDirectory(PaintBoothPaths.Root);
        File.WriteAllText(DirFile, dir);
        return dir;
    }

    // ---- de auto's ----
    private static string? MainKn5(string carDir)
    {
        string? best = null; long size = -1;
        foreach (var f in Directory.GetFiles(carDir, "*.kn5"))
        {
            var n = Path.GetFileName(f);
            if (Regex.IsMatch(n, "collider|shadow|_cockpit", RegexOptions.IgnoreCase)) continue;
            var s = new FileInfo(f).Length;
            if (s > size) { best = f; size = s; }
        }
        return best;
    }

    private static string CarName(string carDir, string id)
    {
        try
        {
            var text = File.ReadAllText(Path.Combine(carDir, "ui", "ui_car.json"));
            var m = Regex.Match(text, "\"name\"\\s*:\\s*\"([^\"]+)\"");
            if (m.Success && m.Groups[1].Value.Trim().Length > 0) return m.Groups[1].Value.Trim();
        }
        catch { /* geen ui-bestand */ }
        return id;
    }

    public List<CarEntry> ListCars(string dir)
    {
        var list = new List<CarEntry>();
        foreach (var d in Directory.GetDirectories(Path.Combine(dir, "content", "cars")))
        {
            var id = Path.GetFileName(d);
            if (string.IsNullOrEmpty(id) || id[0] == '.') continue;
            var kn5 = MainKn5(d);
            list.Add(new CarEntry(id.ToLowerInvariant(), CarName(d, id), id, kn5 != null && Directory.Exists(Path.Combine(d, "skins"))));
        }
        return list.OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    private static string CarDir(string dir, string id)
    {
        if (!Regex.IsMatch(id, "^[a-z0-9_.-]+$")) throw new PaintBoothException($"Unknown car \"{id}\"", "UNKNOWN_CAR");
        var d = Directory.GetDirectories(Path.Combine(dir, "content", "cars"))
            .FirstOrDefault(x => Path.GetFileName(x).Equals(id, StringComparison.OrdinalIgnoreCase));
        return d ?? throw new PaintBoothException($"Unknown car \"{id}\"", "UNKNOWN_CAR");
    }

    private static List<string> SkinFolders(string carDir)
    {
        var s = Path.Combine(carDir, "skins");
        return Directory.Exists(s) ? Directory.GetDirectories(s).Select(x => x).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList() : [];
    }

    // ---- de livery-texture kiezen ----
    private sealed record Candidate(string Name, int Skins, int Tris, int Hint, int Width);

    /// <summary>Breedte van een standaardtexture uit de kop van het .dds-bestand (skin, map "texture" of het model), zonder alles te lezen.</summary>
    private static int TextureWidth(Kn5File kn5, string carDir, List<string> skinDirs, string name)
    {
        try
        {
            var header = new byte[128];
            foreach (var p in skinDirs.Select(s => Path.Combine(s, name)).Append(Path.Combine(carDir, "texture", name)))
            {
                if (!File.Exists(p)) continue;
                using var fs = File.OpenRead(p);
                if (fs.Read(header, 0, 128) == 128) return DdsInfo(header).W;
            }
            var t = kn5.Textures.FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (t != null && t.Size >= 128) return DdsInfo(kn5.Data.AsSpan(t.Offset, 128).ToArray()).W;
        }
        catch (IOException) { /* onleesbaar: onbekend */ }
        return 0;
    }

    /// <summary>
    /// Welke texture is de livery? Een skin vervangt textures op naam, dus de texture die in de meeste skin-mappen van de auto
    /// voorkomt (en door een materiaal als txDiffuse wordt gebruikt) is de livery; de naam (skin, body, carpaint) en het aantal
    /// driehoeken beslissen als dat niet genoeg is. De gebruiker kan er in de app een andere kiezen.
    /// </summary>
    private static List<Candidate> Candidates(Kn5File kn5, string carDir)
    {
        var skins = SkinFolders(carDir);
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in skins)
            foreach (var f in Directory.GetFiles(s, "*.dds")) counts[Path.GetFileName(f)] = counts.GetValueOrDefault(Path.GetFileName(f)) + 1;
        var tris = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in kn5.Meshes)
        {
            if (m.Material < 0 || m.Material >= kn5.Materials.Count) continue;
            var mat = kn5.Materials[m.Material];
            if (GlassName.IsMatch(mat.Name) || !mat.Textures.TryGetValue("txDiffuse", out var t) || string.IsNullOrEmpty(t)) continue;
            tris[t] = tris.GetValueOrDefault(t) + m.Index.Length / 3;
        }
        var half = Math.Max(1, skins.Count / 2);
        return tris.Where(kv => !NotLivery.IsMatch(kv.Key) && kv.Key.EndsWith(".dds", StringComparison.OrdinalIgnoreCase))
            .Select(kv => new Candidate(kv.Key, counts.GetValueOrDefault(kv.Key), kv.Value, SkinName.IsMatch(kv.Key) ? 2 : BodyName.IsMatch(kv.Key) ? 1 : 0,
                TextureWidth(kn5, carDir, skins, kv.Key)))
            .OrderByDescending(c => c.Width >= 512).ThenByDescending(c => c.Skins >= half).ThenByDescending(c => c.Hint).ThenByDescending(c => c.Skins).ThenByDescending(c => c.Tris)
            .ToList();
    }

    /// <summary>De standaardtexture: de eerste skin, anders de map "texture", anders het model zelf.</summary>
    public byte[]? DefaultTexture(string dir, string id, string name, Kn5File? kn5 = null)
    {
        if (!Regex.IsMatch(name, @"^[^\\/:*?""<>|\x00-\x1f]{1,120}\.dds$", RegexOptions.IgnoreCase) || name.Contains("..")) throw new PaintBoothException("Invalid texture name.", "BAD_REQUEST");
        var carDir = CarDir(dir, id);
        foreach (var s in SkinFolders(carDir))
        {
            var p = Path.Combine(s, name);
            if (File.Exists(p)) return File.ReadAllBytes(p);
        }
        var t = Path.Combine(carDir, "texture", name);
        if (File.Exists(t)) return File.ReadAllBytes(t);
        if (kn5 == null)
        {
            var main = MainKn5(carDir);
            if (main == null) return null;
            kn5 = Kn5File.Load(main);
        }
        return kn5.TextureBytes(name);
    }

    private static (int W, int H, string Format) DdsInfo(byte[] d)
    {
        if (d.Length < 128 || d[0] != 'D' || d[1] != 'D' || d[2] != 'S') return (0, 0, "?");
        var h = BitConverter.ToInt32(d, 12); var w = BitConverter.ToInt32(d, 16);
        var fourcc = Encoding.ASCII.GetString(d, 84, 4).Trim('\0');
        return (w, h, fourcc.Length == 0 ? "raw" : fourcc);
    }

    // ---- een auto bouwen ----
    internal static string Sanitize(string name) =>
        Regex.Replace(Regex.Replace(Regex.Replace(name, "paint", "pnt", RegexOptions.IgnoreCase), "carbon", "crb", RegexOptions.IgnoreCase), "window", "wnd", RegexOptions.IgnoreCase);

    public async Task<(string GlbPath, JsonObject Info)> BuildCarAsync(string dir, string id, string? tex, CancellationToken token = default)
    {
        var carDir = CarDir(dir, id);
        var main = MainKn5(carDir) ?? throw new PaintBoothException($"{id}: no model (.kn5) found in the car folder.", "NO_KN5");
        var fi = new FileInfo(main);
        var sig = $"{CacheVersion}:{fi.Length}:{fi.LastWriteTimeUtc.Ticks}";
        var texKey = tex == null ? "auto" : Regex.Replace(tex.ToLowerInvariant(), "[^a-z0-9]+", "_");
        var glbPath = Path.Combine(CacheDir, $"{id.ToLowerInvariant()}__{texKey}.glb");
        var infoPath = Path.ChangeExtension(glbPath, ".json");

        SemaphoreSlim gate;
        lock (_locks) { if (!_locks.TryGetValue(glbPath, out gate!)) _locks[glbPath] = gate = new SemaphoreSlim(1, 1); }
        await gate.WaitAsync(token);
        try
        {
            if (File.Exists(glbPath) && File.Exists(infoPath))
            {
                try
                {
                    var cached = JsonNode.Parse(File.ReadAllText(infoPath))!.AsObject();
                    if ((string?)cached["sig"] == sig) return (glbPath, cached);
                }
                catch { /* cache stuk: opnieuw bouwen */ }
            }
            var result = await Task.Run(() => Build(dir, id, carDir, main, tex, sig, glbPath, infoPath), token);
            return result;
        }
        finally { gate.Release(); }
    }

    private (string, JsonObject) Build(string dir, string id, string carDir, string main, string? tex, string sig, string glbPath, string infoPath)
    {
        var kn5 = Kn5File.Load(main);
        var cands = Candidates(kn5, carDir);
        var chosen = tex != null
            ? cands.FirstOrDefault(c => c.Name.Equals(tex, StringComparison.OrdinalIgnoreCase))?.Name ?? tex
            : cands.FirstOrDefault()?.Name;
        if (chosen == null) throw new PaintBoothException($"{id}: could not find a livery texture in this car.", "NO_LIVERY_TEXTURE");

        var texBytes = DefaultTexture(dir, id, chosen, kn5);
        var (tw, th, fmt) = texBytes != null ? DdsInfo(texBytes) : (2048, 2048, "?");
        if (tw == 0) { tw = 2048; th = 2048; }

        var parts = new List<GlbPart>();
        var usedMats = new Dictionary<int, string>();
        int paintTris = 0;
        foreach (var m in kn5.Meshes)
        {
            if (!m.Visible || m.Index.Length < 3 || m.Material < 0 || m.Material >= kn5.Materials.Count) continue;
            var mat = kn5.Materials[m.Material];
            var isLivery = mat.Textures.TryGetValue("txDiffuse", out var dt) && dt.Equals(chosen, StringComparison.OrdinalIgnoreCase) && !GlassName.IsMatch(mat.Name);
            var isGlass = GlassName.IsMatch(mat.Name) || GlassName.IsMatch(m.Path);
            if (!isLivery && (SkipMesh.IsMatch(m.Path) || mat.Name.StartsWith("INT_", StringComparison.OrdinalIgnoreCase))) continue;
            var name = isLivery ? "PAINT_" + Sanitize(mat.Name) : isGlass ? "GLASS_" + Sanitize(mat.Name) : "PART_" + Sanitize(mat.Name);
            parts.Add(new GlbPart(m, name, isLivery));
            if (isLivery) paintTris += m.Index.Length / 3;
        }
        if (paintTris == 0) throw new PaintBoothException($"{id}: no surface uses the livery texture {chosen}.", "NO_LIVERY_TEXTURE");

        var glb = AcGlb.Build(parts);
        Directory.CreateDirectory(CacheDir);
        File.WriteAllBytes(glbPath, glb);

        var skins = SkinFolders(carDir).Select(s => new JsonObject { ["id"] = Path.GetFileName(s), ["name"] = SkinTitle(s) }).ToArray();
        var info = new JsonObject
        {
            ["game"] = "ac", ["id"] = id, ["name"] = CarName(carDir, id), ["folder"] = Path.GetFileName(carDir), ["sig"] = sig,
            ["texW"] = tw, ["texH"] = th, ["uvSets"] = new JsonArray(),
            ["texture"] = new JsonObject { ["name"] = chosen, ["w"] = tw, ["h"] = th, ["format"] = fmt },
            ["candidates"] = new JsonArray(cands.Take(8).Select(c => (JsonNode?)new JsonObject { ["name"] = c.Name, ["skins"] = c.Skins, ["tris"] = c.Tris, ["w"] = c.Width }).ToArray()),
            ["skins"] = new JsonArray(skins.Select(s => (JsonNode?)s).ToArray()),
            ["baseLiveries"] = new JsonArray(), ["liverySlots"] = new JsonArray(),
            ["parts"] = new JsonArray(parts.Select(p => (JsonNode?)JsonValue.Create(p.Mesh.Path.Split('/').Last())).Distinct().Take(60).ToArray()),
            ["kn5"] = Path.GetFileName(main),
        };
        File.WriteAllText(infoPath, info.ToJsonString());
        return (glbPath, info);
    }

    private static string SkinTitle(string skinDir)
    {
        try
        {
            var t = File.ReadAllText(Path.Combine(skinDir, "ui_skin.json"));
            var m = Regex.Match(t, "\"skinname\"\\s*:\\s*\"([^\"]*)\"");
            if (m.Success && m.Groups[1].Value.Length > 0) return m.Groups[1].Value;
        }
        catch { /* geen ui_skin.json */ }
        return Path.GetFileName(skinDir);
    }

    // ---- een skin installeren ----
    public sealed class InstallRequest
    {
        public string Skin { get; set; } = "";
        public List<InstallFile> Files { get; set; } = [];
        public string? SkinName { get; set; }
        public string? DriverName { get; set; }
        public string? Team { get; set; }
        public string? Number { get; set; }
    }
    public sealed class InstallFile { public string Name { get; set; } = ""; public string B64 { get; set; } = ""; }

    private const string Marker = ".paintbooth";

    // A single helper must not interleave two swaps of the same skin.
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
        var carDir = CarDir(dir, id);
        if (req.Skin == null || !Regex.IsMatch(req.Skin, "^[A-Za-z0-9_]{1,60}$")) throw new PaintBoothException("Invalid skin folder name.", "BAD_REQUEST");
        if (req.Files == null || req.Files.Count == 0 || req.Files.Count > 12) throw new PaintBoothException("Invalid file list.", "BAD_REQUEST");

        // Validate the entire request before creating a folder or overwriting an existing skin.
        // File names are compared case-insensitively so the same request behaves on Linux and Windows.
        var files = new List<(string Name, byte[] Data)>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in req.Files)
        {
            if (f == null || f.Name == null || !Regex.IsMatch(f.Name, @"^[A-Za-z0-9_. -]{1,80}\.(dds|png|jpg)$") || f.Name.Contains("..") || !names.Add(f.Name))
                throw new PaintBoothException("Invalid or duplicate file name.", "BAD_REQUEST");
            try { files.Add((f.Name, Convert.FromBase64String(f.B64))); }
            catch (Exception ex) when (ex is FormatException or ArgumentNullException)
            { throw new PaintBoothException("Invalid file data.", "BAD_REQUEST"); }
        }
        var skinsDir = Path.Combine(carDir, "skins");
        var target = Path.Combine(skinsDir, req.Skin);
        var replaced = false;
        RefuseLink(target);
        if (Directory.Exists(target))
        {
            RefuseLink(Path.Combine(target, Marker));
            if (!File.Exists(Path.Combine(target, Marker)))
                throw new PaintBoothException($"A skin folder named \"{req.Skin}\" already exists and was not made by PaintBooth. Choose another name.", "EXISTS");
            replaced = true;
        }
        foreach (var f in files) RefuseLink(Path.Combine(target, f.Name));
        RefuseLink(Path.Combine(target, "ui_skin.json"));
        var json = new JsonObject
        {
            ["skinname"] = req.SkinName ?? req.Skin, ["drivername"] = req.DriverName ?? "", ["country"] = "",
            ["team"] = req.Team ?? "", ["number"] = req.Number ?? "", ["priority"] = 1,
        };
        var metadata = json.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        var written = files.Select(f => f.Name).Append("ui_skin.json").ToList();

        // Build a complete replacement next to the target, so every copy and write can fail without
        // changing the user's skin. The backup remains available if a rollback itself fails.
        Directory.CreateDirectory(skinsDir);
        var nonce = Guid.NewGuid().ToString("N");
        var stage = Path.Combine(skinsDir, ".pitcrew-stage-" + nonce);
        var backup = Path.Combine(skinsDir, ".pitcrew-backup-" + nonce);
        var backedUp = false;
        var committed = false;
        try
        {
            Directory.CreateDirectory(stage);
            var modes = new List<(string Path, UnixFileMode Mode)>();
            if (replaced) CopySkin(target, stage, modes);
            foreach (var f in files)
            {
                RefuseLink(Path.Combine(stage, f.Name));
                InstallCheckpoint("stage-write");
                File.WriteAllBytes(Path.Combine(stage, f.Name), f.Data);
            }
            RefuseLink(Path.Combine(stage, Marker));
            RefuseLink(Path.Combine(stage, "ui_skin.json"));
            File.WriteAllText(Path.Combine(stage, Marker), "made by PaintBooth");
            File.WriteAllText(Path.Combine(stage, "ui_skin.json"), metadata);
            if (!OperatingSystem.IsWindows())
                foreach (var (path, mode) in modes.AsEnumerable().Reverse()) File.SetUnixFileMode(path, mode);
            InstallCheckpoint("before-switch");
            if (replaced)
            {
                RefuseLink(target);
                RefuseLink(Path.Combine(target, Marker));
                if (!File.Exists(Path.Combine(target, Marker)))
                    throw new IOException("The skin changed while it was being prepared.");
                Directory.Move(target, backup);
                backedUp = true;
                InstallCheckpoint("after-backup");
            }
            Directory.Move(stage, target);
            committed = true;
        }
        catch (Exception error)
        {
            if (backedUp && !committed)
            {
                try { Directory.Move(backup, target); backedUp = false; }
                catch (Exception rollbackError)
                {
                    throw new IOException($"Skin replacement failed; the original is still at {backup}.", new AggregateException(error, rollbackError));
                }
            }
            throw;
        }
        finally
        {
            // Never discard the only remaining copy after a failed rollback. Cleanup is best effort;
            // a successful install is still valid if a backup cannot be removed.
            TryDeleteDirectory(stage);
            if (committed && backedUp) TryDeleteDirectory(backup);
        }
        return new JsonObject
        {
            ["ok"] = true, ["folder"] = target, ["files"] = new JsonArray(written.Select(w => (JsonNode?)JsonValue.Create(w)).ToArray()),
            ["message"] = replaced ? $"Replaced your earlier skin \"{req.Skin}\"." : $"Created the skin \"{req.Skin}\".",
        };
    }

    private static void CopySkin(string source, string destination, List<(string Path, UnixFileMode Mode)> modes)
    {
        if (!OperatingSystem.IsWindows()) modes.Add((destination, File.GetUnixFileMode(source)));
        foreach (var entry in new DirectoryInfo(source).EnumerateFileSystemInfos())
        {
            var next = Path.Combine(destination, entry.Name);
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                // Recreate links without reading through them; relative links retain their meaning.
                var link = entry.LinkTarget ?? throw new IOException("Cannot copy a skin link.");
                if ((entry.Attributes & FileAttributes.Directory) != 0) Directory.CreateSymbolicLink(next, link);
                else File.CreateSymbolicLink(next, link);
            }
            else if ((entry.Attributes & FileAttributes.Directory) != 0)
            {
                Directory.CreateDirectory(next);
                CopySkin(entry.FullName, next, modes);
            }
            else File.Copy(entry.FullName, next);
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void RefuseLink(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new PaintBoothException("Skin folders and files must not be links.", "BAD_REQUEST");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    /// <summary>De standaard-livery van de auto als afbeelding voor het begin van het schilderen: de eerste skin.</summary>
    public (string Skin, string File)? PreviewOf(string dir, string id)
    {
        var s = SkinFolders(CarDir(dir, id)).FirstOrDefault();
        return s == null ? null : (Path.GetFileName(s), Path.Combine(s, "preview.jpg"));
    }
}

public sealed record GlbPart(Kn5Mesh Mesh, string MaterialName, bool IsLivery);

/// <summary>
/// Schrijft de auto als .glb. Assetto Corsa is linkshandig; glTF is rechtshandig. Eén as omdraaien (zoals eerder alleen Z, om de neus
/// op -z te krijgen) is een SPIEGELING: die geeft de juiste vorm (een auto is symmetrisch) maar spiegelt tekst en andere
/// asymmetrische decals in het spel, ook al zag het er in de eigen 3D-weergave hier goed uit (gevonden 27-09-2026, aan een
/// omgekeerde tekstdecal op een Assetto Corsa-auto). De juiste omzetting is een draaiing van 180° om de omhoog-as (X én Z
/// tegelijk omdraaien): dat geeft dezelfde neusrichting en dezelfde vorm, maar spiegelt niets, want een draaiing verandert
/// de handigheid van de ruimte niet.
/// </summary>
public static class AcGlb
{
    /// <param name="flipZ">Assetto Corsa: 180° om de omhoog-as (X en Z), zodat de neus op -z komt. Andere bronnen leveren al klaar-gedraaide punten.</param>
    /// <param name="shiftV">AC: v ligt in -1..0; een hele mesh met v &lt;= 0 schuift een heel getal op.</param>
    public static byte[] Build(List<GlbPart> parts, bool flipZ = true, bool shiftV = true)
    {
        var chunks = new List<byte[]>();
        int total = 0;
        var views = new JsonArray(); var accessors = new JsonArray(); var meshes = new JsonArray(); var nodes = new JsonArray(); var materials = new JsonArray();
        var matIndex = new Dictionary<string, int>();

        int AddView(byte[] buf, int target)
        {
            var pad = (4 - total % 4) % 4;
            if (pad > 0) { chunks.Add(new byte[pad]); total += pad; }
            views.Add(new JsonObject { ["buffer"] = 0, ["byteOffset"] = total, ["byteLength"] = buf.Length, ["target"] = target });
            chunks.Add(buf); total += buf.Length;
            return views.Count - 1;
        }
        int AddAcc(int view, int comp, int count, string type, float[]? min = null, float[]? max = null)
        {
            var a = new JsonObject { ["bufferView"] = view, ["componentType"] = comp, ["count"] = count, ["type"] = type };
            if (min != null && max != null)
            {
                a["min"] = new JsonArray(min.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray());
                a["max"] = new JsonArray(max.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray());
            }
            accessors.Add(a);
            return accessors.Count - 1;
        }
        static byte[] Bytes(float[] f) { var b = new byte[f.Length * 4]; Buffer.BlockCopy(f, 0, b, 0, b.Length); return b; }

        foreach (var part in parts)
        {
            var m = part.Mesh;
            int n = m.Position.Length / 3;
            var pos = new float[n * 3]; var nrm = new float[n * 3]; var uv = new float[n * 2];
            var min = new[] { float.MaxValue, float.MaxValue, float.MaxValue }; var max = new[] { float.MinValue, float.MinValue, float.MinValue };
            // v ligt in AC meestal in -1..0: een hele mesh met v <= 0 schuift een heel getal op
            float maxV = float.MinValue;
            foreach (var i in m.Index) if (i < n && m.Uv[2 * i + 1] > maxV) maxV = m.Uv[2 * i + 1];
            float vShift = shiftV && maxV <= 0.001f ? 1f : 0f;
            for (int i = 0; i < n; i++)
            {
                var rs = flipZ ? -1f : 1f;                          // draaiing (X èn Z om), geen spiegeling: zie de uitleg boven AcGlb
                pos[3 * i] = rs * m.Position[3 * i]; pos[3 * i + 1] = m.Position[3 * i + 1]; pos[3 * i + 2] = rs * m.Position[3 * i + 2];
                nrm[3 * i] = rs * m.Normal[3 * i]; nrm[3 * i + 1] = m.Normal[3 * i + 1]; nrm[3 * i + 2] = rs * m.Normal[3 * i + 2];
                uv[2 * i] = m.Uv[2 * i]; uv[2 * i + 1] = m.Uv[2 * i + 1] + vShift;
                for (int k = 0; k < 3; k++) { min[k] = Math.Min(min[k], pos[3 * i + k]); max[k] = Math.Max(max[k], pos[3 * i + k]); }
            }
            var pv = AddView(Bytes(pos), 34962); var nv = AddView(Bytes(nrm), 34962); var uvv = AddView(Bytes(uv), 34962);
            var pa = AddAcc(pv, 5126, n, "VEC3", min, max); var na = AddAcc(nv, 5126, n, "VEC3"); var ua = AddAcc(uvv, 5126, n, "VEC2");
            int? ua2 = null;
            if (parts.Any(x => x.Mesh.Uv2 != null))
            {
                var second = (float[])(m.Uv2 ?? m.Uv).Clone();
                ua2 = AddAcc(AddView(Bytes(second), 34962), 5126, n, "VEC2");
            }
            var idx = (int[])m.Index.Clone();
            if (flipZ) for (int t = 0; t + 2 < idx.Length; t += 3) (idx[t + 1], idx[t + 2]) = (idx[t + 2], idx[t + 1]);   // AC is linkshandig: de windingsvolgorde moet altijd om, los van de draaiing hierboven
            bool wide = n > 65535;
            byte[] ib;
            if (wide) { ib = new byte[idx.Length * 4]; Buffer.BlockCopy(idx, 0, ib, 0, ib.Length); }
            else { var s = new ushort[idx.Length]; for (int t = 0; t < idx.Length; t++) s[t] = (ushort)idx[t]; ib = new byte[s.Length * 2]; Buffer.BlockCopy(s, 0, ib, 0, ib.Length); }
            var iv = AddView(ib, 34963);
            var ia = AddAcc(iv, wide ? 5125 : 5123, idx.Length, "SCALAR");

            if (!matIndex.TryGetValue(part.MaterialName, out var mi))
            {
                var glass = part.MaterialName.StartsWith("GLASS_", StringComparison.Ordinal);
                var color = part.IsLivery ? new[] { 0.85f, 0.85f, 0.87f, 1f } : glass ? new[] { 0.25f, 0.35f, 0.45f, 0.35f } : new[] { 0.4f, 0.4f, 0.42f, 1f };
                var mat = new JsonObject
                {
                    ["name"] = part.MaterialName,
                    ["pbrMetallicRoughness"] = new JsonObject
                    {
                        ["baseColorFactor"] = new JsonArray(color.Select(c => (JsonNode?)JsonValue.Create(c)).ToArray()), ["metallicFactor"] = 0.2, ["roughnessFactor"] = 0.5,
                    },
                    ["doubleSided"] = true,
                };
                if (glass) mat["alphaMode"] = "BLEND";
                materials.Add(mat);
                matIndex[part.MaterialName] = mi = materials.Count - 1;
            }
            var prim = new JsonObject
            {
                ["attributes"] = ua2 == null ? new JsonObject { ["POSITION"] = pa, ["NORMAL"] = na, ["TEXCOORD_0"] = ua }
                    : new JsonObject { ["POSITION"] = pa, ["NORMAL"] = na, ["TEXCOORD_0"] = ua, ["TEXCOORD_1"] = ua2 },
                ["indices"] = ia, ["material"] = mi,
            };
            var nodeName = m.Path.Split('/').Last();
            meshes.Add(new JsonObject { ["name"] = nodeName, ["primitives"] = new JsonArray(prim) });
            nodes.Add(new JsonObject { ["name"] = nodeName, ["mesh"] = meshes.Count - 1 });
        }
        var pad2 = (4 - total % 4) % 4;
        if (pad2 > 0) { chunks.Add(new byte[pad2]); total += pad2; }
        var bin = chunks.SelectMany(c => c).ToArray();
        var gltf = new JsonObject
        {
            ["asset"] = new JsonObject { ["version"] = "2.0", ["generator"] = "PaintBooth Assetto Corsa car library" },
            ["scene"] = 0,
            ["scenes"] = new JsonArray(new JsonObject { ["nodes"] = new JsonArray(Enumerable.Range(0, nodes.Count).Select(i => (JsonNode?)JsonValue.Create(i)).ToArray()) }),
            ["nodes"] = nodes, ["meshes"] = meshes, ["materials"] = materials, ["accessors"] = accessors, ["bufferViews"] = views,
            ["buffers"] = new JsonArray(new JsonObject { ["byteLength"] = bin.Length }),
        };
        var json = Encoding.UTF8.GetBytes(gltf.ToJsonString());
        var jsonPad = (4 - json.Length % 4) % 4;
        var jsonPadded = json.Concat(Enumerable.Repeat((byte)0x20, jsonPad)).ToArray();
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(0x46546C67u); w.Write(2u); w.Write((uint)(12 + 8 + jsonPadded.Length + 8 + bin.Length));
        w.Write((uint)jsonPadded.Length); w.Write(0x4E4F534Au); w.Write(jsonPadded);
        w.Write((uint)bin.Length); w.Write(0x004E4942u); w.Write(bin);
        return ms.ToArray();
    }
}
