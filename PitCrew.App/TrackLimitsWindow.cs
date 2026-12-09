using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.App;

/// <summary>Live source observations for testing, also available during a recorded replay.</summary>
public sealed class TrackLimitsWindow : Window
{
    private readonly Func<(string Game, TelemetryData? Frame, string GeometryState)> _read;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly TextBlock _state = Text(17, "#E63946");
    private readonly TextBlock _context = Text(13);
    private readonly TextBlock _knowledge = Text(12, "#B8C4D8");
    private readonly DataGrid _values = Grid();
    private readonly DataGrid _wheels = Grid();
    private readonly DataGrid _channels = Grid();

    public TrackLimitsWindow(Func<(string Game, TelemetryData? Frame, string GeometryState)> read)
    {
        _read = read;
        Title = L.Get("track.measure.title");
        Width = 1000; Height = 850; MinWidth = 750; MinHeight = 500;
        Background = new SolidColorBrush(Color.FromRgb(0x10, 0x18, 0x27));
        Foreground = Brushes.White;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        var content = new StackPanel { Margin = new Thickness(22) };
        content.Children.Add(_state);
        content.Children.Add(_context);
        content.Children.Add(_knowledge);
        var caveat = Text(12, "#FFC773");
        caveat.Text = L.Get("track.measure.caution");
        caveat.Margin = new Thickness(0, 10, 0, 12);
        content.Children.Add(caveat);
        AddColumns(_values, ("field", "Name", 1), ("value", "Value", 2));
        AddColumns(_wheels, ("wheel", "Wheel", .6), ("valid", "Valid", .7), ("surface", "Surface", 1.4),
            ("contact", "Contact", 1.7), ("position", "Position", 1.7), ("size", "Size", 1));
        _wheels.Columns[^1].Width = new DataGridLength(180);
        AddColumns(_channels, ("field", "Name", 2), ("value", "Value", 1));
        AddSection(content, "observations", _values, 380);
        AddSection(content, "wheels", _wheels, 190);
        AddSection(content, "channels", _channels, 300);
        var saved = Text(12, "#B8C4D8");
        saved.Text = L.Get("track.measure.saved");
        saved.Margin = new Thickness(0, 12, 0, 0);
        content.Children.Add(saved);
        Content = new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        _timer.Tick += (_, _) => Refresh();
        Loaded += (_, _) => { Refresh(); _timer.Start(); };
        Closed += (_, _) => _timer.Stop();
        Refresh();
    }

    private static TextBlock Text(double size, string color = "#FFFFFF") => new()
    {
        FontSize = size, Foreground = (Brush)new BrushConverter().ConvertFromString(color)!,
        TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 3)
    };

    private static DataGrid Grid() => new()
    {
        AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false, CanUserDeleteRows = false,
        HeadersVisibility = DataGridHeadersVisibility.Column, GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
        Background = new SolidColorBrush(Color.FromRgb(0x16, 0x22, 0x35)), Foreground = Brushes.White,
        RowBackground = new SolidColorBrush(Color.FromRgb(0x16, 0x22, 0x35)),
        AlternatingRowBackground = new SolidColorBrush(Color.FromRgb(0x1D, 0x2C, 0x43)),
        BorderBrush = new SolidColorBrush(Color.FromRgb(0x39, 0x48, 0x60)),
        HorizontalGridLinesBrush = new SolidColorBrush(Color.FromRgb(0x29, 0x38, 0x50)),
        ColumnHeaderStyle = new Style(typeof(System.Windows.Controls.Primitives.DataGridColumnHeader))
        {
            Setters = { new Setter(Control.BackgroundProperty, new SolidColorBrush(Color.FromRgb(0x28, 0x38, 0x50))),
                new Setter(Control.ForegroundProperty, Brushes.White), new Setter(Control.PaddingProperty, new Thickness(7)) }
        }
    };

    private static void AddColumns(DataGrid grid, params (string Key, string Binding, double Width)[] columns)
    {
        foreach (var c in columns)
            grid.Columns.Add(new DataGridTextColumn { Header = L.Get("track.measure." + c.Key),
                Binding = new Binding(c.Binding), Width = new DataGridLength(c.Width, DataGridLengthUnitType.Star) });
    }

    private static void AddSection(StackPanel parent, string key, DataGrid grid, double maximumHeight)
    {
        var label = Text(14, "#E63946"); label.Text = L.Get("track.measure." + key);
        label.Margin = new Thickness(0, 14, 0, 6); parent.Children.Add(label);
        grid.MaxHeight = maximumHeight; parent.Children.Add(grid);
    }

    private static string Value(object? value) => value switch
    {
        null => L.Get("track.measure.unknown"),
        string s when string.IsNullOrWhiteSpace(s) => L.Get("track.measure.unknown"),
        bool b => L.Get(b ? "track.measure.yes" : "track.measure.no"),
        double d when double.IsFinite(d) => d.ToString("0.###", L.Culture),
        float f when float.IsFinite(f) => f.ToString("0.###", L.Culture),
        double or float => L.Get("track.measure.unknown"),
        _ => Convert.ToString(value, L.Culture) ?? L.Get("track.measure.unknown")
    };

    private static string Vector(float[]? value) => value?.Length >= 3 && value.Take(3).All(float.IsFinite)
        ? string.Join(" / ", value.Take(3).Select(ValueFloat)) : Value(null);
    private static string ValueFloat(float value) => Value(value);

    private void Refresh()
    {
        var (game, t, geometry) = _read();
        var data = t?.TrackLimits;
        _state.Text = L.Get(t == null ? "track.measure.waiting" : "track.measure.receiving");
        _context.Text = t == null ? game : $"{game} · {t.TrackName} · {t.TrackVariation} · {t.CarName}";
        _knowledge.Text = L.Get("track.measure.knowledge." + (game.Length == 0 ? "unknown" : game.ToLowerInvariant()));
        var rows = new List<object>();
        void Add(string key, object? value) => rows.Add(new { Name = L.Get("track.measure." + key), Value = Value(value) });
        Add("source", data?.Source); Add("sourceVersion", data?.SourceVersion);
        Add("outside", data?.WheelsOutside);
        Add("outsideNative", t?.TyresOut is >= 0 and <= 4 ? t.TyresOut : null);
        Add("allowed", data?.AllowedTyresOut); Add("penalties", data?.PenaltiesEnabled);
        Add("lapValid", data?.LapValid); Add("cuts", data?.LapCuts); Add("lastCuts", data?.LastLapCuts);
        Add("recordKnown", t?.LapValidityKnown);
        Add("recordValid", t?.LapValidityKnown == true ? !t.LapInvalidated : null);
        Add("penaltyType", data?.PenaltyType); Add("penaltyParameter", data?.PenaltyParameter);
        Add("steps", data?.LimitSteps); Add("stepsPenalty", data?.StepsPerPenalty); Add("stepsPoint", data?.StepsPerPoint);
        Add("numPenalties", data?.NumPenalties); Add("pathLateral", data?.PathLateralM); Add("edge", data?.TrackEdgeM);
        Add("aiLeft", data?.AiLeftM); Add("aiRight", data?.AiRightM);
        Add("geometryKind", data?.GeometryKind); Add("geometrySource", data?.GeometrySource);
        Add("geometryLeft", data?.GeometryLeftM); Add("geometryRight", data?.GeometryRightM);
        Add("geometryLateral", data?.GeometryLateralM); Add("geometryFlag", data?.GeometryFlag);
        Add("geometryState", geometry); Add("body", Vector(data?.BodySizeM));
        Add("sourceClock", data?.SourceTimeSeconds); Add("sequence", data?.SourceSequence);
        _values.ItemsSource = rows;
        _wheels.ItemsSource = data?.Wheels?.Take(4).Where(w => w != null).Select((w, i) => new
        {
            Wheel = i.ToString(CultureInfo.InvariantCulture), Valid = Value(w.SurfaceValid),
            Surface = $"{Value(w.SurfaceOrigin)}/{Value(w.SurfaceSection)} · {w.SurfaceName} · {Value(w.SurfaceType)}",
            Contact = Vector(w.ContactPoint), Position = Vector(w.Position), Size = $"{Value(w.WidthM)} / {Value(w.RadiusM)}"
        }).ToArray();
        var channels = new List<object>();
        foreach (var pair in data?.Channels?.OrderBy(p => p.Key) ?? Enumerable.Empty<KeyValuePair<string, double>>())
            channels.Add(new { Name = pair.Key, Value = Value(pair.Value) });
        for (int i = 0; i < (data?.Wheels?.Length ?? 0) && i < 4; i++)
        {
            var w = data!.Wheels[i];
            if (w == null) continue;
            void WheelValue(string key, object? value) => channels.Add(new { Name = $"{L.Get("track.measure.wheel")} {i} · {L.Get("track.measure." + key)}", Value = Value(value) });
            WheelValue("material1", w.ContactMaterialId1); WheelValue("material2", w.ContactMaterialId2);
            WheelValue("contactState", w.InContact); WheelValue("pitlane", w.SurfacePitlane); WheelValue("grip", w.SurfaceGrip);
            foreach (var pair in w.Channels?.OrderBy(p => p.Key) ?? Enumerable.Empty<KeyValuePair<string, double>>()) channels.Add(new { Name = $"{i} · {pair.Key}", Value = Value(pair.Value) });
        }
        _channels.ItemsSource = channels;
    }
}
