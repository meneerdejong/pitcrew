using System;
using System.Collections.Generic;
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
/// Account: gegevens downloaden, account verwijderen, en wat er gebeurt als de
/// server zegt dat het account niet meer bestaat.
///
/// De privacyverklaring belooft dat je je gegevens kunt inzien en je account
/// kunt verwijderen "inclusief alle bijbehorende data". De server wist sinds
/// 0.8.0 echt; dit is de kant van de app: dezelfde knoppen als op de website,
/// plus opruimen wat er op deze pc van het account staat.
/// </summary>
public partial class MainWindow
{
    private bool _accountActionBusy;

    /// <summary>Terug naar de gedeelde, anonieme opslag. Gebruikt door uitloggen,
    /// verwijderen en een account dat op de server verdwenen is.</summary>
    private void SwitchToAnonymousStorage(bool profileInvalidated = false)
    {
        if (!profileInvalidated) InvalidateProfileOperations();
        _credentialsPath = IOPath.Combine(_pitcrewFolder, "credentials.json");
        _aiSettingsPath = IOPath.Combine(_pitcrewFolder, "ai_settings.json");
        _offlineCoaching = null;   // another database: its reports and cache are another driver's
        _localStore.Initialize(); // Re-init with default shared DB
        UpdateLoginUI(false, null);
        UpdateSettingsInfo();
        if (IsLoaded) _ = ReloadProfileSettingsAsync();
    }

    // ─── Account bestaat niet meer ────────────────────────────────────────

    /// <summary>
    /// De server weigert het token omdat het account gewist of geblokkeerd is.
    /// Uitloggen en de opgeslagen inlog weggooien, anders probeert de app bij elke
    /// start opnieuw met een token dat nooit meer werkt. Lokale sessies blijven
    /// staan: een blokkade is geen verwijdering, en wie zelf verwijdert via de
    /// website kan zijn lokale gegevens hier nog bewaren of weggooien.
    /// </summary>
    private void OnAccountGone(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            try
            {
                LogAction("AccountGone");
                HandleForcedSignOut(L.Get("ui.account.gone"));
            }
            catch (Exception ex)
            {
                LogAction("AccountGoneError", ex.Message);
            }
        });
    }

    // ─── Gegevens downloaden ──────────────────────────────────────────────

    private async void ExportMyData_Click(object sender, RoutedEventArgs e)
    {
        if (!_apiClient.IsLoggedIn || _accountActionBusy) return;
        var button = (Button)sender;
        var originalContent = button.Content;
        try
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog { Title = L.Get("ui.account.export_pick_folder") };
            if (dialog.ShowDialog(this) != true) return;

            // Eigen submap met datum: nooit bestanden van een eerdere export overschrijven.
            var target = IOPath.Combine(dialog.FolderName, L.Get("ui.account.export_folder", DateTime.Now));
            _accountActionBusy = true;
            button.IsEnabled = false;
            LogAction("ExportMyData");

            var progress = new Progress<(int Done, int Total)>(p =>
                button.Content = L.Get("ui.account.export_busy", p.Done, p.Total));
            var result = await _apiClient.ExportMyDataAsync(target, progress);

            ShowChat(result.Success
                ? L.Get("ui.account.export_done", target, result.Sessions)
                : L.Get("ui.account.export_failed", result.Error ?? "?"));
        }
        catch (Exception ex)
        {
            LogAction("ExportMyDataError", ex.Message);
            ShowChat(L.Get("ui.account.export_failed", ex.Message));
        }
        finally
        {
            _accountActionBusy = false;
            button.IsEnabled = true;
            button.Content = originalContent;
        }
    }

    // ─── Account verwijderen ──────────────────────────────────────────────

    private void DeleteAccount_Click(object sender, RoutedEventArgs e)
    {
        if (!_apiClient.IsLoggedIn || _accountActionBusy) return;

        // Tijdens een sessie of sync zou er meteen weer data naar een account gaan
        // dat niet meer bestaat, en staat de lokale database open.
        if (_localStore.CurrentSessionId != 0 || _syncInProgress)
        {
            ShowChat(L.Get("ui.account.delete_session_active"));
            return;
        }

        var username = _apiClient.Username;
        if (string.IsNullOrEmpty(username)) return;
        ShowDeleteAccountDialog(username);
    }

    private void ShowDeleteAccountDialog(string username)
    {
        var red = new SolidColorBrush(Color.FromRgb(0xE6, 0x39, 0x46));
        var dialog = new Window
        {
            Width = 440,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ResizeMode = ResizeMode.NoResize,
            Topmost = Topmost,
            ShowInTaskbar = false
        };

        var panel = new StackPanel { Margin = new Thickness(20) };
        dialog.Content = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x16, 0x16, 0x2B)),
            CornerRadius = new CornerRadius(12),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x60, 0xE6, 0x39, 0x46)),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(10),
            Child = panel,
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                Color = Colors.Black, BlurRadius = 20, ShadowDepth = 0, Opacity = 0.6
            }
        };

        panel.Children.Add(new TextBlock
        {
            Text = $"{L.Get("ui.account.delete_title")} — {username}",
            FontSize = 14, FontWeight = FontWeights.Bold, Foreground = red,
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12)
        });
        panel.Children.Add(new TextBlock
        {
            Text = L.Get("ui.account.delete_explain"),
            FontSize = 12, Foreground = new SolidColorBrush(Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF)),
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 14)
        });
        panel.Children.Add(new TextBlock
        {
            Text = L.Get("ui.account.delete_password"),
            FontSize = 11, Foreground = new SolidColorBrush(Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF)),
            Margin = new Thickness(0, 0, 0, 4)
        });
        var passwordBox = new PasswordBox
        {
            Background = new SolidColorBrush(Color.FromArgb(0x20, 0xFF, 0xFF, 0xFF)),
            Foreground = Brushes.White, CaretBrush = Brushes.White,
            BorderThickness = new Thickness(0), Padding = new Thickness(8, 6, 8, 6), FontSize = 12
        };
        panel.Children.Add(passwordBox);

        var status = new TextBlock
        {
            FontSize = 11, Foreground = red, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed
        };
        panel.Children.Add(status);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0)
        };
        var cancel = new Button
        {
            Content = L.Get("ui.account.delete_cancel"),
            Background = new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)),
            Foreground = Brushes.White, BorderThickness = new Thickness(0),
            Padding = new Thickness(14, 6, 14, 6), Cursor = Cursors.Hand, IsCancel = true
        };
        var confirm = new Button
        {
            Content = L.Get("ui.account.delete_confirm"),
            Background = red, Foreground = Brushes.White, BorderThickness = new Thickness(0),
            Padding = new Thickness(14, 6, 14, 6), Cursor = Cursors.Hand, Margin = new Thickness(8, 0, 0, 0),
            IsEnabled = false
        };
        buttons.Children.Add(cancel);
        buttons.Children.Add(confirm);
        panel.Children.Add(buttons);

        passwordBox.PasswordChanged += (_, _) => confirm.IsEnabled = passwordBox.Password.Length > 0;
        cancel.Click += (_, _) => dialog.Close();
        confirm.Click += async (_, _) =>
        {
            confirm.IsEnabled = false;
            cancel.IsEnabled = false;
            passwordBox.IsEnabled = false;
            status.Foreground = new SolidColorBrush(Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF));
            status.Text = L.Get("ui.account.delete_busy");
            status.Visibility = Visibility.Visible;
            _accountActionBusy = true;
            try
            {
                LogAction("DeleteAccount");
                var result = await _apiClient.DeleteAccountAsync(passwordBox.Password);
                if (!result.Success)
                {
                    status.Foreground = red;
                    status.Text = result.WrongPassword
                        ? L.Get("ui.account.delete_wrong_password")
                        : L.Get("ui.account.delete_failed", result.Error ?? "?");
                    confirm.IsEnabled = true;
                    cancel.IsEnabled = true;
                    passwordBox.IsEnabled = true;
                    passwordBox.Focus();
                    return;
                }

                dialog.Close();
                var cleanupError = RemoveLocalAccountData(username);
                ShowChat(result.Completed ? L.Get("ui.account.deleted") : L.Get("ui.account.deleted_pending"));
                if (cleanupError != null)
                    ShowChat(L.Get("ui.account.local_cleanup_incomplete", cleanupError));
            }
            catch (Exception ex)
            {
                LogAction("DeleteAccountError", ex.Message);
                status.Foreground = red;
                status.Text = L.Get("ui.account.delete_failed", ex.Message);
                cancel.IsEnabled = true;
            }
            finally
            {
                _accountActionBusy = false;
            }
        };

        dialog.Loaded += (_, _) => passwordBox.Focus();
        dialog.ShowDialog();
    }

    /// <summary>
    /// Ruimt op wat er op deze pc van het account staat: de gebruikersmap
    /// (inlog, AI-instellingen, lokale sessiedatabase) en de schermafbeeldingen
    /// uit de gedeelde map die bij deze database horen. Geeft null terug als
    /// alles weg is, anders een korte beschrijving van wat bleef staan.
    /// </summary>
    private string? RemoveLocalAccountData(string username)
    {
        // Eerst de id's lezen, zolang de database van deze gebruiker nog open staat.
        var screenshotIds = _localStore.GetScreenshotIds();

        var usersRoot = IOPath.GetFullPath(IOPath.Combine(_pitcrewFolder, "Users"));
        var folderName = UserFolders.FolderName(username, usersRoot);
        var userFolder = IOPath.GetFullPath(IOPath.Combine(usersRoot, folderName));
        InvalidateProfileOperations();
        _apiClient.Logout();
        SwitchToAnonymousStorage(profileInvalidated: true);
        LocalTelemetryStore.ReleaseFileHandles();

        var problems = new List<string>();

        // Gebruikersnaam komt van de server; nooit buiten de Users-map laten wijzen.
        if (IOPath.GetDirectoryName(userFolder) != usersRoot.TrimEnd(IOPath.DirectorySeparatorChar))
        {
            problems.Add(userFolder);
        }
        else if (Directory.Exists(userFolder))
        {
            try
            {
                Directory.Delete(userFolder, recursive: true);
                UserFolders.RemoveAliasesForFolder(usersRoot, folderName);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LogAction("DeleteAccountLocalError", ex.Message);
                problems.Add(userFolder);
            }
        }

        var failedScreenshots = 0;
        foreach (var id in screenshotIds)
        {
            // Id's zijn GUID's; alles wat daar niet op lijkt is geen bestandsnaam van ons.
            if (!Guid.TryParse(id, out _)) continue;
            try
            {
                var path = _screenshotService.GetScreenshotPath(id);
                if (File.Exists(path)) File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failedScreenshots++;
            }
        }
        if (failedScreenshots > 0)
            problems.Add($"{failedScreenshots} screenshots");

        LogAction("DeleteAccountLocal", $"screenshots={screenshotIds.Count} problems={problems.Count}");
        return problems.Count == 0 ? null : string.Join(", ", problems);
    }
}
