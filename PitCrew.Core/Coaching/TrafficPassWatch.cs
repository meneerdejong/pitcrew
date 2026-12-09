using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;

namespace PitCrewSharp.Core.Coaching;

/// <summary>
/// Notices when the player gets past a car that was close in front: the moment Jack can say something good about driving
/// in traffic. In a full practice at Laguna Seca (2 October, 48 AI cars of three classes) most corners had a car within a
/// second in front, so the corner coach could not judge them and Jack fell silent; passing that traffic well is driving too.
///
/// A pass: a car was within <see cref="CloseSeconds"/> in front of you, and within <see cref="PassSeconds"/> it is at least
/// <see cref="BehindMeters"/> behind you while still driving at speed (a car that spun or stopped is not passed, it is
/// avoided). A car that went into the pits, or pulled away again, is forgotten.
///
/// How long you were held up (<see cref="LastHeldSeconds"/>) is the time you followed it at its speed, not the time it was in
/// range: a Hypercar catching a GT3 is in range for many seconds without waiting at all ("You waited behind Au and went when
/// it was on. Well done." - "I did not wait", twice, LMU Monza 23 October). A car that slows down while you do not (it let
/// you by) was not passed by your decision ("That pass was not my choice"): its pass counts as not held.
/// </summary>
public sealed class TrafficPassWatch
{
    public const float CloseSeconds = 1.5f;
    public const double PassSeconds = 45;
    public const float BehindMeters = 25f;
    /// <summary>Following, not catching: the gap closes slower than this (m/s, about 9 km/h).</summary>
    public const float HeldClosingMs = 2.5f;
    /// <summary>The gap is measured over steps this long (s): from positions 50 ms apart a few centimetres are metres a second.</summary>
    private const double StepSeconds = 0.5;
    /// <summary>It let you by: its speed fell to this share of what it was a few seconds before, and clearly more than yours.</summary>
    private const float YieldShare = 0.85f;
    private const double YieldLookBack = 2.5;

    private sealed class Follow
    {
        public double Since, LastAt, Held;
        public float LastGap;
        public readonly Queue<(double At, float Car, float Me)> Speeds = new();
    }

    private readonly Dictionary<string, Follow> _follow = new();

    /// <summary>How long you followed the car just passed at its speed (s): held up, or straight past.</summary>
    public double LastHeldSeconds { get; private set; }

    /// <summary>The car just passed slowed down for you (for the log).</summary>
    public bool LastYielded { get; private set; }

    public void Reset() => _follow.Clear();

    /// <summary>
    /// One frame. Returns the car just passed (its participant), or null. <paramref name="isPlayer"/> tells the player's own
    /// entry apart (by name or position: the game's player name need not match the car's).
    /// </summary>
    public ParticipantData? Update(TelemetryData t, double now, Func<ParticipantData, bool> isPlayer)
    {
        float length = t.TrackLength;
        if (length < 500f || t.Participants.Length < 2 || t.PitMode != PitMode.None) return null;
        float reach = Math.Max(30f, t.Speed * CloseSeconds);
        ParticipantData? passed = null;
        foreach (var p in t.Participants)
        {
            if (!p.IsActive || string.IsNullOrEmpty(p.Name) || isPlayer(p)) continue;
            if (p.PitMode != PitMode.None) { _follow.Remove(p.Name); continue; }
            float d = p.CurrentLapDistance - t.LapDistance;
            if (d > length / 2f) d -= length;
            else if (d < -length / 2f) d += length;

            if (d > 0 && d < reach)
            {
                if (!_follow.TryGetValue(p.Name, out var f))
                    _follow[p.Name] = f = new Follow { Since = now, LastAt = now, LastGap = d };
                else if (now - f.LastAt >= StepSeconds)
                {
                    double step = now - f.LastAt;
                    if (step < 2 && (f.LastGap - d) / step < HeldClosingMs) f.Held += step;
                    f.LastAt = now;
                    f.LastGap = d;
                }
                f.Speeds.Enqueue((now, p.Speed, t.Speed));
                while (f.Speeds.Count > 2 && now - f.Speeds.Peek().At > YieldLookBack + 1.5) f.Speeds.Dequeue();
                continue;
            }
            if (!_follow.TryGetValue(p.Name, out var gone)) continue;
            if (now - gone.Since > PassSeconds || d > reach * 2) { _follow.Remove(p.Name); continue; }
            if (d < -BehindMeters && d > -400f)
            {
                _follow.Remove(p.Name);
                if (p.Speed > t.Speed * 0.6f && passed == null)
                {
                    passed = p;
                    LastYielded = Yielded(gone, now);
                    LastHeldSeconds = LastYielded ? 0 : gone.Held;
                }
            }
        }
        return passed;
    }

    /// <summary>
    /// While you were close behind, its speed dropped well below what it was a few seconds before, and yours did not (both
    /// braking for a corner is no yield).
    /// </summary>
    private static bool Yielded(Follow f, double now)
    {
        if (f.Speeds.Count < 4) return false;
        var last = f.Speeds.Last();
        var before = f.Speeds.FirstOrDefault(s => last.At - s.At <= YieldLookBack + 0.5 && last.At - s.At >= YieldLookBack - 0.5);
        if (before.At == 0 || before.Car < 5f || before.Me < 5f) return false;
        float car = last.Car / before.Car, me = last.Me / before.Me;
        return car < YieldShare && car < me - 0.1f;
    }
}
