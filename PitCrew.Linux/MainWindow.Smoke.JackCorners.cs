using PitCrewSharp.Core.Coaching;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.VisualTree;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private async Task SmokeJackCornersAsync(Action<string, bool> check)
    {
        using var doc = JsonDocument.Parse("""
            {"analysis":{"analysis_json":{"driving_metrics":{"corner_analysis":[
              {"corner_number":2,"passes":3,"time_delta":0.25,"avg_entry_speed":145,"avg_min_speed":"82.0","avg_exit_speed":121,"trail_braking_pct":60},
              {"corner_number":1,"time_delta":0.8,"avg_entry_speed":155,"avg_apex_speed":91,"avg_exit_speed":130,"trail_braking_pct":50,"avg_brake_point_dist":100,"primary_issue":"Entry","suggestion":"Hold the line"},
              {"corner_number":3,"avg_entry_speed":0}
            ]}}}}
            """);
        var parsed = ParseWindowsJackCorners(doc.RootElement);
        check("jack_corner_analysis_reads_server_wrapper_and_sorts_by_loss", parsed.Length == 3 && parsed[0].Number == 1
            && parsed[0].Delta is float loss && Math.Abs(loss - .8f) < .001 && parsed[1].Number == 2 && parsed[1].Apex == 82);
        check("jack_corner_analysis_distinguishes_missing_from_zero", parsed[2].Entry == 0 && parsed[2].Apex == null
            && parsed[2].Exit == null && parsed[2].Trail == null && parsed[2].Delta == null);
        check("jack_corner_analysis_rejects_missing_data", ParseWindowsJackCorners(null).Length == 0);
        var mapped = ChooseWindowsJackCorners(parsed, [], [new JackMapCorner(8, 120), new JackMapCorner(9, 180)]);
        check("jack_corner_analysis_uses_server_and_official_number", mapped[0].Number == 8 && mapped[0].Trail == 50
            && mapped[0].Suggestion == "Entry: Hold the line");
        check("jack_corner_analysis_falls_back_to_local", ChooseWindowsJackCorners([], parsed, [])[0].Number == 1);
        check("jack_corner_analysis_falls_back_to_server_after_local_error", ChooseWindowsJackCorners(parsed, [], [])[0].Number == 1);
        _reportGeneration++; _jackCorners = parsed; RefreshWindowsJackCorners();
        await Task.Delay(100);
        var cells = _jackLayout.Named["DashJackCornerList"].GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text ?? "").ToArray();
        check("jack_corner_analysis_renders_real_values", _jackLayout.Named["DashJackCornerPanel"].IsVisible
            && cells.Any(t => t.Contains("155 km/h")) && cells.Any(t => t.Contains("+0.800s"))
            && cells.Any(t => t.Contains("0 km/h")) && cells.Any(t => t.Contains("—")));
        ResetWindowsJack();
        check("jack_corner_analysis_clears_on_session_change", !_jackLayout.Named["DashJackCornerPanel"].IsVisible && _jackCorners.Count == 0);

        // The map's corners on the track picture and in the chart, as on Windows (22 November 2026)
        SetWindowsJackMapCorners([new DrawnCorner(1, "La Source", 80, 120, 170), new DrawnCorner(3, "", 900, 950, 1010)]);
        check("jack_map_corners_on_track_and_chart", _windowsCircuit.CornersAlongLap && _windowsCircuit.ShapeCorners?.Count == 2
            && _windowsChart.Corners.Count == 2 && _windowsChart.Corners[1].Label == "T3" && Math.Abs(_windowsChart.Corners[0].Dist - 120) < .01);
        ClearWindowsJackCorners();
        check("jack_map_corners_clear", !_windowsCircuit.CornersAlongLap && _windowsChart.Corners.Count == 0);

        // The trays' text size: both trays and the labels drawn in the pictures scale together
        var size = _textSize;
        ApplyTextSize(130);
        check("text_size_scales_trays_and_pictures", _dashboardScale.LayoutTransform is Avalonia.Media.ScaleTransform { ScaleX: 1.3 }
            && _settingsScale.LayoutTransform is Avalonia.Media.ScaleTransform && Math.Abs(PitCrewSharp.App.TelemetryChartRenderer.TextScale - 1.3) < .001);
        ApplyTextSize(size);
    }
}
