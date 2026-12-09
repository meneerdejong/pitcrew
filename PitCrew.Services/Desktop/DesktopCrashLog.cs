namespace PitCrewSharp.Services.Desktop;

/// <summary>
/// What Windows' App.xaml.cs does with an unhandled exception, without its window: crash.log in the app's log folder, and
/// last_crash.json so the next start can offer to report it (a fatal exception ends the process before a request could finish).
/// </summary>
public static class DesktopCrashLog
{
    private static Exception? _lastRecorded;

    /// <summary>Faults that are expected, already logged elsewhere, and would only hide the real ones in crash.log.</summary>
    public static bool IsExpected(AggregateException? error)
    {
        if (error?.InnerException is System.Net.Sockets.SocketException) return true;
        // The desktop bus going away (a session ending, a portal restarting) is not PitCrew failing, and nothing here depends on it.
        return error?.InnerExceptions.All(x => x.GetType().FullName == "SocketIOClient.Transport.TransportException"
            || x.GetType().Name == "DBusConnectionClosedException" || x is IOException { Message: "Connection closed by peer" }) == true;
    }

    public static Exception RootCause(Exception error)
    {
        while (error.InnerException != null) error = error.InnerException;
        return error;
    }

    /// <summary>Never throws: this runs in the middle of a failure.</summary>
    public static void Record(string folder, string context, Exception error, bool offerReport = true)
    {
        _lastRecorded = error;
        try
        {
            var message = $"[{context}]\n{error.GetType().Name}: {error.Message}\n\n{error.StackTrace}";
            var inner = error.InnerException;
            for (var depth = 1; inner != null; depth++, inner = inner.InnerException)
                message += $"\n\n--- Inner Exception {depth} ---\n{inner.GetType().Name}: {inner.Message}\n{inner.StackTrace}";
            Directory.CreateDirectory(folder);
            File.AppendAllText(Path.Combine(folder, "crash.log"), $"\n\n=== {DateTime.Now:yyyy-MM-dd HH:mm:ss} ===\n{LogRedactor.RedactSecrets(message)}\n");
            if (offerReport) PendingCrash.Save(folder, error, context);
        }
        catch (Exception) { /* A crash report must never become a crash itself. */ }
    }

    /// <summary>The handlers of the process and of background tasks; the UI thread's own handler belongs to the app.</summary>
    public static void InstallProcessHandlers(string folder, Action<string, Exception>? show = null)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is not Exception error) return;
            Record(folder, "Fatal Exception", error);
            show?.Invoke("Fatal Exception", error);
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            // A fault handled on the UI thread comes back here as its dispatcher task is collected: the same one, not a second.
            if (!IsExpected(e.Exception) && !e.Exception.InnerExceptions.All(x => ReferenceEquals(x, _lastRecorded)))
            {
                // Background tasks throw more than really goes wrong, so the next start does not ask about these.
                Record(folder, "Background Task Exception", e.Exception, offerReport: false);
                show?.Invoke("Background Task Exception", e.Exception);
            }
            e.SetObserved();
        };
    }
}
