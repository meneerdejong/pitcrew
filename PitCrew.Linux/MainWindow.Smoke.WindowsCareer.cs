using Avalonia.Interactivity;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Desktop;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private void SmokeWindowsCareer(Action<string, bool> check)
    {
        var folder = Path.Combine(_host.DataRoot, "windows-career-fixture");
        Directory.CreateDirectory(folder);
        using var store = new LocalTelemetryStore(); store.Initialize(folder);
        var career = new DesktopChampionshipController(store, folder);
        var card = new WindowsCareerCard(_ => { }, () => career.StartCareer("en", "Driver"), career.StopCareer);
        card.Update(career.Snapshot);
        check("windows_career_card_starts_with_action", card.Start.IsEnabled && !card.Stop.IsVisible);
        card.Start.RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        card.Update(career.Snapshot);
        check("windows_career_card_starts_real_career", career.Snapshot.Career is { Active: true, Season: 1 }
            && !card.Start.IsEnabled && card.Stop.IsVisible);
        card.Stop.RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        card.Update(career.Snapshot);
        var restored = new DesktopChampionshipController(store, folder).Snapshot;
        check("windows_career_card_stop_persists", restored.Career is { Active: false } && !card.Stop.IsVisible && card.Start.IsEnabled);
    }
}
