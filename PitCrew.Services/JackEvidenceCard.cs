using System.Globalization;
using System.Text;
using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Experiments;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services;

/// <summary>
/// The text of the card beside Jack's advice, for the Windows and the Linux app alike (9 December 2026): which corner he
/// works on and why, the reference (your own best pass, from this session or an earlier one, or the fastest driver's), the
/// time at stake, how many clean passes it rests on (fewer than three is called a first impression), and what the passes
/// since show against the same reference.
/// </summary>
public static class JackEvidenceCard
{
    public static string Text(FocusEvidence? evidence, IReadOnlyList<float> since)
    {
        if (evidence is not { } e) return L.Get("ui.jack_evidence.empty");
        var sb = new StringBuilder();
        sb.AppendLine(L.Get("ui.jack_evidence.focus", e.Label, L.Get(SkillLadder.NameKey(e.Rung))));
        sb.AppendLine(e.RivalName != null ? L.Get("ui.jack_evidence.ref_rival", e.RivalName)
            : e.ReferenceFromHistory ? L.Get("ui.jack_evidence.ref_history") : L.Get("ui.jack_evidence.ref_own"));
        sb.AppendLine(L.Get("ui.jack_evidence.at_stake", e.Loss.ToString("0.00", CultureInfo.CurrentCulture)));
        sb.AppendLine(L.Get("ui.jack_evidence.based", e.CleanPasses, e.Passes));
        if (!e.Comparable) sb.AppendLine(L.Get("ui.jack_evidence.first_impression"));
        sb.Append(since.Count == 0 ? L.Get("ui.jack_evidence.since_none")
            : L.Get("ui.jack_evidence.since", since.Count,
                ExperimentStats.Median(since).ToString("0.00", CultureInfo.CurrentCulture),
                e.ReferenceTime.ToString("0.00", CultureInfo.CurrentCulture)));
        return sb.ToString();
    }
}
