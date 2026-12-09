using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using PitCrewSharp.Core.Experiments;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.App;

/// <summary>
/// The experiment of the week on the overview (Docs/PROEF-VAN-DE-WEEK.md, Fase 1): the card with this week's proef, the
/// switch to drive it, how far it is, your own outcome and the group's. The server picks the proef
/// (Server/routes/experiment_routes.py); Jack runs it in a session (CoachingEngine.Experiment); the outcome goes back to
/// the server, only when you are logged in and let it count. A result that could not be sent waits and goes at the next
/// start or login. Offline the card shows the copy of this week from the last time it was fetched.
/// </summary>
public partial class MainWindow
{
    private ExperimentWeek? _experimentWeek;
    private bool _experimentUiReady;
    /// <summary>InitExperiment ran: a login can fetch the week again.</summary>
    private bool _experimentStarted;

    private const string ExperimentCacheKey = "ui_experiment_week";
    private const string ExperimentJoinedKey = "ui_experiment_joined";
    private const string ExperimentShareKey = "ui_experiment_share";
    private const string ExperimentPendingKey = "ui_experiment_pending";
    private const string ExperimentOutcomeKey = "ui_experiment_outcome";

    /// <summary>From OnLoaded: the card's switches, the coach's events and the first fetch.</summary>
    private void InitExperiment()
    {
        ExperimentJoinCheck.Checked += (_, _) => SaveExperimentChoice();
        ExperimentJoinCheck.Unchecked += (_, _) => SaveExperimentChoice();
        ExperimentShareCheck.Checked += (_, _) => SaveExperimentChoice();
        ExperimentShareCheck.Unchecked += (_, _) => SaveExperimentChoice();
        _coachingEngine.OnExperimentEvent += (_, e) => Dispatcher.BeginInvoke(() => ShowExperimentProgress(e));
        _coachingEngine.OnExperimentDone += (_, outcome) => Dispatcher.BeginInvoke(() => _ = ExperimentDoneAsync(outcome));
        LocalizationService.Instance.LanguageChanged += lang => Dispatcher.BeginInvoke(() => _ = LoadExperimentAsync());
        _experimentStarted = true;
        _ = LoadExperimentAsync();
    }

    /// <summary>This week's proef from the server (in the app's language), or the saved copy; then a waiting result is sent.</summary>
    private async Task LoadExperimentAsync()
    {
        ExperimentWeek? week = null;
        try
        {
            var answer = await _apiClient.GetJsonAsync($"/api/experiment/current?lang={Uri.EscapeDataString(L.Lang)}");
            if (answer is { } body && body.TryGetProperty("week", out var w) && w.ValueKind == JsonValueKind.Object)
            {
                week = ExperimentWeek.FromJson(w);
                if (week != null) _localStore.SaveCoachSetting(ExperimentCacheKey, w.GetRawText());
            }
            else if (_localStore.GetCoachSetting(ExperimentCacheKey) is { Length: > 0 } cached)
            {
                using var doc = JsonDocument.Parse(cached);
                week = ExperimentWeek.FromJson(doc.RootElement.Clone());
                if (week != null && !week.IsOn(DateTime.UtcNow)) week = null;   // last week's copy is no use
            }
        }
        catch (Exception ex)
        {
            LogAction("Experiment", $"load failed: {ex.Message}");
        }
        _experimentWeek = week;
        ShowExperimentCard();
        await SendPendingExperimentAsync();
    }

    private void ShowExperimentCard()
    {
        var week = _experimentWeek;
        if (week == null || !week.Experiment.CanRun)
        {
            ExperimentCard.Visibility = Visibility.Collapsed;
            _coachingEngine.SetExperiment(null, false, false);
            return;
        }
        _experimentUiReady = false;   // filling the switches in is not the driver's choice
        ExperimentTitleText.Text = week.Text("title");
        ExperimentQuestionText.Text = week.Text("question");
        ExperimentStepsText.Text = week.Text("steps");
        ExperimentWhyText.Text = week.Text("why");
        // The last day of the week: it ends Monday 00:00 UTC, so that Sunday, also where the clock is already on Monday then
        var lastDay = week.EndsAtUtc.AddSeconds(-1);
        ExperimentUntilText.Text = L.Get("ui.experiment.until", lastDay.ToString("dddd d MMMM", L.Culture));
        ExperimentJoinCheck.IsChecked = _localStore.GetCoachSetting(ExperimentJoinedKey) == WeekKey(week);
        ExperimentShareCheck.IsChecked = _localStore.GetCoachSetting(ExperimentShareKey) != "False";
        ExperimentShareCheck.Visibility = _apiClient.IsLoggedIn ? Visibility.Visible : Visibility.Collapsed;
        ExperimentCard.Visibility = Visibility.Visible;
        _experimentUiReady = true;
        ApplyExperimentChoice();
        ShowExperimentOutcomeOrWaiting();
        ShowExperimentGroup(week.Summary);
    }

    private static string WeekKey(ExperimentWeek week) => week.WeekStart.ToString("yyyy-MM-dd");

    private void SaveExperimentChoice()
    {
        if (!_experimentUiReady || _experimentWeek is not { } week) return;
        _localStore.SaveCoachSetting(ExperimentJoinedKey, ExperimentJoinCheck.IsChecked == true ? WeekKey(week) : "");
        _localStore.SaveCoachSetting(ExperimentShareKey, ExperimentShareCheck.IsChecked == true ? "True" : "False");
        ApplyExperimentChoice();
        ShowExperimentOutcomeOrWaiting();
    }

    private void ApplyExperimentChoice()
    {
        if (_experimentWeek is not { } week) return;
        _coachingEngine.SetExperiment(week, ExperimentJoinCheck.IsChecked == true, StartWithB(week));
    }

    /// <summary>
    /// Which variant this driver starts with this week: drawn once, the same every time the app starts (half of the drivers
    /// start with A, half with B; Docs/experiments/FASE-0.md point 4).
    /// </summary>
    private bool StartWithB(ExperimentWeek week)
    {
        string who = _apiClient.Username ?? Environment.UserName;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{who}|{WeekKey(week)}|{week.Experiment.Slug}"));
        return (hash[0] & 1) == 1;
    }

    private void ShowExperimentOutcomeOrWaiting()
    {
        if (_experimentWeek is not { } week) return;
        string? saved = _localStore.GetCoachSetting(ExperimentOutcomeKey);
        if (saved is { Length: > 0 } && saved.StartsWith(WeekKey(week) + "|", StringComparison.Ordinal))
            SetExperimentStatus(saved[(WeekKey(week).Length + 1)..]);
        else
            SetExperimentStatus(ExperimentJoinCheck.IsChecked == true ? L.Get("ui.experiment.status.waiting") : null);
    }

    private void SetExperimentStatus(string? text)
    {
        ExperimentStatusText.Text = text ?? "";
        ExperimentStatusText.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>How far the proef is, after every pass Jack measured.</summary>
    private void ShowExperimentProgress(ExperimentEvent e)
    {
        if (_experimentWeek is not { } week || _coachingEngine.Experiment is not { } runner) return;
        string corner = runner.Turn != null ? CornerCoachPhrases.ShortName(runner.Turn) : "";
        var def = week.Experiment;
        if (e.Kind == ExperimentEventKind.Done) return;   // the outcome follows (ExperimentDoneAsync)
        if (runner.IsScore)
            SetExperimentStatus(L.Get("ui.experiment.status.laps", runner.LapsDone, def.MinPassesEach));
        else if (runner.Turn == null)
            SetExperimentStatus(L.Get("ui.experiment.status.choosing"));
        else if (runner.Next == null)
            SetExperimentStatus(L.Get("ui.experiment.status.reference", corner));
        else
            SetExperimentStatus(L.Get("ui.experiment.status.progress", corner, week.Label(def.Variants[0]), runner.CountA,
                def.MinPassesEach, week.Label(def.Variants[1]), runner.CountB, week.Label(runner.Next)));
    }

    /// <summary>The proef is done: what came out, saved for the card, and sent when the driver lets it count.</summary>
    private async Task ExperimentDoneAsync(ExperimentOutcome outcome)
    {
        if (_experimentWeek is not { } week) return;
        var def = week.Experiment;
        string text;
        if (outcome.Score is float score)
            text = L.Get("ui.experiment.status.done_score", $"{score.ToString("0.0", L.Culture)} m",
                outcome.CornersUnder, outcome.Corners);
        else if (outcome.Better(def) is { } better && outcome.Primary is { } p)
            text = L.Get("ui.experiment.status.done_clear", week.Label(better), DifferenceText(p.Measure, Math.Abs(p.Difference)));
        else
            text = L.Get("ui.experiment.status.done_unclear");
        _localStore.SaveCoachSetting(ExperimentOutcomeKey, $"{WeekKey(week)}|{text}");
        SetExperimentStatus(text);

        if (ExperimentShareCheck.IsChecked != true) return;
        var payload = ExperimentPayload(week, outcome);
        if (!_apiClient.IsLoggedIn)
        {
            _localStore.SaveCoachSetting(ExperimentPendingKey, JsonSerializer.Serialize(payload));
            SetExperimentStatus(text + "  " + L.Get("ui.experiment.status.not_sent_login"));
            return;
        }
        await SendExperimentAsync(payload, text);
    }

    private static string DifferenceText(string measure, float size) => ExperimentMeasures.Unit(measure) switch
    {
        "s" => $"{size.ToString("0.00", L.Culture)} s",
        "km/h" => $"{size.ToString("0.0", L.Culture)} km/h",
        var unit => $"{size.ToString("0.0", L.Culture)} {unit}",
    };

    /// <summary>What the server stores of a result (Server/routes/experiment_routes.py submit_result): the difference, not the telemetry.</summary>
    private Dictionary<string, object?> ExperimentPayload(ExperimentWeek week, ExperimentOutcome o)
    {
        var turn = _coachingEngine.Experiment?.Turn;
        string? corner = turn == null ? null : turn.Name is { Length: > 0 } name ? $"T{turn.Number} ({name})" : $"T{turn.Number}";
        var p = o.Primary;
        return new Dictionary<string, object?>
        {
            ["week_start"] = WeekKey(week),
            ["slug"] = o.Slug,
            ["game"] = Clip(_coachingEngine.GameName, 60) ?? "?",
            ["car"] = Clip(_coachingEngine.CarNameNow, 120),
            ["track"] = Clip(_coachingEngine.TrackNameNow, 120),
            ["corner"] = Clip(corner, 80),
            ["start_variant"] = o.StartVariant.Length > 0 ? o.StartVariant : null,
            ["passes_a"] = o.PassesA,
            ["passes_b"] = o.PassesB,
            ["measure"] = p?.Measure ?? week.Experiment.Measures.FirstOrDefault() ?? "",
            ["value_a"] = Finite(p?.A),
            ["value_b"] = Finite(p?.B),
            ["difference"] = Finite(p?.Difference),
            ["noise"] = Finite(p?.Noise),
            ["is_clear"] = p?.Clear ?? false,
            ["score"] = Finite(o.Score),
            ["target_met"] = o.TargetMet,
            ["measures"] = o.Measures.Select(m => new Dictionary<string, object?>
            {
                ["id"] = m.Measure, ["a"] = Finite(m.A), ["b"] = Finite(m.B), ["diff"] = Finite(m.Difference),
                ["noise"] = Finite(m.Noise), ["clear"] = m.Clear,
            }).ToList(),
            ["driven_at"] = o.DrivenAtUtc.ToString("yyyy-MM-ddTHH:mm:ssZ"),
            ["app_version"] = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(3),
        };
    }

    private static string? Clip(string? s, int max) => s == null ? null : s.Length <= max ? s : s[..max];
    private static double? Finite(float? f) => f is float v && float.IsFinite(v) ? Math.Round(v, 4) : null;

    private async Task SendExperimentAsync(Dictionary<string, object?> payload, string shown)
    {
        var (ok, body) = await _apiClient.PostJsonAsync("/api/experiment/result", payload);
        if (ok)
        {
            _localStore.SaveCoachSetting(ExperimentPendingKey, "");
            SetExperimentStatus(shown + "  " + L.Get("ui.experiment.status.sent"));
            if (body is { } b && b.TryGetProperty("summary", out var summary) && summary.ValueKind == JsonValueKind.Object)
                ShowExperimentGroup(summary.Clone());
            return;
        }
        // Refused by the server (the week closed, not this week's proef): no use keeping it. No answer: try again later.
        if (body is { } refused && refused.TryGetProperty("error", out var why))
        {
            LogAction("Experiment", $"result refused: {why}");
            _localStore.SaveCoachSetting(ExperimentPendingKey, "");
            SetExperimentStatus(shown);
            return;
        }
        _localStore.SaveCoachSetting(ExperimentPendingKey, JsonSerializer.Serialize(payload));
        SetExperimentStatus(shown + "  " + L.Get("ui.experiment.status.not_sent"));
    }

    /// <summary>A result that could not go before (offline, not logged in): now, if it is still this week's.</summary>
    private async Task SendPendingExperimentAsync()
    {
        if (!_apiClient.IsLoggedIn || _experimentWeek is not { } week) return;
        if (_localStore.GetCoachSetting(ExperimentPendingKey) is not { Length: > 0 } pending) return;
        try
        {
            var payload = JsonSerializer.Deserialize<Dictionary<string, object?>>(pending);
            if (payload == null || payload.GetValueOrDefault("week_start")?.ToString() != WeekKey(week)
                || ExperimentShareCheck.IsChecked != true)
            {
                _localStore.SaveCoachSetting(ExperimentPendingKey, "");
                return;
            }
            await SendExperimentAsync(payload, ExperimentStatusText.Text);
        }
        catch (Exception ex)
        {
            LogAction("Experiment", $"pending result failed: {ex.Message}");
        }
    }

    /// <summary>The group so far: one line per game, the biggest first.</summary>
    private void ShowExperimentGroup(JsonElement? summary)
    {
        var lines = new List<string>();
        if (summary is { } s && s.TryGetProperty("games", out var games) && games.ValueKind == JsonValueKind.Array && _experimentWeek is { } week)
        {
            foreach (var g in games.EnumerateArray().Take(4))
            {
                string game = g.TryGetProperty("game", out var gn) ? gn.GetString() ?? "" : "";
                int drivers = Int(g, "drivers");
                string verdict = g.TryGetProperty("verdict", out var v) ? v.GetString() ?? "" : "";
                lines.Add(verdict switch
                {
                    "too_few" => L.Get("ui.experiment.group.too_few", game, drivers),
                    "b_better" => L.Get("ui.experiment.group.ahead", game, week.Label(week.Experiment.Variants[1]), Int(g, "b_better"), drivers),
                    "a_better" => L.Get("ui.experiment.group.ahead", game, week.Label(week.Experiment.Variants[0]), Int(g, "a_better"), drivers),
                    "score" => L.Get("ui.experiment.group.score", game, drivers, Int(g, "target_met")),
                    _ => L.Get("ui.experiment.group.unclear", game, drivers),
                });
            }
        }
        ExperimentGroupText.Text = lines.Count > 0 ? string.Join(Environment.NewLine, lines) : L.Get("ui.experiment.group.none");
        ExperimentGroupText.Visibility = Visibility.Visible;

        static int Int(JsonElement e, string name) => e.TryGetProperty(name, out var p) && p.TryGetInt32(out int n) ? n : 0;
    }
}
