using System;
using System.Threading;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services;

namespace PitCrewSharp.App;

/// <summary>
/// A frame goes through SessionHost (PitCrew.Services): the coaches, the recording and the rest that needs no screen. Here:
/// the window's part of it at its moments, in the order the timer ran it when all of this was in OnTelemetryTick.
/// </summary>
public partial class MainWindow : SessionHost.IHooks
{
    private SessionHost _host = null!;   // made in the constructor, once the services it feeds exist

    void SessionHost.IHooks.FrameArrived(TelemetryData t)
    {
        Interlocked.Exchange(ref _lastTelemetryAt, Environment.TickCount64);
        _lastTick = t;
        if (!_coachingEngine.ReplayWatching && t.GameState == GameState.IngamePlaying && !t.ViewingOtherCar) WatchCornerWeather(t);
        if (t.LmuFlagRaw != null) LogAction("LmuFlags", t.LmuFlagRaw);
    }

    void SessionHost.IHooks.Show(TelemetryData t)
    {
        UpdateSpotterGlow();
        UpdateUI(t);
        UpdatePedalGraph(t.Throttle, t.Brake);

        // VR overlay rendering BEFORE async work to guarantee 5Hz updates
        UpdateVrOverlay(t);
    }

    bool SessionHost.IHooks.DriftMode() => EffectiveHudMode is HudMode.Drift or HudMode.Destruction;
    bool SessionHost.IHooks.DestructionMode() => EffectiveHudMode == HudMode.Destruction;
    bool SessionHost.IHooks.RallyMode() => EffectiveHudMode == HudMode.Rally;

    void SessionHost.IHooks.BeforeSession(TelemetryData t) => UpdateProximitySource();

    bool SessionHost.IHooks.VoicesOn() => TtsEnabledCheck?.IsChecked ?? true;

    void SessionHost.IHooks.OtherCarFrame(TelemetryData t)
    {
        // Retired and watching the others (not a replay): a championship round waits for them to come home, or counts
        // as it stood when the game goes back to the menu
        if (t.GameState is GameState.FrontEnd or GameState.Exited)
            ChampOnRaceLeft();
        else if (t.ViewingOtherCar && t.GameState is not (GameState.IngameReplay or GameState.FrontEndReplay))
            ChampOnRaceFinished(t, _memoryReader.GameName, watching: true);
    }

    void SessionHost.IHooks.SessionFrame(TelemetryData t)
    {
        _delta.SetTrackLength(t.TrackLength);
        TryLoadPersonalDelta(t);
        _delta.Frame(t.LapDistance, t.CurrentLapTime);

        // Update live dashboard session (~every 3 seconds when dashboard is open)
        if (_dashboardExpanded && _currentSessionId > 0 && ++_dashLiveRefreshCounter % 60 == 0)
            UpdateLiveDashboardSession();
    }

    void SessionHost.IHooks.FieldUpdated(TelemetryData t) => AiLapsFrame(t);

    // Zet AMS2 de race op Finished, dan is dit het moment waarop de
    // deelnemerslijst de einduitslag bevat - daarna gaat het spel naar het
    // menu en is die weg.
    void SessionHost.IHooks.Analysed(TelemetryData t) => ChampOnRaceFinished(t, _memoryReader.GameName);

    void SessionHost.IHooks.AfterSession(TelemetryData t) => UpdateModes(t);

    void SessionHost.IHooks.ShowStatus(TelemetryData t) =>
        Title = $"PitCrew HUD v{VersionText.Text.Replace("PITCREW v", "")} | {t.GameState} | {t.SpeedKph:F0} km/h";
}
