using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using PitCrewSharp.Core.Championship;
using PitCrewSharp.LinuxApp.Views;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private Action? _champWindowsRefresh;
    private Action? _champShowBuilder;
    private SeasonState? _champWindowsFixture;

    private sealed record ChampionshipStanding(string Name, int Points, int Wins, int Podiums, bool Player);
    private static ChampionshipStanding[] LocalChampionshipStandings(SeasonState season) => season.Drivers
        .Select(d => new ChampionshipStanding(d.Name, d.ChampionshipPoints, d.RaceWins, d.Podiums, false))
        .Append(new ChampionshipStanding(season.Player.Name, season.Player.ChampionshipPoints, season.Player.Wins, season.Player.Podiums, true))
        .OrderByDescending(d => d.Points).ThenByDescending(d => d.Wins).ThenByDescending(d => d.Podiums)
        .ThenBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();

    private Control WindowsChampionshipLayout(Control builder)
    {
        var source = new WindowsSourceLayout(action => _translations.Add(action));
        source.Clicks["ChampSetupButton_Click"] = () => { };
        source.Clicks["ChampStandingsButton_Click"] = () => { };
        source.Clicks["ChampRefresh_Click"] = () => { };
        var setup = (Button)source.Build("ChampSetupButton");
        var standingsButton = (Button)source.Build("ChampStandingsButton");
        var refresh = (Button)source.Build("ChampRefreshButton");
        var subtitle = (TextBlock)source.Build("ChampSubtitle");
        var title = new TextBlock { FontSize = 14, FontWeight = FontWeight.Bold, Foreground = Brush.Parse("#ffd166") };
        void TranslateTitle() => title.Text = L.Get("x.championship");
        _translations.Add(TranslateTitle); TranslateTitle();
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 0, 0, 10) };
        header.Children.Add(Stack(title, subtitle));
        var actions = Row(setup, standingsButton, refresh); Grid.SetColumn(actions, 1); header.Children.Add(actions);
        var rounds = new StackPanel { Spacing = 3 }; var detail = new StackPanel { Name = "champ_local_details", Spacing = 3 };
        var left = new Border { Background = Brush.Parse("#08ffffff"), CornerRadius = new CornerRadius(8), Padding = new Thickness(12), Margin = new Thickness(0, 0, 8, 0), Child = rounds };
        var right = new Border { Background = Brush.Parse("#08ffffff"), CornerRadius = new CornerRadius(8), Padding = new Thickness(12), Child = detail };
        var standings = new Grid { ColumnDefinitions = new ColumnDefinitions("300,*") }; standings.Children.Add(left); Grid.SetColumn(right, 1); standings.Children.Add(right);
        var server = ServerChampionshipPane();
        var body = new Grid(); body.Children.Add(standings); body.Children.Add(server); body.Children.Add(builder);
        var page = Stack(header, body);
        int? selectedRound = null; string selectedSeason = "", rendered = ""; bool inBuilder = false;
        TextBlock Line(string text, string color = "#c0ffffff", double size = 11, bool bold = false) => new()
        { Text = text, Foreground = Brush.Parse(color), FontSize = size, FontWeight = bold ? FontWeight.Bold : FontWeight.Normal, TextWrapping = TextWrapping.Wrap };
        void SetBuilder(bool show)
        {
            inBuilder = show; builder.IsVisible = show; standings.IsVisible = !show && !ServerChampionshipsAvailable; server.IsVisible = !show && ServerChampionshipsAvailable;
            setup.IsVisible = !show; standingsButton.IsVisible = show;
        }
        void Render()
        {
            if (_host.Championship.HasPendingResult && !inBuilder) SetBuilder(true);
            SetBuilder(inBuilder);
            var season = _host.OfflineMode && _champWindowsFixture != null ? _champWindowsFixture : _host.Championship.Snapshot.Season;
            if (season?.SeasonId != selectedSeason) { selectedSeason = season?.SeasonId ?? ""; selectedRound = null; }
            var stateKey = L.Lang + ":" + selectedRound + ":" + System.Text.Json.JsonSerializer.Serialize(season);
            if (stateKey == rendered) return;
            rendered = stateKey;
            rounds.Children.Clear(); detail.Children.Clear();
            rounds.Children.Add(Line(L.Get("x.championships"), "#4ecdc4", 12, true));
            if (season == null) { rounds.Children.Add(Line(L.Get("ui.champ.generate_first"))); return; }
            var name = VehicleClasses.FindByFileName(season.VehicleClassName)?.DisplayName ?? season.VehicleClassName;
            var seasonButton = new Button { Name = "champ_local_season", Content = name, HorizontalAlignment = HorizontalAlignment.Stretch };
            seasonButton.Click += (_, _) => { selectedRound = null; Render(); }; rounds.Children.Add(seasonButton);
            foreach (var round in season.Calendar)
            {
                var captured = round.RoundNumber;
                var text = L.Get("x.round") + " " + round.RoundNumber + " · " + (string.IsNullOrWhiteSpace(round.TrackDisplay) ? "—" : round.TrackDisplay) + (round.Completed ? " ✓" : "");
                var item = new Button { Name = "champ_local_round_" + round.RoundNumber, Content = text, Margin = new Thickness(12, 0, 0, 0), HorizontalAlignment = HorizontalAlignment.Stretch };
                item.Click += (_, _) => { selectedRound = captured; Render(); }; rounds.Children.Add(item);
            }
            if (selectedRound is int number)
            {
                var round = season.Calendar.FirstOrDefault(r => r.RoundNumber == number);
                detail.Children.Add(Line(L.Get("x.round") + " " + number + " · " + (round?.TrackDisplay ?? "—"), "#ffd166", 12, true));
                var result = season.PendingRounds.LastOrDefault(r => r.RoundNumber == number);
                if (result == null || result.Results.Count == 0) { detail.Children.Add(Line(L.Get("ui.bet.no_result"))); return; }
                foreach (var entry in result.Results.OrderBy(r => r.Position))
                    detail.Children.Add(Line($"{entry.Position}. {entry.Name}  ·  {(entry.Dnf ? "DNF" : entry.PointsAwarded?.ToString() ?? "—")}"));
                return;
            }
            detail.Children.Add(Line(name, "#ffd166", 12, true));
            detail.Children.Add(Line(L.Get("ui.bet.col_points") + "  ·  " + L.Get("ui.bet.col_wins") + "  ·  " + L.Get("ui.bet.col_podiums"), "#80ffffff", 10));
            var position = 0;
            foreach (var entry in LocalChampionshipStandings(season))
                detail.Children.Add(Line($"{++position}. {entry.Name}  ·  {entry.Points}  ·  {entry.Wins}  ·  {entry.Podiums}", entry.Player ? "#4ecdc4" : "#c0ffffff"));
        }
        setup.Click += (_, _) => SetBuilder(true);
        standingsButton.Click += (_, _) => { SetBuilder(false); Render(); };
        refresh.Click += (_, _) => { RefreshChampionship(); Render(); _champTreeLoad?.Invoke(); };
        _champWindowsRefresh = Render;
        _champShowBuilder = () => SetBuilder(true);
        _profileRefresh.Add(() => { selectedSeason = ""; selectedRound = null; rendered = ""; SetBuilder(false); Render(); _champTreeLoad?.Invoke(); });
        _translations.Add(Render);
        SetBuilder(inBuilder); Render();
        return page;
    }
}
