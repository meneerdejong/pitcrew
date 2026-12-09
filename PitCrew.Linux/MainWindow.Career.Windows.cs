using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using PitCrewSharp.Core.Championship;
using PitCrewSharp.LinuxApp.Views;
using PitCrewSharp.Services.Desktop;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

/// <summary>The career card in the Windows championship builder, with host-provided actions.</summary>
internal sealed class WindowsCareerCard
{
    private readonly TextBlock _status;
    internal readonly Button Start, Stop;
    internal readonly Control View;

    internal WindowsCareerCard(Action<Action> translate, Action start, Action stop)
    {
        var source = new WindowsSourceLayout(translate);
        source.Clicks["CareerSeason_Click"] = start;
        source.Clicks["CareerStop_Click"] = stop;
        _status = (TextBlock)source.Build("CareerStatusText");
        Start = (Button)source.Build("CareerSeasonButton");
        Stop = (Button)source.Build("CareerStopButton");
        var heading = new TextBlock { FontSize = 12, FontWeight = FontWeight.Bold, Foreground = Brush.Parse("#ffd166") };
        void TranslateHeading() => heading.Text = L.Get("x.career");
        translate(TranslateHeading); TranslateHeading();
        var details = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        details.Children.Add(heading); details.Children.Add(_status);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        actions.Children.Add(Start); actions.Children.Add(Stop);
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        grid.Children.Add(details); Grid.SetColumn(actions, 1); grid.Children.Add(actions);
        View = new Border { Background = Brush.Parse("#10ffd166"), CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 8), Margin = new Thickness(0, 8, 0, 0), Child = grid };
    }

    internal void Update(DesktopChampionshipSnapshot snapshot)
    {
        var career = snapshot.Career;
        Start.IsEnabled = true;
        if (career is not { Active: true })
        {
            _status.Text = L.Get("x.career_intro"); Start.Content = L.Get("x.career_start"); Stop.IsVisible = false; return;
        }
        Stop.IsVisible = true;
        var step = Career.Ladder[Math.Clamp(career.Step, 0, Career.Ladder.Count - 1)];
        var stepName = L.Get("ui.career.step." + step.Key);
        if (career.Completed)
        {
            _status.Text = L.Get("ui.career.completed", career.Season); Start.Content = L.Get("x.career_start"); return;
        }
        if (snapshot.Season is { } season && !string.IsNullOrEmpty(career.CurrentSeasonId)
            && career.CurrentSeasonId == season.SeasonId && season.Calendar.Count > 0 && season.CurrentRound <= season.Calendar.Count)
        {
            var player = season.Player;
            var position = 1 + season.Drivers.Count(d => d.ChampionshipPoints > player.ChampionshipPoints
                || d.ChampionshipPoints == player.ChampionshipPoints && d.RaceWins > player.Wins);
            var vehicle = VehicleClasses.FindByFileName(season.VehicleClassName)?.DisplayName ?? season.VehicleClassName;
            _status.Text = L.Get("ui.career.status", career.Step + 1, Career.Ladder.Count, stepName, career.Season,
                vehicle, Math.Min(season.CurrentRound, season.Calendar.Count), season.Calendar.Count, position, Career.PromotionPlaces);
            Start.Content = L.Get("x.career_next"); Start.IsEnabled = false; return;
        }
        var last = career.History.LastOrDefault();
        _status.Text = last == null ? L.Get("ui.career.ready", career.Step + 1, Career.Ladder.Count, stepName)
            : L.Get(last.Promoted ? "ui.career.promoted" : "ui.career.stayed", last.Position, stepName, career.Step + 1, Career.Ladder.Count);
        Start.Content = L.Get("x.career_next");
    }
}

public sealed partial class MainWindow
{
    private WindowsCareerCard? _windowsCareer;

    private Control WindowsCareerPanel()
    {
        async Task Start(CancellationToken token)
        {
            if (_host.IsRecording) { SetStatus(L.Get("ui.account.finish_recording")); return; }
            var state = _host.Championship.Snapshot;
            if (state.Season is { } season && state.Career?.CurrentSeasonId != season.SeasonId && season.Calendar.Any(r => !r.Completed)
                && !await ConfirmAsync("x.career", "ui.career.replace_championship")) return;
            if (!Current(token)) return;
            if (!_host.UseProfile(token, h => h.Championship.StartCareer(L.Lang, h.Api.Username))) return;
            LoadChampionshipForm(); RefreshWindowsCareerPanel();
        }
        async Task Stop(CancellationToken token)
        {
            if (!await ConfirmAsync("x.career", "ui.career.stop_confirm") || !Current(token)) return;
            if (!_host.UseProfile(token, h => h.Championship.StopCareer())) return;
            RefreshChampionship(); RefreshWindowsCareerPanel();
        }
        _windowsCareer = new WindowsCareerCard(action => _translations.Add(action), () => _ = Guarded(Start), () => _ = Guarded(Stop));
        _profileRefresh.Add(RefreshWindowsCareerPanel);
        _translations.Add(RefreshWindowsCareerPanel);
        return _windowsCareer.View;
    }
    private void RefreshWindowsCareerPanel() => _windowsCareer?.Update(_host.Championship.Snapshot);
}
