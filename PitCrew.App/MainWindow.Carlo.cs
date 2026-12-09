using System;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using PitCrewSharp.Core.Championship;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.Setup;
using PitCrewSharp.Core.Strategy;
using PitCrewSharp.Services.Localization;
using PitCrewSharp.Views;

namespace PitCrewSharp.App;

/// <summary>
/// Carlo's pagina: het raceplan (wat hij over de race moet weten), zijn
/// strategie en zijn setupadvies.
///
/// Het plan komt uit de kampioenschapskalender als daar een ronde op dit
/// circuit staat; anders uit wat de speler hier invult. Wat Carlo in een
/// sessie meet (verbruik, rondetijd, slijtage) wordt per spel/baan/auto
/// bewaard, zodat hij in de race van hetzelfde weekend meteen een plan heeft.
/// </summary>
public partial class MainWindow
{
    // Tot InitCarlo klaar is: de velden vuren al tijdens InitializeComponent.
    private bool _carloPlanLoading = true;
    private RacePlan _carloManualPlan = new() { Source = "handmatig" };
    private string _carloGame = "", _carloTrack = "", _carloVariation = "", _carloCar = "";

    /// <summary>
    /// What the driver told Carlo about the race on the radio (TalkBack.Race) while a championship round's plan applies: laid
    /// over that plan on this track (the round's own plan is not changed). With his own plan it goes into that plan instead.
    /// </summary>
    private readonly List<PitCrewSharp.Core.Coaching.RaceFacts> _carloSpoken = new();

    private static readonly float[] CarloMultipliers = { 0f, 0.5f, 1f, 2f, 3f, 4f, 5f, 6f, 7f };

    /// <summary>Hoe lang een meting "van dit weekend" is.</summary>
    private static readonly TimeSpan CarloWeekend = TimeSpan.FromDays(3);

    private void InitCarlo()
    {
        _carloPlanLoading = true;
        foreach (var combo in new[] { CarloFuelMultCombo, CarloTyreMultCombo })
        {
            combo.Items.Clear();
            foreach (var m in CarloMultipliers)
                combo.Items.Add(new ComboBoxItem { Content = m == 0 ? L.Get("ui.carlo.mult_off") : RacePlan.Multiplier(m), Tag = m });
        }
        try
        {
            if (_localStore.GetCoachSetting("ui_carlo_use_champ") is { } useChamp)
                CarloUseChampCheck.IsChecked = useChamp.Equals("True", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            LogAction("CarloSettingsError", ex.Message);
        }

        _coachingEngine.OnCarloStrategy += (_, snapshot) =>
            Dispatcher.BeginInvoke(() => UpdateCarloStrategyUi(snapshot));
        _coachingEngine.OnCarloSetupAdvice += (_, advice) =>
            Dispatcher.BeginInvoke(() => ShowCarloAdvice(advice));
        _coachingEngine.OnCarloMeasurement += (_, history) =>
            Dispatcher.BeginInvoke(() => SaveCarloMeasurement(history));

        LoadCarloPlan();
        ApplyCarloPlan();
        InitSetupOptions();
    }

    // ═══════════════════════════════════════════════════════════════
    // Het plan
    // ═══════════════════════════════════════════════════════════════

    private void LoadCarloPlan()
    {
        try
        {
            var json = _localStore.GetCoachSetting("ui_carlo_plan");
            if (!string.IsNullOrEmpty(json) && JsonSerializer.Deserialize<RacePlan>(json) is { } plan)
                _carloManualPlan = plan;
        }
        catch (Exception ex)
        {
            LogAction("CarloPlanLoadError", ex.Message);
        }
        _carloManualPlan.Source = "handmatig";
        ShowPlanInFields(_carloManualPlan);
    }

    private void CarloPlan_Changed(object sender, RoutedEventArgs e)
    {
        if (_carloPlanLoading || CarloPlanFields == null || !CarloPlanFields.IsEnabled) return;
        _carloManualPlan = PlanFromFields();
        StampCarloPlan();
        SaveUiSetting("carlo_plan", JsonSerializer.Serialize(_carloManualPlan));
        ApplyCarloPlan();
    }

    /// <summary>
    /// The plan the player just made belongs to the race he is in (game, track, layout), or to the first one that starts when
    /// no game is connected (RacePlan.MadeFor): it does not go along to another track or another game.
    /// </summary>
    private void StampCarloPlan()
    {
        _carloManualPlan.MadeAt = DateTime.UtcNow;
        _carloManualPlan.MadeFor = _memoryReader?.IsConnected == true && _carloTrack.Length > 0
            ? RacePlan.RaceKey(_carloGame, _carloTrack, _carloVariation) : "";
    }

    private void CarloUseChamp_Changed(object sender, RoutedEventArgs e)
    {
        if (_carloPlanLoading || CarloPlanFields == null) return;
        SaveUiSetting("carlo_use_champ", (CarloUseChampCheck.IsChecked ?? true).ToString());
        ApplyCarloPlan();
    }

    /// <summary>
    /// Welk plan geldt nu: de kampioenschapsronde op dit circuit, of het eigen
    /// plan. Gaat naar Carlo en naar het scherm.
    /// </summary>
    private void ApplyCarloPlan()
    {
        if (CarloPlanFields == null) return;

        var round = CarloUseChampCheck.IsChecked == true ? ChampRoundForCarlo() : null;
        var champPlan = round?.ToRacePlan();
        RacePlan plan;
        if (champPlan != null)
        {
            plan = champPlan;
            foreach (var spoken in _carloSpoken) spoken.ApplyTo(plan);
            ShowPlanInFields(plan);
            CarloPlanFields.IsEnabled = false;
            CarloPlanSourceText.Text = L.Get("ui.carlo.plan_from_champ", round!.RoundNumber, round.TrackDisplay);
        }
        else
        {
            plan = _carloManualPlan;
            if (!CarloPlanFields.IsEnabled) ShowPlanInFields(plan);
            CarloPlanFields.IsEnabled = true;
            CarloPlanSourceText.Text = plan.IsSet ? L.Get("ui.carlo.plan_manual") : L.Get("ui.carlo.plan_enter_length");
        }

        _coachingEngine.SetRacePlan(plan);
        LogAction("CarloPlan", $"{plan.Source}: {plan.Describe()}");
    }

    /// <summary>
    /// The driver told Carlo about the race on the radio ("the race is 20 laps, one mandatory stop, rain around lap 12"): into
    /// the plan that applies now, and Carlo says back what he took. Returns who answered, or null.
    /// </summary>
    private string? TellCarloRace(PitCrewSharp.Core.Coaching.RaceFacts facts)
    {
        if (CarloPlanFields != null && !CarloPlanFields.IsEnabled)
            _carloSpoken.Add(facts);
        else
        {
            facts.ApplyTo(_carloManualPlan);
            _carloManualPlan.Source = "handmatig";
            StampCarloPlan();
            SaveUiSetting("carlo_plan", JsonSerializer.Serialize(_carloManualPlan));
            ShowPlanInFields(_carloManualPlan);
        }
        ApplyCarloPlan();
        return _coachingEngine.ConfirmRaceInfo(facts).Length > 0 ? "Race info by Carlo" : null;
    }

    /// <summary>
    /// De kampioenschapsronde op het circuit waar nu gereden wordt. Alleen
    /// AMS2 (de kalender is een AMS2-kalender); buiten een sessie niets.
    /// </summary>
    private SeasonRound? ChampRoundForCarlo()
    {
        if (_champEngine == null || _champCalendar.Count == 0 || string.IsNullOrEmpty(_carloTrack)) return null;
        if (!IsAms2(_carloGame)) return null;
        var match = TrackDatabase.Match(_carloTrack, _carloVariation);
        if (match == null) return null;
        var rounds = _champCalendar.Where(r => string.Equals(r.TrackKey, match.Key, StringComparison.OrdinalIgnoreCase)).ToList();
        return rounds.FirstOrDefault(r => !r.Completed) ?? rounds.FirstOrDefault();
    }

    private RacePlan PlanFromFields()
    {
        int.TryParse(CarloLengthBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var length);
        int.TryParse(CarloWeatherLapBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var weatherLap);
        bool minutes = CarloLengthKindCombo.SelectedIndex == 1;
        return new RacePlan
        {
            LengthKind = minutes ? RaceLength.Minutes : RaceLength.Laps,
            Laps = minutes ? 0 : Math.Max(0, length),
            Minutes = minutes ? Math.Max(0, length) : 0,
            FuelMultiplier = SelectedMultiplier(CarloFuelMultCombo),
            TyreWearMultiplier = SelectedMultiplier(CarloTyreMultCombo),
            RefuellingAllowed = CarloRefuelCheck.IsChecked ?? true,
            MandatoryStops = Math.Max(0, CarloStopsCombo.SelectedIndex),
            MandatoryTyreChange = CarloStopTyresCheck.IsChecked ?? false,
            Weather = (WeatherForecast)Math.Max(0, CarloWeatherCombo.SelectedIndex),
            WeatherChangeLap = Math.Max(0, weatherLap),
            ReserveLaps = CarloReserveCombo.SelectedItem is ComboBoxItem { Tag: string tag }
                          && float.TryParse(tag, NumberStyles.Float, CultureInfo.InvariantCulture, out var reserve) ? reserve : 1f,
            FormationLap = CarloFormationCheck.IsChecked ?? false,
            ExtraLap = CarloExtraLapCheck.IsChecked ?? false,
            Source = "handmatig",
        };
    }

    private void ShowPlanInFields(RacePlan plan)
    {
        _carloPlanLoading = true;
        try
        {
            bool minutes = plan.LengthKind == RaceLength.Minutes;
            CarloLengthKindCombo.SelectedIndex = minutes ? 1 : 0;
            CarloLengthBox.Text = (minutes ? plan.Minutes : plan.Laps).ToString(CultureInfo.InvariantCulture);
            SelectMultiplier(CarloFuelMultCombo, plan.FuelMultiplier);
            SelectMultiplier(CarloTyreMultCombo, plan.TyreWearMultiplier);
            CarloRefuelCheck.IsChecked = plan.RefuellingAllowed;
            CarloStopsCombo.SelectedIndex = Math.Clamp(plan.MandatoryStops, 0, 3);
            CarloStopTyresCheck.IsChecked = plan.MandatoryTyreChange;
            CarloWeatherCombo.SelectedIndex = (int)plan.Weather;
            CarloWeatherLapBox.Text = plan.WeatherChangeLap.ToString(CultureInfo.InvariantCulture);
            CarloReserveCombo.SelectedIndex = plan.ReserveLaps <= 0.5f ? 0 : plan.ReserveLaps >= 2f ? 2 : 1;
            CarloFormationCheck.IsChecked = plan.FormationLap;
            CarloExtraLapCheck.IsChecked = plan.ExtraLap;
        }
        finally
        {
            _carloPlanLoading = false;
        }
    }

    private static float SelectedMultiplier(ComboBox combo) =>
        combo.SelectedItem is ComboBoxItem { Tag: float m } ? m : 1f;

    private static void SelectMultiplier(ComboBox combo, float value)
    {
        var best = combo.Items.OfType<ComboBoxItem>()
            .OrderBy(i => Math.Abs((i.Tag is float m ? m : 1f) - value)).FirstOrDefault();
        combo.SelectedItem = best;
    }

    // ═══════════════════════════════════════════════════════════════
    // Sessie: plan kiezen, en wat Carlo al weet
    // ═══════════════════════════════════════════════════════════════

    /// <summary>Na OnSessionStart: het plan voor dit circuit, en eerdere metingen.</summary>
    private void CarloSessionStarted(TelemetryData t)
    {
        try
        {
            _carloGame = _memoryReader.GameName ?? "";
            if (t.TrackName != _carloTrack) _carloSpoken.Clear();   // what was said on the radio was about that track
            _carloTrack = t.TrackName;
            _carloVariation = t.TrackVariation ?? "";
            _carloCar = t.CarName;
            // A plan made by hand for another race (another track, another game, or saved before plans knew their race) does
            // not hold here: its length, stops and forecast go, the rest stays.
            var forHere = _carloManualPlan.ForRace(RacePlan.RaceKey(_carloGame, _carloTrack, _carloVariation), out bool planChanged, out bool planDropped);
            if (planChanged)
            {
                if (planDropped) LogAction("CarloPlan", $"made for another race, not used here: {_carloManualPlan.Describe()} (made for '{_carloManualPlan.MadeFor}')");
                _carloManualPlan = forHere;
                SaveUiSetting("carlo_plan", JsonSerializer.Serialize(_carloManualPlan));
                if (CarloPlanFields is { IsEnabled: true }) ShowPlanInFields(_carloManualPlan);
            }
            ApplyCarloPlan();

            if (_coachingEngine.Engineer?.Car is { } car)
                CarloCarProfileText.Text = DescribeCarProfile(car);

            // Eerst wat Carlo dit weekend zelf gemeten heeft (met de instelling
            // van toen); anders eerdere sessies op deze baan uit de database.
            var weekend = LoadCarloWeekend();
            if (weekend != null)
            {
                _coachingEngine.SetCarloHistory(weekend);
                return;
            }

            var game = _carloGame;
            var track = t.TrackName;
            var carName = t.CarName;
            var sessionId = _currentSessionId;
            var fuelMultiplier = _coachingEngine.Engineer?.Plan.FuelMultiplier ?? 1f;
            var tyreMultiplier = _coachingEngine.Engineer?.Plan.TyreWearMultiplier ?? 1f;
            _ = Task.Run(() => _localStore.LoadCarloHistory(game, track, carName, sessionId)).ContinueWith(task =>
            {
                if (task.Result is not { } history) return;
                // Eerdere sessies: aangenomen met dezelfde instellingen als deze race.
                history.FuelMultiplier = fuelMultiplier;
                history.TyreMultiplier = tyreMultiplier;
                Dispatcher.BeginInvoke(() =>
                {
                    if (_carloTrack == track && _carloCar == carName) _coachingEngine.SetCarloHistory(history);
                });
            });
        }
        catch (Exception ex)
        {
            LogAction("CarloSessionError", ex.Message);
        }
    }

    private string CarloComboKey => $"carlo_hist|{_carloGame}|{_carloTrack}|{_carloCar}";

    private sealed class CarloStoredMeasurement
    {
        public float LitresPerLap { get; set; }
        public float FuelMultiplier { get; set; } = 1f;
        public float AvgLapTime { get; set; }
        public float BestLapTime { get; set; }
        public float TyreWearPerLap { get; set; }
        public float TyreMultiplier { get; set; } = 1f;
        public DateTime SavedAt { get; set; }
    }

    private void SaveCarloMeasurement(EngineerHistory history)
    {
        if (string.IsNullOrEmpty(_carloTrack)) return;
        var stored = new CarloStoredMeasurement
        {
            LitresPerLap = history.LitresPerLap,
            FuelMultiplier = history.FuelMultiplier,
            AvgLapTime = history.AvgLapTime,
            BestLapTime = history.BestLapTime,
            TyreWearPerLap = history.TyreWearPerLap,
            TyreMultiplier = history.TyreMultiplier,
            SavedAt = DateTime.Now,
        };
        SaveUiSetting(CarloComboKey, JsonSerializer.Serialize(stored));
    }

    private EngineerHistory? LoadCarloWeekend()
    {
        try
        {
            var json = _localStore.GetCoachSetting("ui_" + CarloComboKey);
            if (string.IsNullOrEmpty(json)) return null;
            var stored = JsonSerializer.Deserialize<CarloStoredMeasurement>(json);
            if (stored == null || stored.LitresPerLap <= 0 || DateTime.Now - stored.SavedAt > CarloWeekend) return null;
            return new EngineerHistory
            {
                LitresPerLap = stored.LitresPerLap,
                FuelMultiplier = stored.FuelMultiplier,
                AvgLapTime = stored.AvgLapTime,
                BestLapTime = stored.BestLapTime,
                TyreWearPerLap = stored.TyreWearPerLap,
                TyreMultiplier = stored.TyreMultiplier,
                Source = L.Get("ui.carlo.source_weekend", stored.SavedAt),
            };
        }
        catch (Exception ex)
        {
            LogAction("CarloWeekendError", ex.Message);
            return null;
        }
    }

    // ═══════════════════════════════════════════════════════════════
    // Setupadvies op het scherm
    // ═══════════════════════════════════════════════════════════════

    private void ShowCarloAdvice(SetupAdvice advice)
    {
        var phrases = _coachingEngine.CarloPhrases;
        if (phrases == null) return;
        if (_coachingEngine.Engineer?.Car is { } car) CarloCarProfileText.Text = DescribeCarProfile(car);

        var sb = new StringBuilder();
        if (!advice.Enough)
        {
            sb.Append(L.Get("ui.carlo.not_enough"));
        }
        else if (advice.Changes.Count == 0)
        {
            sb.Append(advice.Wet ? L.Get("ui.carlo.all_good_wet") : L.Get("ui.carlo.all_good"));
        }
        else
        {
            foreach (var c in advice.Changes)
            {
                var mark = c.Severity >= 3 ? "‼" : c.Severity == 2 ? "!" : "•";
                sb.Append($"{mark} {phrases.Describe(c)}");
                if (!c.Verified) sb.Append(L.Get("ui.carlo.verify_car"));
                sb.AppendLine();
                sb.AppendLine($"    {phrases.Reason(c)}.");
            }
        }
        // What Carlo checked and found right (tyres, brakes, balance): the driver sees that it was looked at.
        if (advice.Enough && advice.Checks.Count > 0)
        {
            sb.AppendLine();
            foreach (var c in advice.Checks) sb.AppendLine($"✓ {phrases.CheckText(c)}");
        }
        if (advice.NotAdjustable.Count > 0)
            sb.AppendLine().Append(L.Get("ui.carlo.no_knob", string.Join(", ", advice.NotAdjustable.Select(SymptomName))));
        CarloLiveAdviceText.Text = sb.ToString().TrimEnd();
    }

    private static string DescribeCarProfile(CarSetupProfile car) =>
        L.Get("ui.carlo.adjustable", car.SourceKey.Length > 0 ? L.Get(car.SourceKey, car.SourceArgs) : car.Source,
              car.Verified ? "" : L.Get("ui.carlo.estimated_per_class"),
              string.Join(", ", car.Adjustable.OrderBy(p => p).Select(ParamName)));

    // ═══════════════════════════════════════════════════════════════
    // De strategie in de gekozen taal
    // ═══════════════════════════════════════════════════════════════

    /// <summary>
    /// Carlo's strategy in the chosen language. Carlo writes his own summary in Dutch (and English for the AI chat), and the tab
    /// showed the Dutch one, also in the English app: "the strategy, summary and everything underneath is still in Dutch" (the
    /// 0.8.2 review on overtake.gg).
    /// </summary>
    private void UpdateCarloStrategyUi(StrategySnapshot s)
    {
        CarloStrategyText.Text = CarloSummary(s);
        if (CarloStrategyKpiGrid == null) return;
        CarloKpiFuel.Text = s.LitresPerLap > 0 ? $"{s.LitresPerLap:0.00} L" : "—";
        CarloKpiStartFuel.Text = s.Result is { } r
            ? (r.PreRace ? $"{r.StartFuel:0} L" : $"{s.FuelNow:0.0} L")
            : "—";
        CarloKpiTyreWear.Text = s.TyreWearPerLap > 0 ? $"{s.TyreWearPerLap * 100:0.0}%" : "—";
        CarloKpiStops.Text = s.Result is { } r2
            ? (r2.Stops.Count == 0 ? "0" : $"{r2.Stops.Count} (L{string.Join(",", r2.Stops.Select(st => st.Lap))})")
            : $"{s.Plan.MandatoryStops}";
        CarloStrategyKpiGrid.Visibility = (s.LitresPerLap > 0 || s.Plan.IsSet || s.Result != null)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private static string CarloSummary(StrategySnapshot s)
    {
        var plan = s.Plan;
        const string champ = "kampioenschap ronde ";
        string source = plan.Source == "handmatig" ? L.Get("ui.carlo.src.manual")
            : plan.Source.StartsWith(champ, StringComparison.Ordinal) ? L.Get("ui.carlo.src.champ_round", plan.Source[champ.Length..])
            : plan.Source;

        var lines = new List<string> { L.Get("ui.carlo.sum.plan", DescribePlan(plan)) + (plan.IsSet && source.Length > 0 ? $" ({source})" : "") };
        lines.Add(s.LitresPerLap > 0 ? L.Get("ui.carlo.sum.fuel", s.LitresPerLap, FuelSourceText(s)) : L.Get("ui.carlo.sum.fuel_none", FuelSourceText(s)));
        if (s.AvgLapTime > 0) lines.Add(L.Get("ui.carlo.sum.avg_lap", LapTimeText(s.AvgLapTime)));
        if (s.TyreWearPerLap > 0) lines.Add(L.Get("ui.carlo.sum.tyres", s.TyreWearPerLap * 100));
        if (s.Result is { } r)
        {
            lines.Add(r.PreRace ? L.Get("ui.carlo.sum.race", s.TotalLaps, r.StartFuel) : L.Get("ui.carlo.sum.now", s.FuelNow, s.NowLap, s.TotalLaps));
            if (r.FuelSavePerLap > 0) lines.Add(L.Get("ui.carlo.sum.short", r.LitresShortWithoutStop, r.FuelSavePerLap));
            else if (r.Stops.Count == 0) lines.Add(L.Get("ui.carlo.sum.no_stop", MathF.Max(0f, r.MarginAtFlag)));
            foreach (var stop in r.Stops) lines.Add(L.Get("ui.carlo.sum.stop", stop.Lap, DescribeStop(stop)));
        }
        if (s.PitLoss > 0) lines.Add(L.Get("ui.carlo.sum.pit_loss", s.PitLoss));
        return string.Join(Environment.NewLine, lines);
    }

    private static string FuelSourceText(StrategySnapshot s) => s.FuelSourceKind switch
    {
        FuelSourceKind.Off => L.Get("ui.carlo.src.fuel_off"),
        FuelSourceKind.Measured => L.Get("ui.carlo.src.measured"),
        FuelSourceKind.History => s.HistorySource.Length > 0 ? s.HistorySource : L.Get("ui.carlo.src.this_weekend"),
        _ => L.Get("ui.carlo.src.not_measured"),
    };

    /// <summary>"25 laps, fuel use 2x, 1 mandatory stop(s), dry" in the chosen language.</summary>
    private static string DescribePlan(RacePlan p)
    {
        if (!p.IsSet) return L.Get("ui.carlo.plan.not_set");
        var parts = new List<string>
        {
            p.LengthKind == RaceLength.Laps ? L.Get("ui.carlo.plan.laps", p.Laps)
                : L.Get(p.ExtraLap ? "ui.carlo.plan.extra_lap" : "ui.carlo.plan.minutes", p.Minutes),
        };
        if (p.FuelMultiplier != 1f) parts.Add(p.FuelMultiplier == 0 ? L.Get("ui.carlo.plan.fuel_off") : L.Get("ui.carlo.plan.fuel", RacePlan.Multiplier(p.FuelMultiplier)));
        if (p.TyreWearMultiplier != 1f) parts.Add(p.TyreWearMultiplier == 0 ? L.Get("ui.carlo.plan.tyres_off") : L.Get("ui.carlo.plan.tyres", RacePlan.Multiplier(p.TyreWearMultiplier)));
        if (!p.RefuellingAllowed) parts.Add(L.Get("ui.carlo.plan.no_refuel"));
        if (p.MandatoryStops > 0) parts.Add(L.Get(p.MandatoryTyreChange ? "ui.carlo.plan.stops_tyres" : "ui.carlo.plan.stops", p.MandatoryStops));
        if (p.FormationLap) parts.Add(L.Get("ui.carlo.plan.formation"));
        parts.Add(p.Weather switch
        {
            WeatherForecast.Wet => L.Get("ui.carlo.plan.wet"),
            WeatherForecast.RainExpected => p.WeatherChangeLap > 0 ? L.Get("ui.carlo.plan.rain_at", p.WeatherChangeLap) : L.Get("ui.carlo.plan.rain"),
            WeatherForecast.DryingExpected => p.WeatherChangeLap > 0 ? L.Get("ui.carlo.plan.drying_at", p.WeatherChangeLap) : L.Get("ui.carlo.plan.drying"),
            _ => L.Get("ui.carlo.plan.dry"),
        });
        return string.Join(", ", parts);
    }

    private static string DescribeStop(PlannedStop stop)
    {
        var parts = new List<string>();
        if (stop.FuelToAdd > 0) parts.Add(L.Get("ui.carlo.stop.fuel", stop.FuelToAdd));
        if (stop.ChangeTyres) parts.Add(L.Get(stop.Compound switch
        {
            CompoundKind.Soft => "ui.carlo.stop.soft", CompoundKind.Medium => "ui.carlo.stop.medium", CompoundKind.Hard => "ui.carlo.stop.hard",
            CompoundKind.Inter => "ui.carlo.stop.inter", CompoundKind.Wet => "ui.carlo.stop.wet", _ => "ui.carlo.stop.fresh",
        }));
        if (parts.Count == 0) parts.Add(L.Get("ui.carlo.stop.mandatory_only"));
        return string.Join(" + ", parts);
    }

    private static string LapTimeText(float seconds)
    {
        var ts = TimeSpan.FromSeconds(seconds);
        return $"{(int)ts.TotalMinutes}:{ts.Seconds:00}.{ts.Milliseconds / 100}";
    }

    private static string ParamName(SetupParam p) => p switch
    {
        SetupParam.TyrePressure => L.Get("ui.setup.param.tyre_pressure"),
        SetupParam.Camber => L.Get("ui.setup.param.camber"),
        SetupParam.Toe => L.Get("ui.setup.param.toe"),
        SetupParam.Caster => L.Get("ui.setup.param.caster"),
        SetupParam.Springs => L.Get("ui.setup.param.springs"),
        SetupParam.AntiRollBar => L.Get("ui.setup.param.anti_roll_bar"),
        SetupParam.SlowBump => L.Get("ui.setup.param.slow_bump"),
        SetupParam.SlowRebound => L.Get("ui.setup.param.slow_rebound"),
        SetupParam.FastBump => L.Get("ui.setup.param.fast_bump"),
        SetupParam.FastRebound => L.Get("ui.setup.param.fast_rebound"),
        SetupParam.RideHeight => L.Get("ui.setup.param.ride_height"),
        SetupParam.Packers => L.Get("ui.setup.param.packers"),
        SetupParam.FrontWing => L.Get("ui.setup.param.front_wing"),
        SetupParam.RearWing => L.Get("ui.setup.param.rear_wing"),
        SetupParam.BrakeBias => L.Get("ui.setup.param.brake_bias"),
        SetupParam.BrakePressure => L.Get("ui.setup.param.brake_pressure"),
        SetupParam.BrakeDucts => L.Get("ui.setup.param.brake_ducts"),
        SetupParam.Radiator => L.Get("ui.setup.param.radiator"),
        SetupParam.DiffPower => L.Get("ui.setup.param.diff_power"),
        SetupParam.DiffCoast => L.Get("ui.setup.param.diff_coast"),
        SetupParam.DiffPreload => L.Get("ui.setup.param.diff_preload"),
        SetupParam.FinalDrive => L.Get("ui.setup.param.final_drive"),
        SetupParam.GearRatios => L.Get("ui.setup.param.gear_ratios"),
        SetupParam.TractionControl => "TC",
        SetupParam.Abs => "ABS",
        SetupParam.EngineBraking => L.Get("ui.setup.param.engine_braking"),
        SetupParam.EngineMap => L.Get("ui.setup.param.engine_map"),
        _ => SetupCapabilityText.Parameter(p),
    };

    private static string SymptomName(Symptom s) => s switch
    {
        Symptom.FrontLocking => L.Get("ui.setup.symptom.front_locking"),
        Symptom.RearLocking => L.Get("ui.setup.symptom.rear_locking"),
        Symptom.ExitWheelspin => L.Get("ui.setup.symptom.exit_wheelspin"),
        Symptom.EntryOversteer => L.Get("ui.setup.symptom.entry_oversteer"),
        Symptom.MidOversteer => L.Get("ui.setup.symptom.mid_oversteer"),
        Symptom.ExitOversteer => L.Get("ui.setup.symptom.exit_oversteer"),
        Symptom.Understeer => L.Get("ui.setup.symptom.understeer"),
        Symptom.Bottoming => L.Get("ui.setup.symptom.bottoming"),
        Symptom.OnLimiter => L.Get("ui.setup.symptom.on_limiter"),
        Symptom.TopGearUnused or Symptom.TopGearLong => L.Get("ui.setup.symptom.top_gear"),
        _ => s.ToString(),
    };
}
