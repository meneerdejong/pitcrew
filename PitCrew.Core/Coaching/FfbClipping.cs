using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;

namespace PitCrewSharp.Core.Coaching;

/// <summary>
/// How much of a lap the steering wheel clips, and where most (28 October 2026). RaceRoom gives the force feedback it sends as
/// a share of the wheel's full force before it is clamped (TelemetryData.SteeringForceOutput, the in-game FFB graph since 21
/// October): beyond 1 the wheel sends its maximum whatever the front tyres do, so the driver cannot feel them start to slide.
/// A lap that clipped a lot gives a <see cref="Report"/> for Jack, who suggests turning the force feedback down.
///
/// Pure logic, one frame at a time. A moment at full force in a long fast corner is normal; it takes a share of the lap and a
/// few seconds in all before it is worth a word.
/// </summary>
public sealed class FfbClipping
{
    /// <summary>The wheel's full scale.</summary>
    public const float ClipLevel = 1f;
    /// <summary>Slower than this (m/s, 50 km/h) is not counted: parking and the pit lane say nothing about the setting.</summary>
    public const float MinSpeed = 14f;
    /// <summary>A lap clipping this share of its driving time, and at least <see cref="MinClipSeconds"/>, is reported.</summary>
    public const double ShareToReport = 0.05;
    public const double MinClipSeconds = 1.5;
    /// <summary>A lap needs this much counted driving to be judged (an out-lap from the pits has less).</summary>
    public const double MinLapSeconds = 20;
    /// <summary>Where it clips, in pieces of the lap this long (m).</summary>
    public const float Bucket = 50f;

    /// <summary>One lap's clipping: its share of the driving time, the seconds, and the lap distance where it clipped most.</summary>
    public readonly record struct Report(double Share, double Seconds, float WorstAt);

    private int _lap = -1;
    private double _lastNow = double.NaN;
    private double _driving, _clipping;
    private readonly Dictionary<int, double> _where = new();

    public void Reset()
    {
        _lap = -1;
        _lastNow = double.NaN;
        StartLap();
    }

    /// <summary>One frame (<paramref name="now"/> in seconds on any clock that runs with the game); at the start of a new lap
    /// the report of the lap before when it clipped enough, otherwise null.</summary>
    public Report? Update(TelemetryData t, double now)
    {
        Report? done = null;
        if (t.LapsCompleted != _lap)
        {
            if (_lap >= 0 && t.LapsCompleted == _lap + 1) done = Finish();
            _lap = t.LapsCompleted;
            StartLap();
        }
        // A pause or a stutter is no driving time
        double dt = double.IsNaN(_lastNow) ? 0 : Math.Clamp(now - _lastNow, 0, 0.25);
        _lastNow = now;
        if (!float.IsFinite(t.SteeringForceOutput) || t.PitMode != PitMode.None || t.Speed < MinSpeed) return done;

        _driving += dt;
        if (MathF.Abs(t.SteeringForceOutput) > ClipLevel)
        {
            _clipping += dt;
            int piece = (int)(MathF.Max(0, t.LapDistance) / Bucket);
            _where[piece] = _where.GetValueOrDefault(piece) + dt;
        }
        return done;
    }

    private Report? Finish()
    {
        if (_driving < MinLapSeconds || _clipping < MinClipSeconds || _clipping / _driving < ShareToReport) return null;
        int worst = _where.MaxBy(p => p.Value).Key;
        return new Report(_clipping / _driving, _clipping, worst * Bucket + Bucket / 2);
    }

    private void StartLap()
    {
        _driving = _clipping = 0;
        _where.Clear();
    }
}
