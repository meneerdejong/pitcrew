using System;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows;

using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.App;

/// <summary>
/// Connecting Steam (14 Oct 2026). Automobilista 2 uses the Steam name as the driver name online; the PitCrew AMS2 server
/// records each driver's Steam id. Linked, a result on that server belongs to this PitCrew account. The player signs in
/// on Steam itself in the browser (the server checks the answer with Steam); the app only opens the page and shows the
/// result when its window is active again.
/// </summary>
public partial class MainWindow
{
    private bool _steamLinked;
    private bool _steamWaiting;

    private async Task RefreshSteamAsync()
    {
        try
        {
            var name = _apiClient.IsLoggedIn ? await _apiClient.GetSteamNameAsync() : null;
            _steamLinked = name != null;
            SteamStatusText.Text = _steamLinked
                ? L.Get("ui.account.steam_linked", name!.Length > 0 ? name : "Steam")
                : L.Get("ui.account.steam_not_linked");
            SteamLinkButton.Content = L.Get(_steamLinked ? "ui.account.steam_disconnect" : "ui.account.steam_connect");
        }
        catch (Exception ex)
        {
            LogAction("SteamStatusError", ex.Message);
        }
    }

    private async void SteamLink_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_steamLinked)
            {
                if (await _apiClient.UnlinkSteamAsync()) LogAction("Steam", "disconnected");
                await RefreshSteamAsync();
                return;
            }
            var url = await _apiClient.GetSteamLinkUrlAsync(LocalizationService.Instance.CurrentLanguage);
            // The shell opens whatever it is given, a program or a file:// path too: only a web page goes there.
            if (url != null && !IsWebPage(url)) url = null;
            if (url == null)
            {
                ShowChat(L.Get("ui.account.rename_offline"));
                return;
            }
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            LogAction("Steam", "sign-in opened in the browser");
            if (!_steamWaiting)
            {
                _steamWaiting = true;
                Activated += SteamBackInApp;
            }
        }
        catch (Exception ex)
        {
            LogAction("SteamLinkError", ex.Message);
        }
    }

    /// <summary>An https address, or http on this PC (a test server).</summary>
    private static bool IsWebPage(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && string.IsNullOrEmpty(u.UserInfo)
        && (u.Scheme == Uri.UriSchemeHttps || (u.Scheme == Uri.UriSchemeHttp && u.IsLoopback));

    /// <summary>Back in the app after Steam's sign-in in the browser: show whether it is linked now.</summary>
    private async void SteamBackInApp(object? sender, EventArgs e)
    {
        await RefreshSteamAsync();
        if (!_steamLinked) return;   // not yet: keep looking on the next activation
        Activated -= SteamBackInApp;
        _steamWaiting = false;
        LogAction("Steam", "connected");
    }
}
