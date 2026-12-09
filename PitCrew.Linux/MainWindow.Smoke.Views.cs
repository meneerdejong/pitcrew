using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private async Task CaptureExtraViewsAsync(string destination, Action<string, bool> check)
    {
        // These are the real editable views, with the actual translations and native text renderer.
        foreach (var (route, language, suffix, offset) in new[]
                 { ("jack", "en", "jack-en", 0d), ("settings", "de", "settings-de", 0d), ("sound", "ko", "sound-ko", 0d), ("engineering", "de", "carlo-de", 0d), ("championship", "de", "championship-de", 0d) })
        {
            _host.UpdateSettings(s => s.Language = language); Navigate(route);
            if (route == "jack")
            {
                var savedLaps = _lapData;
                _lapData = [new Services.SyncLapTime { Valid = true, LapTime = 90, Sector1 = 30, Sector2 = 31 },
                    new Services.SyncLapTime { Valid = true, LapTime = 93, Sector1 = 32, Sector2 = 0 },
                    new Services.SyncLapTime { Valid = false, LapTime = 80, Sector1 = 10, Sector3 = 20 }];
                RefreshWindowsJackSectors();
                var sectors = ((ItemsControl)_jackLayout.Named["DashJackSectorDeltas"]).ItemsSource as IReadOnlyList<JackSectorRow>;
                check("jack_sector_times_use_valid_laps_and_skip_missing_sectors", _jackLayout.Named["DashJackSectorPanel"].IsVisible
                    && sectors is { Count: 2 } && sectors[0].Sector == "S1" && sectors[0].Best == "30.000"
                    && sectors[0].Avg == "31.000" && sectors[0].Delta == "+1.000s" && sectors[1].Sector == "S2");
                for (var wait = 0; wait < 150 && !_jackLayout.Named["DashJackSectorDeltas"].GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "30.000"); wait++) await Task.Delay(20);
                var visibleCells = _jackLayout.Named["DashJackSectorDeltas"].GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToArray();
                check("jack_sector_times_render_in_windows_template", visibleCells.Contains("30.000") && visibleCells.Contains("31.000") && visibleCells.Contains("+1.000s"));
                _lapData = []; RefreshWindowsJackSectors();
                check("jack_sector_times_clear_without_data", !_jackLayout.Named["DashJackSectorPanel"].IsVisible);
                _lapData = savedLaps; RefreshWindowsJackSectors();
            }
            if (route == "jack" && _jackPrimaryPoints.Count >= 10)
            {
                JackTimeline.Value = .5;
                check("windows_jack_timeline_updates_both_renderers", Math.Abs(_windowsCircuit.PlaybackProgress - .5) < .001 && Math.Abs(_windowsChart.PlaybackProgress - .5) < .001);
                ((Button)_jackLayout.Named["DashJackPlayBtn"]).RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
                // Dispatcher ticks can be delayed by rendering or another build; wait for evidence of playback.
                for (var attempt = 0; attempt < 100 && _jackPlayTimer.IsEnabled && JackTimeline.Value <= .5; attempt++)
                    await Task.Delay(50);
                check("windows_jack_play_advances_the_timeline", JackTimeline.Value > .5 && _jackPlayTimer.IsEnabled);
                ((Button)_jackLayout.Named["DashJackPlayBtn"]).RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
                check("windows_jack_pause_stops_playback", !_jackPlayTimer.IsEnabled);
            }
            if (route == "engineering")
            {
                var original = _host.RacePlan;
                var length = CarloControl<TextBox>("CarloLengthBox");
                CarloControl<ComboBox>("CarloLengthKindCombo").SelectedIndex = 0; length.Text = "42";
                await Task.Delay(120);
                check("windows_carlo_fields_autosave_to_the_real_plan", _host.RacePlan.Laps == 42 && _host.Store.GetCoachSetting("ui_carlo_plan")?.Contains("42") == true);
                check("windows_carlo_uses_original_multiplier_choices", CarloControl<ComboBox>("CarloFuelMultCombo").Items.Count == 9);
                _host.SetRacePlan(original); _planDraft = original; ShowWindowsCarloPlan(original);
            }
            if (route == "championship")
            {
                var fill = FindNamed(_pages[route], "champ_fill") as Button;
                var generate = FindNamed(_pages[route], "champ_generate") as Button;
                fill?.RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
                generate?.RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
                check("native_championship_generate_button", _host.Championship.Snapshot.Season?.Drivers.Count > 0);
            }
            if (_pages[route] is ScrollViewer scroll) scroll.Offset = new Vector(0, offset);
            await Task.Delay(150);
            var path = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(destination))!, Path.GetFileNameWithoutExtension(destination) + "-" + suffix + ".png");
            using var bitmap = new RenderTargetBitmap(new PixelSize((int)Bounds.Width, (int)Bounds.Height), new Vector(96, 96));
            bitmap.Render(this); bitmap.Save(path, PngBitmapEncoderOptions.Default);
            check("native_view_" + suffix, File.Exists(path));
        }
        _host.UpdateSettings(s => s.Language = "en"); Navigate("dashboard");
    }
}
