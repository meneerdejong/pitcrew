using System.Text;

namespace PitCrewSharp.Services.PaintBooth;

public sealed record Kn5Texture(string Name, int Offset, int Size);

public sealed class Kn5Material
{
    public string Name = "";
    public string Shader = "";
    public Dictionary<string, string> Textures = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class Kn5Mesh
{
    public string Path = "";
    public int Material;
    public bool Visible = true;
    public float[] Position = [];     // xyz, already in car space (all parent transforms applied)
    public float[] Normal = [];
    public float[] Uv = [];           // uv as stored (v is usually in -1..0)
    public float[]? Uv2;              // optional second layout (BeamNG models carry two)
    public int[] Index = [];          // triangle corner indices (also used by the other game readers)
}

/// <summary>
/// Leest het .kn5-model van Assetto Corsa (open, onversleuteld formaat; alleen data.acd is versleuteld en dat hebben we niet nodig).
/// Ondersteund: versie 6 (Kunos en de meeste mods). Oudere versie-5-bestanden worden met een duidelijke melding geweigerd.
/// Achter het model staat bij sommige mods extra (beveiligings)data; die wordt genegeerd.
/// </summary>
public sealed class Kn5File
{
    public int Version;
    public byte[] Data = [];
    public List<Kn5Texture> Textures = [];
    public List<Kn5Material> Materials = [];
    public List<Kn5Mesh> Meshes = [];

    private int _p;

    public static Kn5File Load(string path)
    {
        var f = new Kn5File { Data = File.ReadAllBytes(path) };
        f.Parse(System.IO.Path.GetFileName(path));
        return f;
    }

    public byte[]? TextureBytes(string name)
    {
        var t = Textures.FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        return t == null ? null : Data.AsSpan(t.Offset, t.Size).ToArray();
    }

    private int I32() { var v = BitConverter.ToInt32(Data, _p); _p += 4; return v; }
    private float F32() { var v = BitConverter.ToSingle(Data, _p); _p += 4; return v; }
    private string Str()
    {
        var n = I32();
        if (n < 0 || n > 4096 || _p + n > Data.Length) throw new InvalidDataException("bad string");
        var s = Encoding.UTF8.GetString(Data, _p, n); _p += n; return s;
    }

    private void Parse(string fileName)
    {
        try
        {
            if (Data.Length < 16 || Encoding.ASCII.GetString(Data, 0, 6) != "sc6969") throw new PaintBoothException($"{fileName} is not a KN5 model.", "BAD_KN5");
            _p = 6;
            Version = I32();
            if (Version < 6)
                throw new PaintBoothException($"{fileName}: this car uses an older model format (KN5 version {Version}), which PaintBooth cannot read yet.", "KN5_VERSION");
            if (Version > 5) I32();
            var tex = I32();
            for (int i = 0; i < tex; i++)
            {
                I32();
                var name = Str();
                var size = I32();
                if (size < 0 || _p + size > Data.Length) throw new InvalidDataException("bad texture size");
                Textures.Add(new Kn5Texture(name, _p, size));
                _p += size;
            }
            var mats = I32();
            for (int i = 0; i < mats; i++)
            {
                var m = new Kn5Material { Name = Str(), Shader = Str() };
                _p += 2;
                if (Version > 4) I32();
                var props = I32();
                for (int k = 0; k < props; k++) { Str(); F32(); _p += 36; }
                var texCount = I32();
                for (int k = 0; k < texCount; k++)
                {
                    var sampler = Str(); I32(); var tname = Str();
                    m.Textures[sampler] = tname;
                }
                Materials.Add(m);
            }
            Node("", Identity());
        }
        catch (PaintBoothException) { throw; }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or IndexOutOfRangeException or OverflowException)
        {
            throw new PaintBoothException($"{fileName}: could not read the model ({ex.Message}).", "BAD_KN5");
        }
    }

    // 4x4 matrices as stored: row-major, row vectors (v' = v * M)
    private static float[] Identity() => [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];

    private static float[] Mul(float[] a, float[] b)
    {
        var r = new float[16];
        for (int i = 0; i < 4; i++)
            for (int j = 0; j < 4; j++)
            {
                float s = 0;
                for (int k = 0; k < 4; k++) s += a[i * 4 + k] * b[k * 4 + j];
                r[i * 4 + j] = s;
            }
        return r;
    }

    private void Node(string parentPath, float[] parentWorld)
    {
        var type = I32();
        var name = Str();
        var children = I32();
        _p += 1;                                            // active
        var path = parentPath + "/" + name;
        var world = parentWorld;
        switch (type)
        {
            case 1:
            {
                var m = new float[16];
                for (int i = 0; i < 16; i++) m[i] = F32();
                world = Mul(m, parentWorld);
                break;
            }
            case 2:
            {
                _p += 1;                                    // cast shadow
                bool visible = Data[_p] != 0; _p += 1;
                _p += 1;                                    // transparent
                var vc = I32();
                if (vc < 0 || _p + (long)vc * 44 > Data.Length) throw new InvalidDataException("bad vertex count");
                var pos = new float[vc * 3]; var nrm = new float[vc * 3]; var uv = new float[vc * 2];
                for (int v = 0; v < vc; v++)
                {
                    float x = F32(), y = F32(), z = F32(), nx = F32(), ny = F32(), nz = F32(), u = F32(), w = F32();
                    _p += 12;                               // tangent
                    pos[3 * v] = x * world[0] + y * world[4] + z * world[8] + world[12];
                    pos[3 * v + 1] = x * world[1] + y * world[5] + z * world[9] + world[13];
                    pos[3 * v + 2] = x * world[2] + y * world[6] + z * world[10] + world[14];
                    nrm[3 * v] = nx * world[0] + ny * world[4] + nz * world[8];
                    nrm[3 * v + 1] = nx * world[1] + ny * world[5] + nz * world[9];
                    nrm[3 * v + 2] = nx * world[2] + ny * world[6] + nz * world[10];
                    uv[2 * v] = u; uv[2 * v + 1] = w;
                }
                var ic = I32();
                if (ic < 0 || _p + (long)ic * 2 > Data.Length) throw new InvalidDataException("bad index count");
                var idx = new int[ic];
                for (int k = 0; k < ic; k++) idx[k] = BitConverter.ToUInt16(Data, _p + 2 * k);
                _p += ic * 2;
                var mat = I32();
                _p += 4 + 4 + 4 + 12 + 4 + 1;               // layer, lod in/out, bounding sphere, renderable
                Meshes.Add(new Kn5Mesh { Path = path, Material = mat, Visible = visible, Position = pos, Normal = nrm, Uv = uv, Index = idx });
                break;
            }
            case 3:
            {
                // skinned meshes (drivers, some animated parts): read past them; they are always at the end of the tree
                _p += 3;
                var bones = I32();
                for (int b = 0; b < bones; b++) { Str(); _p += 64; }
                var vc = I32();
                _p += vc * 76;
                var ic = I32();
                _p += ic * 2;
                I32();
                _p += 12;
                break;
            }
            default:
                throw new InvalidDataException($"unknown node type {type}");
        }
        for (int c = 0; c < children; c++) Node(path, world);
    }
}
