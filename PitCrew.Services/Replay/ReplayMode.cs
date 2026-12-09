namespace PitCrewSharp.Services.Replay;

/// <summary>
/// The app is replaying recorded sessions (PitCrew.exe --replay, MainWindow.Replay.cs) instead of reading a game.
///
/// The coaches pick lines and wordings at random, so two runs of the same replay never said the same: no way to tell a
/// change from chance. In a replay their randomness starts from a fixed seed, so the same recording gives the same lines
/// every run. Outside a replay nothing changes.
/// </summary>
public static class ReplayMode
{
    public static bool Active { get; private set; }

    private static int _seed;
    private static Random? _shared;

    /// <summary>Before the coaches are made (their Random is made with them).</summary>
    public static void Start(int seed = 1)
    {
        Active = true;
        _seed = seed;
        _shared = new Random(seed);
    }

    /// <summary>A coach's own Random: the replay's seed in a replay, else a fresh one as always.</summary>
    public static Random NewRandom() => Active ? new Random(_seed) : new Random();

    /// <summary>Instead of Random.Shared.</summary>
    public static Random Shared => _shared ?? Random.Shared;
}
