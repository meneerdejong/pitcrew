namespace PitCrewSharp.Core.Recording;

/// <summary>
/// The lap numbers stored for one recording. The game's lap counter can go back inside a session: a restart, or AMS2
/// setting it to 0 after a return to the garage. Two laps under one number mixed their telemetry (the server's lap traces,
/// corner data and comparisons read a lap by its number): 17 October 2026, 132 sessions on the server had a lap number
/// twice, 111 of them because the counter went back. After such a drop the stored numbers go on above the highest one so
/// far, and the coaches keep the game's own count. Stored as before: telemetry.lap is the laps completed, a lap time has
/// the number of the lap after it (lap_times = telemetry.lap + 1).
/// </summary>
public sealed class LapNumbering
{
    private int _offset;
    private int _lastGameLap = -1;
    private int _top = -1;

    /// <summary>How often the game's counter went back in this recording.</summary>
    public int Restarts { get; private set; }

    /// <summary>A new recording: the game's numbers again.</summary>
    public void Reset()
    {
        _offset = 0;
        _lastGameLap = -1;
        _top = -1;
        Restarts = 0;
    }

    /// <summary>Once per frame of the recording, before anything of it is stored. True when the game's counter just went back.</summary>
    public bool Frame(int gameLap)
    {
        bool back = _lastGameLap >= 0 && gameLap < _lastGameLap;
        if (back)
        {
            _offset = _top + 1 - gameLap;
            Restarts++;
        }
        _lastGameLap = gameLap;
        _top = Math.Max(_top, gameLap + _offset);
        return back;
    }

    /// <summary>The number stored for the game's lap count (telemetry), or for the lap just completed (lap times, corner passes).</summary>
    public int Stored(int gameLap) => gameLap + _offset;
}
