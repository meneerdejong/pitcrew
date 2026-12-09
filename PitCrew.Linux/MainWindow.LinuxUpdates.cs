using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using PitCrewSharp.Services.Desktop;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private Action? _startLinuxUpdateCheck;
    private readonly LinuxUpdatePublicationGate _linuxUpdatePublicationGate = new();
    // All scope registration/removal and close requests run on the UI thread.
    private readonly HashSet<LinuxUpdateCancellationScope> _linuxUpdateScopes = new();
#if DEBUG
    private Func<HttpMessageHandler>? _linuxUpdateTestTransport;
    private sealed record LinuxUpdateSmokeFakes(
        Func<CancellationToken, Task<LinuxUpdateResult>> Check,
        Func<CancellationToken, Task<string?>> ChooseFolder,
        Func<LinuxUpdateResult, string, IProgress<int>, CancellationToken, Task<string>> Download,
        Action CheckFinished,
        Action<int> ProgressDelivered);
    private LinuxUpdateSmokeFakes? _linuxUpdateSmokeFakes;
    private LinuxUpdateSmokeFakes? ActiveLinuxUpdateSmokeFakes =>
        _host.OfflineMode && Program.Option("--smoke-test") != null ? _linuxUpdateSmokeFakes : null;
#endif
    private Control LinuxUpdatesSection()
    {
        var current = LinuxUpdateCheck.CurrentVersion();
        var result = new LinuxUpdateResult(LinuxUpdateState.Unknown);
        bool checkedOnce = false;
        string? downloadMessage = null, savedPath = null;
        int? downloadPercent = null;
        var installed = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var status = new TextBlock { Name = "linux_update_status", TextWrapping = TextWrapping.Wrap };
        var downloadStatus = new TextBlock { Name = "linux_update_download_status", TextWrapping = TextWrapping.Wrap };
        var interaction = new LinuxUpdateInteraction();
        bool automaticStarted = false;
        Button? check = null, download = null;
        void Show()
        {
            installed.Text = L.Get("ui.linux.update_installed", current);
            status.Text = !checkedOnce ? "" : result.State switch
            {
                LinuxUpdateState.Available => L.Get("ui.linux.update_available", result.Latest ?? ""),
                LinuxUpdateState.Current => L.Get("ui.linux.update_current"),
                _ => L.Get("ui.linux.update_unknown")
            };
            if (download != null) download.IsVisible = checkedOnce && result.State == LinuxUpdateState.Available;
            if (check != null) check.IsEnabled = interaction.CanCheck;
            downloadStatus.Text = downloadMessage == null ? "" : downloadPercent.HasValue ? L.Get("ui.linux.update_progress", downloadPercent.Value)
                : savedPath == null ? L.Get(downloadMessage) : L.Get(downloadMessage, savedPath);
        }
        async Task Check(CancellationToken token, bool announce)
        {
            if (!_linuxUpdatePublicationGate.TryBegin(out var ticket) || !interaction.TryBeginCheck(out var generation)) return;
            var scope = new LinuxUpdateCancellationScope(token, _lifetime.Token);
            var updateToken = scope.Token;
            _linuxUpdateScopes.Add(scope);
#if DEBUG
            var fakes = ActiveLinuxUpdateSmokeFakes;
#endif
            Show();
            try
            {
                LinuxUpdateResult answer;
#if DEBUG
                if (fakes != null) answer = await fakes.Check(updateToken);
                else
#endif
                {
                    if (_host.OfflineMode) { checkedOnce = true; result = new(LinuxUpdateState.Unknown); Show(); return; }
                    using var client = new HttpClient(
#if DEBUG
                        _linuxUpdateTestTransport?.Invoke() ??
#endif
                        new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(10) };
                    answer = await LinuxUpdateCheck.CheckAsync(client, _host.Api.BaseUrl, current, updateToken);
                }
                if (!Current(token) || !_linuxUpdatePublicationGate.IsCurrent(ticket) || token != _profile || token != _host.ProfileToken || !interaction.CanApplyCheck(generation)) return;
                checkedOnce = true; result = answer; downloadMessage = savedPath = null; downloadPercent = null; Show();
                if (announce && answer.State == LinuxUpdateState.Available) SetStatus(L.Get("ui.linux.update_available", answer.Latest ?? ""));
            }
            finally
            {
                _linuxUpdateScopes.Remove(scope);
                interaction.EndCheck();
                try { await scope.DisposeAsync(); } catch (Exception error) { System.Diagnostics.Debug.WriteLine(error.GetType().Name); }
                if (!_closing) Show();
#if DEBUG
                fakes?.CheckFinished();
#endif
            }
        }
        // AsyncButton's generic finally re-enables its button even if a download started in the meantime.
        // This button derives its state solely from the combined check/download interaction instead.
        check = Button("ui.linux.update_check", () => _ = Guarded(token => Check(token, false)));
        check.Name = "linux_update_check";
        _startLinuxUpdateCheck = () =>
        {
            if (automaticStarted || _host.OfflineMode) return;
            automaticStarted = true;
            _ = Guarded(token => Check(token, true));
        };
        download = AsyncButton("ui.linux.update_download", async token =>
        {
            var selected = result;
            if (selected.State != LinuxUpdateState.Available) return;
            if (!_linuxUpdatePublicationGate.TryBegin(out var ticket) || !interaction.TryBeginDownload()) return;
            var scope = new LinuxUpdateCancellationScope(token, _lifetime.Token);
            var updateToken = scope.Token;
            _linuxUpdateScopes.Add(scope);
#if DEBUG
            var fakes = ActiveLinuxUpdateSmokeFakes;
#endif
            Show();
            try
            {
                string? folder;
#if DEBUG
                if (fakes != null) folder = await fakes.ChooseFolder(updateToken);
                else
#endif
                {
                    var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
                    { Title = L.Get("ui.linux.update_choose_folder"), AllowMultiple = false });
                    folder = !Current(token) || folders.Count == 0 ? null : folders[0].TryGetLocalPath();
                }
                if (!Current(token) || !_linuxUpdatePublicationGate.IsCurrent(ticket) || folder == null) return;
                downloadMessage = "ui.linux.update_downloading"; savedPath = null; downloadPercent = null; Show();
                var progress = new Progress<int>(value =>
                {
                    if (Current(token) && !updateToken.IsCancellationRequested && _linuxUpdatePublicationGate.IsCurrent(ticket) && downloadMessage == "ui.linux.update_downloading") { downloadPercent = value; Show(); }
#if DEBUG
                    fakes?.ProgressDelivered(value);
#endif
                });
#if DEBUG
                var path = fakes != null ? await fakes.Download(selected, folder, progress, updateToken) :
                    await LinuxUpdateCheck.DownloadAsync(selected, folder, move => _linuxUpdatePublicationGate.TryPublish(ticket, () => _host.UseProfile(token, _ => { updateToken.ThrowIfCancellationRequested(); move(); }), updateToken), progress, updateToken);
#else
                var path = await LinuxUpdateCheck.DownloadAsync(selected, folder, move => _linuxUpdatePublicationGate.TryPublish(ticket, () => _host.UseProfile(token, _ => { updateToken.ThrowIfCancellationRequested(); move(); }), updateToken), progress, updateToken);
#endif
                if (!Current(token) || !_linuxUpdatePublicationGate.IsCurrent(ticket)) return;
                savedPath = path; downloadPercent = null; downloadMessage = "ui.linux.update_downloaded"; Show();
            }
            catch (OperationCanceledException) when (!Current(token) || updateToken.IsCancellationRequested || !_linuxUpdatePublicationGate.IsCurrent(ticket))
            {
                // A close attempt is intentional cancellation, not a download failure. Do not
                // overwrite a newer profile's state and do not leave an obsolete progress message.
                if (token == _profile && token == _host.ProfileToken) { downloadMessage = savedPath = null; downloadPercent = null; }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or HttpRequestException or OperationCanceledException or ArgumentException)
            { if (Current(token)) { savedPath = null; downloadPercent = null; downloadMessage = "ui.linux.update_download_failed"; Show(); } }
            finally
            {
                _linuxUpdateScopes.Remove(scope);
                interaction.EndDownload();
                try { await scope.DisposeAsync(); } catch (Exception error) { System.Diagnostics.Debug.WriteLine(error.GetType().Name); }
                if (!_closing) Show();
            }
        });
        download.Name = "linux_update_download";
        _profileRefresh.Add(() => { interaction.Invalidate(); checkedOnce = false; result = new(LinuxUpdateState.Unknown); downloadMessage = savedPath = null; downloadPercent = null; Show(); });
        _translations.Add(Show); Show();
        return Stack(installed, check, status, download, downloadStatus);
    }
}
