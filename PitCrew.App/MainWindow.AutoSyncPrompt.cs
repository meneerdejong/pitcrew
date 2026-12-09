using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.App;

/// <summary>
/// Auto-sync was off unless the player found the box in the settings: 44 players raced with PitCrew running and not one
/// of their sessions reached the server (the data assessment of 17 Oct 2026, Docs/DATA-ASSESSMENT-2026-10-17.md). So
/// after a login a player with auto-sync off is asked once, and the answer becomes the setting. Yes also sends the
/// sessions recorded so far.
/// </summary>
public partial class MainWindow
{
    private bool _autoSyncPromptOpen;

    /// <summary>After a login (and after the rename question, so two dialogs never open together): ask once per profile.</summary>
    private void PromptAutoSyncOnce()
    {
        if (_autoSyncPromptOpen || !_apiClient.IsLoggedIn || AutoSyncCheck.IsChecked == true) return;
        if (_localStore.GetCoachSetting("ui_auto_sync_asked") != null) return;
        if (string.Equals(_localStore.GetCoachSetting("ui_auto_sync"), "True", StringComparison.OrdinalIgnoreCase)) return;
        _autoSyncPromptOpen = true;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            try
            {
                LogAction("AutoSyncAsk", "asked");
                bool yes = ShowYesNoDialog(L.Get("ui.sync.ask_title"),
                    L.Get("ui.sync.ask_text", L.Get("x.auto_sync_during_session")),
                    L.Get("ui.sync.ask_yes"), L.Get("ui.sync.ask_no"));
                SaveUiSetting("auto_sync_asked", "True");
                AutoSyncCheck.IsChecked = yes;
                SaveUiSetting("auto_sync", yes.ToString());
                LogAction("AutoSyncAsk", yes ? "yes" : "no");
                if (!yes)
                {
                    ShowChat(L.Get("ui.sync.ask_done_no", L.Get("x.sync_now")));
                    return;
                }
                ShowChat(L.Get("ui.sync.ask_done_yes"));
                if (!_syncInProgress)
                {
                    _ = PerformSyncAsync(silent: true);
                }
            }
            catch (Exception ex)
            {
                LogAction("AutoSyncAskError", ex.Message);
            }
            finally
            {
                _autoSyncPromptOpen = false;
            }
        }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }

    /// <summary>A small question in the style of the name dialog. True for yes; closing the window counts as no.</summary>
    private bool ShowYesNoDialog(string title, string text, string yesLabel, string noLabel)
    {
        var accent = new SolidColorBrush(Color.FromRgb(0xE6, 0x39, 0x46));
        var dialog = new Window
        {
            Title = "PitCrew",
            Owner = this,
            Width = 460,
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
            Text = title, FontSize = 15, FontWeight = FontWeights.Bold, TextWrapping = TextWrapping.Wrap,
            Foreground = Brushes.White, Margin = new Thickness(0, 0, 0, 8),
        });
        panel.Children.Add(new TextBlock
        {
            Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromRgb(0xC8, 0xCC, 0xD4)),
        });
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0),
        };
        var no = new Button
        {
            Content = noLabel, Padding = new Thickness(14, 5, 14, 5), Margin = new Thickness(0, 0, 8, 0),
            Background = new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)), Foreground = Brushes.White,
            BorderThickness = new Thickness(0), Cursor = Cursors.Hand, IsCancel = true,
        };
        var yes = new Button
        {
            Content = yesLabel, Padding = new Thickness(14, 5, 14, 5), Background = accent,
            Foreground = Brushes.White, BorderThickness = new Thickness(0), Cursor = Cursors.Hand, IsDefault = true,
        };
        buttons.Children.Add(no);
        buttons.Children.Add(yes);
        panel.Children.Add(buttons);
        dialog.Content = panel;

        bool answer = false;
        yes.Click += (_, _) => { answer = true; dialog.Close(); };
        dialog.Loaded += (_, _) => yes.Focus();
        dialog.ShowDialog();
        return answer;
    }
}
