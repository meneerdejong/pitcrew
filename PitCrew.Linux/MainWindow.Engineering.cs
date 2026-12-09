using System.Text;
using Avalonia.Controls;
using Avalonia.Media;
using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Setup;
using PitCrewSharp.Core.Strategy;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private RacePlan _planDraft = new();
    private readonly TextBlock _strategyText = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _setupText = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _fuelText = new(), _cornerFocus = new();
    private readonly ListBox _cornerTurns = new() { MinHeight = 130, MaxHeight = 300 };
    private TrackCornerMap? _displayedMap;
    private StrategySnapshot? _displayedStrategy;
    private SetupAdvice? _displayedAdvice;
    private string _engineeringLanguage = "";
    private int _displayedSetupTest = -1;
    private int _displayedJackEvidence = -1;
    private Control EngineeringPage() => BuildWindowsCarloPage();
    private void SavePlanDraft() { if (CanEdit) { _planDraft.Source = "handmatig"; TryAction(() => _host.UseProfile(_profile, h => h.SetRacePlan(_planDraft))); } }
    private void UpdateEngineeringHud()
    {
        UpdateWindowsCarloPlanSource();
        var languageChanged = _engineeringLanguage != L.Lang; _engineeringLanguage = L.Lang;
        if (languageChanged && _host.Strategy == null) _strategyText.Text = L.Get("ui.carlo.plan_enter_length");
        if (languageChanged && _host.CarloSetupAdvice == null) _setupText.Text = L.Get("ui.carlo.not_enough");
        _fuelText.Text = L.Get("x.per_lap") + _host.FuelPerLap.ToString("0.00", L.Culture) + " L   " + L.Get("x.laps_remaining") + (_host.FuelLaps?.ToString("0.0", L.Culture) ?? "—");
        if (_host.Strategy is { } strategy && (languageChanged || !ReferenceEquals(strategy, _displayedStrategy)))
        { _displayedStrategy = strategy; _strategyText.Text = CarloSummary(strategy); }
        // What Jack's focus rests on (Services/JackEvidenceCard, the same text as on Windows)
        if (_jackLayout != null && (languageChanged || _host.Engine.JackEvidenceRevision != _displayedJackEvidence))
        {
            _displayedJackEvidence = _host.Engine.JackEvidenceRevision;
            JackText("DashJackEvidenceText", JackEvidenceCard.Text(_host.Engine.JackEvidence, _host.Engine.JackEvidenceSince));
        }
        // Carlo's setup test card (Services/SetupTestCard, the same text as on Windows)
        if (_carloLayout != null && (languageChanged || _host.Engine.SetupTestRevision != _displayedSetupTest))
        {
            _displayedSetupTest = _host.Engine.SetupTestRevision;
            var (main, corners) = _host.Engine.SetupTestNow is { } test ? SetupTestCard.Text(test, _host.Engine.CarloPhrases) : (L.Get("ui.setup_test.empty"), "");
            CarloControl<TextBlock>("SetupTestText").Text = main;
            var cornerText = CarloControl<TextBlock>("SetupTestCornersText");
            cornerText.Text = corners;
            cornerText.IsVisible = corners.Length > 0;
        }
        if (_host.CarloSetupAdvice is { } advice && (languageChanged || !ReferenceEquals(advice, _displayedAdvice)))
        {
            _displayedAdvice = advice; var phrases = _host.Engine.CarloPhrases;
            if (phrases != null)
            {
                var text = new StringBuilder();
                if (!advice.Enough) text.Append(L.Get("ui.carlo.not_enough"));
                else if (advice.Changes.Count == 0) text.Append(L.Get(advice.Wet ? "ui.carlo.all_good_wet" : "ui.carlo.all_good"));
                foreach (var change in advice.Changes) text.AppendLine($"{(change.Severity >= 3 ? "‼" : "•")} {phrases.Describe(change)}{(change.Verified ? "" : L.Get("ui.carlo.verify_car"))}\n{phrases.Reason(change)}");
                foreach (var check in advice.Checks) text.AppendLine("✓ " + phrases.CheckText(check));
                _setupText.Text = text.ToString();
            }
        }
        var map = _host.CornerMap;
        if (!ReferenceEquals(map, _displayedMap) || languageChanged)
        {
            _displayedMap = map;
            _cornerTurns.ItemsSource = map?.Turns.Select(t => $"{t.Label}  {(t.Left ? "←" : "→")}  {t.Name ?? ""}  ·  {t.MinSpeedKph:0} km/h  ·  {t.Start:0} m").ToArray() ?? [];
        }
        var focus = _host.Engine.CornerCoach?.FocusTurn;
        _cornerFocus.Text = focus == null ? L.Get("x.waiting_for_coaching") : L.Get("corner.coaching.focus_corners", focus.Name ?? focus.Label.ToString(L.Culture));
    }
    private static string CarloSummary(StrategySnapshot s)
    {
        var lines = new List<string>();
        var source = s.FuelSourceKind switch { FuelSourceKind.Off => L.Get("ui.carlo.src.fuel_off"), FuelSourceKind.Measured => L.Get("ui.carlo.src.measured"), FuelSourceKind.History => L.Get("ui.carlo.src.this_weekend"), _ => L.Get("ui.carlo.src.not_measured") };
        lines.Add(s.LitresPerLap > 0 ? L.Get("ui.carlo.sum.fuel", s.LitresPerLap, source) : L.Get("ui.carlo.sum.fuel_none", source));
        if (s.AvgLapTime > 0) lines.Add(L.Get("ui.carlo.sum.avg_lap", LapTime(s.AvgLapTime)));
        if (s.TyreWearPerLap > 0) lines.Add(L.Get("ui.carlo.sum.tyres", s.TyreWearPerLap * 100));
        if (s.Result is { } r)
        {
            lines.Add(r.PreRace ? L.Get("ui.carlo.sum.race", s.TotalLaps, r.StartFuel) : L.Get("ui.carlo.sum.now", s.FuelNow, s.NowLap, s.TotalLaps));
            if (r.FuelSavePerLap > 0) lines.Add(L.Get("ui.carlo.sum.short", r.LitresShortWithoutStop, r.FuelSavePerLap));
            else if (r.Stops.Count == 0) lines.Add(L.Get("ui.carlo.sum.no_stop", MathF.Max(0, r.MarginAtFlag)));
            foreach (var stop in r.Stops)
            {
                var work = new List<string>();
                if (stop.FuelToAdd > 0) work.Add(L.Get("ui.carlo.stop.fuel", stop.FuelToAdd));
                if (stop.ChangeTyres) work.Add(CarloPhrases.TyreText(stop.Compound));
                if (work.Count == 0) work.Add(L.Get("ui.carlo.stop.mandatory_only"));
                lines.Add(L.Get("ui.carlo.sum.stop", stop.Lap, string.Join(" + ", work)));
            }
        }
        if (s.PitLoss > 0) lines.Add(L.Get("ui.carlo.sum.pit_loss", s.PitLoss));
        return string.Join("\n", lines);
    }
}
