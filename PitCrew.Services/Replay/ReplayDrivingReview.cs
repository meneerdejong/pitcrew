using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;

namespace PitCrewSharp.Services.Replay;

/// <summary>
/// Small retrospective observations, never live coaching or a source of learned corner/setup data. Wheel-speed scale is
/// measured while rolling freely: AMS2 exposes rotations, not a reliable loaded tyre radius. No observation before that
/// calibration, on another camera, in a turn, in the pits, or while ABS is working.
/// </summary>
public sealed class ReplayDrivingReview
{
    public readonly record struct Line(string Persona, string Trigger);
    private readonly double[] _scale = new double[4];
    private float _calibration;
    private readonly float[] _lockTime = new float[2];
    private readonly bool[] _observed = new bool[2];
    private readonly int[] _occurrences = new int[2];
    private readonly double[] _lastJack = { -9999, -9999 }, _lastCarlo = { -9999, -9999 };
    private readonly Queue<(Line Line, double At)> _pending = new();
    private bool _otherCamera;
    private string _focusId = "";
    private double _time;

    public void Observe(TelemetryData t, float seconds)
    {
        if (t.Replay is { } evidence && (!evidence.VehicleTelemetryAvailable || !evidence.InputsAvailable || !evidence.WheelTelemetryAvailable))
        { Reset(); return; }
        if ((t.Replay?.FocusId ?? "") != _focusId) { Reset(); _focusId = t.Replay?.FocusId ?? ""; }
        if (t.ViewingOtherCar != _otherCamera) { Reset(); _otherCamera = t.ViewingOtherCar; }
        _time += seconds;
        if (t.Brake < 0.1f) Array.Clear(_observed);
        if (t.ViewingOtherCar && t.Replay?.VehicleTelemetryAvailable != true || seconds is <= 0 or > 0.3f || t.PitMode != PitMode.None || t.SpeedKph < 60
            || !float.IsFinite(t.Speed) || Math.Abs(t.Steering) > 0.06f || t.TyreRPS is not { Length: >= 4 } wheels
            || wheels.Any(w => !float.IsFinite(w))) { EndBraking(); return; }

        if (t.Brake < 0.01f && t.Throttle is > 0.15f and < 0.85f && wheels.All(w => Math.Abs(w) > 1))
        {
            for (int w = 0; w < 4; w++) _scale[w] += Math.Abs(wheels[w]) / t.Speed * seconds;
            _calibration += seconds;
        }
        if (_calibration < 2 || t.Brake < 0.4f || t.ABSActive) { EndBraking(); return; }

        bool front = Locked(0) && Locked(1), rear = Locked(2) && Locked(3);
        // Both axles slowing together can be a shared-memory car change or a frame with absent wheel data. An axle-specific
        // diagnosis is justified only when the other axle is still rotating normally.
        if (front == rear) { EndBraking(); return; }
        int axle = front ? 0 : 1;
        _lockTime[1 - axle] = 0;
        _lockTime[axle] += seconds;
        if (_lockTime[axle] < 0.35f || _observed[axle]) return;
        _observed[axle] = true;
        _occurrences[axle]++;
        if (_time - _lastJack[axle] >= 90)
        {
            _pending.Enqueue((new("Jack", front ? "replay_lock_front" : "replay_lock_rear"), _time));
            _lastJack[axle] = _time;
        }
        // A setup hypothesis needs repeated observations, separate braking zones, and a slow cadence.
        bool biasKnown = float.IsFinite(t.BrakeBias) && (t.BrakeBias is > 0.3f and < 0.8f or > 30 and < 80);
        if (_occurrences[axle] >= 3 && _time - _lastCarlo[axle] >= 300 && biasKnown)
        {
            _pending.Enqueue((new("Carlo", front ? "replay_bias_front" : "replay_bias_rear"), _time));
            _lastCarlo[axle] = _time;
        }
        while (_pending.Count > 2) _pending.Dequeue();

        bool Locked(int w) => Math.Abs(wheels[w]) / t.Speed < _scale[w] / _calibration * 0.55;
    }

    public Line? Take()
    {
        while (_pending.Count > 0)
        {
            var next = _pending.Dequeue();
            if (_time - next.At <= 4) return next.Line;
        }
        return null;
    }
    public void ClearPending() => _pending.Clear();

    public void Reset()
    {
        Array.Clear(_scale); Array.Clear(_occurrences); Array.Clear(_observed);
        Array.Fill(_lastJack, -9999); Array.Fill(_lastCarlo, -9999);
        _calibration = 0; _time = 0; _pending.Clear(); EndBraking();
    }

    private void EndBraking() => Array.Clear(_lockTime);
}
