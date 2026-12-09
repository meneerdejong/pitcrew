using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace PitCrewSharp.Services.PaintBooth;

/// <summary>Een fout met een code die PaintBooth in de browser kan tonen (bijvoorbeeld KEYS_MISSING).</summary>
public sealed class PaintBoothException : Exception
{
    public string Code { get; }

    public PaintBoothException(string message, string code = "ERROR") : base(message) => Code = code;
}

/// <summary>
/// De sleuteltabel voor de .bff-archieven van AMS2. Die zit bewust NIET in PitCrew: hij staat in het
/// open-source PCarsTools van Nenkai (MIT). PaintBooth haalt hem één keer op de pc van de gebruiker op,
/// nadat die daar in de browser om gevraagd heeft, en bewaart hem in %LocalAppData%\PitCrew\PaintBooth\keys.json.
/// </summary>
public static class PakKeys
{
    private const string SourceUrl = "https://raw.githubusercontent.com/Nenkai/PCarsTools/master/PCarsTools/Encryption/BPakFileEncryption.cs";
    private static byte[][]? _keys;

    public static string FilePath => Path.Combine(PaintBoothPaths.Root, "keys.json");

    public static bool Ready => _keys != null || File.Exists(FilePath);

    public static byte[][] Load()
    {
        if (_keys != null) return _keys;
        if (!File.Exists(FilePath))
            throw new PaintBoothException("The keys for the game files have not been set up yet. Use 'Set up' in PaintBooth.", "KEYS_MISSING");
        using var doc = JsonDocument.Parse(File.ReadAllText(FilePath));
        _keys = doc.RootElement.GetProperty("keys").EnumerateArray()
            .Select(k => k.EnumerateArray().Select(b => (byte)b.GetInt32()).ToArray()).ToArray();
        return _keys;
    }

    /// <summary>Haalt de tabel op uit het PCarsTools-project en schrijft hem weg. Geeft het aantal sleutels terug.</summary>
    public static async Task<int> DownloadAsync(HttpClient http, CancellationToken token = default)
    {
        var src = await http.GetStringAsync(SourceUrl, token);
        var start = src.IndexOf("_keys_PC2AndAbove = new", StringComparison.Ordinal);
        if (start < 0) throw new PaintBoothException("The PCarsTools source layout changed; cannot find the key table.", "KEYS_FORMAT");
        var ends = new[] { src.IndexOf("private readonly static", start + 10, StringComparison.Ordinal), src.IndexOf("public enum", start + 10, StringComparison.Ordinal) }
            .Where(i => i > 0).ToArray();
        var block = ends.Length > 0 ? src[start..ends.Min()] : src[start..];
        var keys = System.Text.RegularExpressions.Regex.Matches(block, @"new byte\[\]\s*\{([^}]*)\}")
            .Select(m => System.Text.RegularExpressions.Regex.Matches(m.Groups[1].Value, "0x([0-9A-Fa-f]{2})")
                .Select(h => Convert.ToInt32(h.Groups[1].Value, 16)).ToArray()).ToArray();
        if (keys.Length != 32) throw new PaintBoothException($"Expected 32 keys, found {keys.Length}. Nothing was written.", "KEYS_FORMAT");
        Directory.CreateDirectory(PaintBoothPaths.Root);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(new { _source = "Nenkai/PCarsTools, PC2AndAbove key set (as published in that project)", keys }));
        _keys = null;
        return keys.Length;
    }
}

/// <summary>Waar PaintBooth zijn bestanden bewaart.</summary>
public static class PaintBoothPaths
{
    public static string Root =>
        Environment.GetEnvironmentVariable("PITCREW_PAINTBOOTH_DIR") is { Length: > 0 } o
            ? o
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PitCrew", "PaintBooth");

    public static string Cache => Path.Combine(Root, "cars");
    public static string DirFile => Path.Combine(Root, "ams2.dir.txt");
}

/// <summary>RC4 en de naamtabel-cijfer (RC6-achtig) van de .bff-archieven.</summary>
internal static class PakCrypto
{
    public static byte[] Deobfuscate(byte[] key)
    {
        var end = Array.IndexOf(key, (byte)0);
        var x = end >= 0 ? key[..end] : (byte[])key.Clone();
        ReadOnlySpan<byte> xr = [0xAC, 0xC7, 0x91];
        int t = 0, i = 0;
        while (i + 1 < x.Length)
        {
            var a = (byte)(xr[t % 3] ^ x[i]); t++;
            var b = (byte)(xr[t % 3] ^ x[i + 1]); t++;
            x[i] = b; x[i + 1] = a; i += 2;
        }
        while (i < x.Length) { x[i] ^= xr[t % 3]; t++; i++; }
        return x;
    }

    public static byte[] Rc4(byte[] key, byte[] data)
    {
        var s = new byte[256];
        for (int i = 0; i < 256; i++) s[i] = (byte)i;
        int j = 0;
        for (int i = 0; i < 256; i++)
        {
            j = (j + s[i] + key[i % key.Length]) & 255;
            (s[i], s[j]) = (s[j], s[i]);
        }
        var result = new byte[data.Length];
        int a = 0, b = 0;
        for (int n = 0; n < data.Length; n++)
        {
            a = (a + 1) & 255; b = (b + s[a]) & 255;
            (s[a], s[b]) = (s[b], s[a]);
            result[n] = (byte)(data[n] ^ s[(s[a] + s[b]) & 255]);
        }
        return result;
    }

    private static uint Rol(uint v, int n) { n &= 31; return n == 0 ? v : (v << n) | (v >> (32 - n)); }
    private static uint Ror(uint v, int n) { n &= 31; return n == 0 ? v : (v >> n) | (v << (32 - n)); }

    private static readonly uint[] SK = [0xbb9fcbf5, 0xb296fa98, 0xdd9ccbdb, 0x96c2e3f2, 0x93e8dcf3, 0xbadbbc99, 0xcc9acd89, 0xaae9bc98, 0xa8f9a8c5, 0xb6d8fbd0, 0xc6cea888, 0];
    private const int Rounds = 30, Ks = 44, Fac = Rounds * 2 + 4;

    private static uint[] Schedule()
    {
        var tk = new uint[Ks];
        int y = 0;
        for (int x = 0; x < Ks; x += 4)
        {
            var c = SK[y++];
            tk[x] = (c >> 8) & 255; tk[x + 1] = (c >> 24) & 255; tk[x + 2] = c & 255; tk[x + 3] = (c >> 16) & 255;
        }
        var s = new uint[64];
        s[0] = 0xB7E15163;
        for (int x = 1; x < Rounds * 2 + 4; x++) s[x] = unchecked(s[x - 1] + 0x9E3779B9);
        uint a = 0, b = 0;
        int i = 0, j = 0;
        for (int x = 1; x <= 3 * Math.Max(Ks, Fac); x++)
        {
            a = Rol(unchecked(s[i] + a + b), 3); s[i] = a;
            var kr = tk[j];
            if (x <= Ks) kr ^= (0xAEB3F79Au >> ((j % 4) * 8)) & 255;
            b = Rol(unchecked(kr + a + b), (int)((a + b) & 31)); tk[j] = b;
            i = (i + 1) % Fac; j = (j + 1) % Ks;
        }
        return s;
    }

    /// <summary>Ontsleutelt de naamtabel (blokken van 16 bytes).</summary>
    public static byte[] ScribeDecrypt(byte[] buf)
    {
        var s = Schedule();
        int n = buf.Length >> 2;
        var w = new uint[n];
        for (int i = 0; i < n; i++) w[i] = BitConverter.ToUInt32(buf, i * 4);
        unchecked
        {
            for (int x = 0; x + 3 < n; x += 4)
            {
                uint k0 = w[x], k1 = w[x + 1], k2 = w[x + 2], k3 = w[x + 3];
                k2 -= s[Rounds * 2 + 3];
                k0 -= s[Rounds * 2 + 2];
                for (int i = Rounds; i >= 1; i--)
                {
                    var kr = k3; k3 = k2; k2 = k1; k1 = k0; k0 = kr;
                    var a = Rol(k3 * ((k3 << 1) + 1), 2);
                    var b = Rol(k1 * ((k1 << 1) + 1), 2);
                    k2 = Ror(k2 - s[(i << 1) + 1], (int)(b & 31)) ^ a;
                    k0 = Ror(k0 - s[i << 1], (int)(a & 31)) ^ b;
                }
                k3 -= s[1];
                k1 -= s[0];
                w[x] = k0; w[x + 1] = k1; w[x + 2] = k2; w[x + 3] = k3;
            }
        }
        var result = new byte[n * 4];
        for (int i = 0; i < n; i++) BitConverter.TryWriteBytes(result.AsSpan(i * 4), w[i]);
        return result;
    }
}

/// <summary>Leest een .bff-archief van AMS2 (alleen lezen: er wordt nooit iets aan spelbestanden veranderd).</summary>
public sealed class Ams2Pak : IDisposable
{
    public sealed record Entry(long Pos, uint ZSize, uint Size, byte Type, string Ext);

    private readonly FileStream _file;
    private readonly byte[] _key;
    private readonly int _count;
    private readonly int _tocSize, _extSize;
    private string[]? _names;

    public string Path { get; }
    public Entry[] Entries { get; }

    public Ams2Pak(string path)
    {
        Path = path;
        _file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.RandomAccess);
        var head = new byte[0x130];
        ReadAt(0, head);
        if (Encoding.Latin1.GetString(head, 0, 4) != " KAP")
            throw new PaintBoothException($"{System.IO.Path.GetFileName(path)} is not a PAK archive");
        _count = (int)BitConverter.ToUInt32(head, 8);
        _tocSize = (int)BitConverter.ToUInt32(head, 0x118);
        _extSize = (int)BitConverter.ToUInt32(head, 0x120);
        var raw = new byte[_tocSize];
        ReadAt(0x130, raw);
        byte[]? key = null, toc = null;
        foreach (var k in PakKeys.Load())
        {
            var candidate = PakCrypto.Deobfuscate(k);
            var t = PakCrypto.Rc4(candidate, raw);
            if (t[14] == 0 && t[15] == 0) { key = candidate; toc = t; break; }
        }
        if (key == null || toc == null)
            throw new PaintBoothException($"{System.IO.Path.GetFileName(path)}: none of the known keys fit (unsupported archive version?)");
        _key = key;
        Entries = new Entry[_count];
        for (int i = 0; i < _count; i++)
        {
            var o = i * 42;
            Entries[i] = new Entry(
                (long)BitConverter.ToUInt64(toc, o + 8),
                BitConverter.ToUInt32(toc, o + 16),
                BitConverter.ToUInt32(toc, o + 20),
                toc[o + 32],
                Encoding.Latin1.GetString(toc, o + 38, 4).TrimEnd('\0'));
        }
    }

    private int ReadAt(long pos, byte[] buffer)
    {
        _file.Position = pos;
        int total = 0;
        while (total < buffer.Length)
        {
            int n = _file.Read(buffer, total, buffer.Length - total);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }

    public string[] Names
    {
        get
        {
            if (_names != null) return _names;
            long baseOffset = 0x130 + _tocSize + 0x308;
            int n = (_extSize - 0x308 + 15) & ~15;
            var buf = new byte[(n + 15) & ~15];                      // aan het eind van het bestand met nullen aangevuld
            ReadAt(baseOffset, buf);
            var t = PakCrypto.ScribeDecrypt(buf);
            var names = new string[_count];
            for (int i = 0; i < _count; i++)
            {
                var off = (long)BitConverter.ToUInt64(t, i * 16);
                int pos = (int)(off - baseOffset);
                int len = t[pos];
                names[i] = Encoding.Latin1.GetString(t, pos + 1, len).Replace('\\', '/');
            }
            return _names = names;
        }
    }

    /// <summary>De ontsleutelde en uitgepakte inhoud van onderdeel i.</summary>
    public byte[] Read(int i, int maxDecodedBytes = int.MaxValue)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxDecodedBytes);
        var e = Entries[i];
        if (e.Size > maxDecodedBytes || (e.Type == 0 && e.ZSize > maxDecodedBytes))
            throw new DecodedSizeLimitException();
        var raw = new byte[e.ZSize];
        ReadAt(e.Pos, raw);
        var data = PakCrypto.Rc4(_key, raw);
        if (e.Type == 0) return data;
        if (e.Type == 1)
            return DecodeCompressed(data, maxDecodedBytes);
        throw new PaintBoothException($"entry {Names[i]} uses compression type {e.Type} (not supported)");
    }

    /// <summary>Decode the two compression wrappers used by PAK members, with a hard decoded-byte limit.</summary>
    public static byte[] DecodeCompressed(byte[] data, int maxDecodedBytes = int.MaxValue)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxDecodedBytes);
        try { return Inflate(new ZLibStream(new MemoryStream(data, writable: false), CompressionMode.Decompress), maxDecodedBytes); }
        catch (InvalidDataException) { return Inflate(new DeflateStream(new MemoryStream(data, writable: false), CompressionMode.Decompress), maxDecodedBytes); }
    }

    // Separate from InvalidDataException: reaching the byte limit must never retry with another decompressor.
    private sealed class DecodedSizeLimitException() : IOException("Decoded PAK member exceeds the requested byte limit.");

    private static byte[] Inflate(Stream s, int maxDecodedBytes)
    {
        using (s)
        {
            using var ms = new MemoryStream();
            var buffer = new byte[(int)Math.Min(81920L, (long)maxDecodedBytes + 1)];
            int read;
            while ((read = s.Read(buffer)) != 0)
            {
                if (ms.Length + read > maxDecodedBytes) throw new DecodedSizeLimitException();
                ms.Write(buffer, 0, read);
            }
            return ms.ToArray();
        }
    }

    /// <summary>Indexen van alle onderdelen waarvan de naam bij het patroon past.</summary>
    public List<int> Find(System.Text.RegularExpressions.Regex pattern)
    {
        var names = Names;
        var result = new List<int>();
        for (int i = 0; i < names.Length; i++) if (pattern.IsMatch(names[i])) result.Add(i);
        return result;
    }

    public void Dispose() => _file.Dispose();
}
