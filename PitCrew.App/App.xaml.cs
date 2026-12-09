using System.IO;
using System.Windows;
using System.Windows.Threading;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.App;

public partial class App : Application
{
    private static readonly string StartupLogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PitCrew", "startup.log");

    /// <summary>
    /// Write a timestamped breadcrumb to startup.log for diagnosing hangs/crashes.
    /// </summary>
    public static void StartupLog(string step)
    {
        try
        {
            var dir = Path.GetDirectoryName(StartupLogPath)!;
            Directory.CreateDirectory(dir);
            File.AppendAllText(StartupLogPath,
                $"[{DateTime.Now:HH:mm:ss.fff}] {PitCrewSharp.Services.LogRedactor.RedactSecrets(step)}\n");
        }
        catch { }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        // Wipe old startup log and begin fresh
        try
        {
            var dir = Path.GetDirectoryName(StartupLogPath)!;
            Directory.CreateDirectory(dir);
            File.WriteAllText(StartupLogPath,
                $"=== PitCrew Startup {DateTime.Now:yyyy-MM-dd HH:mm:ss} ===\n");
        }
        catch { }

        StartupLog("App.OnStartup BEGIN");

        base.OnStartup(e);

        // Catch unhandled exceptions and show them instead of silently crashing
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        StartupLog("App.OnStartup END — exception handlers registered");
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        StartupLog($"DISPATCHER EXCEPTION: {e.Exception.GetType().Name}: {e.Exception.Message}");
        LogAndShowError("UI Thread Exception", e.Exception);
        e.Handled = true;
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
        {
            StartupLog($"DOMAIN EXCEPTION: {ex.GetType().Name}: {ex.Message}");
            LogAndShowError("Fatal Exception", ex);
        }
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        // SocketExceptions during disconnect are expected and harmless — observe silently
        var inner = e.Exception?.InnerException;
        if (inner is System.Net.Sockets.SocketException)
        {
            e.SetObserved();
            return;
        }
        // A WebSocket attempt of the chat/voice connection that failed: SignalingService already logged it and went on over
        // polling, but SocketIOClient leaves its background connect task unobserved. It filled crash.log (43 of the 45
        // background-task entries by 15 Oct 2026, whenever the proxy dropped the WebSocket upgrade) and hid the real faults.
        if (e.Exception?.InnerExceptions.All(x => x.GetType().FullName == "SocketIOClient.Transport.TransportException") == true)
        {
            StartupLog($"Socket.IO connect attempt failed (handled): {inner?.Message}");
            e.SetObserved();
            return;
        }

        StartupLog($"TASK EXCEPTION: {e.Exception?.GetType().Name}: {e.Exception?.Message}");
        // Achtergrondtaken gooien vaker iets weg dan er echt misgaat; daar vragen we niet
        // bij de volgende start om een melding.
        LogAndShowError("Background Task Exception", e.Exception!, offerReport: false);
        e.SetObserved();
    }

    private static void LogAndShowError(string context, Exception ex, bool offerReport = true)
    {
        // Unwrap TargetInvocationException to get the real cause
        var rootEx = ex;
        while (rootEx.InnerException != null)
            rootEx = rootEx.InnerException;

        var message = $"[{context}]\n{ex.GetType().Name}: {ex.Message}\n\n{ex.StackTrace}";

        // Append all inner exceptions
        var inner = ex.InnerException;
        int depth = 1;
        while (inner != null)
        {
            message += $"\n\n--- Inner Exception {depth} ---\n{inner.GetType().Name}: {inner.Message}\n{inner.StackTrace}";
            inner = inner.InnerException;
            depth++;
        }

        // Write to crash log
        try
        {
            var logDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PitCrew");
            Directory.CreateDirectory(logDir);
            var logPath = Path.Combine(logDir, "crash.log");
            File.AppendAllText(logPath, $"\n\n=== {DateTime.Now:yyyy-MM-dd HH:mm:ss} ===\n{PitCrewSharp.Services.LogRedactor.RedactSecrets(message)}");

            // Versturen kan hier niet (bij een fatale fout is het proces weg voordat een verzoek klaar
            // is); de app vraagt bij de volgende start of de fout gemeld mag worden.
            if (offerReport) PendingCrash.Save(logDir, ex, context);
        }
        catch { /* ignore log failures */ }

        // Show dialog with root cause — use Topmost so it's visible above the HUD
        try
        {
            var errorWindow = new Window
            {
                Width = 0, Height = 0, WindowStyle = WindowStyle.None,
                ShowInTaskbar = false, Topmost = true, ShowActivated = false
            };
            errorWindow.Show();
            MessageBox.Show(errorWindow,
                L.Get("ui.crash.message", rootEx.GetType().Name, rootEx.Message),
                L.Get("ui.crash.title", context),
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            errorWindow.Close();
        }
        catch { }
    }
}
