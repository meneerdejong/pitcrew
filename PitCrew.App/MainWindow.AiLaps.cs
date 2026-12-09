using System;
using PitCrewSharp.Core.Championship;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;

namespace PitCrewSharp.App;

/// <summary>
/// The AI's laps next to the skills AMS2 gave them, into the local database (AiLapLog, table ai_laps): what a race_skill is
/// worth in lap time, for an offline championship where players race each other as AI. Every AMS2 session whose AI come from
/// a custom AI file counts, a championship's or the PitCrew server's. In races also the duel laps (table ai_duels): what
/// aggression and defending do. tools/champ-sim --ai-laps reads what came of it.
/// </summary>
public partial class MainWindow
{
    private readonly AiLapLog _aiLapLog = new();
    private bool _aiLapsOn;
    private int _aiLapsSaved, _aiDuelsSaved;

    /// <summary>A session started (the local one exists): read the AI files as AMS2 has them now.</summary>
    private void AiLapsSessionStart(string? gameName)
    {
        _aiLapsOn = false;
        _aiLapsSaved = _aiDuelsSaved = 0;
        if (!IsAms2(gameName) || _currentSessionId <= 0) return;
        try
        {
            var files = AiLapLog.ReadFiles(Ams2Install.CustomAiDriversDir());
            _aiLapLog.StartSession(_currentSessionId, files);
            _aiLapsOn = true;
            LogAction("AiLaps", $"session {_currentSessionId}: {files.Count} AI drivers in the custom AI files, {_aiLapLog.KnownDrivers} names");
        }
        catch (Exception ex)
        {
            LogAction("AiLapsError", ex.Message);
        }
    }

    /// <summary>Every tick: the laps that ended. Not in a replay, not a frozen frame (the same frame again).</summary>
    private void AiLapsFrame(TelemetryData t)
    {
        if (!_aiLapsOn || !_liveFilter.Fresh) return;
        if (t.GameState is GameState.IngameReplay or GameState.FrontEndReplay) return;
        try
        {
            foreach (var lap in _aiLapLog.Frame(t, DateTime.UtcNow))
            {
                _localStore.SaveAiLap(lap);
                _aiLapsSaved++;
            }
            foreach (var duel in _aiLapLog.TakeDuels())
            {
                _localStore.SaveAiDuel(duel);
                _aiDuelsSaved++;
            }
        }
        catch (Exception ex)
        {
            _aiLapsOn = false;   // once in the log, not every tick
            LogAction("AiLapsError", ex.Message);
        }
    }

    /// <summary>At the end of a session: how many laps were kept.</summary>
    private void AiLapsSessionEnd()
    {
        if (_aiLapsSaved > 0) LogAction("AiLaps", $"session {_currentSessionId}: {_aiLapsSaved} laps, {_aiDuelsSaved} duel laps saved");
        _aiLapsOn = false;
        _aiLapsSaved = _aiDuelsSaved = 0;
    }
}
