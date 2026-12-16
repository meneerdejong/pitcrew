namespace PitCrewSharp.Core.Coaching;

/// <summary>
/// The brake trainer's zones for Jack (13 December 2026). The owner, after the first drives with the beeps: "I rather have
/// Jack comment on what the driver did", and "he should not forget to compliment drivers when they do well". A zone's verdict
/// (<see cref="BrakeZoneResult.Verdict"/>) is kept until its corner is over and is then one of the things Jack can say about
/// that corner, next to the shifts, the line and the exit (CornerCoach.CornerTalk). Until 16 December it was a line of its
/// own straight after the zone, and in a race nearly everything Jack said was about the brake pedal.
/// </summary>
public sealed partial class CornerCoach
{
    private readonly Dictionary<int, (BrakeZoneResult Zone, int Lap)> _brakeZones = new();
    private readonly Dictionary<int, BrakeZoneVerdict> _brakeLast = new();

    private void ResetBrakeTalk()
    {
        _brakeZones.Clear();
        _brakeLast.Clear();
    }

    /// <summary>A braking zone of the brake trainer ended (BrakeTrainer.ZoneFinished): kept for the word about its corner.</summary>
    public void BrakeZoneDone(BrakeZoneResult zone)
    {
        if (!Teaching || _map is not { Provisional: false } map || _trace == null || map.TurnByNumber(zone.Turn) is not { } turn) return;
        // The lap the corner's apex is in, as the corner is measured: a zone before the line can belong to the next lap
        int lap = (int)MathF.Round((_trace.LatestU - turn.Apex) / _trackLength);
        _brakeZones[zone.Turn] = (zone, lap);
    }
}
