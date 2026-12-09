using Avalonia.Controls;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private void SmokeWindowsCoachControls(Action<string, bool> check)
    {
        var controls = _windowsCoachControls.Named;
        var root = (Grid)controls["TabContent6"];
        var jack = (CheckBox)controls["JackEnabledCheck"];
        var spotter = (CheckBox)controls["SpotterCheck"];
        var jackBefore = _host.Settings.JackEnabled;
        var spotterBefore = _host.Settings.SpotterEnabled;
        jack.IsChecked = !jackBefore;
        spotter.IsChecked = !spotterBefore;
        check("windows_coach_toggles_update_live_settings", _host.Settings.JackEnabled != jackBefore
            && _host.Settings.SpotterEnabled != spotterBefore);
        jack.IsChecked = jackBefore; spotter.IsChecked = spotterBefore;
        check("windows_coach_layout_has_three_columns_and_twelve_sliders", root.ColumnDefinitions.Count == 3
            && new[] { "Jack", "Carlo", "Fred" }.All(coach => new[] { "P", "Q", "R", "TT" }
                .All(suffix => controls[coach + "Freq" + suffix] is Slider)));
    }
}
