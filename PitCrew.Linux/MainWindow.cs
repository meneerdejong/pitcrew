using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Desktop;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

/// <summary>Native desktop views. Telemetry only updates the HUD; editable views live for the profile's lifetime.</summary>
public sealed partial class MainWindow : Window
{
    private readonly LinuxDesktopHost _host;
    private readonly DesktopGameIntegrations _integrations = new();
    private readonly Dictionary<string, Control> _pages = new();
    private readonly Dictionary<string, Button> _navigation = new();
    private readonly List<Action> _translations = new();
    private readonly List<Action> _profileRefresh = new();
    private ContentControl _body => SettingsRoute(_route) ? _settingsBody : _route == "paintbooth" ? _paintBoothPageBody : _dashboardBody;
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Foreground = Brushes.LightGray };
    private readonly TextBlock _identity = new();
    private bool _pendingNoticeShown;
    private string _readyCaption = "";
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _diagnosticGate = new();
    private CancellationToken _profile;
    private bool _refreshing, _closing, _closeCompleted, _shutdownStarted;
    private readonly List<Func<CancellationToken, Task>> _editFlushers = new();
    private bool CanEdit => !_refreshing && !_closing && _profile == _host.ProfileToken && !_profile.IsCancellationRequested;
    private string _route = "dashboard";
    private MiniHudWindow? _mini;
    internal static readonly IBrush Navy = new SolidColorBrush(Color.Parse("#101014"));
    private static readonly IBrush Card = new SolidColorBrush(Color.Parse("#1d1d24"));
    internal static readonly IBrush Red = new SolidColorBrush(Color.Parse("#e63946"));

    public MainWindow(LinuxDesktopHost host)
    {
        _host = host;
        _profile = host.ProfileToken;
        _vrPreferences = host.OfflineMode
            ? VrSettings.LoadFromDirectory(Path.Combine(host.DataRoot, "machine-fixture")) : VrSettings.Load(null);
#if DEBUG
        if (Program.HudDemoRoot != null) _vrPreferences.Enabled = false;
#endif
        _vrPointer = new VrPointerBridge(this);
        InitializeVr();
        BuildDesktopShell();
        _pages["dashboard"] = DashboardPage();
        _pages["sessions"] = SessionsPage();
        _pages["jack"] = _pages["sessions"];
        _pages["fred"] = CoachReportPage("Fred");
        _pages["coaches"] = CoachesPage();
        _pages["coach-control"] = WindowsCoachControlsPage();
        _pages["account"] = AccountPage();
        _pages["ai"] = AiPage();
        _pages["sound"] = SoundPage();
        _pages["voice"] = VoicePage();
        _pages["settings"] = SettingsPage();
        _pages["community"] = TextChatPage(CommunityPage());
        StartSocialNotifications();
        _pages["leaderboard"] = LeaderboardPage();
        _pages["quiz"] = QuizPage();
        _pages["paintbooth"] = PaintBoothPage();
        _pages["betting"] = BettingPage();
        _pages["championship"] = ChampionshipPage();
        _pages["engineering"] = EngineeringPage();
        _pages["vr"] = VrPage();
        KeyDown += (_, e) => LinuxKeyboardInput.ReportKey(e.Key.ToString(), true);
        KeyUp += (_, e) => LinuxKeyboardInput.ReportKey(e.Key.ToString(), false);
        LostFocus += (_, _) => LinuxKeyboardInput.ReleaseAll();
        Deactivated += (_, _) => LinuxKeyboardInput.ReleaseAll();
        _host.Changed += HostChanged;
        _host.ServerCoachTextsChanged += HostServerCoachTextsChanged;
        _host.FrameAvailable += HostFrame;
        _host.CoachMessage += HostCoach;
        _host.Diagnostic += HostDiagnostic;
        LocalizationService.Instance.LanguageChanged += LanguageChanged;
        Closing += OnClosing;
        _instance = this;
        Opened += async (_, _) =>
        {
            FitInitialWindowToWorkArea();
            if (_host.OfflineMode) UpdatePreferences(s => s.VoicesEnabled = false);
            try
            {
#if DEBUG
                if (_hudDemoTimer == null)
#endif
                { await _host.StartAsync(_lifetime.Token); RefreshProfile(); RefreshSessions(); StartServerAiSync(); _startLinuxUpdateCheck?.Invoke(); }
            }
            catch (Exception ex) { SetStatus(L.Get("ui.linux.startup_failed", ex.Message)); }
#if DEBUG
            if (_hudDemoTimer == null)
#endif
                _vrTimer.Start();
            if (Program.Option("--smoke-test") is { } path) await RunSmokeAsync(path);
            else
            {
#if DEBUG
                if (_hudDemoTimer == null)
#endif
                    Dispatcher.UIThread.Post(() => _ = PromptPendingCrashAsync(), DispatcherPriority.ApplicationIdle);
            }
        };
        RefreshProfile(); Translate(); SelectShellPage("dashboard"); SelectShellPage("settings");
        _route = "dashboard"; UpdateDrawerLayout(resize: false); Ready();
    }

    private void HostChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (_closing) return;
        if (_profile != _host.ProfileToken) { _profile = _host.ProfileToken; RefreshProfile(); RefreshSessions(); }
        RefreshReadersWhenIdle();
        _soundWarning.IsVisible = Services.AudioDevices.SoundStalled;
        RefreshIdentity(); RefreshVoiceState(); RefreshRadioStatus(); RefreshSyncProgress(); UpdateHud(_host.Frame); _vrDashboardDirty = true;
        _experimentCardRefresh?.Invoke();
        if (_route == "championship") RefreshChampionship();
        if (_host.Championship.HasPendingResult) { SetStatus(_host.Championship.Status); _pendingNoticeShown = true; }
        else if (_pendingNoticeShown) { SetStatus(_host.Championship.Status); _pendingNoticeShown = false; }
    });
    private void HostFrame(TelemetryData frame)
    {
        var token = _host.ProfileToken;
        Dispatcher.UIThread.Post(() =>
        {
            if (Current(token) && _profile == token)
            { _host.UseProfile(token, h => UpdateHud(h.Frame)); _vrDashboardDirty = true; } // A notification may outlive its original frame/profile.
        });
    }
    private void HostCoach(DesktopCoachLine line)
    { var token = _host.ProfileToken; Dispatcher.UIThread.Post(() => { if (Current(token)) { AddCoachLine(line); _vrCoachLine = line.Coach + ": " + line.Text; _vrDashboardDirty = true; } }); }
    private void HostServerCoachTextsChanged() => Dispatcher.UIThread.Post(() => { if (!_closing) _coachTextRefresh?.Invoke(); });
    private void HostDiagnostic(string message)
    {
        var token = _host.ProfileToken; var folder = _host.ProfileDirectory;
        // Diagnostics can originate on the audio thread while the host is stopping it: never acquire the host lock here.
        if (!Current(token) || token != _host.ProfileToken) return;
        try { lock (_diagnosticGate) File.AppendAllText(Path.Combine(folder, "desktop-diagnostics.log"), DateTime.UtcNow.ToString("O") + " " + message + Environment.NewLine); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { System.Diagnostics.Debug.WriteLine(error.Message); }
    }
    private void LanguageChanged(string _) => Dispatcher.UIThread.Post(() => { if (!_closing) Translate(); });

    private void RefreshProfile()
    {
        _profile = _host.ProfileToken;
        _pendingNoticeShown = false; Ready();
        _refreshing = true;
        try { foreach (var update in _profileRefresh) update(); Topmost = _host.Settings.AlwaysOnTop; BindVoice(); }
        finally { _refreshing = false; }
        RefreshIdentity(); RefreshVoiceState(); RefreshCoachFeed();
        BindVrProfile();
    }
    private void RefreshIdentity() => _identity.Text = _host.Api.IsLoggedIn
        ? L.Get("ui.account.logged_in_as", _host.Api.Username ?? "") : L.Get("ui.dashboard.local");
    private void Translate()
    {
        var wasReady = _latestStatus == _readyCaption;
        foreach (var update in _translations) update();
        RefreshIdentity(); RefreshSessionLabels(); RefreshVoiceState(); UpdateHud(_host.Frame);
        if (wasReady) Ready();
        InvalidateVrLayout();
    }
    private void Navigate(string route)
    {
        if (!_pages.TryGetValue(route, out var page)) return;
        if (_miniHudMode) ToggleMiniHud();
        if (_route != route) InvalidateVrLayout();
        _route = route;
        SelectShellPage(route);
        if (SettingsRoute(route)) _settingsExpanded = true;
        else _dashboardExpanded = true;
        UpdateDrawerLayout();
        if (!SettingsRoute(route)) RefreshDashboardSelection();
        if (route is "sessions" or "jack") RefreshSessions();
        if (route == "jack") SelectInitialAnalysisSession();
        if (route == "dashboard") RefreshOverview();
        if (route == "fred") _refreshCoachReports["Fred"]();
        if (route == "community") _textChatOpen?.Invoke();
        if (route == "leaderboard") _leaderboardOpen?.Invoke();
        if (route == "quiz") _quizOpen?.Invoke();
        if (route == "paintbooth") OpenPaintBoothDemo();
        if (route == "betting") _bettingOpen?.Invoke();
        if (route == "championship") { RefreshChampionship(); _champTreeLoad?.Invoke(); _acAiRefresh?.Invoke(); }
        if (route == "engineering") { UpdateEngineeringHud(); _ = Guarded(LoadWindowsCarloSessionAsync); }
    }
    private void SetStatus(string message) { _latestStatus = message; AppendHudMessage(message); }
    private void Ready() { _readyCaption = L.Get("ui.linux.ready"); SetStatus(_readyCaption); }
    private async Task Guarded(Func<CancellationToken, Task> action, Button? button = null)
    {
        var token = _profile;
        if (button != null) button.IsEnabled = false;
        try { token.ThrowIfCancellationRequested(); await action(token); }
        catch (OperationCanceledException) { }
        catch (Exception error) { if (!token.IsCancellationRequested && !_closing) SetStatus(error.Message); }
        finally { if (button != null && !_closing) button.IsEnabled = true; }
    }
    private bool Current(CancellationToken token) => !token.IsCancellationRequested && !_closing;
    private void UpdatePreferences(Action<LinuxDesktopSettings> change) => TryAction(() => _host.UpdateSettings(_profile, change));
    private void TryAction(Action action)
    { try { action(); } catch (OperationCanceledException) { } catch (Exception error) { if (!_closing) SetStatus(error.Message); } }

    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_closeCompleted) return;
        e.Cancel = true;
        if (_shutdownStarted) return;
        _shutdownStarted = true; IsEnabled = false;
        var editProfile = _profile;
        // Mark closing before waiting, so no new update publication can start. Wait asynchronously
        // for a move that already acquired the gate, and cancel update-only operations outside it.
        var publicationDrained = _linuxUpdatePublicationGate.BeginCloseAsync();
        foreach (var scope in _linuxUpdateScopes.ToArray()) scope.Cancel();
        await publicationDrained;
        try
        {
            await FlushEditsAsync();
        }
        catch (OperationCanceledException) when (editProfile.IsCancellationRequested) { }
        catch (Exception error)
        { _linuxUpdatePublicationGate.ResumeAfterFailedClose(); SetStatus(error.Message); _shutdownStarted = false; IsEnabled = true; return; }
        _closing = true; _lifetime.Cancel(); LinuxKeyboardInput.ReleaseAll();
        _trackLimitsWindow?.Close();
        _host.Changed -= HostChanged; _host.ServerCoachTextsChanged -= HostServerCoachTextsChanged; _host.FrameAvailable -= HostFrame; _host.CoachMessage -= HostCoach;
        _host.Diagnostic -= HostDiagnostic; LocalizationService.Instance.LanguageChanged -= LanguageChanged;
        UnbindVoice(); _mini?.Close(); _integrations.Dispose();
        try { await ShutdownVrAsync(); } catch (Exception error) { System.Diagnostics.Debug.WriteLine("VR shutdown: " + error.GetType().Name); }
        try { await ClosePaintBoothDemoAsync(); } catch { }
        try { await _host.DisposeAsync(); } catch { }
        _lifetime.Dispose(); _closeCompleted = true; Close();
    }
    private async Task FlushEditsAsync()
    {
        await SaveAiFormAsync();
        foreach (var flush in _editFlushers) await flush(_profile);
    }

    private TextBlock Label(string key, double size = 12)
    {
        var label = new TextBlock { FontSize = size, TextWrapping = TextWrapping.Wrap };
        _translations.Add(() => label.Text = UiLabel(key)); label.Text = UiLabel(key); return label;
    }
    private Button Button(string key, Action action)
    {
        var button = new Button { Padding = new Thickness(10, 5) };
        var caption = new TextBlock { Text = UiLabel(key), TextWrapping = TextWrapping.Wrap };
        button.Content = caption;
        _translations.Add(() => { caption.Text = UiLabel(key); ToolTip.SetTip(button, caption.Text); });
        button.Click += (_, _) =>
        {
            if (_closing) return;
            if (_profile != _host.ProfileToken || _profile.IsCancellationRequested) { RefreshProfile(); return; }
            TryAction(action);
        }; return button;
    }
    private Button AsyncButton(string key, Func<CancellationToken, Task> action)
    {
        Button? button = null; button = Button(key, () => _ = Guarded(action, button)); return button;
    }
    private CheckBox Check(string key, Func<bool> get, Action<bool> set)
    {
        var box = new CheckBox();
        _translations.Add(() => box.Content = UiLabel(key)); box.Content = UiLabel(key);
        _profileRefresh.Add(() => box.IsChecked = get());
        box.IsCheckedChanged += (_, _) => { if (CanEdit) TryAction(() => set(box.IsChecked == true)); }; return box;
    }
    private static StackPanel Stack(params Control[] children)
    { var panel = new StackPanel { Spacing = 8 }; foreach (var child in children) panel.Children.Add(child); return panel; }
    private static WrapPanel Row(params Control[] children)
    { var row = new WrapPanel { Orientation = Orientation.Horizontal }; foreach (var child in children) { child.Margin = new Thickness(0, 0, 10, 7); row.Children.Add(child); } return row; }
    private static Control Scroll(Control child) => new ScrollViewer { Content = child, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
    private Control Section(string key, params Control[] children)
    {
        var heading = Label(key, 11); heading.Foreground = Red; heading.FontWeight = FontWeight.Bold;
        var stack = Stack(heading); foreach (var child in children) stack.Children.Add(child);
        return new Border { Background = Brushes.Transparent, BorderBrush = new SolidColorBrush(Color.Parse("#25ffffff")),
            BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(12), Margin = new Thickness(0, 0, 0, 8), Child = stack };
    }
    private static TextBox InputBox(bool password = false, bool multiline = false) => new()
    { PasswordChar = password ? '●' : '\0', AcceptsReturn = multiline, TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
        MinWidth = 210, MinHeight = multiline ? 100 : 28 };
    private sealed record Choice(string Id, Func<string> Caption) { public override string ToString() => Caption(); }
    private ComboBox Choices(IEnumerable<Choice> choices, Action<string> changed)
    {
        var box = new ComboBox { MinWidth = 220, ItemsSource = choices.ToArray() };
        box.SelectionChanged += (_, _) => { if (CanEdit && box.SelectedItem is Choice c) TryAction(() => changed(c.Id)); };
        // Native templates obtain ToString again after ItemsSource is refreshed; retain selection without firing autosave.
        _translations.Add(() => { bool old = _refreshing; _refreshing = true; var selected = box.SelectedIndex; var source = box.ItemsSource; box.ItemsSource = null; box.ItemsSource = source; box.SelectedIndex = selected; _refreshing = old; });
        return box;
    }
    private static void Select(ComboBox box, string id) => box.SelectedItem = box.Items.OfType<Choice>().FirstOrDefault(c => c.Id == id);
    private static string LapTime(double value) => value > 0 && double.IsFinite(value)
        ? TimeSpan.FromSeconds(value).ToString(@"m\:ss\.fff", L.Culture) : "—";
    // Existing shared labels carry decorative emoji designed for Segoe UI. Keep native labels legible on
    // Linux systems without an emoji font; API/user values never pass through this dictionary-only helper.
    internal static string UiLabel(string key) => string.Concat(L.Get(key).EnumerateRunes()
        .Where(r => r.Value is not (>= 0x1f000 and <= 0x1ffff) and not (>= 0x2600 and <= 0x27ff) and not 0xfe0f and not 0xfe0e and not 0x200d)
        .Select(r => r.ToString())).Trim();
}
