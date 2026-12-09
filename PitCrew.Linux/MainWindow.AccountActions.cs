using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

/// <summary>Recovery codes, deleting the account and resetting the sync, with the steps of Windows' MainWindow.Account, .PasswordReset and ResetSyncButton_Click.</summary>
public sealed partial class MainWindow
{
    private readonly TextBlock _recoveryStatus = new() { FontSize = 10, Foreground = Brushes.Gray, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
    private Control _accountOnlyActions = null!;
    private Window? _accountDialog;
    private bool _accountActionBusy;
    private long _recoveryRefresh;

    private Control AccountActions()
    {
        var recovery = AsyncButton("ui.recovery.make", RecoveryCodesAsync); recovery.Name = "recovery_make";
        var delete = AsyncButton("ui.account.delete_button", DeleteAccountAsync); delete.Name = "account_delete";
        _accountOnlyActions = Stack(Label("ui.recovery.why"), Row(recovery, _recoveryStatus), delete);
        _profileRefresh.Add(() => { _accountOnlyActions.IsVisible = _host.Api.IsLoggedIn; _ = RefreshRecoveryStatusAsync(); PromptRenameIfEmail(); });
        return _accountOnlyActions;
    }

    private Button ResetSyncButton()
    {
        var reset = AsyncButton("x.reset_sync", ResetSyncAsync); reset.Name = "reset_sync";
        _translations.Add(() => ToolTip.SetTip(reset, L.Get("x.mark_all_data_as_unsynced_so_it_can_be_u")));
        return reset;
    }

    /// <summary>The line next to the button: how many codes are left.</summary>
    private async Task RefreshRecoveryStatusAsync()
    {
        var request = ++_recoveryRefresh;
        var profile = _profile;
        Task<int?>? asking = null;
        if (_host.Api.IsLoggedIn && !_host.OfflineMode) _host.UseProfile(profile, host => asking = host.Api.GetRecoveryCodesLeftAsync());
        var left = asking == null ? null : await asking;
        if (request != _recoveryRefresh) return;
        _recoveryStatus.Text = left switch
        {
            null => "",
            0 => L.Get("ui.recovery.status_none"),
            _ => L.Get("ui.recovery.status_left", left.Value),
        };
    }

    /// <summary>A short dialog that closes with true on its first button. The owner window stays usable by the test through the buttons' names.</summary>
    private async Task<bool> AskAsync(string title, string text)
    {
        var dialog = _accountDialog = new Window { Title = title, Width = 480, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = Navy };
        var yes = new Button { Content = L.Get("ui.linux.continue"), Name = "dialog_yes" }; var no = new Button { Content = L.Get("x.cancel"), Name = "dialog_no" };
        yes.Click += (_, _) => dialog.Close(true); no.Click += (_, _) => dialog.Close(false);
        dialog.Content = new Border { Padding = new Thickness(22), Child = Stack(new TextBlock { Text = title, FontWeight = FontWeight.Bold }, new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap }, Row(yes, no)) };
        try { return await dialog.ShowDialog<bool>(this); }
        finally { _accountDialog = null; }
    }

    private async Task ResetSyncAsync(CancellationToken token)
    {
        if (_host.SyncProgress.IsRunning) return;
        if (!await AskAsync(L.Get("ui.sync.reset_title"), L.Get("ui.sync.reset_confirm")) || !Current(token)) return;
        if (_host.ResetSync(token)) { RefreshSyncSummary(); SetStatus(L.Get("ui.sync.reset_done")); }
    }

    private async Task RecoveryCodesAsync(CancellationToken token)
    {
        var username = _host.Api.Username ?? "";
        var codes = await PromptRecoveryCodesAsync(password =>
        {
            Task<(List<string>? Codes, string? Reason)>? making = null;
            return _host.UseProfile(token, host => making = host.Api.MakeRecoveryCodesAsync(password)) ? making! : Task.FromResult<(List<string>?, string?)>((null, null));
        });
        if (codes == null || !Current(token)) return;
        await ShowRecoveryCodesAsync(codes, username);
        await RefreshRecoveryStatusAsync();
    }

    /// <summary>The current password first; a wrong one keeps the dialog open. Null when no codes were made.</summary>
    private async Task<List<string>?> PromptRecoveryCodesAsync(Func<string, Task<(List<string>? Codes, string? Reason)>> make)
    {
        var dialog = _accountDialog = new Window { Title = L.Get("ui.recovery.make"), Width = 440, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = Navy };
        var password = new TextBox { PasswordChar = '●', MaxLength = 128, Name = "dialog_password" };
        var problem = new TextBlock { Foreground = Red, TextWrapping = TextWrapping.Wrap, Name = "dialog_problem" };
        var ok = new Button { Content = L.Get("ui.recovery.make_ok"), Name = "dialog_yes", IsEnabled = false }; var cancel = new Button { Content = L.Get("x.cancel"), Name = "dialog_no" };
        List<string>? codes = null;
        password.TextChanged += (_, _) => ok.IsEnabled = !string.IsNullOrEmpty(password.Text);
        ok.Click += async (_, _) =>
        {
            ok.IsEnabled = cancel.IsEnabled = false;
            var (made, reason) = await make(password.Text ?? "");
            if (made != null) { codes = made; dialog.Close(); return; }
            problem.Text = L.Get(reason == "recovery_password_wrong" ? "ui.recovery.password_wrong" : "ui.recovery.failed");
            ok.IsEnabled = cancel.IsEnabled = true;
        };
        cancel.Click += (_, _) => dialog.Close();
        dialog.Content = new Border { Padding = new Thickness(18), Child = Stack(
            new TextBlock { Text = L.Get("ui.recovery.make"), FontSize = 15, FontWeight = FontWeight.Bold, TextWrapping = TextWrapping.Wrap },
            new TextBlock { Text = L.Get("ui.recovery.ask_password"), FontSize = 12, TextWrapping = TextWrapping.Wrap }, password, problem, Row(ok, cancel)) };
        try { await dialog.ShowDialog(this); return codes; }
        finally { password.Text = ""; _accountDialog = null; }
    }

    /// <summary>The codes, once: to copy or save. Closing it is the last time they can be seen.</summary>
    private async Task ShowRecoveryCodesAsync(IReadOnlyList<string> codes, string username)
    {
        var text = string.Join(Environment.NewLine, codes);
        var dialog = _accountDialog = new Window { Title = "PitCrew", Width = 420, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = Navy };
        var status = new TextBlock { FontSize = 11, Foreground = Teal, TextWrapping = TextWrapping.Wrap };
        var copy = new Button { Content = L.Get("ui.recovery.copy") }; var save = new Button { Content = L.Get("ui.recovery.save") };
        var done = new Button { Content = L.Get("ui.recovery.done"), Background = Red, Foreground = Brushes.White, Name = "dialog_yes" };
        copy.Click += async (_, _) =>
        {
            try { await dialog.Clipboard!.SetTextAsync(text); status.Text = L.Get("ui.recovery.copied"); }
            catch (Exception error) when (error is InvalidOperationException or NullReferenceException) { status.Text = error.Message; }
        };
        save.Click += async (_, _) =>
        {
            var file = await dialog.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions { SuggestedFileName = "PitCrew recovery codes.txt", DefaultExtension = "txt" });
            if (file?.TryGetLocalPath() is not { } path) return;
            try
            {
                await File.WriteAllTextAsync(path, $"PitCrew - {username}{Environment.NewLine}{text}{Environment.NewLine}");
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                status.Text = L.Get("ui.recovery.saved", path);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { status.Text = error.Message; }
        };
        done.Click += (_, _) => dialog.Close();
        dialog.Content = new Border { Padding = new Thickness(18), Child = Stack(
            new TextBlock { Text = L.Get("ui.recovery.codes_title"), FontSize = 15, FontWeight = FontWeight.Bold },
            new TextBlock { Text = L.Get("ui.recovery.codes_text", username), FontSize = 12, TextWrapping = TextWrapping.Wrap },
            new TextBox { Text = text, IsReadOnly = true, AcceptsReturn = true, FontSize = 16, Name = "recovery_codes", TextAlignment = TextAlignment.Center },
            status, Row(copy, save, done)) };
        try { await dialog.ShowDialog(this); }
        finally { _accountDialog = null; }
    }

    private async Task DeleteAccountAsync(CancellationToken token)
    {
        if (!_host.Api.IsLoggedIn || _accountActionBusy) return;
        if (_host.AccountBusy) { SetStatus(L.Get("ui.account.delete_session_active")); return; }
        var username = _host.Api.Username;
        if (string.IsNullOrEmpty(username)) return;
        var result = await PromptDeleteAccountAsync(username, password =>
        {
            Task<AccountDeleteResult>? deleting = null;
            return _host.UseProfile(token, host => deleting = host.Api.DeleteAccountAsync(password)) ? deleting!
                : Task.FromResult(new AccountDeleteResult { Success = false, Error = L.Get("ui.account.delete_session_active") });
        });
        if (result?.Success != true) return;
        var request = ++_accountClickGeneration;
        await FlushBeforeAccountChangeAsync(request);
        try
        {
            var cleanup = await _host.RemoveLocalAccountDataAsync(username);
            SetStatus(result.Completed ? L.Get("ui.account.deleted") : L.Get("ui.account.deleted_pending"));
            if (cleanup != null) SetStatus(L.Get("ui.account.local_cleanup_incomplete", cleanup));
        }
        finally { await FinishVrAccountChangeAsync(request); }
    }

    /// <summary>The steps of Windows' dialog: what happens, the password, and the server's answer before anything local is touched.</summary>
    private async Task<AccountDeleteResult?> PromptDeleteAccountAsync(string username, Func<string, Task<AccountDeleteResult>> delete)
    {
        var dialog = _accountDialog = new Window { Title = L.Get("ui.account.delete_title"), Width = 440, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = Navy };
        var password = new TextBox { PasswordChar = '●', Name = "dialog_password" };
        var status = new TextBlock { FontSize = 11, Foreground = Red, TextWrapping = TextWrapping.Wrap, IsVisible = false, Name = "dialog_problem" };
        var cancel = new Button { Content = L.Get("ui.account.delete_cancel"), Name = "dialog_no" };
        var confirm = new Button { Content = L.Get("ui.account.delete_confirm"), Background = Red, Foreground = Brushes.White, IsEnabled = false, Name = "dialog_yes" };
        AccountDeleteResult? answer = null;
        password.TextChanged += (_, _) => confirm.IsEnabled = !string.IsNullOrEmpty(password.Text);
        cancel.Click += (_, _) => dialog.Close();
        confirm.Click += async (_, _) =>
        {
            confirm.IsEnabled = cancel.IsEnabled = password.IsEnabled = false;
            status.Foreground = Brushes.Gray; status.Text = L.Get("ui.account.delete_busy"); status.IsVisible = true;
            _accountActionBusy = true;
            try
            {
                var result = await delete(password.Text ?? "");
                if (result.Success) { answer = result; dialog.Close(); return; }
                status.Foreground = Red;
                status.Text = result.WrongPassword ? L.Get("ui.account.delete_wrong_password") : L.Get("ui.account.delete_failed", result.Error ?? "?");
                confirm.IsEnabled = cancel.IsEnabled = password.IsEnabled = true;
                password.Focus();
            }
            catch (Exception error) when (error is HttpRequestException or InvalidOperationException or TaskCanceledException)
            {
                status.Foreground = Red; status.Text = L.Get("ui.account.delete_failed", error.Message);
                cancel.IsEnabled = true;
            }
            finally { _accountActionBusy = false; }
        };
        dialog.Content = new Border { Padding = new Thickness(20), BorderBrush = Red, BorderThickness = new Thickness(1), Child = Stack(
            new TextBlock { Text = $"{L.Get("ui.account.delete_title")} — {username}", FontSize = 14, FontWeight = FontWeight.Bold, Foreground = Red, TextWrapping = TextWrapping.Wrap },
            new TextBlock { Text = L.Get("ui.account.delete_explain"), FontSize = 12, TextWrapping = TextWrapping.Wrap },
            new TextBlock { Text = L.Get("ui.account.delete_password"), FontSize = 11 }, password, status, Row(cancel, confirm)) };
        dialog.Opened += (_, _) => password.Focus();
        try { await dialog.ShowDialog(this); return answer; }
        finally { password.Text = ""; _accountDialog = null; }
    }

    private async Task SmokeAccountActionsAsync(Action<string, bool> check)
    {
        async Task Until(Func<bool> condition) { for (int i = 0; i < 200 && !condition(); i++) await Task.Delay(20); }
        T? Named<T>(string name) where T : Control => _accountDialog?.Content is Control root ? FindNamed(root, name) as T : null;
        void Click(string name) => Named<Button>(name)?.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        check("account_actions_hidden_without_login", !_accountOnlyActions.IsVisible);

        var sent = new List<string>();
        var deleting = PromptDeleteAccountAsync("Fixture", password =>
        {
            sent.Add(password);
            return Task.FromResult(password == "right" ? new AccountDeleteResult { Success = true, Completed = true } : new AccountDeleteResult { WrongPassword = true });
        });
        await Until(() => _accountDialog != null);
        check("delete_needs_a_password", Named<Button>("dialog_yes")?.IsEnabled == false);
        Named<TextBox>("dialog_password")!.Text = "wrong"; Click("dialog_yes");
        await Until(() => sent.Count == 1 && Named<Button>("dialog_yes")?.IsEnabled == true);
        check("delete_wrong_password_stays_open", _accountDialog != null && Named<TextBlock>("dialog_problem")?.Text == L.Get("ui.account.delete_wrong_password"));
        Named<TextBox>("dialog_password")!.Text = "right"; Click("dialog_yes");
        var deleted = await deleting;
        check("delete_returns_the_servers_answer", deleted?.Completed == true && sent.SequenceEqual(["wrong", "right"]));
        var cancelled = PromptDeleteAccountAsync("Fixture", _ => throw new InvalidOperationException("must not run"));
        await Until(() => _accountDialog != null);
        Click("dialog_no");
        check("delete_cancel_sends_nothing", await cancelled == null);

        var making = PromptRecoveryCodesAsync(password => Task.FromResult<(List<string>?, string?)>(password == "right" ? (["A-1", "B-2"], null) : (null, "recovery_password_wrong")));
        await Until(() => _accountDialog != null);
        Named<TextBox>("dialog_password")!.Text = "wrong"; Click("dialog_yes");
        await Until(() => Named<TextBlock>("dialog_problem")?.Text is { Length: > 0 });
        check("recovery_wrong_password_stays_open", Named<TextBlock>("dialog_problem")?.Text == L.Get("ui.recovery.password_wrong"));
        Named<TextBox>("dialog_password")!.Text = "right"; Click("dialog_yes");
        var codes = await making;
        check("recovery_returns_the_codes", codes?.Count == 2);
        var showing = ShowRecoveryCodesAsync(codes!, "Fixture");
        await Until(() => _accountDialog != null);
        check("recovery_codes_are_shown_read_only", Named<TextBox>("recovery_codes") is { IsReadOnly: true } shown && shown.Text!.Contains("A-1"));
        Click("dialog_yes"); await showing;

        var stats = _host.GetSyncStats();
        using (var conn = new System.Data.SQLite.SQLiteConnection("Data Source=" + _host.Store.GetDatabasePath()))
        { conn.Open(); using var mark = conn.CreateCommand(); mark.CommandText = "UPDATE telemetry SET synced = 1"; mark.ExecuteNonQuery(); }
        var unsentBefore = _host.GetSyncStats().UnsyncedTelemetry;
        var button = (Button)FindNamed(_pages["account"], "reset_sync")!;
        button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        await Until(() => _accountDialog != null);
        Click("dialog_no");
        await Until(() => _accountDialog == null);
        check("reset_sync_cancel_changes_nothing", _host.GetSyncStats().UnsyncedTelemetry == unsentBefore);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        await Until(() => button.IsEnabled);
        button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        await Until(() => _accountDialog != null);
        Click("dialog_yes");
        await Until(() => _host.GetSyncStats().UnsyncedTelemetry > unsentBefore);
        check("reset_sync_marks_everything_unsent", unsentBefore == 0 && _host.GetSyncStats().UnsyncedTelemetry >= stats.UnsyncedTelemetry);
    }
}
