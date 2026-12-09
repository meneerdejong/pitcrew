using Avalonia.Controls;
using Avalonia.Threading;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private CheckBox _duckGame = null!;
    private Slider _duckDepth = null!;
    private TextBlock _duckDepthText = null!;

    /// <summary>The game's own sound lower while a coach speaks: on or off, and how much, as on Windows' Sound tab.</summary>
    private Control GameDuckControls()
    {
        _duckDepth = new Slider { Minimum = 20, Maximum = 90, Width = 240, Name = "duck_depth", IsSnapToTickEnabled = true, TickFrequency = 1 };
        _duckDepthText = new TextBlock { VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
        _duckGame = Check("x.duck_game", () => _host.Settings.DuckGame, value => { _duckDepth.IsEnabled = value; UpdatePreferences(s => s.DuckGame = value); });
        _duckGame.Name = "duck_game";
        var save = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        var profile = _profile;
        save.Tick += (_, _) => { save.Stop(); TryAction(() => _host.UpdateSettings(profile, s => s.DuckDepth = (int)_duckDepth.Value)); };
        _duckDepth.PropertyChanged += (_, e) =>
        {
            if (e.Property != Slider.ValueProperty) return;
            _duckDepthText.Text = $"-{(int)_duckDepth.Value}%";
            if (CanEdit) { profile = _profile; save.Stop(); save.Start(); }
        };
        void Show()
        {
            var old = _refreshing; _refreshing = true;
            _duckDepth.Value = _host.Settings.DuckDepth; _duckDepth.IsEnabled = _host.Settings.DuckGame;
            _duckDepthText.Text = $"-{(int)_duckDepth.Value}%";
            ToolTip.SetTip(_duckGame, L.Get("ui.linux.duck_game_tip")); ToolTip.SetTip(_duckDepth, L.Get("x.duck_depth_tip"));
            _refreshing = old;
        }
        _profileRefresh.Add(Show); _translations.Add(Show); Show();
        return Stack(_duckGame, Row(_duckDepth, _duckDepthText));
    }

    private async Task SmokeGameDuckAsync(Action<string, bool> check)
    {
        Navigate("sound"); await Task.Delay(100);
        check("duck_off_by_default_and_depth_disabled", _duckGame.IsChecked == false && !_duckDepth.IsEnabled && _duckDepthText.Text == "-50%");
        _duckGame.IsChecked = true; await Task.Delay(30);
        check("duck_switch_saves_and_opens_the_depth", _host.Settings.DuckGame && _duckDepth.IsEnabled);
        _duckDepth.Value = 70;
        for (int i = 0; i < 100 && _host.Settings.DuckDepth != 70; i++) await Task.Delay(20);
        check("duck_depth_shows_and_saves", _host.Settings.DuckDepth == 70 && _duckDepthText.Text == "-70%");
        check("duck_tip_is_about_linux", ToolTip.GetTip(_duckGame) as string == L.Get("ui.linux.duck_game_tip") && !L.Get("ui.linux.duck_game_tip").Contains("Windows", StringComparison.Ordinal));
        _duckGame.IsChecked = false; await Task.Delay(30);
    }
}
