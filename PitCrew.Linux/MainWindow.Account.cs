using Avalonia.Controls;
using Avalonia.Platform.Storage;
using PitCrewSharp.Services.Localization;
using PitCrewSharp.Services.Desktop;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private readonly TextBox _username = InputBox(), _password = InputBox(password: true), _email = InputBox();
    private readonly TextBlock _accountResult = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private readonly TextBlock _syncSummary = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private readonly TextBlock _syncResultText = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private DesktopSyncResult? _lastSyncResult;
    private long _accountClickGeneration;
    private readonly TextBlock _syncProgressText = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private readonly TextBlock _incompleteDownloadsText = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private Button _cancelSynchronization = null!;
    private DesktopSyncProgress? _lastDisplayedSyncProgress;
    private string _lastSyncCaption = "";
    private Control AccountPage()
    {
        _username.Name = "account_username"; _password.Name = "account_password";
        var login = Button("x.log_in", () => _ = LoginUiAsync()); login.Name = "account_login";
        var forgotPassword = AsyncButton("ui.account.forgot_password", async token =>
        {
            if (!Current(token)) return;
            var language = L.Lang is "nl" or "en" or "de" or "fr" or "es" or "it" or "pt" or "pl" or "ru" or "ko" or "ja" ? L.Lang : "en";
            if (!await Launcher.LaunchUriAsync(new Uri("https://pit.pitcrewdrive.nl/gate/main/forgot-password.html?lang=" + language)) && Current(token))
                _accountResult.Text = L.Get("ui.account.reset_browser_failed");
        });
        var register = AsyncButton("x.register", async token =>
        {
            var name = _username.Text?.Trim() ?? ""; var email = _email.Text?.Trim() ?? ""; var password = _password.Text ?? ""; _password.Text = "";
            if (Services.Desktop.LinuxDesktopHost.AccountNameProblem(name) is { } refused) { _accountResult.Text = refused; return; }
            Task<Services.RegisterResult>? registering = null;
            if (!_host.UseProfile(token, h => registering = h.Api.RegisterAsync(name, email, password))) return;
            var result = await registering!;
            if (Current(token)) _accountResult.Text = result.Success ? L.Get("ui.account.created") : result.Error ?? L.Get("ui.account.register_failed");
        });
        var logout = Button("x.log_out", () => _ = LogoutUiAsync());
        var sync = AsyncButton("x.sync_now", async token =>
        {
            _lastSyncResult = null; _syncResultText.Text = "";
            var stats = _host.GetSyncStats();
            _lastSyncCaption = L.Get("ui.sync.syncing", stats.UnsyncedSessions, stats.UnsyncedTelemetry);
            SetStatus(_lastSyncCaption);
            DesktopSyncResult result;
            try { result = await _host.SynchronizeAsync(token); }
            catch (OperationCanceledException) when (Current(token)) { _syncResultText.Text = L.Get("ui.sync.cancelled"); return; }
            catch (Exception error) when (Current(token)) { _syncResultText.Text = L.Get("ui.coach.sync_error", Services.LogRedactor.RedactSecrets(error.Message)); return; }
            if (!Current(token)) return;
            _lastSyncResult = result; RenderSyncResult();
            if (result.AlreadyRunning) { RefreshSyncProgress(force: true); return; }
            RefreshSyncSummary(); RefreshSessions();
        }); sync.Name = "synchronize";
        var downloadAll = AsyncButton("ui.sync.download_all", async token =>
        {
            SetStatus(L.Get("ui.sync.open_session"));
            var result = await _host.SynchronizeAsync(token, downloadAllTelemetry: true);
            if (!Current(token)) return;
            SetStatus(result.AlreadyRunning ? L.Get("ui.sync.already_running") : result.Errors.Count > 0
                ? L.Get("ui.sync.download_failed") : L.Get("ui.sync.offline_ready"));
            RefreshSessions();
        });
        downloadAll.Name = "download_all_telemetry";
        _cancelSynchronization = Button("x.cancel", _host.CancelSynchronization);
        _cancelSynchronization.Name = "synchronize_cancel";
        var export = AsyncButton("ui.account.export_button", async token =>
        {
            if (!_host.Api.IsLoggedIn) { SetStatus(L.Get("ui.sync.login_first")); return; }
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = L.Get("ui.account.export_pick_folder"), AllowMultiple = false });
            if (!Current(token) || folders.Count == 0) return;
            var path = folders[0].TryGetLocalPath(); if (path == null) return;
            SetStatus(L.Get("ui.account.export_busy", 0, 0));
            Task<Services.DataExportResult>? exporting = null;
            if (!_host.UseProfile(token, h => exporting = h.Api.ExportMyDataAsync(path, new Progress<(int Done, int Total)>(p => { if (Current(token)) SetStatus(L.Get("ui.account.export_busy", p.Done, p.Total)); }), ct: token))) return;
            var result = await exporting!;
            if (Current(token)) _accountResult.Text = result.Success ? L.Get("ui.account.export_done", path, result.Sessions) : L.Get("ui.account.export_failed", result.Error ?? "");
        });
        var localExport = AsyncButton("ui.linux.export_local", ExportLocalAsync);
        var browserAccount = AsyncButton("x.account_sync", async token =>
        { if (!_host.OfflineMode && Current(token)) await Launcher.LaunchUriAsync(new Uri("https://pitcrewdrive.nl/account.html")); });
        var steam = AsyncButton("ui.account.steam_connect", async token =>
        {
            if (_host.OfflineMode) return;
            Task<string?>? request = null;
            if (!_host.UseProfile(token, h => request = h.Api.GetSteamLinkUrlAsync(L.Lang))) return;
            var value = await request!;
            if (Current(token) && Uri.TryCreate(value, UriKind.Absolute, out var url) && url.Scheme == "https" && url.Host == "api.pitcrewdrive.nl"
                && url.Port == 443 && url.UserInfo.Length == 0 && url.Fragment.Length == 0 && url.AbsolutePath == "/api/steam/connect") await Launcher.LaunchUriAsync(url);
        });
        var unlinkSteam = AsyncButton("ui.account.steam_disconnect", async token =>
        {
            Task<bool>? request = null;
            if (!_host.UseProfile(token, h => request = h.Api.UnlinkSteamAsync())) return;
            var success = await request!;
            if (Current(token)) SetStatus(success ? L.Get("ui.account.steam_not_linked") : L.Get("ui.dashboard.server_unavailable"));
        });
        _profileRefresh.Add(() => { _username.Text = ""; _password.Text = ""; _email.Text = ""; _accountResult.Text = ""; _lastSyncResult = null; _syncResultText.Text = ""; _lastDisplayedSyncProgress = null; _lastSyncCaption = ""; RefreshSyncSummary(); RefreshSyncProgress(force: true); });
        _translations.Add(() => { RefreshSyncSummary(); RefreshSyncProgress(force: true); RenderSyncResult(); });
        var recoveryCode = AsyncButton("ui.recovery.use_code", async token =>
        {
            if (_host.OfflineMode || !Current(token)) return;
            if (!await Launcher.LaunchUriAsync(new Uri("https://pit.pitcrewdrive.nl/gate/main/recover-code.html?lang=" + (L.Lang is "nl" or "en" or "de" or "fr" or "es" or "it" or "pt" or "pl" or "ru" or "ko" or "ja" ? L.Lang : "en"))) && Current(token))
                _accountResult.Text = L.Get("ui.account.reset_browser_failed");
        });
        return Scroll(Stack(Section("x.account_sync", Label("ui.account.local_first"),
            Label("ui.account.name_label"), _username, Label("ui.account.password_label"), _password,
            Label("ui.linux.email"), _email, Row(login, register, logout), Row(forgotPassword, recoveryCode), _accountResult, AccountActions()),
            DisplayNameSection(),
            Section("x.sync_status", _syncSummary, _syncProgressText, _incompleteDownloadsText, Row(sync, ResetSyncButton(), downloadAll, _cancelSynchronization, export, localExport), _syncResultText),
            Section("x.account_sync", browserAccount, Label("ui.account.steam_why"), Row(steam, unlinkSteam))));
    }
    private async Task LoginUiAsync()
    {
        var request = ++_accountClickGeneration;
        if (string.IsNullOrWhiteSpace(_username.Text) || string.IsNullOrEmpty(_password.Text))
        { _accountResult.Text = L.Get("ui.account.enter_credentials"); return; }
        var username = _username.Text.Trim(); var password = _password.Text;
        _password.Text = "";
        await Guarded(async _ =>
        {
            await FlushBeforeAccountChangeAsync(request);
            if (request != _accountClickGeneration || _shutdownStarted || _closing)
            { await FinishVrAccountChangeAsync(request); return; }
            try
            {
                var result = await _host.LoginAsync(username, password, _lifetime.Token);
                if (request != _accountClickGeneration || _closing) return;
                _accountResult.Text = result.Success ? L.Get("ui.account.welcome_back", result.Username ?? username) : result.Error ?? L.Get("ui.account.login_failed");
            }
            finally { await FinishVrAccountChangeAsync(request); }
        });
    }
    private async Task LogoutUiAsync()
    {
        var request = ++_accountClickGeneration;
        await Guarded(async _ =>
        {
            await FlushBeforeAccountChangeAsync(request);
            if (request != _accountClickGeneration || _shutdownStarted || _closing)
            { await FinishVrAccountChangeAsync(request); return; }
            // Logout applies to the identity active now, including an older login that completed during this flush.
            try
            {
                await _host.LogoutAsync();
                if (request == _accountClickGeneration && !_closing) _accountResult.Text = L.Get("ui.account.logged_out");
            }
            finally { await FinishVrAccountChangeAsync(request); }
        });
    }
    private async Task FlushBeforeAccountChangeAsync(long request)
    {
        var profile = _profile;
        try { await FlushEditsAsync(); }
        catch (OperationCanceledException) when (profile.IsCancellationRequested) { }
        if (request == _accountClickGeneration && !_closing)
        { _vrAccountBlankRequest = request; await BlankVrBeforeAccountChangeAsync(); }
    }
    private void RefreshSyncSummary()
    {
        var stats = _host.GetSyncStats();
        _syncSummary.Text = L.Get("ui.settings.sessions_waiting", stats.UnsyncedSessions) + "\n" +
            L.Get("ui.settings.telemetry_records", stats.UnsyncedTelemetry) + "\n" + L.Get("ui.settings.lap_times", stats.UnsyncedLapTimes)
            ;
        _incompleteDownloadsText.Foreground = Avalonia.Media.Brushes.Gray;
        _incompleteDownloadsText.IsVisible = true;
        _incompleteDownloadsText.Text = L.Get("ui.sync.on_demand_hint");
    }
    private void RenderSyncResult()
    {
        var result = _lastSyncResult;
        if (result == null) return;
        var messages = new List<string>();
        if (result.AlreadyRunning) messages.Add(L.Get("ui.sync.already_running"));
        else if (result.Errors.Count == 0)
        {
            if (result.DownloadedSessions > 0) messages.Add(L.Get("ui.sync.index_ready", result.DownloadedSessions));
            else if (result.UploadedSessions > 0) messages.Add(L.Get("ui.sync.complete_uploaded", result.UploadedSessions, result.UploadedFrames, result.UploadedLaps));
            else if (!result.CurrentWaits) messages.Add(L.Get("ui.sync.up_to_date"));
        }
        messages.AddRange(result.Errors);
        if (result.CurrentWaits) messages.Add(L.Get("ui.sync.current_waits"));
        _syncResultText.Foreground = result.Errors.Count > 0 ? Red : Teal;
        _syncResultText.Text = string.Join("\n", messages);
    }
    private void RefreshSyncProgress(bool force = false) => RenderSyncProgress(_host.SyncProgress, force);
    private void RenderSyncProgress(DesktopSyncProgress progress, bool force = false)
    {
        if (!force && progress == _lastDisplayedSyncProgress) return;
        var finished = _lastDisplayedSyncProgress?.IsRunning == true && !progress.IsRunning;
        _lastDisplayedSyncProgress = progress;
        var caption = progress.Stage switch
        {
            DesktopSyncStage.Uploading => L.Get("ui.sync.upload_progress", progress.UploadedSessions, progress.UploadedFrames),
            DesktopSyncStage.Index => L.Get("ui.sync.index_progress", progress.DownloadedSessions),
            DesktopSyncStage.Downloading => L.Get("ui.sync.cache_progress", progress.DownloadedSessions, progress.DownloadedFrames),
            DesktopSyncStage.Complete => progress.DownloadedFrames > 0 ? L.Get("ui.sync.cache_complete", progress.DownloadedSessions, progress.DownloadedFrames) : L.Get("ui.sync.index_ready", progress.DownloadedSessions),
            DesktopSyncStage.Cancelled => L.Get("ui.sync.cancelled"),
            DesktopSyncStage.Failed => L.Get("ui.sync.download_failed"), _ => ""
        };
        _syncProgressText.Text = caption;
        _syncProgressText.Foreground = progress.Stage == DesktopSyncStage.Failed ? Red : Teal;
        _cancelSynchronization.IsVisible = progress.IsRunning;
        _cancelSynchronization.IsEnabled = progress.IsRunning;
        // The manual start caption and old idle messages must not hide a live download.
        if (caption.Length > 0 && (progress.IsRunning || _latestStatus == _readyCaption || _latestStatus == _lastSyncCaption)) SetStatus(caption);
        _incompleteDownloadsText.IsVisible = !progress.IsRunning;
        _lastSyncCaption = caption;
        if (finished)
        {
            RefreshSyncSummary(); RefreshDashboardSelection(); RefreshSessions(); RefreshOverview();
        }
    }
    private async Task ExportLocalAsync(CancellationToken token)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = L.Get("ui.account.export_pick_folder"), AllowMultiple = false });
        if (!Current(token) || folders.Count == 0 || folders[0].TryGetLocalPath() is not { } target) return;
        // JSON is portable and cannot include the profile's credentials or AI keys.
        string? database = null;
        if (!_host.UseProfile(token, h => database = h.Store.GetDatabasePath())) return;
        var serialized = await Task.Run(() =>
        {
            using var read = Services.LocalTelemetryStore.OpenForReading(database!);
            var sessions = read.GetAllSessions();
            var rows = sessions.Select(s => { token.ThrowIfCancellationRequested(); return new { Session = s, Laps = read.GetLapTimesForSession(s.Id) }; }).ToArray();
            return System.Text.Json.JsonSerializer.Serialize(rows, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
        }, token);
        var destination = System.IO.Path.Combine(target, "pitcrew-sessions-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + ".json");
        await File.WriteAllTextAsync(destination, serialized!, token);
        if (Current(token)) _accountResult.Text = L.Get("ui.linux.export_local_done", destination);
    }
}
