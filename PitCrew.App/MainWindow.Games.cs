using System;
using System.Windows;

using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services.Integrations.AssettoCorsa;
using PitCrewSharp.Services.Integrations.BeamNG;
using PitCrewSharp.Services.Integrations.Rally;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.App;

/// <summary>
/// Games die meer nodig hebben dan "proces gevonden, geheugen openen": Le Mans Ultimate
/// (kan draaien zonder al telemetrie te delen) en BeamNG.drive (heeft de
/// PitCrew-koppeling nodig, als mod in BeamNG).
/// </summary>
public partial class MainWindow
{
    // Game draait, maar er komt geen telemetrie: één keer per app-sessie uitleggen
    // waarom de HUD leeg blijft, in plaats van stilletjes niets te doen.
    private string? _waitingGame;
    private DateTime _waitingSince;
    private bool _lmuHintShown;
    private bool _beamNGHintShown;
    private bool _rallyHintShown;

    private void CheckGameWaiting(string? detectedGame)
    {
        // NGP's current exporter has no replay stream. A driving-setup restart hint cannot fix that source limitation;
        // the replay-viewing explanation already tells the viewer that another source is needed.
        if (detectedGame == "RBR" && _coachingEngine.ReplayViewingOverride
            && (_memoryReader as RbrUdpReader)?.LastConnectError == null)
        { _waitingGame = null; return; }
        bool waiting = detectedGame is "LMU" or "BNG" or "DR2" or "RBR"
                       && detectedGame == _currentGameType
                       && !_memoryReader.IsConnected;
        if (!waiting)
        {
            _waitingGame = null;
            return;
        }
        if (_waitingGame != detectedGame)
        {
            _waitingGame = detectedGame;
            _waitingSince = DateTime.Now;
            return;
        }

        var waited = (DateTime.Now - _waitingSince).TotalSeconds;
        if (detectedGame == "LMU" && !_lmuHintShown && waited >= 20)
        {
            _lmuHintShown = true;
            LogAction("LmuNoTelemetry", (_memoryReader as LMUSharedMemoryReader)?.LastConnectError ?? "");
            Dispatcher.BeginInvoke(() => ShowChat(L.Get("ui.game.lmu_no_telemetry")));
        }
        else if (detectedGame == "BNG" && !_beamNGHintShown && waited >= 30)
        {
            _beamNGHintShown = true;
            var portError = (_memoryReader as BeamNGUdpReader)?.LastConnectError;
            var state = BeamNGIntegration.GetState();
            LogAction("BeamNGNoTelemetry", $"state={state} port={portError}");
            var hint = portError != null ? L.Get("ui.beamng.hint_port", BeamNGUdpReader.Port)
                : state is BeamNGIntegration.InstallState.NotInstalled or BeamNGIntegration.InstallState.Outdated
                    ? L.Get("ui.beamng.hint_install")
                    : L.Get("ui.beamng.hint_protocols");
            Dispatcher.BeginInvoke(() => ShowChat(hint));
        }
        else if (detectedGame is "DR2" or "RBR" && !_rallyHintShown && waited >= 30)
        {
            // Rallygames sturen pas telemetrie als dat in hun eigen instellingen staat.
            _rallyHintShown = true;
            string? portError = (_memoryReader as DirtRally2UdpReader)?.LastConnectError
                                ?? (_memoryReader as RbrUdpReader)?.LastConnectError;
            var status = detectedGame == "DR2" ? RallyTelemetrySetup.ReadDirtRally2() : RallyTelemetrySetup.ReadRbr();
            LogAction("RallyNoTelemetry", $"{detectedGame} state={status.State} port={status.Port} error={portError}");
            string hint = portError != null && portError.Contains("extradata")
                ? L.Get("ui.rally.hint_extradata")
                : portError != null
                    ? L.Get("ui.rally.hint_port", status.Port)
                    : status.State != RallyTelemetrySetup.State.Ready
                        ? L.Get(detectedGame == "DR2" ? "ui.rally.hint_dr2_off" : "ui.rally.hint_rbr_off")
                        : L.Get("ui.rally.hint_restart");
            Dispatcher.BeginInvoke(() => ShowChat(hint));
        }
    }

    private string? _raceRoomNamesLogged, _raceRoomErrorLogged, _accZonesLogged;

    /// <summary>
    /// RaceRoom: where the car names came from, and why the game's frames are refused, each once, so the next drive's sync.log
    /// says it. On 26 October RaceRoom was found and then nothing at all was logged while no session ever started.
    /// </summary>
    private void NoteRaceRoomState()
    {
        if (_memoryReader is AcCompetizioneSharedMemoryReader acc && acc.TyreZonesNote is { } zones && zones != _accZonesLogged)
        {
            _accZonesLogged = zones;
            LogAction("AccTyreZones", zones);   // does ACC fill inner/middle/outer? (26 October 2026: the document says no)
        }
        if (_memoryReader is not RaceRoomSharedMemoryReader rr) return;
        if (rr.NamesNote is { } names && names != _raceRoomNamesLogged) { _raceRoomNamesLogged = names; LogAction("RaceRoomNames", names); }
        if (rr.LastConnectError is { } error && error != _raceRoomErrorLogged) { _raceRoomErrorLogged = error; LogAction("RaceRoomNoTelemetry", error); }
    }

    /// <summary>
    /// Once per car and track: what the game gives per wheel for grip (slip angle, load, camber) and how big it runs, in
    /// sync.log as "GripChannels" (26 October 2026, for Carlo's camber advice later; see GripChannels).
    /// </summary>
    private void NoteGripChannels(PitCrewSharp.Core.Models.TelemetryData? t)
    {
        if (t == null) return;
        _gripChannels.Add(_memoryReader.GameName, t);
        if (_gripChannels.Note is { } note && note != _gripChannelsLogged)
        {
            _gripChannelsLogged = note;
            LogAction("GripChannels", note);
        }
    }

    private readonly PitCrewSharp.Core.Setup.GripChannels _gripChannels = new();
    private string? _gripChannelsLogged;

    // ─── rallygames: telemetrie aanzetten ─────────────────────────────────

    private void UpdateRallyStatus()
    {
        try
        {
            var dr2 = RallyTelemetrySetup.ReadDirtRally2();
            Dr2StatusText.Text = dr2.State switch
            {
                RallyTelemetrySetup.State.NotFound => L.Get("ui.rally.dr2_not_found"),
                RallyTelemetrySetup.State.Ready => L.Get("ui.rally.dr2_ready", dr2.Port),
                RallyTelemetrySetup.State.WrongFormat => L.Get("ui.rally.dr2_wrong_format"),
                _ => L.Get("ui.rally.dr2_off"),
            };
            EnableDr2Button.Visibility = dr2.State is RallyTelemetrySetup.State.Disabled or RallyTelemetrySetup.State.WrongFormat
                ? Visibility.Visible : Visibility.Collapsed;

            var rbr = RallyTelemetrySetup.ReadRbr();
            RbrStatusText.Text = rbr.State switch
            {
                RallyTelemetrySetup.State.NotFound => L.Get("ui.rally.rbr_not_found"),
                RallyTelemetrySetup.State.Ready => L.Get("ui.rally.rbr_ready", rbr.Port),
                _ => L.Get("ui.rally.rbr_off"),
            };
            EnableRbrButton.Visibility = rbr.State == RallyTelemetrySetup.State.Disabled ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            LogAction("RallyStatusError", ex.Message);
        }
    }

    private void EnableDr2_Click(object sender, RoutedEventArgs e)
    {
        LogAction("EnableDr2Telemetry");
        string? error;
        try
        {
            error = RallyTelemetrySetup.EnableDirtRally2();
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        ShowChat(error switch
        {
            null => L.Get("ui.rally.dr2_enabled"),
            "running" => L.Get("ui.rally.close_game_first", "DiRT Rally 2.0"),
            _ => L.Get("ui.rally.enable_failed", error),
        });
        if (error != null) LogAction("EnableDr2TelemetryError", error);
        UpdateRallyStatus();
    }

    private void EnableRbr_Click(object sender, RoutedEventArgs e)
    {
        LogAction("EnableRbrTelemetry");
        string? error;
        try
        {
            error = RallyTelemetrySetup.EnableRbr();
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        ShowChat(error switch
        {
            null => L.Get("ui.rally.rbr_enabled"),
            "running" => L.Get("ui.rally.close_game_first", "Richard Burns Rally"),
            _ => L.Get("ui.rally.enable_failed", error),
        });
        if (error != null) LogAction("EnableRbrTelemetryError", error);
        UpdateRallyStatus();
    }

    // ─── BeamNG-koppeling installeren ─────────────────────────────────────

    private bool _beamNGAutoUpdateTried, _acAutoUpdateTried;

    /// <summary>
    /// An installed but outdated link is brought up to date by itself while the game is closed (once per start). Waiting
    /// for the player to press "Update" left damage to other cars at 0 in destruction mode for days: the game ran the
    /// PCB5 mod, which cannot report it (sync.log "schade bij anderen 0 (oude mod)", 2026-10-06). Installing the first
    /// time stays the player's choice; this only replaces our own zip/app that is already there.
    /// </summary>
    private void AutoUpdateBeamNG(BeamNGIntegration.InstallState state)
    {
        if (state != BeamNGIntegration.InstallState.Outdated || _beamNGAutoUpdateTried || Replaying) return;
        if (BeamNGUdpReader.IsGameProcessRunning()) return;   // the game holds the zip; try at a later check
        _beamNGAutoUpdateTried = true;
        var result = BeamNGIntegration.Install();
        LogAction(result.Success ? "BeamNGAutoUpdate" : "BeamNGAutoUpdateError",
            result.Success ? string.Join(", ", result.Paths) : result.Error ?? "");
        if (result.Success) ShowChat(L.Get("ui.beamng.auto_updated"));
    }

    private void AutoUpdateAc(AssettoCorsaIntegration.InstallState state)
    {
        if (state != AssettoCorsaIntegration.InstallState.Outdated || _acAutoUpdateTried || Replaying) return;
        if (ProcessCheck.AnyRunning(ACProcesses)) return;
        _acAutoUpdateTried = true;
        var result = AssettoCorsaIntegration.Install();
        LogAction(result.Success ? "AcAutoUpdate" : "AcAutoUpdateError",
            result.Success ? string.Join(", ", result.Paths) : result.Error ?? "");
        if (result.Success) ShowChat(L.Get("ui.ac.auto_updated"));
    }

    private void UpdateBeamNGStatus()
    {
        try
        {
            var state = BeamNGIntegration.GetState();
            AutoUpdateBeamNG(state);
            if (_beamNGAutoUpdateTried) state = BeamNGIntegration.GetState();
            BeamNGStatusText.Text = state switch
            {
                BeamNGIntegration.InstallState.GameNotFound => L.Get("ui.beamng.status_not_found"),
                BeamNGIntegration.InstallState.NotInstalled => L.Get("ui.beamng.status_not_installed"),
                BeamNGIntegration.InstallState.Outdated => L.Get("ui.beamng.status_outdated"),
                _ => L.Get("ui.beamng.status_installed"),
            };
            InstallBeamNGButton.Content = state == BeamNGIntegration.InstallState.Outdated
                ? L.Get("ui.beamng.update_button")
                : L.Get("ui.beamng.install_button");
            InstallBeamNGButton.IsEnabled = state != BeamNGIntegration.InstallState.GameNotFound;
        }
        catch (Exception ex)
        {
            LogAction("BeamNGStatusError", ex.Message);
        }
    }

    // ─── Assetto Corsa-koppeling installeren ──────────────────────────────

    private void UpdateAcStatus()
    {
        try
        {
            var state = AssettoCorsaIntegration.GetState();
            AutoUpdateAc(state);
            if (_acAutoUpdateTried) state = AssettoCorsaIntegration.GetState();
            AcStatusText.Text = state switch
            {
                AssettoCorsaIntegration.InstallState.GameNotFound => L.Get("ui.ac.status_not_found"),
                AssettoCorsaIntegration.InstallState.CspMissing => L.Get("ui.ac.status_no_csp"),
                AssettoCorsaIntegration.InstallState.NotInstalled => L.Get("ui.ac.status_not_installed"),
                AssettoCorsaIntegration.InstallState.Outdated => L.Get("ui.ac.status_outdated"),
                _ => L.Get("ui.ac.status_installed"),
            };
            InstallAcButton.Content = state == AssettoCorsaIntegration.InstallState.Outdated
                ? L.Get("ui.ac.update_button")
                : L.Get("ui.ac.install_button");
            InstallAcButton.IsEnabled = state is not (AssettoCorsaIntegration.InstallState.GameNotFound
                                                      or AssettoCorsaIntegration.InstallState.CspMissing);
        }
        catch (Exception ex)
        {
            LogAction("AcStatusError", ex.Message);
        }
    }

    private void InstallAc_Click(object sender, RoutedEventArgs e)
    {
        LogAction("InstallAc");
        var result = AssettoCorsaIntegration.Install();
        if (result.Success)
        {
            ShowChat(L.Get("ui.ac.installed", string.Join(", ", result.Paths)));
        }
        else
        {
            LogAction("InstallAcError", result.Error ?? "");
            ShowChat(L.Get("ui.ac.install_failed", result.Error ?? "?"));
        }
        UpdateAcStatus();
    }

    private void InstallBeamNG_Click(object sender, RoutedEventArgs e)
    {
        LogAction("InstallBeamNG");
        var result = BeamNGIntegration.Install();
        if (result.Success)
        {
            ShowChat(L.Get("ui.beamng.installed", string.Join(", ", result.Paths)));
        }
        else
        {
            LogAction("InstallBeamNGError", result.Error ?? "");
            ShowChat(L.Get("ui.beamng.install_failed", result.Error ?? "?"));
        }
        UpdateBeamNGStatus();
    }
}
