namespace PitCrewSharp.Core.Coaching;

/// <summary>
/// What the wheels are on, from the surface the game reports per wheel. Only Automobilista 2 gives it (the terrain
/// enum of its shared memory, Docs/SharedMemory/.../SharedMemory.h); every other game reports 0 (road), so nothing
/// here ever fires for them.
///
/// Two things matter to the coach:
///  - Off: the car on grass, gravel, sand or dirt (three wheels, or all four off the track with two there). The car lost
///    grip, the run says nothing about the corner.
///  - Wide: all four wheels beyond the edge of the track (tarmac run-off, the painted area outside the lines). The car
///    kept its grip, but it is outside the track limits: AMS2 did not invalidate the lap (Les Combes at Spa, 1 October,
///    four wheels on the run-off in the middle of the chicane most laps), so without this the coach took that cut as
///    the best way through and coached the driver towards it.
/// </summary>
public static class TrackSurface
{
    // The track itself: road, kerbs (rumble strips), drains at the edge, the legal painted concrete.
    private static readonly HashSet<uint> Track = new()
    {
        0, 1, 2, 3, 4, 5,      // road, low grip road, bumpy road 1-3, marbles
        10, 11,                // rumble strips, drains
        21, 25, 29, 35, 37,    // pavement, exit rumble strips, cobbles, damaged road, bumpy cobbles
        40, 41, 48, 50,        // B1/B2 rumbles, paint concrete, rally tarmac
        19, 20, 30, 31,        // dirt road, bumpy dirt road, sand road, baked clay: the track on a rallycross/dirt layout
    };

    // Surfaces that take the grip away.
    private static readonly HashSet<uint> NoGrip = new()
    {
        6, 7, 8, 9,            // grassy berms, grass, gravel, bumpy gravel
        15, 16, 17, 18,        // sand, bumpy sand, dirt, bumpy dirt
        22, 24, 27, 28,        // dirt bank, dry verge, long grass, slope grass
        42, 43,                // rough sand medium/heavy
    };

    /// <summary>
    /// Off: three wheels on grass or gravel, or the whole car off the track with two of them there. Two wheels dropping onto
    /// the grass on an exit, with the other two on the kerb, is running wide, not an off: with "two wheels" Jack said
    /// "you went off" a dozen times in a Formula V10 race at Cascais.
    /// </summary>
    public static bool IsOff(uint[]? terrain)
    {
        if (terrain == null || terrain.Length < 4) return false;
        int noGrip = 0, track = 0;
        for (int i = 0; i < 4; i++)
        {
            if (NoGrip.Contains(terrain[i])) noGrip++;
            else if (Track.Contains(terrain[i])) track++;
        }
        return noGrip >= 3 || (noGrip >= 2 && track == 0);
    }

    /// <summary>Wheels on grass, gravel, sand or dirt; -1 when the game does not report the surface.</summary>
    public static int NoGripWheels(uint[]? terrain)
    {
        if (terrain == null || terrain.Length < 4) return -1;
        int n = 0;
        for (int i = 0; i < 4; i++) if (NoGrip.Contains(terrain[i])) n++;
        return n;
    }

    /// <summary>The surfaces that are the track, for a query over stored telemetry (PostSessionAnalyzer).</summary>
    public static IReadOnlyCollection<uint> TrackCodes => Track;

    /// <summary>The surfaces that take the grip away, for a query over stored telemetry.</summary>
    public static IReadOnlyCollection<uint> NoGripCodes => NoGrip;

    public static bool IsWide(uint[]? terrain)
    {
        if (terrain == null || terrain.Length < 4) return false;
        for (int i = 0; i < 4; i++) if (Track.Contains(terrain[i])) return false;
        return true;
    }
}
