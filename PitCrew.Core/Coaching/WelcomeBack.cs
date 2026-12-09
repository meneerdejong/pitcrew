using System.Text.RegularExpressions;

namespace PitCrewSharp.Core.Coaching;

/// <summary>What the app knows at start-up of the player's earlier driving, for Jack's welcome (<see cref="WelcomeBack"/>).</summary>
public sealed class WelcomeFacts
{
    /// <summary>The name Jack says: the display name, the account name, or the game's driver name; "" for none.</summary>
    public string Name { get; init; } = "";
    /// <summary>Sessions with a timed lap, on every track.</summary>
    public int Sessions { get; init; }
    /// <summary>The track of the last session with a timed lap, as it is said ("Spa Francorchamps").</summary>
    public string Track { get; init; } = "";
    /// <summary>The sessions on that track, newest first: the last drive is the first.</summary>
    public SessionRecall? Recall { get; init; }
    /// <summary>The corner Jack worked on there with that car, on the map as he names it; null for none.</summary>
    public TrackTurn? FocusTurn { get; init; }
}

/// <summary>One sentence of the welcome: a coach trigger of Jack's and what goes in it.</summary>
public sealed record WelcomeLine(string Trigger, params object[] Args);

/// <summary>
/// Jack's welcome when PitCrew starts, for a player who has driven with it before (the owner, 23 October 2026: "I also want to
/// change the welcome message when PitCrew starts for returning players. Jack should welcome them back by name. And suggest
/// what to do based on previous results"). A greeting by name, then one suggestion from the last time, the first that fits:
///
///  1. a break of two weeks or more: easy laps first;
///  2. a race last time: how it went (won, places gained, places lost, the result) and what comes next;
///  3. a practice with a corner Jack worked on: go back and see if it stuck (spaced review, as the corner coach does on track);
///  4. offs and spins: start calm;
///  5. quicker session after session: keep it going;
///  6. the best lap standing still for three practice sessions: something new (a setup step with Carlo, a race);
///  7. practice only on that track, three times or more: ready to race there;
///  8. else where we were last time.
/// A player without earlier sessions hears Jack's first-time line ("startup"), as before.
/// </summary>
public static class WelcomeBack
{
    public const int LongBreakDays = 14;
    /// <summary>Spins or offs in the last session that make "start calm".</summary>
    private const int CalmSpins = 3;
    private const int CalmOffs = 4;
    /// <summary>Three practice bests within this much of each other (s): standing still.</summary>
    private const float PlateauSpread = 0.25f;
    private const int RaceReadySessions = 3;

    public static List<WelcomeLine> Lines(WelcomeFacts f, DateTime nowUtc)
    {
        var lines = new List<WelcomeLine>
        {
            f.Name.Trim().Length > 0 ? new WelcomeLine("jack_welcome_back", f.Name.Trim()) : new WelcomeLine("jack_welcome_back_anon"),
        };
        if (Suggestion(f, nowUtc) is { } next) lines.Add(next);
        return lines;
    }

    private static WelcomeLine? Suggestion(WelcomeFacts f, DateTime nowUtc)
    {
        var sessions = f.Recall?.Sessions ?? Array.Empty<SessionMemory>();
        if (sessions.Count == 0) return null;
        var last = sessions[0];
        string track = f.Track;

        if (last.StartedUtc > DateTime.MinValue && (nowUtc - last.StartedUtc).TotalDays >= LongBreakDays)
            return new WelcomeLine("jack_welcome_long_break", track);

        if (last.IsRace && last.FinishRank is int rank and > 0)
        {
            if (rank == 1) return new WelcomeLine("jack_welcome_race_won", track);
            if (last.GridRank is int grid and > 0)
            {
                if (rank < grid) return new WelcomeLine("jack_welcome_race_gained", track, rank, grid);
                if (rank > grid + 2) return new WelcomeLine("jack_welcome_race_lost", track, rank, grid);
            }
            return new WelcomeLine("jack_welcome_race", track, rank);
        }

        if (last.IsPracticeLike && f.FocusTurn != null) return new WelcomeLine("jack_welcome_focus", track, f.FocusTurn);

        if (last.Spins >= CalmSpins || last.OffDistances.Count >= CalmOffs) return new WelcomeLine("jack_welcome_calm", track);

        if (f.Recall!.ImprovingSessions >= 2) return new WelcomeLine("jack_welcome_improving", track);

        // The practice bests with this car in the same conditions, the last three
        var bests = sessions
            .Where(s => s.IsPracticeLike && s.BestLap > 0 && s.Laps >= 3 && s.Wet == last.Wet
                        && string.Equals(s.Car, last.Car, StringComparison.OrdinalIgnoreCase))
            .Take(3).Select(s => s.BestLap).ToList();
        if (bests.Count == 3 && bests.Max() - bests.Min() <= PlateauSpread) return new WelcomeLine("jack_welcome_plateau", track);

        if (!sessions.Any(s => s.IsRace) && sessions.Count(s => s.IsPracticeLike) >= RaceReadySessions)
            return new WelcomeLine("jack_welcome_race_ready", track);

        return new WelcomeLine("jack_welcome_last", track);
    }

    /// <summary>
    /// A track's name as it is said: "SpaFrancorchamps" is "Spa Francorchamps", "Laguna_Seca" is "Laguna Seca", "ImolaAMS2" is
    /// "Imola" (the games' own names, as the sessions keep them).
    /// </summary>
    public static string SpokenTrack(string? track)
    {
        if (string.IsNullOrWhiteSpace(track)) return "";
        var s = track.Replace('_', ' ');
        s = Regex.Replace(s, @"\s*AMS2\s*$", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"(?<=\p{Ll})(?=\p{Lu})", " ");
        s = Regex.Replace(s, @"\b(19|20)\d\d\b", "");
        return Regex.Replace(s, @"\s{2,}", " ").Trim();
    }

    /// <summary>
    /// The name as Jack says it to the player: the first name of "André de Jong" (a name of two or three words), else the
    /// whole name ("The Stig", "Speedy").
    /// </summary>
    public static string SpokenName(string? name)
    {
        var words = (name ?? "").Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length is < 2 or > 3) return string.Join(' ', words);
        string first = words[0];
        bool personal = first.Length >= 2 && char.IsUpper(first[0]) && first.Skip(1).All(char.IsLetter)
                        && first.ToLowerInvariant() is not ("the" or "de" or "el" or "la" or "le" or "der" or "die" or "het" or "mr" or "dr");
        return personal ? first : string.Join(' ', words);
    }
}
