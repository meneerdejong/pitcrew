using System.Text.Json;
using PitCrewSharp.Core.Coaching;

namespace PitCrewSharp.Services;

/// <summary>
/// The reference lap per game, track, layout and car: the fastest tenth of all dry laps folded into one lap (median
/// speed, inputs and position every 10 m), made each night by the archive (Server/tools/archive/night.py, step 3b).
/// Jack compares your corners with it the way he compares with the fastest lap on record, but against the fast group
/// instead of one driver's one lap.
///
/// Read from <see cref="DefaultFolder"/> (%LOCALAPPDATA%\PitCrew\Reference): laps\index.json lists the laps, each lap is
/// its own JSON file in the format of the server's fastest-lap route (RivalLap.Samples reads both). On the owner's game
/// PC that folder is a junction to the archive; a player in the Lokaal mode gets it from his own PitCrew.Night.
/// Without the folder there is nothing to find and the app goes on as before (the server's fastest lap).
/// </summary>
public sealed class ReferenceLapStore
{
    public static string DefaultFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PitCrew", "Reference");

    private readonly string _folder;
    private readonly object _gate = new();
    private DateTime _indexStamp;
    private List<ReferenceLapInfo>? _index;

    public ReferenceLapStore(string? folder = null)
    {
        _folder = string.IsNullOrWhiteSpace(folder) ? DefaultFolder : folder;
    }

    public string Folder => _folder;
    public string IndexPath => Path.Combine(_folder, "laps", "index.json");
    public bool Available => File.Exists(IndexPath);

    /// <summary>Every reference lap the index lists; empty without an index. Re-read when the file changed (the night rewrites it).</summary>
    public IReadOnlyList<ReferenceLapInfo> All()
    {
        lock (_gate)
        {
            if (!File.Exists(IndexPath)) { _index = null; return Array.Empty<ReferenceLapInfo>(); }
            var stamp = File.GetLastWriteTimeUtc(IndexPath);
            if (_index != null && stamp == _indexStamp) return _index;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(IndexPath));
                _index = Parse(doc.RootElement);
                _indexStamp = stamp;
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                System.Diagnostics.Debug.WriteLine($"[ReferenceLap] index unreadable: {ex.Message}");
                _index = new List<ReferenceLapInfo>();
            }
            return _index;
        }
    }

    internal static List<ReferenceLapInfo> Parse(JsonElement root)
    {
        var list = new List<ReferenceLapInfo>();
        if (!root.TryGetProperty("laps", out var laps) || laps.ValueKind != JsonValueKind.Array) return list;
        foreach (var e in laps.EnumerateArray())
        {
            string S(string key) => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            int I(string key) => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;
            float F(string key) => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetSingle() : 0f;
            if (S("track").Length == 0 || S("car").Length == 0 || S("file").Length == 0) continue;
            list.Add(new ReferenceLapInfo(S("game"), S("track"), S("variation"), S("car"), I("laps"), I("fast_laps"),
                I("drivers"), F("lap_time"), F("best_lap"), S("file"), I("points")));
        }
        return list;
    }

    /// <summary>The reference lap for this combination, or null. Names are compared without regard to case; a layout that is
    /// not in the index falls back to the only layout there is for this track and car.</summary>
    public ReferenceLapInfo? Find(string game, string track, string variation, string car) =>
        Match(All(), game, track, variation, car);

    internal static ReferenceLapInfo? Match(IEnumerable<ReferenceLapInfo> entries, string game, string track, string variation, string car)
    {
        static bool Same(string a, string b) => string.Equals(a?.Trim() ?? "", b?.Trim() ?? "", StringComparison.OrdinalIgnoreCase);
        var combo = entries.Where(e => Same(e.Game, game) && Same(e.Track, track) && Same(e.Car, car)).ToList();
        if (combo.Count == 0) return null;
        return combo.FirstOrDefault(e => Same(e.Variation, variation))
               ?? (combo.Count == 1 ? combo[0] : null);
    }

    /// <summary>The lap's points, read from its file; null when the file is missing or broken.</summary>
    public ReferenceLap? Load(ReferenceLapInfo info)
    {
        var path = Path.Combine(_folder, "laps", info.File.Replace('/', Path.DirectorySeparatorChar));
        try
        {
            var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (!doc.RootElement.TryGetProperty("points", out var points) || points.ValueKind != JsonValueKind.Array)
            {
                doc.Dispose();
                return null;
            }
            return new ReferenceLap(info, doc, points);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            System.Diagnostics.Debug.WriteLine($"[ReferenceLap] {path}: {ex.Message}");
            return null;
        }
    }

    // What was asked of the server and when, so a combination it has no lap for is not asked for again every session
    private readonly Dictionary<string, DateTime> _asked = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan AskAgainAfter = TimeSpan.FromHours(2);

    /// <summary>
    /// Fetches the night's reference lap and ideal lap for this car and track from the server into this folder
    /// (/api/reference/lap, <see cref="ReferenceFiles"/>), when the player is logged in and what is here is missing or a day
    /// old. True when something new was stored. Never on the owner's own PC, where the folder is a link into the archive
    /// the night writes itself. A failure changes nothing: the coaches go on with what is here.
    /// </summary>
    public async Task<bool> SyncAsync(PitCrewApiClient api, string game, string track, string variation, string car)
    {
        if (!api.IsLoggedIn || string.IsNullOrWhiteSpace(track) || string.IsNullOrWhiteSpace(car) || ReferenceFiles.IsLinked(_folder)) return false;
        var now = DateTime.UtcNow;
        if (Find(game, track, variation, car) is { } known && ReferenceFiles.Fresh(_folder, known.File, now)) return false;
        string key = $"{game}|{track}|{variation}|{car}";
        lock (_gate)
        {
            if (_asked.TryGetValue(key, out var at) && now - at < AskAgainAfter) return false;
            _asked[key] = now;
        }
        if (await api.GetReferenceLapAsync(game, track, variation, car) is not { } answer) return false;
        return await Task.Run(() => ReferenceFiles.Store(_folder, answer));
    }

    /// <summary>
    /// Fetches what every car holds (car-limits.json) from the server into this folder when the copy here is missing or a
    /// day old; CarLimits reads it from there. True when a new one was stored. Not on the owner's own PC (see
    /// <see cref="SyncAsync"/>). Needs no login: it is a measurement over all drivers.
    /// </summary>
    public async Task<bool> SyncCarLimitsAsync(PitCrewApiClient api)
    {
        var now = DateTime.UtcNow;
        if (ReferenceFiles.IsLinked(_folder) || !ReferenceFiles.CarLimitsDue(_folder, now)) return false;
        lock (_gate)
        {
            if (_asked.TryGetValue("car-limits", out var at) && now - at < AskAgainAfter) return false;
            _asked["car-limits"] = now;
        }
        if (await api.GetCarLimitsJsonAsync() is not { } json) return false;
        return await Task.Run(() => ReferenceFiles.StoreCarLimits(_folder, json));
    }

    /// <summary>
    /// Fetches where each game takes the lap (track limits, all layouts in one file) from the server into this folder when
    /// the copy here is missing or a day old; <see cref="LoadTrackVerdicts"/> reads it from there. Not on the owner's own
    /// PC. Needs no login: it is counted over all drivers, without names.
    /// </summary>
    public async Task<bool> SyncTrackLimitsAsync(PitCrewApiClient api)
    {
        var now = DateTime.UtcNow;
        if (ReferenceFiles.IsLinked(_folder) || !ReferenceFiles.TrackLimitsDue(_folder, now)) return false;
        lock (_gate)
        {
            if (_asked.TryGetValue("track-limits", out var at) && now - at < AskAgainAfter) return false;
            _asked["track-limits"] = now;
        }
        if (await api.GetTrackLimitsJsonAsync() is not { } json) return false;
        return await Task.Run(() => ReferenceFiles.StoreTrackLimits(_folder, json));
    }

    /// <summary>
    /// The lap the car's measured limits allow on this reference lap's line (<see cref="IdealLap"/>): the night writes it
    /// under ideal\ with the same file name as the reference lap. Null when it is not there or does not read.
    /// </summary>
    public IdealLap? LoadIdeal(ReferenceLapInfo info)
    {
        var path = Path.Combine(_folder, "ideal", info.File.Replace('/', Path.DirectorySeparatorChar));
        try
        {
            if (!File.Exists(path)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            return IdealLap.Parse(doc.RootElement);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine($"[IdealLap] {path}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// The lap made of every driver's fastest corners with this car on this track (<see cref="FieldLap"/>): the night writes
    /// it under combined\ with the same file name as the reference lap. Null when it is not there or does not read.
    /// </summary>
    public FieldLap? LoadCombined(ReferenceLapInfo info)
    {
        var path = Path.Combine(_folder, "combined", info.File.Replace('/', Path.DirectorySeparatorChar));
        try
        {
            if (!File.Exists(path)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            return FieldLap.Parse(doc.RootElement);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine($"[FieldLap] {path}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Where this game takes the lap on this track and layout (<see cref="TrackVerdicts"/>): the night writes it under
    /// track-limits\, one file per game, track and layout (no car), listed in track-limits\index.json by the names the game
    /// gives. Null when the night has none for this layout or it does not read. Names are compared without regard to case;
    /// a layout that is not listed falls back to the only layout there is for this track. Other players get them from the
    /// server (<see cref="SyncTrackLimitsAsync"/>).
    /// </summary>
    public TrackVerdicts? LoadTrackVerdicts(string game, string track, string variation)
    {
        var index = Path.Combine(_folder, "track-limits", "index.json");
        try
        {
            if (string.IsNullOrWhiteSpace(track) || !File.Exists(index)) return null;
            string? file;
            using (var doc = JsonDocument.Parse(File.ReadAllText(index)))
                file = MatchLayout(doc.RootElement, game, track, variation);
            if (file == null || !ReferenceFiles.SafeRelative(file)) return null;
            var path = Path.Combine(_folder, "track-limits", file.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path)) return null;
            using var limits = JsonDocument.Parse(File.ReadAllText(path));
            return TrackVerdicts.Parse(limits.RootElement);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine($"[TrackVerdicts] {index}: {ex.Message}");
            return null;
        }
    }

    /// <summary>The file of a layout in track-limits\index.json, or null (see <see cref="LoadTrackVerdicts"/>).</summary>
    internal static string? MatchLayout(JsonElement root, string game, string track, string variation)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("layouts", out var layouts) || layouts.ValueKind != JsonValueKind.Array)
            return null;
        static bool Same(string a, string? b) => string.Equals(a.Trim(), b?.Trim() ?? "", StringComparison.OrdinalIgnoreCase);
        var ofTrack = new List<(string Variation, string File)>();
        foreach (var e in layouts.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Object) continue;
            string S(string key) => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            if (Same(S("game"), game) && Same(S("track"), track) && S("file").Length > 0) ofTrack.Add((S("variation"), S("file")));
        }
        foreach (var layout in ofTrack)
            if (Same(layout.Variation, variation)) return layout.File;
        return ofTrack.Count == 1 ? ofTrack[0].File : null;
    }
}

/// <summary>One entry of the index: what the lap is made of, and where its points are.</summary>
public sealed record ReferenceLapInfo(string Game, string Track, string Variation, string Car, int Laps, int FastLaps,
    int Drivers, float LapTime, float BestLap, string File, int Points);

/// <summary>A reference lap with its points (the JSON document stays alive as long as the points are used).</summary>
public sealed class ReferenceLap : IDisposable
{
    private readonly JsonDocument _doc;

    public ReferenceLap(ReferenceLapInfo info, JsonDocument doc, JsonElement points)
    {
        Info = info;
        _doc = doc;
        Points = points;
    }

    public ReferenceLapInfo Info { get; }
    public JsonElement Points { get; }

    public void Dispose() => _doc.Dispose();
}

/// <summary>
/// A lap of points (the server's fastest-lap route, or a reference lap from the archive) as the samples Jack's corner
/// coach measures: lap distance, time, speed and inputs in the order driven.
/// </summary>
public static class RivalLap
{
    /// <summary>
    /// The points as samples for the corner coach, in the order driven. Null when they do not cover the lap (90% of the
    /// track length). Keys: dist (m), speed (km/h), t, b, s (inputs), g (gear), x, z (position), lt (lap time, optional).
    /// </summary>
    public static List<CoachSample>? Samples(JsonElement points, float lapTime, float trackLength)
    {
        static float F(JsonElement p, string key) =>
            p.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetSingle() : float.NaN;
        var raw = new List<(float D, float T, float V, float Thr, float Brk, float Str, int Gear, float X, float Z)>();
        foreach (var p in points.EnumerateArray())
        {
            float d = F(p, "dist"), x = F(p, "x"), z = F(p, "z");
            if (float.IsNaN(d) || float.IsNaN(x) || float.IsNaN(z)) continue;
            if (raw.Count > 0 && d <= raw[^1].D) continue;      // a point that does not move forward
            float g = F(p, "g");
            raw.Add((d, F(p, "lt"), Math.Max(0f, F(p, "speed")) / 3.6f, F(p, "t"), F(p, "b"), F(p, "s"),
                float.IsNaN(g) ? 0 : (int)g, x, z));
        }
        if (raw.Count < 50 || trackLength <= 0 || raw[^1].D - raw[0].D < trackLength * 0.9f || lapTime <= 0) return null;

        // Lap time per point: the server's when it sends one, otherwise distance over the mean speed of each step, scaled so
        // the lap ends at its lap time.
        var times = new float[raw.Count];
        // (A lap time that runs backwards, the previous lap's clock on the first point, is no use: then from the speed.)
        if (raw.All(r => !float.IsNaN(r.T)) && raw.Zip(raw.Skip(1)).All(x => x.Second.T >= x.First.T))
            for (int i = 0; i < raw.Count; i++) times[i] = raw[i].T;
        else
        {
            times[0] = raw[0].D / Math.Max(raw[0].V, 5f);
            for (int i = 1; i < raw.Count; i++)
                times[i] = times[i - 1] + (raw[i].D - raw[i - 1].D) / Math.Max((raw[i].V + raw[i - 1].V) / 2f, 1f);
            float end = times[^1] + Math.Max(0f, trackLength - raw[^1].D) / Math.Max(raw[^1].V, 5f);
            float scale = end > 0 ? lapTime / end : 1f;
            for (int i = 0; i < raw.Count; i++) times[i] *= scale;
        }

        var lap = new List<CoachSample>(raw.Count);
        for (int i = 0; i < raw.Count; i++)
        {
            var r = raw[i];
            lap.Add(new CoachSample(r.D, times[i], r.V,
                float.IsNaN(r.Thr) ? 0f : r.Thr, float.IsNaN(r.Brk) ? 0f : r.Brk, float.IsNaN(r.Str) ? 0f : r.Str, r.Gear,
                r.X, r.Z, LapInvalidated: false, InPit: false));
        }
        return lap;
    }
}
