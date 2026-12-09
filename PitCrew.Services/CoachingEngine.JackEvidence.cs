using PitCrewSharp.Core.Coaching;

namespace PitCrewSharp.Services;

/// <summary>
/// The evidence beside Jack's advice (9 December 2026): what his focus on a corner rests on (<see cref="FocusEvidence"/>),
/// and what the passes since show, against the same reference. The card on Jack's tab draws it (<see cref="JackEvidenceCard"/>).
/// </summary>
public partial class CoachingEngine
{
    private readonly List<float> _jackEvidenceAfter = new();

    /// <summary>Jack's current focus and what it rests on; null before he chose one this session.</summary>
    public FocusEvidence? JackEvidence { get; private set; }

    /// <summary>The clean passes of the focus corner since he chose it (corner + exit, s).</summary>
    public IReadOnlyList<float> JackEvidenceSince { get { lock (_jackEvidenceAfter) return _jackEvidenceAfter.ToList(); } }

    /// <summary>One more every time the evidence changes (a new focus or a new pass of it).</summary>
    public int JackEvidenceRevision { get; private set; }

    /// <summary>A new focus, or a pass of the corner being worked on.</summary>
    public event EventHandler? OnJackEvidence;

    private void HookJackEvidence(CornerCoach coach)
    {
        coach.FocusEvidenceReady += evidence =>
        {
            lock (_jackEvidenceAfter) _jackEvidenceAfter.Clear();
            JackEvidence = evidence;
            OnAwareness?.Invoke(FormattableString.Invariant(
                $"Jack focus T{evidence.Turn} (said as {evidence.Label}) {evidence.Kind}: {evidence.Loss:F2} s at stake against {(evidence.RivalName != null ? "the fastest driver" : evidence.ReferenceFromHistory ? "own best (earlier session)" : "own best")}, {evidence.CleanPasses}/{evidence.Passes} clean passes"));
            RaiseJackEvidence();
        };
        coach.RunMeasured += (run, counted) =>
        {
            if (!counted || !run.Valid || JackEvidence is not { } e || run.TurnNumber != e.Turn || !float.IsFinite(run.TechTime)) return;
            lock (_jackEvidenceAfter) _jackEvidenceAfter.Add(run.TechTime);
            RaiseJackEvidence();
        };
    }

    private void ResetJackEvidence()
    {
        JackEvidence = null;
        lock (_jackEvidenceAfter) _jackEvidenceAfter.Clear();
        RaiseJackEvidence();
    }

    private void RaiseJackEvidence()
    {
        JackEvidenceRevision++;
        OnJackEvidence?.Invoke(this, EventArgs.Empty);
    }
}
