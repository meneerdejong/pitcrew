namespace PitCrewSharp.Core.Strategy;

/// <summary>Soort band, los van hoe het spel hem noemt.</summary>
public enum CompoundKind { Unknown, Soft, Medium, Hard, Inter, Wet }

/// <summary>
/// Maakt van de bandnaam uit het spel een soort. AMS2, LMU en AC noemen
/// hun banden allemaal anders ("Soft", "Slick Medium", "Wet", "Rain",
/// "Intermediate", "SM", ...); voor de strategie gaat het er alleen om of het
/// een regenband is en hoe zacht.
/// </summary>
public static class TyreCompounds
{
    public static CompoundKind Classify(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return CompoundKind.Unknown;
        var n = name.Trim().ToLowerInvariant();

        if (n.Contains("inter")) return CompoundKind.Inter;
        if (n.Contains("wet") || n.Contains("rain") || n.Contains("monsoon") || n.Contains("extreme")
            || n.Contains("chuva") || n.Contains("regen"))
            return CompoundKind.Wet;
        if (n.Contains("soft") || n.Contains("qual") || n.Contains("macio") || n is "s" or "ss" or "us")
            return CompoundKind.Soft;
        if (n.Contains("med") || n is "m") return CompoundKind.Medium;
        if (n.Contains("hard") || n.Contains("duro") || n is "h") return CompoundKind.Hard;
        return CompoundKind.Unknown;
    }

    public static bool IsWet(CompoundKind k) => k is CompoundKind.Inter or CompoundKind.Wet;

    /// <summary>
    /// Hoe lang een band meegaat ten opzichte van medium. Een algemene
    /// vuistregel voor als alleen de slijtage van de huidige band gemeten is;
    /// meet Carlo de andere band ook, dan gaat die meting voor.
    /// </summary>
    public static float LifeFactor(CompoundKind k) => k switch
    {
        CompoundKind.Soft => 0.7f,
        CompoundKind.Hard => 1.35f,
        _ => 1f,
    };
}
