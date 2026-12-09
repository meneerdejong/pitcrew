using System.Text;
using System.Text.RegularExpressions;

namespace PitCrewSharp.Core.Setup.Files;

/// <summary>The three plain-text formats: AC's ini, LMU's svm and RBR's lsp. Read as Latin-1, so a character is a byte.</summary>
internal static class TextSetupCodecs
{
    private static readonly Regex NumberRx = new(@"^[-+]?(\d+\.?\d*|\.\d+)([eE][-+]?\d+)?$", RegexOptions.Compiled);

    internal static bool IsNumber(string s) => NumberRx.IsMatch(s);

    /// <summary>The lines of the file with where each starts; the line text has no line break.</summary>
    private static IEnumerable<(int Start, string Text)> Lines(string text)
    {
        int i = 0;
        while (i < text.Length)
        {
            int nl = text.IndexOf('\n', i);
            int end = nl < 0 ? text.Length : nl;
            int len = end - i;
            if (len > 0 && text[end - 1] == '\r') len--;
            yield return (i, text.Substring(i, len));
            i = nl < 0 ? text.Length : nl + 1;
        }
    }

    internal static string Text(byte[] data, SetupFormat format)
    {
        // RaceRoom's .svm is encrypted, AMS2's .vts too; refuse what is not text rather than misread it.
        int start = data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF ? 3 : 0;
        // RBR pads some of its files with NUL bytes after the last bracket; those are not part of the text.
        int end = data.Length;
        while (end > start && data[end - 1] == 0) end--;
        int odd = 0;
        for (int i = start; i < end; i++)
            if (data[i] == 0 || data[i] < 0x09 || data[i] is > 0x0d and < 0x20) odd++;
        if (odd > 0) throw new SetupFormatException($"{SetupFiles.GameName(format)}: this file is not text (encrypted or binary); it cannot be read.");
        return Encoding.Latin1.GetString(data);
    }

    private static string Unique(Dictionary<string, int> seen, string key)
    {
        int n = seen.GetValueOrDefault(key) + 1;
        seen[key] = n;
        return n == 1 ? key : $"{key}#{n}";
    }

    // ---- Assetto Corsa ----------------------------------------------------------------------------------------------

    internal static List<SetupValue> ReadAcIni(byte[] data)
    {
        var text = Text(data, SetupFormat.AcIni);
        var values = new List<SetupValue>();
        var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        string section = "";
        foreach (var (start, line) in Lines(text))
        {
            var t = line.Trim();
            if (t.StartsWith('[') && t.EndsWith(']')) { section = t[1..^1].Trim(); continue; }
            if (t.Length == 0 || t[0] is ';' or '#') continue;
            int eq = line.IndexOf('=');
            if (eq < 0) continue;
            var name = line[..eq].Trim();
            int vStart = eq + 1;
            while (vStart < line.Length && line[vStart] == ' ') vStart++;
            int vEnd = line.Length;
            while (vEnd > vStart && char.IsWhiteSpace(line[vEnd - 1])) vEnd--;
            var raw = line[vStart..vEnd];

            // [CAMBER_LF] VALUE=-27: the section is the setting. Other keys ([CAR] MODEL=) keep both names.
            var key = name.Equals("VALUE", StringComparison.OrdinalIgnoreCase) ? section : $"{section}/{name}";
            var upper = section.ToUpperInvariant();
            bool isValue = name.Equals("VALUE", StringComparison.OrdinalIgnoreCase);
            values.Add(new SetupValue
            {
                Key = Unique(seen, key), Raw = raw,
                Kind = IsNumber(raw) ? SetupValueKind.Number : SetupValueKind.Text,
                Param = isValue ? SetupFileReader.AcParam(upper) : null,
                Axle = isValue ? AcAxle(upper) : Axle.Both,
                Start = start + vStart, Length = vEnd - vStart,
            });
        }
        return values;
    }

    private static Axle AcAxle(string s) =>
        s.EndsWith("_LF") || s.EndsWith("_RF") || s.EndsWith("_FRONT") || s == "WING_1" ? Axle.Front
        : s.EndsWith("_LR") || s.EndsWith("_RR") || s.EndsWith("_REAR") || s.StartsWith("WING_") ? Axle.Rear
        : Axle.Both;

    // ---- Le Mans Ultimate (rFactor 2 .svm) ---------------------------------------------------------------------------

    internal static List<SetupValue> ReadSvm(byte[] data)
    {
        var text = Text(data, SetupFormat.LmuSvm);
        var values = new List<SetupValue>();
        var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        string section = "";
        foreach (var (start, line) in Lines(text))
        {
            var t = line.TrimStart();
            int lead = line.Length - t.Length;
            if (t.StartsWith('[') && t.TrimEnd().EndsWith(']')) { section = t.Trim()[1..^1]; continue; }

            // "//FrontAntiSwaySetting=6//60 N/mm": a setting on its default. "//VEH=C:\..." and "//Note:" are comments.
            bool commented = t.StartsWith("//");
            int bodyAt = lead + (commented ? 2 : 0);
            var body = line[bodyAt..];
            int eq = body.IndexOf('=');
            if (eq <= 0) continue;
            var name = body[..eq].Trim();
            if (name.Length == 0 || name.Any(c => !char.IsLetterOrDigit(c) && c != '_')) continue;
            if (commented && !name.EndsWith("Setting", StringComparison.OrdinalIgnoreCase)) continue;

            int vStart = eq + 1;
            int sep = body.IndexOf("//", vStart, StringComparison.Ordinal);
            int vEnd = sep < 0 ? body.Length : sep;
            while (vEnd > vStart && char.IsWhiteSpace(body[vEnd - 1])) vEnd--;
            var raw = body[vStart..vEnd];
            string? shown = sep < 0 ? null : body[(sep + 2)..].Trim();

            var axle = section.StartsWith("FRONT", StringComparison.OrdinalIgnoreCase) ? Axle.Front
                     : section.StartsWith("REAR", StringComparison.OrdinalIgnoreCase) ? Axle.Rear
                     : section.EndsWith("FRONT", StringComparison.OrdinalIgnoreCase) ? Axle.Front
                     : section.EndsWith("REAR", StringComparison.OrdinalIgnoreCase) ? Axle.Rear : Axle.Both;
            var param = SetupFileReader.SvmParam(name, ref axle);
            values.Add(new SetupValue
            {
                Key = Unique(seen, section.Length == 0 ? name : $"{section}/{name}"), Raw = raw,
                Kind = IsNumber(raw) ? SetupValueKind.Number : SetupValueKind.Text,
                Shown = shown, IsDefault = commented, Param = param, Axle = param == null ? Axle.Both : axle,
                Start = start + bodyAt + vStart, Length = vEnd - vStart,
                CommentStart = commented ? start + lead : -1,
                ShownStart = sep < 0 ? -1 : start + bodyAt + vEnd,
                ShownLength = sep < 0 ? 0 : body.Length - vEnd,
            });
        }
        return values;
    }

    // ---- Richard Burns Rally (.lsp) ----------------------------------------------------------------------------------

    private enum Tok { Open, Close, Str, Word }

    internal static List<SetupValue> ReadLsp(byte[] data)
    {
        var text = Text(data, SetupFormat.RbrLsp);
        var toks = new List<(Tok Kind, int Start, int Length)>();
        for (int i = 0; i < text.Length;)
        {
            char c = text[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (c == '(') { toks.Add((Tok.Open, i, 1)); i++; continue; }
            if (c == ')') { toks.Add((Tok.Close, i, 1)); i++; continue; }
            if (c == '"')
            {
                int end = text.IndexOf('"', i + 1);
                if (end < 0) throw new SetupFormatException("Richard Burns Rally: a quote is not closed.");
                toks.Add((Tok.Str, i, end - i + 1)); i = end + 1; continue;
            }
            int s = i;
            while (i < text.Length && !char.IsWhiteSpace(text[i]) && text[i] is not '(' and not ')' and not '"') i++;
            toks.Add((Tok.Word, s, i - s));
        }

        var values = new List<SetupValue>();
        var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var stack = new List<string?>();
        bool closedTop = false;
        string Word(int k) => text.Substring(toks[k].Start, toks[k].Length);
        for (int k = 0; k < toks.Count; k++)
        {
            var (kind, start, len) = toks[k];
            if (kind == Tok.Open)
            {
                // "Drive (":-D" ...)": the word before the bracket names the section.
                string? name = k > 0 && toks[k - 1].Kind == Tok.Word && !IsNumber(Word(k - 1)) ? Word(k - 1) : null;
                stack.Add(name);
                continue;
            }
            if (kind == Tok.Close)
            {
                if (stack.Count == 0)
                {
                    // Some setups end in one ")" too many ("))        )"); the game reads them, so the setup is complete.
                    if (closedTop) break;
                    throw new SetupFormatException("Richard Burns Rally: a bracket closes that was never opened.");
                }
                stack.RemoveAt(stack.Count - 1);
                if (stack.Count == 0) closedTop = true;
                continue;
            }
            if (kind != Tok.Word || k + 1 >= toks.Count || toks[k + 1].Kind != Tok.Word) continue;
            var key = Word(k);
            var raw = Word(k + 1);
            if (IsNumber(key) || !IsNumber(raw)) continue;

            var path = string.Join("/", stack.Where(n => n != null).Append(key));
            values.Add(new SetupValue
            {
                Key = Unique(seen, path), Raw = raw, Kind = SetupValueKind.Number,
                Param = RbrParam(path), Axle = RbrAxle(path),
                Start = toks[k + 1].Start, Length = toks[k + 1].Length,
            });
            k++;
        }
        if (stack.Count != 0) throw new SetupFormatException("Richard Burns Rally: a bracket is not closed.");
        return values;
    }

    private static Axle RbrAxle(string path) =>
        path.Contains("LF/") || path.Contains("RF/") || path.Contains("/Front") ? Axle.Front
        : path.Contains("LB/") || path.Contains("RB/") || path.Contains("/Rear") ? Axle.Rear : Axle.Both;

    private static SetupParam? RbrParam(string path)
    {
        var key = path[(path.LastIndexOf('/') + 1)..];
        if (key.EndsWith("RollBarStiffness")) return SetupParam.AntiRollBar;
        if (key.StartsWith("MaxBrakePressure")) return SetupParam.BrakePressure;
        if (key.StartsWith("GearId")) return SetupParam.GearRatios;
        if (key == "FinalDriveId") return SetupParam.FinalDrive;
        if (path.StartsWith("Wheel"))
            return key switch { "Camber" => SetupParam.Camber, "Toe" => SetupParam.Toe, "Caster" => SetupParam.Caster, _ => null };
        if (path.StartsWith("SpringDamper"))
            return key switch
            {
                "SpringStiffness" => SetupParam.Springs,
                "RideHeight" or "SpringLength" => SetupParam.RideHeight,
                "BumpStopLength" or "HelperSpringLength" => SetupParam.Packers,
                _ when key.StartsWith("Bump") && key.Contains("Fast") => SetupParam.FastBump,
                _ when key.StartsWith("Bump") => SetupParam.SlowBump,
                _ when key.StartsWith("Rebound") && key.Contains("Fast") => SetupParam.FastRebound,
                _ when key.StartsWith("Rebound") => SetupParam.SlowRebound,
                _ => null,
            };
        if (path.StartsWith("Tyre") && key.Contains("Pressure")) return SetupParam.TyrePressure;
        return null;
    }
}
