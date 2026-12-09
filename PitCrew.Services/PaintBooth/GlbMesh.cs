using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace PitCrewSharp.Services.PaintBooth;

/// <summary>
/// The triangles of a car model the Paint Booth built (.glb from the player's own game files: AMS2, Assetto Corsa, BeamNG),
/// for Carlo's drawing of the car. The Paint Booth writes metres, Y up, the nose towards -Z, no node transforms, and leaves the
/// wheels out (AcLibrary.SkipMesh); a node transform is still applied when one is there.
/// </summary>
public sealed class GlbMesh
{
    /// <summary>Nine floats per triangle: x, y, z of its three corners.</summary>
    public float[] Triangles { get; }
    public int TriangleCount => Triangles.Length / 9;
    public float MinX { get; }
    public float MaxX { get; }
    public float MinY { get; }
    public float MaxY { get; }
    public float MinZ { get; }
    public float MaxZ { get; }

    private GlbMesh(float[] tris)
    {
        Triangles = tris;
        MinX = MinY = MinZ = float.MaxValue;
        MaxX = MaxY = MaxZ = float.MinValue;
        for (int i = 0; i < tris.Length; i += 3)
        {
            MinX = Math.Min(MinX, tris[i]); MaxX = Math.Max(MaxX, tris[i]);
            MinY = Math.Min(MinY, tris[i + 1]); MaxY = Math.Max(MaxY, tris[i + 1]);
            MinZ = Math.Min(MinZ, tris[i + 2]); MaxZ = Math.Max(MaxZ, tris[i + 2]);
        }
    }

    /// <summary>At most this many triangles are read (a 380,000-vertex AMS2 body is about 600,000); a model above it is thinned.</summary>
    public const int MaxTriangles = 1_500_000;

    public static GlbMesh Load(string path)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length < 20 || BitConverter.ToUInt32(bytes, 0) != 0x46546C67) throw new InvalidDataException("not a .glb");
        int jsonLen = BitConverter.ToInt32(bytes, 12);
        using var doc = JsonDocument.Parse(new ReadOnlyMemory<byte>(bytes, 20, jsonLen));
        int binStart = 20 + jsonLen + 8;
        var root = doc.RootElement;
        var views = root.GetProperty("bufferViews");
        var accessors = root.GetProperty("accessors");
        var meshes = root.GetProperty("meshes");

        // Each mesh once, with the transform of the node that holds it (identity when the node has none)
        var meshTransforms = new List<(int Mesh, float[] M)>();
        if (root.TryGetProperty("nodes", out var nodes))
        {
            var children = new HashSet<int>();
            foreach (var n in nodes.EnumerateArray())
                if (n.TryGetProperty("children", out var ch)) foreach (var c in ch.EnumerateArray()) children.Add(c.GetInt32());
            for (int i = 0; i < nodes.GetArrayLength(); i++)
                if (!children.Contains(i)) Walk(nodes, i, Identity(), meshTransforms, 0);
        }
        else
            for (int m = 0; m < meshes.GetArrayLength(); m++) meshTransforms.Add((m, Identity()));

        var tris = new List<float>(1 << 20);
        foreach (var (meshIndex, m) in meshTransforms)
        {
            foreach (var prim in meshes[meshIndex].GetProperty("primitives").EnumerateArray())
            {
                if (prim.TryGetProperty("mode", out var mode) && mode.GetInt32() != 4) continue;
                var pos = ReadVec3(bytes, binStart, views, accessors[prim.GetProperty("attributes").GetProperty("POSITION").GetInt32()]);
                int[] idx = prim.TryGetProperty("indices", out var ie)
                    ? ReadIndices(bytes, binStart, views, accessors[ie.GetInt32()])
                    : Sequence(pos.Length / 3);
                for (int t = 0; t + 2 < idx.Length; t += 3)
                    for (int k = 0; k < 3; k++)
                    {
                        int v = idx[t + k] * 3;
                        if (v + 2 >= pos.Length) { tris.RemoveRange(tris.Count - k * 3, k * 3); goto nextTriangle; }
                        float x = pos[v], y = pos[v + 1], z = pos[v + 2];
                        tris.Add(m[0] * x + m[4] * y + m[8] * z + m[12]);
                        tris.Add(m[1] * x + m[5] * y + m[9] * z + m[13]);
                        tris.Add(m[2] * x + m[6] * y + m[10] * z + m[14]);
                        if (k == 2 && tris.Count / 9 >= MaxTriangles) goto done;
                    }
                    nextTriangle:;
            }
        }
        done:
        if (tris.Count < 9 * 50) throw new InvalidDataException("the model has almost no triangles");
        return new GlbMesh(tris.ToArray());
    }

    private static void Walk(JsonElement nodes, int i, float[] parent, List<(int, float[])> output, int depth)
    {
        if (depth > 32) return;
        var n = nodes[i];
        var m = Multiply(parent, LocalMatrix(n));
        if (n.TryGetProperty("mesh", out var mesh)) output.Add((mesh.GetInt32(), m));
        if (n.TryGetProperty("children", out var ch))
            foreach (var c in ch.EnumerateArray()) Walk(nodes, c.GetInt32(), m, output, depth + 1);
    }

    private static float[] LocalMatrix(JsonElement n)
    {
        if (n.TryGetProperty("matrix", out var mat)) { var a = new float[16]; int i = 0; foreach (var v in mat.EnumerateArray()) a[i++] = v.GetSingle(); return a; }
        float[] t = { 0, 0, 0 }, s = { 1, 1, 1 }, r = { 0, 0, 0, 1 };
        if (n.TryGetProperty("translation", out var te)) { int i = 0; foreach (var v in te.EnumerateArray()) t[i++] = v.GetSingle(); }
        if (n.TryGetProperty("scale", out var se)) { int i = 0; foreach (var v in se.EnumerateArray()) s[i++] = v.GetSingle(); }
        if (n.TryGetProperty("rotation", out var re)) { int i = 0; foreach (var v in re.EnumerateArray()) r[i++] = v.GetSingle(); }
        float x = r[0], y = r[1], z = r[2], w = r[3];
        // Column-major, as glTF: rotation times scale, then the translation
        return new[]
        {
            (1 - 2 * (y * y + z * z)) * s[0], (2 * (x * y + z * w)) * s[0], (2 * (x * z - y * w)) * s[0], 0,
            (2 * (x * y - z * w)) * s[1], (1 - 2 * (x * x + z * z)) * s[1], (2 * (y * z + x * w)) * s[1], 0,
            (2 * (x * z + y * w)) * s[2], (2 * (y * z - x * w)) * s[2], (1 - 2 * (x * x + y * y)) * s[2], 0,
            t[0], t[1], t[2], 1,
        };
    }

    private static float[] Identity() => new float[] { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1 };

    private static float[] Multiply(float[] a, float[] b)
    {
        var r = new float[16];
        for (int c = 0; c < 4; c++)
            for (int row = 0; row < 4; row++)
                r[c * 4 + row] = a[row] * b[c * 4] + a[4 + row] * b[c * 4 + 1] + a[8 + row] * b[c * 4 + 2] + a[12 + row] * b[c * 4 + 3];
        return r;
    }

    private static int[] Sequence(int n) { var a = new int[n]; for (int i = 0; i < n; i++) a[i] = i; return a; }

    private static (int Offset, int Stride) View(JsonElement views, JsonElement acc, int binStart, int elementSize)
    {
        var view = views[acc.GetProperty("bufferView").GetInt32()];
        int offset = binStart + (view.TryGetProperty("byteOffset", out var vo) ? vo.GetInt32() : 0)
                     + (acc.TryGetProperty("byteOffset", out var ao) ? ao.GetInt32() : 0);
        int stride = view.TryGetProperty("byteStride", out var bs) ? bs.GetInt32() : elementSize;
        return (offset, stride);
    }

    private static float[] ReadVec3(byte[] b, int binStart, JsonElement views, JsonElement acc)
    {
        if (acc.GetProperty("componentType").GetInt32() != 5126) throw new InvalidDataException("positions are not floats");
        int count = acc.GetProperty("count").GetInt32();
        var (offset, stride) = View(views, acc, binStart, 12);
        var r = new float[count * 3];
        for (int i = 0; i < count; i++)
        {
            int o = offset + i * stride;
            if (o + 12 > b.Length) break;
            r[i * 3] = BitConverter.ToSingle(b, o);
            r[i * 3 + 1] = BitConverter.ToSingle(b, o + 4);
            r[i * 3 + 2] = BitConverter.ToSingle(b, o + 8);
        }
        return r;
    }

    private static int[] ReadIndices(byte[] b, int binStart, JsonElement views, JsonElement acc)
    {
        int type = acc.GetProperty("componentType").GetInt32();
        int size = type switch { 5121 => 1, 5123 => 2, 5125 => 4, _ => throw new InvalidDataException("index type") };
        int count = acc.GetProperty("count").GetInt32();
        var (offset, stride) = View(views, acc, binStart, size);
        var r = new int[count];
        for (int i = 0; i < count; i++)
        {
            int o = offset + i * stride;
            if (o + size > b.Length) break;
            r[i] = size switch { 1 => b[o], 2 => BitConverter.ToUInt16(b, o), _ => (int)BitConverter.ToUInt32(b, o) };
        }
        return r;
    }
}
