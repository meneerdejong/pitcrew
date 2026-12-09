using Avalonia.Controls;
using Avalonia.Media;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

/// <summary>
/// The text size of the dashboard (the tray at the top) and the settings (the tray at the bottom), as on Windows
/// (PitCrew.App MainWindow.TextSize.cs): their small text was too small to read (taku_yama in the Community forum,
/// 22 November 2026). The trays are scaled as a whole, so nothing is cut off or overlaps, and the pictures drawn in them
/// (the track, the telemetry chart) draw their labels at the same size. Saved per profile as ui_text_size, a percentage.
/// </summary>
public sealed partial class MainWindow
{
    private static readonly int[] TextSizes = [90, 100, 115, 130, 150, 175];
    private readonly LayoutTransformControl _dashboardScale = new(), _settingsScale = new();
    private int _textSize = 100;

    private ComboBox TextSizeChoice()
    {
        var box = Choices(TextSizes.Select(size => new Choice(size.ToString(), () => size + "%")), id =>
        {
            if (!int.TryParse(id, out var size) || size == _textSize) return;
            ApplyTextSize(size);
            TryAction(() => _host.UseProfile(_profile, h => h.Store.SaveCoachSetting("ui_text_size", size.ToString())));
        });
        box.Name = "settings_text_size";
        void Load()
        {
            int saved = 100;
            _host.UseProfile(_profile, h =>
            {
                if (int.TryParse(h.Store.GetCoachSetting("ui_text_size"), out var v) && TextSizes.Contains(v)) saved = v;
            });
            var old = _refreshing; _refreshing = true;
            try { Select(box, saved.ToString()); }
            finally { _refreshing = old; }
            ApplyTextSize(saved);
        }
        _profileRefresh.Add(Load);
        Load();
        return box;
    }

    private void ApplyTextSize(int percent)
    {
        _textSize = percent;
        double f = percent / 100.0;
        var scale = Math.Abs(f - 1) < 0.001 ? null : new ScaleTransform(f, f);
        _dashboardScale.LayoutTransform = scale;
        _settingsScale.LayoutTransform = scale;
        PitCrewSharp.App.CircuitTopViewRenderer.TextScale = f;
        PitCrewSharp.App.TelemetryChartRenderer.TextScale = f;
        if (_jackPrimaryPoints.Count >= 10) RenderWindowsJack();
    }
}
