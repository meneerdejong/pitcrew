using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services.Integrations.AssettoCorsa;
using PitCrewSharp.Services.Integrations.BeamNG;
using PitCrewSharp.Services.Integrations.Rally;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services.Desktop;

public sealed partial class LinuxDesktopHost
{
    private static readonly TimeSpan LinkCheckEvery = TimeSpan.FromSeconds(30);
    private DateTime _nextLinkCheck;
    private GameLinkAutoUpdate[]? _linkUpdates;

    private static (bool, string) Installed(bool success, IReadOnlyList<string> paths, string? error) => (success, success ? string.Join(", ", paths) : error ?? "");

    // Called with _state held from the read loop; a test host never reaches for real game folders.
    private void CheckGameLinks()
    {
        if (OfflineMode || DateTime.UtcNow < _nextLinkCheck || IsRecording) return;
        _nextLinkCheck = DateTime.UtcNow + LinkCheckEvery;
        _linkUpdates ??= [
            new("BeamNG", () => BeamNGIntegration.GetState() == BeamNGIntegration.InstallState.Outdated, BeamNGUdpReader.IsGameProcessRunning,
                () => { var r = BeamNGIntegration.Install(); return Installed(r.Success, r.Paths, r.Error); }, "ui.beamng.auto_updated", Log),
            new("Ac", () => AssettoCorsaIntegration.GetState() == AssettoCorsaIntegration.InstallState.Outdated, () => ProcessCheck.AnyRunning(["acs", "acs_x86"]),
                () => { var r = AssettoCorsaIntegration.Install(); return Installed(r.Success, r.Paths, r.Error); }, "ui.ac.auto_updated", Log),
        ];
        var updates = _linkUpdates;
        QueueWork(() =>
        {
            foreach (var update in updates)
                if (update.Check() is { } done) { lock (_state) AddMessage("PitCrew", L.Get(done)); Notify(); }
            return Task.CompletedTask;
        });
    }

    private void ApplyGameFolders()
    {
        Settings.GameFolders ??= new(StringComparer.Ordinal);
        BeamNGIntegration.SelectedUserFolder = Settings.GameFolders.GetValueOrDefault("BNG");
        var dr2 = Settings.GameFolders.GetValueOrDefault("DR2");
        RallyTelemetrySetup.SelectedDr2ConfigPath = dr2 == null ? null : Path.Combine(dr2, "hardware_settings_config.xml");
        RallyTelemetrySetup.SelectedRbrFolder = Settings.GameFolders.GetValueOrDefault("RBR");
    }

    /// <summary>After an explicit integration change, reconnect readers on the configured UDP ports. Never interrupts a drive.</summary>
    public void RefreshReaders()
    {
        lock (_state)
        {
            if (IsRecording) throw new InvalidOperationException(L.Get("ui.account.finish_recording"));
            ApplyGameFolders();
            if (!_started) return;
            SwitchReader(null);
            foreach (var reader in _readers.Values) reader.Dispose();
            _readers.Clear(); BuildReaders(); _selectedGame = null; _lastDetection = default;
        }
        Notify();
    }
}
