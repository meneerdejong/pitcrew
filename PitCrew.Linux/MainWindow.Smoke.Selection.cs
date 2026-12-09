using Avalonia.Controls;
using Avalonia.Interactivity;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private async Task SmokeDashboardSelectionAsync(Action<string, bool> check)
    {
        _host.ProcessFrame(new TelemetryData { GameState = GameState.FrontEnd });
        _host.ProcessFrame(new TelemetryData { Timestamp = DateTime.UtcNow, GameState = GameState.IngamePlaying,
            SessionState = SessionState.Practice, RaceState = RaceState.Racing, TrackName = "Filter circuit", CarName = "Filter car",
            TrackLength = 2000, CurrentLap = 1, CurrentLapTime = 2, Speed = 30, NumParticipants = 1 });
        _host.ProcessFrame(new TelemetryData { GameState = GameState.FrontEnd });
        await Task.Delay(100);
        Navigate("dashboard");
        var records = _host.GetSessions().Sum(s => (long)s.RecordCount);
        check("overview_counts_real_saved_telemetry", records > 0 && _overviewStats["telemetry"].Text == records.ToString("N0", L.Culture));
        check("overview_shows_saved_sessions", int.TryParse(_overviewStats["sessions"].Text, out var count) && count >= 2);
        UpdateHudRating("A", 1500);
        check("hud_rating_badge_uses_windows_values", _hudLayout.Named["HudRatingBadge"].IsVisible
            && ((TextBlock)_hudLayout.Named["HudSafetyBadge"]).Text == "🛡A"
            && ((TextBlock)_hudLayout.Named["HudXpBadge"]).Text == "⭐1.5K");
        UpdateHudRating(null, null);
        check("hud_rating_badge_hides_without_profile_rating", !_hudLayout.Named["HudRatingBadge"].IsVisible);
        var oldHistory = _overviewHistory;
        using (var json = System.Text.Json.JsonDocument.Parse("{\"history\":[{\"safety_rating\":3.5,\"total_xp\":100},{\"safety_rating\":4.0,\"total_xp\":200},{\"safety_rating\":\"bad\",\"total_xp\":1}]}"))
            _overviewHistory = ParseOverviewHistory(json.RootElement) ?? [];
        DrawOverviewRatingChart();
        var historyCanvas = (Canvas)_overviewLayout.Named["OverviewRatingCanvas"];
        check("overview_rating_chart_renders_real_history", _overviewHistory.Count == 2 && _overviewLayout.Named["OverviewRatingChartPanel"].IsVisible
            && historyCanvas.Children.OfType<Avalonia.Controls.Shapes.Polyline>().Count() == 2);
        _overviewHistory = []; DrawOverviewRatingChart();
        check("overview_rating_chart_hides_without_history", !_overviewLayout.Named["OverviewRatingChartPanel"].IsVisible && historyCanvas.Children.Count == 0);
        _overviewHistory = oldHistory; DrawOverviewRatingChart();
        Navigate("jack");
        _sessions.SelectedIndex = _sessionData.ToList().FindIndex(s => s.Track == "Filter circuit");
        check("jack_opens_native_lap_analysis", ReferenceEquals(_pages["jack"], _pages["sessions"]) && _selectedSession.HasValue);
        var previousSelection = _selectedSession;
        var nativeSession = _host.GetSessions().First(s => s.Track == "Native smoke circuit");
        Select(_dashboardTrack, DashboardTrack.FromSession(nativeSession).Id);
        check("shared_track_filter_excludes_other_sessions", _sessionData.Count > 0 && _sessionData.All(s => s.Track == "Native smoke circuit"));
        check("track_filter_clears_an_old_report_selection", _selectedSession != previousSelection && _report.Text == "");
        check("track_filter_clears_previous_jack_images", _jackPrimaryPoints.Count == 0 && JackImage("DashJackCircuitImage").Source == null);
        Select(_dashboardCar, "Native smoke car");
        check("shared_car_filter_applies_to_coach_reports", SelectedDashboardSessions().All(s => s.Car == "Native smoke car") && _dashboardCar.Items.OfType<Choice>().All(c => c.Id is "" or "Native smoke car"));
        Navigate("dashboard");
        if (_overviewRecent.Children.OfType<Grid>().SelectMany(g => g.Children.OfType<Button>()).FirstOrDefault(b => b.Name?.StartsWith("overview_session_") == true && !b.Name.StartsWith("overview_session_delete_")) is { } recent)
        {
            recent.RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            check("overview_session_opens_jack_analysis", _route == "jack" && _selectedSession.HasValue);
        }
        else check("overview_session_button_exists", false);
        Select(_dashboardTrack, ""); Select(_dashboardCar, ""); Navigate("dashboard");
        check("shared_filters_can_return_to_all_sessions", SelectedDashboardSessions().Count >= 2);
        var a = new Services.SessionInfo { Track = "Spa", TrackVariation = "Grand Prix", Game = "AMS2" };
        var b = new Services.SessionInfo { Track = "Spa", TrackVariation = "Historic", Game = "AMS2" };
        var c = new Services.SessionInfo { Track = "Spa", TrackVariation = "Grand Prix", Game = "Other" };
        var key = DashboardTrack.FromSession(a);
        check("track_selection_distinguishes_game_and_variation", DashboardTrack.FromId(key.Id) == key && key.Matches(a) && !key.Matches(b) && !key.Matches(c));
    }
}
