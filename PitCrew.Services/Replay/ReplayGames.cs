namespace PitCrewSharp.Services.Replay;

/// <summary>Names used by readers and settings. Evidence on each frame determines what a coach can actually describe.</summary>
public static class ReplayGames
{
    public static string Code(string game) => game.Trim().ToLowerInvariant() switch
    {
        "ams2" or "automobilista 2" => "AMS2",
        "ac" or "assetto corsa" => "AC",
        "acc" or "assetto corsa competizione" => "ACC",
        "ace" or "acevo" or "assetto corsa evo" => "ACE",
        "acr" or "assetto corsa rally" => "ACR",
        "rbr" or "richard burns rally" => "RBR",
        "lmu" or "le mans ultimate" => "LMU",
        "rr" or "r3e" or "raceroom" or "raceroom racing experience" => "RR",
        "bng" or "beamng" or "beamng.drive" => "BNG",
        _ => "",
    };
}
