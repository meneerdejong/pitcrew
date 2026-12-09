namespace PitCrewSharp.Core.Timing;

/// <summary>A lap or race time from the server as text, for the Windows betting window and the Linux championship tree alike.</summary>
public static class LapTimeText
{
    /// <summary>Seconds as 1:36.960, in decimals: through a double 96.96 s reads 1:36.959.</summary>
    public static string Format(decimal seconds)
    {
        if (seconds <= 0) return "—";
        var t = TimeSpan.FromMilliseconds((long)Math.Round(seconds * 1000m));
        return t.TotalHours >= 1
            ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}.{t.Milliseconds:000}"
            : $"{(int)t.TotalMinutes}:{t.Seconds:00}.{t.Milliseconds:000}";
    }
}
