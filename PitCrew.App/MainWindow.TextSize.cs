using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace PitCrewSharp.App;

/// <summary>
/// The text size of the dashboard (the tray at the top) and the settings (the tray at the bottom): the HUD could be made
/// larger, the trays not, and their 8- to 11-point text was too small to read (taku_yama in the Community forum, 22 November
/// 2026). The trays are scaled as a whole, so nothing is cut off or overlaps, and the pictures drawn in them (the track, the
/// telemetry chart) draw their labels at the same size. Saved as ui_text_size, as a percentage.
/// </summary>
public partial class MainWindow
{
    private static readonly int[] TextSizes = { 90, 100, 115, 130, 150, 175 };
    private int _textSize = 100;

    private void InitTextSize()
    {
        TextSizeCombo.Items.Clear();
        foreach (var size in TextSizes) TextSizeCombo.Items.Add(new ComboBoxItem { Content = $"{size}%", Tag = size });
        int saved = 100;
        try
        {
            if (_localStore.GetCoachSetting("ui_text_size") is { } value && int.TryParse(value, out int v) && TextSizes.Contains(v)) saved = v;
        }
        catch (Exception ex) { LogAction("TextSizeError", ex.Message); }
        var was = _isRestoringSettings;
        _isRestoringSettings = true;
        try { TextSizeCombo.SelectedIndex = Array.IndexOf(TextSizes, saved); }
        finally { _isRestoringSettings = was; }
        ApplyTextSize(saved);
    }

    private void TextSizeCombo_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (TextSizeCombo.SelectedItem is not ComboBoxItem { Tag: int size } || size == _textSize) return;
        ApplyTextSize(size);
        if (!_isRestoringSettings) SaveUiSetting("text_size", size.ToString());
    }

    private void ApplyTextSize(int percent)
    {
        _textSize = percent;
        double f = percent / 100.0;
        foreach (var tray in new[] { DashboardPanel, SettingsPanel })
            if (tray.Child is FrameworkElement content)
                content.LayoutTransform = Math.Abs(f - 1) < 0.001 ? Transform.Identity : new ScaleTransform(f, f);
        CircuitTopViewRenderer.TextScale = f;
        TelemetryChartRenderer.TextScale = f;
        try { RerenderCircuit(); } catch (Exception ex) { LogAction("TextSizeError", ex.Message); }
    }
}
