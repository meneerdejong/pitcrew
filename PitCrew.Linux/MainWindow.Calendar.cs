using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using PitCrewSharp.Core.Championship;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    // Windows' calendar columns, at its widths: round, circuit, laps, minutes, fuel, tyres, stops, weather, change lap, P, Q, R, source
    private const string CalendarColumns = "52,*,58,40,38,38,42,92,32,34,34,34,72";

    // The file keeps the Dutch words it has always stored; only what is shown is translated, as Windows' ChampWordConverter does.
    private static readonly Dictionary<string, string> CalendarWords = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Droog"] = "x.dry", ["Nat"] = "x.wet", ["Regen verwacht"] = "x.rain_expected", ["Droogt op"] = "x.drying",
        ["uit AMS2"] = "ui.champ.src_detected", ["gekozen"] = "ui.champ.src_chosen", ["willekeurig"] = "ui.champ.src_random",
    };
    private static string CalendarWord(string word) => CalendarWords.TryGetValue(word, out var key) ? L.Get(key) : word;

    private static void PlaceCalendarCell(Grid grid, Control cell, int column)
    { Grid.SetColumn(cell, column); cell.Margin = new Thickness(1, 0); cell.VerticalAlignment = VerticalAlignment.Center; grid.Children.Add(cell); }

    private Control CalendarHeading()
    {
        var heading = new Grid { ColumnDefinitions = new ColumnDefinitions(CalendarColumns) };
        void Add(int column, string key, string? tip = null)
        {
            var label = Label(key, 10); label.TextWrapping = Avalonia.Media.TextWrapping.NoWrap; PlaceCalendarCell(heading, label, column);
            if (tip != null) { _translations.Add(() => ToolTip.SetTip(label, L.Get(tip))); ToolTip.SetTip(label, L.Get(tip)); }
        }
        Add(0, "x.round"); Add(1, "x.circuit_2"); Add(2, "x.laps_5");
        Add(3, "x.min", "x.timed_race_number_of_minutes_0_by_laps");
        Add(4, "x.fu", "x.fuel_consumption_0_off_1_normal_2_double");
        Add(5, "x.ty", "x.tyre_wear_0_off_1_normal_3_three_times_a");
        Add(6, "x.stops", "x.mandatory_pit_stops");
        Add(7, "x.weather");
        Add(8, "x.lap_4", "x.around_which_lap_the_weather_changes_0_u");
        Add(9, "x.pr", "x.free_practice"); Add(10, "x.q", "x.qualifying"); Add(11, "x.r", "x.race");
        Add(12, "x.source");
        _translations.Add(() => { if (_calendarRows.Children.Count > 0) CalendarControls(); });
        return heading;
    }

    private NumericUpDown CalendarNumber(SeasonRound round, decimal value, decimal maximum, decimal step, string format, Action<decimal> set, string name)
    {
        var box = new NumericUpDown { Minimum = 0, Maximum = maximum, Increment = step, Value = value, FormatString = format, ShowButtonSpinner = false, MinWidth = 0,
            Padding = new Thickness(3, 2), MinHeight = 26, FontSize = 11, Name = name, IsEnabled = !round.Completed };
        box.ValueChanged += (_, _) => { if (CanEdit && box.Value is { } changed) { set(changed); SaveCalendarDraft(); } };
        return box;
    }

    private CheckBox CalendarSession(SeasonRound round, bool value, string tip, Action<bool> set, string name)
    {
        var box = new CheckBox { IsChecked = value, MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Center, Name = name, IsEnabled = !round.Completed };
        ToolTip.SetTip(box, L.Get(tip));
        box.IsCheckedChanged += (_, _) => { if (CanEdit) { set(box.IsChecked == true); SaveCalendarDraft(); } };
        return box;
    }

    private void CalendarControls()
    {
        var old = _refreshing; _refreshing = true;
        try
        {
            _calendarRows.Children.Clear();
            foreach (var round in _calendarDraft)
            {
                var n = round.RoundNumber;
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions(CalendarColumns) };
                var source = new TextBlock { Text = CalendarWord(round.Source), FontSize = 10, Name = $"cal_source_{n}" };
                var track = new ComboBox { MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch, FontSize = 11, ItemsSource = TrackDatabase.All, SelectedItem = TrackDatabase.Find(round.TrackKey), IsEnabled = !round.Completed, Name = $"cal_track_{n}" };
                track.SelectionChanged += (_, _) =>
                {
                    if (!CanEdit || track.SelectedItem is not TrackVariation selected) return;
                    round.TrackKey = selected.Key; round.TrackSource = RoundTrackSource.Chosen;
                    source.Text = CalendarWord(round.Source); SaveCalendarDraft();
                };
                var weather = new ComboBox { MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch, FontSize = 10, Name = $"cal_weather_{n}", IsEnabled = !round.Completed,
                    ItemsSource = SeasonRound.WeatherOptions.Select(word => new Choice(word, () => CalendarWord(word))).ToArray() };
                weather.SelectedItem = weather.Items.OfType<Choice>().FirstOrDefault(c => c.Id == round.Weather);
                weather.SelectionChanged += (_, _) => { if (CanEdit && weather.SelectedItem is Choice choice) { round.Weather = choice.Id; SaveCalendarDraft(); } };
                PlaceCalendarCell(row, new TextBlock { Text = n + (round.Completed ? " ✓" : ""), FontSize = 11 }, 0);
                PlaceCalendarCell(row, track, 1);
                PlaceCalendarCell(row, CalendarNumber(round, round.Laps, 999, 1, "0", v => round.Laps = (int)v, $"cal_laps_{n}"), 2);
                PlaceCalendarCell(row, CalendarNumber(round, round.RaceMinutes, 1440, 1, "0", v => round.RaceMinutes = (int)v, $"cal_minutes_{n}"), 3);
                PlaceCalendarCell(row, CalendarNumber(round, (decimal)round.FuelMultiplier, 100, 0.1m, "0.##", v => round.FuelMultiplier = (float)v, $"cal_fuel_{n}"), 4);
                PlaceCalendarCell(row, CalendarNumber(round, (decimal)round.TyreWearMultiplier, 100, 0.1m, "0.##", v => round.TyreWearMultiplier = (float)v, $"cal_tyres_{n}"), 5);
                PlaceCalendarCell(row, CalendarNumber(round, round.MandatoryStops, 5, 1, "0", v => round.MandatoryStops = (int)v, $"cal_stops_{n}"), 6);
                PlaceCalendarCell(row, weather, 7);
                PlaceCalendarCell(row, CalendarNumber(round, round.WeatherChangeLap, 999, 1, "0", v => round.WeatherChangeLap = (int)v, $"cal_change_{n}"), 8);
                PlaceCalendarCell(row, CalendarSession(round, round.HasPractice, "x.free_practice", v => round.HasPractice = v, $"cal_practice_{n}"), 9);
                PlaceCalendarCell(row, CalendarSession(round, round.HasQualifying, "x.qualifying", v => round.HasQualifying = v, $"cal_qualifying_{n}"), 10);
                PlaceCalendarCell(row, CalendarSession(round, round.HasRace, "x.race", v => round.HasRace = v, $"cal_race_{n}"), 11);
                PlaceCalendarCell(row, source, 12);
                _calendarRows.Children.Add(row);
            }
        }
        finally { _refreshing = old; }
    }

    /// <summary>Only the empty rounds, each with a circuit the calendar does not have yet: a chosen or recognised track stays.</summary>
    private void FillCalendar()
    {
        if (_host.Championship.HasPendingResult) { LoadChampionshipForm(); return; }
        var taken = _calendarDraft.Where(r => !string.IsNullOrWhiteSpace(r.TrackKey)).Select(r => r.TrackKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var pool = TrackDatabase.All.Select(t => t.Key).Where(key => !taken.Contains(key)).OrderBy(_ => Random.Shared.Next()).ToList();
        if (pool.Count == 0) { SayCalendar(L.Get("ui.champ.no_tracks")); return; }
        var filled = 0;
        foreach (var round in _calendarDraft.Where(r => !r.Completed && string.IsNullOrWhiteSpace(r.TrackKey)))
        {
            round.TrackKey = pool[filled++ % pool.Count];
            round.TrackSource = RoundTrackSource.Random;
        }
        CalendarControls(); SaveCalendarDraft();
        SayCalendar(filled > 0 ? L.Get("ui.champ.filled", filled) : L.Get("ui.champ.all_set"));
    }

    /// <summary>A driven round keeps its circuit: its result belongs to it.</summary>
    private void ClearCalendar()
    {
        if (_host.Championship.HasPendingResult) { LoadChampionshipForm(); return; }
        foreach (var round in _calendarDraft.Where(r => !r.Completed)) { round.TrackKey = string.Empty; round.TrackSource = RoundTrackSource.Unset; }
        CalendarControls(); SaveCalendarDraft();
        SayCalendar(L.Get("ui.champ.cleared"));
    }

    private void SayCalendar(string message) { _host.UseProfile(_profile, h => h.Championship.SetStatus(message)); RefreshChampionship(); }
}
