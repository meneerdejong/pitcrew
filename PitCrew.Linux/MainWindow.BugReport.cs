using System.IO.Compression;
using System.Net;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Desktop;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

/// <summary>Bug reports: the button in the settings, the question after a crash, and the error dialog, as Windows' MainWindow.BugReport.</summary>
public sealed partial class MainWindow
{
    private static MainWindow? _instance;
    private static int _crashDialogOpen;
    private bool _bugReportOpen;
    private BugReportWindow? _bugWindow;
    private Window? _crashPrompt;

    private Button ReportBugButton()
    {
        var button = Button("bug.button", () => _ = OpenBugReportAsync(null));
        button.Name = "report_bug";
        _translations.Add(() => ToolTip.SetTip(button, L.Get("bug.button_tooltip")));
        return button;
    }

    /// <summary>With a crash it reports last time's fault; without, a normal report with a picture of the window as it is now, which the player still has to tick.</summary>
    private async Task OpenBugReportAsync(CrashInfo? crash)
    {
        if (_bugReportOpen || _closing) return;
        _bugReportOpen = true;
        try
        {
            var screen = Screens.Primary;
            var profile = _profile;
            var seed = new BugReportInput
            {
                Kind = crash != null ? BugReportKinds.Crash : BugReportKinds.Bug, Crash = crash,
                Title = crash != null ? BugReportBuilder.CrashTitle(crash) : "",
                Screenshot = crash == null ? CaptureWindowJpeg() : null,   // the window of now says nothing about a crash of last time
                Context = _host.BugReportContext(screen?.Bounds.Width ?? 0, screen?.Bounds.Height ?? 0, screen?.Scaling ?? 1),
            };
            _bugWindow = new BugReportWindow(seed, AppLog.Folder, (payload, token) => SubmitReportAsync(profile, payload, token), PickReportZipAsync);
            await _bugWindow.ShowDialog(this);
        }
        finally { _bugWindow = null; _bugReportOpen = false; }
    }

    private Task<BugReportSendResult> SubmitReportAsync(CancellationToken profile, BugReportPayload payload, CancellationToken token)
    {
        Task<BugReportSendResult>? sending = null;
        return _host.UseProfile(profile, host => sending = host.Api.SubmitBugReportAsync(payload, token))
            ? sending! : Task.FromResult(BugReportSendResult.Failed(BugReportSendError.Cancelled));
    }

    private async Task<string?> PickReportZipAsync(string name)
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            SuggestedFileName = name, DefaultExtension = "zip",
            FileTypeChoices = [new FilePickerFileType(L.Get("bug.save_filter").Split('|')[0]) { Patterns = ["*.zip"] }],
        });
        return file?.TryGetLocalPath();
    }

    /// <summary>The window as a JPEG (at most 1280 wide), or null when that does not work.</summary>
    private byte[]? CaptureWindowJpeg()
    {
        try
        {
            if (WindowState == WindowState.Minimized || Bounds.Width < 10 || Bounds.Height < 10) return null;
            using var bitmap = new RenderTargetBitmap(new PixelSize((int)Bounds.Width, (int)Bounds.Height), new Vector(96, 96));
            bitmap.Render(this);
            using var png = new MemoryStream();
            bitmap.Save(png, PngBitmapEncoderOptions.Default);
            using var decoded = SkiaSharp.SKBitmap.Decode(png.ToArray());
            var scale = Math.Min(1, 1280f / decoded.Width);
            using var surface = SkiaSharp.SKSurface.Create(new SkiaSharp.SKImageInfo((int)(decoded.Width * scale), (int)(decoded.Height * scale)));
            surface.Canvas.Clear(new SkiaSharp.SKColor(0x10, 0x10, 0x14));
            surface.Canvas.Scale(scale);
            surface.Canvas.DrawBitmap(decoded, 0, 0);
            using var image = surface.Snapshot();
            using var jpeg = image.Encode(SkiaSharp.SKEncodedImageFormat.Jpeg, 75);
            return jpeg.Size <= BugReportBuilder.MaxScreenshotBytes ? jpeg.ToArray() : null;
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentException or NullReferenceException)
        {
            AppLog.Sync.Append($"ReportBug: screenshot failed: {error.Message}{Environment.NewLine}");
            return null;
        }
    }

    /// <summary>After a crash of last time: ask whether it may be reported. The file goes whatever the answer: crash.log keeps the details, and asking at every start is nagging.</summary>
    private async Task PromptPendingCrashAsync()
    {
        var crash = PendingCrash.Load(AppLog.Folder);
        if (crash == null) return;
        PendingCrash.Clear(AppLog.Folder);
        var message = crash.Message.Length > 200 ? crash.Message[..200] + "..." : crash.Message;
        var dialog = _crashPrompt = new Window { Title = L.Get("bug.window_title"), Width = 480, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = Navy };
        var yes = new Button { Content = L.Get("ui.linux.continue"), Name = "crash_prompt_yes" }; var no = new Button { Content = L.Get("x.cancel"), Name = "crash_prompt_no" };
        yes.Click += (_, _) => dialog.Close(true); no.Click += (_, _) => dialog.Close(false);
        dialog.Content = new Border { Padding = new Thickness(22), Child = Stack(new TextBlock { Text = L.Get("bug.crash_prompt", $"{crash.Type}\n{message}\n({crash.At})"), TextWrapping = Avalonia.Media.TextWrapping.Wrap }, Row(yes, no)) };
        var answer = await dialog.ShowDialog<bool>(this);
        _crashPrompt = null;
        if (answer) await OpenBugReportAsync(crash);
    }

    /// <summary>Registers the handlers of the process and the UI thread. Crash handling works before any window exists.</summary>
    internal static void InstallCrashHandling()
    {
        DesktopCrashLog.InstallProcessHandlers(AppLog.Folder, ShowCrash);
        Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            DesktopCrashLog.Record(AppLog.Folder, "UI Thread Exception", e.Exception);
            ShowCrash("UI Thread Exception", e.Exception);
            e.Handled = true;
        };
    }

    private static void ShowCrash(string context, Exception error)
    {
        if (Program.Option("--smoke-test") != null || _instance is not { } window) return;
        var root = DesktopCrashLog.RootCause(error);
        Dispatcher.UIThread.Post(async () =>
        {
            if (window._closing || Interlocked.Exchange(ref _crashDialogOpen, 1) != 0) return;
            try
            {
                var dialog = new Window { Title = L.Get("ui.crash.title", context), Width = 520, SizeToContent = SizeToContent.Height, CanResize = false, Topmost = true,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = Navy };
                var close = new Button { Content = L.Get("bug.close") };
                close.Click += (_, _) => dialog.Close();
                var text = L.Get("ui.crash.message", root.GetType().Name, root.Message).Replace(@"%LocalAppData%\PitCrew\crash.log", Path.Combine(AppLog.Folder, "crash.log"));
                dialog.Content = new Border { Padding = new Thickness(22), Child = Stack(new TextBlock { Text = text, TextWrapping = Avalonia.Media.TextWrapping.Wrap }, close) };
                await dialog.ShowDialog(window);
            }
            catch (Exception failed) when (failed is InvalidOperationException) { AppLog.Sync.Append($"Crash dialog: {failed.Message}{Environment.NewLine}"); }
            finally { Interlocked.Exchange(ref _crashDialogOpen, 0); }
        });
    }

    private sealed class FakeReportServer : HttpMessageHandler
    {
        public string Body { get; private set; } = "";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = "";
            if (request.Content != null)
            {
                await using var raw = await request.Content.ReadAsStreamAsync(cancellationToken);
                await using var unpacked = request.Content.Headers.ContentEncoding.Contains("gzip") ? new GZipStream(raw, CompressionMode.Decompress) : raw;
                using var reader = new StreamReader(unpacked, Encoding.UTF8);
                body = await reader.ReadToEndAsync(cancellationToken);
            }
            if (request.RequestUri!.AbsolutePath.EndsWith("/login", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"token\":\"synthetic-report-token\",\"username\":\"Reporter\",\"user_id\":7}", Encoding.UTF8, "application/json") };
            Body = body;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"success\":true,\"reference\":\"R-1234\"}", Encoding.UTF8, "application/json") };
        }
    }

    private async Task SmokeBugReportAsync(Action<string, bool> check)
    {
        async Task Idle() => await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        async Task<bool> Until(Func<bool> condition) { for (int i = 0; i < 200 && !condition(); i++) await Task.Delay(20); return condition(); }
        const string secret = "abcdef0123456789abcdef";
        var crashLog = Path.Combine(AppLog.Folder, "crash.log");
        PendingCrash.Clear(AppLog.Folder);
        Dispatcher.UIThread.Post(() => throw new InvalidOperationException($"smoke crash token={secret}"));
        await Idle();
        var logged = await Until(() => File.Exists(crashLog));
        var log = logged ? await File.ReadAllTextAsync(crashLog) : "";
        check("crash_ui_exception_keeps_the_app_alive_and_logs", log.Contains("UI Thread Exception") && log.Contains("smoke crash") && IsVisible);
        check("crash_log_keeps_no_secret", !log.Contains(secret));
        check("crash_saved_for_next_start", PendingCrash.Load(AppLog.Folder) is { Origin: "UI Thread Exception" });

        var prompt = PromptPendingCrashAsync();
        await Until(() => _crashPrompt != null);
        check("crash_prompt_clears_the_saved_crash", _crashPrompt != null && PendingCrash.Load(AppLog.Folder) == null);
        (FindNamed((Control)_crashPrompt!.Content!, "crash_prompt_yes") as Button)?.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        await Until(() => _bugWindow != null);
        check("crash_prompt_opens_a_crash_report", _bugWindow?.CrashBanner.IsVisible == true && _bugWindow.TitleBox.Text?.Contains("smoke crash") == true && !_bugWindow.TitleBox.Text.Contains(secret));
        _bugWindow?.Close(); await prompt;
        check("crash_prompt_asks_once", PendingCrash.Load(AppLog.Folder) == null && !_bugReportOpen);

        var open = OpenBugReportAsync(null);
        await Until(() => _bugWindow != null);
        var window = _bugWindow!;
        check("bug_report_needs_a_title", !window.SendButton.IsEnabled);
        window.TitleBox.Text = "Report from the smoke test"; window.DescriptionBox.Text = "It went wrong.";
        await Idle();
        check("bug_report_title_enables_send", window.SendButton.IsEnabled);
        check("bug_report_offers_the_window_picture_unticked", window.ScreenshotCheck.Parent != null && window.ScreenshotCheck.IsChecked != true);
        window.PreviewToggle.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        await Until(() => window.PreviewBox.Text is { Length: > 1 });
        check("bug_report_shows_what_goes_along", window.PreviewBox.Text?.Contains("Report from the smoke test") == true && !window.PreviewBox.Text.Contains(secret));
        await window.SendAsync();
        check("bug_report_without_login_is_refused_and_stays_open", window.StatusText.Text == L.Get("bug.error_not_logged_in") && window.SendButton.IsVisible);
        window.Close(); await open;

        var server = new FakeReportServer();
        using var api = new PitCrewApiClient(server) { BaseUrl = "http://127.0.0.1:9" };
        await api.LoginAsync("Reporter", "synthetic-password");
        var zip = Path.Combine(Path.GetDirectoryName(AppLog.Folder)!, "smoke-report.zip");
        var form = new BugReportWindow(new BugReportInput { Title = "Sent to the fake server", Context = _host.BugReportContext(1920, 1080, 1) }, AppLog.Folder,
            (payload, token) => api.SubmitBugReportAsync(payload, token), _ => Task.FromResult<string?>(zip));
        form.Show(this);
        await form.SaveAsync();
        using (var archive = ZipFile.OpenRead(zip))
            check("bug_report_saves_a_zip", archive.GetEntry("report.txt") != null && form.Completed);
        await form.SendAsync();
        check("bug_report_sends_to_the_server", form.Reference == "R-1234" && form.StatusText.Text == L.Get("bug.sent", "R-1234") && !form.SendButton.IsVisible && !form.Form.IsEnabled);
        check("bug_report_carries_context_without_secrets", server.Body.Contains("Sent to the fake server") && server.Body.Contains("smoke crash") && !server.Body.Contains(secret) && !server.Body.Contains("synthetic-report-token") && !server.Body.Contains("synthetic-password"));
        form.Close();

        var button = (Button)FindNamed(_pages["settings"], "report_bug")!;
        button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        await Until(() => _bugWindow != null);
        check("bug_report_button_in_settings", _bugWindow != null);
        _bugWindow?.Close(); await Until(() => !_bugReportOpen);
        var native = typeof(AudioDevices).Assembly.GetType("PitCrewSharp.Services.SdlNative")!;
        var runAudio = native.GetMethod("RunAudio", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.MakeGenericMethod(typeof(int));
        using var release = new ManualResetEventSlim();
        var wasStalled = AudioDevices.SoundStalled;
        if (!wasStalled) try { runAudio.Invoke(null, [(Func<int>)(() => { release.Wait(); return 1; }), null, TimeSpan.FromMilliseconds(50)]); } catch (System.Reflection.TargetInvocationException) { }
        await Until(() => _soundWarning.IsVisible);
        check("sound_stall_shows_a_warning_on_the_sound_page", _soundWarning.IsVisible && _soundWarning.Text == L.Get("ui.sound.stalled") && !string.IsNullOrWhiteSpace(_soundWarning.Text));
        release.Set();
        if (!wasStalled) { await Until(() => !_soundWarning.IsVisible); check("sound_back_hides_the_warning", !_soundWarning.IsVisible); }
        _paintBoothHeld = false;
        Navigate("paintbooth");
        var fullPainter = FindNamed(_pages["paintbooth"], "paintbooth_full_browser") as Button;
        var paintField = typeof(DesktopGameIntegrations).GetField("_paint", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var helperBefore = (paintField.GetValue(_integrations) as Services.PaintBooth.PaintBoothServer)?.IsListening == true;
        fullPainter?.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        await Task.Delay(50);
        var helperAfter = (paintField.GetValue(_integrations) as Services.PaintBooth.PaintBoothServer)?.IsListening == true;
        check("paintbooth_browser_action_visible_and_offline_safe", fullPainter is { IsEffectivelyVisible: true } && helperAfter == helperBefore);
        // Exercise leaving while WebKit and its native navigation guard are still starting.
        Navigate("dashboard");
        await Until(() => _paintBoothDemo?.Browser.IsLoaded == true || _paintBoothProblem.IsVisible);
        var loadedWhileHidden = _paintBoothDemo == null || !_paintBoothDemo.IsEffectivelyVisible;
        Navigate("paintbooth");
        check("paintbooth_navigation_during_load", loadedWhileHidden && (_paintBoothDemo == null || _paintBoothDemo.IsEffectivelyVisible));
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")))
            check("paintbooth_demo_says_it_needs_x11", _paintBoothDemo == null && _paintBoothProblem.IsVisible && _paintBoothProblem.Text == L.Get("ui.paintbooth.demo_no_x11"));
        else check("paintbooth_demo_opens_without_account_helper", _paintBoothDemo != null && !_paintBoothProblem.IsVisible && _paintBoothDemo.Origin.Host == "127.0.0.1"
            && _paintBoothDemo.Origin.Port != Services.PaintBooth.PaintBoothServer.DefaultPort);
        if (_paintBoothDemo is { } painter)
        {
            // Use the real example painter, but no account or game files. A detached NativeWebView
            // reloads its page and loses the painted canvas on the next visit.
            string? painted = null;
            for (var attempt = 0; attempt < 100; attempt++)
            {
                try
                {
                    painted = await painter.Browser.InvokeScript("(()=>{if(!document.querySelector('#status')?.textContent?.includes('Example car loaded'))return '';document.querySelector('#colorAll').click();window.__pitcrewPainted=document.querySelector('#status')?.textContent;return window.__pitcrewPainted})()");
                    if (painted?.Contains("Coloured all panels") == true) break;
                }
                catch (Exception) { /* WebKit has not finished starting yet. */ }
                await Task.Delay(150);
            }
            var originalHandle = painter.Browser.TryGetPlatformHandle()?.Handle;
            for (var attempt = 0; attempt < 30; attempt++)
            {
                var ready = await painter.Browser.InvokeScript("!!window.__pitcrewFrameGate");
                if (ready?.Contains("true") == true) break;
                await Task.Delay(100);
            }
            await painter.Browser.InvokeScript("(()=>{window.__pitcrewFrames=0;const tick=()=>{window.__pitcrewFrames++;requestAnimationFrame(tick)};requestAnimationFrame(tick);return true})()");
            static int ReadFrames(string? text) => int.TryParse(text?.Trim('"'), out var count) ? count : -1;
            // Software WebGL under Xvfb can run far below the physical display's frame rate.
            // Wait for the same number of callbacks, bounded in time, rather than requiring them
            // to fit in 300–500 ms. A frozen frame loop still fails.
            async Task<int> WaitForFrames(int baseline, int minimum)
            {
                if (baseline < 0) return -1;
                var elapsed = System.Diagnostics.Stopwatch.StartNew();
                var observed = baseline;
                while (elapsed.Elapsed < TimeSpan.FromSeconds(8))
                {
                    observed = ReadFrames(await painter.Browser.InvokeScript("window.__pitcrewFrames").WaitAsync(TimeSpan.FromSeconds(2)));
                    if (observed >= baseline + minimum) return observed;
                    await Task.Delay(100);
                }
                return observed;
            }
            await Task.Delay(1000);
            var visibleFrames = await painter.Browser.InvokeScript("window.__pitcrewFrames");
            Navigate("dashboard"); await Task.Delay(1200);
            var retained = !painter.IsEffectivelyVisible && painter.Browser.IsLoaded && _paintBoothPageBody.Content == _pages["paintbooth"];
            string? hiddenFrames = null;
            try { hiddenFrames = await painter.Browser.InvokeScript("window.__pitcrewFrames").WaitAsync(TimeSpan.FromSeconds(2)); } catch (Exception) { }
            Navigate("paintbooth");
            string? restored = null;
            try
            {
                restored = await painter.Browser.InvokeScript("window.__pitcrewPainted || ''");
                var before = ReadFrames(visibleFrames); var hidden = ReadFrames(hiddenFrames);
                var resumedFrames = await WaitForFrames(hidden, 4);
                Console.WriteLine($"paintbooth_animation_probe visible={visibleFrames} hidden={hiddenFrames} resumed={resumedFrames}");
                check("paintbooth_hidden_animation_pauses_and_resumes", before > 0 && hidden >= before && hidden - before <= 3 && resumedFrames > hidden + 3);
            }
            catch (Exception) { check("paintbooth_hidden_animation_pauses_and_resumes", false); }
            check("paintbooth_tab_switch_preserves_paint", painted?.Contains("Coloured all panels") == true
                && retained && painter.Browser.TryGetPlatformHandle()?.Handle == originalHandle && restored == painted);
            Navigate("dashboard"); Navigate("paintbooth"); Navigate("dashboard"); Navigate("paintbooth");
            string? rapid = null, firstRapidFrame = null;
            var laterRapidFrame = -1;
            try
            {
                rapid = await painter.Browser.InvokeScript("window.__pitcrewPainted || ''");
                firstRapidFrame = await painter.Browser.InvokeScript("window.__pitcrewFrames");
                laterRapidFrame = await WaitForFrames(ReadFrames(firstRapidFrame), 3);
            }
            catch (Exception) { }
            Console.WriteLine($"paintbooth_rapid_probe painted={painted} rapid={rapid} visible={painter.IsEffectivelyVisible} first={firstRapidFrame} later={laterRapidFrame}");
            check("paintbooth_rapid_tab_switch_retains_state", rapid == painted && painter.IsEffectivelyVisible
                && ReadFrames(firstRapidFrame) >= 0 && laterRapidFrame > ReadFrames(firstRapidFrame) + 2);
            _dashboardToggle.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            await Task.Delay(1100);
            string? drawerHidden = null;
            try { drawerHidden = await painter.Browser.InvokeScript("window.__pitcrewFrames"); } catch (Exception) { }
            _dashboardToggle.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            var drawerShown = -1;
            try { drawerShown = await WaitForFrames(ReadFrames(drawerHidden), 4); } catch (Exception) { }
            Console.WriteLine($"paintbooth_drawer_probe visible={laterRapidFrame} hidden={drawerHidden} resumed={drawerShown} effectivelyVisible={painter.IsEffectivelyVisible}");
            check("paintbooth_drawer_hide_pauses_and_resumes", laterRapidFrame >= 0 && ReadFrames(drawerHidden) >= laterRapidFrame
                && ReadFrames(drawerHidden) - laterRapidFrame <= 12 && drawerShown > ReadFrames(drawerHidden) + 3);
        }
        Navigate("dashboard");
        check("no_other_crash_in_the_smoke_run", (await File.ReadAllTextAsync(crashLog)).Split("=== ").Length == 2);
    }
}
