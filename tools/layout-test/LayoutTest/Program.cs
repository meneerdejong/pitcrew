using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PitCrewSharp.Services.Localization;

// How wide the main window has to be. See LayoutTest.csproj for what it covers.
// dotnet run --project tools\layout-test\LayoutTest -- [--width=1000] [--langs=en,fr] [--min] [--render=dir]
//   --width   the window width to check (DIP), 1000 by default: the full HUD's narrowest in English (26 Oct 2026)
//   --min     also find the narrowest window per tab (slower)
//   --render  PNGs of the HUD and every tab, in the first language
//   --sample  with --render: lists and texts filled as in a running app (no real device or account names), the open tab lit,
//             and the Voice Lab's recording step: the pictures of the guide (Docs/guide, 30 Oct 2026)

var root = FindRoot();
string? Option(string name) => args.FirstOrDefault(a => a.StartsWith($"--{name}="))?[(name.Length + 3)..];
double width = double.Parse(Option("width") ?? "1000", System.Globalization.CultureInfo.InvariantCulture);
string[] langs = (Option("langs") ?? "en,nl,de,fr,es,it,pl,ko,ru,pt").Split(',', StringSplitOptions.RemoveEmptyEntries);
string? renderDir = Option("render");
bool findMin = args.Contains("--min");
bool sample = args.Contains("--sample") && renderDir != null;
if (renderDir != null) Directory.CreateDirectory(renderDir);

var cutOff = 0;
var thread = new Thread(() =>
{
    try { Run(); }
    catch (Exception ex) { Console.WriteLine(ex); cutOff++; }
});
thread.SetApartmentState(ApartmentState.STA);
thread.Start();
thread.Join();
Console.WriteLine(cutOff == 0 ? $"\nEverything fits at {width}." : $"\n{cutOff} tabs cut off at {width}.");
return cutOff == 0 ? 0 : 1;

void Run()
{
    // As loc-test: the XAML without its class and its event handlers, with the app's resources.
    var text = File.ReadAllText(Path.Combine(root, "PitCrew.App", "MainWindow.xaml"));
    var appXaml = File.ReadAllText(Path.Combine(root, "PitCrew.App", "App.xaml"));
    text = Regex.Replace(text, @"\sx:Class=""[^""]*""", "");
    text = text.Replace("xmlns:loc=\"clr-namespace:PitCrewSharp.App\"", "xmlns:loc=\"clr-namespace:PitCrewSharp.App;assembly=PitCrew\"");
    text = Regex.Replace(text, @"\s(?:\w+\.)?(?:Click|Checked|Unchecked|Indeterminate|TextChanged|SelectionChanged|Loaded|Unloaded|Initialized|Activated|Deactivated|Closing|Closed|StateChanged|SizeChanged|LocationChanged|MouseDown|MouseUp|MouseMove|MouseEnter|MouseLeave|MouseLeftButtonDown|MouseLeftButtonUp|MouseRightButtonDown|MouseRightButtonUp|MouseWheel|MouseDoubleClick|PreviewMouseDown|PreviewMouseUp|PreviewMouseLeftButtonDown|PreviewMouseLeftButtonUp|PreviewMouseWheel|KeyDown|KeyUp|PreviewKeyDown|PreviewKeyUp|GotFocus|LostFocus|ValueChanged|DragOver|DragEnter|DragLeave|Drop|PasswordChanged|DropDownOpened|DropDownClosed|Expanded|Collapsed|Opened|ToolTipOpening|ContextMenuOpening|Sorting|ScrollChanged|SelectedItemChanged|CellEditEnding|AutoGeneratingColumn|LoadingRow|TextInput|SelectedDateChanged|RequestNavigate)=""[^""]*""", "");
    var app = Application.Current ?? new Application();
    var resStart = appXaml.IndexOf("<Application.Resources>", StringComparison.Ordinal) + "<Application.Resources>".Length;
    var resEnd = appXaml.IndexOf("</Application.Resources>", StringComparison.Ordinal);
    app.Resources = (ResourceDictionary)XamlReader.Parse(appXaml[resStart..resEnd].Replace("<ResourceDictionary>",
        "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\">"));

    LocalizationService.Instance.SetLanguage("en");
    var window = (Window)XamlReader.Parse(text);
    var content = (FrameworkElement)window.Content;
    T Named<T>(string n) where T : class => (T)window.FindName(n);
    var grid = Named<Grid>("MainLayoutGrid");
    var hud = Named<Border>("MainHudBorder");
    var hudGrid = Named<Grid>("HudGrid");
    var dash = Named<Border>("DashboardPanel");
    var settings = Named<Border>("SettingsPanel");

    // The HUD during a race, so every column has the width it has while driving.
    const string jackLine = "[Jack] Brake a little later into Paddock Hill; you are lifting before the crest.";
    void Say(string name, string value) { if (window.FindName(name) is TextBlock tb) tb.Text = value; }
    foreach (var (name, value) in new[] {
        ("GameLabel", "AMS2"), ("TrackText", "Brands Hatch Indy"), ("CarText", "Ginetta G40"), ("SessionText", "Race"),
        ("SpeedText", "184"), ("RpmText", "7200"), ("GearText", "4"), ("PositionText", "3/20"), ("FuelText", "34L"),
        ("FuelTimeText", "18:20"), ("CurrentLapText", "-0.21"), ("DeltaModeText", "BEST"), ("GapAheadText", "1.24s"),
        ("GapBehindText", "0.81s"), ("DataCountText", "↑1,234"), ("InfoScrollText", jackLine),
        ("HudSafetyBadge", "🛡B"), ("HudXpBadge", "⭐12.4k") })
        Say(name, value);
    // Logged in: the rating badge shows under the status dots.
    if (window.FindName("HudRatingBadge") is UIElement badge) badge.Visibility = Visibility.Visible;

    double laidOutAt = 0, layoutHeight = 900;
    // The window as the app lays it out: the dashboard row 0 when closed, * when open.
    void Layout(double w, bool dashOpen, bool settingsOpen)
    {
        laidOutAt = w;
        grid.RowDefinitions[0].Height = dashOpen ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        dash.Visibility = dashOpen ? Visibility.Visible : Visibility.Collapsed;
        settings.Visibility = settingsOpen ? Visibility.Visible : Visibility.Collapsed;
        content.InvalidateMeasure();
        content.Measure(new Size(w, layoutHeight));
        content.Arrange(new Rect(0, 0, w, layoutHeight));
        content.UpdateLayout();
    }

    // What does not fit: the window's content wider than the window (WPF then lays all of it out wider and cuts the right
    // off, the HUD's buttons too), and the deepest parts that want more width than their place gives them.
    List<string> CutOff(FrameworkElement panel)
    {
        var found = new List<string>();
        if (content.ActualWidth > laidOutAt + 0.5)
            found.Add($"the window's content is {content.ActualWidth:0} wide");
        var hits = new List<(int depth, FrameworkElement fe, double wants)>();
        void Walk(DependencyObject d, int depth)
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++)
            {
                var c = VisualTreeHelper.GetChild(d, i);
                if (c is UIElement { Visibility: not Visibility.Visible }) continue;
                // A part that scrolls sideways, a closed combo box's text and a canvas that clips are meant to be wider.
                if (c is ScrollViewer { HorizontalScrollBarVisibility: not ScrollBarVisibility.Disabled } or ComboBox or Canvas { ClipToBounds: true })
                    continue;
                if (c is FrameworkElement fe)
                {
                    var slot = LayoutInformation.GetLayoutSlot(fe);
                    if (slot.Width > 0 && fe.DesiredSize.Width > slot.Width + 0.5) hits.Add((depth, fe, fe.DesiredSize.Width));
                }
                // A part measured at its column's width (a check box in a stack) never asks for more than that, so the
                // desired size does not show it is cut; WPF then lays it out at its own width and clips it to its place.
                if (c is FrameworkElement part && part.ActualWidth > 0
                    && LayoutInformation.GetLayoutClip(part) is { } clip && clip.Bounds.Width < part.ActualWidth - 0.5)
                    hits.Add((depth, part, part.ActualWidth));
                Walk(c, depth + 1);
            }
        }
        Walk(panel, 0);
        foreach (var (depth, fe, wants) in hits.Where(h => !hits.Any(o => o.depth > h.depth && IsAncestor(h.fe, o.fe))).Take(6))
        {
            string label = fe switch { TextBlock tb => $" '{Short(tb.Text)}'", ContentControl { Content: string s } => $" '{Short(s)}'", _ => "" };
            double has = LayoutInformation.GetLayoutClip(fe) is { } clip && clip.Bounds.Width < fe.ActualWidth - 0.5
                ? clip.Bounds.Width : LayoutInformation.GetLayoutSlot(fe).Width;
            found.Add($"{(string.IsNullOrEmpty(fe.Name) ? fe.GetType().Name : fe.Name)} wants {wants:0}, has {has:0}{label}");
        }
        return found;
    }

    var dashTabs = new[] { ("Overview", "DashScroll0"), ("Jack", "DashScroll1"), ("Carlo", "DashScroll2"), ("Fred", "DashScroll3"),
        ("Community", "DashContent4"), ("Leaderboard", "DashScroll5"), ("Championship", "DashScroll6"), ("PaintBooth", "DashContentPaintBooth"),
        ("Betting", "DashScroll7"), ("Quiz", "DashScroll8") };
    // In the order of the drawer's tab bar since 27 Oct 2026 (the names are the TabContent indexes)
    var settingsTabs = new[] { ("General", "TabContent1"), ("Account", "TabContent0"), ("Coaches", "TabContent6"),
        ("Voices", "TabContent3"), ("Sound", "TabContent4"), ("AI", "TabContent2"), ("VR", "TabContent5") };
    void Show((string, string)[] tabs, string which)
    {
        foreach (var (_, c) in tabs) Named<FrameworkElement>(c).Visibility = c == which ? Visibility.Visible : Visibility.Collapsed;
    }
    var dashBar = (FrameworkElement)VisualTreeHelper.GetParent(Named<Button>("DashTabOverview"));
    var settingsBar = (FrameworkElement)VisualTreeHelper.GetParent(Named<Button>("TabAccount"));
    // The Championship tab shows the standings or the builder (in the settings drawer until 27 Oct 2026)
    void ChampBuilder(bool on)
    {
        Named<FrameworkElement>("ChampBuilderPanel").Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        Named<FrameworkElement>("ChampStandingsPanel").Visibility = on ? Visibility.Collapsed : Visibility.Visible;
    }

    // The narrowest window at which a tab shows without anything cut off.
    double Narrowest(FrameworkElement panel, bool dashOpen)
    {
        double lo = 500, hi = 1800;
        Layout(hi, dashOpen, !dashOpen);
        if (CutOff(panel).Count > 0) return double.PositiveInfinity;
        while (hi - lo > 4)
        {
            double mid = Math.Round((lo + hi) / 2);
            Layout(mid, dashOpen, !dashOpen);
            if (CutOff(panel).Count > 0) lo = mid; else hi = mid;
        }
        return hi;
    }

    void Check(string shelf, string name, FrameworkElement panel, bool dashOpen, string lang)
    {
        Layout(width, dashOpen, !dashOpen);
        var found = CutOff(panel);
        if (found.Count > 0) cutOff++;
        string narrowest = findMin ? $" (from {Narrowest(panel, dashOpen):0})" : "";
        // How tall a settings tab is under the HUD (the drawer opens at that height, up to the screen's)
        double high = 0;
        if (!dashOpen)
        {
            settings.Measure(new Size(width, double.PositiveInfinity));
            high = settings.DesiredSize.Height;
        }
        Console.WriteLine($"  {(found.Count == 0 ? "fits" : "CUT ")}  {shelf} {name}{narrowest}{(high > 0 ? $", {high:0} high" : "")}");
        foreach (var f in found) Console.WriteLine("          " + f);
        if (renderDir != null && lang == langs[0])
        {
            layoutHeight = Math.Max(900, Math.Ceiling(high + hud.ActualHeight + 4));
            Layout(width, dashOpen, !dashOpen);
            Save(content, width, layoutHeight, Path.Combine(renderDir, $"{lang}-{shelf}-{name}.png"));
            layoutHeight = 900;
        }
    }

    // The setup options at the bottom of Carlo's tab, filled for an AMS2 car as the app does (SetupOptionsView), with a few
    // ticks off and sliders at an end: the panel the code fills, which the tab renders leave empty (22 November 2026).
    void RenderSetupOptions(string path)
    {
        var states = PitCrewSharp.Core.Setup.SetupOptions.For("Automobilista 2").Select(r => new PitCrewSharp.Core.Setup.SetupOptionState(r,
            !(r.Param is PitCrewSharp.Core.Setup.SetupParam.Caster or PitCrewSharp.Core.Setup.SetupParam.ThirdSpring
              or PitCrewSharp.Core.Setup.SetupParam.BoostPressure or PitCrewSharp.Core.Setup.SetupParam.ThirdSlowBump),
            r.Param == PitCrewSharp.Core.Setup.SetupParam.AntiRollBar ? "1" : r.Param == PitCrewSharp.Core.Setup.SetupParam.TyrePressure ? "1.40 bar" : "",
            r.Param == PitCrewSharp.Core.Setup.SetupParam.AntiRollBar ? "11" : r.Param == PitCrewSharp.Core.Setup.SetupParam.TyrePressure ? "2.20 bar" : "",
            r.Param == PitCrewSharp.Core.Setup.SetupParam.AntiRollBar ? "11" : r.Param == PitCrewSharp.Core.Setup.SetupParam.TyrePressure ? "1.70 bar"
            : r.Param == PitCrewSharp.Core.Setup.SetupParam.Camber ? "-2.6 deg" : null)).ToList();
        PitCrewSharp.App.SetupOptionsView.Draw(Named<StackPanel>("CarloSetupOptionsPanel"), states, (_, _, _, _, _) => { });
        Named<TextBlock>("CarloSetupOptionsCar").Text = "Ginetta G58 Gen2 · Automobilista 2";
        var border = Named<Border>("CarloSetupOptionsBorder");
        const double w = 560;
        border.Measure(new Size(w, double.PositiveInfinity));
        border.Arrange(new Rect(0, 0, w, border.DesiredSize.Height));
        double h = Math.Ceiling(border.DesiredSize.Height);
        var rtb = new RenderTargetBitmap((int)w, (int)h, 96, 96, PixelFormats.Pbgra32);
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x1A, 0x1F, 0x2E)), null, new Rect(0, 0, w, h));
            dc.DrawRectangle(new VisualBrush(border), null, new Rect(0, 0, w, h));
        }
        rtb.Render(visual);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(rtb));
        using var file = File.Create(path);
        png.Save(file);
        Console.WriteLine($"  setup options: {states.Count} lines, {h:0} high -> {path}");
    }

    // --laps=file.json: two laps ([{lap,time,points:[{X,Z,Dist,Speed,Throttle,Brake,Steering,Gear}]}]) drawn as the Jack tab
    // draws them: the track with its corners (zoom 1 and 3) and the telemetry chart, to look at the lines and the labels.
    void RenderLaps(string lapsFile, string dir)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(lapsFile));
        var laps = doc.RootElement.EnumerateArray().Select(l => l.GetProperty("points").EnumerateArray().Select(q =>
            new PitCrewSharp.App.CircuitTopViewRenderer.LapPoint(q.GetProperty("X").GetDouble(), q.GetProperty("Z").GetDouble(),
                q.GetProperty("Dist").GetDouble(), q.GetProperty("Speed").GetDouble(), q.GetProperty("Throttle").GetDouble(),
                q.GetProperty("Brake").GetDouble(), q.GetProperty("Steering").GetDouble(), q.GetProperty("Gear").GetInt32())).ToList()).ToList();
        // The app's corner map of Barcelona GP in AMS2 (turn-in, apex, exit), as the Jack tab gets it
        var corners = new List<PitCrewSharp.App.CircuitTopViewRenderer.ShapeCorner>
        {
            new("Elf", 774, 898, false, 1, 820),
            new("", 904, 1016, false, 2, 942),
            new("Renault", 1026, 1478, false, 3, 1206),
            new("Repsol", 1634, 1982, false, 4, 1750),
            new("Seat", 2020, 2208, false, 5, 2130),
            new("", 2294, 2456, false, 6, 2350),
            new("", 2478, 2608, false, 7, 2542),
            new("", 2616, 2724, false, 8, 2630),
            new("Campsa", 2812, 3032, false, 9, 2882),
            new("La Caixa", 3420, 3672, false, 10, 3514),
            new("", 3684, 3912, false, 11, 3814),
            new("Banc Sabadell", 3982, 4112, false, 12, 4056),
            new("", 4120, 4198, false, 13, 4168),
            new("New Holland", 4202, 4496, false, 14, 4224),
        };
        var map = new PitCrewSharp.App.CircuitTopViewRenderer { ShapeCorners = corners, CornersAlongLap = true, Lap1Label = "Lap 20", Lap2Label = "Lap 4" };
        foreach (var zoom in new[] { 1.0, 3.0 })
        {
            map.Zoom = zoom;
            if (map.Render(laps[0], null, null, new(), laps[1]) is { } bmp)
            {
                var png = new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(bmp));
                using var f = File.Create(Path.Combine(dir, $"laps-map-zoom{zoom:0}.png"));
                png.Save(f);
            }
        }
        var chart = new PitCrewSharp.App.TelemetryChartRenderer
        {
            Corners = corners.Select(c => ((double)c.Apex, $"T{c.Number}")).ToList(),
        };
        if (chart.Render(laps[0], laps[1], 1100) is { } cb)
        {
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(cb));
            using var f = File.Create(Path.Combine(dir, "laps-chart.png"));
            png.Save(f);
        }
        Console.WriteLine($"  laps: {laps[0].Count} and {laps[1].Count} points -> {dir}");
    }

    // What a running app shows in its lists and texts, for the guide's pictures
    void Sample()
    {
        string L(string key, params object[] a) => LocalizationService.Instance.Get(key, a);
        void Pick(string combo, string text)
        {
            var box = Named<ComboBox>(combo);
            box.Items.Clear();
            box.Items.Add(new ComboBoxItem { Content = text });
            box.SelectedIndex = 0;
        }
        Pick("CoachingLangCombo", "English");
        Pick("CoachTtsVoiceCombo", "Ryan (Piper) ✓");
        Pick("InputDeviceCombo", "Headset microphone");
        Pick("OutputDeviceCombo", "Headset");
        Pick("TtsOutputDeviceCombo", "Headset");
        Named<ComboBox>("AudioModeCombo").SelectedIndex = 1;
        foreach (var (name, value) in new[] {
            ("LangVoiceInfo", L("ui.lang.voice_default")), ("CoachTtsPersonaLabel", L("ui.coach.choose_voice", "Jack")),
            ("VoiceNoteKeyText", "F9"), ("VoiceNoteJoystickText", L("ui.ptt.button", 5)), ("PttJoystickText", L("ui.ptt.button", 4)),
            ("TalkBackStatusText", L("ui.talkback.installed", 142)), ("VoiceNoteCountText", L("ui.voicenote.count", 12)),
            ("LoggedInText", L("ui.account.logged_in_as", "racer42")), ("SteamStatusText", L("ui.account.steam_not_linked")),
            ("RecoveryStatusText", L("ui.recovery.status_left", 8)), ("TtsVolumeText", "120%") })
            Say(name, value);
        Named<Slider>("TtsVolumeSlider").Value = 120;
        Named<Button>("TalkBackDownloadBtn").Visibility = Visibility.Collapsed;
        Named<FrameworkElement>("LoginSection").Visibility = Visibility.Collapsed;
        Named<FrameworkElement>("ForgotPasswordLinks").Visibility = Visibility.Collapsed;
        Named<FrameworkElement>("LoggedInSection").Visibility = Visibility.Visible;
        Named<Button>("SteamLinkButton").Content = L("ui.account.steam_connect");
        Named<Button>("ExportMyDataButton").Content = L("ui.account.export_button");
        Named<Button>("DeleteAccountButton").Content = L("ui.account.delete_button");
        Named<TextBox>("DisplayNameBox").Text = "Racer 42";
        // The General tab's games, as on a PC that has them
        Named<Button>("InstallBeamNGButton").Content = L("ui.beamng.install_button");
        Named<Button>("InstallAcButton").Content = L("ui.ac.install_button");
        Say("BeamNGStatusText", L("ui.beamng.status_installed"));
        Say("AcStatusText", L("ui.ac.status_installed"));
        Say("Dr2StatusText", L("ui.rally.dr2_ready", 20776));
        Say("RbrStatusText", L("ui.rally.rbr_ready", 6777));
        Named<Button>("EnableDr2Button").Visibility = Visibility.Collapsed;
        Named<Button>("EnableRbrButton").Visibility = Visibility.Collapsed;
        var mode = Named<ComboBox>("DriftModeCombo");
        if (mode.Items.Count > 0) mode.SelectedIndex = 0; else Pick("DriftModeCombo", "Automatic");
        // How present each coach is: dialled in per session
        foreach (var (slider, value) in new[] { ("JackFreqR", 40), ("JackFreqTT", 70), ("CarloFreqP", 60), ("FredFreqP", 0),
                                                 ("FredFreqQ", 30), ("FredFreqTT", 0) })
        {
            Named<Slider>(slider).Value = value;
            Say(slider + "Label", $"{value}%");
        }
    }
    var tabButtons = new Dictionary<string, string> { ["TabContent1"] = "TabGeneral", ["TabContent0"] = "TabAccount",
        ["TabContent6"] = "TabCoaches", ["TabContent3"] = "TabCoachBeheer", ["TabContent4"] = "TabGeluid", ["TabContent2"] = "TabAI",
        ["TabContent5"] = "TabVR" };
    void Light(string tab)
    {
        foreach (var (panel, button) in tabButtons)
        {
            var b = Named<Button>(button);
            bool on = panel == tab;
            b.Background = new SolidColorBrush(on ? Color.FromArgb(0x30, 0xE6, 0x39, 0x46) : Colors.Transparent);
            b.Foreground = on ? Brushes.White : new SolidColorBrush(Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF));
            b.FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    foreach (var lang in langs)
    {
        LocalizationService.Instance.SetLanguage(lang);
        Console.WriteLine($"\n== {lang}");
        if (sample && lang == langs[0]) Sample();
        if (renderDir != null && lang == langs[0]) RenderSetupOptions(Path.Combine(renderDir, $"{lang}-carlo-setup-options.png"));
        if (renderDir != null && lang == langs[0] && Option("laps") is { } lapsFile) RenderLaps(lapsFile, renderDir);

        // The HUD's columns in a wide window; all but column 11 (the coach's lines, *) are the HUD's fixed part.
        Say("InfoScrollText", "");
        Layout(1600, false, false);
        var columns = hudGrid.ColumnDefinitions.Select(c => c.ActualWidth).ToArray();
        double fixedPart = columns.Where((_, i) => i != 11).Sum() + hudGrid.Margin.Left + hudGrid.Margin.Right
                           + hud.BorderThickness.Left + hud.BorderThickness.Right;
        Console.WriteLine($"  HUD columns {string.Join(" ", columns.Select((c, i) => i == 11 ? "11:*" : $"{i}:{c:0}"))}; fixed part {fixedPart:0}");
        // The HUD's height with the text box full: more lines must scroll, not make the HUD taller.
        Say("InfoScrollText", string.Join("\n", Enumerable.Repeat(jackLine, 8)));
        Layout(width, false, false);
        Console.WriteLine($"  HUD height {hud.ActualHeight:0} with the text box full ({Named<ScrollViewer>("InfoScrollViewer").ActualHeight:0} of text)");
        // What sets that height: the tallest parts, margins included.
        var tallest = hudGrid.Children.OfType<FrameworkElement>()
            .Where(e => e.Visibility == Visibility.Visible && Grid.GetColumnSpan(e) == 1)
            .OrderByDescending(e => e.DesiredSize.Height).Take(4)
            .Select(e => $"{(string.IsNullOrEmpty(e.Name) ? e.GetType().Name : e.Name)} (col {Grid.GetColumn(e)}) {e.DesiredSize.Height:0}");
        Console.WriteLine($"  tallest parts: {string.Join(", ", tallest)}");
        Say("InfoScrollText", jackLine);

        Layout(1800, true, true);
        dashBar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        settingsBar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Console.WriteLine($"  tab bars in one row: dashboard {dashBar.DesiredSize.Width:0}, settings {settingsBar.DesiredSize.Width:0}");

        foreach (var (name, c) in dashTabs) { Show(dashTabs, c); Check("dashboard", name, dash, true, lang); }
        Show(dashTabs, "DashScroll6");
        ChampBuilder(true);
        Check("dashboard", "Championship-builder", dash, true, lang);
        ChampBuilder(false);
        foreach (var (name, c) in settingsTabs)
        {
            Show(settingsTabs, c);
            if (sample) Light(c);
            Check("settings", name, settings, false, lang);
        }
        if (sample && lang == langs[0]) RenderVoiceLab(root, Path.Combine(renderDir!, $"{lang}-voicelab-record.png"));
        Show(dashTabs, "DashScroll0");
        Show(settingsTabs, "TabContent1");
        if (renderDir != null && lang == langs[0])
        {
            Layout(width, false, false);
            Save(hud, width, hud.ActualHeight, Path.Combine(renderDir, $"{lang}-hud.png"));
            // The brake trainer on (13 Dec 2026): its row above the HUD, in the bleed-off of a braking zone, on the target
            var brakeMeter = Named<PitCrewSharp.App.BrakeMeterControl>("BrakeMeter");
            brakeMeter.State = new PitCrewSharp.Core.Coaching.BrakeMeterState(PitCrewSharp.Core.Coaching.BrakeMeterPhase.Braking, 1,
                PitCrewSharp.Core.Coaching.BrakeTraceSource.Own, 0.52f, 0.55f, 0.46f, 0.64f, 0.41f, 0.45f, 0.8f);
            brakeMeter.Visibility = Visibility.Visible;
            Layout(width, false, false);
            Save(hud, width, hud.ActualHeight, Path.Combine(renderDir, $"{lang}-hud-brake-trainer.png"));
            brakeMeter.Visibility = Visibility.Collapsed;
            // The spotter's mirror (28 Oct 2026) with traffic round you: alongside on the left, coming up behind in the next lane
            // on the right, following in your line, fast traffic far back on the left, a car just ahead to the right
            var mirror = Named<Canvas>("SpotterMirror");
            var spotter = new PitCrewSharp.Core.Coaching.RaceSpotter();
            foreach (var (lon, lat, closing) in new[] { (1f, 2.6f, 0f), (-9f, -3f, 0f), (-10f, 0.2f, 0f), (-70f, 3.5f, 30f), (7f, -2.5f, 0f) })
            {
                var glow = new PitCrewSharp.App.SpotterMirrorGlow();
                mirror.Children.Add(glow.Shape);
                glow.Follow(lon, lat, spotter.MirrorStrength(lon, lat, closing), spotter.MirrorNear(lon, lat), 1f);
                var (x, y) = spotter.MirrorPoint(lon, lat);
                glow.Paint((x + 1) / 2 * mirror.ActualWidth, (1 - y) / 2 * mirror.ActualHeight);
            }
            mirror.Clip = new RectangleGeometry(new Rect(0, 0, mirror.ActualWidth, mirror.ActualHeight), 12, 12);
            Layout(width, false, false);
            Save(content, width, hud.ActualHeight, Path.Combine(renderDir, $"{lang}-hud-mirror.png"));
        }
    }
}

// The Voice Lab's recording step with a take just kept (--sample)
static void RenderVoiceLab(string root, string path)
{
    var text = File.ReadAllText(Path.Combine(root, "PitCrew.App", "VoiceLabWindow.xaml"));
    text = Regex.Replace(text, @"\sx:Class=""[^""]*""", "");
    text = text.Replace("xmlns:loc=\"clr-namespace:PitCrewSharp.App\"", "xmlns:loc=\"clr-namespace:PitCrewSharp.App;assembly=PitCrew\"");
    text = Regex.Replace(text, @"\s(?:\w+\.)?(?:Click|Checked|Unchecked|TextChanged|SelectionChanged|PreviewKeyDown|MouseLeftButtonDown)=""[^""]*""", "");
    var lab = (Window)XamlReader.Parse(text);
    T N<T>(string n) where T : class => (T)lab.FindName(n);
    string L(string key, params object[] a) => LocalizationService.Instance.Get(key, a);
    foreach (var panel in new[] { "StartPanel", "TrainPanel", "UsePanel", "SharePanel", "CommunityPanel" })
        N<FrameworkElement>(panel).Visibility = Visibility.Collapsed;
    N<FrameworkElement>("RecordPanel").Visibility = Visibility.Visible;
    N<RadioButton>("TabRecord").IsChecked = true;
    var languages = N<WrapPanel>("LanguagePanel");
    foreach (var (code, name) in new[] { ("nl", "Nederlands"), ("en", "English"), ("de", "Deutsch"), ("fr", "Français") })
        languages.Children.Add(new RadioButton { Content = name, GroupName = "Lang", Style = (Style)lab.FindResource("StepTab"),
            Margin = new Thickness(0, 0, 6, 6), IsChecked = code == "en" });
    N<TextBlock>("RecordCountText").Text = L("ui.voicelab.record_count", 51, 1031, 98);
    N<TextBlock>("RecordCoachCounts").Text = "Fred 9/170   Jack 21/430   Carlo 21/431";
    N<ProgressBar>("RecordProgress").Maximum = 1031;
    N<ProgressBar>("RecordProgress").Value = 51;
    N<TextBlock>("RecordMilestoneText").Text = L("ui.voicelab.milestone_next", 150, 99);
    N<TextBlock>("CoachChipText").Text = "Jack";
    N<TextBlock>("ToneHintText").Text = L("ui.voicelab.tone_jack");
    N<TextBlock>("LineText").Text = "Lovely! Your braking is the same every lap now.";
    N<ProgressBar>("RecordMeter").Value = 0.35;
    N<TextBlock>("TakeFeedbackText").Text = "✓ " + L("ui.voicelab.take_ok1");
    N<TextBlock>("TakeFeedbackText").Foreground = new SolidColorBrush(Color.FromRgb(0x4E, 0xCD, 0xC4));
    N<Button>("RecordButton").Content = "●  " + L("ui.voicelab.record");
    N<FrameworkElement>("LastTakeButton").Visibility = Visibility.Visible;
    N<FrameworkElement>("RedoLastButton").Visibility = Visibility.Visible;
    var content = (FrameworkElement)lab.Content;
    content.Measure(new Size(lab.Width, lab.Height));
    content.Arrange(new Rect(0, 0, lab.Width, lab.Height));
    content.UpdateLayout();
    Save(content, lab.Width, lab.Height, path);
}

static string Short(string s) => s.Length > 40 ? s[..40] + "…" : s;

static bool IsAncestor(DependencyObject a, DependencyObject b)
{
    for (var p = VisualTreeHelper.GetParent(b); p != null; p = VisualTreeHelper.GetParent(p)) if (p == a) return true;
    return false;
}

// RenderTargetBitmap.Render on the element itself: a VisualBrush of it lays it out again at an endless width, and every
// measurement after that comes out too wide.
static void Save(FrameworkElement fe, double w, double h, string path)
{
    var rtb = new RenderTargetBitmap((int)Math.Ceiling(w), (int)Math.Ceiling(h), 96, 96, PixelFormats.Pbgra32);
    var background = new DrawingVisual();
    using (var dc = background.RenderOpen())
        dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x2A, 0x2D, 0x34)), null, new Rect(0, 0, w, h));
    rtb.Render(background);
    rtb.Render(fe);
    var png = new PngBitmapEncoder();
    png.Frames.Add(BitmapFrame.Create(rtb));
    using var file = File.Create(path);
    png.Save(file);
}

static string FindRoot()
{
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir != null && !File.Exists(Path.Combine(dir.FullName, "PitCrew.sln"))) dir = dir.Parent;
    return dir?.FullName ?? throw new InvalidOperationException("PitCrew.sln not found above " + AppContext.BaseDirectory);
}
