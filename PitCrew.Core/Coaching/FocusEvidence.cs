namespace PitCrewSharp.Core.Coaching;

/// <summary>
/// What Jack's focus on one corner rests on (9 December 2026): shown beside his advice, so the driver can see what he
/// compared and how sure it is.
/// </summary>
/// <param name="Turn">The corner (map number).</param>
/// <param name="Label">The corner as the driver hears it (the circuit's own number when the track guide has it).</param>
/// <param name="Kind">What he works on there.</param>
/// <param name="Rung">The step of the skill ladder it belongs to.</param>
/// <param name="Loss">The time at stake (s a lap): the usual pass against the reference.</param>
/// <param name="RivalName">The fastest driver whose pass is the reference; null when it is the driver's own best pass.</param>
/// <param name="ReferenceLap">The lap of the reference pass.</param>
/// <param name="ReferenceFromHistory">The own best pass comes from an earlier session, not this one.</param>
/// <param name="ReferenceTime">The reference's time through the corner (corner + exit, s).</param>
/// <param name="CleanPasses">Passes of this corner in this session that counted.</param>
/// <param name="Passes">All passes of this corner in this session.</param>
public readonly record struct FocusEvidence(int Turn, int Label, FindingKind Kind, SkillRung Rung, float Loss, string? RivalName, int ReferenceLap,
    bool ReferenceFromHistory, float ReferenceTime, int CleanPasses, int Passes)
{
    /// <summary>Fewer clean passes than this and the comparison is a first impression, said as such.</summary>
    public const int MinComparable = 3;

    public bool Comparable => CleanPasses >= MinComparable;
}
