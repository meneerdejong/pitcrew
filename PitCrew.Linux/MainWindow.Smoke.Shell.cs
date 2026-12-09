using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
#if DEBUG
    private sealed class SmokeUpdateTransport(Action onRequest) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            onRequest();
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
        }
    }
#endif
    private async Task SmokeDesktopShellAsync(string destination, Action<string, bool> check)
    {
        void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        async Task Capture(string suffix)
        {
            await Task.Delay(160);
            var file = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(destination))!, "shell-" + suffix + ".png");
            using var bitmap = new RenderTargetBitmap(new PixelSize((int)Bounds.Width, (int)Bounds.Height), new Vector(96, 96));
            bitmap.Render(this); bitmap.Save(file, PngBitmapEncoderOptions.Default);
        }
        check("shell_starts_as_compact_hud", !_dashboardExpanded && !_settingsExpanded && Height <= HudHeight + 2);
        check("shell_frameless", WindowDecorations == Avalonia.Controls.WindowDecorations.None);
        UpdateCompactHud(null);
        check("hud_delta_waits_for_reference_in_both_sizes", _compactHud["current"].Text == ""
            && !_compactHud["delta"].IsVisible && ((TextBlock)_hudLayout.Named["MiniLapText"]).Text == ""
            && _compactHud["mode"].Text == L.Get("ui.delta.tag.session_best")
            && ((TextBlock)_hudLayout.Named["MiniDeltaModeText"]).Text == _compactHud["mode"].Text);
        var originalDeltaMode = _host.SelectedDeltaMode;
        check("hud_delta_mode_saves_windows_profile_setting", _host.SetDeltaMode(_profile, PitCrewSharp.Core.Timing.DeltaMode.LastLap)
            && _host.Store.GetCoachSetting("ui_delta_mode") == "3");
        UpdateCompactHud(null);
        check("hud_delta_mode_updates_both_labels", _compactHud["mode"].Text == L.Get("ui.delta.tag.last_lap")
            && ((TextBlock)_hudLayout.Named["MiniDeltaModeText"]).Text == _compactHud["mode"].Text);
        using (var expiredProfile = new CancellationTokenSource())
        {
            expiredProfile.Cancel();
            check("hud_delta_mode_rejects_expired_profile", !_host.SetDeltaMode(expiredProfile.Token, PitCrewSharp.Core.Timing.DeltaMode.Optimal)
                && _host.SelectedDeltaMode == PitCrewSharp.Core.Timing.DeltaMode.LastLap);
        }
        var timerField = typeof(PitCrewSharp.Services.Desktop.LinuxDesktopHost).GetField("_delta", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var lapTimer = (PitCrewSharp.Core.Timing.DeltaTimer)timerField.GetValue(_host)!;
        lapTimer.Reset(1000);
        for (var i = 0; i <= 99; i++) lapTimer.Frame(i * 10, i * .2f);
        lapTimer.LapCompleted(20, valid: true, complete: true);
        lapTimer.Frame(0, 0); lapTimer.Frame(500, 10.5f);
        _host.SetDeltaMode(_profile, PitCrewSharp.Core.Timing.DeltaMode.LastLap);
        UpdateCompactHud(new PitCrewSharp.Core.Models.TelemetryData());
        check("hud_live_delta_uses_selected_reference", _host.DeltaSeconds is float measured && Math.Abs(measured - .5f) < .02
            && _compactHud["current"].Text == "+0.50" && ((TextBlock)_hudLayout.Named["MiniLapText"]).Text == "+0.50");
        lapTimer.Reset(0);
        _host.SetDeltaMode(_profile, originalDeltaMode); UpdateCompactHud(null);
        var rally = _host.ModeSnapshot with { Mode = PitCrewSharp.Services.Desktop.DesktopHudMode.Rally,
            RallyTime = 83.4, RallyDistance = 2500, RallyLength = 5000, RallyProgress = 0.5,
            RallyDelta = -1.25, Condition = PitCrewSharp.Core.Rally.CarCondition.Good,
            ConditionArea = PitCrewSharp.Core.Rally.ConditionArea.None, DestructionMeter = 0.25,
            RallyPhase = PitCrewSharp.Core.Rally.RallyStageTracker.State.Running, RallySplits = 2, RallySplitDelta = 0.45 };
        UpdateHudModePanels(rally);
        check("hud_rally_shows_windows_progress_in_both_sizes", _hudLayout.Named["RallyProgressFill"].Width == 65
            && _hudLayout.Named["MiniRallyProgressFill"].Width == 62
            && ((TextBlock)_hudLayout.Named["RallyTimeText"]).Text == "1:23.4"
            && ((TextBlock)_hudLayout.Named["RallyDeltaText"]).Text == "−1.25"
            && ((TextBlock)_hudLayout.Named["RallySplitText"]).Text == L.Get("ui.rally.split_short", 2, "+0.45")
            && ((TextBlock)_hudLayout.Named["RallyConditionText"]).Text == L.Get("ui.rally.condition_ok"));
        check("hud_destruction_meter_fills_in_both_sizes", _hudLayout.Named["DestructionMeterFill"].Width == 32.5
            && _hudLayout.Named["MiniDestructionMeterFill"].Width == 31);
        var drift = rally with { Mode = PitCrewSharp.Services.Desktop.DesktopHudMode.Drift,
            DriftPhase = PitCrewSharp.Core.Drift.DriftScorer.State.Drifting, DriftBest = 1234,
            SlipAngle = -25, Multiplier = 1.25, WallDistance = 0.5, OtherDistance = 2 };
        UpdateHudModePanels(drift);
        check("hud_drift_shows_best_angle_and_proximity", ((TextBlock)_hudLayout.Named["DriftBestText"]).Text == 1234.ToString("N0", L.Culture)
            && ((TextBlock)_hudLayout.Named["MiniDriftBestText"]).Text == 1234.ToString("N0", L.Culture)
            && ((TextBlock)_hudLayout.Named["DriftAngleText"]).Text == "25°"
            && ((TextBlock)_hudLayout.Named["DriftWallText"]).Text is { Length: > 0 }
            && ((TextBlock)_hudLayout.Named["DriftTandemText"]).Text is { Length: > 0 });
        UpdateHudModePanels(drift with { DriftPhase = PitCrewSharp.Core.Drift.DriftScorer.State.Idle,
            SlipAngle = 3, WallDistance = 2, OtherDistance = 9 });
        check("hud_drift_hides_inactive_details", ((TextBlock)_hudLayout.Named["DriftMultiplierText"]).Text == ""
            && ((TextBlock)_hudLayout.Named["DriftAngleText"]).Text == ""
            && ((TextBlock)_hudLayout.Named["DriftWallText"]).Text == ""
            && ((TextBlock)_hudLayout.Named["DriftTandemText"]).Text == "");
        UpdateHudModePanels(_host.ModeSnapshot);
        await Capture("compact");
        ToggleMiniHud();
        for (var wait = 0; wait < 150 && !(_miniHudMode && Width < 500); wait++) await Task.Delay(20);
        check("shell_mini_reuses_the_main_window", _miniHudMode && Width < 500 && _mini == null && !_dashboardExpanded && !_settingsExpanded);
        check("shell_mini_keeps_tyres_gear_pedals", _leftTyres.IsVisible && _rightTyres.IsVisible && _gearContainer.IsVisible && _hudPedals.IsVisible);
        await Capture("mini");
        await SmokeCartoonAsync(check);
        UpdateHudModePanels(_host.ModeSnapshot);
        ToggleMiniHud();
        for (var wait = 0; wait < 150 && !(!_miniHudMode && Width >= 1060); wait++) await Task.Delay(20);
        check("shell_full_hud_restores_width", !_miniHudMode && Width >= 1060 && _fullHudOnly.All(c => c.IsVisible));
        ToggleMiniHud(); await Task.Delay(60); Navigate("settings"); await Task.Delay(100);
        check("shell_navigation_leaves_mini_mode", !_miniHudMode && _settingsExpanded && Width >= 1060);
        var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        var workHeight = screen == null ? 1080 : screen.WorkingArea.Height / screen.Scaling;
        check("settings_shelf_fits_the_work_area", Height <= workHeight + 1 && Height >= 490 && _shellRows.RowDefinitions[2].Height.IsAuto);
        Click(_settingsToggle);
        Click(_dashboardToggle); await Task.Delay(80);
        check("shell_dashboard_opens_above_hud", _dashboardExpanded && _dashboardDrawer.IsVisible && _shellRows.RowDefinitions[0].ActualHeight > 200);
        check("shell_rail_uses_windows_open_and_closed_colors",
            (_dashboardToggle.Background as ISolidColorBrush)?.Color == Color.Parse("#30e63946")
            && (_settingsToggle.Background as ISolidColorBrush)?.Color == Colors.Transparent
            && (_dashboardToggle.Foreground as ISolidColorBrush)?.Color == Colors.White
            && (_settingsToggle.Foreground as ISolidColorBrush)?.Color == Color.Parse("#80ffffff"));
        var dashboardHeight = Height;
        // The previous dashboard page is retained (but hidden) when PaintBooth is selected.
        // A focused editor on that page must not keep receiving normal keyboard input.
        Navigate("dashboard");
        var hiddenEditor = new TextBox { Text = "focus fixture" };
        _dashboardBody.Content = hiddenEditor;
        await Task.Delay(100);
        var editorFocused = hiddenEditor.Focus();
        Navigate("paintbooth"); await Task.Delay(100);
        check("paintbooth_hidden_dashboard_editor_loses_focus", editorFocused && !hiddenEditor.IsFocused);
        Navigate("dashboard");
        Height = Math.Min(workHeight, dashboardHeight + 60);
        var chosenHeight = Height;
        Navigate("jack");
        check("dashboard_tab_preserves_user_window_size", Math.Abs(Height - chosenHeight) < 2);
        Navigate("sessions"); var sessions = _dashboardBody.Content;
        Click(_settingsToggle); await Task.Delay(80);
        check("shell_independent_drawers", _dashboardExpanded && _settingsExpanded && ReferenceEquals(sessions, _dashboardBody.Content)
            && ReferenceEquals(_settingsBody.Content, _pages["settings"]));
        check("both_drawers_fit_on_screen", Height <= workHeight + 1 && _shellRows.RowDefinitions[0].ActualHeight >= 249);
        Navigate("sound"); Click(_dashboardToggle); await Task.Delay(80);
        check("shell_settings_survive_dashboard_close", !_dashboardExpanded && _settingsExpanded && ReferenceEquals(_settingsBody.Content, _pages["sound"]));
        Click(_settingsToggle);
        for (var wait = 0; wait < 150 && !(!_settingsExpanded && Height <= HudHeight + 2); wait++) await Task.Delay(20);
        check("shell_returns_to_hud", !_dashboardExpanded && !_settingsExpanded && Height <= HudHeight + 2);
        Navigate("settings"); await Capture("settings");
        var updateCheck = FindNamed(_pages["settings"], "linux_update_check") as Button;
        var updateDownload = FindNamed(_pages["settings"], "linux_update_download") as Button;
        var updateStatus = FindNamed(_pages["settings"], "linux_update_status") as TextBlock;
        if (updateCheck != null) Click(updateCheck);
        check("linux_update_offline_shows_unknown_without_download", _host.OfflineMode && updateCheck != null
            && updateDownload is { IsVisible: false } && updateStatus?.Text == L.Get("ui.linux.update_unknown"));
#if DEBUG
        var updateRequests = 0;
        _linuxUpdateTestTransport = () => new SmokeUpdateTransport(() => updateRequests++);
        _startLinuxUpdateCheck?.Invoke();
        await Task.Delay(100);
        check("linux_update_automatic_offline_makes_no_request", _host.OfflineMode && updateRequests == 0);
        _linuxUpdateTestTransport = null;
#endif
        Navigate("coach-control");
        SmokeWindowsCoachControls(check);
        if (FindNamed(_pages["coach-control"], "JackFreqP") is Slider frequency)
        {
            frequency.Value = 30;
            // The save is debounced by 250 ms; allow a busy desktop time to dispatch the timer.
            for (var attempt = 0; attempt < 100 && _host.Store.GetCoachSetting("ui_jack_practice_freq") != "30"; attempt++)
                await Task.Delay(50);
            check("coach_frequency_updates_live_engine", _host.Engine.GetSessionFrequency("Jack", "Practice") == 30);
            check("coach_frequency_autosaves_profile", _host.Settings.CoachFrequencies.GetValueOrDefault("Jack_Practice") == 30);
            check("coach_frequency_uses_windows_setting_key", _host.Store.GetCoachSetting("ui_jack_practice_freq") == "30");
            using var saved = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(_host.ProfileDirectory, "desktop_settings.json")));
            check("coach_frequency_persists_to_disk", saved.RootElement.TryGetProperty("CoachFrequencies", out var frequencies)
                && frequencies.TryGetProperty("Jack_Practice", out var practice) && practice.TryGetInt32(out var frequencyValue) && frequencyValue == 30);
            frequency.Value = 70; Click(_settingsToggle); await Task.Delay(80);
            check("coach_frequency_flushes_on_drawer_close", _host.Store.GetCoachSetting("ui_jack_practice_freq") == "70");
            Navigate("coach-control"); frequency.Value = 100; await Task.Delay(300);
        }
        else check("coach_frequency_controls_exist", false);
        Click(_settingsToggle); Navigate("dashboard"); await Capture("dashboard");
        Click(_dashboardToggle);
    }
}
