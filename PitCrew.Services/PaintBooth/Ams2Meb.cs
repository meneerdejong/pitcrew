using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace PitCrewSharp.Services.PaintBooth;

/// <summary>Een triangelgroep van een mesh: het materiaalpad en de indexen (3 per driehoek).</summary>
public sealed record MebGroup(string Material, ushort[] Faces);

/// <summary>De gelezen inhoud van één .meb-bestand.</summary>
public sealed class Meb
{
    public string Name = "";
    public int NVerts;
    public float[] Positions = [];
    public float[]? Normals;
    public Dictionary<int, float[]> UvSets = new();
    public List<MebGroup> Groups = new();
}

public sealed record UvCandidate(int Sidx, double Frac, double Area);

/// <summary>
/// Leest de .meb-meshes van AMS2 (formaatnotities van Nenkai/PCarsTools) en schrijft er een glTF (.glb) van.
/// Dit is een 1-op-1 port van app/server/meb.js van PaintBooth; de uitkomst moet bytes-gelijk zijn.
/// </summary>
public static class Ams2Meb
{
    // ---- naam-hash: de sleutel die de X-coördinaat van de posities verbergt ----
    private static (uint, uint, uint) Mix32(uint a, uint b, uint c)
    {
        unchecked
        {
            a = a - b - c; a ^= c >> 13;
            b = b - c - a; b ^= a << 8;
            c = c - a - b; c ^= b >> 13;
            a = a - b - c; a ^= c >> 12;
            b = b - c - a; b ^= a << 16;
            c = c - a - b; c ^= b >> 5;
            a = a - b - c; a ^= c >> 3;
            b = b - c - a; b ^= a << 10;
            c = c - a - b; c ^= b >> 15;
        }
        return (a, b, c);
    }

    public static uint Hash32NoCase(string str)
    {
        var k = str.ToUpperInvariant().Select(ch => (uint)ch).ToArray();
        int length = k.Length, len = length, p = 0;
        uint a = 0x9e3779b9, b = 0x9e3779b9, c = 0;
        unchecked
        {
            while (len >= 12)
            {
                a += k[p + 3] + (k[p + 2] << 8) + (k[p + 1] << 16) + (k[p] << 24);
                b += k[p + 7] + (k[p + 6] << 8) + (k[p + 5] << 16) + (k[p + 4] << 24);
                c += k[p + 11] + (k[p + 10] << 8) + (k[p + 9] << 16) + (k[p + 8] << 24);
                (a, b, c) = Mix32(a, b, c);
                p += 12; len -= 12;
            }
            c += (uint)length;
            var r = k[p..];
            if (len >= 11) c += r[10] << 24;
            if (len >= 10) c += r[9] << 16;
            if (len >= 9) c += r[8] << 8;
            if (len >= 8) b += r[7] << 24;
            if (len >= 7) b += r[6] << 16;
            if (len >= 6) b += r[5] << 8;
            if (len >= 5) b += r[4];
            if (len >= 4) a += r[3] << 24;
            if (len >= 3) a += r[2] << 16;
            if (len >= 2) a += r[1] << 8;
            if (len >= 1) a += r[0];
        }
        (a, b, c) = Mix32(a, b, c);
        return c;
    }

    // Zelfde uitdrukking als in het spel (en in meb.js): een vaste xor-waarde uit wat wiskundefuncties.
    private static readonly uint BaseXor = unchecked((uint)(
        (int)Math.Floor(Math.Log10(1.49) * 1000)
        | ((int)Math.Floor(Math.Tan(0.418) * 500) << 8)
        | ((int)Math.Floor(Math.Cos(1.3561) * 1000) << 16)
        | (((int)Math.Floor(Math.Sin(0.74) * 100) + (int)Math.Floor(Math.Sin(0.45) * 100)) << 24)));

    /// <summary>Alleen voor de test die de constante vergelijkt met die van meb.js.</summary>
    public static uint BaseXorValue => BaseXor;

    private static uint Rol(uint v, int n) { n &= 31; return n == 0 ? v : (v << n) | (v >> (32 - n)); }

    private const int FmtUnknown = 0, FmtTypeless4 = 1, FmtFloat4 = 2, FmtSint4 = 4, FmtD32S8 = 20;
    private const int SemPosition = 0, SemNormal = 2, SemTexcoord = 3;

    private static int IndexOfZero(byte[] buf, int from) => Array.IndexOf(buf, (byte)0, from);

    /// <summary>fileName is de naam van de meb zelf (bijvoorbeeld "xyz_body_loda.meb"): hij is deel van de sleutel.</summary>
    public static Meb Parse(byte[] buf, string fileName)
    {
        var key = Hash32NoCase(System.IO.Path.GetFileName(fileName));
        uint ver = BitConverter.ToUInt32(buf, 0);
        int minor = (int)((ver >> 22) & 63);
        int pos = 4;
        bool hasBones = buf[pos] != 0;
        pos += minor switch { 2 => 1, 4 => 4, 5 => 4, 6 => 8, >= 7 => 8, _ => 0 };
        int end = IndexOfZero(buf, pos);
        var name = Encoding.Latin1.GetString(buf, pos, end - pos);
        pos = end + 1;
        if (minor >= 4) pos = (pos + 3) & ~3;
        int nverts = BitConverter.ToInt32(buf, pos), nstreams = BitConverter.ToInt32(buf, pos + 4), nidx = BitConverter.ToInt32(buf, pos + 8);
        pos += 12 + 16 + 24;
        if (hasBones && minor >= 2)
        {
            int nb = BitConverter.ToInt32(buf, pos);
            pos += 8;
            for (int i = 0; i < nb; i++) { end = IndexOfZero(buf, pos); pos = end + 1; }
            pos = (pos + 3) & ~3;
            pos += 0x30 * nb;
        }
        int n = nverts;
        var streams = new List<(int Fmt, int Sem, int Sidx, int Off, int Size)>();
        for (int si = 0; si < nstreams; si++)
        {
            int fmt = BitConverter.ToInt32(buf, pos), sem = BitConverter.ToInt32(buf, pos + 4), sidx = BitConverter.ToInt32(buf, pos + 8);
            pos += 12;
            int size = fmt switch
            {
                FmtD32S8 or FmtFloat4 => 12 * n,
                FmtSint4 => 4 * n,
                FmtTypeless4 => 8 * n,
                FmtUnknown => 4 * n,
                _ => throw new PaintBoothException($"{fileName}: unknown vertex stream format {fmt}"),
            };
            streams.Add((fmt, sem, sidx, pos, size));
            pos += size;
        }
        var pst = streams.Count > 0 ? streams[0] : default;
        if (streams.Count == 0 || pst.Sem != SemPosition) throw new PaintBoothException($"{fileName}: first stream is not POSITION");
        var positions = new float[3 * n];
        for (int i = 0; i < n; i++)
        {
            float x;
            if (pst.Fmt == FmtD32S8)
            {
                uint raw = BitConverter.ToUInt32(buf, pst.Off + 12 * i);
                uint cx = unchecked((key ^ BaseXor) ^ (uint)i);
                x = BitConverter.UInt32BitsToSingle(raw ^ Rol(cx, i % 32));
            }
            else x = BitConverter.ToSingle(buf, pst.Off + 12 * i);
            positions[3 * i] = x;
            positions[3 * i + 1] = BitConverter.ToSingle(buf, pst.Off + 12 * i + 4);
            positions[3 * i + 2] = BitConverter.ToSingle(buf, pst.Off + 12 * i + 8);
        }
        float[]? normals = null;
        var nst = streams.FirstOrDefault(s => s.Sem == SemNormal && s.Fmt == FmtFloat4);
        if (nst != default)
        {
            normals = new float[3 * n];
            for (int i = 0; i < 3 * n; i++) normals[i] = BitConverter.ToSingle(buf, nst.Off + 4 * i);
        }
        var uvSets = new Dictionary<int, float[]>();
        foreach (var s in streams)
        {
            if (s.Sem == SemTexcoord && s.Fmt == FmtTypeless4)
            {
                var a = new float[2 * n];
                for (int i = 0; i < 2 * n; i++) a[i] = BitConverter.ToSingle(buf, s.Off + 4 * i);
                uvSets[s.Sidx] = a;
            }
        }
        // triangelgroepen: materiaalpad, (a), aantal driehoeken, 3 * u16 indexen, daarna ~44 bytes per-groep-data
        var groups = new List<MebGroup>();
        var lower = (byte[])buf.Clone();
        for (int i = 0; i < lower.Length; i++) if (lower[i] >= (byte)'A' && lower[i] <= (byte)'Z') lower[i] += 32;
        var needle = Encoding.Latin1.GetBytes("vehicles\\");
        int p = pos;
        for (int gi = 0; gi < nidx; gi++)
        {
            end = IndexOfZero(buf, p);
            if (end < 0) break;
            var material = Encoding.Latin1.GetString(buf, p, end - p);
            int q = end + 1;
            if (minor >= 4) q = (q + 3) & ~3;
            int tris = BitConverter.ToInt32(buf, q + 4);
            q += 8;
            if (tris < 0 || q + 6L * tris > buf.Length) break;
            var faces = new ushort[3 * tris];
            for (int i = 0; i < faces.Length; i++) faces[i] = BitConverter.ToUInt16(buf, q + 2 * i);
            groups.Add(new MebGroup(material, faces));
            int from = q + 6 * tris;
            int next = from <= lower.Length ? lower.AsSpan(from).IndexOf(needle) : -1;
            if (next < 0) break;
            p = from + next;
        }
        return new Meb { Name = name, NVerts = n, Positions = positions, Normals = normals, UvSets = uvSets, Groups = groups };
    }

    private static bool IsPaint(string m) => m.Contains("PAINT", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Elke UV-set die de livery-indeling kan zijn (blijft binnen 0..1 op de verftriangels en beslaat echt oppervlak),
    /// beste gok eerst. Auto's hebben er meerdere (livery, tegelend detail, licht ...); de gebruiker kan in de app wisselen.
    /// </summary>
    public static List<UvCandidate> RankLiveryUVs(Meb meb)
    {
        var list = new List<UvCandidate>();
        foreach (var (sidx, uv) in meb.UvSets)
        {
            long count = 0, inside = 0;
            double minU = 9e9, maxU = -9e9, minV = 9e9, maxV = -9e9;
            foreach (var g in meb.Groups)
            {
                if (!IsPaint(g.Material)) continue;
                foreach (var idx in g.Faces)
                {
                    double u = uv[2 * idx], v = uv[2 * idx + 1];
                    count++;
                    if (u >= -0.001 && u <= 1.001 && v >= -0.001 && v <= 1.001) inside++;
                    if (u < minU) minU = u; if (u > maxU) maxU = u; if (v < minV) minV = v; if (v > maxV) maxV = v;
                }
            }
            if (count == 0) continue;
            double frac = (double)inside / count, area = Math.Max(0, maxU - minU) * Math.Max(0, maxV - minV);
            if (frac >= 0.9 && area >= 0.15) list.Add(new UvCandidate(sidx, Math.Round(frac, 3, MidpointRounding.AwayFromZero), Math.Round(area, 3, MidpointRounding.AwayFromZero)));
        }
        list = list.OrderByDescending(c => c.Area).ToList();          // stabiel, zoals Array.sort in JS
        int two = list.FindIndex(c => c.Sidx == 2 && c.Frac >= 0.98 && c.Area >= 0.25);
        if (two > 0) { var c2 = list[two]; list.RemoveAt(two); list.Insert(0, c2); }
        return list;
    }

    // ---- glb ----
    private static (double[] Color, bool Alpha) MaterialFor(string name)
    {
        var n = name.ToUpperInvariant();
        if (n.Contains("CARBON")) return ([0.08, 0.08, 0.09, 1], false);
        if (n.Contains("PLASTIC")) return ([0.15, 0.15, 0.16, 1], false);
        if (n.Contains("PAINT")) return ([0.85, 0.85, 0.87, 1], false);
        if (n.Contains("WINDOW") || n.Contains("GLASS")) return ([0.25, 0.35, 0.45, 0.35], true);
        if (n.Contains("LIGHT")) return ([0.9, 0.9, 0.7, 1], false);
        return ([0.4, 0.4, 0.42, 1], false);
    }

    /// <summary>Een getal precies zoals JSON.stringify het schrijft (decimaal tot 1e-6 en onder 1e21, daarbuiten met e-notatie).</summary>
    private static string JsNumber(double d)
    {
        if (d == 0) return "0";                                         // ook -0
        var s = d.ToString("R", CultureInfo.InvariantCulture);
        int e = s.IndexOfAny(['E', 'e']);
        if (e < 0) return s;
        var mant = s[..e];
        int exp = int.Parse(s[(e + 1)..], CultureInfo.InvariantCulture);
        bool neg = mant.StartsWith('-');
        mant = mant.TrimStart('-');
        int point = mant.IndexOf('.');
        var digits = mant.Replace(".", "");
        if (point < 0) point = mant.Length;
        int n = point + exp;                                            // plaats van de komma ten opzichte van het eerste cijfer
        string body;
        if (n > 21 || n <= -6)
        {
            int exp10 = n - 1;
            body = digits[0] + (digits.Length > 1 ? "." + digits[1..] : "") + "e" + (exp10 >= 0 ? "+" : "-") + Math.Abs(exp10);
        }
        else if (n <= 0) body = "0." + new string('0', -n) + digits;
        else if (n >= digits.Length) body = digits + new string('0', n - digits.Length);
        else body = digits[..n] + "." + digits[n..];
        return neg ? "-" + body : body;
    }

    private static string Num(double d) => JsNumber(d);
    private static string NumF(float f) => JsNumber(f);

    /// <summary>parts: naam + mesh; uvSets: welke UV-sets erin komen (max 4). De spelruimte is linkshandig: X spiegelen en de winding omdraaien.</summary>
    public static byte[] BuildGlb(IReadOnlyList<(string Name, Meb Meb)> parts, IReadOnlyList<int> uvSetsIn)
    {
        var uvSets = uvSetsIn.Take(4).ToArray();
        var chunks = new List<byte[]>();
        int total = 0;
        var views = new List<string>();
        var accessors = new List<string>();
        var meshes = new List<string>();
        var nodes = new List<string>();
        var materials = new List<string>();
        var matIndex = new Dictionary<string, int>();

        int AddView(byte[] data, int target)
        {
            int pad = (4 - total % 4) % 4;
            if (pad > 0) { chunks.Add(new byte[pad]); total += pad; }
            views.Add($"{{\"buffer\":0,\"byteOffset\":{total},\"byteLength\":{data.Length}{(target > 0 ? ",\"target\":" + target : "")}}}");
            chunks.Add(data); total += data.Length;
            return views.Count - 1;
        }
        int AddAcc(int view, int componentType, int count, string type, float[]? min = null, float[]? max = null)
        {
            var extra = min != null && max != null
                ? $",\"min\":[{string.Join(",", min.Select(NumF))}],\"max\":[{string.Join(",", max.Select(NumF))}]" : "";
            accessors.Add($"{{\"bufferView\":{view},\"componentType\":{componentType},\"count\":{count},\"type\":\"{type}\"{extra}}}");
            return accessors.Count - 1;
        }
        static byte[] Bytes(float[] a) { var b = new byte[a.Length * 4]; Buffer.BlockCopy(a, 0, b, 0, b.Length); return b; }
        static byte[] BytesU16(ushort[] a) { var b = new byte[a.Length * 2]; Buffer.BlockCopy(a, 0, b, 0, b.Length); return b; }

        foreach (var (name, meb) in parts)
        {
            int n = meb.NVerts;
            var pos = new float[3 * n];
            var nrm = new float[3 * n];
            var uvArrays = uvSets.Select(_ => new float[2 * n]).ToArray();
            float[] min = [float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity], max = [float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity];
            var srcs = uvSets.Select(k => meb.UvSets.TryGetValue(k, out var a) ? a : null).ToArray();
            for (int i = 0; i < n; i++)
            {
                pos[3 * i] = -meb.Positions[3 * i]; pos[3 * i + 1] = meb.Positions[3 * i + 1]; pos[3 * i + 2] = meb.Positions[3 * i + 2];
                for (int k = 0; k < 3; k++) { min[k] = Math.Min(min[k], pos[3 * i + k]); max[k] = Math.Max(max[k], pos[3 * i + k]); }
                if (meb.Normals != null) { nrm[3 * i] = -meb.Normals[3 * i]; nrm[3 * i + 1] = meb.Normals[3 * i + 1]; nrm[3 * i + 2] = meb.Normals[3 * i + 2]; }
                else nrm[3 * i + 1] = 1;
                for (int k = 0; k < srcs.Length; k++)
                    if (srcs[k] != null) { uvArrays[k][2 * i] = srcs[k]![2 * i]; uvArrays[k][2 * i + 1] = srcs[k]![2 * i + 1]; }
            }
            int pv = AddView(Bytes(pos), 34962), nv = AddView(Bytes(nrm), 34962);
            var uvAccessors = uvArrays.Select(arr => AddAcc(AddView(Bytes(arr), 34962), 5126, n, "VEC2")).ToArray();
            int pa = AddAcc(pv, 5126, n, "VEC3", min, max), na = AddAcc(nv, 5126, n, "VEC3");
            var primitives = new List<string>();
            foreach (var g in meb.Groups)
            {
                var mname = g.Material.Replace('\\', '/');
                mname = mname[(mname.LastIndexOf('/') + 1)..];
                if (!matIndex.ContainsKey(mname))
                {
                    var (c, alpha) = MaterialFor(mname);
                    materials.Add($"{{\"name\":{Json(mname)},\"pbrMetallicRoughness\":{{\"baseColorFactor\":[{string.Join(",", c.Select(Num))}],\"metallicFactor\":0.2,\"roughnessFactor\":0.5}},\"doubleSided\":true{(alpha ? ",\"alphaMode\":\"BLEND\"" : "")}}}");
                    matIndex[mname] = materials.Count - 1;
                }
                var f = new ushort[g.Faces.Length];
                for (int t = 0; t < g.Faces.Length; t += 3) { f[t] = g.Faces[t]; f[t + 1] = g.Faces[t + 2]; f[t + 2] = g.Faces[t + 1]; }
                int iv = AddView(BytesU16(f), 34963);
                int ia = AddAcc(iv, 5123, f.Length, "SCALAR");
                var attrs = new StringBuilder($"\"POSITION\":{pa},\"NORMAL\":{na}");
                for (int k = 0; k < uvAccessors.Length; k++) attrs.Append($",\"TEXCOORD_{k}\":{uvAccessors[k]}");
                primitives.Add($"{{\"attributes\":{{{attrs}}},\"indices\":{ia},\"material\":{matIndex[mname]}}}");
            }
            meshes.Add($"{{\"name\":{Json(name)},\"primitives\":[{string.Join(",", primitives)}]}}");
            nodes.Add($"{{\"name\":{Json(name)},\"mesh\":{meshes.Count - 1}}}");
        }
        int padEnd = (4 - total % 4) % 4;
        if (padEnd > 0) { chunks.Add(new byte[padEnd]); total += padEnd; }
        var bin = new byte[total];
        int off = 0;
        foreach (var c in chunks) { Buffer.BlockCopy(c, 0, bin, off, c.Length); off += c.Length; }
        var json = "{\"asset\":{\"version\":\"2.0\",\"generator\":\"livery-paint car library\"},\"scene\":0,\"scenes\":[{\"nodes\":["
            + string.Join(",", Enumerable.Range(0, nodes.Count)) + "]}],\"nodes\":[" + string.Join(",", nodes)
            + "],\"meshes\":[" + string.Join(",", meshes) + "],\"materials\":[" + string.Join(",", materials)
            + "],\"accessors\":[" + string.Join(",", accessors) + "],\"bufferViews\":[" + string.Join(",", views)
            + "],\"buffers\":[{\"byteLength\":" + bin.Length + "}]}";
        var jsonBytes = Encoding.UTF8.GetBytes(json).ToList();
        while (jsonBytes.Count % 4 != 0) jsonBytes.Add(0x20);
        using var ms = new MemoryStream();
        void U32(uint v) { Span<byte> s = stackalloc byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(s, v); ms.Write(s); }
        U32(0x46546C67); U32(2); U32((uint)(12 + 8 + jsonBytes.Count + 8 + bin.Length));
        U32((uint)jsonBytes.Count); U32(0x4E4F534A); ms.Write(jsonBytes.ToArray());
        U32((uint)bin.Length); U32(0x004E4942); ms.Write(bin);
        return ms.ToArray();
    }

    /// <summary>Een JSON-tekenreeks zoals JSON.stringify die schrijft (alleen ASCII-veilig hier: namen zijn ASCII).</summary>
    private static string Json(string s)
    {
        var sb = new StringBuilder("\"");
        foreach (var ch in s)
        {
            switch (ch)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (ch < 0x20) sb.Append("\\u").Append(((int)ch).ToString("x4"));
                    else sb.Append(ch);
                    break;
            }
        }
        return sb.Append('"').ToString();
    }
}
