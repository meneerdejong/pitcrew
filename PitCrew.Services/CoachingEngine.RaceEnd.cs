using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Core.Strategy;

namespace PitCrewSharp.Services;

/// <summary>
/// The end of the race, from Jack (16 December 2026). The owner, after a race with Fred off: "the race was ended and I had no
/// idea. Jack did not tell me something like, ok three more laps to go, keep your focus. Or great driving, bring it in."
/// How many laps there are to go comes from <see cref="RaceCountdown"/> (the lines from RaceTactics, at the line); here the
/// flag: Jack says that it is over, where the player finished and what the race was worth, and the coaching stops. Fred and
/// Ed keep their own finish for the listener; Jack speaks to the driver, with or without them.
/// </summary>
public partial class CoachingEngine
{
    private readonly RaceCountdown _raceCountdown = new();
    private bool _raceEndSaid;
    private int _placeAtStart;

    private void ResetRaceEnd()
    {
        _raceCountdown.Reset();
        _raceEndSaid = false;
        _placeAtStart = 0;
    }

    /// <summary>Every tick of a session, also on the grid and after the flag.</summary>
    private void UpdateRaceEnd(TelemetryData t)
    {
        if (_sessionType != SessionState.Race || DriftMode || RallyMode || DestructionMode) return;
        _raceCountdown.Update(t, extraLapAfterClock: IsAms2);
        var (place, cars) = OwnPlace(t);
        if (!_raceCountdown.Over)
        {
            // The place on the grid; with the app started in the race, where the player was then
            if (t.RaceState == RaceState.NotStarted || _placeAtStart == 0) _placeAtStart = place;
            return;
        }
        if (_raceEndSaid || _cornerCoach == null || t.LapsCompleted < 1) return;
        _raceEndSaid = true;
        if (!JackEnabled) return;

        var result = new CoachMessage { Priority = 9, Topic = "race-final", MaxDelay = 60f };
        int gained = _placeAtStart > 0 && place > 0 ? _placeAtStart - place : 0;
        string key = place <= 0 ? "rc_finish_plain"
            : place == 1 && cars > 1 ? "rc_finish_win"
            : place <= 3 && cars >= 6 ? "rc_finish_podium"
            : gained >= 2 ? "rc_finish_gained"
            : gained <= -3 ? "rc_finish_lost"
            : "rc_finish_place";
        result.Add(key, new RacePosition(Math.Max(1, place)), Math.Abs(gained));
        _cornerCoach.FinishRace(result);
    }

    private bool IsAms2 => _gameName.Contains("Automobilista", StringComparison.OrdinalIgnoreCase)
                           || _gameName.Contains("AMS2", StringComparison.OrdinalIgnoreCase);

    /// <summary>The player's place and the number of cars, among the cars of the player's own class.</summary>
    private static (int Place, int Cars) OwnPlace(TelemetryData t)
    {
        var field = t.Participants.Where(p => p.IsActive && !string.IsNullOrEmpty(p.Name)).ToList();
        var me = field.FirstOrDefault(p => p.Name == t.PlayerName) ?? field.FirstOrDefault(p => p.RacePosition == t.Position);
        if (me == null || string.IsNullOrEmpty(me.CarClass) || field.All(p => p.CarClass == me.CarClass))
            return (t.Position, Math.Max(field.Count, t.NumParticipants));
        var own = field.Where(p => p.CarClass == me.CarClass).ToList();
        return (own.Count(p => p.RacePosition > 0 && p.RacePosition < me.RacePosition) + 1, own.Count);
    }
}
