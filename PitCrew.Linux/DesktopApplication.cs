using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Controls.Primitives;
using PitCrewSharp.Services.Desktop;

namespace PitCrewSharp.LinuxApp;

public sealed class DesktopApplication : Application
{
    public override void Initialize()
    {
        RequestedThemeVariant = ThemeVariant.Dark;
        // The SteamVR dashboard captures this surface; dropdowns must stay in the same visual tree.
        Styles.Add(new Style(selector => selector.OfType<Popup>())
        { Setters = { new Setter(Popup.ShouldUseOverlayLayerProperty, true) } });
        var theme = new FluentTheme { DensityStyle = DensityStyle.Compact };
        theme.Palettes[ThemeVariant.Dark] = new ColorPaletteResources { Accent = Avalonia.Media.Color.Parse("#e63946") };
        Styles.Add(theme);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var smoke = Program.Option("--smoke-test");
#if DEBUG
            // A demo has its own disposable profile and never starts the game readers.
            var demoRoot = Program.HudDemoRoot;
            if (demoRoot != null) desktop.Exit += (_, _) =>
            {
                try { if (Directory.Exists(demoRoot)) Directory.Delete(demoRoot, recursive: true); }
                catch (IOException) { } catch (UnauthorizedAccessException) { }
            };
#else
            string? demoRoot = null;
#endif
            var dataRoot = smoke != null
                ? System.IO.Path.Combine(Program.SmokeRoot ?? throw new InvalidOperationException("Smoke isolation was not prepared."), "profile")
                : demoRoot ?? Program.Option("--data-root");
            desktop.MainWindow = new MainWindow(new LinuxDesktopHost(dataRoot, offline: smoke != null || demoRoot != null));
        }
        base.OnFrameworkInitializationCompleted();
    }
}
