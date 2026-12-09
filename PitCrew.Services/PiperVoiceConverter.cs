using System.Globalization;
using System.Text;
using System.Text.Json;

namespace PitCrewSharp.Services;

/// <summary>
/// Makes a Piper voice (the .onnx + .onnx.json pair from rhasspy/piper-voices, or one a user imports) usable by sherpa-onnx.
/// sherpa-onnx wants what its own conversion script (scripts/piper/add_meta_data.py) adds: a few key/value pairs inside the
/// model (sample rate, espeak voice, "piper") and a tokens.txt next to it. The script rewrites the model with the onnx
/// package; here the pairs are appended to the file instead. An .onnx file is one protobuf message, and protobuf reads a
/// field that is appended at the end as part of the message, so the model stays the same model for every reader (the old
/// piper.exe included) and gains the metadata.
/// </summary>
public static class PiperVoiceConverter
{
    /// <summary>A metadata key only this converter writes: present means the model was converted before.</summary>
    private const string MarkerKey = "converted_by";
    private const string MarkerValue = "PitCrew";

    /// <summary>tokens.txt for a model: "nl_NL-alex-medium.onnx" gives "nl_NL-alex-medium.tokens.txt".</summary>
    public static string TokensPath(string onnxPath) => Path.ChangeExtension(onnxPath, ".tokens.txt");

    /// <summary>The model carries the metadata and its tokens.txt is there.</summary>
    public static bool IsConverted(string onnxPath) =>
        File.Exists(TokensPath(onnxPath)) && HasMarker(onnxPath);

    /// <summary>
    /// Convert the model in place (a no-op when it already is). Needs the .onnx.json next to it. False with a reason when the
    /// voice cannot be used: no config, or phonemes sherpa-onnx's Piper front end cannot produce (see
    /// <see cref="VoiceManagerService.IsPiperCompatible"/>).
    /// </summary>
    public static bool EnsureConverted(string onnxPath, out string error)
    {
        error = "";
        try
        {
            if (IsConverted(onnxPath)) return true;

            var configPath = onnxPath + ".json";
            if (!File.Exists(configPath))
            {
                error = "no .onnx.json next to the model";
                return false;
            }
            var configJson = File.ReadAllText(configPath);
            if (!VoiceManagerService.IsPiperCompatible(configJson, out var reason))
            {
                error = reason;
                return false;
            }

            using var doc = JsonDocument.Parse(configJson);
            var root = doc.RootElement;
            if (!TryBuildMetadata(root, Path.GetFileNameWithoutExtension(onnxPath), out var metadata, out error))
                return false;

            File.WriteAllText(TokensPath(onnxPath), BuildTokens(root), new UTF8Encoding(false));

            if (!HasMarker(onnxPath))
            {
                // Appended to a copy that then takes the model's place: a half-written field at the end would spoil the model.
                var tmp = onnxPath + ".tmp";
                File.Copy(onnxPath, tmp, overwrite: true);
                using (var fs = new FileStream(tmp, FileMode.Append, FileAccess.Write))
                {
                    var bytes = EncodeMetadata(metadata);
                    fs.Write(bytes, 0, bytes.Length);
                }
                File.Move(tmp, onnxPath, overwrite: true);
            }
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>The pairs add_meta_data.py writes, plus the marker.</summary>
    internal static bool TryBuildMetadata(JsonElement config, string voiceId, out List<KeyValuePair<string, string>> metadata, out string error)
    {
        metadata = new();
        error = "";

        if (!config.TryGetProperty("audio", out var audio) || !audio.TryGetProperty("sample_rate", out var rateEl))
        {
            error = "no audio.sample_rate in the config";
            return false;
        }
        int sampleRate = rateEl.GetInt32();
        if (sampleRate == 22500) sampleRate = 22050;   // a typo in some configs, corrected the same way by sherpa-onnx

        string voice = config.TryGetProperty("lang_code", out var lc) && lc.ValueKind == JsonValueKind.String
            ? lc.GetString()!
            : config.TryGetProperty("espeak", out var es) && es.TryGetProperty("voice", out var ev) ? ev.GetString() ?? "" : "";
        if (voice == "pt-PT") voice = "pt";
        if (string.IsNullOrEmpty(voice))
        {
            error = "no espeak voice in the config";
            return false;
        }
        if (config.TryGetProperty("phoneme_type", out var pt) && pt.GetString() is { } type && type != "espeak")
        {
            error = $"phoneme type \"{type}\" (only espeak voices are supported)";
            return false;
        }

        int speakers = config.TryGetProperty("num_speakers", out var ns) ? ns.GetInt32() : 1;

        metadata.Add(new("model_type", "vits"));
        metadata.Add(new("comment", "piper"));
        metadata.Add(new("language", LanguageName(voiceId, voice)));
        metadata.Add(new("voice", voice));
        metadata.Add(new("version", "1"));
        metadata.Add(new("has_espeak", "1"));
        metadata.Add(new("has_g2pw", "0"));
        metadata.Add(new("n_speakers", speakers.ToString(CultureInfo.InvariantCulture)));
        metadata.Add(new("sample_rate", sampleRate.ToString(CultureInfo.InvariantCulture)));
        metadata.Add(new(MarkerKey, MarkerValue));
        return true;
    }

    /// <summary>"nl_NL-alex-medium" gives "Dutch": the English name of the language, as add_meta_data.py writes it.</summary>
    private static string LanguageName(string voiceId, string espeakVoice)
    {
        string code = voiceId.Length >= 2 && voiceId[2..].StartsWith('_') ? voiceId[..2] : espeakVoice.Split('-')[0];
        try
        {
            return new CultureInfo(code).EnglishName.Split(' ')[0];
        }
        catch (CultureNotFoundException)
        {
            return code;
        }
    }

    /// <summary>One "symbol id" line per phoneme, the first id of each, the newline phoneme left out (as add_meta_data.py).</summary>
    internal static string BuildTokens(JsonElement config)
    {
        var sb = new StringBuilder();
        if (!config.TryGetProperty("phoneme_id_map", out var map)) return "";
        foreach (var entry in map.EnumerateObject())
        {
            if (entry.Name == "\n") continue;
            int id = entry.Value.ValueKind == JsonValueKind.Array ? entry.Value[0].GetInt32() : entry.Value.GetInt32();
            sb.Append(entry.Name).Append(' ').Append(id.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>ModelProto.metadata_props (field 14), one StringStringEntryProto (key = 1, value = 2) per pair.</summary>
    internal static byte[] EncodeMetadata(IEnumerable<KeyValuePair<string, string>> pairs)
    {
        using var ms = new MemoryStream();
        foreach (var (key, value) in pairs)
        {
            var entry = new MemoryStream();
            WriteBytesField(entry, 1, Encoding.UTF8.GetBytes(key));
            WriteBytesField(entry, 2, Encoding.UTF8.GetBytes(value));
            WriteBytesField(ms, 14, entry.ToArray());
        }
        return ms.ToArray();
    }

    private static void WriteBytesField(Stream s, int field, byte[] data)
    {
        WriteVarint(s, (ulong)((field << 3) | 2));
        WriteVarint(s, (ulong)data.Length);
        s.Write(data, 0, data.Length);
    }

    private static void WriteVarint(Stream s, ulong value)
    {
        while (value >= 0x80)
        {
            s.WriteByte((byte)(value | 0x80));
            value >>= 7;
        }
        s.WriteByte((byte)value);
    }

    /// <summary>The marker sits in the last bytes of a converted model (the metadata is appended, well under 1 KB).</summary>
    private static bool HasMarker(string onnxPath)
    {
        try
        {
            using var fs = new FileStream(onnxPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            int n = (int)Math.Min(2048, fs.Length);
            fs.Seek(-n, SeekOrigin.End);
            var tail = new byte[n];
            fs.ReadExactly(tail, 0, n);
            return tail.AsSpan().IndexOf(Encoding.ASCII.GetBytes(MarkerKey)) >= 0;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
