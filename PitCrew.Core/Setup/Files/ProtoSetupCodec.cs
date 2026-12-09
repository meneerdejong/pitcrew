using System.Globalization;

namespace PitCrewSharp.Core.Setup.Files;

/// <summary>
/// AC EVO saves a setup (<c>Documents\ACE\Car Setups\&lt;car&gt;\&lt;track&gt;\*.carsetup</c>) as protobuf with no
/// published schema. This walks the wire format: every float and whole number becomes a value named by its field path,
/// <c>2[1].2.1</c> = the second field 2, in it field 2, in that field 1; a packed list of floats gets <c>[i]</c> per item.
/// Floats are four bytes wherever they sit, so writing one never moves another byte. What a path means (the MX-5 Cup:
/// <c>2[n].1</c> looks like the spring of wheel n, <c>4[n].1</c> its pressure in psi) is not mapped yet: that wants a
/// setup saved in the game before and after one known click.
/// </summary>
internal static class ProtoSetupCodec
{
    private const int MaxDepth = 16;

    internal static List<SetupValue> Read(byte[] data)
    {
        var values = new List<SetupValue>();
        if (!TryWalk(data, 0, data.Length, "", values, 0))
            throw new SetupFormatException("Assetto Corsa EVO: the file is not a setup this reader knows.");
        return values;
    }

    private static bool TryWalk(byte[] b, int from, int to, string path, List<SetupValue> values, int depth)
    {
        if (depth > MaxDepth) return false;
        // First pass: is this a message at all, and which fields repeat (those get an index in the path).
        var fields = new List<(int Field, int Wire, int Start, int Length)>();
        int i = from;
        while (i < to)
        {
            if (!TryVarint(b, ref i, to, out var key)) return false;
            int field = (int)(key >> 3), wire = (int)(key & 7);
            if (field == 0) return false;
            int start = i;
            switch (wire)
            {
                case 0: if (!TryVarint(b, ref i, to, out _)) return false; break;
                case 1: i += 8; break;
                case 5: i += 4; break;
                case 2:
                    if (!TryVarint(b, ref i, to, out var n) || n > (ulong)(to - i)) return false;
                    start = i; i += (int)n; break;
                default: return false;
            }
            if (i > to) return false;
            fields.Add((field, wire, start, i - start));
        }

        var count = fields.GroupBy(f => f.Field).ToDictionary(g => g.Key, g => g.Count());
        var seen = new Dictionary<int, int>();
        var local = new List<SetupValue>();
        foreach (var (field, wire, start, length) in fields)
        {
            int nth = seen.GetValueOrDefault(field);
            seen[field] = nth + 1;
            var seg = count[field] > 1 ? $"{field}[{nth}]" : $"{field}";
            var p = path.Length == 0 ? seg : $"{path}.{seg}";
            switch (wire)
            {
                case 5:
                    local.Add(Float(p, b, start));
                    break;
                case 0:
                {
                    int at = start;
                    TryVarint(b, ref at, to, out var v);
                    local.Add(new SetupValue
                    {
                        Key = p, Raw = v.ToString(CultureInfo.InvariantCulture), Kind = SetupValueKind.Number,
                        Start = start, Length = at - start, Encoding = ValueEncoding.Varint,
                    });
                    break;
                }
                case 2:
                    // Text (a name), a nested message, or a packed list of floats, in that order of belief.
                    if (length > 0 && IsText(b, start, length)) break;
                    var nested = new List<SetupValue>();
                    if (TryWalk(b, start, start + length, p, nested, depth + 1)) local.AddRange(nested);
                    else if (length % 4 == 0)
                        for (int k = 0; k < length / 4; k++) local.Add(Float($"{p}[{k}]", b, start + 4 * k));
                    break;
            }
        }
        values.AddRange(local);
        return true;
    }

    private static SetupValue Float(string key, byte[] b, int at) => new()
    {
        Key = key, Raw = BitConverter.ToSingle(b, at).ToString("R", CultureInfo.InvariantCulture),
        Kind = SetupValueKind.Number, Start = at, Length = 4, Encoding = ValueEncoding.Float32,
    };

    private static bool IsText(byte[] b, int start, int length)
    {
        for (int k = start; k < start + length; k++)
            if (b[k] < 0x20 || b[k] > 0x7e) return false;
        return true;
    }

    private static bool TryVarint(byte[] b, ref int i, int to, out ulong value)
    {
        value = 0;
        for (int shift = 0; shift < 64; shift += 7)
        {
            if (i >= to) return false;
            byte c = b[i++];
            value |= (ulong)(c & 0x7f) << shift;
            if (c < 0x80) return true;
        }
        return false;
    }

    internal static byte[] Varint(ulong v)
    {
        var outp = new List<byte>();
        do
        {
            byte c = (byte)(v & 0x7f);
            v >>= 7;
            outp.Add(v != 0 ? (byte)(c | 0x80) : c);
        } while (v != 0);
        return outp.ToArray();
    }
}
