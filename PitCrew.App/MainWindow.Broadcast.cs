using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Windows;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.App;

/// <summary>
/// Racing with the coaches, recording and streaming (the owner, 26 October 2026): the game's own sound lower while a coach
/// speaks (Sound tab, GameAudioDucker), and commentary mode, in which only Fred speaks: replays for the PitCrew YouTube channel
/// recorded with OBS, and live streams of online races (CoachingEngine.BroadcastMode: Jack and Carlo switched off in the
/// Coaches tab, since 30 October 2026 without a switch of its own). Commentary mode says so in the chat at the next start, so a
/// silent Jack is never a mystery.
/// </summary>
public partial class MainWindow
{
    private GameAudioDucker? _gameDucker;

    /// <summary>After the settings are read (LoadUiSettings): the ducker starts with what the Sound tab shows.</summary>
    private void StartGameDucker()
    {
        if (Replaying || _gameDucker != null) return;
        string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PitCrew",
            "game_volume.json");
        _gameDucker = new GameAudioDucker(path)
        {
            CoachAudible = () => _ttsService.IsSpeaking || CuePlayer.AnyAudible,
            GameProcesses = () => GameProcessesFor(_currentGameType),
            Depth = (float)DuckDepthSlider.Value / 100f,
            Enabled = DuckGameCheck.IsChecked == true,
        };
        _gameDucker.OnDiagnostic += message => LogAction("GameDuck", message);
    }

    /// <summary>The processes of a game (as AutoDetectGame knows it), whose sound is turned down.</summary>
    private static IReadOnlyCollection<string> GameProcessesFor(string game) => game switch
    {
        "AMS2" => AMS2Processes,
        "AC" => ACProcesses,
        "ACC" => AcCompetizioneSharedMemoryReader.ProcessNames,
        "RR" => RaceRoomSharedMemoryReader.ProcessNames,
        "LMU" => LMUSharedMemoryReader.ProcessNames,
        "BNG" => BeamNGUdpReader.ProcessNames,
        "DR2" => DirtRally2UdpReader.ProcessNames,
        "RBR" => RbrUdpReader.ProcessNames,
        "ACR" => AcrSharedMemoryReader.ProcessNames,
        "ACE" => AcEvoSharedMemoryReader.ProcessNames,
        _ => Array.Empty<string>(),
    };

    private void DuckGame_Changed(object sender, RoutedEventArgs e)
    {
        if (DuckDepthSlider == null) return; // XAML-load guard
        bool on = DuckGameCheck.IsChecked == true;
        DuckDepthSlider.IsEnabled = on;
        if (_gameDucker != null) _gameDucker.Enabled = on;
        if (!_isRestoringSettings) SaveUiSetting("duck_game", on.ToString());
    }

    private void DuckDepth_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (DuckDepthText == null) return; // XAML-load guard
        int percent = (int)Math.Round(DuckDepthSlider.Value);
        DuckDepthText.Text = $"-{percent}%";
        if (_gameDucker != null) _gameDucker.Depth = percent / 100f;
        if (!_isRestoringSettings) SaveUiSetting("duck_depth", percent.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>From LoadUiSettings, with _isRestoringSettings on: what was chosen last time.</summary>
    private void RestoreStreamSettings()
    {
        if (int.TryParse(_localStore.GetCoachSetting("ui_duck_depth"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var depth))
            DuckDepthSlider.Value = Math.Clamp(depth, (int)DuckDepthSlider.Minimum, (int)DuckDepthSlider.Maximum);
        DuckDepthText.Text = $"-{(int)Math.Round(DuckDepthSlider.Value)}%";
        DuckGameCheck.IsChecked = _localStore.GetCoachSetting("ui_duck_game")?.Equals("True", StringComparison.OrdinalIgnoreCase) == true;
        DuckDepthSlider.IsEnabled = DuckGameCheck.IsChecked == true;
        // The commentary-mode switch of 26 October: on, it silenced Jack and Carlo. It is gone; that choice moves to their own
        // switches once, so the stream sounds the same after the update.
        if (_localStore.GetCoachSetting("ui_broadcast_mode")?.Equals("True", StringComparison.OrdinalIgnoreCase) == true)
        {
            JackEnabledCheck.IsChecked = false;
            CarloEnabledCheck.IsChecked = false;
            FredEnabledCheck.IsChecked = true;
            SaveUiSetting("jack_enabled", "False");
            SaveUiSetting("carlo_enabled", "False");
            SaveUiSetting("fred_enabled", "True");
            if (_coachingEngine != null) { _coachingEngine.JackEnabled = false; _coachingEngine.CarloEnabled = false; _coachingEngine.FredEnabled = true; }
        }
        SaveUiSetting("broadcast_mode", "False");
        if (_coachingEngine?.BroadcastMode == true) ShowChat(L.Get("ui.broadcast.still_on"));
    }
}
