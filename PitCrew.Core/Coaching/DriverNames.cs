namespace PitCrewSharp.Core.Coaching;

/// <summary>How a coach says a driver's name.</summary>
public static class DriverNames
{
    private static readonly HashSet<string> Particles = new(StringComparer.OrdinalIgnoreCase)
    {
        "van", "de", "der", "den", "te", "ten", "ter", "in", "'t", "von", "zu",
        "da", "di", "del", "della", "do", "dos", "das", "du", "le", "la", "st.",
    };

    /// <summary>The markers a game puts after the name of a computer driver: AMS2 online "Pete Townsend (AI)".</summary>
    private static readonly string[] AiMarkers = { "(AI)", "[AI]", "(Bot)", "[Bot]" };

    private static readonly System.Text.RegularExpressions.Regex TrackerSuffix =
        new(@"\s+\[[^\]\s]*:[^\]\s]*\](\s+\d+)?$", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// The name without the game's AI marker. On the 15 October races on the PitCrew server every AI driver was "Name (AI)":
    /// Jack said "Stay close to (AI)" and "In range of (AI)" (the surname was the marker), and Fred read "(AI)" after every name.
    /// </summary>
    public static string Clean(string? name)
    {
        var n = (name ?? "").Trim();
        // Two cars with one name get the game's id after it in the field (ParticipantTracker.UniqueName: "Bortolotti [RR:27]"):
        // that is for telling them apart, not for saying. RaceRoom's DTM field of 28 October 2026 had 38 cars for fewer names,
        // and Fred said "[RR:27] makes short work of [RR:8]" all race.
        n = TrackerSuffix.Replace(n, "");
        foreach (var marker in AiMarkers)
            if (n.Length > marker.Length && n.EndsWith(marker, StringComparison.OrdinalIgnoreCase))
                return n[..^marker.Length].TrimEnd();
        return n;
    }

    /// <summary>"André de Jong" wordt "de Jong", "Max Verstappen" wordt "Verstappen".</summary>
    public static string Surname(string full)
    {
        var clean = Clean(full);
        var parts = clean.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length <= 1) return clean;
        for (int i = 1; i < parts.Length - 1; i++)
            if (Particles.Contains(parts[i])) return string.Join(' ', parts[i..]);
        return parts[^1];
    }
}
