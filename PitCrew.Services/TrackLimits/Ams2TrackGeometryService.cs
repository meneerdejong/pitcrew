using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services.PaintBooth;

namespace PitCrewSharp.Services.TrackLimits;

public enum GeometryLoadStatus { Idle, Loading, Ready, ReadyWithAnomalies, GameNotFound, KeysMissing, LayoutNotFound, AmbiguousLayout, InvalidData, Failed, Disposed }

/// <summary>Only the background loader touches files. Identity changes cannot publish a previous track's result.</summary>
public sealed class Ams2TrackGeometryService : IDisposable
{
    private sealed record Snapshot(string Identity, GeometryLoadStatus Status, string Detail, Ams2TrackGeometry? Geometry = null);
    private readonly object _lock = new();
    private readonly Func<string?> _findInstall;
    private readonly Dictionary<string, Snapshot> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private CancellationTokenSource _cancel = new();
    private Snapshot _snapshot = new("", GeometryLoadStatus.Idle, "");
    private int _generation; private bool _disposed;
    public GeometryLoadStatus Status => Volatile.Read(ref _snapshot).Status;
    public string StatusDetail => Volatile.Read(ref _snapshot).Detail;
    public Ams2TrackGeometryService(Func<string?>? findInstall = null) => _findInstall = findInstall ?? new Ams2Library().FindAms2Dir;

    public void Enrich(TelemetryData data)
    {
        if (_disposed || data.TrackLimits == null) return;
        string track = data.TrackName ?? "", layout = data.TrackVariation ?? "";
        string id = track + "\0" + layout;
        var snapshot = Volatile.Read(ref _snapshot);
        if (!string.Equals(snapshot.Identity, id, StringComparison.OrdinalIgnoreCase))
        {
            lock (_lock)
            {
                if (_disposed) return;
                if (!string.Equals(_snapshot.Identity, id, StringComparison.OrdinalIgnoreCase))
                {
                    _cancel.Cancel(); _cancel.Dispose(); _cancel = new(); int generation = ++_generation;
                    if (_cache.TryGetValue(id, out var cached)) Volatile.Write(ref _snapshot, cached);
                    else
                    {
                        Volatile.Write(ref _snapshot, new(id, GeometryLoadStatus.Loading, "Loading local AIW/GCL"));
                        var token = _cancel.Token;
                        _ = Task.Run(() => LoadAsync(track, layout, id, generation, token));
                    }
                }
                snapshot = _snapshot;
            }
        }
        var limits = data.TrackLimits;
        limits.GeometrySource = ""; limits.GeometryKind = "";
        limits.AiLeftM = limits.AiRightM = limits.GeometryLeftM = limits.GeometryRightM = limits.GeometryLateralM = null;
        limits.GeometryFlag = null;
        foreach (var key in limits.Channels.Keys.Where(k => k.StartsWith("ams2.gcl.", StringComparison.Ordinal) || k.StartsWith("ams2.aiw.", StringComparison.Ordinal) || k.StartsWith("ams2.geometry.", StringComparison.Ordinal)).ToArray()) limits.Channels.Remove(key);
        var geometry = snapshot.Geometry;
        if (geometry == null || data.GameState != GameState.IngamePlaying || data.ViewingOtherCar || data.WorldPosition is not { Length: >= 3 } pose || !pose.Take(3).All(x => float.IsFinite(x) && Math.Abs(x) < 10_000_000)) return;
        var observation = geometry.Query(new Vector3(pose[0], pose[1], pose[2]));
        limits.GeometrySource = geometry.Source;
        limits.GeometryKind = geometry.HasAiCorridor && geometry.HasCutMesh ? "AMS2.AIW-XYZ+GCL.reference-XZ" : geometry.HasCutMesh ? "AMS2.GCL.reference-XZ" : "AMS2.AIW-XYZ.corridor";
        limits.AiLeftM = observation.AiLeftM; limits.AiRightM = observation.AiRightM;
        limits.GeometryLeftM = observation.AiLeftM; limits.GeometryRightM = observation.AiRightM;
        limits.GeometryLateralM = observation.LateralM;
        limits.GeometryFlag = observation.Flags is { Length: 1 } f && f[0] <= int.MaxValue ? (int)f[0] : null;
        if (observation.TriangleMatches is { } n) limits.Channels["ams2.gcl.reference_match_count"] = n;
        if (observation.Flags != null) foreach (uint flag in observation.Flags) limits.Channels[$"ams2.gcl.flag.{flag}"] = 1;
        if (observation.MinimumHeightDeltaM is { } min) limits.Channels["ams2.gcl.reference_height_delta_min_m"] = min;
        if (observation.MaximumHeightDeltaM is { } max) limits.Channels["ams2.gcl.reference_height_delta_max_m"] = max;
        if (observation.AiDistanceM is { } distance) limits.Channels["ams2.aiw.horizontal_distance_m"] = distance;
        if (observation.Ai3dDistanceM is { } distance3d) limits.Channels["ams2.aiw.nearest_xyz_distance_m"] = distance3d;
        if (observation.AiXzOnlyDistanceM is { } distanceXz) limits.Channels["ams2.aiw.nearest_xz_distance_m"] = distanceXz;
        if (observation.AiHeightDeltaM is { } height) limits.Channels["ams2.aiw.selected_xyz_height_delta_m"] = height;
        if (observation.AiXzOnlyHeightDeltaM is { } xzHeight) limits.Channels["ams2.aiw.xz_only_height_delta_m"] = xzHeight;
        if (observation.AiSecond3dDistanceM is { } second) limits.Channels["ams2.aiw.second_xyz_segment_distance_m"] = second;
        if (observation.AiProjectionSegmentDiffers is { } differs) limits.Channels["ams2.aiw.xyz_vs_xz_segment_differs"] = differs ? 1 : 0;
        limits.Channels["ams2.geometry.anomaly_count"] = geometry.Anomalies.Count;
    }

    private async Task LoadAsync(string track, string layout, string id, int generation, CancellationToken token)
    {
        Snapshot result;
        try
        {
            await _loadGate.WaitAsync(token).ConfigureAwait(false);
            try { token.ThrowIfCancellationRequested(); result = Load(track, layout, id, token); }
            finally { _loadGate.Release(); }
        }
        catch (OperationCanceledException) { return; }
        catch (InvalidDataException ex) { result = new(id, GeometryLoadStatus.InvalidData, ex.Message); }
        catch (PaintBoothException ex) { result = new(id, ex.Code == "KEYS_MISSING" ? GeometryLoadStatus.KeysMissing : GeometryLoadStatus.Failed, ex.Code); }
        // A corrupt local key/archive must complete the worker with a status, never strand the UI in Loading.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { result = new(id, GeometryLoadStatus.Failed, ex.GetType().Name); }
        lock (_lock)
        {
            if (_disposed || token.IsCancellationRequested || generation != _generation) return;
            if (result.Geometry != null)
            {
                if (_cache.Count >= 4) _cache.Remove(_cache.Keys.First());
                _cache[id] = result;
            }
            Volatile.Write(ref _snapshot, result);
        }
    }
    private Snapshot Load(string track, string layout, string id, CancellationToken token)
    {
        string candidate = string.IsNullOrEmpty(layout) ? track : layout;
        if (string.IsNullOrWhiteSpace(candidate) || candidate.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || candidate.Contains('/') || candidate.Contains('\\') || candidate is "." or "..")
            return new(id, GeometryLoadStatus.LayoutNotFound, "No exact local layout identifier");
        string? root = _findInstall();
        if (root == null || !Directory.Exists(Path.Combine(root, "Pakfiles", "TRACKS"))) return new(id, GeometryLoadStatus.GameNotFound, "AMS2 track directory unavailable");
        string name = candidate + "_Physics.bff";
        var files = Directory.EnumerateFiles(Path.Combine(root, "Pakfiles", "TRACKS"), "*", SearchOption.AllDirectories)
            .Where(p => p.EndsWith("_Physics.bff", StringComparison.OrdinalIgnoreCase)).ToArray();
        var matches = MatchArchiveNames(files, candidate);
        if (matches.Length != 1) return new(id, matches.Length == 0 ? GeometryLoadStatus.LayoutNotFound : GeometryLoadStatus.AmbiguousLayout, "Archive name: " + name);
        if (!PakKeys.Ready) return new(id, GeometryLoadStatus.KeysMissing, "KEYS_MISSING");
        token.ThrowIfCancellationRequested(); string file = matches[0];
        ValidateArchiveEnvelope(file);
        string before; using (var stream = File.OpenRead(file)) before = Convert.ToHexStringLower(SHA256.HashData(stream));
        byte[] aiw, gcl;
        using (var pak = new Ams2Pak(file))
        {
            var a = pak.Entries.Select((e, i) => (e, i)).Where(x => string.Equals(x.e.Ext, "aiw", StringComparison.OrdinalIgnoreCase)).ToArray();
            var g = pak.Entries.Select((e, i) => (e, i)).Where(x => string.Equals(x.e.Ext, "gcl", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (a.Length != 1 || g.Length != 1) throw new InvalidDataException("Expected one exact AIW/GCL pair.");
            foreach (var entry in a.Concat(g))
                if (entry.e.Size > 128 * 1024 * 1024 || entry.e.ZSize > 128 * 1024 * 1024 || entry.e.Pos < 0 || entry.e.Pos + entry.e.ZSize > new FileInfo(file).Length)
                    throw new InvalidDataException("Archive member bounds exceed supported limits.");
            aiw = pak.Read(a[0].i, 64 * 1024 * 1024); token.ThrowIfCancellationRequested(); gcl = pak.Read(g[0].i, 128 * 1024 * 1024);
            if (aiw.Length != a[0].e.Size || gcl.Length != g[0].e.Size) throw new InvalidDataException("Member decoded length mismatch.");
        }
        token.ThrowIfCancellationRequested();
        string after; using (var stream = File.OpenRead(file)) after = Convert.ToHexStringLower(SHA256.HashData(stream));
        if (before != after) throw new InvalidDataException("Archive changed while loading; cache rejected.");
        var geometry = Ams2TrackGeometry.Parse(aiw, gcl, $"AMS2.local:{Path.GetFileName(file)};archive-sha256={before}");
        token.ThrowIfCancellationRequested();
        return new(id, geometry.Anomalies.Count == 0 ? GeometryLoadStatus.Ready : GeometryLoadStatus.ReadyWithAnomalies, string.Join("; ", geometry.Anomalies), geometry);
    }
    /// <summary>Exact name first; only hyphen/underscore substitutions are allowed as a unique fallback.</summary>
    public static string[] MatchArchiveNames(IEnumerable<string> files, string candidate)
    {
        string expected = candidate + "_Physics.bff";
        var paths = files.ToArray();
        var exact = paths.Where(p => string.Equals(Path.GetFileName(p), expected, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (exact.Length > 0) return exact;
        static string Normalize(string value) => value.Replace('-', '_');
        return paths.Where(p => string.Equals(Normalize(Path.GetFileName(p)), Normalize(expected), StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
    }

    private static void ValidateArchiveEnvelope(string file)
    {
        using var stream = File.OpenRead(file);
        if (stream.Length < 0x130 || stream.Length > 256 * 1024 * 1024) throw new InvalidDataException("Unsupported archive length.");
        Span<byte> head = stackalloc byte[0x130]; stream.ReadExactly(head);
        if (!head[..4].SequenceEqual(" KAP"u8)) throw new InvalidDataException("Unsupported archive magic.");
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(head[8..]), toc = BinaryPrimitives.ReadUInt32LittleEndian(head[0x118..]), ext = BinaryPrimitives.ReadUInt32LittleEndian(head[0x120..]);
        if (count == 0 || count > 100_000 || toc < count * 42L || toc > 64 * 1024 * 1024 || 0x130L + toc > stream.Length || ext < 0x308 || ext > 64 * 1024 * 1024)
            throw new InvalidDataException("Invalid archive table bounds.");
    }
    public void ClearCache()
    {
        lock (_lock) { if (_disposed) return; ++_generation; _cancel.Cancel(); _cancel.Dispose(); _cancel = new(); _cache.Clear(); Volatile.Write(ref _snapshot, new("", GeometryLoadStatus.Idle, "")); }
    }
    public void Dispose()
    {
        lock (_lock) { if (_disposed) return; _disposed = true; ++_generation; _cancel.Cancel(); _cancel.Dispose(); _cache.Clear(); Volatile.Write(ref _snapshot, new("", GeometryLoadStatus.Disposed, "")); }
        // The semaphore lives until the last cancelled worker exits; disposing it here could race its finally-release.
    }
}
