using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using PitCrewSharp.Services.Desktop;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    // Deliberately empty until an independently confirmed public release key is provided.
    // Never populate from the server, user settings, environment or a test fixture.
    private static readonly IReadOnlyDictionary<string, byte[]> SignedReleaseKeys =
        new ReadOnlyDictionary<string, byte[]>(new Dictionary<string, byte[]>(StringComparer.Ordinal));
#if DEBUG
    private Action? _refreshSignedLinuxUpdates;
    private sealed record SignedLinuxSmokeFakes(
        Func<IReadOnlyDictionary<string, byte[]>> Trust, Func<DateTimeOffset> Clock,
        Func<HttpMessageHandler> Channel, Func<HttpMessageHandler> Package,
        Func<CancellationToken, Task<string?>> ChooseFolder, Action CheckFinished, Action DownloadFinished);
    private SignedLinuxSmokeFakes? _signedLinuxSmokeFakes;
    private SignedLinuxSmokeFakes? ActiveSignedLinuxSmokeFakes =>
        _host.OfflineMode && Program.SmokeRoot != null && Program.Option("--smoke-test") != null ? _signedLinuxSmokeFakes : null;
#endif

    private Control LinuxSignedUpdatesSection()
    {
        var current = Version.Parse(LinuxUpdateCheck.CurrentVersion());
        var interaction = new LinuxUpdateInteraction();
        LinuxSignedChannelOffer? offer = null;
        bool checkedOnce = false;
        string? message = null, saved = null;
        int? percent = null;
        var status = new TextBlock { Name = "linux_signed_update_status", TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        var downloadStatus = new TextBlock { Name = "linux_signed_update_download_status", TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        Button? check = null, download = null;

        IReadOnlyDictionary<string, byte[]> Keys()
        {
#if DEBUG
            if (ActiveSignedLinuxSmokeFakes is { } fake) return fake.Trust();
#endif
            return SignedReleaseKeys;
        }
        bool CanContact()
        {
#if DEBUG
            if (ActiveSignedLinuxSmokeFakes != null) return true;
#endif
            return !_host.OfflineMode;
        }
        void Show()
        {
            bool configured = Keys().Count != 0;
            status.Text = !configured ? L.Get("ui.linux.signed_no_key") : !CanContact() || (checkedOnce && offer == null)
                ? L.Get("ui.linux.signed_unknown") : offer != null
                    ? L.Get("ui.linux.signed_available", offer.Release.Version.ToString(3)) : "";
            if (check != null) check.IsEnabled = configured && CanContact() && interaction.CanCheck;
            if (download != null) download.IsVisible = configured && CanContact() && offer != null;
            downloadStatus.Text = message == null ? "" : percent.HasValue ? L.Get("ui.linux.signed_progress", percent.Value)
                : saved == null ? L.Get(message) : L.Get(message, saved);
        }
#if DEBUG
        _refreshSignedLinuxUpdates = Show;
#endif

        async Task Check(CancellationToken token)
        {
            if (Keys().Count == 0 || !CanContact() || !_linuxUpdatePublicationGate.TryBegin(out var ticket) ||
                !interaction.TryBeginCheck(out var generation)) return;
            var scope = new LinuxUpdateCancellationScope(token, _lifetime.Token); var updateToken = scope.Token;
            _linuxUpdateScopes.Add(scope);
#if DEBUG
            var fake = ActiveSignedLinuxSmokeFakes;
#endif
            Show();
            try
            {
                LinuxSignedChannelOffer? answer;
#if DEBUG
                if (fake != null)
                {
                    using var client = new HttpClient(fake.Channel()) { Timeout = Timeout.InfiniteTimeSpan };
                    answer = await LinuxSignedChannel.CheckAsync(client, fake.Trust(), current, fake.Clock, TimeSpan.FromSeconds(5), updateToken);
                }
                else
#endif
                    answer = await LinuxSignedChannel.CheckAsync(SignedReleaseKeys, current, () => DateTimeOffset.UtcNow, updateToken);
                if (!Current(token) || updateToken.IsCancellationRequested || !_linuxUpdatePublicationGate.IsCurrent(ticket) ||
                    token != _profile || token != _host.ProfileToken || !interaction.CanApplyCheck(generation)) return;
                checkedOnce = true; offer = answer; message = saved = null; percent = null; Show();
            }
            finally
            {
                _linuxUpdateScopes.Remove(scope); interaction.EndCheck();
                try { await scope.DisposeAsync(); } catch (Exception error) { System.Diagnostics.Debug.WriteLine(error.GetType().Name); }
                if (!_closing) Show();
#if DEBUG
                fake?.CheckFinished();
#endif
            }
        }
        check = Button("ui.linux.signed_check", () => _ = Guarded(Check));
        check.Name = "linux_signed_update_check";
        download = AsyncButton("ui.linux.signed_download", async token =>
        {
            var selected = offer;
            if (selected == null || Keys().Count == 0 || !CanContact() ||
                !_linuxUpdatePublicationGate.TryBegin(out var ticket) || !interaction.TryBeginDownload()) return;
            var scope = new LinuxUpdateCancellationScope(token, _lifetime.Token); var updateToken = scope.Token;
            _linuxUpdateScopes.Add(scope);
#if DEBUG
            var fake = ActiveSignedLinuxSmokeFakes;
#endif
            Show();
            try
            {
                string? folder;
#if DEBUG
                if (fake != null) folder = await fake.ChooseFolder(updateToken);
                else
#endif
                {
                    var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
                    { Title = L.Get("ui.linux.update_choose_folder"), AllowMultiple = false });
                    folder = !Current(token) || folders.Count == 0 ? null : folders[0].TryGetLocalPath();
                }
                if (!Current(token) || updateToken.IsCancellationRequested || !_linuxUpdatePublicationGate.IsCurrent(ticket) || folder == null) return;
                message = "ui.linux.signed_downloading"; saved = null; percent = null; Show();
                var progress = new Progress<int>(value =>
                {
                    if (Current(token) && !updateToken.IsCancellationRequested && _linuxUpdatePublicationGate.IsCurrent(ticket) && message == "ui.linux.signed_downloading")
                    { percent = value; Show(); }
                });
                Func<Action, CancellationToken, bool> publish = (move, deadline) => _linuxUpdatePublicationGate.TryPublish(ticket,
                    () => _host.UseProfile(token, _ => { deadline.ThrowIfCancellationRequested(); move(); }), deadline);
                string path;
#if DEBUG
                if (fake != null)
                {
                    using var client = new HttpClient(fake.Package()) { Timeout = Timeout.InfiniteTimeSpan };
                    path = await LinuxSignedPackageDownload.DownloadAsync(selected, folder, fake.Trust, fake.Clock, () => current,
                        publish, client, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), progress, updateToken);
                }
                else
#endif
                    path = await LinuxSignedPackageDownload.DownloadAsync(selected, folder, () => SignedReleaseKeys,
                        () => DateTimeOffset.UtcNow, () => current, publish, progress, updateToken);
                if (!Current(token) || updateToken.IsCancellationRequested || !_linuxUpdatePublicationGate.IsCurrent(ticket)) return;
                saved = path; percent = null; message = "ui.linux.signed_downloaded"; Show();
            }
            catch (LinuxSignedPublicationUncertainException)
            { if (Current(token)) { saved = null; percent = null; message = "ui.linux.signed_uncertain"; Show(); } }
            catch (OperationCanceledException) when (!Current(token) || updateToken.IsCancellationRequested || !_linuxUpdatePublicationGate.IsCurrent(ticket))
            { if (token == _profile && token == _host.ProfileToken) { message = saved = null; percent = null; } }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or HttpRequestException or OperationCanceledException or ArgumentException)
            { if (Current(token)) { saved = null; percent = null; message = "ui.linux.signed_failed"; Show(); } }
            finally
            {
                _linuxUpdateScopes.Remove(scope); interaction.EndDownload();
                try { await scope.DisposeAsync(); } catch (Exception error) { System.Diagnostics.Debug.WriteLine(error.GetType().Name); }
                if (!_closing) Show();
#if DEBUG
                fake?.DownloadFinished();
#endif
            }
        });
        download.Name = "linux_signed_update_download";
        _profileRefresh.Add(() => { interaction.Invalidate(); offer = null; checkedOnce = false; message = saved = null; percent = null; Show(); });
        _translations.Add(Show); Show();
        return Stack(Label("ui.linux.signed_heading"), status, check, download, downloadStatus);
    }
}
