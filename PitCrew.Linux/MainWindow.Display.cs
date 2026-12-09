using Avalonia.Controls;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private bool _initialWindowFitComplete, _initialWindowFitWatching;

    private void FitInitialWindowToWorkArea()
    {
        if (_closing || _initialWindowFitComplete) return;
        // Wayland output snapshots arrive asynchronously and need not mark any output as primary.
        if (!_initialWindowFitWatching)
        {
            _initialWindowFitWatching = true;
            Screens.Changed += OnInitialWindowScreensChanged;
            Closed += OnInitialWindowFitClosed;
        }
        var outputs = Screens.All.Where(s => s.Bounds.Width >= 320 && s.Bounds.Height >= 320 && s.Scaling > 0).ToArray();
        var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        var unlocatedOutput = screen == null;
        screen ??= outputs.FirstOrDefault();
        if (screen == null) return;
        var area = screen.WorkingArea.Width > 0 && screen.WorkingArea.Height > 0 ? screen.WorkingArea : screen.Bounds;
        if (area.Width < 320 || area.Height < 320 || screen.Scaling <= 0) return;
        // Wayland does not expose a global position. An as-yet unplaced X11 window can also return zero.
        // Use the output's size there, including on outputs with negative coordinates, and allow placement margins.
        var unknownPosition = Position == default;
        var availableWidth = unknownPosition ? area.Width : area.Right - Math.Max(area.X, Position.X);
        var availableHeight = unknownPosition ? area.Height : area.Bottom - Math.Max(area.Y, Position.Y);
        var width = Math.Max(300, availableWidth / screen.Scaling - (unknownPosition ? 80 : 24));
        var height = Math.Max(300, availableHeight / screen.Scaling - (unknownPosition ? 120 : 56));
        // Before surface-enter identifies the output, fit either orientation of every valid output.
        // Separate width/height minima also cover a portrait screen beside a landscape screen.
        if (unlocatedOutput)
            foreach (var output in outputs)
            {
                var work = output.WorkingArea.Width > 0 && output.WorkingArea.Height > 0 ? output.WorkingArea : output.Bounds;
                width = Math.Min(width, Math.Max(300, work.Width / output.Scaling - 80));
                height = Math.Min(height, Math.Max(300, work.Height / output.Scaling - 120));
            }
        MinWidth = Math.Min(MinWidth, width); MinHeight = Math.Min(MinHeight, height);
        Width = Math.Min(Width, width); Height = Math.Min(Height, height);
        _initialWindowFitComplete = true;
        StopInitialWindowFitWatch();
    }

    private void OnInitialWindowScreensChanged(object? sender, EventArgs _) => FitInitialWindowToWorkArea();
    private void OnInitialWindowFitClosed(object? sender, EventArgs _) => StopInitialWindowFitWatch();
    private void StopInitialWindowFitWatch()
    {
        if (!_initialWindowFitWatching) return;
        _initialWindowFitWatching = false;
        Screens.Changed -= OnInitialWindowScreensChanged;
        Closed -= OnInitialWindowFitClosed;
    }
}
