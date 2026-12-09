using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using PitCrewSharp.Core.Championship;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private async Task SmokeCalendarAsync(Action<string, bool> check)
    {
        Navigate("championship"); await Task.Delay(120);
        _calendarDraft.Clear(); _champRounds.Value = 3; ResizeCalendar();
        _host.Championship.Generate(VehicleClasses.All[0].FileName, 4, 5, _calendarDraft.Select((r, i) => new SeasonRound { RoundNumber = i + 1, Laps = 10 }).ToList(), L.Lang, "Driver");
        LoadChampionshipForm(); await Task.Delay(60);
        T Cell<T>(string name) where T : Control => (T)_calendarRows.Children.OfType<Control>().Select(row => FindNamed(row, name)).First(found => found != null)!;
        SeasonRound Saved(int number) => _host.Championship.Snapshot.Season!.Calendar.First(r => r.RoundNumber == number);
        void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));

        check("calendar_shows_every_windows_column", _calendarRows.Children.Count == 3 && _calendarRows.Children[0] is Grid { Children.Count: 13 });
        _champShowBuilder?.Invoke();
        await Task.Delay(200);
        var first = (Grid)_calendarRows.Children[0];
        check("calendar_cells_fit_the_window", first.Children.All(cell => cell.Bounds.Width >= 6 && cell.TranslatePoint(new Point(cell.Bounds.Width, 0), this) is { } corner && corner.X <= Bounds.Width));
        check("calendar_circuit_stays_readable", Cell<ComboBox>("cal_track_1").Bounds.Width >= 160);
        Cell<NumericUpDown>("cal_minutes_2").Value = 30; Cell<NumericUpDown>("cal_laps_2").Value = 0;
        Cell<NumericUpDown>("cal_fuel_2").Value = 1.5m; Cell<NumericUpDown>("cal_tyres_2").Value = 2m;
        Cell<NumericUpDown>("cal_stops_2").Value = 1; Cell<NumericUpDown>("cal_change_2").Value = 7;
        Cell<ComboBox>("cal_weather_2").SelectedIndex = 2;
        Cell<CheckBox>("cal_practice_2").IsChecked = true; Cell<CheckBox>("cal_qualifying_2").IsChecked = false;
        await Task.Delay(30);
        var round = Saved(2);
        check("calendar_edits_reach_the_season", round is { RaceMinutes: 30, Laps: 0, FuelMultiplier: 1.5f, TyreWearMultiplier: 2f, MandatoryStops: 1, WeatherChangeLap: 7, HasPractice: true, HasQualifying: false, Weather: "Regen verwacht" });
        check("calendar_weather_is_translated_and_stored_in_dutch", Cell<ComboBox>("cal_weather_2").SelectedItem?.ToString() == L.Get("x.rain_expected"));

        Cell<ComboBox>("cal_track_1").SelectedItem = TrackDatabase.All[1]; await Task.Delay(30);
        check("calendar_chosen_track_says_so", Saved(1).TrackSource == RoundTrackSource.Chosen && Cell<TextBlock>("cal_source_1").Text == L.Get("ui.champ.src_chosen"));
        var fill = (Button)FindNamed(_pages["championship"], "champ_fill")!; var clear = (Button)FindNamed(_pages["championship"], "champ_clear")!;
        Click(fill); await Task.Delay(40);
        var keys = _host.Championship.Snapshot.Season!.Calendar.Select(r => r.TrackKey).ToList();
        check("calendar_fill_keeps_the_chosen_track", keys[0] == TrackDatabase.All[1].Key && keys.All(k => k.Length > 0) && keys.Distinct().Count() == 3);
        check("calendar_fill_says_how_many", _champStatus.Text == L.Get("ui.champ.filled", 2));
        Click(fill); await Task.Delay(40);
        check("calendar_fill_on_a_full_calendar_changes_nothing", _host.Championship.Snapshot.Season!.Calendar.Select(r => r.TrackKey).SequenceEqual(keys) && _champStatus.Text == L.Get("ui.champ.all_set"));
        Click(clear); await Task.Delay(40);
        check("calendar_clear_empties_the_tracks_only", _host.Championship.Snapshot.Season!.Calendar.All(r => r.TrackKey.Length == 0 && r.TrackSource == RoundTrackSource.Unset)
            && Saved(2) is { RaceMinutes: 30, MandatoryStops: 1 } && _champStatus.Text == L.Get("ui.champ.cleared"));

        _host.UpdateSettings(s => s.Language = "nl"); await Task.Delay(120);
        check("calendar_follows_the_language", Cell<ComboBox>("cal_weather_2").SelectedItem?.ToString() == L.Get("x.rain_expected") && L.Lang == "nl");
        _host.UpdateSettings(s => s.Language = "en"); await Task.Delay(120);
    }
}
