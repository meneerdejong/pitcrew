using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private readonly ContentControl _dashboardBody = new(), _settingsBody = new(), _paintBoothPageBody = new() { IsVisible = false };
    private readonly Border _dashboardDrawer = new(), _settingsDrawer = new();
    private readonly Grid _shellRows = new();
    private Button _dashboardToggle = null!, _settingsToggle = null!;
    private bool _dashboardExpanded, _settingsExpanded;
    private string _dashboardRoute = "dashboard", _settingsRoute = "settings";
    private int _drawerState;
    private double _settingsFitHeight;
    private bool _settingsUserSized;
    private double HudHeight => 140 + (_brakeMeterRow ? BrakeMeterRow : 0);
    private static bool SettingsRoute(string route) => route is "settings" or "account" or "coach-control" or "coaches" or "ai" or "sound" or "voice" or "vr";

    private void BuildDesktopShell()
    {
        FontSize = 11;
        Title = "PitCrew"; Width = 1060; Height = HudHeight; MinWidth = 900; MinHeight = HudHeight;
        WindowDecorations = Avalonia.Controls.WindowDecorations.None;
        Background = Brushes.Transparent;
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        _shellRows.RowDefinitions = new RowDefinitions("0,Auto,0");
        _shellRows.AttachedToVisualTree += (_, args) => _vrPointer.Attach(args);
        _dashboardDrawer.Child = _dashboardScale;
        _settingsDrawer.Child = _settingsScale;
        _dashboardScale.Child = Drawer(_dashboardBody,
            ("dashboard", "x.overview"), ("jack", "ui.coach.jack_name"), ("engineering", "ui.coach.carlo_name"),
            ("fred", "x.fred_ed"),
            ("community", "x.community"), ("paintbooth", "x.paintbooth"), ("leaderboard", "x.leaderboard"), ("championship", "x.championship"), ("betting", "x.betting"), ("quiz", "x.quiz"));
        _settingsScale.Child = Drawer(_settingsBody,
            ("settings", "ui.settings.general"), ("account", "x.account_sync"), ("coach-control", "ui.settings.coaches"), ("coaches", "ui.settings.voices_texts"),
            ("sound", "x.sound"), ("ai", "x.ai"), ("voice", "x.voice"), ("vr", "x.vr_overlay"));
        _shellRows.Children.Add(_dashboardDrawer);
        var hud = BuildCompactHud(); Grid.SetRow(hud, 1); _shellRows.Children.Add(hud);
        Grid.SetRow(_settingsDrawer, 2); _shellRows.Children.Add(_settingsDrawer);
        _dashboardDrawer.Background = _settingsDrawer.Background = new SolidColorBrush(Color.Parse("#f0101014"));
        _dashboardDrawer.CornerRadius = new CornerRadius(12, 12, 0, 0);
        _settingsDrawer.CornerRadius = new CornerRadius(0, 0, 12, 12);
        _dashboardDrawer.BorderBrush = _settingsDrawer.BorderBrush = new SolidColorBrush(Color.Parse("#40ffffff"));
        _dashboardDrawer.BorderThickness = new Thickness(1, 1, 1, 0);
        _settingsDrawer.BorderThickness = new Thickness(1, 0, 1, 1);
        Content = _shellRows;
        PropertyChanged += (_, e) => { if (e.Property == WindowStateProperty) _paintBoothDemo?.SyncVisibility(); };
        // Keep native resizing available on the frameless HUD. Buttons and text edits do not initiate a move.
        AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            var p = e.GetPosition(this);
            WindowEdge? edge = p.X < 5 ? (p.Y < 5 ? WindowEdge.NorthWest : p.Y > Bounds.Height - 5 ? WindowEdge.SouthWest : WindowEdge.West)
                : p.X > Bounds.Width - 5 ? (p.Y < 5 ? WindowEdge.NorthEast : p.Y > Bounds.Height - 5 ? WindowEdge.SouthEast : WindowEdge.East)
                : p.Y < 5 ? WindowEdge.North : p.Y > Bounds.Height - 5 ? WindowEdge.South : null;
            if (edge.HasValue) { BeginResizeDrag(edge.Value, e); e.Handled = true; }
        }, RoutingStrategies.Tunnel);
    }

    private Control Drawer(ContentControl body, params (string Route, string Key)[] tabs)
    {
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), Margin = new Thickness(0) };
        var row = new WrapPanel { Orientation = Orientation.Horizontal, Background = new SolidColorBrush(Color.Parse("#18ffffff")) };
        foreach (var (route, key) in tabs)
        {
            var tab = Button(key, () => Navigate(route));
            if (route is "jack" or "engineering" && tab.Content is TextBlock coachCaption)
            {
                var icon = route == "jack" ? "🏎 " : "🔧 ";
                void CoachCaption() => coachCaption.Text = icon + UiLabel(key);
                _translations.Add(CoachCaption); CoachCaption();
            }
            tab.Name = "nav_" + route; tab.FontSize = 11; tab.Padding = new Thickness(12, 8);
            tab.BorderThickness = new Thickness(0); tab.CornerRadius = new CornerRadius(0);
            row.Children.Add(tab); _navigation[route] = tab;
        }
        grid.Children.Add(row);
        var bodyRow = 1;
        if (ReferenceEquals(body, _dashboardBody))
        {
            grid.RowDefinitions = new RowDefinitions("Auto,Auto,*");
            var selection = DashboardSelectionBar(); Grid.SetRow(selection, 1); grid.Children.Add(selection); bodyRow = 2;
        }
        if (ReferenceEquals(body, _dashboardBody))
        {
            // Native WebKit loses the current canvas when detached from the visual tree. Keep
            // PaintBooth attached while another dashboard page is shown, just as its own hide/show does.
            var pages = new Grid(); pages.Children.Add(body); pages.Children.Add(_paintBoothPageBody);
            Grid.SetRow(pages, bodyRow); grid.Children.Add(pages);
        }
        else { Grid.SetRow(body, bodyRow); grid.Children.Add(body); }
        body.Margin = new Thickness(0);
        return grid;
    }

    private void SelectShellPage(string route)
    {
        if (!_pages.TryGetValue(route, out var page)) return;
        if (SettingsRoute(route)) { _settingsRoute = route; _settingsBody.Content = page; }
        else
        {
            _dashboardRoute = route;
            var paintBooth = route == "paintbooth";
            if (paintBooth) _paintBoothPageBody.Content = page;
            else _dashboardBody.Content = page;
            _paintBoothPageBody.IsVisible = paintBooth;
            _dashboardBody.IsVisible = !paintBooth;
            _paintBoothDemo?.SyncVisibility();
            // Unlike a detached page, a retained hidden page does not raise DetachedFromVisualTree.
            if (_vrKeyboardField != null && !_vrKeyboardField.IsEffectivelyVisible) ClearVrKeyboardBinding();
        }
        _dashboardSelectionBar.IsVisible = _dashboardRoute is "dashboard" or "jack" or "sessions" or "engineering" or "fred";
        foreach (var (id, button) in _navigation)
        {
            var selected = id == (SettingsRoute(id) ? _settingsRoute : _dashboardRoute);
            button.Background = selected ? new SolidColorBrush(Color.Parse("#30e63946")) : Brushes.Transparent;
            button.Foreground = selected ? Brushes.White : new SolidColorBrush(Color.Parse("#80ffffff"));
            button.FontWeight = selected ? FontWeight.SemiBold : FontWeight.Normal;
        }
    }

    private async void ToggleDrawer(bool settings)
    {
        if (settings) _settingsExpanded = !_settingsExpanded;
        else _dashboardExpanded = !_dashboardExpanded;
        // Closing immediately after typing still saves the edit to its original profile.
        if ((settings && !_settingsExpanded) || (!settings && !_dashboardExpanded))
            await Guarded(_ => FlushEditsAsync());
        InvalidateVrLayout();
        UpdateDrawerLayout();
    }

    private void UpdateDrawerLayout(bool resize = true)
    {
        _dashboardDrawer.IsVisible = _dashboardExpanded;
        _settingsDrawer.IsVisible = _settingsExpanded;
        _paintBoothDemo?.SyncVisibility();
        _shellRows.RowDefinitions[0].Height = _dashboardExpanded ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        _shellRows.RowDefinitions[1].Height = GridLength.Auto;
        _shellRows.RowDefinitions[2].Height = _settingsExpanded ? GridLength.Auto : new GridLength(0);
        var railOpen = new SolidColorBrush(Color.Parse("#30e63946"));
        var railClosed = new SolidColorBrush(Color.Parse("#80ffffff"));
        _dashboardToggle.Background = _dashboardExpanded ? railOpen : Brushes.Transparent;
        _settingsToggle.Background = _settingsExpanded ? railOpen : Brushes.Transparent;
        _dashboardToggle.Foreground = _dashboardExpanded ? Brushes.White : railClosed;
        _settingsToggle.Foreground = _settingsExpanded ? Brushes.White : railClosed;
        _textChatVisibilityChanged?.Invoke();
        _galleryVisibilityChanged?.Invoke();
        _bettingVisibilityChanged?.Invoke();
        if (!resize) return;
        var state = (_dashboardExpanded ? 1 : 0) | (_settingsExpanded ? 2 : 0);
        var changed = state != _drawerState;
        _drawerState = state;
        if (changed) { _settingsFitHeight = 0; _settingsUserSized = false; }
        var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary ?? Screens.All.FirstOrDefault();
        var cap = screen == null ? 1080 : Math.Max(HudHeight, screen.WorkingArea.Height / screen.Scaling);
        MinHeight = HudHeight;
        if (_settingsExpanded)
        {
            // Match Windows: measure the selected shelf, preserve manual resizing, and reserve
            // at least 250 DIP for the dashboard when both drawers are open.
            _settingsDrawer.MaxHeight = double.PositiveInfinity;
            _settingsDrawer.InvalidateMeasure();
            _settingsDrawer.Measure(new Size(Math.Max(Width, MinWidth), double.PositiveInfinity));
            var wants = Math.Max(350, Math.Ceiling(_settingsDrawer.DesiredSize.Height));
            var room = Math.Max(350, cap - HudHeight - (_dashboardExpanded ? 250 : 0));
            _settingsDrawer.MaxHeight = Math.Min(wants, room);
            var target = Math.Min(HudHeight + (_dashboardExpanded ? 700 : 0) + Math.Min(wants, room), Math.Max(cap, 490));
            if (_settingsFitHeight > 0 && Math.Abs(Height - _settingsFitHeight) > 1.5) _settingsUserSized = true;
            if (!_settingsUserSized || target > Height + .5) Height = target;
            _settingsFitHeight = Height;
        }
        else if (changed) Height = _dashboardExpanded ? Math.Min(840, cap) : HudHeight;
        // X11 can preserve the HUD's screen position. Wayland deliberately owns window positioning.
        if (screen != null && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY"))
            && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
        {
            var maxY = screen.WorkingArea.Bottom - (int)(Height * screen.Scaling);
            Position = new PixelPoint(Position.X, Math.Max(screen.WorkingArea.Y, Math.Min(Position.Y, maxY)));
        }
    }

    private Button ShellButton(string glyph, string key, Action action, string name)
    {
        var button = Button(key, action); button.Name = name;
        button.Content = new Views.HudIcon(glyph) { Width = 16, Height = 16, HorizontalAlignment = HorizontalAlignment.Center };
        button.Padding = new Thickness(7, 3); button.MinWidth = 30; button.MinHeight = 26;
        button.Background = Brushes.Transparent; button.BorderThickness = new Thickness(0);
        Avalonia.Automation.AutomationProperties.SetName(button, UiLabel(key));
        _translations.Add(() => Avalonia.Automation.AutomationProperties.SetName(button, UiLabel(key)));
        return button;
    }

    private Control BuildCompactHud()
    {
        return BuildHudInstruments();
    }
}
