using System.Text.RegularExpressions;

namespace PitCrewSharp.Services.Ai;

/// <summary>
/// The last check on an AI line before a coach says it on track (Docs/PLAN-AI-COACHING.md: "in the app's language"). The owner
/// after LMU Monza, 6 November 2026, with Dutch set: Jack answered in English. The question is in English like PitCrew's other
/// rules and a small local model follows the question, not the system prompt. It also said "Corner 1" on a lap that lost its
/// time in corners 5 and 2: the number guard takes any number PitCrew gave, also the wrong one for a corner.
/// A line that fails is not said: the coach's rules still speak, so silence costs nothing and a wrong line does.
/// </summary>
public static class SpokenLineCheck
{
    /// <summary>English words that no other language of the app uses as an everyday word. "Focus", "is", "in" and the like are
    /// left out: they are Dutch and German too, and so is "car" ("because" in French).</summary>
    private static readonly HashSet<string> EnglishWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "your", "you", "into", "with", "too", "use", "needs", "should", "earlier", "later", "smoother", "corner",
        "corners", "entry", "exit", "throttle", "braking", "brake", "higher", "faster", "slower", "improve", "tighten", "aim", "try",
        "from", "this", "that", "next", "lap", "time", "keep", "more", "less",
        "turn", "turns", "speed", "left", "right", "understeer", "oversteer", "coasting", "early", "slow",
        "gear", "straight", "track", "behind", "ahead", "seconds", "tenths", "losing", "gaining", "wheel", "tires", "tyres",
    };

    private static readonly Regex Words = new(@"\p{L}+", RegexOptions.Compiled);
    /// <summary>One of the labels of the facts ("brake_early"): nobody says that on the radio.</summary>
    private static readonly Regex FactLabel = new(@"\p{L}_\p{L}", RegexOptions.Compiled);

    /// <summary>At least this many English words, and this share of the line, is an English line.</summary>
    private const int EnglishWordsNeeded = 2;
    private const double EnglishShare = 0.15;

    /// <summary>Whether the line is in <paramref name="language"/> as far as can be told. English lines always pass: what is not
    /// English can only be told apart for the languages of the app, and an English driver loses nothing.</summary>
    public static bool InLanguage(string text, string language)
    {
        string lang = (language ?? "en").Split('-')[0].ToLowerInvariant();
        if (lang == "en") return true;
        var words = Words.Matches(text).Select(m => m.Value).ToList();
        if (words.Count == 0) return false;
        // Another alphabet: most letters must be of it (a car or driver's name in Latin letters is fine)
        if (lang is "ko" or "ru" or "ja")
        {
            int own = 0, latin = 0;
            foreach (char c in text)
            {
                if (!char.IsLetter(c)) continue;
                if (c < 0x250) latin++;
                else own++;
            }
            return own > latin;
        }
        int english = words.Count(EnglishWords.Contains);
        return english < EnglishWordsNeeded || english < words.Count * EnglishShare;
    }

    /// <summary>
    /// The corner numbers the line names that are not among <paramref name="known"/>: "corner 1", "bocht 1", "T1", and the word
    /// of the driver's language (<paramref name="cornerFormat"/>, "Bocht {0}" or "{0}번 코너").
    /// </summary>
    public static IReadOnlyList<int> WrongCorners(string text, IReadOnlyCollection<int> known, string cornerFormat)
    {
        const string number = @"(\d{1,2})";
        string own = Regex.Escape(cornerFormat).Replace(@"\{0}", number);
        // Japanese does not put spaces between words: 第5コーナー must be checked too.
        string boundary = Regex.IsMatch(cornerFormat, @"[\u3040-\u30ff\u3400-\u9fff]") ? @"(?<!\d)" : @"(?<![\p{L}\d])";
        var pattern = new Regex($@"{boundary}(?:corner\s+{number}|T{number}|{own})(?![\d.,]*\d)", RegexOptions.IgnoreCase);
        var wrong = new List<int>();
        foreach (Match m in pattern.Matches(text))
        {
            var group = m.Groups.Cast<Group>().Skip(1).First(g => g.Success);
            int corner = int.Parse(group.Value);
            if (!known.Contains(corner) && !wrong.Contains(corner)) wrong.Add(corner);
        }
        return wrong;
    }

    /// <summary>Why the line may not be said, or null when it may. <paramref name="lap"/>: the facts of Jack's question; null for
    /// the others, who name no corners from a lap.</summary>
    public static string? Refuse(string text, string language, string cornerFormat, CalmMoments.LapFacts? lap)
    {
        if (FactLabel.IsMatch(text)) return "a label of the facts";
        if (!InLanguage(text, language)) return $"not in {language}";
        if (lap == null) return null;
        var known = lap.Corners.Select(c => c.Corner).ToList();
        if (lap.FocusCorner is int focus) known.Add(focus);
        var wrong = WrongCorners(text, known, cornerFormat);
        return wrong.Count > 0 ? $"corner {string.Join(", ", wrong)} is not in the facts" : null;
    }
}
