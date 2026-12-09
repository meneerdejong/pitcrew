namespace PitCrewSharp.Core.Coaching;

/// <summary>
/// What has just been said, by which coach, so a second coach does not say it again: Max calls a rival into the pits, and
/// Fred's "pit stop for ..." and Carlo's "the car ahead has boxed" about the same car are dropped (and the other way round:
/// whoever says it first owns it). A topic is a short key ("pit-in:Bas Hendriks", "hazard:slow"); a whole line is a topic
/// too, so two coaches never say the very same words within <see cref="TextSeconds"/>.
///
/// A coach may repeat himself: his own cooldowns decide that. Pure, with a clock passed in (seconds).
/// </summary>
public sealed class SpeechTopics
{
    /// <summary>A topic belongs to the coach who said it this long.</summary>
    public const double TopicSeconds = 60;
    public const double TextSeconds = 20;

    private readonly Dictionary<string, (double At, string Coach)> _said = new(StringComparer.OrdinalIgnoreCase);

    public void Reset() => _said.Clear();

    /// <summary>Someone else said this within the window.</summary>
    public bool TakenByOther(string topic, string coach, double now, double window = TopicSeconds) =>
        _said.TryGetValue(topic, out var s) && now - s.At < window && !string.Equals(s.Coach, coach, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The coach may say it (nobody else did within the window), and it is now his. False: drop the line.
    /// </summary>
    public bool TryClaim(string topic, string coach, double now, double window = TopicSeconds)
    {
        if (TakenByOther(topic, coach, now, window)) return false;
        _said[topic] = (now, coach);
        if (_said.Count > 200)
            foreach (var old in _said.Where(x => now - x.Value.At > TopicSeconds * 2).Select(x => x.Key).ToList())
                _said.Remove(old);
        return true;
    }

    /// <summary>The same words from another coach within <see cref="TextSeconds"/>: false.</summary>
    public bool TryClaimText(string text, string coach, double now) =>
        string.IsNullOrWhiteSpace(text) || TryClaim("text:" + Normalise(text), coach, now, TextSeconds);

    private static string Normalise(string text) =>
        new string(text.Where(c => char.IsLetterOrDigit(c) || c == ' ').ToArray()).Trim().ToLowerInvariant();

    /// <summary>The topic of a driver going into the pits.</summary>
    public static string PitIn(string driver) => "pit-in:" + driver;
    /// <summary>... and coming out.</summary>
    public static string PitOut(string driver) => "pit-out:" + driver;
    /// <summary>Something slow, stopped or crashed on the track ahead (Max's hazard calls and the slow-car flag).</summary>
    public const string HazardAhead = "hazard:ahead";
    /// <summary>A faster car coming up behind (Max's call and the blue flag).</summary>
    public const string FasterBehind = "faster:behind";

    /// <summary>Anyone, the same coach too, said this within the window: for one coach's two ways of saying the same thing (Max's
    /// "slow car ahead" and the slow-car flag).</summary>
    public bool SaidWithin(string topic, double now, double window) =>
        _said.TryGetValue(topic, out var s) && now - s.At < window;
}
