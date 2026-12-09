using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.App;

/// <summary>
/// A new password: by email on the website (forgot-password.html), or without email (30 October 2026) with a recovery code
/// and the username on the website (recover-code.html). The codes are made here, in the Account tab, after the current
/// password; the admin page can also give a player one code for a day (routes/recovery_code_routes.py).
/// </summary>
public partial class MainWindow
{
    private static string SiteLanguage =>
        L.Lang is "nl" or "en" or "de" or "fr" or "es" or "it" or "pt" or "pl" or "ru" or "ko" or "ja" ? L.Lang : "en";

    private void ForgotPassword_Click(object sender, RoutedEventArgs e) => OpenRecoveryPage("forgot-password.html");

    private void UseRecoveryCode_Click(object sender, RoutedEventArgs e) => OpenRecoveryPage("recover-code.html");

    private void OpenRecoveryPage(string page)
    {
        try
        {
            Process.Start(new ProcessStartInfo($"https://pit.pitcrewdrive.nl/gate/main/{page}?lang={SiteLanguage}")
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            LogAction("PasswordResetBrowserError", ex.Message);
            ShowChat(L.Get("ui.account.reset_browser_failed"));
        }
    }

    /// <summary>The line next to the button: how many codes are left (with the Steam status, after a login).</summary>
    private async Task RefreshRecoveryStatusAsync()
    {
        if (RecoveryStatusText == null) return;
        var left = _apiClient.IsLoggedIn ? await _apiClient.GetRecoveryCodesLeftAsync() : null;
        RecoveryStatusText.Text = left switch
        {
            null => "",
            0 => L.Get("ui.recovery.status_none"),
            _ => L.Get("ui.recovery.status_left", left.Value),
        };
    }

    private async void RecoveryCodes_Click(object sender, RoutedEventArgs e)
    {
        List<string>? codes = null;
        var asked = ShowRoomDialog(L.Get("ui.recovery.make"), L.Get("ui.recovery.ask_password"), L.Get("ui.recovery.make_ok"),
            L.Get("x.cancel"), askName: false, presetName: "-", passwordRequired: true, firstProblem: null,
            submit: async (_, password) =>
            {
                var (made, reason) = await _apiClient.MakeRecoveryCodesAsync(password);
                if (made != null) { codes = made; return null; }
                return L.Get(reason == "recovery_password_wrong" ? "ui.recovery.password_wrong" : "ui.recovery.failed");
            });
        if (!asked || codes == null) return;
        LogAction("RecoveryCodes", $"{codes.Count} made");
        ShowRecoveryCodes(codes);
        await RefreshRecoveryStatusAsync();
    }

    /// <summary>The codes, once: to copy or save. Closing it is the last time they can be seen.</summary>
    private void ShowRecoveryCodes(IReadOnlyList<string> codes)
    {
        var text = string.Join(Environment.NewLine, codes);
        var dialog = new Window
        {
            Title = "PitCrew", Owner = this, Width = 420, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false,
            Topmost = Topmost, Background = new SolidColorBrush(Color.FromRgb(0x14, 0x18, 0x22)), FontFamily = new FontFamily("Segoe UI"),
        };
        var panel = new StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(new TextBlock
        {
            Text = L.Get("ui.recovery.codes_title"), FontSize = 15, FontWeight = FontWeights.Bold, Foreground = Brushes.White,
            Margin = new Thickness(0, 0, 0, 8),
        });
        panel.Children.Add(new TextBlock
        {
            Text = L.Get("ui.recovery.codes_text", _apiClient.Username ?? ""), TextWrapping = TextWrapping.Wrap, FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromRgb(0xC8, 0xCC, 0xD4)), Margin = new Thickness(0, 0, 0, 12),
        });
        panel.Children.Add(new TextBox
        {
            Text = text, IsReadOnly = true, FontFamily = new FontFamily("Consolas"), FontSize = 16, Padding = new Thickness(12, 8, 12, 8),
            Background = new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF)), Foreground = Brushes.White,
            BorderThickness = new Thickness(0), TextAlignment = TextAlignment.Center,
        });
        var status = new TextBlock { FontSize = 11, Foreground = new SolidColorBrush(Color.FromRgb(0x4E, 0xCD, 0xC4)), Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(status);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        Button Make(string label, bool primary) => new()
        {
            Content = label, Padding = new Thickness(14, 5, 14, 5), Margin = new Thickness(8, 0, 0, 0), Cursor = Cursors.Hand,
            Background = primary ? new SolidColorBrush(Color.FromRgb(0xE6, 0x39, 0x46)) : new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)),
            Foreground = Brushes.White, BorderThickness = new Thickness(0),
        };
        var copy = Make(L.Get("ui.recovery.copy"), false);
        var save = Make(L.Get("ui.recovery.save"), false);
        var done = Make(L.Get("ui.recovery.done"), true);
        copy.Click += (_, _) =>
        {
            try { Clipboard.SetText(text); status.Text = L.Get("ui.recovery.copied"); }
            catch (Exception ex) { status.Text = ex.Message; }
        };
        save.Click += (_, _) =>
        {
            var file = new Microsoft.Win32.SaveFileDialog { FileName = "PitCrew recovery codes.txt", Filter = "Text|*.txt" };
            if (file.ShowDialog(dialog) != true) return;
            try
            {
                File.WriteAllText(file.FileName, $"PitCrew - {_apiClient.Username}{Environment.NewLine}{text}{Environment.NewLine}");
                status.Text = L.Get("ui.recovery.saved", file.FileName);
            }
            catch (Exception ex) { status.Text = ex.Message; }
        };
        done.Click += (_, _) => dialog.Close();
        buttons.Children.Add(copy);
        buttons.Children.Add(save);
        buttons.Children.Add(done);
        panel.Children.Add(buttons);
        dialog.Content = panel;
        dialog.ShowDialog();
    }
}
