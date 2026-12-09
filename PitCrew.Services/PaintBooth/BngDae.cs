using System.Globalization;
using System.Xml.Linq;

namespace PitCrewSharp.Services.PaintBooth;

public sealed class DaeInput
{
    public string Semantic = "";
    public int Set = -1;
    public int Offset;
    public string Source = "";
}

public sealed class DaePrim
{
    public string Material = "";
    public List<DaeInput> Inputs = [];
    public int Stride;
    public int[] P = [];               // triangulated corners, Stride ints per corner
}

public sealed class DaeGeometry
{
    public string Id = "";
    public string Name = "";
    public Dictionary<string, (float[] Data, int Stride)> Sources = new();
    public Dictionary<string, string> VertexPosition = new();     // <vertices id> -> position source id
    public List<DaePrim> Prims = [];
}

public sealed class DaeInstance
{
    public string Node = "";
    public string Geometry = "";
    public double[] World = [];        // 4x4, row-major, for column vectors (p' = M * p)
    public Dictionary<string, string> Bind = new();               // material symbol -> material id
}

/// <summary>
/// Leest een Collada-model (.dae) zoals BeamNG die meelevert: materialen, geometrie (triangles / polylist) en de
/// visual scene met de matrices per onderdeel. Bewust klein: alleen wat PaintBooth voor een 3D-voorbeeld nodig heeft.
/// </summary>
public sealed class DaeModel
{
    public string Up = "Y_UP";
    public Dictionary<string, string> Materials = new();          // id -> name
    public Dictionary<string, DaeGeometry> Geometries = new();
    public List<DaeInstance> Instances = [];

    private static readonly XNamespace C = "http://www.collada.org/2005/11/COLLADASchema";

    public static DaeModel Load(Stream s)
    {
        var doc = XDocument.Load(s, LoadOptions.None);
        var root = doc.Root ?? throw new PaintBoothException("Empty model file.", "BAD_DAE");
        var m = new DaeModel { Up = (string?)root.Element(C + "asset")?.Element(C + "up_axis") ?? "Y_UP" };
        foreach (var mat in root.Element(C + "library_materials")?.Elements(C + "material") ?? [])
            m.Materials[(string?)mat.Attribute("id") ?? ""] = (string?)mat.Attribute("name") ?? "";
        foreach (var g in root.Element(C + "library_geometries")?.Elements(C + "geometry") ?? [])
        {
            var mesh = g.Element(C + "mesh");
            if (mesh == null) continue;
            var geo = new DaeGeometry { Id = (string?)g.Attribute("id") ?? "", Name = (string?)g.Attribute("name") ?? "" };
            foreach (var src in mesh.Elements(C + "source"))
            {
                var fa = src.Element(C + "float_array");
                var acc = src.Element(C + "technique_common")?.Element(C + "accessor");
                if (fa == null || acc == null) continue;
                geo.Sources[(string?)src.Attribute("id") ?? ""] = (ParseFloats(fa.Value, (int?)fa.Attribute("count") ?? 0), (int?)acc.Attribute("stride") ?? 1);
            }
            foreach (var v in mesh.Elements(C + "vertices"))
                foreach (var i in v.Elements(C + "input"))
                    if ((string?)i.Attribute("semantic") == "POSITION")
                        geo.VertexPosition[(string?)v.Attribute("id") ?? ""] = ((string?)i.Attribute("source") ?? "").TrimStart('#');
            foreach (var t in mesh.Elements().Where(e => e.Name == C + "triangles" || e.Name == C + "polylist"))
            {
                var prim = new DaePrim { Material = (string?)t.Attribute("material") ?? "" };
                foreach (var i in t.Elements(C + "input"))
                {
                    var input = new DaeInput
                    {
                        Semantic = (string?)i.Attribute("semantic") ?? "", Offset = (int?)i.Attribute("offset") ?? 0,
                        Set = (int?)i.Attribute("set") ?? -1, Source = ((string?)i.Attribute("source") ?? "").TrimStart('#'),
                    };
                    prim.Inputs.Add(input);
                }
                prim.Stride = prim.Inputs.Count == 0 ? 1 : prim.Inputs.Max(i => i.Offset) + 1;
                var p = ParseInts(t.Element(C + "p")?.Value ?? "");
                if (t.Name == C + "polylist")
                {
                    var vc = ParseInts(t.Element(C + "vcount")?.Value ?? "");
                    var outp = new List<int>(p.Length);
                    int pos = 0;
                    foreach (var n in vc)
                    {
                        for (int k = 1; k < n - 1; k++)
                            foreach (var c in new[] { 0, k, k + 1 })
                                for (int a = 0; a < prim.Stride; a++) outp.Add(p[(pos + c) * prim.Stride + a]);
                        pos += n;
                    }
                    p = outp.ToArray();
                }
                prim.P = p;
                geo.Prims.Add(prim);
            }
            m.Geometries[geo.Id] = geo;
        }
        foreach (var scene in root.Element(C + "library_visual_scenes")?.Elements(C + "visual_scene") ?? [])
            foreach (var n in scene.Elements(C + "node")) m.Walk(n, Identity());
        return m;
    }

    private static double[] Identity() => [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];

    private static double[] Mul(double[] a, double[] b)
    {
        var r = new double[16];
        for (int i = 0; i < 4; i++)
            for (int j = 0; j < 4; j++)
            {
                double s = 0;
                for (int k = 0; k < 4; k++) s += a[i * 4 + k] * b[k * 4 + j];
                r[i * 4 + j] = s;
            }
        return r;
    }

    private void Walk(XElement node, double[] parent)
    {
        var world = parent;
        var mat = node.Element(C + "matrix");
        if (mat != null)
        {
            var v = mat.Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(x => double.Parse(x, CultureInfo.InvariantCulture)).ToArray();
            if (v.Length == 16) world = Mul(parent, v);
        }
        foreach (var ig in node.Elements(C + "instance_geometry"))
        {
            var inst = new DaeInstance { Node = (string?)node.Attribute("name") ?? "", Geometry = ((string?)ig.Attribute("url") ?? "").TrimStart('#'), World = world };
            foreach (var im in ig.Descendants(C + "instance_material"))
                inst.Bind[(string?)im.Attribute("symbol") ?? ""] = ((string?)im.Attribute("target") ?? "").TrimStart('#');
            Instances.Add(inst);
        }
        foreach (var c in node.Elements(C + "node")) Walk(c, world);
    }

    private static float[] ParseFloats(string text, int expected)
    {
        var list = new List<float>(expected > 0 ? expected : 1024);
        var span = text.AsSpan();
        int i = 0;
        while (i < span.Length)
        {
            while (i < span.Length && char.IsWhiteSpace(span[i])) i++;
            int start = i;
            while (i < span.Length && !char.IsWhiteSpace(span[i])) i++;
            if (i > start) list.Add(float.Parse(span[start..i], NumberStyles.Float, CultureInfo.InvariantCulture));
        }
        return list.ToArray();
    }

    private static int[] ParseInts(string text)
    {
        var list = new List<int>(1024);
        var span = text.AsSpan();
        int i = 0;
        while (i < span.Length)
        {
            while (i < span.Length && char.IsWhiteSpace(span[i])) i++;
            int start = i;
            while (i < span.Length && !char.IsWhiteSpace(span[i])) i++;
            if (i > start) list.Add(int.Parse(span[start..i], NumberStyles.Integer, CultureInfo.InvariantCulture));
        }
        return list.ToArray();
    }

    /// <summary>Een primitive als losse vertex-arrays (posities al door de node-matrix, normalen zonder verplaatsing) en indices.</summary>
    public static Kn5Mesh? Flatten(DaeGeometry geo, DaePrim prim, double[] world, int uvIndex, int altIndex, string path, int materialId)
    {
        var pos = prim.Inputs.FirstOrDefault(i => i.Semantic == "VERTEX");
        if (pos == null || !geo.VertexPosition.TryGetValue(pos.Source, out var posSrcId) || !geo.Sources.TryGetValue(posSrcId, out var posSrc)) return null;
        var nrm = prim.Inputs.FirstOrDefault(i => i.Semantic == "NORMAL");
        var uvs = prim.Inputs.Where(i => i.Semantic == "TEXCOORD").OrderBy(i => i.Set < 0 ? int.MaxValue : i.Set).ToList();
        var uvIn = uvs.Count == 0 ? null : uvs[Math.Min(uvIndex, uvs.Count - 1)];
        var alt = uvs.Count == 0 ? null : uvs[Math.Min(altIndex, uvs.Count - 1)];
        (float[] Data, int Stride)? altSrc = alt != null && geo.Sources.TryGetValue(alt.Source, out var asrc) ? asrc : null;
        (float[] Data, int Stride)? nrmSrc = nrm != null && geo.Sources.TryGetValue(nrm.Source, out var ns) ? ns : null;
        (float[] Data, int Stride)? uvSrc = uvIn != null && geo.Sources.TryGetValue(uvIn.Source, out var us) ? us : null;

        var corners = prim.P.Length / prim.Stride;
        var map = new Dictionary<(int, int, int), int>();
        var outPos = new List<float>(); var outNrm = new List<float>(); var outUv = new List<float>(); var outAlt = new List<float>();
        var index = new int[corners];
        for (int c = 0; c < corners; c++)
        {
            int pi = prim.P[c * prim.Stride + pos.Offset];
            int ni = nrm != null ? prim.P[c * prim.Stride + nrm.Offset] : -1;
            int ui = uvIn != null ? prim.P[c * prim.Stride + uvIn.Offset] : -1;
            int ai = alt != null ? prim.P[c * prim.Stride + alt.Offset] : -1;
            if (!map.TryGetValue((pi, ni, ui * 1000003 + ai), out var v))
            {
                v = outPos.Count / 3;
                map[(pi, ni, ui * 1000003 + ai)] = v;
                double x = posSrc.Data[pi * posSrc.Stride], y = posSrc.Data[pi * posSrc.Stride + 1], z = posSrc.Data[pi * posSrc.Stride + 2];
                outPos.Add((float)(world[0] * x + world[1] * y + world[2] * z + world[3]));
                outPos.Add((float)(world[4] * x + world[5] * y + world[6] * z + world[7]));
                outPos.Add((float)(world[8] * x + world[9] * y + world[10] * z + world[11]));
                if (nrmSrc is { } nn && ni >= 0)
                {
                    double nx = nn.Data[ni * nn.Stride], ny = nn.Data[ni * nn.Stride + 1], nz = nn.Data[ni * nn.Stride + 2];
                    outNrm.Add((float)(world[0] * nx + world[1] * ny + world[2] * nz));
                    outNrm.Add((float)(world[4] * nx + world[5] * ny + world[6] * nz));
                    outNrm.Add((float)(world[8] * nx + world[9] * ny + world[10] * nz));
                }
                else { outNrm.Add(0); outNrm.Add(0); outNrm.Add(1); }
                if (uvSrc is { } uu && ui >= 0) { outUv.Add(uu.Data[ui * uu.Stride]); outUv.Add(uu.Data[ui * uu.Stride + 1]); }
                else { outUv.Add(0); outUv.Add(0); }
                if (altSrc is { } aa && ai >= 0) { outAlt.Add(aa.Data[ai * aa.Stride]); outAlt.Add(aa.Data[ai * aa.Stride + 1]); }
                else { outAlt.Add(0); outAlt.Add(0); }
            }
            index[c] = v;
        }
        return new Kn5Mesh { Path = path, Material = materialId, Position = outPos.ToArray(), Normal = outNrm.ToArray(), Uv = outUv.ToArray(), Uv2 = alt == null ? null : outAlt.ToArray(), Index = index };
    }
}
