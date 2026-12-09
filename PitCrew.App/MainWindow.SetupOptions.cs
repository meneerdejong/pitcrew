using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using PitCrewSharp.Core.Setup;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.App;

/// <summary>
/// The setup options at the bottom of Carlo's tab (SetupOptions): per setting of this game a tick (the car has it), the
/// lowest and the highest step typed in, and between them where the setting is now when the game says. Every change saves
/// itself and is in Carlo's picture of the car from the next frame (CoachingEngine.SetSetupOption). Replaces the community
/// dialog, and then the slider, of 22 November 2026: the owner wanted the garage's real limits.
/// </summary>
public partial class MainWindow
{
    private DispatcherTimer? _setupOptionsTimer;
    private CarSetupProfile? _setupOptionsProfile;
    private string _setupOptionsKey = "";
    private List<string> _setupOptionsShown = new();
    private readonly Dictionary<SetupOptionRow, (bool Available, string Low, string High)> _setupOptionsPending = new();
    private DispatcherTimer? _setupOptionsSave;

    private void InitSetupOptions()
    {
        _setupOptionsTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        _setupOptionsTimer.Tick += (_, _) => RefreshSetupOptions();
        _setupOptionsTimer.Start();
        _setupOptionsSave = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(800) };
        _setupOptionsSave.Tick += (_, _) => FlushSetupOptions();
        RefreshSetupOptions(force: true);
    }

    /// <summary>What a drawn line depends on: whether the car has it and where it is now.</summary>
    private static List<string> Shown(IReadOnlyList<SetupOptionState> states) =>
        states.Select(s => $"{s.Available}|{s.Current}").ToList();

    /// <summary>
    /// Draws the lines again when the car changed, or when what Carlo knows of it changed (the setup screen was read): not
    /// while the driver types in one of them.
    /// </summary>
    private void RefreshSetupOptions(bool force = false)
    {
        var car = _coachingEngine.Engineer?.Car;
        if (!force && ReferenceEquals(car, _setupOptionsProfile)) return;
        if (!force && CarloSetupOptionsPanel.IsKeyboardFocusWithin) return;
        _setupOptionsProfile = car;
        string game = string.IsNullOrEmpty(_carloGame) ? _memoryReader?.GameName ?? "" : _carloGame;

        if (car == null || string.IsNullOrWhiteSpace(car.Car))
        {
            _setupOptionsKey = "";
            CarloSetupOptionsPanel.Children.Clear();
            CarloSetupOptionsCar.Text = L.Get("ui.setup.options.no_car");
            return;
        }

        IReadOnlyList<SetupOptionState> states;
        try { states = SetupOptions.Read(car, game, CoachingEngine.CarloOverridesPath); }
        catch (Exception ex) { LogAction("SetupOptionsError", ex.Message); return; }

        string key = $"{game}|{car.Car}|{car.CarClass}";
        var shown = Shown(states);
        if (!force && key == _setupOptionsKey && shown.SequenceEqual(_setupOptionsShown)) return;
        _setupOptionsKey = key;
        _setupOptionsShown = shown;
        CarloSetupOptionsCar.Text = L.Get("ui.setup.options.car", car.Car, GameLabelFor(_currentGameType));
        SetupOptionsView.Draw(CarloSetupOptionsPanel, states, Queue);
    }

    /// <summary>Typing is saved after a short pause; a tick at once.</summary>
    private void Queue(SetupOptionRow row, bool available, string low, string high, bool now)
    {
        _setupOptionsPending[row] = (available, low, high);
        _setupOptionsSave?.Stop();
        if (now) FlushSetupOptions();
        else _setupOptionsSave?.Start();
    }

    private void FlushSetupOptions()
    {
        _setupOptionsSave?.Stop();
        foreach (var (row, (available, low, high)) in _setupOptionsPending.ToList())
        {
            try
            {
                if (_coachingEngine.SetSetupOption(row, available, low, high))
                    LogAction("SetupOption", $"{row.Param}/{row.Axle} {(available ? "adjustable" : "fixed")} {low}..{high}");
            }
            catch (Exception ex) { LogAction("SetupOptionError", ex.Message); }
        }
        _setupOptionsPending.Clear();
    }
}

/// <summary>
/// The lines of the setup options (a tick, two boxes and the current value each), for Carlo's tab and tools/layout-test, on
/// tabs as the game's garage has its pages (22 November 2026: one list of 60 lines was too long to find a setting in), with
/// a small heading per part of a page. Every page's lines are made at once and a tab only shows its own, so what was typed
/// on one page is still there after looking at another.
/// </summary>
public static class SetupOptionsView
{
    /// <summary>The page last looked at, per set of pages (a game): it stays when the lines are drawn again.</summary>
    private static readonly Dictionary<string, string> ShownPage = new();

    private static readonly GridLength LabelWidth = new(1, GridUnitType.Star);
    private static readonly GridLength BoxWidth = new(64);
    private static readonly GridLength NowWidth = new(84);

    private static Grid Line()
    {
        var g = new Grid { Margin = new Thickness(0, 1, 0, 1) };
        foreach (var w in new[] { LabelWidth, BoxWidth, NowWidth, BoxWidth })
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = w });
        return g;
    }

    public static void Draw(StackPanel panel, IReadOnlyList<SetupOptionState> states, Action<SetupOptionRow, bool, string, string, bool> changed)
    {
        panel.Children.Clear();
        var dim = new SolidColorBrush(Color.FromArgb(0x90, 0xFF, 0xFF, 0xFF));
        var pages = SetupOptions.Pages(states.Select(s => s.Row));
        string pagesKey = string.Join("|", pages);
        string page = ShownPage.TryGetValue(pagesKey, out var p) && pages.Contains(p) ? p : pages.FirstOrDefault() ?? "";
        var onPage = new List<(string Page, UIElement Element)>();
        var tabs = new List<(string Page, Border Tab, TextBlock Text)>();
        void Show(string shown)
        {
            ShownPage[pagesKey] = shown;
            foreach (var (pg, el) in onPage) el.Visibility = pg == shown ? Visibility.Visible : Visibility.Collapsed;
            foreach (var (pg, tab, text) in tabs)
            {
                bool on = pg == shown;
                tab.Background = new SolidColorBrush(on ? Color.FromRgb(0xE6, 0x39, 0x46) : Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF));
                text.Foreground = on ? Brushes.White : dim;
            }
        }
        if (pages.Count > 1)
        {
            var bar = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) };
            foreach (var pg in pages)
            {
                var text = new TextBlock { Text = L.Get(pg), FontSize = 11, FontWeight = FontWeights.SemiBold };
                var tab = new Border
                {
                    Child = text, CornerRadius = new CornerRadius(3), Padding = new Thickness(8, 3, 8, 3),
                    Margin = new Thickness(0, 0, 4, 2), Cursor = Cursors.Hand, Focusable = true,
                };
                System.Windows.Automation.AutomationProperties.SetName(tab, L.Get(pg));
                string target = pg;
                tab.MouseLeftButtonUp += (_, _) => Show(target);
                tab.KeyUp += (_, e) => { if (e.Key is Key.Enter or Key.Space) Show(target); };
                tabs.Add((pg, tab, text));
                bar.Children.Add(tab);
            }
            panel.Children.Add(bar);
        }

        var head = Line();
        void Head(string key, int column)
        {
            var t = new TextBlock { Text = L.Get(key), FontSize = 9, Foreground = dim, HorizontalAlignment = HorizontalAlignment.Center };
            Grid.SetColumn(t, column);
            head.Children.Add(t);
        }
        Head("ui.setup.options.lowest", 1);
        Head("ui.setup.options.now", 2);
        Head("ui.setup.options.highest", 3);
        panel.Children.Add(head);

        string lastSection = "", lastPage = "";
        foreach (var state in states)
        {
            var row = state.Row;
            if (row.Page != lastPage) { lastPage = row.Page; lastSection = ""; }
            if (row.Section != lastSection)
            {
                lastSection = row.Section;
                if (row.Section.Length > 0)
                {
                    var heading = new TextBlock
                    {
                        Text = L.Get(row.Section).ToUpper(L.Culture), FontSize = 9, FontWeight = FontWeights.Bold,
                        Foreground = new SolidColorBrush(Color.FromRgb(0x4E, 0xCD, 0xC4)), Margin = new Thickness(0, 6, 0, 1),
                    };
                    onPage.Add((row.Page, heading));
                    panel.Children.Add(heading);
                }
            }
            var line = Line();
            var check = new CheckBox
            {
                Content = new TextBlock { Text = Label(row), FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = Brushes.White },
                IsChecked = state.Available, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center,
            };
            TextBox Box(string text, int column)
            {
                var box = new TextBox
                {
                    Text = text, FontSize = 11, Margin = new Thickness(3, 0, 3, 0), Padding = new Thickness(3, 1, 3, 1),
                    HorizontalContentAlignment = HorizontalAlignment.Center, IsEnabled = state.Available,
                    Background = new SolidColorBrush(Color.FromArgb(0x20, 0xFF, 0xFF, 0xFF)), Foreground = Brushes.White,
                    BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)), CaretBrush = Brushes.White,
                };
                System.Windows.Automation.AutomationProperties.SetName(box,
                    $"{Label(row)}: {L.Get(column == 1 ? "ui.setup.options.lowest" : "ui.setup.options.highest")}");
                Grid.SetColumn(box, column);
                return box;
            }
            var low = Box(state.Low, 1);
            var high = Box(state.High, 3);
            var now = new TextBlock
            {
                Text = state.Current ?? "—", FontSize = 11, Foreground = state.Current == null ? dim : Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            // Where the setting is on one of its ends, that end lights up: Carlo will not ask for a step past it.
            void Mark()
            {
                var limit = SetupOptions.LimitAt(state.Current, low.Text, high.Text);
                var lit = new SolidColorBrush(Color.FromRgb(0xE6, 0x39, 0x46));
                var plain = new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF));
                low.BorderBrush = limit == SetupLimit.AtMin ? lit : plain;
                high.BorderBrush = limit == SetupLimit.AtMax ? lit : plain;
            }
            Mark();
            Grid.SetColumn(now, 2);
            line.Children.Add(check);
            line.Children.Add(low);
            line.Children.Add(now);
            line.Children.Add(high);
            onPage.Add((row.Page, line));
            panel.Children.Add(line);

            check.Click += (_, _) =>
            {
                bool on = check.IsChecked == true;
                low.IsEnabled = high.IsEnabled = on;
                changed(row, on, low.Text, high.Text, true);
            };
            foreach (var box in new[] { low, high })
            {
                box.TextChanged += (_, _) => { Mark(); changed(row, check.IsChecked == true, low.Text, high.Text, false); };
                box.LostKeyboardFocus += (_, _) => changed(row, check.IsChecked == true, low.Text, high.Text, true);
            }
        }
        Show(page);
    }

    public static string Label(SetupOptionRow row)
    {
        var name = L.Get(row.LabelKey);
        if (name.Length > 0) name = char.ToUpper(name[0]) + name[1..];
        // On a page of one axle (RaceRoom's FRONT and REAR) the axle is in the tab already
        if (row.Page.EndsWith(".front") || row.Page.EndsWith(".rear")) return name;
        return row.Axle switch
        {
            Axle.Front => $"{name} · {L.Get("ui.setup.options.front")}",
            Axle.Rear => $"{name} · {L.Get("ui.setup.options.rear")}",
            _ => name,
        };
    }
}
