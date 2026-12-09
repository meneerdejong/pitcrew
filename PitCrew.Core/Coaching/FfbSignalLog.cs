using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;

namespace PitCrewSharp.Core.Coaching;

/// <summary>
/// One line per lap about a force feedback signal whose scale is not proven (TelemetryData.SteeringForceRaw, 9 December 2026):
/// AC, ACC, AC EVO, AC Rally and LMU give one, but nothing says whether 1 is the wheel's full force or whether the game clamps
/// it. A wheel that clips sits flat at one level: the line gives the lap's peak, how long the signal stayed within 2% of it,
/// and how long it was past 1. A peak that comes back lap after lap at the same value, with time spent on it, is the ceiling.
/// After a test drive per game that proves it, the reader fills SteeringForceOutput and Carlo's clipping advice works there.
///
/// Pure logic, one frame at a time, the same counting as <see cref="FfbClipping"/> (driving time only, pit lane left out).
/// </summary>
public sealed class FfbSignalLog
{
    /// <summary>Within this share of the lap's peak counts as "at the peak".</summary>
    public const float AtPeak = 0.98f;

    /// <summary>One lap: the peak (absolute), seconds within 2% of it, seconds past 1, and the counted driving seconds.</summary>
    public readonly record struct Lap(int Number, float Peak, double AtPeakSeconds, double PastOneSeconds, double DrivingSeconds)
    {
        public override string ToString() => FormattableString.Invariant(
            $"FFB signal lap {Number}: peak {Peak:F3}, {AtPeakSeconds:F1} s at the peak ({Share(AtPeakSeconds):P1}), {PastOneSeconds:F1} s past 1 ({Share(PastOneSeconds):P1}) of {DrivingSeconds:F0} s driving");

        private double Share(double seconds) => DrivingSeconds > 0 ? seconds / DrivingSeconds : 0;
    }

    private int _lap = -1;
    private double _lastNow = double.NaN;
    // The lap's frames as (value, seconds): the peak is only known at the end. At 60 Hz a long lap is a few thousand pairs.
    private readonly List<(float Value, double Seconds)> _frames = new();

    public void Reset()
    {
        _lap = -1;
        _lastNow = double.NaN;
        _frames.Clear();
    }

    /// <summary>One frame; at the start of a new lap the line for the lap before, when it had driving with the signal.</summary>
    public Lap? Update(TelemetryData t, double now)
    {
        Lap? done = null;
        if (t.LapsCompleted != _lap)
        {
            if (_lap >= 0 && t.LapsCompleted == _lap + 1) done = Finish(_lap + 1);
            _lap = t.LapsCompleted;
            _frames.Clear();
        }
        double dt = double.IsNaN(_lastNow) ? 0 : Math.Clamp(now - _lastNow, 0, 0.25);
        _lastNow = now;
        if (!float.IsFinite(t.SteeringForceRaw) || t.PitMode != PitMode.None || t.Speed < FfbClipping.MinSpeed) return done;
        if (_frames.Count < 100_000) _frames.Add((MathF.Abs(t.SteeringForceRaw), dt));
        return done;
    }

    private Lap? Finish(int number)
    {
        double driving = 0;
        float peak = 0;
        foreach (var (v, s) in _frames) { driving += s; peak = MathF.Max(peak, v); }
        if (driving < FfbClipping.MinLapSeconds || peak <= 0) return null;
        double atPeak = 0, pastOne = 0;
        foreach (var (v, s) in _frames)
        {
            if (v >= peak * AtPeak) atPeak += s;
            if (v > 1f) pastOne += s;
        }
        return new Lap(number, peak, atPeak, pastOne, driving);
    }
}
