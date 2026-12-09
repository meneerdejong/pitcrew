namespace PitCrewSharp.Core.Coaching;

/// <summary>
/// A car as the coaches say it. Assetto Corsa gives the car's folder ("tatuusfa1", "ks_toyota_gt86", "tcc_renault_laguna_st")
/// and ACC its model key ("bmw_m4_gt3"): Fred read those out in the opening of 89 of the 904 sessions of other players replayed
/// in the night of 26 October 2026, nearly every Assetto Corsa session. The id stays the key everywhere (history, setups, the
/// server); only what is said changes.
/// </summary>
public static class SpokenNames
{
    /// <summary>The name the game shows (<paramref name="displayName"/>, from AC's ui_car.json), else the id made readable:
    /// "bmw_m4_gt3" is "BMW M4 GT3", "ks_toyota_gt86" is "Toyota GT86". A name that already reads as one stays as it is.</summary>
    public static string Car(string? car, string? displayName = null)
    {
        if (!string.IsNullOrWhiteSpace(displayName)) return displayName.Trim();
        var s = (car ?? "").Trim();
        if (!IsId(s)) return s;
        var words = s.Split('_', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (words.Count > 1 && words[0] == "ks") words.RemoveAt(0);   // Kunos' own cars
        return string.Join(' ', words.Select(Word));
    }

    /// <summary>A folder or model id rather than a name: no spaces, no capitals, and an underscore or a digit in it.</summary>
    public static bool IsId(string s) =>
        s.Length > 0 && !s.Contains(' ') && s == s.ToLowerInvariant() && (s.Contains('_') || s.Any(char.IsDigit));

    // Short words and model codes in capitals (BMW, GT3, MP412C), the rest with a capital first letter
    private static string Word(string w) =>
        w.Length <= 3 && w.All(char.IsLetter) || w.Length <= 6 && w.Any(char.IsDigit)
            ? w.ToUpperInvariant()
            : char.ToUpperInvariant(w[0]) + w[1..];
}
