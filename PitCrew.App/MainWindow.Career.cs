using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using PitCrewSharp.Core.Championship;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.App;

/// <summary>
/// Career mode on the championship tab: a season per step of <see cref="Career.Ladder"/>, from rental karts up. A career
/// season is an ordinary championship that this sets up (class, calendar, field size, AI level) and then generates and
/// writes to AMS2 with the tab's own buttons' code, so everything the championship does (rubber banding, paddock,
/// betting, server push) works the same. After the last round <see cref="CareerAfterRound"/> decides: up a step, or
/// another season on this one.
/// </summary>
public partial class MainWindow
{
    private CareerState? _career;

    private string CareerPath => System.IO.Path.Combine(
        System.IO.Path.GetDirectoryName(ChampStatePath) ?? _pitcrewFolder, "career.json");

    private void LoadCareer()
    {
        try
        {
            _career = CareerState.Load(CareerPath);
            CareerAfterRound();   // a season that ended while the app was closed
            UpdateCareerPanel();
        }
        catch (Exception ex)
        {
            LogAction("CareerLoadError", ex.Message);
        }
    }

    private void SaveCareer()
    {
        try { _career?.Save(CareerPath); }
        catch (Exception ex) { LogAction("CareerSaveError", ex.Message); }
    }

    /// <summary>Is the championship on the tab the career's season?</summary>
    private bool CareerSeasonRunning =>
        _career is { Active: true } c && !string.IsNullOrEmpty(c.CurrentSeasonId) && c.CurrentSeasonId == _champSeasonId
        && _champEngine != null;

    private static string StepName(CareerStep step) => L.Get("ui.career.step." + step.Key);

    private void UpdateCareerPanel()
    {
        if (CareerStatusText == null) return;
        CareerSeasonButton.IsEnabled = true;
        var c = _career;
        if (c is not { Active: true })
        {
            CareerStatusText.Text = L.Get("x.career_intro");
            CareerSeasonButton.Content = L.Get("x.career_start");
            CareerStopButton.Visibility = Visibility.Collapsed;
            return;
        }

        CareerStopButton.Visibility = Visibility.Visible;
        var step = Career.Ladder[Math.Clamp(c.Step, 0, Career.Ladder.Count - 1)];
        if (c.Completed)
        {
            CareerStatusText.Text = L.Get("ui.career.completed", c.Season);
            CareerSeasonButton.Content = L.Get("x.career_start");
            return;
        }
        if (CareerSeasonRunning)
        {
            var cls = VehicleClasses.FindByFileName(_champEngine!.VehicleClassName)?.DisplayName ?? _champEngine.VehicleClassName;
            CareerStatusText.Text = L.Get("ui.career.status", c.Step + 1, Career.Ladder.Count, StepName(step), c.Season, cls,
                Math.Min(_champEngine.CurrentRound, _champEngine.Calendar.Count), _champEngine.Calendar.Count,
                Career.PlayerPosition(_champEngine), Career.PromotionPlaces);
            CareerSeasonButton.Content = L.Get("x.career_next");
            CareerSeasonButton.IsEnabled = false;
            return;
        }
        var last = c.History.LastOrDefault();
        CareerStatusText.Text = last == null
            ? L.Get("ui.career.ready", c.Step + 1, Career.Ladder.Count, StepName(step))
            : L.Get(last.Promoted ? "ui.career.promoted" : "ui.career.stayed", last.Position, StepName(step), c.Step + 1, Career.Ladder.Count);
        CareerSeasonButton.Content = L.Get("x.career_next");
        CareerSeasonButton.IsEnabled = true;
    }

    private async void CareerSeason_Click(object sender, RoutedEventArgs e)
    {
        // async void: everything caught, or the process goes down.
        try
        {
            if (_career is not { Active: true } || _career.Completed)
            {
                if (_champEngine != null && !_champEngine.IsFinished && !CareerSeasonRunning
                    && MessageBox.Show(L.Get("ui.career.replace_championship"), L.Get("x.career"),
                        MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
                    return;
                _career = new CareerState { Active = true };
                LogAction("CareerStart");
            }
            if (CareerSeasonRunning && !_champEngine!.IsFinished)
            {
                ChampStatus(L.Get("ui.career.season_running"));
                return;
            }
            await StartCareerSeasonAsync();
        }
        catch (Exception ex)
        {
            LogAction("CareerError", ex.Message);
            ChampStatus(L.Get("ui.career.failed", ex.Message));
        }
    }

    private void CareerStop_Click(object sender, RoutedEventArgs e)
    {
        if (_career == null) return;
        if (MessageBox.Show(L.Get("ui.career.stop_confirm"), L.Get("x.career"),
                MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        _career.Active = false;
        SaveCareer();
        LogAction("CareerStop", $"step {_career.Step + 1}, {_career.Season} seasons");
        UpdateCareerPanel();
    }

    /// <summary>
    /// Set the tab up for the next career season and generate it: a class of the step, a calendar of fitting tracks, a
    /// field that fits the cars and grids, the AI at the player's level (never below the step's), then off to AMS2 and,
    /// logged in, to the server the way the Start button does. That last step was missing: a career season was never
    /// registered, and its rounds went to the id of the previous season that was still here (October 2026).
    /// </summary>
    private async Task StartCareerSeasonAsync()
    {
        var c = _career!;
        var plan = Career.PlanSeason(c, f => LiveryDatabase.GetLiveries(f).Count, TrackDatabase.All, SeedFieldSize,
            Random.Shared, out var problem);
        if (plan == null)
        {
            ChampStatus(problem == CareerPlanProblem.NoClass
                ? L.Get("ui.career.no_class", StepName(Career.Ladder[c.Step]))
                : L.Get("ui.champ.no_tracks"));
            return;
        }
        var (step, vehicleClass, calendar, field, level) = (plan.Step, plan.Class, plan.Calendar, plan.FieldSize, plan.Level);

        // The tab's controls, as if the player had chosen them, then its own Generate
        if (ChampClassCombo.ItemsSource is System.Collections.Generic.IEnumerable<VehicleClass> items)
            ChampClassCombo.SelectedItem = items.FirstOrDefault(x => x.FileName == vehicleClass.FileName);
        ChampRoundsBox.Text = calendar.Count.ToString(CultureInfo.InvariantCulture);
        SyncCalendarLength();
        for (int i = 0; i < _champCalendar.Count && i < calendar.Count; i++)
        {
            _champCalendar[i].TrackKey = calendar[i].Key;
            _champCalendar[i].TrackSource = RoundTrackSource.Chosen;
        }
        ChampCalendarGrid?.Items.Refresh();
        ChampDriversBox.Text = field.ToString(CultureInfo.InvariantCulture);
        ChampLevelSlider.Value = level;

        var before = _champSeasonId;
        ChampGenerate_Click(this, new RoutedEventArgs());
        if (_champEngine == null || _champSeasonId == before) return;   // Generate said why

        Career.BeginSeason(c, _champEngine, _champSeasonId, vehicleClass.FileName, level);
        SaveChampState();
        SaveCareer();

        var export = ExportFieldToGame(vehicleClass);
        LogAction("CareerSeason", $"season {c.Season}, step {c.Step + 1} {step.Key}, {vehicleClass.FileName}, level {level}, {field} AI, {calendar.Count} rounds");
        ChampStatus(L.Get("ui.career.season_started", c.Season, StepName(step), vehicleClass.DisplayName, calendar.Count,
            field, level, string.Join(", ", calendar.Select(t => t.Display)))
            + (export.Ok ? "" : "\n" + export.Message));
        UpdateCareerPanel();

        if (_apiClient.IsLoggedIn)
            LogAction("CareerSeasonRegistered", await RegisterSeasonAsync(vehicleClass) switch
            {
                null => "failed",
                true => "with title book",
                false => "without title book",
            });
    }

    /// <summary>After a processed round (and at start): a career season whose last round is driven is closed.</summary>
    private void CareerAfterRound()
    {
        try
        {
            if (!CareerSeasonRunning || !_champEngine!.IsFinished) { UpdateCareerPanel(); return; }
            var c = _career!;
            var outcome = Career.CloseSeason(c, _champEngine);
            var last = c.History[^1];
            SaveCareer();
            LogAction("CareerSeasonDone", $"{outcome}: P{last.Position} of {last.FieldSize}, {last.Points} pts, step {c.Step + 1}");
            var step = Career.Ladder[c.Step];
            ShowChat(outcome switch
            {
                CareerOutcome.Completed => L.Get("ui.career.completed", c.Season),
                CareerOutcome.Promoted => L.Get("ui.career.promoted", last.Position, StepName(step), c.Step + 1, Career.Ladder.Count),
                _ => L.Get("ui.career.stayed", last.Position, StepName(step), c.Step + 1, Career.Ladder.Count),
            });
            UpdateCareerPanel();
        }
        catch (Exception ex)
        {
            LogAction("CareerError", ex.Message);
        }
    }
}
