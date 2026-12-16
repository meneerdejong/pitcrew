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
///  - A race: the race itself (RaceTactics: the start, attack and defend, places won and lost, traffic, the last laps, an
///    off or a spin) and, since 16 December 2026, the corner work and the remarks as in practice. From 11 November until
///    then every lesson stayed out of a race; the owner after an AMS2 race with hardly a word from Jack: "Jack should coach
///    as much as possible on the sliders highest setting. If a player wants Jack, Carlo or Fred talk less they can just use
///    the appropriate slider". Still not in a race: the drill of calm laps, which costs places.
///
/// Carlo already had his own split (setup and tyres in practice; the plan, the stops, the fuel and the field in a race).
/// The detectors keep counting in a race: Carlo's setup advice after it uses them.
/// </summary>
public partial class CoachingEngine
{
    /// <summary>A session in which a drill of calm laps makes sense: practice, test, time trial. Not qualifying, not a race.</summary>
    private bool DrillSession => _sessionType is SessionState.Practice or SessionState.Test or SessionState.TimeAttack;
}
