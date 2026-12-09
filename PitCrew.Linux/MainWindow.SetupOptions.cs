using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using PitCrewSharp.Core.Setup;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

/// <summary>
/// The setup options at the bottom of Carlo's tab, as on Windows (PitCrew.App/MainWindow.SetupOptions.cs): per setting of
/// this game a tick (the car has it), the lowest and highest step typed in, and where it is now when the game says; saved as
/// they change and in Carlo's picture of the car from the next frame.
/// </summary>
public sealed partial class MainWindow
{
    private readonly StackPanel _setupOptionsPanel = new() { Spacing = 2 };
    private DispatcherTimer? _setupOptionsTimer, _setupOptionsSave;
    private CarSetupProfile? _setupOptionsProfile;
    private string _setupOptionsKey = "";
    private List<string> _setupOptionsShown = new();
    private readonly Dictionary<SetupOptionRow, (bool Available, string Low, string High)> _setupOptionsPending = new();
    /// <summary>The page last looked at, per set of pages (a game), as on Windows (SetupOptionsView).</summary>
    private readonly Dictionary<string, string> _setupOptionsPage = new();

    private void InitSetupOptions()
    {
        _setupOptionsTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        _setupOptionsTimer.Tick += (_, _) => RefreshSetupOptions();
        _setupOptionsTimer.Start();
        _setupOptionsSave = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(800) };
        _setupOptionsSave.Tick += (_, _) => FlushSetupOptions();
        _translations.Add(() => RefreshSetupOptions(force: true));
        RefreshSetupOptions(force: true);
    }

    private void RefreshSetupOptions(bool force = false)
    {
        var car = _host.Engine?.Engineer?.Car;
        if (!force && ReferenceEquals(car, _setupOptionsProfile)) return;
        if (!force && _setupOptionsPanel.IsKeyboardFocusWithin) return;
        _setupOptionsProfile = car;
        var title = _carloLayout.Named.TryGetValue("CarloSetupOptionsCar", out var t) ? t as TextBlock : null;
        if (car == null || string.IsNullOrWhiteSpace(car.Car))
        {
            _setupOptionsKey = "";
            _setupOptionsPanel.Children.Clear();
            if (title != null) title.Text = L.Get("ui.setup.options.no_car");
            return;
        }
        string game = _host.CurrentGame ?? "";
        IReadOnlyList<SetupOptionState> states;
        try { states = SetupOptions.Read(car, game, CoachingEngine.CarloOverridesPath); }
        catch (Exception) { return; }
        string key = $"{game}|{car.Car}|{car.CarClass}";
        var shown = states.Select(s => $"{s.Available}|{s.Current}").ToList();
        if (!force && key == _setupOptionsKey && shown.SequenceEqual(_setupOptionsShown)) return;
        _setupOptionsKey = key;
        _setupOptionsShown = shown;
        if (title != null) title.Text = L.Get("ui.setup.options.car", car.Car, game);
        DrawSetupOptions(states);
    }

    private static ColumnDefinitions OptionColumns() => new("*,64,84,64");

    private void DrawSetupOptions(IReadOnlyList<SetupOptionState> states)
    {
        _setupOptionsPanel.Children.Clear();
        var dim = new SolidColorBrush(Color.FromArgb(0x90, 0xFF, 0xFF, 0xFF));
        var head = new Grid { ColumnDefinitions = OptionColumns() };
        foreach (var (key, column) in new[] { ("ui.setup.options.lowest", 1), ("ui.setup.options.now", 2), ("ui.setup.options.highest", 3) })
        {
            var tb = new TextBlock { Text = L.Get(key), FontSize = 9, Foreground = dim, HorizontalAlignment = HorizontalAlignment.Center };
            Grid.SetColumn(tb, column);
            head.Children.Add(tb);
        }
        // The game's garage pages as tabs; every page's lines are made at once and a tab shows only its own
        var pages = SetupOptions.Pages(states.Select(s => s.Row));
        string pagesKey = string.Join("|", pages);
        string page = _setupOptionsPage.TryGetValue(pagesKey, out var p) && pages.Contains(p) ? p : pages.FirstOrDefault() ?? "";
        var onPage = new List<(string Page, Control Element)>();
        var tabs = new List<(string Page, Button Tab)>();
        void Show(string shown)
        {
            _setupOptionsPage[pagesKey] = shown;
            foreach (var (pg, el) in onPage) el.IsVisible = pg == shown;
            foreach (var (pg, tab) in tabs)
                tab.Background = new SolidColorBrush(pg == shown ? Color.FromRgb(0xE6, 0x39, 0x46) : Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF));
        }
        if (pages.Count > 1)
        {
            var bar = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) };
            foreach (var pg in pages)
            {
                var tab = new Button { Content = L.Get(pg), FontSize = 11, Padding = new Thickness(8, 3), Margin = new Thickness(0, 0, 4, 2) };
                string target = pg;
                tab.Click += (_, _) => Show(target);
                tabs.Add((pg, tab));
                bar.Children.Add(tab);
            }
            _setupOptionsPanel.Children.Insert(0, bar);
        }
        _setupOptionsPanel.Children.Add(head);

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
                        Text = L.Get(row.Section).ToUpper(L.Culture), FontSize = 9, FontWeight = FontWeight.Bold,
                        Foreground = new SolidColorBrush(Color.FromRgb(0x4E, 0xCD, 0xC4)), Margin = new Thickness(0, 6, 0, 1),
                    };
                    onPage.Add((row.Page, heading));
                    _setupOptionsPanel.Children.Add(heading);
                }
            }
            var line = new Grid { ColumnDefinitions = OptionColumns() };
            var check = new CheckBox
            {
                Content = new TextBlock { Text = SetupOptionLabel(row), FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis },
                IsChecked = state.Available, VerticalAlignment = VerticalAlignment.Center,
            };
            TextBox Box(string text, int column, string end)
            {
                var box = new TextBox { Text = text, FontSize = 11, Margin = new Thickness(3, 0), IsEnabled = state.Available, HorizontalContentAlignment = HorizontalAlignment.Center };
                AutomationProperties.SetName(box, $"{SetupOptionLabel(row)}: {L.Get(end)}");
                Grid.SetColumn(box, column);
                return box;
            }
            var low = Box(state.Low, 1, "ui.setup.options.lowest");
            var high = Box(state.High, 3, "ui.setup.options.highest");
            var now = new TextBlock
            {
                Text = state.Current ?? "—", FontSize = 11, Foreground = state.Current == null ? dim : Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(now, 2);
            line.Children.Add(check);
            line.Children.Add(low);
            line.Children.Add(now);
            line.Children.Add(high);
            onPage.Add((row.Page, line));
            _setupOptionsPanel.Children.Add(line);

            bool drawing = true;
            check.IsCheckedChanged += (_, _) =>
            {
                if (drawing) return;
                bool on = check.IsChecked == true;
                low.IsEnabled = high.IsEnabled = on;
                QueueSetupOption(row, on, low.Text ?? "", high.Text ?? "", now: true);
            };
            foreach (var box in new[] { low, high })
            {
                box.TextChanged += (_, _) => { if (!drawing) QueueSetupOption(row, check.IsChecked == true, low.Text ?? "", high.Text ?? "", now: false); };
                box.LostFocus += (_, _) => { if (!drawing) QueueSetupOption(row, check.IsChecked == true, low.Text ?? "", high.Text ?? "", now: true); };
            }
            drawing = false;
        }
        Show(page);
    }

    private static string SetupOptionLabel(SetupOptionRow row)
    {
        var name = L.Get(row.LabelKey);
        if (name.Length > 0) name = char.ToUpper(name[0]) + name[1..];
        if (row.Page.EndsWith(".front") || row.Page.EndsWith(".rear")) return name;
        return row.Axle switch
        {
            Axle.Front => $"{name} · {L.Get("ui.setup.options.front")}",
            Axle.Rear => $"{name} · {L.Get("ui.setup.options.rear")}",
            _ => name,
        };
    }

    private void QueueSetupOption(SetupOptionRow row, bool available, string low, string high, bool now)
    {
        _setupOptionsPending[row] = (available, low, high);
        _setupOptionsSave?.Stop();
        if (now) FlushSetupOptions();
        else _setupOptionsSave?.Start();
    }

    private void FlushSetupOptions()
    {
        _setupOptionsSave?.Stop();
        if (_host.Engine is not { } engine) return;
        foreach (var (row, (available, low, high)) in _setupOptionsPending.ToList())
        {
            try { engine.SetSetupOption(row, available, low, high); }
            catch (Exception) { }
        }
        _setupOptionsPending.Clear();
    }
}
