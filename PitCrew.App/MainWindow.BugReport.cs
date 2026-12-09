using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.App;

/// <summary>
/// Bugmeldingen: de knop in de instellingen, de vraag na een crash, en de diagnose die
/// meegaat. Het venster zelf en het opbouwen van het bericht staan in BugReportWindow en
/// BugReportBuilder (PitCrew.Services), zodat dit bestand alleen weet wat MainWindow weet.
/// </summary>
public partial class MainWindow
{
    private bool _bugReportOpen;

    private void LocalizeBugReportUi()
    {
        ReportBugButton.Content = L.Get("bug.button");
        ReportBugButton.ToolTip = L.Get("bug.button_tooltip");
    }

    private void ReportBug_Click(object sender, RoutedEventArgs e)
    {
        LogAction("ReportBug", "opened");
        OpenBugReport(null);
    }

    /// <summary>
    /// Opent het meldvenster. Met <paramref name="crash"/> is het een crashmelding voor de
    /// fout van vorige keer; zonder is het een gewone melding, met een schermafbeelding van
    /// het venster zoals het er nu uitziet (die de gebruiker zelf nog moet aanvinken).
    /// </summary>
    private void OpenBugReport(CrashInfo? crash)
    {
        if (_bugReportOpen) return;
        _bugReportOpen = true;
        try
        {
            var seed = new BugReportInput
            {
                Kind = crash != null ? BugReportKinds.Crash : BugReportKinds.Bug,
                Crash = crash,
                Title = crash != null ? BugReportBuilder.CrashTitle(crash) : "",
                // Bij een crash van vorige keer zegt het venster van nu niets over toen.
                Screenshot = crash == null ? CaptureWindowJpeg() : null,
                Context = BuildBugReportContext(),
            };

            var window = new BugReportWindow(_apiClient, seed, _pitcrewFolder) { Owner = this };
            window.ShowDialog();
            LogAction("ReportBug", window.Completed ? $"done ref={window.Reference}" : "closed without sending");
        }
        finally
        {
            _bugReportOpen = false;
        }
    }

    /// <summary>
    /// Momentopname van wat de app weet. Geen wachtwoorden, geen tokens, geen API-sleutels: van
    /// de AI-instelling gaat alleen de provider en het model mee. Paden worden bij het bouwen
    /// van het bericht nog opgeschoond (BugReportBuilder.Build).
    /// </summary>
    private Dictionary<string, object?> BuildBugReportContext()
    {
        var diagnostics = BuildDiagnostics();
        var version = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
        var dpi = VisualTreeHelper.GetDpi(this);

        long? uptimeMinutes = null;
        try { uptimeMinutes = (long)(DateTime.Now - Process.GetCurrentProcess().StartTime).TotalMinutes; }
        catch { /* geen toegang tot de procesinfo: dan laten we het weg */ }

        return new Dictionary<string, object?>
        {
            ["app_version"] = version != null ? $"{version.Major}.{version.Minor}.{version.Build}" : "?",
            ["os"] = $"{RuntimeInformation.OSDescription} {RuntimeInformation.OSArchitecture}",
            ["dotnet"] = RuntimeInformation.FrameworkDescription,
            ["ui_language"] = L.Lang,
            ["coaching_language"] = _responseManager.CurrentLanguage,
            ["uptime_minutes"] = uptimeMinutes,
            ["screen"] = new Dictionary<string, object?>
            {
                ["width"] = (int)SystemParameters.PrimaryScreenWidth,
                ["height"] = (int)SystemParameters.PrimaryScreenHeight,
                ["dpi_scale"] = Math.Round(dpi.DpiScaleX, 2),
            },
            ["game"] = _currentGameType,
            ["game_connected"] = _memoryReader.IsConnected,
            ["track"] = _currentTrackName,
            ["track_variation"] = _currentTrackVariation,
            ["car"] = _currentCarName,
            ["session"] = new Dictionary<string, object?>
            {
                ["local_id"] = diagnostics.CurrentSessionId,
                ["records"] = diagnostics.LocalRecordCount,
            },
            ["logged_in"] = _apiClient.IsLoggedIn,
            ["server"] = _apiClient.BaseUrl,
            ["ai"] = new Dictionary<string, object?>
            {
                ["provider"] = _aiChatService.Provider,
                ["model"] = _aiChatService.IsConfigured ? _aiChatService.Model : null,
            },
            ["tts"] = new Dictionary<string, object?>
            {
                ["piper_available"] = diagnostics.TtsAvailable,
                ["speaking"] = diagnostics.TtsSpeaking,
            },
            ["database"] = new Dictionary<string, object?>
            {
                ["initialized"] = diagnostics.DbInitialized,
                ["path"] = diagnostics.DbPath,
                ["size_mb"] = diagnostics.DbSizeBytes / (1024 * 1024),
                ["total_records"] = diagnostics.DbTotalRecords,
                ["last_error"] = diagnostics.LastError,
            },
            ["vr_active"] = _vrDetection?.IsVrActive ?? false,
            ["last_coach_message"] = diagnostics.LastCoachMessage,
            ["debug_recording"] = new Dictionary<string, object?>
            {
                ["active"] = _debugRecorder.IsRecording,
                // Als de opname naar de server gaat, vindt de ontwikkelaar de frames hiermee terug in debug_logs.
                ["session_key"] = _debugRecorder.IsRecording ? _debugRecorder.SessionKey : null,
            },
        };
    }

    /// <summary>
    /// Het PitCrew-venster als JPEG (max. 1280 breed), of null als dat niet lukt. Het venster is
    /// doorzichtig; zonder achtergrond eronder wordt de JPEG zwart op zwart.
    /// </summary>
    private byte[]? CaptureWindowJpeg()
    {
        try
        {
            if (WindowState == WindowState.Minimized || ActualWidth < 10 || ActualHeight < 10) return null;

            var dpi = VisualTreeHelper.GetDpi(this);
            var width = (int)Math.Ceiling(ActualWidth * dpi.DpiScaleX);
            var height = (int)Math.Ceiling(ActualHeight * dpi.DpiScaleY);
            var target = new RenderTargetBitmap(width, height, 96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);

            var background = new DrawingVisual();
            using (var context = background.RenderOpen())
                context.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x10, 0x10, 0x14)), null, new Rect(0, 0, ActualWidth, ActualHeight));
            target.Render(background);
            target.Render(this);

            BitmapSource source = target;
            if (width > 1280)
                source = new TransformedBitmap(target, new ScaleTransform(1280.0 / width, 1280.0 / width));

            var encoder = new JpegBitmapEncoder { QualityLevel = 75 };
            encoder.Frames.Add(BitmapFrame.Create(source));
            using var stream = new MemoryStream();
            encoder.Save(stream);
            return stream.Length <= BugReportBuilder.MaxScreenshotBytes ? stream.ToArray() : null;
        }
        catch (Exception ex)
        {
            LogAction("ReportBug", $"screenshot failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Na een crash van de vorige keer: vragen of dat gemeld mag worden. Het bestand gaat weg
    /// wat het antwoord ook is; crash.log houdt de details, en elke start opnieuw vragen is
    /// zeuren.
    /// </summary>
    private void PromptPendingCrash()
    {
        try
        {
            var crash = PendingCrash.Load(_pitcrewFolder);
            if (crash == null) return;
            PendingCrash.Clear(_pitcrewFolder);

            var message = crash.Message.Length > 200 ? crash.Message[..200] + "..." : crash.Message;
            var summary = $"{crash.Type}\n{message}\n({crash.At})";
            var answer = MessageBox.Show(this, L.Get("bug.crash_prompt", summary), L.Get("bug.window_title"),
                MessageBoxButton.YesNo, MessageBoxImage.Question);
            LogAction("CrashPrompt", $"{crash.Type} -> {answer}");
            if (answer == MessageBoxResult.Yes) OpenBugReport(crash);
        }
        catch (Exception ex)
        {
            LogAction("CrashPromptError", ex.Message);
        }
    }
}
