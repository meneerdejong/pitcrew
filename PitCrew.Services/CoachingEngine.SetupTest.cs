using System.Globalization;
using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.Setup;

namespace PitCrewSharp.Services;

/// <summary>
/// Carlo's setup advice as a test (9 December 2026, <see cref="SetupTest"/>): when he advises a change in practice, PitCrew
/// keeps the corners of that stint, sees at the next stint whether the setting changed, measures the corners after, and
/// Carlo says whether it helped. Only the first change he says in a stint is tested: three at once cannot be told apart.
/// The card on Carlo's tab shows the same, with what was compared (<see cref="OnSetupTest"/>).
/// </summary>
public partial class CoachingEngine
{
    private SetupTest? _setupTest;
    private SetupChange? _setupTestAdvice;
    private int _setupTestStint = -1;
    private readonly List<CornerRun> _stintRuns = new();
    private (string Trigger, object[] Args, DateTime Until)? _setupTestLine;

    /// <summary>A setup test began, moved on or was judged (the card on Carlo's tab).</summary>
    public event EventHandler<SetupTest>? OnSetupTest;

    /// <summary>One more every time the setup test moves on (a host that polls, like the Linux app, redraws on a change).</summary>
    public int SetupTestRevision { get; private set; }

    private void RaiseSetupTest(SetupTest test)
    {
        SetupTestRevision++;
        OnSetupTest?.Invoke(this, test);
    }

    /// <summary>The setup test of this session, or null.</summary>
    public SetupTest? SetupTestNow => _setupTest;

    private void ResetSetupTest()
    {
        _setupTest = null;
        _setupTestAdvice = null;
        _setupTestStint = -1;
        lock (_stintRuns) _stintRuns.Clear();
        _setupTestLine = null;
        SetupTestRevision++;
    }

    /// <summary>A counted pass of a corner (CornerCoach.RunMeasured).</summary>
    private void OnSetupTestRun(CornerRun run, bool counted)
    {
        if (!counted || _engineer == null) return;
        lock (_stintRuns)
        {
            _stintRuns.Add(run);
            _setupTest?.AddRun(_engineer.StintNumber, run);
        }
    }

    /// <summary>From Carlo's tick: a new advice, a new stint, the verdict on the track, and the line waiting to be said.</summary>
    private void UpdateSetupTest(TelemetryData t)
    {
        if (_engineer == null) return;
        int stint = _engineer.StintNumber;

        if (stint != _setupTestStint)
        {
            bool first = _setupTestStint < 0;
            _setupTestStint = stint;
            lock (_stintRuns) _stintRuns.Clear();
            if (!first && _setupTest is { } test && test.State != SetupTestState.Done) NewStintForTest(test, stint, t);
        }

        // A new piece of advice: the first change Carlo said this stint becomes the test, once the last one is over
        if (_engineer.LastAdvised is { } advised && !ReferenceEquals(advised, _setupTestAdvice))
        {
            _setupTestAdvice = advised;
            bool busy = _setupTest is { State: SetupTestState.Waiting or SetupTestState.NotInCar } running
                && running.AdviceStint == stint;
            if (!busy && _setupTest is not { State: SetupTestState.Measuring })
            {
                List<CornerRun> earlier;
                lock (_stintRuns) earlier = _stintRuns.ToList();
                _setupTest = new SetupTest(advised, ValueOf(advised, t), stint, earlier);
                OnAwareness?.Invoke($"Carlo setup test: {advised.Param} {advised.Axle} {advised.Direction}, now {_setupTest.ValueBefore ?? "not seen"}, {_setupTest.PassesBefore} passes before");
                RaiseSetupTest(_setupTest);
            }
        }

        if (_setupTest is { } judging && judging.ReadyToJudge)
        {
            judging.Judge();
            Verdict(judging);
        }
        SayPendingSetupTestLine();
    }

    private void NewStintForTest(SetupTest test, int stint, TelemetryData t)
    {
        // LMU writes the setup it drives to its file: read it again, so the value after is the car's
        if (SetupCatalog.IsLmu(_gameName) && !string.IsNullOrWhiteSpace(t.CarName)) _engineer!.SetCar(CarProfile(_gameName, t));
        var before = test.State;
        var state = test.NewStint(stint, ValueOf(test.Change, t));
        if (state == SetupTestState.Done)
        {
            Verdict(test);
            return;
        }
        if (state == SetupTestState.NotInCar)
        {
            OnAwareness?.Invoke($"Carlo setup test: {test.Change.Param} still {test.ValueBefore} at the start of stint {stint}");
            if (before != SetupTestState.NotInCar) QueueSetupTestLine("ce_test_not_in", test.ValueBefore ?? "");
        }
        else if (state == SetupTestState.Measuring)
        {
            OnAwareness?.Invoke($"Carlo setup test: measuring, {test.Change.Param} {test.ValueBefore ?? "?"} -> {test.ValueAfter ?? "?"}");
            if (test.SeenChanged == true) QueueSetupTestLine("ce_test_seen", test.ValueBefore!, test.ValueAfter!);
            else QueueSetupTestLine("ce_test_start");
        }
        RaiseSetupTest(test);
    }

    private void Verdict(SetupTest test)
    {
        OnAwareness?.Invoke(FormattableString.Invariant(
            $"Carlo setup test: {test.Verdict}, {test.Corners.Count} corners, {test.LapDifference:+0.000;-0.000} s a lap (noise {test.LapNoise:F3}), {test.PassesBefore}/{test.PassesAfter} passes"));
        string seconds = MathF.Abs(test.LapDifference).ToString("0.0#", CultureInfo.CurrentCulture);
        switch (test.Verdict)
        {
            case SetupTestVerdict.Better: QueueSetupTestLine("ce_test_better", seconds); break;
            case SetupTestVerdict.Worse: QueueSetupTestLine("ce_test_worse", seconds); break;
            case SetupTestVerdict.Unclear: QueueSetupTestLine("ce_test_unclear"); break;
            case SetupTestVerdict.TooFew: QueueSetupTestLine("ce_test_too_few"); break;
        }
        RaiseSetupTest(test);
    }

    /// <summary>
    /// The setting's value as the game shows it: brake bias, TC and ABS from the telemetry (every game that gives them),
    /// the rest from what Carlo knows of the car (the setup screen in AMS2 and RaceRoom, the setup file in LMU). Null when
    /// PitCrew cannot see it.
    /// </summary>
    private string? ValueOf(SetupChange change, TelemetryData t) => change.Param switch
    {
        SetupParam.BrakeBias when t.BrakeBias > 0 => (t.BrakeBias * (t.BrakeBias <= 1 ? 100 : 1)).ToString("0.0", CultureInfo.InvariantCulture),
        SetupParam.TractionControl when t.TractionControlSetting > 0 => t.TractionControlSetting.ToString(CultureInfo.InvariantCulture),
        SetupParam.Abs when t.AntiLockSetting > 0 => t.AntiLockSetting.ToString(CultureInfo.InvariantCulture),
        _ => _engineer?.Car?.CurrentValue(change.Param, change.Axle),
    };

    /// <summary>One line at a time; it waits up to a minute for the air to be clear, then it is dropped (the card keeps it).</summary>
    private void QueueSetupTestLine(string trigger, params object[] args) =>
        _setupTestLine = (trigger, args, DateTime.UtcNow.AddSeconds(60));

    private void SayPendingSetupTestLine()
    {
        if (_setupTestLine is not { } line) return;
        if (DateTime.UtcNow > line.Until) { _setupTestLine = null; return; }
        if (!CarloEnabled || !CanSpeak(line.Trigger)) return;
        var template = _responseManager.GetRandomResponse("Carlo", line.Trigger);
        _setupTestLine = null;
        if (string.IsNullOrEmpty(template)) { OnAwareness?.Invoke($"Carlo {line.Trigger}: no line"); return; }
        var text = line.Args.Length == 0 ? template : SafeFormat(template, line.Args);
        if (text.Contains('{')) return;
        Speak(text, "Carlo", line.Trigger, essential: true);
    }
}
