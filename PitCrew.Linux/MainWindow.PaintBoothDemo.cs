using Avalonia.Controls;
using PitCrewSharp.LinuxApp.PaintBooth;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

/// <summary>The PaintBooth demo without an account as a page. WebKit starts on the first visit, and no account or token ever reaches it.</summary>
public sealed partial class MainWindow
{
    private readonly ContentControl _paintBoothHost = new() { MinHeight = 560, Name = "paintbooth_demo" };
    private readonly TextBlock _paintBoothProblem = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap, Foreground = Red, IsVisible = false, Name = "paintbooth_problem" };
    private PaintBoothDemoView? _paintBoothDemo;

    private Control PaintBoothPage()
    {
        // The embedded view is intentionally the isolated example car. The existing local helper
        // serves the full painter in the user's browser, where it can use their own game files.
        var browser = AsyncButton("ui.paintbooth.browser", async token =>
        {
            if (_host.OfflineMode || !Current(token)) return;
            var url = _integrations.StartPaintBooth(typeof(MainWindow).Assembly);
            if (Current(token)) await Launcher.LaunchUriAsync(new Uri(url));
        });
        browser.Name = "paintbooth_full_browser";
        browser.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center;
        var browserRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 10 };
        browserRow.Children.Add(Label("ui.paintbooth.hint", 11));
        Grid.SetColumn(browser, 1); browserRow.Children.Add(browser);
        return Stack(Section("x.paintbooth", Label("ui.paintbooth.demo_notice"), _paintBoothProblem,
            browserRow), _paintBoothHost);
    }

    /// <summary>The smoke test walks every page first; WebKit opens only for its own check, not for the whole run.</summary>
    private bool _paintBoothHeld = Program.Option("--smoke-test") != null;

    /// <summary>WebKit's threads must be gone before the runtime is: leaving it attached crashed the process at exit.</summary>
    private async Task ClosePaintBoothDemoAsync()
    {
        if (_paintBoothDemo is not { } demo) return;
        _paintBoothDemo = null; _paintBoothHost.Content = null;
        demo.Dispose();
        await Task.Delay(250);
    }

    private void OpenPaintBoothDemo()
    {
        if (_paintBoothDemo != null || _paintBoothHeld) return;
        // The web view runs on GTK's X11 backend, and fails later and out of reach without one; Wayland desktops give it Xwayland.
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")))
        {
            _paintBoothProblem.Text = L.Get("ui.paintbooth.demo_no_x11"); _paintBoothProblem.IsVisible = true;
            return;
        }
        try
        {
            _paintBoothDemo = new PaintBoothDemoView(typeof(MainWindow).Assembly);
            _paintBoothHost.Content = _paintBoothDemo;
            _paintBoothProblem.IsVisible = false;
        }
        catch (Exception error) when (error is PlatformNotSupportedException or InvalidOperationException or IOException or System.Net.Sockets.SocketException)
        {
            Services.AppLog.Sync.Append($"PaintBooth demo: {error.Message}{Environment.NewLine}");
            _paintBoothProblem.Text = L.Get("ui.paintbooth.demo_unavailable"); _paintBoothProblem.IsVisible = true;
        }
    }
}
