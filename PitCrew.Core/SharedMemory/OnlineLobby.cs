using System.Security.Cryptography;
using System.Text;

namespace PitCrewSharp.Core.SharedMemory;

/// <summary>
/// The online server of a session as a lobby id: everyone on that server gets the same id, and the server puts the PitCrew
/// users with one id in one voice room. Only the hash leaves the PC, never the address or the server's name.
///
/// What each game tells about its online session (checked 26 October 2026):
/// - AMS2, RaceRoom: no server identity, but the names of everyone in the session; the server matches on those names.
/// - LMU: the server's name, public IP and port in the scoring info (mGameMode 2 = client, 3 = server and client), and the
///   names too.
/// - Assetto Corsa: no names in shared memory; the server comes from race.ini (<see cref="AcOnlineLobby"/>).
/// - ACC, AC EVO: only an "is online" flag and car positions without names. Nothing that tells which server; no room.
/// - ACR, BeamNG, Dirt Rally 2, RBR: single-car telemetry, no online session in what PitCrew reads; no room.
/// </summary>
public static class OnlineLobby
{
    /// <summary>24 hex characters for game + server, the same form as <see cref="AcOnlineLobby"/>.</summary>
    public static string Id(string game, string server)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{game}|{server}"));
        return Convert.ToHexString(hash, 0, 12).ToLowerInvariant();
    }

    /// <summary>
    /// LMU's server, or null offline. Address, port and name when the game gives an address; the name alone only when it
    /// does not (two servers may share a name). Should two drivers on one server still get different ids, the server
    /// matches them on the names in the field instead.
    /// </summary>
    public static string? ForLmu(byte gameMode, ushort port, uint publicIp, string serverName)
    {
        if (gameMode is not (2 or 3)) return null;
        serverName = serverName.Trim();
        if (publicIp != 0 && port != 0) return Id("lmu", $"{publicIp}:{port}|{serverName}");
        return serverName.Length > 0 ? Id("lmu", "name:" + serverName) : null;
    }
}
