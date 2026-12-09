using System.Text.Json;
using Avalonia.Controls;
using PitCrewSharp.Core.Experiments;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private Action? _experimentCardRefresh;
    private void InitializeExperimentCard()
    {
        var layout = _overviewLayout;
        var join = (CheckBox)layout.Named["ExperimentJoinCheck"];
        var share = (CheckBox)layout.Named["ExperimentShareCheck"];
        bool updating = false;
        void Text(string name, string value) => ((TextBlock)layout.Named[name]).Text = value;
        void Render()
        {
            var state = _host.ExperimentSnapshot; var week = state.Week;
            layout.Named["ExperimentCard"].IsVisible = week is { Experiment.CanRun: true } && week.IsOn(DateTime.UtcNow);
            if (week == null || !layout.Named["ExperimentCard"].IsVisible) return;
            updating = true;
            try
            {
                Text("ExperimentTitleText", week.Text("title")); Text("ExperimentQuestionText", week.Text("question"));
                Text("ExperimentStepsText", week.Text("steps")); Text("ExperimentWhyText", week.Text("why"));
                Text("ExperimentUntilText", L.Get("ui.experiment.until", week.EndsAtUtc.AddSeconds(-1).ToString("dddd d MMMM", L.Culture)));
                join.IsChecked = state.Joined; share.IsChecked = state.Share; share.IsVisible = _host.Api.IsLoggedIn;
                join.IsEnabled = share.IsEnabled = state.ChoicesEnabled && !state.Sending;
                string status = "";
                if (!state.StorageAvailable) status = L.Get("ui.experiment.status.storage_error");
                else if (state.Running && state.Progress is { Kind: not ExperimentEventKind.Done } progress)
                {
                    var corner = progress.Turn == null ? "" : CornerCoachPhrases.ShortName(progress.Turn);
                    status = state.IsScore ? L.Get("ui.experiment.status.laps", state.LapsDone, week.Experiment.MinPassesEach)
                        : progress.Turn == null ? L.Get("ui.experiment.status.choosing")
                        : state.Next == null ? L.Get("ui.experiment.status.reference", corner)
                        : L.Get("ui.experiment.status.progress", corner, week.Label(week.Experiment.Variants[0]), state.CountA,
                            week.Experiment.MinPassesEach, week.Label(week.Experiment.Variants[1]), state.CountB, week.Label(state.Next));
                }
                else if (state.Outcome is { } outcome)
                {
                    if (outcome.Score is float score)
                        status = L.Get("ui.experiment.status.done_score", score.ToString("0.0", L.Culture) + " m", outcome.CornersUnder, outcome.Corners);
                    else if (outcome.Better(week.Experiment) is { } better && outcome.Primary is { } primary)
                    {
                        var unit = ExperimentMeasures.Unit(primary.Measure); var digits = unit == "s" ? "0.00" : "0.0";
                        status = L.Get("ui.experiment.status.done_clear", week.Label(better), Math.Abs(primary.Difference).ToString(digits, L.Culture) + " " + unit);
                    }
                    else status = L.Get("ui.experiment.status.done_unclear_private");
                    if (state.Conflict) status += "  " + L.Get("ui.experiment.status.conflict");
                    else if (state.Rejected) status += "  " + L.Get("ui.experiment.status.refused");
                    else if (state.Pending) status += "  " + L.Get("ui.experiment.status.pending_safe");
                    else if (state.Shared) status += "  " + L.Get("ui.experiment.status.sent");
                }
                else if (state.Joined) status = L.Get("ui.experiment.status.waiting");
                Text("ExperimentStatusText", status); layout.Named["ExperimentStatusText"].IsVisible = status.Length > 0;
                var lines = new List<string>();
                if (state.Summary is { ValueKind: JsonValueKind.Object } summary && summary.TryGetProperty("games", out var games) && games.ValueKind == JsonValueKind.Array)
                {
                    static int Num(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
                        && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : 0;
                    static string Str(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
                        && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                    foreach (var game in games.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object).Take(4))
                    {
                        var name = Str(game, "game"); var drivers = Num(game, "drivers");
                        lines.Add(Str(game, "verdict") switch
                        {
                            "too_few" => L.Get("ui.experiment.group.too_few", name, drivers),
                            "b_better" when week.Experiment.Variants.Length == 2 => L.Get("ui.experiment.group.ahead", name, week.Label(week.Experiment.Variants[1]), Num(game, "b_better"), drivers),
                            "a_better" when week.Experiment.Variants.Length == 2 => L.Get("ui.experiment.group.ahead", name, week.Label(week.Experiment.Variants[0]), Num(game, "a_better"), drivers),
                            "score" => L.Get("ui.experiment.group.score", name, drivers, Num(game, "target_met")),
                            _ => L.Get("ui.experiment.group.unclear", name, drivers)
                        });
                    }
                }
                Text("ExperimentGroupText", lines.Count == 0 ? L.Get("ui.experiment.group.none") : string.Join(Environment.NewLine, lines));
                layout.Named["ExperimentGroupText"].IsVisible = true;
            }
            finally { updating = false; }
        }
        void SaveChoice()
        {
            if (updating || !CanEdit) return;
            if (!_host.SetExperimentChoice(_profile, join.IsChecked == true, share.IsChecked == true)) Render();
        }
        join.IsCheckedChanged += (_, _) => SaveChoice(); share.IsCheckedChanged += (_, _) => SaveChoice();
        _experimentCardRefresh = Render;
        _profileRefresh.Add(() => { Render(); _ = Guarded(token => _host.ReloadExperimentAsync(token, L.Lang)); });
        var language = L.Lang;
        _translations.Add(() =>
        {
            Render();
            if (language == L.Lang) return;
            language = L.Lang; _ = Guarded(token => _host.ReloadExperimentAsync(token, L.Lang));
        });
    }
}
