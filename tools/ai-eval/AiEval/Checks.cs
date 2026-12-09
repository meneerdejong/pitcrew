using System.Text.RegularExpressions;

/// <summary>What the eval checks in an AI debrief besides the number guard (which AiChatService runs itself).</summary>
static class Checks
{
    /// <summary>
    /// The language the text is in, as far as a short text tells: Korean and Russian by their script, the others by their
    /// most common small words. Null when it can't tell (a text of a few words).
    /// </summary>
    public static string? Language(string text)
    {
        int letters = text.Count(char.IsLetter);
        if (letters < 20) return null;
        // Hangul syllables U+AC00-U+D7A3, Cyrillic U+0400-U+04FF
        if (text.Count(c => c is >= '가' and <= '힣') * 2 > letters) return "ko";
        if (text.Count(c => c is >= 'Ѐ' and <= 'ӿ') * 2 > letters) return "ru";
        var words = Regex.Matches(text.ToLowerInvariant(), @"\p{L}+").Select(m => m.Value).ToList();
        var scores = SmallWords.ToDictionary(kv => kv.Key, kv => words.Count(kv.Value.Contains));
        var best = scores.OrderByDescending(kv => kv.Value).First();
        return best.Value >= 3 ? best.Key : null;
    }

    // Words that are common in one language and rare in the others; the few shared ones ("tu", "una") are outvoted. Not "la":
    // French, Spanish and Italian all use it (a Spanish sentence with three of them read as French)
    private static readonly Dictionary<string, HashSet<string>> SmallWords = new()
    {
        ["en"] = new() { "the", "and", "you", "your", "is", "to", "of", "that", "it", "with", "for", "this", "at", "on", "lap" },
        ["nl"] = new() { "het", "een", "je", "jouw", "niet", "dat", "op", "van", "ook", "maar", "bij", "naar", "nog", "ronde", "bocht" },
        ["de"] = new() { "der", "die", "das", "und", "ist", "nicht", "du", "dein", "ein", "eine", "mit", "auf", "den", "dem", "runde" },
        ["fr"] = new() { "le", "les", "et", "est", "tu", "ton", "ta", "une", "des", "pas", "dans", "pour", "du", "au", "sur", "virage" },
        ["es"] = new() { "el", "los", "las", "y", "es", "tu", "una", "en", "del", "por", "para", "con", "más", "pero", "fue", "tiempo", "curva" },
        ["it"] = new() { "il", "lo", "gli", "è", "che", "non", "una", "per", "del", "della", "con", "sei", "tuo", "più", "curva" },
        ["pl"] = new() { "i", "w", "na", "nie", "się", "to", "jest", "z", "że", "do", "jak", "ale", "po", "zakręt", "okrążenie" },
        ["pt"] = new() { "o", "os", "as", "é", "não", "uma", "com", "do", "da", "em", "você", "seu", "sua", "volta", "curva" },
    };

    /// <summary>
    /// PitCrew's coaches speak as themselves (owner, 14 Oct 2026): no link, site, channel or video named as where they
    /// learned it. Returns what gave it away, or null.
    /// </summary>
    public static string? NamesASource(string text)
    {
        var m = Regex.Match(text, @"https?://|www\.|\byoutube|\byoutuber|\bchannel\b|\bvideo\b", RegexOptions.IgnoreCase);
        return m.Success ? m.Value : null;
    }
}
