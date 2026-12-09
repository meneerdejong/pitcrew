using System.Security.Cryptography;
using System.Text;

namespace PitCrewSharp.Core.SharedMemory;

/// <summary>
/// The online server an Assetto Corsa session runs on, for the race voice room. AC's shared memory has no names of the
/// other drivers (AMS2 and LMU do, and the server matches on those), but joining a server writes it to
/// Documents\Assetto Corsa\cfg\race.ini: [REMOTE] ACTIVE=1, SERVER_IP, SERVER_PORT (also when Content Manager starts it;
/// checked on the owner's PC 8 October 2026). Only a hash of ip:port leaves the PC; the file's GUID (the Steam id), the
/// password and the names stay where they are.
/// </summary>
public static class AcOnlineLobby
{
    /// <summary>A race.ini older than this is from an earlier session (AC leaves ACTIVE=1 behind).</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromHours(12);

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Assetto Corsa", "cfg", "race.ini");

    /// <summary>The lobby id (24 hex characters) of the online server in race.ini, or null for an offline session.</summary>
    public static string? Read(string? path = null, DateTime? now = null)
    {
        path ??= DefaultPath;
        try
        {
            if (!File.Exists(path)) return null;
            if ((now ?? DateTime.Now) - File.GetLastWriteTime(path) > MaxAge) return null;
            return FromIni(File.ReadAllLines(path));
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    /// <summary>The lobby id from the lines of a race.ini, or null when [REMOTE] is not active.</summary>
    public static string? FromIni(IEnumerable<string> lines)
    {
        bool inRemote = false;
        string? active = null, ip = null, port = null;
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.StartsWith('['))
            {
                inRemote = line.Equals("[REMOTE]", StringComparison.OrdinalIgnoreCase);
                continue;
            }
            if (!inRemote) continue;
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            string key = line[..eq].Trim().ToUpperInvariant(), value = line[(eq + 1)..].Trim();
            if (key == "ACTIVE") active = value;
            else if (key == "SERVER_IP") ip = value;
            else if (key == "SERVER_PORT") port = value;
        }
        if (active != "1" || string.IsNullOrEmpty(ip) || string.IsNullOrEmpty(port)) return null;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"ac|{ip}:{port}"));
        return Convert.ToHexString(hash, 0, 12).ToLowerInvariant();
    }
}
