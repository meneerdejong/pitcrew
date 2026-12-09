using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Experiments;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services;

/// <summary>
/// The proef van de week (Docs/PROEF-VAN-DE-WEEK.md): when the driver joined this week's proef, Jack runs it in a practice,
/// qualifying or time trial. He picks the corner, says which variant comes next, says after each pass what it was, and at
/// the end what came out of it. Meanwhile his own corner work waits (like for calm laps): two coaches in one corner, one
/// asking for the brake point of the best pass and one for a variant, would only confuse. The measuring is
/// <see cref="ExperimentRunner"/>; the app saves and sends the outcome (<see cref="OnExperimentDone"/>).
/// </summary>
public partial class CoachingEngine
{
    private ExperimentWeek? _experimentWeek;
    private bool _experimentJoined;
    private bool _experimentStartWithB;
    private ExperimentRunner? _experiment;

    /// <summary>A line of the proef has to wait at most this long for the air to be clear; after that it is dropped.</summary>
    private const int ExperimentLineWaitSeconds = 20;

    /// <summary>Something happened in the proef (the card shows how far it is).</summary>
    public event EventHandler<ExperimentEvent>? OnExperimentEvent;

    /// <summary>The proef is done: the outcome to save and send.</summary>
    public event EventHandler<ExperimentOutcome>? OnExperimentDone;

    /// <summary>The proef running now, or null.</summary>
    public ExperimentRunner? Experiment => _experiment;

    /// <summary>The game of the session, for the outcome.</summary>
    public string? GameName => _gameName;
    public string? TrackNameNow => _trackName;
    public string? CarNameNow => _carName;

    /// <summary>
    /// This week's proef and whether the driver joined it; <paramref name="startWithB"/> is the variant the app drew for this
    /// driver this week (Fase 0: half of the drivers start with A, half with B). Takes effect at the next session start.
    /// </summary>
    public void SetExperiment(ExperimentWeek? week, bool joined, bool startWithB)
    {
        _experimentWeek = week;
        _experimentJoined = joined;
        _experimentStartWithB = startWithB;
        if (!joined) _experiment = null;
    }

    /// <summary>While a proef runs, Jack's own corner work waits.</summary>
    private bool ExperimentHolds => _experiment is { Done: false };

    /// <summary>From OnSessionStart, after the corner coach started: a new proef when this session can run one.</summary>
    private void StartExperiment(TelemetryData t)
    {
        _experiment = null;
        if (!_experimentJoined || _experimentWeek is not { } week || !week.Experiment.CanRun) return;
        if (DriftMode || RallyMode || DestructionMode || CornerModeFor(t.SessionState) != CoachMode.Technique) return;
        if (!week.IsOn(DateTime.UtcNow)) return;
        _experiment = new ExperimentRunner(week.Experiment, _experimentStartWithB, DateTime.UtcNow);
        AppLog.Sync.Append($"[{DateTime.Now:HH:mm:ss.fff}] Experiment: {week.Experiment.Slug} started, first {_experiment.StartVariant}{Environment.NewLine}");
    }

    /// <summary>Jack's opening line when a proef runs: instead of his usual session intro.</summary>
    private bool SayExperimentIntro()
    {
        if (_experiment == null || _experimentWeek == null) return false;
        SayExperiment(_experiment.IsScore ? "exp_intro_score" : "exp_intro", _experimentWeek.Text("title"));
        return true;
    }

    /// <summary>Every pass Jack measured live (CornerCoach.RunMeasured).</summary>
    private void OnExperimentRun(CornerRun run, bool counted)
    {
        if (_experiment is not { Done: false } runner || _cornerCoach?.Map is not { } map || _experimentWeek is not { } week) return;
        List<ExperimentEvent> events;
        try { events = runner.OnRun(run, counted, map, DateTime.UtcNow); }
        catch (Exception ex)
        {
            AppLog.Sync.Append($"[{DateTime.Now:HH:mm:ss.fff}] Experiment: pass failed: {ex}{Environment.NewLine}");
            return;
        }
        foreach (var e in events)
        {
            AppLog.Sync.Append($"[{DateTime.Now:HH:mm:ss.fff}] Experiment: {e.Kind} T{run.TurnNumber} lap {run.Lap} {e.Variant} -> {e.Next} ({e.CountA}/{e.CountB}) {e.Value:F2}{Environment.NewLine}");
            SayExperimentEvent(e, runner, week);
            OnExperimentEvent?.Invoke(this, e);
            if (e.Kind == ExperimentEventKind.Done && runner.Outcome is { } outcome) OnExperimentDone?.Invoke(this, outcome);
        }
    }

    private void SayExperimentEvent(ExperimentEvent e, ExperimentRunner runner, ExperimentWeek week)
    {
        string Label(string? variant) => variant == null ? "" : week.Label(variant);
        string corner = e.Turn != null ? CornerCoachPhrases.ShortName(e.Turn) : "";
        switch (e.Kind)
        {
            case ExperimentEventKind.CornerChosen when e.Next == null:
                SayExperiment("exp_corner_reference", corner);
                break;
            case ExperimentEventKind.CornerChosen:
                SayExperiment("exp_corner", corner, Label(e.Next));
                break;
            case ExperimentEventKind.ReferenceDone:
                SayExperiment("exp_reference_done", UsualText(runner.Definition, e.Value), Label(e.Next));
                break;
            case ExperimentEventKind.Counted:
                SayExperiment("exp_counted", Label(e.Variant), Label(e.Next));
                break;
            case ExperimentEventKind.CountedOther:
                SayExperiment("exp_counted_other", Label(e.Variant), Label(e.Next));
                break;
            case ExperimentEventKind.Unclear:
                SayExperiment("exp_unclear", Label(e.Next));
                break;
            case ExperimentEventKind.NotCounted when e.Reason != "pit":
                SayExperiment("exp_not_counted", Label(e.Next));
                break;
            case ExperimentEventKind.LapDone when !float.IsNaN(e.Value):
                SayExperiment("exp_lap_spread", Metres(e.Value));
                break;
            case ExperimentEventKind.Done when runner.Outcome is { } o:
                if (runner.IsScore)
                    SayExperiment(o.TargetMet == true ? "exp_done_score_met" : "exp_done_score_missed", Metres(o.Score ?? 0));
                else if (o.Better(runner.Definition) is { } better && o.Primary is { } p)
                    SayExperiment("exp_done_clear", Label(better), DifferenceText(p.Measure, MathF.Abs(p.Difference)));
                else
                    SayExperiment("exp_done_unclear");
                break;
        }
    }

    private static string Metres(float m) => L.Count("speech.meters", Math.Round(m, 1), m.ToString("0.#", L.Culture));

    /// <summary>The usual way through, as Jack says it: the speed at the slowest point, or where the throttle comes on.</summary>
    private static string UsualText(ExperimentDefinition definition, float value) => definition.Detector == "apex_speed"
        ? L.Count("speech.kph", Math.Round(value), value.ToString("0", L.Culture))
        : value >= 0 ? L.Get("speech.after_apex", Metres(value)) : L.Get("speech.before_apex", Metres(-value));

    /// <summary>A difference in the unit of its measure: seconds, km/h or (for grip) a percentage is not said, only the size.</summary>
    private static string DifferenceText(string measure, float size) => ExperimentMeasures.Unit(measure) switch
    {
        "s" => L.Count("speech.seconds", Math.Round(size, 2), size.ToString("0.00", L.Culture)),
        "km/h" => L.Count("speech.kph", Math.Round(size, 1), size.ToString("0.#", L.Culture)),
        _ => size.ToString("0.0", L.Culture),
    };

    /// <summary>
    /// A line of the proef. It waits for the air to be clear (no count-down, no spotter, the usual gap between lines), but not
    /// for the cooldown of its own kind: after every pass there is a line, and that is the point of the proef.
    /// </summary>
    private void SayExperiment(string trigger, params object[] values)
    {
        var template = _responseManager.GetRandomResponse("Jack", trigger);
        if (string.IsNullOrEmpty(template)) return;
        var text = SafeFormat(template, values);
        if (string.IsNullOrEmpty(text)) return;
        _ = Task.Run(async () =>
        {
            for (int waited = 0; waited <= ExperimentLineWaitSeconds; waited++)
            {
                if (!CueWindowHolds && !SpotterHolding && (SpeechNow - _lastCoachMessage).TotalSeconds >= MinMessageInterval / 2)
                {
                    Speak(text, "Jack", trigger, essential: true);
                    return;
                }
                await Task.Delay(1000);
            }
        });
    }
}
