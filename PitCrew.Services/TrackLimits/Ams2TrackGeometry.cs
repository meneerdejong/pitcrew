using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace PitCrewSharp.Services.TrackLimits;

/// <summary>Local AI corridor and reference-point cut mesh. Neither is a wheel/penalty rule.</summary>
public sealed class Ams2TrackGeometry
{
    private sealed record Waypoint(Vector3 Position, Vector3 Perpendicular, double Left, double Right, int Previous, int Next, int Branch);
    private readonly record struct Triangle(Vector3 A, Vector3 B, Vector3 C, uint Flag);
    private readonly Waypoint[]? _main;
    private readonly Triangle[]? _triangles;
    private readonly Dictionary<(int, int), List<int>> _bins = new();
    private readonly List<int> _overflow = [];
    public string Source { get; }
    public IReadOnlyList<string> Anomalies { get; }
    public bool HasAiCorridor => _main != null;
    public bool HasCutMesh => _triangles != null;
    public sealed record Observation(double? AiLeftM, double? AiRightM, double? LateralM, double? AiDistanceM,
        uint[]? Flags, int? TriangleMatches, double? MinimumHeightDeltaM, double? MaximumHeightDeltaM,
        double? Ai3dDistanceM, double? AiXzOnlyDistanceM, double? AiHeightDeltaM, double? AiXzOnlyHeightDeltaM,
        double? AiSecond3dDistanceM, bool? AiProjectionSegmentDiffers);

    private Ams2TrackGeometry(Waypoint[]? main, Triangle[]? triangles, string source, List<string> anomalies)
    {
        _main = main; _triangles = triangles; Source = source; Anomalies = anomalies.AsReadOnly();
        if (triangles == null) return;
        long binReferences = 0;
        for (int i = 0; i < triangles.Length; i++)
        {
            var t = triangles[i];
            if (Determinant(t) == 0) continue; // Vertical/degenerate XZ triangles remain valid stored records.
            int x0 = Cell(Math.Min(t.A.X, Math.Min(t.B.X, t.C.X))), x1 = Cell(Math.Max(t.A.X, Math.Max(t.B.X, t.C.X)));
            int z0 = Cell(Math.Min(t.A.Z, Math.Min(t.B.Z, t.C.Z))), z1 = Cell(Math.Max(t.A.Z, Math.Max(t.B.Z, t.C.Z)));
            if (((long)x1 - x0 + 1) * ((long)z1 - z0 + 1) > 4096) { _overflow.Add(i); continue; }
            binReferences += ((long)x1 - x0 + 1) * ((long)z1 - z0 + 1);
            Require(binReferences <= 8_000_000, "Spatial acceleration bounds exceeded.");
            for (int x = x0; x <= x1; x++) for (int z = z0; z <= z1; z++)
            {
                if (!_bins.TryGetValue((x, z), out var list)) _bins[(x, z)] = list = [];
                list.Add(i);
            }
        }
    }

    public static Ams2TrackGeometry Parse(byte[] aiw, byte[] gcl, string archiveIdentity)
    {
        var anomalies = new List<string>(); Waypoint[]? main = null; Triangle[]? triangles = null;
        try { main = ParseAiw(aiw); } catch (Exception ex) when (ex is InvalidDataException or DecoderFallbackException) { anomalies.Add("AIW: " + ex.Message); }
        try { triangles = ParseGcl(gcl); } catch (InvalidDataException ex) { anomalies.Add("GCL: " + ex.Message); }
        if (main == null && triangles == null) throw new InvalidDataException(string.Join("; ", anomalies));
        string source = $"{archiveIdentity};aiw-sha256={Hash(aiw)};gcl-sha256={Hash(gcl)};query=AIW-XYZ-v1,GCL-XZ-allflags-v1";
        return new(main, triangles, source, anomalies);
    }
    public static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static int Cell(double value) => checked((int)Math.Floor(value / 50));
    private static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z) && Math.Abs(v.X) < 10_000_000 && Math.Abs(v.Y) < 10_000_000 && Math.Abs(v.Z) < 10_000_000;
    private static void Require(bool condition, string reason) { if (!condition) throw new InvalidDataException(reason); }

    public Observation Query(Vector3 point)
    {
        if (!Finite(point)) throw new ArgumentOutOfRangeException(nameof(point), "Finite world coordinates required.");
        double? left = null, right = null, lateral = null, aiDistance = null;
        double? distance3d = null, distanceXz = null, heightDelta = null, xzOnlyHeightDelta = null, secondDistance = null;
        bool? projectionDiffers = null;
        if (_main != null)
        {
            double best = double.PositiveInfinity, bestT = 0, second = double.PositiveInfinity;
            double bestXz = double.PositiveInfinity, xzT = 0; int bestIndex = 0, xzIndex = 0;
            for (int i = 0; i < _main.Length; i++)
            {
                var a = _main[i].Position; var b = _main[(i + 1) % _main.Length].Position;
                double dx = b.X - (double)a.X, dy = b.Y - (double)a.Y, dz = b.Z - (double)a.Z;
                double normXz = dx * dx + dz * dz, norm = normXz + dy * dy;
                double dotXz = (point.X - (double)a.X) * dx + (point.Z - (double)a.Z) * dz;
                double blendXz = normXz == 0 ? 0 : Math.Clamp(dotXz / normXz, 0, 1);
                double ex = point.X - (a.X + blendXz * dx), ez = point.Z - (a.Z + blendXz * dz), errorXz = ex * ex + ez * ez;
                if (errorXz < bestXz) { bestXz = errorXz; xzT = blendXz; xzIndex = i; }
                double blend = norm == 0 ? 0 : Math.Clamp((dotXz + (point.Y - (double)a.Y) * dy) / norm, 0, 1);
                ex = point.X - (a.X + blend * dx); ez = point.Z - (a.Z + blend * dz);
                double ey = point.Y - (a.Y + blend * dy), error = ex * ex + ey * ey + ez * ez;
                if (error < best) { second = best; best = error; bestT = blend; bestIndex = i; }
                else if (error < second) second = error;
            }
            var w = _main[bestIndex]; var next = _main[(bestIndex + 1) % _main.Length];
            left = w.Left + bestT * (next.Left - w.Left); right = w.Right + bestT * (next.Right - w.Right);
            double px = w.Perpendicular.X + bestT * (next.Perpendicular.X - w.Perpendicular.X), pz = w.Perpendicular.Z + bestT * (next.Perpendicular.Z - w.Perpendicular.Z);
            double plen = Math.Sqrt(px * px + pz * pz);
            if (plen > 0)
                lateral = ((point.X - (w.Position.X + bestT * (next.Position.X - w.Position.X))) * px + (point.Z - (w.Position.Z + bestT * (next.Position.Z - w.Position.Z))) * pz) / plen;
            double chosenX = w.Position.X + bestT * (next.Position.X - w.Position.X), chosenZ = w.Position.Z + bestT * (next.Position.Z - w.Position.Z);
            aiDistance = Math.Sqrt((point.X - chosenX) * (point.X - chosenX) + (point.Z - chosenZ) * (point.Z - chosenZ));
            distance3d = Math.Sqrt(best); distanceXz = Math.Sqrt(bestXz);
            heightDelta = point.Y - (w.Position.Y + bestT * (next.Position.Y - w.Position.Y));
            xzOnlyHeightDelta = point.Y - (_main[xzIndex].Position.Y + xzT * (_main[(xzIndex + 1) % _main.Length].Position.Y - _main[xzIndex].Position.Y));
            secondDistance = double.IsFinite(second) ? Math.Sqrt(second) : null;
            projectionDiffers = bestIndex != xzIndex;
        }
        if (_triangles == null) return new(left, right, lateral, aiDistance, null, null, null, null, distance3d, distanceXz, heightDelta, xzOnlyHeightDelta, secondDistance, projectionDiffers);
        var hitFlags = new HashSet<uint>(); int matches = 0; double? min = null, max = null;
        void Match(int i)
        {
            var t = _triangles[i]; double determinant = Determinant(t);
            double ax = t.B.X - (double)t.A.X, az = t.B.Z - (double)t.A.Z, bx = t.C.X - (double)t.A.X, bz = t.C.Z - (double)t.A.Z;
            double rx = point.X - (double)t.A.X, rz = point.Z - (double)t.A.Z;
            double u = (rx * bz - rz * bx) / determinant, v = (ax * rz - az * rx) / determinant;
            if (u < 0 || v < 0 || 1 - u - v < 0) return;
            matches++; hitFlags.Add(t.Flag);
            double height = t.A.Y + u * (t.B.Y - t.A.Y) + v * (t.C.Y - t.A.Y), delta = point.Y - height;
            min = min == null ? delta : Math.Min(min.Value, delta); max = max == null ? delta : Math.Max(max.Value, delta);
        }
        if (_bins.TryGetValue((Cell(point.X), Cell(point.Z)), out var candidates)) foreach (var i in candidates) Match(i);
        foreach (var i in _overflow) Match(i);
        return new(left, right, lateral, aiDistance, hitFlags.Order().ToArray(), matches, min, max, distance3d, distanceXz, heightDelta, xzOnlyHeightDelta, secondDistance, projectionDiffers);
    }
    private static double Determinant(Triangle t) => (t.B.X - (double)t.A.X) * (t.C.Z - (double)t.A.Z) - (t.B.Z - (double)t.A.Z) * (t.C.X - (double)t.A.X);

    private static Waypoint[] ParseAiw(byte[] bytes)
    {
        Require(bytes.Length is > 0 and <= 64 * 1024 * 1024, "Unsupported input size.");
        var points = new List<Dictionary<string, double[]>>(); Dictionary<string, double[]>? current = null;
        string section = ""; int declared = -1;
        using var reader = new StringReader(new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF'));
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            line = line.Split("//", 2)[0].Trim(); if (line.StartsWith('[')) { section = line; continue; }
            int eq = line.IndexOf('='); if (eq < 0) continue;
            string key = line[..eq].Trim(), value = line[(eq + 1)..].Trim();
            if (key == "number_waypoints") { Require(int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out declared), "Invalid declared count."); continue; }
            if (section != "[Waypoint]" || !value.StartsWith('(')) continue;
            if (key == "wp_pos") { current = new(); points.Add(current); Require(points.Count <= 200_000, "Too many waypoints."); }
            if (current == null) continue; // [Waypoint] also contains global fog/time tuples before the first wp_pos.
            Require(!current.ContainsKey(key), "Duplicate waypoint field.");
            int end = value.IndexOf(')'); Require(end > 0, "Malformed waypoint tuple.");
            var values = value[1..end].Split(',').Select(x => double.TryParse(x, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && double.IsFinite(n) ? n : throw new InvalidDataException("Nonfinite/invalid AIW value.")).ToArray();
            current![key] = values;
        }
        Require(points.Count > 0 && declared == points.Count, $"Declared count {declared} differs from {points.Count} records.");
        var parsed = new List<Waypoint>();
        foreach (var p in points)
        {
            foreach (var (key, count) in new[] { ("wp_pos", 3), ("wp_perp", 3), ("wp_width", 2), ("wp_dwidth", 2), ("wp_score", 2), ("wp_branchID", 1), ("WP_PTRS", 4) })
                Require(p.TryGetValue(key, out var values) && values.Length == count, "Missing/invalid " + key);
            Require(p["wp_width"].All(x => x >= 0) && p["wp_dwidth"].All(x => x >= 0), "Negative source corridor width retained as anomaly; no absolute/default width applied.");
            Require(p["WP_PTRS"].Concat(p["wp_branchID"]).All(x => x == Math.Truncate(x) && x is >= int.MinValue and <= int.MaxValue), "Nonintegral source links.");
            Vector3 pos = new((float)p["wp_pos"][0], (float)p["wp_pos"][1], (float)p["wp_pos"][2]);
            Vector3 perp = new((float)p["wp_perp"][0], (float)p["wp_perp"][1], (float)p["wp_perp"][2]);
            Require(Finite(pos) && Finite(perp), "Invalid position/perpendicular.");
            parsed.Add(new(pos, perp, p["wp_width"][0], p["wp_width"][1], (int)p["WP_PTRS"][0], (int)p["WP_PTRS"][1], (int)p["wp_branchID"][0]));
        }
        int start = parsed.FindIndex(p => p.Branch == 0); Require(start >= 0, "Missing main branch.");
        var ordered = new List<Waypoint>(); var seen = new HashSet<int>(); int cursor = start;
        while (seen.Add(cursor))
        {
            Require(cursor >= 0 && cursor < parsed.Count && parsed[cursor].Branch == 0, "Main link leaves main branch.");
            var w = parsed[cursor]; ordered.Add(w);
            Require(w.Next >= 0 && w.Next < parsed.Count && parsed[w.Next].Previous == cursor, "Invalid reciprocal link."); cursor = w.Next;
        }
        Require(cursor == start && seen.Count == parsed.Count(x => x.Branch == 0) && seen.Count >= 2, "Main branch is not one closed cycle.");
        return ordered.ToArray();
    }

    private static Triangle[] ParseGcl(byte[] bytes)
    {
        Require(bytes.Length >= 32, "Truncated header.");
        int offset = 0;
        uint U() { Require(offset <= bytes.Length - 4, "Truncated record."); uint x = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset, 4)); offset += 4; return x; }
        float F() { float x = BitConverter.Int32BitsToSingle(unchecked((int)U())); Require(float.IsFinite(x), "Nonfinite value."); return x; }
        Vector3 V() { var v = new Vector3(F(), F(), F()); Require(Finite(v), "Unsupported coordinate range."); return v; }
        Require(U() == 0x10000001, "Unsupported magic."); uint count = U(); float size = F(); _ = V(); uint nx = U(), nz = U();
        Require(size == 100 && nx > 0 && nz > 0 && (ulong)nx * nz <= 1_000_000, "Unsupported grid header.");
        Require(count > 0 && count <= 2_000_000 && 32L + count * 40L <= bytes.Length, "Invalid triangle count/table bounds.");
        var triangles = new Triangle[(int)count];
        for (int i = 0; i < triangles.Length; i++) triangles[i] = new(V(), V(), V(), U());
        var referenced = new bool[triangles.Length]; int cells = 0;
        void ReadCell(int level)
        {
            Require(level <= 2 && ++cells <= 10_000_000, "Unsupported subdivision depth/count.");
            uint refs = U(), mx = U(), mz = U();
            _ = F(); _ = F(); _ = F(); float scale = F();
            Require(Math.Abs(scale - Math.Pow(10, 1 - level)) <= Math.Pow(10, 1 - level) * 1e-6, "Wrong spatial level scale.");
            Require(refs <= count && offset + refs * 4L <= bytes.Length, "Invalid spatial references.");
            for (uint i = 0; i < refs; i++) { uint id = U(); Require(id < count, "Invalid triangle reference."); referenced[(int)id] = true; }
            if (mx == 10 && mz == 10) { Require(level < 2 && refs == 0, "Invalid parent cell."); for (int i = 0; i < 100; i++) ReadCell(level + 1); }
            else Require(mx == 0 && mz == 0, "Unknown subdivision marker.");
        }
        for (ulong i = 0; i < (ulong)nx * nz; i++) ReadCell(0);
        Require(offset == bytes.Length && referenced.All(x => x), "Unconsumed data or omitted triangle references.");
        return triangles;
    }
}
