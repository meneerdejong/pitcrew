using Avalonia;
using Avalonia.Media;

namespace PitCrewSharp.LinuxApp;

internal static class Program
{
    public static string[] Arguments { get; private set; } = [];
    internal static string? SmokeRoot { get; private set; }
#if DEBUG
    public static string? HudDemoRoot { get; private set; }
#endif

    [STAThread]
    public static int Main(string[] args)
    {
        Arguments = args;
        if (!SmokeIsolation.Prepare(args, out var smokeRoot, out var error))
        { Console.Error.WriteLine(error); return 2; }
        SmokeRoot = smokeRoot;
#if DEBUG
        if (args.Contains("--hud-demo") && Option("--smoke-test") == null)
        {
            HudDemoRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "pitcrew-hud-demo", Guid.NewGuid().ToString("N"));
            // AppLog resolves its static folder lazily: set this before installing crash handlers.
            Environment.SetEnvironmentVariable("PITCREW_LOG_DIR", Path.Combine(HudDemoRoot, "logs"));
        }
        if (HudDemoRoot == null && SmokeRoot == null)
#else
        if (SmokeRoot == null)
#endif
            PitCrewSharp.Services.Desktop.LinuxFolders.EnsureAppData();
        MainWindow.InstallCrashHandling();
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp()
    {
        var builder = AppBuilder.Configure<DesktopApplication>().UsePlatformDetect().LogToTrace()
            .With(new FontManagerOptions { DefaultFamilyName = "avares://PitCrew.Linux/Assets/Fonts/Selawik#Selawik" });
        if (!OperatingSystem.IsLinux()) return builder;
        builder.With(new WaylandPlatformOptions { AppId = "pitcrew" }).AfterSetup(_ => WaylandWindowOpenGate.Install());
        var backend = (Option("--display-backend") ?? Environment.GetEnvironmentVariable("PITCREW_DISPLAY_BACKEND") ?? "auto").ToLowerInvariant();
        if (backend is not ("auto" or "x11" or "wayland")) backend = "auto";
        return backend switch
        {
            "wayland" => builder.UseWayland(),
            "x11" => builder,
            // X11 (Xwayland on a Wayland desktop) first since 8 November 2026: it can type in a game's chat under Proton and keeps the
            // HUD where it was put. Wayland only without an X server, or when asked for.
            "auto" when string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY"))
                && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"))
                => builder.UseWaylandWithFallback(),
            "auto" => builder,
            _ => throw new ArgumentException("--display-backend must be auto, x11 or wayland.")
        };
    }

    public static string? Option(string option)
    {
        var index = Array.IndexOf(Arguments, option);
        return index >= 0 && index + 1 < Arguments.Length ? Arguments[index + 1] : null;
    }
}
