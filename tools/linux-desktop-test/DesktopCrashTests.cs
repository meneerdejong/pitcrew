using System.Diagnostics;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Desktop;

/// <summary>A fatal fault ends the process, so it is proven in a child process that really dies.</summary>
internal static class DesktopCrashTests
{
    private const string Secret = "abcdef0123456789abcdef";

    public static int Child(string folder, string kind)
    {
        DesktopCrashLog.InstallProcessHandlers(folder);
        if (kind == "fatal")
        {
            var thread = new Thread(() => throw new InvalidOperationException($"fatal child token={Secret}", new IOException("inner cause")));
            thread.Start(); thread.Join();
            return 0;
        }
        void Unobserved(Exception error) { _ = Task.Run(() => throw error); }
        Unobserved(kind == "socket" ? new System.Net.Sockets.SocketException(104) : new InvalidOperationException("background child"));
        Thread.Sleep(300);
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        return 0;
    }

    private static int Spawn(string folder, string kind)
    {
        var start = new ProcessStartInfo("dotnet") { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false };
        start.ArgumentList.Add(Environment.GetCommandLineArgs()[0]); start.ArgumentList.Add("--crash-child"); start.ArgumentList.Add(folder); start.ArgumentList.Add(kind);
        start.Environment["DOTNET_DbgEnableMiniDump"] = "0";
        using var process = Process.Start(start)!;
        process.StandardOutput.ReadToEndAsync(); process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(30000)) { process.Kill(); return -1; }
        return process.ExitCode;
    }

    public static void Run(string fixture, Action<string, bool, string?> check)
    {
        var fatal = Path.Combine(fixture, "crash-fatal");
        var exit = Spawn(fatal, "fatal");
        var log = File.Exists(Path.Combine(fatal, "crash.log")) ? File.ReadAllText(Path.Combine(fatal, "crash.log")) : "";
        check("A fatal fault still ends the process", exit != 0 && exit != -1, $"exit {exit}");
        check("A fatal fault reaches crash.log with its cause", log.Contains("[Fatal Exception]") && log.Contains("fatal child") && log.Contains("inner cause"), log);
        check("crash.log keeps no secret", !log.Contains(Secret), null);
        var saved = PendingCrash.Load(fatal);
        check("The next start can offer the fatal fault, with its root cause", saved is { Origin: "Fatal Exception", Message: "inner cause" }, saved?.Message);

        var background = Path.Combine(fixture, "crash-background");
        Spawn(background, "background");
        check("A lost background fault is logged", File.Exists(Path.Combine(background, "crash.log")) && File.ReadAllText(Path.Combine(background, "crash.log")).Contains("background child"), null);
        check("A lost background fault does not ask for a report at the next start", PendingCrash.Load(background) == null, null);

        var socket = Path.Combine(fixture, "crash-socket");
        var quiet = Spawn(socket, "socket");
        check("A socket closing at disconnect is expected and stays out of crash.log", quiet == 0 && !File.Exists(Path.Combine(socket, "crash.log")), $"exit {quiet}");

        check("A desktop bus that goes away is no crash", DesktopCrashLog.IsExpected(new AggregateException(new IOException("Connection closed by peer"))), null);
        check("Another IO failure still counts", !DesktopCrashLog.IsExpected(new AggregateException(new IOException("disk full"))), null);
        check("A Linux home path loses its user name", LogRedactor.Redact("open /home/jantje/.local/share/PitCrew/x.db failed", "someoneelse", "somehost") == "open /home/<user>/.local/share/PitCrew/x.db failed", null);
        check("A short Linux user name goes too", LogRedactor.Redact("/home/jo/x", "someoneelse", "somehost") == "/home/<user>/x", null);
        check("Other Linux paths stay readable", LogRedactor.Redact("/usr/lib/x86_64-linux-gnu/libSDL2.so", "someoneelse", "somehost") == "/usr/lib/x86_64-linux-gnu/libSDL2.so", null);
    }
}
