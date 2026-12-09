using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private async Task SmokeJackReferencesAsync(Action<string, bool> check)
    {
        _host.ProcessFrame(new TelemetryData { GameState = GameState.FrontEnd });
        int Fixture(string car, string variation, string game, float offset = 0)
        {
            var store = _host.Store;
            var id = store.StartSession("Reference fixture", car, "Practice", variation, gameName: game);
            for (var i = 0; i < 20; i++)
            {
                var angle = i * 2 * Math.PI / 20;
                store.SaveTelemetry(new TelemetryRecord { Lap = 0, LapDistance = 1 + i * 10, LapTime = i * 4,
                    Speed = 30, WorldPosition = [offset + (float)(100 * Math.Cos(angle)), 0, (float)(100 * Math.Sin(angle))] });
            }
            store.SaveLapTime(1, 90, 30, 30, 30, true); store.EndSession();
            return id;
        }
        var primary = Fixture("Car A", "Grand Prix", "AMS2");
        var reference = Fixture("Car B", "Grand Prix", "AMS2");
        var otherLayout = Fixture("Car C", "Grand Prix", "AMS2", 1000);
        var otherVariation = Fixture("Car D", "Short", "AMS2");
        var otherGame = Fixture("Car E", "Grand Prix", "Other");
        Select(_dashboardTrack, ""); Select(_dashboardCar, ""); Navigate("jack"); RefreshSessions();
        _sessions.SelectedIndex = _sessionData.ToList().FindIndex(s => s.Id == primary);
        await Task.Delay(100);
        check("jack_reference_list_matches_track_game_and_variant", _referenceData.Any(r => r.SessionId == reference)
            && !_referenceData.Any(r => r.SessionId == otherVariation || r.SessionId == otherGame));
        _referenceLap.SelectedIndex = _referenceData.ToList().FindIndex(r => r.SessionId == reference) + 1;
        await LoadLapAsync(_host.ProfileToken);
        check("jack_reference_loads_another_session", _jackPrimaryPoints.Count >= 10 && _jackReferencePoints.Count >= 10
            && _windowsCircuit.Lap2Label.Contains("Car B"));
        _referenceLap.SelectedIndex = _referenceData.ToList().FindIndex(r => r.SessionId == otherLayout) + 1;
        check("jack_reference_change_clears_the_old_trace_immediately", _jackReferencePoints.Count == 0 && _windowsCircuit.Lap2Label == "");
        await LoadLapAsync(_host.ProfileToken);
        check("jack_reference_rejects_a_different_layout", _jackReferencePoints.Count == 0
            && ((Avalonia.Controls.TextBlock)_jackLayout.Named["DashJackCircuitStatus"]).Text == Services.Localization.L.Get("ui.circuit.lap2_other_layout"));
        _referenceLap.SelectedIndex = 0; await LoadLapAsync(_host.ProfileToken);
        check("jack_reference_none_clears_trace", _jackReferencePoints.Count == 0 && _windowsCircuit.Lap2Label == "");
        await SmokeJackCornersAsync(check);
    }
}
