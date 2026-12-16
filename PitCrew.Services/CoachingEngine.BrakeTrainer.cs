using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;

namespace PitCrewSharp.Services;

/// <summary>
/// The brake trainer (13 December 2026): a meter on top of the HUD that shows the brake pedal and the green zone to keep it
/// in, from Jack's own measures of the corner (<see cref="BrakeTrainer"/>). A mode the player switches on; the HUD reads
/// <see cref="BrakeMeterNow"/> every frame. Not in drift, on a rally stage or in the destruction mode (no corner map there).
///
/// With its sound on (<see cref="BrakeTrainerSound"/>, the owner the same day) four beeps count down to each brake point and
/// a rhythm follows the target pressure through the zone (<see cref="BrakeBeeper"/>, played by <see cref="BrakeBeepVoice"/>
/// through the cue player). While the beeps are on Jack does not count down himself (the owner, after his first drives: Jack
/// was in the way of the beeps); after a braking zone he says how it went instead (<see cref="OnBrakeZone"/>). No count-down
/// beeps while the spotter has the air, and the beeps go down while a coach speaks.
/// </summary>
public partial class CoachingEngine
{
    private readonly BrakeTrainer _brakeTrainer = new();
    private bool _brakeZoneHooked;
    private volatile BrakeMeterState? _brakeMeter;
    private bool _brakeTrainerEnabled;
    private readonly BrakeBeeper _brakeBeeper = new();
    private BrakeBeepVoice? _brakeBeeps;
    private CuePlayer? _brakeBeepCues;
    private bool _brakeTrainerSound = true;

    /// <summary>The brake trainer's beeps (a setting of the app, under the trainer's own; on by default).</summary>
    public bool BrakeTrainerSound
    {
        get => _brakeTrainerSound;
        set
        {
            _brakeTrainerSound = value;
            if (!value) StopBrakeBeeps();
            ApplyJackCountdown();
        }
    }

    /// <summary>How loud the beeps are next to the coaches (the player's slider): 1 is as they were made, up to 2.</summary>
    public float BrakeBeepVolume
    {
        get => _brakeBeepVolume;
        set
        {
            _brakeBeepVolume = Math.Clamp(value, 0f, 2f);
            if (_brakeBeeps != null) _brakeBeeps.Balance = _brakeBeepVolume;
        }
    }
    private float _brakeBeepVolume = 1f;

    /// <summary>One count-down beep now, as loud as in the car: for the volume slider.</summary>
    public void PreviewBrakeBeep()
    {
        if (_brakeBeeps == null || _brakeBeepCues == null) return;
        if (!_brakeBeepCues.Ready) _brakeBeepCues.EnsureStarted(_ttsService.DeviceNumber);
        _brakeBeeps.Volume = _ttsService.Volume;
        _brakeBeeps.Count(1, 0f);
    }

    /// <summary>From InitCornerCoach: the beeps go into the cue player, which is open for Jack's count-down anyway.</summary>
    private void AttachBrakeBeeps(CuePlayer cues)
    {
        _brakeBeepCues = cues;
        _brakeBeeps = new BrakeBeepVoice { Ducked = () => _ttsService.IsSpeaking || CuePlayer.AnyAudible, Balance = _brakeBeepVolume };
        cues.Attach(_brakeBeeps);
    }

    private void StopBrakeBeeps()
    {
        _brakeBeeper.Reset();
        _brakeBeeps?.Stop();
    }

    /// <summary>The beeps for this frame: the count-down to the next brake point, the rhythm of the target in a zone.</summary>
    private void UpdateBrakeBeeps(TelemetryData t, BrakeMeterState? meter, float now)
    {
        if (!_brakeTrainerSound || _brakeBeeps == null || _brakeBeepCues == null || _cornerCoach == null) return;
        if (!_brakeBeepCues.Ready) _brakeBeepCues.EnsureStarted(_ttsService.DeviceNumber);
        var options = _cornerCoach.Options;
        _brakeBeeper.Latency = options.AudioLatency
            + Math.Clamp(options.CueShift, -CornerCoachOptions.CueShiftMost, CornerCoachOptions.CueShiftMost);
        _brakeBeeps.Volume = _ttsService.Volume;
        bool hold = CueWindowHolds || SpotterHolding;
        foreach (var beep in _brakeBeeper.Count(_brakeTrainer.NextBrake, t.Speed, t.Brake, hold, now))
            _brakeBeeps.Count(beep.Count, beep.Delay);
        _brakeBeeps.SetRate(BrakeBeeper.Interval(meter));
    }

    /// <summary>The player switched the brake trainer on (a setting of the app).</summary>
    public bool BrakeTrainerEnabled
    {
        get => _brakeTrainerEnabled;
        set
        {
            _brakeTrainerEnabled = value;
            if (!value) { _brakeMeter = null; StopBrakeBeeps(); }
            ApplyJackCountdown();
        }
    }

    /// <summary>A braking zone ended: when Jack is not counting down, he says how it went (CornerCoach.BrakeZoneDone).</summary>
    private void OnBrakeZone(BrakeZoneResult zone)
    {
        if (_cornerCoach is not { } coach || coach.Options.CountdownEnabled || !JackEnabled) return;
        coach.BrakeZoneDone(zone);
    }

    /// <summary>For the HUD: what the brake meter shows now, or null to hide it. Safe to read from any thread.</summary>
    public BrakeMeterState? BrakeMeterNow => _brakeMeter;

    /// <summary>Every telemetry frame (AnalyzeTelemetry), after Jack has seen it.</summary>
    private void UpdateBrakeTrainer(TelemetryData t)
    {
        if (!_brakeTrainerEnabled || _cornerCoach == null || DriftMode || RallyMode || DestructionMode
            || t.PitMode != PitMode.None)
        {
            if (_brakeMeter != null) _brakeBeeps?.SetRate(null);
            _brakeMeter = null;
            return;
        }
        if (!_brakeZoneHooked) { _brakeTrainer.ZoneFinished += OnBrakeZone; _brakeZoneHooked = true; }
        float now = CornerClock?.Invoke() ?? (float)_cornerClock.Elapsed.TotalSeconds;
        var meter = _brakeTrainer.Update(_cornerCoach, t.LapDistance, t.Speed, t.Brake, now);
        _brakeMeter = meter;
        UpdateBrakeBeeps(t, meter, now);
    }

    /// <summary>Off the track or out of the car: nothing on the meter, no beeps.</summary>
    private void HideBrakeTrainer()
    {
        _brakeMeter = null;
        _brakeBeeps?.SetRate(null);
    }

    /// <summary>A new session: other corners, other targets.</summary>
    private void ResetBrakeTrainer()
    {
        _brakeTrainer.Reset();
        _brakeMeter = null;
        StopBrakeBeeps();
    }
}
