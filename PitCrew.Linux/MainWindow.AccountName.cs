using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private bool _renameAsked;

    /// <summary>After a login: an account named after an email address is asked for a new name, once per start.</summary>
    private void PromptRenameIfEmail()
    {
        if (_renameAsked || !_host.AccountNameIsEmail) return;
        _renameAsked = true;
        Dispatcher.UIThread.Post(() => _ = RenameDialogAsync(_host.RenameAccountAsync), DispatcherPriority.ApplicationIdle);
    }

    /// <summary>A small dialog for the new name. <paramref name="save"/> gives null when the name was taken, else the reason to show, and the dialog stays open.</summary>
    private async Task RenameDialogAsync(Func<string, Task<string?>> save)
    {
        var dialog = _accountDialog = new Window { Title = "PitCrew", Width = 440, SizeToContent = SizeToContent.Height, CanResize = false, Topmost = Topmost,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = Navy };
        var name = new TextBox { MaxLength = 50, Name = "dialog_name" };
        var problem = new TextBlock { Foreground = Red, TextWrapping = TextWrapping.Wrap, Name = "dialog_problem" };
        var ok = new Button { Content = L.Get("ui.account.rename_save"), Name = "dialog_yes", Background = Red, Foreground = Brushes.White, IsDefault = true };
        var later = new Button { Content = L.Get("ui.account.rename_later"), Name = "dialog_no", IsCancel = true };
        ok.Click += async (_, _) =>
        {
            var chosen = name.Text?.Trim() ?? "";
            if (chosen.Length == 0) return;
            ok.IsEnabled = false;
            var refused = await save(chosen);
            ok.IsEnabled = true;
            if (refused == null) dialog.Close(); else problem.Text = refused;
        };
        later.Click += (_, _) => dialog.Close();
        dialog.Content = new Border { Padding = new Thickness(18), Child = Stack(
            new TextBlock { Text = L.Get("ui.account.rename_title"), FontSize = 15, FontWeight = FontWeight.Bold, TextWrapping = TextWrapping.Wrap },
            new TextBlock { Text = L.Get("ui.account.rename_text"), FontSize = 12, TextWrapping = TextWrapping.Wrap }, name, problem, Row(later, ok)) };
        dialog.Opened += (_, _) => name.Focus();
        try { await dialog.ShowDialog(this); }
        finally { _accountDialog = null; }
    }

    private async Task SmokeRenameDialogAsync(Action<string, bool> check)
    {
        async Task Until(Func<bool> condition) { for (int i = 0; i < 200 && !condition(); i++) await Task.Delay(20); }
        T? Named<T>(string name) where T : Control => _accountDialog?.Content is Control root ? FindNamed(root, name) as T : null;
        void Click(string name) => Named<Button>(name)?.RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        var offered = new List<string>();
        var showing = RenameDialogAsync(name => { offered.Add(name); return Task.FromResult(name == "Taken" ? "refused" : null as string); });
        await Until(() => Named<TextBox>("dialog_name") != null);
        Click("dialog_yes"); await Task.Delay(40);
        check("rename_empty_name_does_not_ask_the_server", offered.Count == 0);
        Named<TextBox>("dialog_name")!.Text = "Taken"; Click("dialog_yes");
        await Until(() => Named<TextBlock>("dialog_problem")?.Text == "refused");
        check("rename_refusal_keeps_the_dialog_open", _accountDialog != null && Named<TextBlock>("dialog_problem")?.Text == "refused");
        Named<TextBox>("dialog_name")!.Text = " Free "; Click("dialog_yes");
        await Until(() => _accountDialog == null);
        await showing;
        check("rename_takes_the_trimmed_name_and_closes", offered.SequenceEqual(["Taken", "Free"]) && _accountDialog == null);
        showing = RenameDialogAsync(_ => Task.FromResult<string?>(null));
        await Until(() => _accountDialog != null);
        Click("dialog_no"); await Until(() => _accountDialog == null); await showing;
        check("rename_later_changes_nothing", offered.Count == 2);
        check("rename_not_asked_without_an_email_name", !_renameAsked);
    }
}
