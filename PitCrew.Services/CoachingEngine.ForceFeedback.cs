using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;

namespace PitCrewSharp.Services;

/// <summary>
/// Jack on a wheel that clips (28 October 2026, PitCrew.Core/Coaching/FfbClipping): after a lap where the force feedback was
/// past the wheel's full scale for a good part, once a session, with the corner where it clipped most. A clipping wheel sends
/// the same force whatever the front tyres do, so the driver cannot feel the grip go. Only RaceRoom gives the number (its FFB
/// graph), and only to a driver with a force feedback wheel: without one the number is the game's sum for none.
///
/// Carlo says it since 28 October 2026 (the owner: "being it a hardware setting I think this advice would be better coming from
/// Carlo. Also I can not change my FFB settings mid race"): in practice and qualifying at a quiet moment, worded for the next
/// visit to the box; in a race only once the flag has fallen.
/// </summary>
public partial class CoachingEngine
{
    private readonly FfbClipping _ffbClipping = new();
    // The signal of a game whose force feedback scale is not proven yet: only a line per lap in the log (FfbSignalLog)
    private readonly FfbSignalLog _ffbSignal = new();
    private FfbClipping.Report? _ffbReport;
    private bool _ffbDone;

    /// <summary>A force feedback wheel is attached: null asks DirectInput once (ForceFeedbackDevices); the test tools set it.</summary>
    public bool? ForceFeedbackWheel { get; set; }

    private void ResetFfbClipping()
    {
        _ffbClipping.Reset();
        _ffbSignal.Reset();
        _ffbReport = null;
        _ffbDone = false;
    }

    private void UpdateFfbClipping(TelemetryData t)
    {
        if (float.IsFinite(t.SteeringForceRaw)
            && _ffbSignal.Update(t, CornerClock?.Invoke() ?? _cornerClock.Elapsed.TotalSeconds) is { } lap)
            OnAwareness?.Invoke(lap.ToString());
        if (_ffbDone || !float.IsFinite(t.SteeringForceOutput)) return;
        double now = CornerClock?.Invoke() ?? _cornerClock.Elapsed.TotalSeconds;
        if (_ffbClipping.Update(t, now) is { } report) _ffbReport = report;
        if (_ffbReport is not { } r || !CarloEnabled) return;
        // Nothing to change in a race: after the flag
        if (_sessionType is SessionState.Race or SessionState.FormationLap && t.RaceState != RaceState.Finished) return;

        ForceFeedbackWheel ??= ForceFeedbackDevices.Attached();
        if (ForceFeedbackWheel != true)
        {
            _ffbDone = true;
            OnAwareness?.Invoke($"Carlo ffb_clipping not said: no force feedback wheel ({r.Share:P0} of the lap past full scale)");
            return;
        }
        string? corner = CornerNameAt(r.WorstAt);
        string trigger = corner != null ? "ffb_clipping_at" : "ffb_clipping";
        if (!CanSpeak(trigger)) return;   // the report waits for a quiet moment
        var msg = _responseManager.GetRandomResponse("Carlo", trigger);
        string? line = string.IsNullOrEmpty(msg) ? null : corner != null ? SafeFormat(msg, corner) : msg;
        if (string.IsNullOrEmpty(line) || line.Contains('{'))
        {
            _ffbDone = true;
            OnAwareness?.Invoke($"Carlo {trigger}: no line");
            return;
        }
        if (!Speak(line, "Carlo", trigger)) return;
        _ffbDone = true;
        OnAwareness?.Invoke($"Carlo {trigger}: the wheel clipped {r.Share:P0} of the lap ({r.Seconds:F1} s), most at {r.WorstAt:F0} m");
    }
}

/// <summary>Whether a force feedback device is attached, asked of DirectInput once per run; null on Linux (no DirectInput).</summary>
internal static class ForceFeedbackDevices
{
    private static readonly Lazy<bool?> Probe = new(() =>
    {
#if WINDOWS
        try
        {
            using var di = new SharpDX.DirectInput.DirectInput();
            return di.GetDevices(SharpDX.DirectInput.DeviceClass.GameControl,
                SharpDX.DirectInput.DeviceEnumerationFlags.AttachedOnly | SharpDX.DirectInput.DeviceEnumerationFlags.ForceFeedback).Count > 0;
        }
        catch (Exception) { return null; }
#else
        return null;
#endif
    });

    public static bool? Attached() => Probe.Value;
}
