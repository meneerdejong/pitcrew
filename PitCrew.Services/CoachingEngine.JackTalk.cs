using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.SharedMemory;

namespace PitCrewSharp.Services;

/// <summary>
/// The driver talks to Jack on the voice-note button (TalkBack.Jack, the owner 23 October 2026: "I want to be able to tell Jack
/// that I want to practice a different corner. Or that there was traffic blocking me"). The corner coach does the work
/// (CornerCoach.Talk); a new corner is announced by the corner coach itself, the short answers come from here.
/// </summary>
public partial class CoachingEngine
{
    /// <summary>A corner request or a traffic report. Returns what happened (for the note's log), or "" when Jack did not answer.</summary>
    public string TellJack(TalkBackRequest r)
    {
        if (!JackEnabled) return "";
        return r.Ask switch
        {
            TalkBackAsk.Traffic => JackTraffic(),
            TalkBackAsk.NoTraffic => JackNoTraffic(),
            TalkBackAsk.Gear => JackGear(),
            TalkBackAsk.Corner when r.Corner is { } ask => JackCorner(ask),
            _ => "",
        };
    }

    private bool RaceSessionNow => _sessionType is SessionState.Race or SessionState.FormationLap;

    private string JackTraffic()
    {
        var (passes, focus) = _cornerCoach?.NoteTraffic() ?? (0, null);
        AppLog.Sync.Append($"[{DateTime.Now:HH:mm:ss.fff}] TalkBack: traffic, {passes} corner passes not counted{(focus != null ? $", focus T{focus.Label} among them" : "")}{Environment.NewLine}");
        return RaceSessionNow ? JackSays("talk_traffic_race")
             : focus != null ? JackSays("talk_traffic_corner", CornerCoachPhrases.ShortName(focus))
             : JackSays("talk_traffic");
    }

    /// <summary>"Traffic did not hinder me": the passes Jack threw away as traffic count; "" (a note) when there were none.</summary>
    private string JackNoTraffic()
    {
        var (passes, focus) = _cornerCoach?.NoteNoTraffic() ?? (0, null);
        AppLog.Sync.Append($"[{DateTime.Now:HH:mm:ss.fff}] TalkBack: no traffic, {passes} corner passes counted again{(focus != null ? $", focus T{focus.Label} among them" : "")}{Environment.NewLine}");
        if (passes == 0) return "";
        return focus != null ? JackSays("talk_no_traffic_corner", CornerCoachPhrases.ShortName(focus)) : JackSays("talk_no_traffic");
    }

    /// <summary>
    /// "What about the gear?": the gear of the best pass in the corner worked on (or the last one driven), and of the last pass
    /// when that was another. Across all drivers on the server the gear itself made no difference at the same apex speed
    /// (23 Oct 2026), so with two gears he says the speed through the middle is what counts.
    /// </summary>
    private string JackGear()
    {
        var now = _cornerCoach?.GearNow();
        AppLog.Sync.Append($"[{DateTime.Now:HH:mm:ss.fff}] TalkBack: gear, {(now is var (t, b, l) ? $"T{t.Label} best {b} last {l}" : "no corner")}{Environment.NewLine}");
        if (now is not var (turn, best, last) || best <= 0) return JackSays("talk_gear_none");
        string name = CornerCoachPhrases.ShortName(turn);
        return last > 0 && last != best
            ? JackSays("talk_gear_other", name, CornerCoachPhrases.GearWord(best), CornerCoachPhrases.GearWord(last))
            : JackSays("talk_gear", name, CornerCoachPhrases.GearWord(best));
    }

    private string JackCorner(CornerAsk ask)
    {
        if (RaceSessionNow) return JackSays("talk_corner_race");
        if (_cornerCoach is not { Mode: CoachMode.Technique } coach || coach.Map is not { Provisional: false } map)
            return JackSays("talk_corner_no_map");
        TrackTurn? wanted = null;
        if (ask.Kind != CornerAskKind.Another)
        {
            wanted = TalkBack.TurnFor(ask, map);
            // A name no corner has is probably no corner at all ("let's work on my braking"): it stays a note
            if (wanted == null) return ask.Kind == CornerAskKind.Named ? "" : JackSays("talk_corner_unknown");
        }
        var result = coach.RequestCorner(wanted);
        AppLog.Sync.Append($"[{DateTime.Now:HH:mm:ss.fff}] TalkBack: corner {ask.Kind}{(wanted != null ? $" T{wanted.Label}" : "")} -> {result}{Environment.NewLine}");
        return result switch
        {
            CornerRequestResult.Already => JackSays("talk_corner_already", CornerCoachPhrases.ShortName(wanted!)),
            CornerRequestResult.NotTeaching or CornerRequestResult.NoMap => JackSays("talk_corner_no_map"),
            CornerRequestResult.Calm => JackSays("talk_corner_calm"),
            CornerRequestResult.Late => JackSays("talk_corner_late"),
            // The corner coach says the rest in its own words, before the lines that wait
            _ => $"Corner {result}",
        };
    }

    /// <summary>A short answer of Jack's. Returns what he said, or "".</summary>
    private string JackSays(string trigger, params object[] args)
    {
        var template = _responseManager.GetRandomResponse("Jack", trigger);
        if (string.IsNullOrEmpty(template)) return "";
        var text = (args.Length > 0 ? SafeFormat(template, args) : template) ?? "";
        return SayReply(text, "Jack") ? text : "";
    }
}
