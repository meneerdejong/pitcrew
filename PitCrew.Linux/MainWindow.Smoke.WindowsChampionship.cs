using Avalonia.Controls;
using Avalonia.Interactivity;
using PitCrewSharp.Core.Championship;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private void SmokeWindowsChampionship(Action<string, bool> check)
    {
        var season = new SeasonState
        {
            Player = new PlayerProfile { Name = "Player", ChampionshipPoints = 25, Wins = 1 },
            Drivers = [new Driver { Name = "Leader", ChampionshipPoints = 30 }, new Driver { Name = "Rival", ChampionshipPoints = 25 }]
        };
        var rows = LocalChampionshipStandings(season);
        check("windows_championship_local_table_includes_player_and_tiebreak", rows.Select(r => r.Name).SequenceEqual(new[] { "Leader", "Player", "Rival" }) && rows[1].Player);
        Navigate("championship");
        var page = _pages["championship"];
        var setup = (Button)FindNamed(page, "ChampSetupButton")!;
        var standings = (Button)FindNamed(page, "ChampStandingsButton")!;
        check("windows_championship_initial_standings_view", setup.IsVisible && !standings.IsVisible);
        setup.RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        check("windows_championship_opens_existing_builder", !setup.IsVisible && standings.IsVisible && FindNamed(page, "champ_generate") != null && FindNamed(page, "champ_start") != null);
        standings.RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        check("windows_championship_returns_to_standings", setup.IsVisible && !standings.IsVisible);
        season.SeasonId = "fixture-a"; season.VehicleClassName = "fixture";
        season.Calendar.Add(new SeasonRound { RoundNumber = 1, TrackKey = "Track A", Completed = true });
        season.Calendar.Add(new SeasonRound { RoundNumber = 2, TrackKey = "Track B" });
        season.PendingRounds.Add(new PendingChampionshipRound { RoundNumber = 1, Results = [new ChampionshipRoundResult { Position = 1, Name = "Leader", PointsAwarded = 25 }] });
        _champWindowsFixture = season;
        try
        {
            _champWindowsRefresh?.Invoke();
            ((Button)FindNamed(page, "champ_local_round_1")!).RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            var detail = (StackPanel)FindNamed(page, "champ_local_details")!;
            check("windows_championship_round_shows_only_captured_result", detail.Children.OfType<TextBlock>().Any(t => t.Text?.Contains("Leader") == true));
            ((Button)FindNamed(page, "champ_local_round_2")!).RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            check("windows_championship_missing_round_has_no_invented_results", detail.Children.OfType<TextBlock>().Any(t => t.Text == PitCrewSharp.Services.Localization.L.Get("ui.bet.no_result")) && !detail.Children.OfType<TextBlock>().Any(t => t.Text?.Contains("Leader") == true));
            _champWindowsFixture = new SeasonState { SeasonId = "fixture-b", VehicleClassName = "other", Player = new PlayerProfile { Name = "Other profile" } };
            _champWindowsRefresh?.Invoke();
            check("windows_championship_changed_profile_clears_round", FindNamed(page, "champ_local_round_1") == null && detail.Children.OfType<TextBlock>().Any(t => t.Text?.Contains("Other profile") == true));
        }
        finally { _champWindowsFixture = null; _champWindowsRefresh?.Invoke(); }
    }
}
