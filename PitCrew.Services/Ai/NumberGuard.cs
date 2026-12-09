using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace PitCrewSharp.Services.Ai;

/// <summary>
/// The number guard (Docs/PLAN-AI-COACHING.md, part 2): numbers come from PitCrew, never from the model. Every number in an
/// AI coach's answer must be one PitCrew gave it in that conversation (a tool result, the question with its data), as it was
/// given or rounded the way people round: "1:29.6" or "1:29" for 89.558 s, "0.3 s" for 0.304, "about 130 km/h" for 128. A
/// number that isn't is unbacked: made up, worked out by the model, or a "typical" value from its own training.
///
/// It reads the digits of all ten languages' answers: decimal comma or point, thousands separators, lap times (m:ss.fff),
/// numbers inside words (P3, T5, GT3). It does not see numbers written as words ("three tenths"), nor a backed number put on
/// the wrong thing (one corner's time said of another). It is a net for invented numbers, not a proof that an answer is
/// right.
/// </summary>
public sealed class NumberGuard
{
    private readonly List<double> _known = new();

    /// <param name="sources">Everything PitCrew gave the model: the tool results (JSON) and the question (with the data it
    /// carries, in the app's language).</param>
    public NumberGuard(IEnumerable<string> sources)
    {
        foreach (var source in sources)
            foreach (var number in Numbers(source))
                foreach (var reading in number.Readings)
                    _known.Add(reading.Value);
    }

    /// <summary>The numbers in <paramref name="text"/> that PitCrew didn't give, as written, each once.</summary>
    public IReadOnlyList<string> Unbacked(string text) =>
        Numbers(WithoutListMarkers(text))
            .Where(n => !n.Readings.Any(r => _known.Any(k => Backs(k, r))))
            .Select(n => n.Text)
            .Distinct()
            .ToList();

    /// <summary>
    /// The text without the sentences that hold an unbacked number; empty when none is left. Line breaks (lists) stay.
    /// </summary>
    public string KeepBacked(string text)
    {
        var lines = new List<string>();
        foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
        {
            var kept = Sentence.Split(line).Where(s => Unbacked(s).Count == 0).ToList();
            var joined = string.Join(" ", kept).Trim();
            // A list marker or a heading word alone is not worth keeping
            if (joined.Length > 0 && joined.Any(char.IsLetter)) lines.Add(joined);
        }
        return string.Join("\n", lines).Trim();
    }

    // ── Reading numbers ─────────────────────────────────────────────────────────────────────

    /// <summary>One way to read a number: its value and the step it was given to (0.1 for "1.3", 10 for "130").</summary>
    private readonly record struct Reading(double Value, double Step, bool MayBeCutShort);

    /// <param name="Text">As written.</param>
    /// <param name="Readings">"3,985" is 3.985 in Dutch and 3985 in English: every reading counts.</param>
    private sealed record Number(string Text, IReadOnlyList<Reading> Readings);

    // A sentence ends at . ! ? … (or the CJK ones) followed by a space; "1.3" stays whole
    private static readonly Regex Sentence = new(@"(?<=[.!?…。！？])\s+", RegexOptions.Compiled);
    // m:ss with an optional fraction: 1:29.558, 1:29,6, 1:29
    private static readonly Regex LapTime = new(@"(?<![\d:])(\d{1,2}):([0-5]\d)(?:[.,](\d{1,3}))?(?![\d:])", RegexOptions.Compiled);
    // digits with . or , between groups: 89.558, 2,31, 1.234,5, 3985
    private static readonly Regex Plain = new(@"(?<![\d])\d+(?:[.,]\d+)*", RegexOptions.Compiled);
    // "1. " / "2) " at the start of a line: a numbered list, not a number
    private static readonly Regex ListMarker = new(@"^(\s*)\d{1,2}[.)](?=\s)", RegexOptions.Compiled | RegexOptions.Multiline);

    private static string WithoutListMarkers(string text) => ListMarker.Replace(text, "$1");

    private static List<Number> Numbers(string text)
    {
        var numbers = new List<Number>();
        // Lap times first, then blanked out so their pieces aren't read again as numbers
        var rest = new StringBuilder(text);
        foreach (Match m in LapTime.Matches(text))
        {
            int minutes = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            int seconds = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            string fraction = m.Groups[3].Value;
            double value = minutes * 60 + seconds + (fraction.Length > 0 ? double.Parse("0." + fraction, CultureInfo.InvariantCulture) : 0);
            numbers.Add(new Number(m.Value, new[] { new Reading(value, Math.Pow(10, -fraction.Length), true) }));
            for (int i = m.Index; i < m.Index + m.Length; i++) rest[i] = ' ';
        }
        foreach (Match m in Plain.Matches(rest.ToString()))
        {
            var readings = Readings(m.Value);
            if (readings.Count > 0) numbers.Add(new Number(m.Value, readings));
            // Not one number ("05.10.2026", a German date): each group on its own
            else foreach (var group in m.Value.Split('.', ',')) numbers.Add(new Number(group, new[] { Whole(group) }));
        }
        return numbers;
    }

    private static List<Reading> Readings(string token)
    {
        var readings = new List<Reading>();
        var separators = token.Select((c, i) => (c, i)).Where(x => x.c is '.' or ',').ToList();
        if (separators.Count == 0)
        {
            readings.Add(Whole(token));
            return readings;
        }

        var (lastChar, lastIndex) = separators[^1];
        string afterLast = token[(lastIndex + 1)..];
        bool sameCharEverywhere = separators.All(s => s.c == lastChar);

        // The last separator as the decimal one, every earlier one as a thousands separator ("1.234,5", "1,234.5", "2,31")
        if (separators.Count == 1 || !sameCharEverywhere)
        {
            string whole = new(token[..lastIndex].Where(char.IsDigit).ToArray());
            readings.Add(new Reading(double.Parse(whole + "." + afterLast, CultureInfo.InvariantCulture),
                Math.Pow(10, -afterLast.Length), true));
        }
        // Every separator as a thousands separator ("3,985" in English, "1.234.567"): only when the groups are of three
        if (separators.Zip(separators.Skip(1).Select(s => s.i).Append(token.Length), (s, next) => next - s.i - 1).All(n => n == 3))
            readings.Add(Whole(new string(token.Where(char.IsDigit).ToArray())));
        return readings;
    }

    /// <summary>A whole number; one ending in a zero may be a rounding to tens ("about 130").</summary>
    private static Reading Whole(string digits)
    {
        double value = double.Parse(digits, CultureInfo.InvariantCulture);
        double step = value >= 10 && digits.EndsWith('0') ? 10 : 1;
        return new Reading(value, step, false);
    }

    /// <summary>
    /// Whether the known value <paramref name="known"/> backs the reading: the same number rounded to the step it was given
    /// to, or (for a decimal or a lap time) cut short ("1:29" for 1:29.558). Signs don't count: "0.3 slower" for -0.3.
    /// </summary>
    private static bool Backs(double known, Reading reading)
    {
        double k = Math.Abs(known), a = Math.Abs(reading.Value);
        const double Epsilon = 1e-9;
        if (Math.Abs(k - a) <= reading.Step / 2 + Epsilon) return true;
        return reading.MayBeCutShort && k >= a - Epsilon && k - a < reading.Step - Epsilon;
    }
}
