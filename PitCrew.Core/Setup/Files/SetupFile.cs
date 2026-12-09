using System.Globalization;
using System.Text;

namespace PitCrewSharp.Core.Setup.Files;

/// <summary>The kinds of setup file PitCrew can read and write.</summary>
public enum SetupFormat
{
    /// <summary>Assetto Corsa: <c>[SECTION]</c> blocks with <c>VALUE=</c>, clicks or physical units per car.</summary>
    AcIni,
    /// <summary>Assetto Corsa Competizione: JSON, every number a click of the garage list.</summary>
    AccJson,
    /// <summary>Le Mans Ultimate (rFactor 2 family): <c>NameSetting=step//shown</c>, commented when on the default.</summary>
    LmuSvm,
    /// <summary>Richard Burns Rally: a Lisp-like list of sections with key/value pairs in physical units.</summary>
    RbrLsp,
    /// <summary>BeamNG.drive vehicle configuration (.pc): JSON with parts and the tuning <c>vars</c>.</summary>
    BeamNgPc,
    /// <summary>Assetto Corsa EVO: protobuf without a published schema; values are named by their field path.</summary>
    AcEvoProto,
}

public enum SetupValueKind { Number, Text, Bool }

/// <summary>One value in a setup file, with where it sits in the file so it can be replaced without touching the rest.</summary>
public sealed class SetupValue
{
    /// <summary>
    /// Stable name of the value inside its file: <c>CAMBER_LF</c> (AC), <c>basicSetup.tyres.tyrePressure[0]</c> (ACC),
    /// <c>SUSPENSION/FrontAntiSwaySetting</c> (LMU), <c>Drive/FrontDiffMaxTorque</c> (RBR), <c>vars.$camber_F</c> (BeamNG),
    /// <c>2[0].1</c> (AC EVO field path). A name that repeats in one section gets <c>#2</c>, <c>#3</c>.
    /// </summary>
    public required string Key { get; init; }

    /// <summary>The value as the file holds it (for JSON text: without the quotes).</summary>
    public required string Raw { get; init; }

    public SetupValueKind Kind { get; init; }

    /// <summary>What the game shows for it, when the file says (LMU: the part after <c>//</c>, "60 N/mm").</summary>
    public string? Shown { get; init; }

    /// <summary>LMU writes a setting on its default commented out; writing it un-comments the line.</summary>
    public bool IsDefault { get; init; }

    /// <summary>The setting this is in PitCrew's terms, where known.</summary>
    public SetupParam? Param { get; init; }
    public Axle Axle { get; init; }

    public double? Number =>
        Kind == SetupValueKind.Number && double.TryParse(Raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;

    // Where the value sits (byte offsets in the original file).
    internal int Start { get; init; }
    internal int Length { get; init; }
    /// <summary>LMU: the "//" before a commented setting (-1: none).</summary>
    internal int CommentStart { get; init; } = -1;
    /// <summary>LMU: the "//shown" after the value (-1: none); it is dropped when the value changes, so it cannot lie.</summary>
    internal int ShownStart { get; init; } = -1;
    internal int ShownLength { get; init; }
    /// <summary>AC EVO: the value is a 4-byte float, a varint or a JSON string.</summary>
    internal ValueEncoding Encoding { get; init; }

    public override string ToString() => $"{Key}={Raw}" + (Shown is { Length: > 0 } ? $" ({Shown})" : "") + (IsDefault ? " [default]" : "");
}

internal enum ValueEncoding { Text, JsonString, Float32, Varint }

public sealed class SetupFormatException(string message) : Exception(message);

/// <summary>
/// A setup file as the game wrote it. Values can be read and changed; <see cref="ToBytes"/> gives the file back with only
/// the changed values replaced, every other byte as it was (so an unchanged file comes back identical).
/// </summary>
public sealed class SetupFile
{
    private readonly byte[] _original;
    private readonly Dictionary<string, SetupValue> _byKey;
    private readonly Dictionary<string, string> _changes = new(StringComparer.Ordinal);

    internal SetupFile(SetupFormat format, byte[] original, List<SetupValue> values)
    {
        Format = format;
        _original = original;
        Values = values;
        _byKey = new Dictionary<string, SetupValue>(StringComparer.OrdinalIgnoreCase);
        foreach (var v in values) _byKey.TryAdd(v.Key, v);
    }

    public SetupFormat Format { get; }
    public string Game => SetupFiles.GameName(Format);
    public string? Path { get; init; }
    public string Car { get; init; } = "";
    public string Track { get; init; } = "";
    public string Name { get; init; } = "";

    public IReadOnlyList<SetupValue> Values { get; }
    public bool HasChanges => _changes.Count > 0;
    public IReadOnlyDictionary<string, string> Changes => _changes;

    public SetupValue? Find(string key) => _byKey.GetValueOrDefault(key);

    /// <summary>The value now: the change when there is one, otherwise what the file holds.</summary>
    public string? Get(string key) =>
        _byKey.TryGetValue(key, out var v) ? _changes.GetValueOrDefault(v.Key) ?? v.Raw : null;

    /// <summary>The values of one PitCrew setting (all wheels / axles), for Carlo.</summary>
    public IEnumerable<SetupValue> Of(SetupParam p) => Values.Where(v => v.Param == p);

    public void Set(string key, double value) => Set(key, value.ToString("R", CultureInfo.InvariantCulture));

    /// <summary>Change a value. Checked now: an unknown name, or a number where the file has text, throws.</summary>
    public void Set(string key, string raw)
    {
        if (!_byKey.TryGetValue(key, out var v)) throw new SetupFormatException($"{Game}: no value '{key}' in this setup.");
        SetupEdits.Check(Format, v, raw);
        if (raw == v.Raw && !v.IsDefault) _changes.Remove(v.Key);
        else _changes[v.Key] = raw;
    }

    public void Reset() => _changes.Clear();

    public byte[] ToBytes() => _changes.Count == 0 ? (byte[])_original.Clone() : SetupEdits.Apply(Format, _original, _byKey, _changes);

    public byte[] OriginalBytes => (byte[])_original.Clone();
}

/// <summary>Replaces values in the original bytes, back to front so earlier offsets stay right.</summary>
internal static class SetupEdits
{
    internal static void Check(SetupFormat format, SetupValue v, string raw)
    {
        if (v.Kind == SetupValueKind.Number)
        {
            if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) || !double.IsFinite(d))
                throw new SetupFormatException($"{v.Key}: '{raw}' is not a number.");
            // A whole-number setting (a click, a step) stays whole: the game would not read "3.5" as a step.
            bool wasWhole = !v.Raw.Contains('.') && !v.Raw.Contains('e', StringComparison.OrdinalIgnoreCase);
            if (wasWhole && v.Encoding != ValueEncoding.Float32 && d != Math.Floor(d))
                throw new SetupFormatException($"{v.Key}: '{raw}' must be a whole number (it is a step or a click).");
            if (v.Encoding == ValueEncoding.Varint && d < 0)
                throw new SetupFormatException($"{v.Key}: '{raw}' cannot be negative.");
        }
        else if (v.Kind == SetupValueKind.Bool && raw is not ("true" or "false"))
            throw new SetupFormatException($"{v.Key}: '{raw}' must be true or false.");

        if (v.Encoding == ValueEncoding.Text && (raw.Any(c => c > 0x7e || c < 0x20) || raw.Contains("//") || raw.Contains('\n')))
            throw new SetupFormatException($"{v.Key}: '{raw}' has characters this file cannot hold.");
        if (format == SetupFormat.RbrLsp && raw.Any(c => char.IsWhiteSpace(c) || c is '(' or ')' or '"'))
            throw new SetupFormatException($"{v.Key}: '{raw}' cannot hold spaces or brackets.");
    }

    internal static byte[] Apply(SetupFormat format, byte[] original,
                                 Dictionary<string, SetupValue> byKey, Dictionary<string, string> changes)
    {
        var edits = new List<(int Start, int Length, byte[] With)>();
        foreach (var (key, raw) in changes)
        {
            var v = byKey[key];
            edits.Add((v.Start, v.Length, Encode(v, raw)));
            if (v.CommentStart >= 0) edits.Add((v.CommentStart, 2, Array.Empty<byte>()));
            if (v.ShownStart >= 0) edits.Add((v.ShownStart, v.ShownLength, Array.Empty<byte>()));
        }
        edits.Sort((a, b) => a.Start.CompareTo(b.Start));
        for (int i = 1; i < edits.Count; i++)
            if (edits[i].Start < edits[i - 1].Start + edits[i - 1].Length)
                throw new SetupFormatException("Two changes overlap in the file.");

        var outp = new List<byte>(original.Length + 64);
        int at = 0;
        foreach (var e in edits)
        {
            outp.AddRange(original.AsSpan(at, e.Start - at).ToArray());
            outp.AddRange(e.With);
            at = e.Start + e.Length;
        }
        outp.AddRange(original.AsSpan(at).ToArray());
        return outp.ToArray();
    }

    private static byte[] Encode(SetupValue v, string raw)
    {
        switch (v.Encoding)
        {
            case ValueEncoding.Float32:
                return BitConverter.GetBytes(float.Parse(raw, NumberStyles.Float, CultureInfo.InvariantCulture));
            case ValueEncoding.Varint:
            {
                var bytes = ProtoSetupCodec.Varint(ulong.Parse(raw.Split('.')[0], CultureInfo.InvariantCulture));
                // A longer or shorter varint would shift every length around it; AC EVO's values are floats, so this is rare.
                if (bytes.Length != v.Length)
                    throw new SetupFormatException($"{v.Key}: {raw} does not fit in the {v.Length} bytes the file has for it.");
                return bytes;
            }
            case ValueEncoding.JsonString:
                return System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(raw);
            default:
                if (v.Kind == SetupValueKind.Number)
                    raw = double.Parse(raw, NumberStyles.Float, CultureInfo.InvariantCulture).ToString("R", CultureInfo.InvariantCulture);
                return Encoding.Latin1.GetBytes(raw);
        }
    }
}
