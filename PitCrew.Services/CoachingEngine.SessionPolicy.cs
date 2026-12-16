using PitCrewSharp.Core.SharedMemory;

namespace PitCrewSharp.Services;

/// <summary>
/// What Jack says depends on what the session is for (the owner, 11 November 2026, after a race in which Jack kept teaching:
/// "The rear is coming around on entry. Try braking in a straighter line", "Give me three calm laps at ninety percent",
/// "Nice work! No more oversteer there", all in the middle of a twenty-minute race with a car behind).
///
///  - Practice, test and time trial are for learning: the corner work with its count-down, the remarks on the balance,
///    lock-ups and coasting, the calm-laps drill, praise for what improved, the consistency of the laps.
///  - Qualifying keeps the corner work and the remarks, without the drill: nobody gives three laps away there.
///  - A race is for racing. Jack's lessons stay out of it: no balance, lock-up, coasting or wet-driving lesson, no drill,
///    no consistency verdict. What he says there is the race itself (RaceTactics: the start, attack and defend, places
///    won and lost, traffic, the last laps, an off or a spin) and one thing about the driving when it is quiet: the
///    clean-air tip, which names the corner that costs the most when nobody is within 2.5 seconds, once in five laps.
///
/// Carlo already had his own split (setup and tyres in practice; the plan, the stops, the fuel and the field in a race).
/// The detectors keep counting in a race: Carlo's setup advice after it uses them.
/// </summary>
public partial class CoachingEngine
{
    /// <summary>A race or its formation lap: no lessons from Jack.</summary>
    private bool RacingNow => _sessionType is SessionState.Race or SessionState.FormationLap;

    /// <summary>A session in which a drill of calm laps makes sense: practice, test, time trial. Not qualifying, not a race.</summary>
    private bool DrillSession => _sessionType is SessionState.Practice or SessionState.Test or SessionState.TimeAttack;
}
