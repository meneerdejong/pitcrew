using System.Globalization;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Media;
using PitCrewSharp.Core.Strategy;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private Views.WindowsSourceLayout _carloLayout = null!;
    private bool _carloFieldsRefresh;
    private long _carloSessionGeneration;
    private RacePlan? _carloDisplayedPlan;
    private int _carloPlanRevision;
    private static readonly float[] CarloMultipliers = [0, .5f, 1, 2, 3, 4, 5, 6, 7];
    private T CarloControl<T>(string name) where T : Control => (T)_carloLayout.Named[name];
    private Control BuildWindowsCarloPage()
    {
        _carloLayout = new Views.WindowsSourceLayout(action => _translations.Add(action));
        var root = _carloLayout.Build("DashContent2", new Dictionary<string, Control> { ["CarloStrategyText"] = _strategyText, ["CarloLiveAdviceText"] = _setupText, ["CarloSetupOptionsPanel"] = _setupOptionsPanel });
        InitSetupOptions();
        foreach (var name in new[] { "CarloFuelMultCombo", "CarloTyreMultCombo" })
        {
            var combo = CarloControl<ComboBox>(name);
            combo.ItemsSource = CarloMultipliers.Select(m => new Views.WindowsSourceChoice { Content = m == 0 ? L.Get("ui.carlo.mult_off") : RacePlan.Multiplier(m), Tag = m }).ToArray();
        }
        foreach (var name in new[] { "CarloLengthBox", "CarloWeatherLapBox" }) CarloControl<TextBox>(name).TextChanged += (_, _) => SaveWindowsCarloPlan();
        foreach (var name in new[] { "CarloLengthKindCombo", "CarloFuelMultCombo", "CarloTyreMultCombo", "CarloStopsCombo", "CarloWeatherCombo", "CarloReserveCombo" }) CarloControl<ComboBox>(name).SelectionChanged += (_, _) => SaveWindowsCarloPlan();
        foreach (var name in new[] { "CarloRefuelCheck", "CarloStopTyresCheck", "CarloFormationCheck", "CarloExtraLapCheck" }) CarloControl<CheckBox>(name).IsCheckedChanged += (_, _) => SaveWindowsCarloPlan();
        CarloControl<CheckBox>("CarloUseChampCheck").IsCheckedChanged += (_, _) =>
        {
            if (_carloFieldsRefresh || !CanEdit) return;
            _host.UseProfile(_profile, h => h.SetUseChampionshipPlan(CarloControl<CheckBox>("CarloUseChampCheck").IsChecked == true));
            UpdateWindowsCarloPlanSource();
        };
        _profileRefresh.Add(() =>
        {
            _carloSessionGeneration++; _planDraft = _host.RacePlan; _carloDisplayedPlan = null;
            _displayedStrategy = null; _displayedAdvice = null; _displayedMap = null;
            _strategyText.Text = L.Get("ui.carlo.plan_enter_length"); _setupText.Text = L.Get("ui.carlo.not_enough");
            CarloControl<TextBlock>("DashCarloAdvice").Text = L.Get("x.select_a_session_to_receive_setup_advice");
            foreach (var name in new[] { "DashCarloPriorityPanel", "DashCarloSetupPanel", "DashCarloProblemsPanel" }) _carloLayout.Named[name].IsVisible = false;
            ShowWindowsCarloPlan(_planDraft); UpdateWindowsCarloPlanSource();
        });
        _translations.Add(() =>
        {
            foreach (var name in new[] { "CarloFuelMultCombo", "CarloTyreMultCombo" })
                foreach (var item in CarloControl<ComboBox>(name).Items.OfType<Views.WindowsSourceChoice>())
                    if (item.Tag is float value) item.Content = value == 0 ? L.Get("ui.carlo.mult_off") : RacePlan.Multiplier(value);
            _engineeringLanguage = ""; UpdateEngineeringHud();
        });
        return new ScrollViewer { Content = root };
    }
    private void SaveWindowsCarloPlan()
    {
        if (_carloFieldsRefresh || !CanEdit || !CarloControl<WrapPanel>("CarloPlanFields").IsEnabled) return;
        int Length(string name) => int.TryParse(CarloControl<TextBox>(name).Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? Math.Max(0, n) : 0;
        int Index(string name) => Math.Max(0, CarloControl<ComboBox>(name).SelectedIndex);
        float Mult(string name) => CarloMultipliers[Math.Clamp(Index(name), 0, CarloMultipliers.Length - 1)];
        bool Flag(string name) => CarloControl<CheckBox>(name).IsChecked == true;
        bool minutes = Index("CarloLengthKindCombo") == 1;
        _planDraft = new RacePlan
        {
            LengthKind = minutes ? RaceLength.Minutes : RaceLength.Laps,
            Laps = minutes ? 0 : Length("CarloLengthBox"), Minutes = minutes ? Length("CarloLengthBox") : 0,
            FuelMultiplier = Mult("CarloFuelMultCombo"), TyreWearMultiplier = Mult("CarloTyreMultCombo"),
            RefuellingAllowed = Flag("CarloRefuelCheck"), MandatoryStops = Index("CarloStopsCombo"),
            MandatoryTyreChange = Flag("CarloStopTyresCheck"), Weather = (WeatherForecast)Index("CarloWeatherCombo"),
            WeatherChangeLap = Length("CarloWeatherLapBox"), ReserveLaps = new[] { .5f, 1, 2 }[Math.Clamp(Index("CarloReserveCombo"), 0, 2)],
            FormationLap = Flag("CarloFormationCheck"), ExtraLap = Flag("CarloExtraLapCheck"), Source = "handmatig"
        };
        SavePlanDraft();
    }
    private void ShowWindowsCarloPlan(RacePlan plan)
    {
        _carloFieldsRefresh = true;
        try
        {
            CarloControl<TextBox>("CarloLengthBox").Text = (plan.LengthKind == RaceLength.Minutes ? plan.Minutes : plan.Laps).ToString(CultureInfo.InvariantCulture);
            CarloControl<TextBox>("CarloWeatherLapBox").Text = plan.WeatherChangeLap.ToString(CultureInfo.InvariantCulture);
            CarloControl<ComboBox>("CarloLengthKindCombo").SelectedIndex = plan.LengthKind == RaceLength.Minutes ? 1 : 0;
            CarloControl<ComboBox>("CarloFuelMultCombo").SelectedIndex = Enumerable.Range(0, CarloMultipliers.Length).OrderBy(i => Math.Abs(CarloMultipliers[i] - plan.FuelMultiplier)).First();
            CarloControl<ComboBox>("CarloTyreMultCombo").SelectedIndex = Enumerable.Range(0, CarloMultipliers.Length).OrderBy(i => Math.Abs(CarloMultipliers[i] - plan.TyreWearMultiplier)).First();
            CarloControl<ComboBox>("CarloStopsCombo").SelectedIndex = Math.Clamp(plan.MandatoryStops, 0, 3);
            CarloControl<ComboBox>("CarloWeatherCombo").SelectedIndex = (int)plan.Weather;
            CarloControl<ComboBox>("CarloReserveCombo").SelectedIndex = plan.ReserveLaps <= .5f ? 0 : plan.ReserveLaps >= 2 ? 2 : 1;
            CarloControl<CheckBox>("CarloRefuelCheck").IsChecked = plan.RefuellingAllowed;
            CarloControl<CheckBox>("CarloStopTyresCheck").IsChecked = plan.MandatoryTyreChange;
            CarloControl<CheckBox>("CarloFormationCheck").IsChecked = plan.FormationLap;
            CarloControl<CheckBox>("CarloExtraLapCheck").IsChecked = plan.ExtraLap;
            CarloControl<CheckBox>("CarloUseChampCheck").IsChecked = _host.UseChampionshipPlan;
        }
        finally { _carloFieldsRefresh = false; }
    }
    private void UpdateWindowsCarloPlanSource()
    {
        if (_carloLayout == null) return;
        var round = _host.UseChampionshipPlan && _host.Frame is { } frame ? _host.Championship.RoundPlanFor(frame) : null;
        var fields = CarloControl<WrapPanel>("CarloPlanFields");
        // A new race dropped the old race's length and stops from the plan made by hand: the fields show what holds now
        if (_host.RacePlanRevision != _carloPlanRevision)
        {
            _carloPlanRevision = _host.RacePlanRevision;
            _planDraft = _host.RacePlan;
            if (fields.IsEnabled) ShowWindowsCarloPlan(_planDraft);
        }
        if (round is { } selected && selected.ToRacePlan() is { } plan)
        {
            if (_carloDisplayedPlan == null || JsonSerializer.Serialize(plan) != JsonSerializer.Serialize(_carloDisplayedPlan)) { ShowWindowsCarloPlan(plan); _carloDisplayedPlan = plan; }
            fields.IsEnabled = false; CarloControl<TextBlock>("CarloPlanSourceText").Text = L.Get("ui.carlo.plan_from_champ", selected.RoundNumber, selected.TrackDisplay);
        }
        else
        {
            if (!fields.IsEnabled) ShowWindowsCarloPlan(_planDraft);
            _carloDisplayedPlan = null; fields.IsEnabled = true;
            CarloControl<TextBlock>("CarloPlanSourceText").Text = L.Get(_planDraft.IsSet ? "ui.carlo.plan_manual" : "ui.carlo.plan_enter_length");
        }
    }
    private async Task LoadWindowsCarloSessionAsync(CancellationToken token)
    {
        var generation = ++_carloSessionGeneration;
        CarloControl<TextBlock>("DashCarloAdvice").Text = L.Get("x.select_a_session_to_receive_setup_advice");
        foreach (var name in new[] { "DashCarloPriorityPanel", "DashCarloSetupPanel", "DashCarloProblemsPanel" }) _carloLayout.Named[name].IsVisible = false;
        CarloControl<ItemsControl>("DashCarloSetupList").ItemsSource = null;
        CarloControl<ItemsControl>("DashCarloPriorityList").ItemsSource = null;
        var session = SelectedDashboardSessions().FirstOrDefault(s => s.Id == _selectedSession) ?? SelectedDashboardSessions().FirstOrDefault();
        if (session == null) return;
        await _host.EnsureSessionTelemetryAsync(session.Id, token);
        if (!Current(token) || generation != _carloSessionGeneration) return;
        Task<CoachingResult>? reporting = null; Task<SetupAdviceResult?>? analyzing = null;
        if (!_host.UseProfile(token, h => { reporting = h.ReportAsync(session.Id, "Carlo"); analyzing = h.SetupAdviceAsync(session.Id); })) return;
        var report = await reporting!; var advice = await analyzing!;
        if (!Current(token) || generation != _carloSessionGeneration) return;
        CarloControl<TextBlock>("DashCarloAdvice").Text = report.Text;
        if (advice == null) return;
        static IBrush Severity(string value) => value == "red" ? new SolidColorBrush(Color.Parse("#e63946")) : value == "yellow" ? Brushes.Gold : new SolidColorBrush(Color.Parse("#4ecdc4"));
        var categories = advice.Categories.Select(c => new
        {
            c.Category, StatusColor = Severity(c.Status),
            CurrentValues = string.Join(" | ", c.CurrentValues.Select(kv => SetupValueDisplay.Format(kv.Key, JsonSerializer.SerializeToElement(kv.Value)))),
            Recommendations = c.Recommendations.Select(r => new { r.Text, r.Detail, SeverityColor = Severity(r.Severity) }).ToArray()
        }).ToArray();
        CarloControl<ItemsControl>("DashCarloSetupList").ItemsSource = categories;
        _carloLayout.Named["DashCarloSetupPanel"].IsVisible = categories.Length > 0;
        CarloControl<ItemsControl>("DashCarloPriorityList").ItemsSource = advice.PriorityRecommendations.Select((r, index) => new { Index = (index + 1) + ".", r.Text, SeverityColor = Severity(r.Severity) }).ToArray();
        _carloLayout.Named["DashCarloPriorityPanel"].IsVisible = advice.PriorityRecommendations.Count > 0;
    }
}
