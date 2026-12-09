using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PitCrewSharp.App;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

/// <summary>
/// Draws the real BugReportWindow to a PNG, off-screen, so the layout can be looked at
/// without starting the app or a game.
/// </summary>
static class RenderWindow
{
    public static int Run(string pngPath, string language, bool crash, bool preview, bool sent, bool feature = false)
    {
        var result = 1;
        var thread = new Thread(() => result = Render(pngPath, language, crash, preview, sent, feature));
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return result;
    }

    private static int Render(string pngPath, string language, bool crash, bool preview, bool sent, bool feature)
    {
        LocalizationService.Instance.SetLanguage(language);

        // The real app has a message loop, and with it a synchronization context that brings an
        // await back to the UI thread. This throwaway STA thread has to be given one.
        System.Threading.SynchronizationContext.SetSynchronizationContext(
            new System.Windows.Threading.DispatcherSynchronizationContext(System.Windows.Threading.Dispatcher.CurrentDispatcher));

        // App.xaml carries the shared styles (PrimaryButton, ModernTextBox, ...) the window uses.
        var app = new PitCrewSharp.App.App();
        app.InitializeComponent();

        var logs = Path.Combine(Path.GetTempPath(), "pitcrew-render-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(logs);
        File.WriteAllText(Path.Combine(logs, "sync.log"), "[10:00:00.000] AutoLogin: OK user=André de Jong\n[10:00:01.000] DBInit: OK path=C:\\Users\\jantje\\AppData\\Local\\PitCrew\\x.db\n");
        File.WriteAllText(Path.Combine(logs, "coaching.log"), "[10:00:02.000] Jack   Great job on turn 2.\n");

        var shot = TestScreenshot();
        var seed = new BugReportInput
        {
            Kind = crash ? BugReportKinds.Crash : feature ? BugReportKinds.Feature : BugReportKinds.Bug,
            Screenshot = shot,
            Context = new()
            {
                ["app_version"] = "0.8.2", ["os"] = "Microsoft Windows 10.0.26200 X64", ["ui_language"] = language, ["game"] = "AMS2",
                ["game_connected"] = true, ["track"] = "Imola", ["car"] = "Porsche 911 GT3 R",
                ["database"] = new Dictionary<string, object?> { ["path"] = @"C:\Users\jantje\AppData\Local\PitCrew\Users\x\telemetry.db", ["total_records"] = 1182181 },
                ["ai"] = new Dictionary<string, object?> { ["provider"] = "anthropic", ["model"] = "claude-sonnet-5" },
            },
        };
        if (crash)
        {
            seed.Crash = new CrashInfo { Type = "System.NullReferenceException", Message = "Object reference not set to an instance of an object.", At = "2026-09-24T10:15:00", Stack = "   at PitCrewSharp.App.MainWindow.OnTick() in MainWindow.xaml.cs:line 4711" };
            seed.Title = "NullReferenceException: Object reference not set to an instance of an object.";
        }

        var window = new BugReportWindow(new PitCrewApiClient(), seed, logs)
        {
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = 0, ShowActivated = false,
        };
        window.Show();
        Flush();
        window.FindName("TitleBox");
        if (!crash)
        {
            ((System.Windows.Controls.TextBox)window.FindName("TitleBox")).Text = feature ? "Meer stemmen voor Carlo" : "Jack praat door Carlo heen";
            ((System.Windows.Controls.TextBox)window.FindName("DescriptionBox")).Text = feature
                ? "Een tweede stem voor de race-engineer, zodat hij te onderscheiden is van Jack."
                : "Tijdens een pitstop spreken ze door elkaar heen.";
        }
        ((System.Windows.Controls.CheckBox)window.FindName("ScreenshotCheck")).IsChecked = true;
        if (preview)
        {
            ((System.Windows.Controls.Button)window.FindName("PreviewToggle")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Pump(1500);   // the preview is built on a worker thread and comes back through the dispatcher
        }
        if (sent)
        {
            var status = (System.Windows.Controls.TextBlock)window.FindName("StatusText");
            status.Text = L.Get("bug.sent", "BR-00042");
            status.Foreground = new SolidColorBrush(Color.FromRgb(0x4E, 0xCD, 0xC4));
            status.Visibility = Visibility.Visible;
        }
        Flush();

        var dpi = VisualTreeHelper.GetDpi(window);
        var target = new RenderTargetBitmap((int)Math.Ceiling(window.ActualWidth * dpi.DpiScaleX), (int)Math.Ceiling(window.ActualHeight * dpi.DpiScaleY),
            96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);
        // A dark backdrop, like the game behind the transparent window.
        var backdrop = new DrawingVisual();
        using (var dc = backdrop.RenderOpen()) dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x24, 0x28, 0x30)), null, new Rect(0, 0, window.ActualWidth, window.ActualHeight));
        target.Render(backdrop);
        target.Render(window);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(target));
        using (var fs = File.Create(pngPath)) encoder.Save(fs);
        Console.WriteLine($"{pngPath}  ({window.ActualWidth:F0} x {window.ActualHeight:F0} device-independent px, language {language})");

        window.Close();
        try { Directory.Delete(logs, true); } catch { }
        return 0;
    }

    private static void Pump(int milliseconds)
    {
        var frame = new System.Windows.Threading.DispatcherFrame();
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(milliseconds) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        System.Windows.Threading.Dispatcher.PushFrame(frame);
    }

    private static void Flush() =>
        System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);

    /// <summary>A stand-in for the HUD screenshot: a dark bar with a few coloured blocks.</summary>
    private static byte[] TestScreenshot()
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x10, 0x10, 0x14)), null, new Rect(0, 0, 1200, 140));
            dc.DrawRectangle(Brushes.Crimson, null, new Rect(20, 20, 260, 100));
            dc.DrawRectangle(Brushes.Teal, null, new Rect(300, 20, 400, 100));
            dc.DrawRectangle(Brushes.Goldenrod, null, new Rect(720, 20, 300, 100));
        }
        var bmp = new RenderTargetBitmap(1200, 140, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(visual);
        var encoder = new JpegBitmapEncoder { QualityLevel = 75 };
        encoder.Frames.Add(BitmapFrame.Create(bmp));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }
}
