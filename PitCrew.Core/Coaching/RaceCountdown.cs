using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;

namespace PitCrewSharp.Core.Coaching;

/// <summary>
/// How many laps the player still has to drive in a race, and when it is over (16 December 2026). The owner, after a
/// 30-minute race with Fred off: "the race was ended and I had no idea." Jack's "three laps to go" only knew races set in
/// laps, and nothing told him of the flag: he coached the braking on for six minutes on the cool-down laps.
///
/// Races in laps and on the clock. The clock and the flag belong to the leader: the race ends when the leader finishes the
/// lap that was running when the time ran out (and one more lap where the game has that: AMS2, RaceRoom's own setting), and
/// everyone else at the next crossing after it. Needs no Carlo and no race plan.
/// </summary>
public sealed class RaceCountdown
{
    private bool _clockSeen;
    private int _expiryLap;
    private int _chequeredLap = -1;
    private float _leaderLaps, _leaderFrac, _leaderPace, _ownPace;
    private float _timeLeft = float.NaN;
    private int _lapsInEvent, _extra;
    private bool _known;

    /// <summary>The player has taken the flag.</summary>
    public bool Over { get; private set; }

    public void Reset()
    {
        _clockSeen = _known = Over = false;
        _expiryLap = 0;
        _chequeredLap = -1;
        _ownPace = _leaderPace = 0f;
        _timeLeft = float.NaN;
        _lapsInEvent = _extra = 0;
    }

    /// <summary>Every frame of a race.</summary>
    /// <param name="extraLapAfterClock">The game always drives one more lap after the lap the time ran out in (AMS2).</param>
    public void Update(TelemetryData t, bool extraLapAfterClock)
    {
        if (t.SessionState != SessionState.Race) { Over = false; return; }
        if (t.RaceState == RaceState.NotStarted) { Over = false; return; }

        float own = t.LapsCompleted + Fraction(t.LapDistance, t.TrackLength);
        (_leaderLaps, _leaderFrac) = (t.LapsCompleted, own - t.LapsCompleted);
        float pace = t.LastLapTime > 20f ? t.LastLapTime : t.BestLapTime;
        // A spin in the last lap says nothing about the laps to come
        _ownPace = t.BestLapTime > 20f ? Math.Min(pace, t.BestLapTime * 1.03f) : pace;
        _leaderPace = 0f;
        bool leaderHome = false;
        if (t.Position > 1 && t.Participants.FirstOrDefault(p => p.IsActive && p.RacePosition == 1 && p.Name != t.PlayerName) is { } leader)
        {
            float lead = leader.LapsCompleted + Fraction(leader.CurrentLapDistance, t.TrackLength);
            // Behind the player (the counters change on different ticks at the line) or absurdly far ahead: not trusted
            if (lead >= own - 0.02f && lead - own < Math.Max(5f, own))
            {
                (_leaderLaps, _leaderFrac) = (leader.LapsCompleted, lead - leader.LapsCompleted);
                _leaderPace = leader.LastLapTime > 20f ? leader.LastLapTime : leader.FastestLapTime;
                leaderHome = leader.RaceState == RaceState.Finished;
            }
        }
        if (_leaderPace <= 20f) _leaderPace = _ownPace;

        _lapsInEvent = t.LapsInEvent is > 0 and < 999 ? (int)t.LapsInEvent : 0;
        _extra = extraLapAfterClock || t.SessionAdditionalLaps == 1 ? 1 : 0;
        _timeLeft = t.SessionTimeRemaining;
        if (_timeLeft > 0) { _clockSeen = true; _expiryLap = 0; }
        else if (_clockSeen && _expiryLap == 0) _expiryLap = (int)_leaderLaps + 1;
        _leaderHome = leaderHome;
        _known = true;

        // The flag: the game's own word for it, or the laps of the race driven. A chequered flag on the dash counts from the
        // next crossing of the line, or at once when it comes just after one (games without a "finished").
        if (t.HighestFlag == FlagColour.Chequered)
        {
            if (_chequeredLap < 0) _chequeredLap = Fraction(t.LapDistance, t.TrackLength) < 0.05f ? t.LapsCompleted - 1 : t.LapsCompleted;
        }
        else if (_chequeredLap > t.LapsCompleted) _chequeredLap = -1;
        Over = t.RaceState == RaceState.Finished
               || (_lapsInEvent > 0 && t.LapsCompleted >= _lapsInEvent)
               || (_chequeredLap >= 0 && t.LapsCompleted > _chequeredLap);
    }

    private bool _leaderHome;

    private static float Fraction(float distance, float length) => length > 0 ? Math.Clamp(distance / length, 0f, 0.999f) : 0f;

    /// <summary>
    /// The laps to go for a player who has just completed <paramref name="lapsDone"/>, 0 at the flag, and whether that is
    /// certain (not a clock that may still make it one more or one less); null when the game gives no length.
    /// </summary>
    public (int Laps, bool Sure)? LapsToGo(int lapsDone)
    {
        if (!_known) return null;
        if (Over) return (0, true);
        float leader = Math.Max(lapsDone, _leaderLaps + _leaderFrac);
        int down = (int)(leader - lapsDone);
        int finishLap;      // the leader's last lap
        bool sure = true;
        float left;         // seconds until the leader takes the flag
        if (_lapsInEvent > 0)
        {
            finishLap = _lapsInEvent;
            left = (finishLap - leader) * _leaderPace;
        }
        else if (_clockSeen && _timeLeft <= 0)
        {
            finishLap = _expiryLap + _extra;
            left = (finishLap - leader) * _leaderPace;
        }
        else if (_clockSeen && _leaderPace > 20f)
        {
            float atZero = leader + _timeLeft / _leaderPace;
            finishLap = (int)MathF.Ceiling(atZero) + _extra;
            left = (finishLap - leader) * _leaderPace;
            // The leader is near the line when the clock runs out: a second either way is a lap
            float edge = MathF.Abs(atZero - MathF.Round(atZero)) * _leaderPace;
            sure = edge > Math.Max(2f, _timeLeft * 0.02f);
        }
        else return null;

        if (_leaderHome || left <= 0) return (0, true);
        int laps = Math.Max(1, finishLap - lapsDone - down);
        // A slower car is lapped again before the flag: it ends at the first crossing after the leader's finish
        if (_ownPace > 20f && _leaderPace > 20f)
        {
            float own = left / _ownPace;
            int slower = Math.Max(1, (int)MathF.Ceiling(own));
            if (slower < laps) { laps = slower; sure &= own - MathF.Floor(own) is > 0.04f and < 0.96f; }
        }
        return (laps, sure);
    }
}
