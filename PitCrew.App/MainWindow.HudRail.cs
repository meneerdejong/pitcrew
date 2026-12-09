using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace PitCrewSharp.App;

/// <summary>
/// The left of the full HUD and the window's width (26 Oct 2026). The two drawer buttons and the game's name stood side
/// by side, and the window was at least 1200 wide whatever it showed, which made PitCrew large below 4K. Now the left is
/// one narrow column (the rail): on top the button of the drawer above the HUD (PitCrew's functions), in the middle the
/// game, at the bottom the button of the drawer below (the settings). The status dots on the right stand under each
/// other. The window is as narrow as the HUD's parts allow, measured, with room for the coach's last lines in column 11.
/// </summary>
public partial class MainWindow
{
    /// <summary>The coach's last lines (column 11) when the window is as narrow as it goes: about four lines of 30 letters.</summary>
    private const double HudInfoMinWidth = 140;

    private static readonly Brush RailOpenBackground = Frozen(Color.FromArgb(0x30, 0xE6, 0x39, 0x46));
    private static readonly Brush RailClosedForeground = Frozen(Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF));

    /// <summary>A drawer's button is red while the drawer is open, as the open tab in a drawer is.</summary>
    private void UpdateRailButtons()
    {
        DashboardToggle.Background = _dashboardExpanded ? RailOpenBackground : Brushes.Transparent;
        DashboardToggle.Foreground = _dashboardExpanded ? Brushes.White : RailClosedForeground;
        SettingsToggle.Background = _settingsExpanded ? RailOpenBackground : Brushes.Transparent;
        SettingsToggle.Foreground = _settingsExpanded ? Brushes.White : RailClosedForeground;
    }

    /// <summary>
    /// The full HUD's narrowest width: every column as wide as its widest shown part needs (they change with the language
    /// and the mode), column 11 HudInfoMinWidth, the margins and the border.
    /// </summary>
    private double FullHudMinWidth()
    {
        var any = new Size(double.PositiveInfinity, double.PositiveInfinity);
        var columns = new double[HudGrid.ColumnDefinitions.Count];
        foreach (UIElement part in HudGrid.Children)
        {
            if (part == HudCol11 || part.Visibility == Visibility.Collapsed || Grid.GetColumnSpan(part) != 1) continue;
            part.Measure(any);
            int c = Grid.GetColumn(part);
            columns[c] = Math.Max(columns[c], part.DesiredSize.Width);
        }
        return Math.Ceiling(columns.Sum() + HudInfoMinWidth + HudGrid.Margin.Left + HudGrid.Margin.Right
                            + MainHudBorder.BorderThickness.Left + MainHudBorder.BorderThickness.Right);
    }

    /// <summary>
    /// The full HUD's minimum width on the window. A window narrower than that grows to it; a wider one (the user's) stays.
    /// Called when the parts change: at the start, after the mini HUD, for another mode and another language.
    /// </summary>
    private void FitFullWidth()
    {
        if (_miniHudMode) return;
        double min = FullHudMinWidth();
        if (min < 400) return;   // not laid out yet
        MinWidth = min;
    }

    /// <summary>At the start: the window as narrow as the HUD allows, in the middle of the screen as before.</summary>
    private void FitFullWidthAtStart()
    {
        double was = ActualWidth > 0 ? ActualWidth : Width;
        FitFullWidth();
        if (_miniHudMode) return;
        Width = MinWidth;
        Left += (was - Width) / 2;
    }
}
