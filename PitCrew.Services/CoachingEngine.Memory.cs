using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Setup;
using PitCrewSharp.Core.SharedMemory;

namespace PitCrewSharp.Services;

/// <summary>
/// The coaches' memory of earlier sessions on this track (SessionRecall, the owner 21 October 2026: "let the coaches have memory
/// of previous sessions"):
///  - Jack: the one thing worth knowing from before, a lap that beats every earlier session, today against before at the end
///    (CornerCoach.Memory);
///  - Carlo: in a practice, the setup step he advised last time with this car;
///  - Fred and Ed: in a quiet spell of the race, how the player did here last time (RaceCommentary.SetPlayerHistory).
/// At the end of a session the engine notes what the telemetry does not keep (the place in the class, Carlo's last step), for
/// the next time (<see cref="MemoryNote"/>).
/// </summary>
public partial class CoachingEngine
{
    private SessionRecall? _recall;
    private bool _carloMemoryPending;
    private double _memoryStartedAt = double.NaN;
    /// <summary>Carlo's memory line waits this long into the session: his own opening lines come first.</summary>
    private const double CarloMemoryAfterSeconds = 45;
    private const double CarloMemoryUntilSeconds = 240;

    /// <summary>What the app read of the earlier sessions on this track; set after the session started (null: none).</summary>
    public void SetSessionRecall(SessionRecall? recall)
    {
        _recall = recall;
        if (_cornerCoach != null) _cornerCoach.Recall = recall;
        _commentary.SetPlayerHistory(recall?.LastRace);
        _carloMemoryPending = recall?.LastSameCar?.SetupStep is { Length: > 0 }
                              && _sessionType is SessionState.Practice or SessionState.Test or SessionState.Qualify;
    }

    public SessionRecall? Recall => _recall;

    /// <summary>What the other PitCrew drivers find hard on this circuit (CommunityInsights); set when the server answered.</summary>
    public void SetCommunityInsights(IReadOnlyList<CommunityCorner>? corners)
    {
        if (_cornerCoach != null) _cornerCoach.Community = corners;
    }

    private void ResetMemory()
    {
        _recall = null;
        _carloMemoryPending = false;
        _memoryStartedAt = double.NaN;
    }

    /// <summary>Every tick: Carlo's memory line at a free moment early in the session.</summary>
    private void UpdateMemory()
    {
        if (!_carloMemoryPending) return;
        double now = PracticeNow;
        if (double.IsNaN(_memoryStartedAt)) _memoryStartedAt = now;
        double since = now - _memoryStartedAt;
        if (since > CarloMemoryUntilSeconds) { _carloMemoryPending = false; return; }
        if (since < CarloMemoryAfterSeconds || !CarloEnabled || !CanSpeak("mem_carlo_setup")) return;
        if (_recall?.LastSameCar?.SetupStep is not { } step || ParseSetupStep(step) is not { } change || _carloPhrases == null)
        {
            _carloMemoryPending = false;
            return;
        }
        // The car must still have that adjustment (a class profile can change between versions), and it must be possible: not
        // on the limit the driver told him about ("camber is already on the max", three times on 23 October 2026)
        if (_engineer?.Car is { } car && (!car.Has(change.Param) || car.Blocked(change.Param, change.Axle, change.Direction)))
        {
            _carloMemoryPending = false;
            return;
        }
        var template = _responseManager.GetRandomResponse("Carlo", "mem_carlo_setup");
        if (string.IsNullOrEmpty(template)) { _carloMemoryPending = false; return; }
        if (Speak(SafeFormat(template, _carloPhrases.Describe(change)) ?? template, "Carlo", "mem_carlo_setup"))
            _carloMemoryPending = false;
    }

    /// <summary>"AntiRollBar|Rear|Down|ExitOversteer" as Carlo noted it (<see cref="FormatSetupStep"/>).</summary>
    public static SetupChange? ParseSetupStep(string step)
    {
        var parts = step.Split('|');
        if (parts.Length < 4) return null;
        if (!Enum.TryParse<SetupParam>(parts[0], out var p) || !Enum.TryParse<Axle>(parts[1], out var a)
            || !Enum.TryParse<Adjust>(parts[2], out var d) || !Enum.TryParse<Symptom>(parts[3], out var why)) return null;
        return new SetupChange(p, a, d, why, 0, 1);
    }

    public static string FormatSetupStep(SetupChange c) => $"{c.Param}|{c.Axle}|{c.Direction}|{c.Why}";

    /// <summary>
    /// At the end of a session, for the next time here: the place in the race (in the class in a multiclass race), the grid
    /// place and the field, and Carlo's last setup step. Nulls for what the session did not have.
    /// </summary>
    public (int? FinishRank, int? GridRank, int? FieldSize, string? ClassName, string? SetupStep) MemoryNote()
    {
        int? finish = null, grid = null, field = null;
        string? cls = null;
        if (_sessionType == SessionState.Race && _commentary.PlayerResult() is { } result)
            (finish, grid, field, cls) = (result.Rank, result.Grid > 0 ? result.Grid : null, result.Field, result.Class);
        string? setup = _engineer?.LastAdvised is { } c ? FormatSetupStep(c) : null;
        return (finish, grid, field, cls, setup);
    }
}
