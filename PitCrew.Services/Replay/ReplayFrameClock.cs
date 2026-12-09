using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;

namespace PitCrewSharp.Services.Replay;

/// <summary>
/// Uses a native replay cursor when available, otherwise the same field cars' progress. Anonymous picture movement is a
/// speech-presence clock only: it cannot establish gaps, lap times or race hours. Packet counters alone never prove that
/// pictures are playing. Discontinuities start a fresh observation segment, without manufacturing race events.
/// </summary>
public sealed class ReplayFrameClock
{
    public enum Change { Baseline, Advanced, Waiting, Paused, Seek }
    public readonly record struct Step(Change Kind, float Seconds);
    private readonly Dictionary<string, (double Distance, float Speed)> _cars = new();
    private string _session = "";
    private DateTime _lastFrame, _lastMovement;
    private float _remaining;
    private string _source = "";
    private double _position;
    private readonly Dictionary<string, (float X, float Y, float Z)> _motion = new();
    public double ElapsedSeconds { get; private set; }

    public Step Read(TelemetryData frame, DateTime now)
    {
        string session = $"{frame.TrackName}|{frame.TrackVariation}|{frame.SessionState}|{frame.TrackLength:F0}|{frame.Replay?.TimelineId}";
        if (frame.Replay?.PositionSeconds is double position && double.IsFinite(position) && position >= 0)
            return ReadPosition(frame, now, session, position);
        var current = Cars(frame);
        if (current.Count == 0) return ReadMotion(frame, now, session);
        if (_source != "field" || _cars.Count == 0 || session != _session)
        {
            _source = "field";
            Baseline(current, frame, session, now);
            return new(Change.Baseline, 0);
        }

        double wall = Math.Max(0, (now - _lastFrame).TotalSeconds);
        var estimates = new List<double>();
        int backwards = 0, compared = 0;
        foreach (var (name, car) in current)
        {
            if (!_cars.TryGetValue(name, out var previous)) continue;
            compared++;
            double distance = car.Distance - previous.Distance;
            if (distance < -3) { backwards++; continue; }
            float speed = (car.Speed + previous.Speed) * 0.5f;
            if (distance > 0.01 && speed > 2) estimates.Add(distance / speed);
        }
        estimates.Sort();
        double seconds = estimates.Count > 0 ? estimates[estimates.Count / 2] : 0;

        // No matching cars, going backwards, a skipped section, or returning after a long missing feed: build a baseline,
        // never manufacture overtakes, finishers or lap records across that gap. Up to four-times playback is continuous.
        if (compared == 0 || backwards > compared / 2
            || seconds > Math.Max(0.5, wall * 4 + 0.15) || wall > 2)
        {
            Baseline(current, frame, session, now);
            return new(Change.Seek, 0);
        }

        // An actual game clock is more precise, where it agrees with the cars. Some replay feeds keep the live event
        // countdown ticking while the pictures are frozen, so a countdown on its own must never advance this clock.
        float countdown = _remaining - frame.SessionTimeRemaining;
        if (seconds > 0 && _remaining > 0 && frame.SessionTimeRemaining > 0
            && countdown > 0 && Math.Abs(countdown - seconds) < Math.Max(0.03, seconds * 0.5)) seconds = countdown;
        Remember(current, frame, now);
        if (seconds <= 0)
            return new((now - _lastMovement).TotalSeconds >= 0.35 ? Change.Paused : Change.Waiting, 0);

        _lastMovement = now;
        ElapsedSeconds += seconds;
        return new(Change.Advanced, (float)seconds);
    }

    public void Reset()
    {
        _cars.Clear(); _session = ""; ElapsedSeconds = 0;
        _motion.Clear(); _source = ""; _position = 0;
        _lastFrame = _lastMovement = default;
    }

    private void Baseline(Dictionary<string, (double Distance, float Speed)> cars, TelemetryData frame, string session, DateTime now)
    {
        _session = session;
        _lastMovement = now;
        Remember(cars, frame, now);
    }

    private void Remember(Dictionary<string, (double Distance, float Speed)> cars, TelemetryData frame, DateTime now)
    {
        _cars.Clear();
        foreach (var car in cars) _cars[car.Key] = car.Value;
        _remaining = frame.SessionTimeRemaining;
        _lastFrame = now;
    }

    private static Dictionary<string, (double Distance, float Speed)> Cars(TelemetryData frame)
    {
        var cars = new Dictionary<string, (double, float)>();
        if (frame.Replay is { FieldAvailable: false }) return cars;
        if (!float.IsFinite(frame.TrackLength) || frame.TrackLength < 100) return cars;
        foreach (var p in frame.Participants ?? Array.Empty<ParticipantData>())
            if (p.IsActive && p.Name.Length > 0 && float.IsFinite(p.CurrentLapDistance) && float.IsFinite(p.Speed)
                && p.CurrentLapDistance >= 0 && p.CurrentLapDistance <= frame.TrackLength && p.PitMode == PitMode.None)
                cars[string.IsNullOrEmpty(p.VehicleId) ? p.Name : "vehicle:" + p.VehicleId] =
                    (p.LapsCompleted * (double)frame.TrackLength + p.CurrentLapDistance, p.Speed);
        return cars;
    }

    private Step ReadPosition(TelemetryData frame, DateTime now, string session, double position)
    {
        if (_source != "position" || _session != session)
        {
            _source = "position"; _session = session; _position = position;
            _lastFrame = _lastMovement = now;
            return new(Change.Baseline, 0);
        }
        double wall = Math.Max(0, (now - _lastFrame).TotalSeconds);
        double seconds = position - _position;
        _position = position; _lastFrame = now;
        float speed = frame.Replay?.PlaybackSpeed is float rate && float.IsFinite(rate) && rate > 0 ? rate : 4;
        if (seconds < -0.002 || seconds > Math.Max(0.5, wall * Math.Max(4, speed) + 0.15) || wall > 2)
        { _lastMovement = now; return new(Change.Seek, 0); }
        if (frame.Replay?.PlaybackSpeed == 0 || seconds <= 0)
            return new(frame.Replay?.PlaybackSpeed == 0 || (now - _lastMovement).TotalSeconds >= 0.35 ? Change.Paused : Change.Waiting, 0);
        _lastMovement = now; ElapsedSeconds += seconds;
        return new(Change.Advanced, (float)seconds);
    }

    private Step ReadMotion(TelemetryData frame, DateTime now, string session)
    {
        var points = new Dictionary<string, (float X, float Y, float Z)>();
        if (frame.Replay?.FocusWorldPosition is { Length: >= 3 } p && p.Take(3).All(float.IsFinite))
            points["focus:" + frame.Replay.FocusId] = (p[0], p[1], p[2]);
        else
            foreach (var car in frame.OtherCars)
                if (float.IsFinite(car.X) && float.IsFinite(car.Y) && float.IsFinite(car.Z)) points[car.Id] = (car.X, car.Y, car.Z);
        bool baseline = _source != "motion" || _session != session;
        double wall = Math.Max(0, (now - _lastFrame).TotalSeconds);
        var moved = new List<double>();
        foreach (var (id, p2) in points)
            if (_motion.TryGetValue(id, out var p1))
                moved.Add(Math.Sqrt(Math.Pow(p2.X - p1.X, 2) + Math.Pow(p2.Y - p1.Y, 2) + Math.Pow(p2.Z - p1.Z, 2)));
        _motion.Clear();
        foreach (var point in points) _motion[point.Key] = point.Value;
        _source = "motion"; _session = session; _lastFrame = now;
        if (baseline)
        {
            _lastMovement = now;
            return new(Change.Baseline, 0);
        }
        if (moved.Count == 0)
            return new(points.Count > 0 ? Change.Seek : (now - _lastMovement).TotalSeconds >= 0.35 ? Change.Paused : Change.Waiting, 0);
        var moving = moved.Where(d => d > 0.005).OrderBy(d => d).ToArray();
        double distance = moving.Length > 0 ? moving[moving.Length / 2] : 0;
        double plausible = Math.Max(25, (frame.Replay?.VehicleTelemetryAvailable == true && float.IsFinite(frame.Speed)
            ? Math.Max(0, frame.Speed) : 150) * wall * 8 + 5);
        if (wall > 2 || distance > plausible) { _lastMovement = now; return new(Change.Seek, 0); }
        if (frame.Replay?.PlaybackSpeed == 0 || distance <= 0.005)
            return new(frame.Replay?.PlaybackSpeed == 0 || (now - _lastMovement).TotalSeconds >= 0.35 ? Change.Paused : Change.Waiting, 0);
        // With no native clock or coherent speed this is a speech/presence clock only. It must never create lap times,
        // gaps or race-hour claims; no field is available on this path.
        double seconds = frame.Replay?.PlaybackSpeed is float rate && float.IsFinite(rate) && rate > 0 ? wall * rate
            : frame.Replay?.VehicleTelemetryAvailable == true && frame.Speed > 2 ? distance / frame.Speed : wall;
        _lastMovement = now; ElapsedSeconds += seconds;
        return new(Change.Advanced, (float)seconds);
    }
}
