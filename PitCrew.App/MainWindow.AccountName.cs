using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

using IOPath = System.IO.Path;

namespace PitCrewSharp.App;

/// <summary>
/// The account name is public (leaderboards, community, chat). 14 players had registered with their email address as
/// their name, 13 of them in the app, whose single box looked like a login field (14 Oct 2026). Such an account is asked
/// after logging in to choose a new name; it keeps its data folder (UserFolders alias) and logs in with the new name.
/// Registering with an email address as the name is refused here and by the server.
/// </summary>
public partial class MainWindow
{
    private bool _renamePromptOpen;

    /// <summary>Whether a name may be registered; else the reason, in the user's language.</summary>
    private static string? AccountNameProblem(string name) =>
        name.Contains('@') ? L.Get("ui.account.err.username_email") : null;

    /// <summary>The message for a refusal code from the server (username_email, username_taken, username_invalid).</summary>
    private static string AccountNameError(string? code, string? serverText) => code switch
    {
        "username_email" or "username_taken" or "username_invalid" => L.Get("ui.account.err." + code),
        null when serverText == null => L.Get("ui.account.rename_offline"),
        _ => serverText ?? L.Get("ui.account.rename_offline"),
    };

    /// <summary>After a login: an account named after an email address is asked for a new name (once per start). False when
    /// there is nothing to ask; when there is, the auto-sync question follows it (PromptAutoSyncOnce).</summary>
    private bool PromptRenameIfEmail()
    {
        if (_renamePromptOpen || !_apiClient.IsLoggedIn || !(_apiClient.Username ?? "").Contains('@')) return false;
        _renamePromptOpen = true;
        Dispatcher.BeginInvoke(new Action(async () =>
        {
            try
            {
                var oldName = _apiClient.Username ?? "";
                var usersRoot = IOPath.Combine(_pitcrewFolder, "Users");
                var folder = UserFolders.FolderName(oldName, usersRoot);
                LogAction("AccountRename", "asked (name is an email address)");

                var newName = ShowRenameDialog(async name =>
                {
                    if (AccountNameProblem(name) is { } problem) return problem;
                    var (ok, code, error) = await _apiClient.ChangeUsernameAsync(name);
                    return ok ? null : AccountNameError(code, error);
                });
                if (newName == null)
                {
                    LogAction("AccountRename", "later");
                    return;
                }

                UserFolders.AddAlias(usersRoot, newName, folder);   // the same data folder under the new name
                await _apiClient.SaveCredentialsAsync(_credentialsPath);
                LoggedInText.Text = L.Get("ui.account.logged_in_as", newName);
                ShowChat(L.Get("ui.account.rename_done", newName));
                LogAction("AccountRename", "done");
            }
            catch (Exception ex)
            {
                LogAction("AccountRenameError", ex.Message);
            }
            finally
            {
                PromptAutoSyncOnce();
            }
        }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        return true;
    }

    /// <summary>
    /// A small dialog for the new name. <paramref name="save"/> returns null when the name was taken, else the reason to
    /// show (the dialog stays open). Returns the saved name, or null for "Later".
    /// </summary>
    private string? ShowRenameDialog(Func<string, Task<string?>> save) =>
        ShowNameDialog(L.Get("ui.account.rename_title"), L.Get("ui.account.rename_text"), L.Get("ui.account.rename_save"),
            L.Get("ui.account.rename_later"), 50, save);

    /// <summary>The same small dialog for any name (a new voice channel too).</summary>
    private string? ShowNameDialog(string title, string text, string saveLabel, string cancelLabel, int maxLength,
        Func<string, Task<string?>> save)
    {
        var accent = new SolidColorBrush(Color.FromRgb(0xE6, 0x39, 0x46));
        var dialog = new Window
        {
            Title = "PitCrew",
            Owner = this,
            Width = 440,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            Topmost = Topmost,
            Background = new SolidColorBrush(Color.FromRgb(0x14, 0x18, 0x22)),
            FontFamily = new FontFamily("Segoe UI"),
        };
        var panel = new StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(new TextBlock
        {
            Text = title, FontSize = 15, FontWeight = FontWeights.Bold,
            Foreground = Brushes.White, Margin = new Thickness(0, 0, 0, 8),
        });
        panel.Children.Add(new TextBlock
        {
            Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromRgb(0xC8, 0xCC, 0xD4)), Margin = new Thickness(0, 0, 0, 12),
        });
        var box = new TextBox
        {
            MaxLength = maxLength, FontSize = 13, Padding = new Thickness(8, 5, 8, 5), BorderThickness = new Thickness(0),
            Background = new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF)), Foreground = Brushes.White,
            CaretBrush = Brushes.White,
        };
        panel.Children.Add(box);
        var error = new TextBlock
        {
            Foreground = accent, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0),
            Visibility = Visibility.Collapsed,
        };
        panel.Children.Add(error);
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0),
        };
        var later = new Button
        {
            Content = cancelLabel, Padding = new Thickness(14, 5, 14, 5), Margin = new Thickness(0, 0, 8, 0),
            Background = new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)), Foreground = Brushes.White,
            BorderThickness = new Thickness(0), Cursor = Cursors.Hand, IsCancel = true,
        };
        var ok = new Button
        {
            Content = saveLabel, Padding = new Thickness(14, 5, 14, 5), Background = accent,
            Foreground = Brushes.White, BorderThickness = new Thickness(0), Cursor = Cursors.Hand, IsDefault = true,
        };
        buttons.Children.Add(later);
        buttons.Children.Add(ok);
        panel.Children.Add(buttons);
        dialog.Content = panel;

        string? saved = null;
        ok.Click += async (_, _) =>
        {
            var name = box.Text.Trim();
            if (name.Length == 0) return;
            ok.IsEnabled = false;
            var problem = await save(name);
            ok.IsEnabled = true;
            if (problem != null)
            {
                error.Text = problem;
                error.Visibility = Visibility.Visible;
                return;
            }
            saved = name;
            dialog.Close();
        };
        dialog.Loaded += (_, _) => box.Focus();
        dialog.ShowDialog();
        return saved;
    }
}
