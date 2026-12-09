using PitCrewSharp.Core.SharedMemory;

namespace PitCrewSharp.Services.Desktop;

public sealed partial class LinuxDesktopHost
{
    private GameAudioDucker? _gameDucker;

    /// <summary>The processes of a game, whose sound is turned down: the names the game detection knows.</summary>
    public static IReadOnlyCollection<string> GameProcessesFor(string game) => game switch
    {
        "AMS2" => ["AMS2AVX", "AMS2"],
        "AC" => ["acs", "acs_x86"],
        "ACC" => AcCompetizioneSharedMemoryReader.ProcessNames,
        "RR" => RaceRoomSharedMemoryReader.ProcessNames,
        "LMU" => LMUSharedMemoryReader.ProcessNames,
        "BNG" => BeamNGUdpReader.ProcessNames,
        "DR2" => DirtRally2UdpReader.ProcessNames,
        "RBR" => RbrUdpReader.ProcessNames,
        "ACR" => AcrSharedMemoryReader.ProcessNames,
        "ACE" => AcEvoSharedMemoryReader.ProcessNames,
        _ => [],
    };

    // Called with _state held, after the settings are read. A test host never touches a sound server.
    private void StartGameDucker()
    {
        if (OfflineMode || _gameDucker != null) return;
        _gameDucker = new GameAudioDucker(Path.Combine(DataRoot, "game_volume.json"))
        {
            CoachAudible = () => Tts.IsSpeaking || CuePlayer.AnyAudible,
            GameProcesses = () => GameProcessesFor(_currentGame),
            Depth = Math.Clamp(Settings.DuckDepth, 20, 90) / 100f,
            Enabled = Settings.DuckGame,
        };
        _gameDucker.OnDiagnostic += Log;
    }
}
