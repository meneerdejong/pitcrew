using PitCrewSharp.Core.Coaching;

namespace PitCrewSharp.Services.Ai;

/// <summary>
/// One point of the plan for the next session on a track, made by the AI coach at the end of a debrief (plan_next_session,
/// Docs/PLAN-AI-COACHING.md part 4): a corner and what to work on there. The first point becomes Jack's focus corner for the
/// next session with this car here (coach_focus): he checks it first when the data still points there and opens with it
/// (mem_focus_again). That is the bridge between the AI and the rules: the AI decides what to work on, the rules deliver
/// it on track at the right moment.
/// </summary>
/// <param name="SessionId">The session the debrief was about.</param>
/// <param name="Corner">The corner, as the corner map numbers it (the circuit's own numbers where known).</param>
/// <param name="Aspect">One of <see cref="Aspects"/>.</param>
/// <param name="Why">The coach's reason in the driver's language, for the record and the next debrief; never spoken.</param>
public sealed record FocusPoint(int SessionId, int Corner, string Aspect, string? Why)
{
    /// <summary>
    /// What to work on: the rungs of Jack's skill ladder (SkillLadder), lowest first, each with the finding it stands for
    /// in his own focus record.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, (FindingKind Finding, SkillRung Rung)> Aspects =
        new Dictionary<string, (FindingKind, SkillRung)>
        {
            ["consistency"] = (FindingKind.BrakePointVaries, SkillRung.Consistency),
            ["minimum_speed"] = (FindingKind.ApexSlow, SkillRung.Rotation),
            ["line"] = (FindingKind.LineApexWide, SkillRung.Line),
            ["trail_braking"] = (FindingKind.ReleaseTooEarly, SkillRung.TrailBraking),
            ["brake_point"] = (FindingKind.BrakeEarly, SkillRung.BrakePoint),
        };

    public FindingKind Finding => Aspects[Aspect].Finding;
    public SkillRung Rung => Aspects[Aspect].Rung;
}

/// <summary>A saved plan: the session the debrief was about, when it was saved, its points in order.</summary>
public sealed record CoachFocusPlan(int SessionId, DateTime SavedUtc, IReadOnlyList<FocusPoint> Points);
