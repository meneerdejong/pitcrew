using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using PitCrewSharp.Core.Championship;
using PitCrewSharp.Services.Desktop;
using PitCrewSharp.Services.Integrations.AssettoCorsa;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private string? _acAiGameFixture;
    private Func<string, string?>? _acAiSaveFixture;
    private Action? _acAiRefresh;
    private DispatcherTimer? _serverAiTimer;

    private void StartServerAiSync()
    {
        void Sync() => _ = Guarded(token => _host.SyncServerAiAsync(token));
        Sync();
        _profileRefresh.Add(Sync);
        _serverAiTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(30) };
        _serverAiTimer.Tick += (_, _) => Sync();
        _serverAiTimer.Start();
    }

    private Control AcAiPanel()
    {
        var cars = new ComboBox { Name = "ac_ai_car", FontSize = 11, MinWidth = 220 };
        var hint = new TextBlock { Name = "ac_ai_hint", FontSize = 10, Foreground = Brush.Parse("#a0ffffff"), TextWrapping = TextWrapping.Wrap };
        var loading = false;
        string? Game() => _acAiGameFixture ?? AssettoCorsaIntegration.FindGameFolder();
        IReadOnlyList<AssettoCorsaGridCar> Installed() => Game() is { } game ? AssettoCorsaGrid.ReadCars(game) : [];
        Button export = null!;
        void Refresh()
        {
            loading = true;
            try
            {
                var installed = Installed();
                var chosen = DesktopAcAiGrid.LoadChoice(_host.DataRoot);
                cars.ItemsSource = installed;
                cars.SelectedItem = installed.FirstOrDefault(c => c.Id == chosen) ?? installed.FirstOrDefault();
                export.IsEnabled = installed.Count > 0;
                hint.Text = L.Get(installed.Count > 0 ? "ui.ac_ai.hint" : "ui.ac_ai.no_cars");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                export.IsEnabled = false; hint.Text = L.Get("ui.ac_ai.failed", ex.Message);
            }
            finally { loading = false; }
        }
        cars.SelectionChanged += (_, _) =>
        {
            if (loading || cars.SelectedItem is not AssettoCorsaGridCar car) return;
            try { DesktopAcAiGrid.SaveChoice(_host.DataRoot, car.Id); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { hint.Text = L.Get("ui.ac_ai.failed", ex.Message); }
        };
        export = AsyncButton("ui.ac_ai.export", async token =>
        {
            if (cars.SelectedItem is not AssettoCorsaGridCar selected) return;
            try
            {
                // Read again: a removed car or skin must never leave an unusable grid.
                if (Installed().FirstOrDefault(c => c.Id == selected.Id) is not { } car) { Refresh(); return; }
                DesktopChampionshipController? controller = null;
                if (!_host.UseProfile(token, h => controller = h.Championship)) return;
                var (drivers, language) = controller!.ExportField((int)(_champCount.Value ?? 20), (int)(_champLevel.Value ?? 5), L.Lang);
                var name = DesktopAcAiGrid.PresetName(language, car.Id);
                var directory = DesktopAcAiGrid.PresetDirectory();
                string? path;
                if (_acAiSaveFixture != null) path = _acAiSaveFixture(name);
                else
                {
                    Directory.CreateDirectory(directory);
                    var filter = L.Get("ui.ac_ai.filter").Split('|');
                    var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
                    {
                        Title = L.Get("ui.ac_ai.export"), SuggestedFileName = name, DefaultExtension = "cmpreset", ShowOverwritePrompt = true,
                        SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(directory),
                        FileTypeChoices = [new FilePickerFileType(filter[0]) { Patterns = [filter.Length > 1 ? filter[1] : "*.cmpreset"] }]
                    });
                    path = file?.TryGetLocalPath();
                }
                if (path == null || !Current(token)) return;
                AssettoCorsaGrid.Export(drivers, car, path);
                hint.Text = L.Get("ui.ac_ai.exported", drivers.Count, Path.GetFileNameWithoutExtension(path), path);
                // These are the same people in the Paddock, also when no AMS2 season exists.
                await _host.PushRosterAsync(language);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException) { hint.Text = L.Get("ui.ac_ai.failed", ex.Message); }
        });
        export.Name = "ac_ai_export";
        _acAiRefresh = Refresh;
        _translations.Add(Refresh);
        _profileRefresh.Add(Refresh);
        Refresh();
        return Section("ui.ac_ai.title", Row(cars, export), hint);
    }
}
