using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using PitCrewSharp.Services.Desktop;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

/// <summary>Live source observations for testing: Windows' TrackLimitsWindow, its rows from the same <see cref="TrackLimitsReport"/>.</summary>
public sealed class TrackLimitsWindow : Window
{
    private readonly Func<TrackLimitsReport> _read;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly TextBlock _state = Text(17, "#E63946");
    private readonly TextBlock _context = Text(13);
    private readonly TextBlock _knowledge = Text(12, "#B8C4D8");
    private readonly Table _values = new(["field", "value"], [1, 2]);
    private readonly Table _wheels = new(["wheel", "valid", "surface", "contact", "position", "size"], [.6, .7, 1.4, 1.7, 1.7, 1]);
    private readonly Table _channels = new(["field", "value"], [2, 1]);

    public TrackLimitsReport? Shown { get; private set; }

    public TrackLimitsWindow(Func<TrackLimitsReport> read)
    {
        _read = read;
        Title = L.Get("track.measure.title");
        Width = 1000; Height = 850; MinWidth = 750; MinHeight = 500;
        Background = new SolidColorBrush(Color.Parse("#101827"));
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var content = new StackPanel { Margin = new Thickness(22) };
        content.Children.Add(_state); content.Children.Add(_context); content.Children.Add(_knowledge);
        var caution = Text(12, "#FFC773");
        caution.Text = L.Get("track.measure.caution"); caution.Margin = new Thickness(0, 10, 0, 12);
        content.Children.Add(caution);
        AddSection(content, "observations", _values, 380);
        AddSection(content, "wheels", _wheels, 190);
        AddSection(content, "channels", _channels, 300);
        var saved = Text(12, "#B8C4D8");
        saved.Text = L.Get("track.measure.saved"); saved.Margin = new Thickness(0, 12, 0, 0);
        content.Children.Add(saved);
        Content = new ScrollViewer { Content = content };
        _timer.Tick += (_, _) => Refresh();
        Opened += (_, _) => _timer.Start();
        Closed += (_, _) => _timer.Stop();
        Refresh();
    }

    private static TextBlock Text(double size, string color = "#FFFFFF") => new()
    { FontSize = size, Foreground = new SolidColorBrush(Color.Parse(color)), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3) };

    private static void AddSection(StackPanel parent, string key, Table table, double maximumHeight)
    {
        var label = Text(14, "#E63946"); label.Text = L.Get("track.measure." + key);
        label.Margin = new Thickness(0, 14, 0, 6); parent.Children.Add(label);
        parent.Children.Add(new ScrollViewer { Content = table, MaxHeight = maximumHeight });
    }

    public void Refresh()
    {
        var report = Shown = _read();
        _state.Text = report.State; _context.Text = report.Context; _knowledge.Text = report.Knowledge;
        _values.Show(report.Values.Select(row => new[] { row.Name, row.Value }).ToArray());
        _wheels.Show(report.Wheels.Select(w => new[] { w.Wheel, w.Valid, w.Surface, w.Contact, w.Position, w.Size }).ToArray());
        _channels.Show(report.Channels.Select(row => new[] { row.Name, row.Value }).ToArray());
    }

    /// <summary>The read-only grid of the Windows window. It refreshes four times a second, so the rows stay and only their text changes.</summary>
    private sealed class Table : StackPanel
    {
        private readonly ColumnDefinitions _columns;
        private readonly Border _header;
        public Table(string[] keys, double[] widths)
        {
            _columns = new ColumnDefinitions(string.Join(",", widths.Select(w => w.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "*")));
            _header = Row(keys.Select(key => L.Get("track.measure." + key)).ToArray(), "#283850");
            Children.Add(_header);
        }

        private Border Row(string[] cells, string background)
        {
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions(_columns.ToString()) };
            for (int i = 0; i < cells.Length; i++)
            {
                var cell = new TextBlock { Text = cells[i], FontSize = 12, Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 8, 0) };
                Grid.SetColumn(cell, i); grid.Children.Add(cell);
            }
            return new Border { Background = new SolidColorBrush(Color.Parse(background)), Padding = new Thickness(7, 4), Child = grid };
        }

        public void Show(string[][] rows)
        {
            while (Children.Count - 1 > rows.Length) Children.RemoveAt(Children.Count - 1);
            for (int i = 0; i < rows.Length; i++)
            {
                if (i + 1 >= Children.Count) { Children.Add(Row(rows[i], i % 2 == 0 ? "#162235" : "#1D2C43")); continue; }
                var cells = ((Grid)((Border)Children[i + 1]).Child!).Children;
                for (int c = 0; c < rows[i].Length; c++)
                    if (((TextBlock)cells[c]).Text != rows[i][c]) ((TextBlock)cells[c]).Text = rows[i][c];
            }
        }
    }
}
