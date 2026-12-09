namespace PitCrewSharp.Core.Coaching;

/// <summary>
/// The same circuit in different games: every game names its tracks its own way (Monza is "Monza" in AMS2, "Autodromo
/// Nazionale Monza" in LMU, "monza" in AC and "Autodromo di Monza" in RaceRoom), so the circuit is known by the track guide its
/// name finds (<see cref="TrackGuides.Find"/>), and the layout by its length: within 3% is the same layout (the GP layouts of
/// Monza run from 5755 to 5789 m across the games, Imola 4897 to 4909 m), a club or junior layout is far off.
/// </summary>
public static class CircuitIdentity
{
    public const float LengthTolerance = 0.03f;

    /// <summary>The key of the circuit for this name and layout, or null when PitCrew does not know it.</summary>
    public static string? Key(string? track, string? variation) => TrackGuides.Find(track, variation);

    public static bool SameLayout(float lengthA, float lengthB) =>
        lengthA >= 500f && lengthB >= 500f && MathF.Abs(lengthA - lengthB) <= LengthTolerance * MathF.Max(lengthA, lengthB);

    public static bool SameCircuit(string? trackA, string? variationA, float lengthA, string? trackB, string? variationB, float lengthB)
    {
        if (!SameLayout(lengthA, lengthB)) return false;
        var a = Key(trackA, variationA);
        return a != null && a == Key(trackB, variationB);
    }

    /// <summary>A game's name as the coaches say it: "RaceRoom" for "RaceRoom Racing Experience", else the name.</summary>
    public static string SpokenGame(string? game) =>
        string.IsNullOrWhiteSpace(game) ? ""
        : game.StartsWith("RaceRoom", StringComparison.OrdinalIgnoreCase) ? "RaceRoom"
        : game.Trim();
}
