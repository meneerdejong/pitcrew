using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private sealed record JackCorner(int Number, float? Delta, float? Entry, float? Apex, float? Exit, float? Trail,
        string? SuggestionKey, string? Suggestion, float? BrakeDistance);
    private sealed record JackMapCorner(int Number, float Apex);
    private IReadOnlyList<JackCorner> _jackCorners = [];

    private void InitWindowsJackCorners()
    {
        ((ItemsControl)_jackLayout.Named["DashJackCornerList"]).ItemTemplate = new FuncDataTemplate<JackCorner>((corner, _) =>
        {
            if (corner == null) return new Border();
            var title = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 0, 0, 6) };
            var header = new TextBlock { Text = L.Get("ui.jack.corner", corner.Number), FontSize = 12, FontWeight = FontWeight.Bold, Foreground = Brush.Parse("#4ecdc4") };
            var delta = new TextBlock { Text = corner.Delta is float loss ? (loss > 0 ? "+" : "") + loss.ToString("F3", L.Culture) + "s" : "—",
                FontSize = 12, FontWeight = FontWeight.Bold, Foreground = Brush.Parse(corner.Delta > .01 ? "#e63946" : "#4ecdc4") };
            Grid.SetColumn(delta, 1); title.Children.Add(header); title.Children.Add(delta);
            var metrics = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
            static string Metric(float? value, string unit) => value is float number ? number.ToString("F0", L.Culture) + unit : "—";
            foreach (var (key, value) in new[] { ("x.entry", Metric(corner.Entry, " km/h")),
                         ("x.apex", Metric(corner.Apex, " km/h")), ("x.exit", Metric(corner.Exit, " km/h")),
                         ("x.trail_brake", Metric(corner.Trail, "%")) })
                metrics.Children.Add(new TextBlock { Text = L.Get(key) + value, FontSize = 9, Foreground = Brush.Parse("#ccffffff"), Margin = new Thickness(0, 0, 12, 0) });
            var content = new StackPanel(); content.Children.Add(title); content.Children.Add(metrics);
            var suggestion = corner.SuggestionKey != null ? L.Get(corner.SuggestionKey) : corner.Suggestion;
            if (!string.IsNullOrWhiteSpace(suggestion)) content.Children.Add(new TextBlock { Text = suggestion, TextWrapping = TextWrapping.Wrap,
                Foreground = Brush.Parse("#aaffffff"), FontSize = 10 });
            return new Border { Background = Brush.Parse("#15ffffff"), CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 8),
                Margin = new Thickness(0, 0, 0, 6), Child = content };
        });
    }

    private void RefreshWindowsJackCorners()
    {
        if (_jackLayout == null) return;
        var list = (ItemsControl)_jackLayout.Named["DashJackCornerList"];
        // Recreate the native template so already visible numbers and labels follow a language change.
        list.ItemsSource = null; list.ItemsSource = _jackCorners;
        _jackLayout.Named["DashJackCornerPanel"].IsVisible = _jackCorners.Count > 0;
    }
    private void ClearWindowsJackCorners() { _jackCorners = []; RefreshWindowsJackCorners(); SetWindowsJackMapCorners([]); }

    /// <summary>
    /// The corners of Jack's map on the track picture (T-number and name beside the track, each corner lighter from turn-in
    /// to exit) and in the chart (T-number at the apex), as the Windows Jack tab draws them. Only from the app's own map,
    /// on the lap's own distances: no number is better than a wrong one.
    /// </summary>
    private void SetWindowsJackMapCorners(List<DrawnCorner> corners)
    {
        var shapes = corners.Select(c => new PitCrewSharp.App.CircuitTopViewRenderer.ShapeCorner(c.Name, c.Start, c.End, false, c.Label, c.Apex)).ToList();
        _windowsCircuit.ShapeCorners = shapes.Count > 0 ? shapes : null;
        _windowsCircuit.CornersAlongLap = shapes.Count > 0;
        _windowsChart.Corners = shapes.Select(c => ((double)c.Apex, "T" + c.Number)).ToList();
        if (_jackPrimaryPoints.Count >= 10) RenderWindowsJack();
    }

    private async Task LoadWindowsJackCornersAsync(int session, CancellationToken token, long request, string path)
    {
        Task<JsonElement?>? pending = null;
        if (!_host.UseProfile(token, h =>
        {
            var serverId = h.Store.GetServerSessionId(session);
            if (!h.OfflineMode && h.Api.IsLoggedIn && serverId > 0) pending = h.Api.GetAnalysisAsync(serverId);
        })) return;
        var local = await Task.Run(() =>
        {
            try
            {
                token.ThrowIfCancellationRequested();
                using var store = LocalTelemetryStore.OpenForReading(path);
                var measured = SessionCorners.Measure(store, session);
                token.ThrowIfCancellationRequested();
                if (measured == null) return (Corners: Array.Empty<JackCorner>(), Map: Array.Empty<JackMapCorner>(), Drawn: new List<DrawnCorner>());
                measured.Map.ApplyOfficialNumbers(measured.Track, measured.Variation);
                // The real corner names (La Source, Eau Rouge...) for the track map, as on Windows
                measured.Map.ClearNames();
                var (catalog, exact) = CornerNameCatalog.For(measured.Game, measured.Track, measured.Variation);
                measured.Map.ApplyNames(catalog, exact);
                var drawn = measured.Map.DrawnCorners();
                var labels = measured.Map.Turns.ToDictionary(t => t.Number, t => t.Label);
                var map = measured.Map.Turns.Select(t => new JackMapCorner(t.Label, t.Apex)).ToArray();
                var corners = measured.ToCornerAnalysis().Corners.OrderByDescending(c => c.TimeLoss).Take(5).Select(c =>
                    new JackCorner(labels.GetValueOrDefault(c.CornerNumber, c.CornerNumber), c.Passes >= 2 ? c.TimeLoss : null,
                        c.AvgEntrySpeed, c.AvgApexSpeed, c.AvgExitSpeed, c.AvgBrakeDistance > 0 ? c.AvgTrailBraking * 100 : null,
                        c.Findings.Contains(FindingKind.ReleaseTooEarly) ? "coach.report.jack.corner_abrupt_braking" :
                        c.Findings.Any(f => f is FindingKind.ExitSlow or FindingKind.ThrottleLate) ? "coach.report.jack.corner_speed_loss" : null,
                        null, c.AvgBrakeDistance)).ToArray();
                token.ThrowIfCancellationRequested();
                return (Corners: corners, Map: map, Drawn: drawn);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                System.Diagnostics.Debug.WriteLine($"[Jack] Local corner analysis: {error.Message}");
                return (Corners: Array.Empty<JackCorner>(), Map: Array.Empty<JackMapCorner>(), Drawn: new List<DrawnCorner>());
            }
        }, token);
        if (!Current(token) || request != _reportGeneration || _selectedSession != session) return;
        SetWindowsJackMapCorners(local.Drawn);
        if (local.Corners.Length > 0) { _jackCorners = local.Corners; RefreshWindowsJackCorners(); }
        if (pending == null) return;
        var response = await pending.WaitAsync(token);
        if (!Current(token) || request != _reportGeneration || _selectedSession != session) return;
        var remote = ParseWindowsJackCorners(response);
        if (remote.Length > 0) { _jackCorners = ChooseWindowsJackCorners(remote, local.Corners, local.Map); RefreshWindowsJackCorners(); }
    }

    private static JackCorner[] ParseWindowsJackCorners(JsonElement? response)
    {
        if (response is not { ValueKind: JsonValueKind.Object } root || !root.TryGetProperty("analysis", out var wrapper) || wrapper.ValueKind != JsonValueKind.Object)
            return [];
        var data = wrapper.TryGetProperty("analysis_json", out var nested) && nested.ValueKind == JsonValueKind.Object ? nested : wrapper;
        var metrics = data.TryGetProperty("driving_metrics", out var driving) && driving.ValueKind == JsonValueKind.Object ? driving : data;
        if (!metrics.TryGetProperty("corner_analysis", out var corners) || corners.ValueKind != JsonValueKind.Array) return [];
        static float? Number(JsonElement el, string key)
        {
            if (!el.TryGetProperty(key, out var p)) return null;
            float value = 0;
            var valid = p.ValueKind == JsonValueKind.Number ? p.TryGetSingle(out value)
                : p.ValueKind == JsonValueKind.String && float.TryParse(p.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out value);
            return valid && float.IsFinite(value) ? value : null;
        }
        static string Text(JsonElement el, string key) => el.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() ?? "" : "";
        return corners.EnumerateArray().Where(c => c.ValueKind == JsonValueKind.Object).Select(c =>
        {
            var apex = Number(c, "avg_apex_speed");
            var suggestion = Text(c, "suggestion"); var issue = Text(c, "primary_issue");
            return new JackCorner((int)(Number(c, "corner_number") ?? 0), Number(c, "time_delta"),
                Number(c, "avg_entry_speed"), apex > 0 ? apex : Number(c, "avg_min_speed") ?? apex, Number(c, "avg_exit_speed"), Number(c, "trail_braking_pct"), null,
                string.IsNullOrWhiteSpace(suggestion) ? null : string.IsNullOrWhiteSpace(issue) ? suggestion : issue + ": " + suggestion,
                Number(c, "avg_brake_point_dist") is > 0 and var brake ? brake : Number(c, "avg_bp"));
        }).Where(c => c.Number > 0).OrderByDescending(c => c.Delta ?? float.NegativeInfinity).Take(5).ToArray();
    }

    private static JackCorner[] MapWindowsJackCorners(IEnumerable<JackCorner> corners, IReadOnlyList<JackMapCorner> map) => corners.Select(c =>
    {
        if (c.BrakeDistance is not float brake || brake <= 0 || map.Count == 0) return c;
        var next = map.Where(turn => turn.Apex >= brake - 30 && turn.Apex - brake < 400)
            .OrderBy(turn => turn.Apex).FirstOrDefault();
        return next is { Number: > 0 } ? c with { Number = next.Number } : c;
    }).ToArray();

    private static JackCorner[] ChooseWindowsJackCorners(JackCorner[] remote, JackCorner[] local, IReadOnlyList<JackMapCorner> map) =>
        remote.Length > 0 ? MapWindowsJackCorners(remote, map) : local;
}
