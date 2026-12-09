// Opens and closes windows far faster than any user does, on a real Wayland compositor, to make a teardown race show up in one run.
// Usage: LinuxWaylandWindowStress <cycles> [owned|free|mixed]
using Avalonia;
using Avalonia.Controls;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;

internal sealed class StressApp : Application
{
    public override void Initialize() => Styles.Add(new FluentTheme());

    public override void OnFrameworkInitializationCompleted()
    {
        var main = new Window { Title = "stress", Width = 500, Height = 400, Content = new TextBlock { Text = "main" } };
        ((Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)ApplicationLifetime!).MainWindow = main;
        main.Opened += (_, _) => _ = Dispatcher.UIThread.InvokeAsync(() => Stress.Run(main));
        base.OnFrameworkInitializationCompleted();
    }
}

internal static class Stress
{
    internal static int Cycles = 300;
    internal static string Mode = "mixed";
    internal static volatile int Current;
    internal static readonly bool Keep = Environment.GetEnvironmentVariable("STRESS_KEEP") == "1";
    internal static readonly int Pause = int.TryParse(Environment.GetEnvironmentVariable("STRESS_PAUSE"), out var pause) ? pause : -1;
    static readonly int[] Delays = [0, 0, 1, 2, 3, 5, 8, 12, 20, 40, 80];

    internal static async Task Run(Window main)
    {
        await Task.Delay(300);
        var kept = new List<Window>();
        for (int i = 0; i < Cycles; i++)
        {
            Current = i;
            var window = new Window { Title = $"w{i}", Width = 300 + i % 50, Height = 200, Content = new TextBlock { Text = $"window {i}" } };
            bool owned = Mode == "owned" || (Mode == "mixed" && i % 2 == 0);
            if (owned) window.Show(main); else window.Show();
            await Task.Delay(Pause >= 0 ? Pause : Delays[i % Delays.Length]);
            if (Keep) kept.Add(window); else window.Close();
            if (i % 50 == 0) Console.WriteLine($"cycle {i}");
        }
        await Task.Delay(300);
        Console.WriteLine($"gate matched {PitCrewSharp.LinuxApp.WaylandWindowOpenGate.Matched}, timed out {PitCrewSharp.LinuxApp.WaylandWindowOpenGate.TimedOut}");
        Console.WriteLine($"DONE {Cycles}");
        main.Close();
    }
}

internal static class Program
{
    public static int Main(string[] args)
    {
        // The rethrown exception loses its origin; this names the exact IL offset of the first throw.
        AppDomain.CurrentDomain.FirstChanceException += (_, e) =>
        {
            if (e.Exception is not NullReferenceException) return;
            foreach (var frame in new System.Diagnostics.StackTrace(e.Exception).GetFrames().Take(3))
                Console.WriteLine($"first-chance {frame.GetMethod()?.DeclaringType?.Name}.{frame.GetMethod()?.Name} IL {frame.GetILOffset():x}");
            Console.WriteLine($"at cycle {Stress.Current}");
        };
        if (args.Length > 0) Stress.Cycles = int.Parse(args[0]);
        if (args.Length > 1) Stress.Mode = args[1];
        return AppBuilder.Configure<StressApp>().UsePlatformDetect().UseWayland().With(new WaylandPlatformOptions { AppId = "pitcrew-stress" })
            .AfterSetup(_ => { if (Environment.GetEnvironmentVariable("STRESS_GATE") != "0") Console.WriteLine($"gate installed: {PitCrewSharp.LinuxApp.WaylandWindowOpenGate.Install()}"); })
            .StartWithClassicDesktopLifetime(args);
    }
}
