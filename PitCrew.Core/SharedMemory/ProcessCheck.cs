using System.Diagnostics;

namespace PitCrewSharp.Core.SharedMemory;

/// <summary>
/// Draait een van deze programma's (procesnaam zonder .exe)?
/// Process.GetProcessesByName maakt bij elke aanroep een momentopname van alle processen van het systeem. De lezers
/// vroegen dat 20 keer per seconde (elke telemetrietik zonder verbinding) en de spel-detectie per spelnaam, zo'n
/// vijftien momentopnamen per ronde (14 okt 2026, prestatieonderzoek AMS2-haperingen). Nu één momentopname van de
/// procesnamen, hooguit elke <see cref="MaxAge"/> ververst en door alle controles gedeeld.
/// </summary>
public static class ProcessCheck
{
    public static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(2);

    private static readonly object Gate = new();
    private static HashSet<string> _names = new(StringComparer.OrdinalIgnoreCase);
    // Not long.MinValue: now - MinValue overflows to a negative age, so the empty first snapshot never expired and no game
    // was ever seen running (15 Oct 2026).
    private static long? _takenAt;

    public static bool AnyRunning(IEnumerable<string> processNames)
    {
        var names = Snapshot();
        foreach (var name in processNames)
            if (names.Contains(name)) return true;
        return false;
    }

    /// <summary>De procesnamen van nu (hooguit <see cref="MaxAge"/> oud).</summary>
    private static HashSet<string> Snapshot()
    {
        lock (Gate)
        {
            long now = Environment.TickCount64;
            if (_takenAt is { } taken && now - taken < (long)MaxAge.TotalMilliseconds) return _names;

            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    names.Add(p.ProcessName);
                    if (!OperatingSystem.IsWindows()) AddWineNames(names, p.Id, p.ProcessName);
                }
                catch { }
                p.Dispose();
            }
            _names = names;
            _takenAt = now;
            return names;
        }
    }

    /// <summary>
    /// A Windows game on Linux runs under Wine (Proton), and its process is named after the Windows file, .exe and all
    /// ("AMS2AVX.exe"); Linux also cuts a process name at 15 characters ("Le Mans Ultima"). The readers look for the file name
    /// without .exe, as on Windows, so that is added too: from the name itself, and from the command line (the Windows path
    /// of the exe) when the name may have been cut.
    /// </summary>
    private static void AddWineNames(HashSet<string> names, int pid, string name)
    {
        AddWithoutExe(names, name);
        if (name.Length < 15) return;
        try
        {
            var commandLine = File.ReadAllText($"/proc/{pid}/cmdline");
            int end = commandLine.IndexOf('\0');
            var program = end >= 0 ? commandLine[..end] : commandLine;
            var file = program[(program.LastIndexOfAny(['\\', '/']) + 1)..];
            if (file.Length > 0)
            {
                names.Add(file);
                AddWithoutExe(names, file);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void AddWithoutExe(HashSet<string> names, string name)
    {
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && name.Length > 4) names.Add(name[..^4]);
    }
}
