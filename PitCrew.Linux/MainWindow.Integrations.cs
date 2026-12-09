using Avalonia.Controls;
using Avalonia.Platform.Storage;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private CancellationToken? _readerRefreshPending;
    private void RefreshReadersWhenIdle()
    {
        if (_readerRefreshPending is not { } token) return;
        if (!Current(token)) { _readerRefreshPending = null; return; }
        _host.UseProfile(token, h =>
        {
            if (h.IsRecording) return;
            _readerRefreshPending = null; TryAction(h.RefreshReaders);
        });
    }
    private Control IntegrationControls()
    {
        var panel = Stack(); var statuses = new Dictionary<string, TextBlock>();
        foreach (var code in new[] { "BNG", "AC", "DR2", "RBR" })
        {
            var status = new TextBlock { TextWrapping = Avalonia.Media.TextWrapping.Wrap }; statuses[code] = status;
            var key = code switch { "BNG" => "ui.beamng.install_button", "AC" => "ui.ac.install_button", "DR2" => "ui.rally.enable_dr2", _ => "ui.rally.enable_rbr" };
            async Task Install(CancellationToken token, string? folder = null)
            {
                if (_host.OfflineMode) return;
                if (_host.IsRecording) { SetStatus(L.Get("ui.account.finish_recording")); return; }
                if (!_host.UseProfile(token, h =>
                {
                    var saved = h.Settings.GameFolders.GetValueOrDefault(code);
                    if (folder == null && saved != null && Directory.Exists(saved)) folder = saved;
                })) return;
                var result = await Task.Run(() => _integrations.Install(code, folder), token);
                if (!Current(token)) return;
                if (result.Success)
                {
                    if (folder != null) UpdatePreferences(s => s.GameFolders[code] = folder);
                    _readerRefreshPending = token; RefreshReadersWhenIdle();
                }
                SetStatus(result.Message); await Refresh(token);
            }
            var automatic = AsyncButton(key, token => Install(token)); automatic.Name = "integration_" + code;
            var controls = Row(automatic);
            if (code != "AC") controls.Children.Add(AsyncButton("ui.linux.choose_folder", async token =>
            {
                var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = L.Get(key), AllowMultiple = false });
                if (!Current(token) || folders.Count == 0 || folders[0].TryGetLocalPath() is not { } folder) return;
                await Install(token, folder);
            }));
            panel.Children.Add(Section(key, status, controls));
        }
        async Task Refresh(CancellationToken token)
        {
            if (_host.OfflineMode) return;
            var states = await Task.Run(_integrations.GetStates, token);
            if (!Current(token)) return;
            foreach (var state in states) statuses[state.Code].Text = state.Message + (state.Path == null ? "" : "\n" + state.Path);
        }
        panel.Children.Insert(0, AsyncButton("x.refresh", Refresh));
        _profileRefresh.Add(() => { if (!_host.OfflineMode) _ = Guarded(Refresh); });
        _translations.Add(() => { if (!_host.OfflineMode) _ = Guarded(Refresh); });
        return panel;
    }
}
