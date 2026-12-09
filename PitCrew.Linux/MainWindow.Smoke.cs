using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    /// <summary>Runs on an actual native desktop under Xvfb as well as on a real display. No network or user profile.</summary>
    private async Task RunSmokeAsync(string destination)
    {
        var checks = new Dictionary<string, bool>(); var failures = new List<string>();
        void Check(string name, bool pass) { checks[name] = pass; if (!pass) failures.Add(name); Console.WriteLine($"{(pass ? "PASS" : "FAIL")} {name}"); }
        try
        {
#if DEBUG
            // Exercise the actual report and lifetime without running the entire suite twice.
            if (Environment.GetEnvironmentVariable("PITCREW_SMOKE_FORCE_FAILURE") == "1")
            { Check("forced_failure_for_exit_probe", false); return; }
#endif
            var artifacts = Path.Combine(Program.SmokeRoot ?? throw new InvalidOperationException("Smoke isolation was not prepared."), "screenshots");
            Directory.CreateDirectory(artifacts);
            var artifactDestination = Path.Combine(artifacts, "desktop-smoke.json");
            Check("isolated_network", _host.OfflineMode);
            Check("wayland_window_gate_covers_this_window", ((TopLevel)this).PlatformImpl?.GetType().Namespace != "Avalonia.Wayland" || WaylandWindowOpenGate.Matched > 0);
            await SmokeDesktopShellAsync(artifactDestination, Check);
            SmokeSyncProgressUi(Check);
            if (Program.Option("--native-input-probe") is { } readyFile)
                await SmokeNativePlatformInputAsync(readyFile, Check);
            var originalVoiceMode = _host.Settings.VoiceMode;
            _host.UpdateSettings(s => s.VoiceMode = "open"); RefreshProfile();
            Check("legacy_open_mode_has_native_selection", _host.Settings.VoiceMode == "open"
                && (FindNamed(_pages["sound"], "voice_audio_mode") as ComboBox)?.SelectedItem is Choice { Id: "openmic" });
            _host.UpdateSettings(s => s.VoiceMode = originalVoiceMode); RefreshProfile();
            _username.Text = "Correct antwoord <img src=x>"; _password.Text = "unsent-test-secret";
            _aiKey.Text = "unsent-api-key"; // Never blur this field; frame events must not autosave it.
            var usernameControl = _username; var passwordControl = _password; var apiControl = _aiKey;
            foreach (var route in _navigation.Keys)
            {
                _navigation[route].RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
                Check("route_" + route, _route == route && ReferenceEquals(_body.Content, _pages[route]));
            }
            _host.UpdateSettings(s => { s.Game = "BNG"; s.HudMode = "Race"; s.VoicesEnabled = false; });
            for (var i = 0; i < 45; i++)
            {
                _host.ProcessFrame(new TelemetryData
                {
                    Timestamp = DateTime.UtcNow, GameState = GameState.IngamePlaying,
                    SessionState = SessionState.Practice, RaceState = RaceState.Racing,
                    TrackName = "Native smoke circuit", CarName = "Native smoke car", TrackLength = 3000,
                    CurrentLap = 1, LapDistance = 100 + i * 4, CurrentLapTime = 10 + i * .05f,
                    Speed = 40, Gear = 4, RPM = 6500, MaxRPM = 8000, Throttle = .7f, Brake = .1f,
                    FuelLevel = .5f, FuelCapacity = 80, Position = 2, NumParticipants = 12,
                    TyreTemp = [80, 82, 85, 84], WorldPosition = [i * 4, 0, i]
                });
                await Task.Delay(10);
            }
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Check("live_speed", _hud["speed"].Text?.Contains("144") == true);
            Check("compact_hud_live_speed_and_gear", _compactHud["speed"].Text == "144" && _compactHud["gear"].Text == "4");
            Check("compact_hud_live_pedals", _hudPedals.SampleCount >= 2 && _liveSamples.Last().Throttle > .69 && _liveSamples.Last().Brake > .09);
            HostFrame(new TelemetryData { Speed = 999 });
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Check("late_frame_notification_reads_current_identity", _hud["speed"].Text?.Contains("144") == true);
            Check("live_native_plot", _livePlot.SampleCount >= 2);
            Check("native_recording", _host.IsRecording && _host.RecordedFrames > 0);
            // A saved lap fixture exercises the real local DB -> native selector -> plot path. Recording validation
            // itself is covered separately by the host tests, rather than pretending this short replay is a 90s lap.
            if (_host.IsRecording) _host.Store.SaveLapTime(1, 90, 30, 30, 30, true);
            Check("typed_forms_survive_frames", ReferenceEquals(usernameControl, _username) && ReferenceEquals(passwordControl, _password)
                && ReferenceEquals(apiControl, _aiKey) && _username.Text == "Correct antwoord <img src=x>"
                && _password.Text == "unsent-test-secret" && _aiKey.Text == "unsent-api-key");
            foreach (var lang in new[] { "en", "nl", "de", "fr", "es", "it", "pl", "ko", "ru", "pt", "ja" })
            {
                _host.UpdateSettings(s => s.Language = lang);
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                Check("language_" + lang, (_navigation["settings"].Content as TextBlock)?.Text == UiLabel("ui.settings.general"));
                Check("user_data_" + lang, _username.Text == "Correct antwoord <img src=x>" && _password.Text == "unsent-test-secret");
            }
            _host.UpdateSettings(s => s.Language = "en");
            Navigate("dashboard");
            // Windows changes the existing HUD; it does not open a second telemetry window.
            var miniButton = _hudButtons.Children.OfType<Button>().Single(b => b.Name == "hud_mini");
            miniButton.RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            for (var wait = 0; wait < 150 && !(_miniHudMode && Width < 500); wait++) await Task.Delay(20);
            Check("native_mini_hud", _miniHudMode && _mini == null && Width < 500);
            miniButton.RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            await Task.Delay(80);
            Navigate("sessions");
            Check("local_session_visible", _sessionData.Count >= 1);
            if (_sessionData.Count > 0)
            {
                _sessions.SelectedIndex = 0; Check("session_selection", _selectedSession == _sessionData[0].Id);
                Check("saved_lap_visible", _lapData.Count > 0);
                await LoadLapAsync(_host.ProfileToken);
                Check("saved_lap_native_plot", _lapPlot.SampleCount >= 2);
                Check("jack_uses_the_windows_circuit_and_telemetry_renderers", JackImage("DashJackCircuitImage").Source is RenderTargetBitmap && JackImage("DashJackTelemetryImage1").Source is RenderTargetBitmap);
                Check("jack_local_speed_is_kilometres_per_hour", _jackPrimaryPoints.Count > 0 && Math.Abs(_jackPrimaryPoints[0].Speed - 144) < .01);
            }
            // Rules-based reports work offline, with the current profile's pinned DB.
            if (_selectedSession is { } session)
            {
                var report = await _host.ReportAsync(session, "Jack");
                Check("offline_report", !string.IsNullOrWhiteSpace(report.Text)); _report.Text = report.Text;
            }
            Navigate("dashboard");
            await Task.Delay(120);
            var screenshot = Path.ChangeExtension(artifactDestination, ".png");
            using var bitmap = new RenderTargetBitmap(new PixelSize((int)Bounds.Width, (int)Bounds.Height), new Vector(96, 96));
            bitmap.Render(this); bitmap.Save(screenshot, PngBitmapEncoderOptions.Default);
            Check("native_screenshot", File.Exists(screenshot));
            await SmokeDashboardSelectionAsync(Check);
            await SmokeFredAsync(Check);
            await SmokeLeaderboardAsync(Check);
            await SmokeTextChatAsync(Check);
            await SmokeForumAsync(Check);
            await SmokePaddockAsync(Check);
            await SmokeCommunityVoiceAsync(Check);
            await SmokeSocialAsync(Check);
            await SmokeQuizAsync(Check);
            await SmokeGalleryAsync(Check);
            await SmokeBettingAsync(Check);
            SmokeWindowsChampionship(Check);
            await SmokeServerChampionshipTreeAsync(Check);
            await SmokeDedicatedServerPanelAsync(Check);
            await SmokeAcAiPanelAsync(Check);
            await SmokeIntegrationsAsync(Check);
            SmokeChampionship(Check);
            SmokeWindowsCareer(Check);
            SmokeChampionshipFaults(Check);
            await SmokeUiEditsAsync(Check);
            await SmokeDisplayNameAsync(Check);
            await CaptureExtraViewsAsync(artifactDestination, Check);
            await SmokeJackReferencesAsync(Check);
            await SmokeJackCornersAsync(Check);
            await SmokeSessionDeleteAsync(Check);
            await SmokePendingUiAsync(Check);
            await SmokeVrAsync(artifactDestination, Check);
            await SmokeCoachTextsAsync(Check);
            await SmokeNightProposalsAsync(Check);
            await SmokeDeltaReferenceAsync(Check);
            await SmokeBugReportAsync(Check);
            await SmokeDebugRecorderAsync(Check);
            await SmokeCalendarAsync(Check);
            await SmokeTrackLimitsAsync(Check);
            await SmokeRenameDialogAsync(Check);
            await SmokeGameDuckAsync(Check);
            await SmokeAccountActionsAsync(Check);
            await SmokeCommunityDriversAsync(Check);
            await SmokeCloudVoiceAsync(Check);
            await SmokeVoiceSlidersAsync(Check);
#if DEBUG
            await SmokeLinuxUpdateRaceAsync(Check);
            await SmokeLinuxSignedUpdateAsync(Check);
#endif
        }
        catch (Exception ex) { failures.Add(ex.ToString()); }
        finally
        {
            // Closing the window performs asynchronous profile/VR/WebKit cleanup. Register a
            // fail-closed lifetime result first, and promote it only after the report write
            // completes successfully.
            var exitCode = 1;
            if (Application.Current?.ApplicationLifetime is IControlledApplicationLifetime lifetime)
                lifetime.Exit += (_, e) => e.ApplicationExitCode = exitCode;
            try
            {
                // Test passwords and keys are deliberately absent from the report and export.
                _username.Text = ""; _password.Text = ""; _aiKey.Text = ""; _aiDirty = false;
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destination))!);
                await SmokeIsolation.WriteNewTextAsync(destination, JsonSerializer.Serialize(new
                {
                    Success = failures.Count == 0, Checks = checks, Failures = failures,
                    Backend = "Avalonia", Platform = Environment.OSVersion.ToString(),
                    ActualPlatformHandleDescriptor = TryGetPlatformHandle()?.HandleDescriptor,
                    ActualWindowingImplementation = ((TopLevel)this).PlatformImpl?.GetType().FullName,
                    WindowWidth = Bounds.Width, WindowHeight = Bounds.Height,
                    InitialWindowFitComplete = _initialWindowFitComplete,
                    Screens = Screens.All.Select(s => new { s.Bounds, s.WorkingArea, s.Scaling, s.IsPrimary }).ToArray(),
                    VrTransport = "Fake transport; actual Avalonia rendering and routed input", VrCompositorTested = false,
                    NetworkDisabled = _host.OfflineMode, _host.DataRoot, ArtifactDirectory = Path.Combine(Program.SmokeRoot!, "screenshots"), Routes = _pages.Keys,
                    Frames = _host.RecordedFrames, Sessions = _host.GetSessions().Count
                }, new JsonSerializerOptions { WriteIndented = true }));
                if (failures.Count == 0) exitCode = 0;
            }
            catch (Exception error)
            {
                // Do not expose a path or other report data in an error log.
                Console.Error.WriteLine($"Smoke report could not be written ({error.GetType().Name}).");
            }
            finally { Close(); }
        }
    }
    private static Control? FindNamed(Control parent, string name)
    {
        if (parent.Name == name) return parent;
        foreach (var child in Avalonia.LogicalTree.LogicalExtensions.GetLogicalChildren(parent).OfType<Control>())
            if (FindNamed(child, name) is { } found) return found;
        return null;
    }
}
