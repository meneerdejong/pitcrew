using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using PitCrewSharp.Core.Championship;
using PitCrewSharp.Services.Integrations.AssettoCorsa;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.App;

public partial class MainWindow
{
    private bool _acAiInitializing;
    private string AcAiSettingsPath => Path.Combine(
        Path.GetDirectoryName(_credentialsPath) ?? _pitcrewFolder, "assetto-corsa-ai.json");

    private void InitAssettoCorsaAi()
    {
        _acAiInitializing = true;
        try
        {
            var folder = AssettoCorsaIntegration.FindGameFolder();
            var cars = folder == null ? Array.Empty<AssettoCorsaGridCar>() : AssettoCorsaGrid.ReadCars(folder);
            AcAiCarCombo.ItemsSource = cars;
            var selected = string.Empty;
            if (File.Exists(AcAiSettingsPath))
            {
                try { selected = JsonSerializer.Deserialize<string>(File.ReadAllText(AcAiSettingsPath)) ?? string.Empty; }
                catch (JsonException) { }
            }
            AcAiCarCombo.SelectedItem = cars.FirstOrDefault(c => c.Id == selected) ?? cars.FirstOrDefault();
            AcAiExportButton.IsEnabled = cars.Count > 0;
            AcAiHint.Text = L.Get(cars.Count > 0 ? "ui.ac_ai.hint" : "ui.ac_ai.no_cars");
        }
        catch (Exception ex)
        {
            AcAiExportButton.IsEnabled = false;
            AcAiHint.Text = L.Get("ui.ac_ai.failed", ex.Message);
            LogAction("AcAiInitError", ex.Message);
        }
        finally { _acAiInitializing = false; }
    }

    private void AcAiCar_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_acAiInitializing || AcAiCarCombo?.SelectedItem is not AssettoCorsaGridCar car) return;
        try { File.WriteAllText(AcAiSettingsPath, JsonSerializer.Serialize(car.Id)); }
        catch (Exception ex) { LogAction("AcAiSettingsError", ex.Message); }
    }

    private async void AcAiExport_Click(object sender, RoutedEventArgs e)
    {
        if (AcAiCarCombo.SelectedItem is not AssettoCorsaGridCar selected) return;
        try
        {
            // Re-read the installed content: a removed car or skin must never leave an unusable grid.
            var game = AssettoCorsaIntegration.FindGameFolder();
            var car = game == null ? null : AssettoCorsaGrid.ReadCars(game).FirstOrDefault(c => c.Id == selected.Id);
            if (car == null) { InitAssettoCorsaAi(); return; }

            var language = SeedData.LanguageOfCountry(_champEngine?.Drivers.FirstOrDefault()?.Country) ?? L.Lang;
            var drivers = _champEngine is { Drivers.Count: > 0 }
                ? _champEngine.BuildRaceExportSnapshot(RunningChampLevel)
                : ChampionshipEngine.GenerateField(language, ParseDriverCount(), ChampLevel, Random.Shared);
            var presetName = $"PitCrew-{language}-{car.Id}.cmpreset";
            var directory = AssettoCorsaGrid.DefaultPresetDirectory;
            Directory.CreateDirectory(directory);
            var dialog = new SaveFileDialog
            {
                Title = L.Get("ui.ac_ai.export"),
                Filter = L.Get("ui.ac_ai.filter"),
                DefaultExt = ".cmpreset",
                FileName = presetName,
                InitialDirectory = directory,
                AddExtension = true,
                OverwritePrompt = true,
            };
            if (dialog.ShowDialog(this) != true) return;
            AssettoCorsaGrid.Export(drivers, car, dialog.FileName);
            AcAiHint.Text = L.Get("ui.ac_ai.exported", drivers.Count, Path.GetFileNameWithoutExtension(dialog.FileName), dialog.FileName);
            LogAction("AcAiExport", $"{drivers.Count} drivers, {car.Id}, {dialog.FileName}");
            // These are the same people in the Paddock, including when no AMS2 season exists.
            await PushRosterAsync();
        }
        catch (Exception ex)
        {
            AcAiHint.Text = L.Get("ui.ac_ai.failed", ex.Message);
            LogAction("AcAiExportError", ex.Message);
        }
    }
}
