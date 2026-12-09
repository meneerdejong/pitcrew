using System;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PitCrewSharp.Services;

namespace PitCrewSharp.App;

/// <summary>
/// The PitCrew tab in the SteamVR dashboard: a live copy of this window that the controller laser can use. In VR the
/// desktop window is out of reach (8 October: "I can not click on it"), so the tab shows the window and a laser click
/// is handed to the control under it: buttons, check boxes, radio buttons, tabs, list items, sliders, expanders, and a
/// combo box steps to its next item (its drop-down is a separate window that the copy does not show). Typing is not
/// possible from VR.
/// </summary>
public partial class MainWindow
{
    private const int VrDashMaxWidth = 1600;
    private int _vrDashTick;
    private double _vrDashScale = 1;
    private Point _vrDashPointer;
    private bool _vrDashDirty;

    /// <summary>Called from VrRenderTick (20 Hz): about 7 frames a second while the PitCrew tab is open.</summary>
    private void RenderVrDashboard()
    {
        if (_vrOverlay == null || !_vrOverlay.IsDashboardActive || !_vrOverlay.IsDashboardShown) return;
        if (++_vrDashTick % 3 != 0 && !_vrDashDirty) return;
        _vrDashDirty = false;

        if (Content is not FrameworkElement root || root.ActualWidth < 100 || root.ActualHeight < 100) return;
        try
        {
            _vrDashScale = Math.Min(1.0, VrDashMaxWidth / root.ActualWidth);
            int w = (int)(root.ActualWidth * _vrDashScale), h = (int)(root.ActualHeight * _vrDashScale);
            var rtb = new RenderTargetBitmap(w, h, 96 * _vrDashScale, 96 * _vrDashScale, PixelFormats.Pbgra32);
            // The window background is painted by the window itself, not by its content: put it under the copy.
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                dc.DrawRectangle(Background ?? Brushes.Black, null, new Rect(0, 0, root.ActualWidth, root.ActualHeight));
                dc.DrawRectangle(new VisualBrush(root), null, new Rect(0, 0, root.ActualWidth, root.ActualHeight));
            }
            rtb.Render(visual);

            var pixels = new byte[w * h * 4];
            rtb.CopyPixels(pixels, w * 4, 0);
            for (int i = 0; i < pixels.Length; i += 4)
                (pixels[i], pixels[i + 2]) = (pixels[i + 2], pixels[i]);   // BGRA -> RGBA
            _vrOverlay.UpdateDashboardTexture(pixels, w, h);
        }
        catch (Exception ex)
        {
            if (_vrDashTick < 10) VrLog($"Dashboard render error: {ex.Message}");
        }
    }

    private void OnVrDashboardInput(VrDashboardInput input)
    {
        if (Content is not FrameworkElement root) return;
        var point = new Point(input.X / _vrDashScale, input.Y / _vrDashScale);
        try
        {
            switch (input.Kind)
            {
                case VrDashboardInputKind.Move:
                    _vrDashPointer = point;
                    break;
                case VrDashboardInputKind.Up:
                    _vrDashPointer = point;
                    var hit = root.InputHitTest(point) as DependencyObject;
                    string what = ClickVrDashboard(hit, point);
                    VrLog($"Dashboard click at ({point.X:F0}, {point.Y:F0}): {what}");
                    _vrDashDirty = true;
                    break;
                case VrDashboardInputKind.Scroll:
                    if (FindVrAncestor<ScrollViewer>(root.InputHitTest(_vrDashPointer) as DependencyObject) is { } sv)
                    {
                        sv.ScrollToVerticalOffset(sv.VerticalOffset - input.ScrollDelta * 80);
                        _vrDashDirty = true;
                    }
                    break;
            }
        }
        catch (Exception ex)
        {
            VrLog($"Dashboard input error: {ex.Message}");
        }
    }

    /// <summary>Hand a laser click to the control under it. Returns what was clicked, for the VR log.</summary>
    private string ClickVrDashboard(DependencyObject? hit, Point point)
    {
        for (var d = hit; d != null; d = VrParent(d))
        {
            if (d is UIElement { IsEnabled: false }) return "disabled";
            switch (d)
            {
                case ComboBox cb:
                    if (cb.Items.Count > 0) cb.SelectedIndex = (cb.SelectedIndex + 1) % cb.Items.Count;
                    return $"ComboBox {cb.Name} -> {cb.SelectedIndex}";
                case RadioButton rb:
                    rb.IsChecked = true;
                    return $"RadioButton {rb.Name}";
                case ToggleButton tb:
                    ((IToggleProvider)new ToggleButtonAutomationPeer(tb)).Toggle();
                    return $"Toggle {tb.Name}";
                case Button b:
                    ((IInvokeProvider)new ButtonAutomationPeer(b)).Invoke();
                    return $"Button {b.Name}";
                case ButtonBase bb:
                    bb.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, bb));
                    return $"ButtonBase {bb.Name}";
                case TabItem ti:
                    ti.IsSelected = true;
                    return $"Tab {ti.Name}";
                case ListBoxItem li:
                    li.IsSelected = true;
                    return "ListBoxItem";
                case Slider sl when sl.ActualWidth > 0:
                    double f = Math.Clamp(((UIElement)Content).TranslatePoint(point, sl).X / sl.ActualWidth, 0, 1);
                    sl.Value = sl.Minimum + f * (sl.Maximum - sl.Minimum);
                    return $"Slider {sl.Name} = {sl.Value:F2}";
                case Expander ex:
                    ex.IsExpanded = !ex.IsExpanded;
                    return "Expander";
                case TextBoxBase:
                    return "text box (typing is not possible from VR)";
            }
        }

        // Anything else with its own mouse handlers (clickable cards, links): a left click as WPF would raise it.
        if (hit is UIElement target)
        {
            var down = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = Mouse.MouseDownEvent };
            target.RaiseEvent(down);
            var up = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = Mouse.MouseUpEvent };
            target.RaiseEvent(up);
            return $"mouse click on {target.GetType().Name}";
        }
        return "nothing";
    }

    private static DependencyObject? VrParent(DependencyObject d) =>
        d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) ?? LogicalTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);

    private static T? FindVrAncestor<T>(DependencyObject? d) where T : DependencyObject
    {
        for (; d != null; d = VrParent(d))
            if (d is T t) return t;
        return null;
    }
}
