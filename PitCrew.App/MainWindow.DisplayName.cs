using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using PitCrewSharp.Services;

using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.App;

/// <summary>
/// The display name (15 Oct 2026): the account name stays the unique login name; the display name is what other players see
/// (community, chat, voice, leaderboards) and what Fred and Ed say instead of the game's driver name (the Steam or profile
/// name). It can be anything, also a name someone else uses. Kept in the profile's settings too, so the commentary has it
/// without the server.
/// </summary>
public partial class MainWindow
{
    private const string DisplayNameSetting = "display_name";

    /// <summary>The name PitCrew put in the box: only a name typed over it is sent (MainWindow.AutoSave).</summary>
    private string _displayNameShown = "";

    /// <summary>After a login (or a start with saved credentials): the saved name at once, then the server's.</summary>
    private async Task LoadDisplayNameAsync()
    {
        ApplyDisplayName(_localStore.GetCoachSetting(DisplayNameSetting) ?? "");
        if (await _apiClient.RefreshDisplayNameAsync() is { } fromServer)
            ApplyDisplayName(fromServer);
    }

    /// <summary>The name in the box, in the commentary, and in this profile's settings.</summary>
    private void ApplyDisplayName(string name)
    {
        name = name.Trim();
        DisplayNameBox.Text = name;
        _displayNameShown = name;
        DisplayNameBox.ToolTip = string.IsNullOrEmpty(name) ? _apiClient.Username : null;
        _coachingEngine.PlayerSpokenName = name;
        if ((_localStore.GetCoachSetting(DisplayNameSetting) ?? "") != name)
            _localStore.SaveCoachSetting(DisplayNameSetting, name);
    }

    private void DisplayNameBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) SaveDisplayNameIfChanged();
    }

    /// <summary>The name in the box to the server and the profile: on Enter, and when the box is left (MainWindow.AutoSave).</summary>
    private async void SaveDisplayName()
    {
        var name = DisplayNameBox.Text.Trim();
        if (name.Contains('@'))
        {
            DisplayNameStatus.Text = L.Get("ui.account.err.display_name_email");
            return;
        }
        DisplayNameStatus.Text = "…";
        var (ok, code, error) = await _apiClient.SetDisplayNameAsync(name);
        if (!ok)
        {
            DisplayNameStatus.Text = code is "display_name_email" or "display_name_invalid"
                ? L.Get("ui.account.err." + code)
                : error ?? L.Get("ui.account.rename_offline");
            LogAction("DisplayName", $"refused: {code ?? "offline"}");
            return;
        }
        ApplyDisplayName(_apiClient.DisplayName);
        DisplayNameStatus.Text = L.Get(name.Length > 0 ? "ui.account.display_name_saved" : "ui.account.display_name_cleared");
        LogAction("DisplayName", name.Length > 0 ? "set" : "cleared");
    }

    /// <summary>
    /// The name Jack welcomes the player with (WelcomeBack): the display name, the account name (never an email address, see
    /// account-names-public), or the game's driver name of the last session for a player without an account.
    /// </summary>
    private string WelcomeName()
    {
        string display = (_localStore.GetCoachSetting(DisplayNameSetting) ?? "").Trim();
        if (display.Length > 0) return display;
        if (_apiClient.IsLoggedIn && _apiClient.Username is { Length: > 0 } user && !user.Contains('@')) return user;
        return (_localStore.GetCoachSetting(LocalTelemetryStore.GameDriverNameSetting) ?? "").Trim();
    }

    /// <summary>At start-up: Jack's welcome, from what this profile drove before (read off the UI thread).</summary>
    private async Task SpeakWelcomeAsync()
    {
        PitCrewSharp.Core.Coaching.WelcomeFacts? facts = null;
        try
        {
            string name = WelcomeName();
            if (_localStore.IsInitialized) facts = await Task.Run(() => _localStore.ReadWelcomeFacts(name));
        }
        catch (Exception ex)
        {
            LogAction("Welcome", $"not read: {ex.Message}");
        }
        _coachingEngine.SpeakWelcome(facts);
    }

    /// <summary>At a session start: the game's driver name, for the welcome of a player without an account.</summary>
    private void RememberGameDriverName(string? name)
    {
        name = (name ?? "").Trim();
        if (name.Length == 0 || !_localStore.IsInitialized) return;
        if ((_localStore.GetCoachSetting(LocalTelemetryStore.GameDriverNameSetting) ?? "") != name)
            _localStore.SaveCoachSetting(LocalTelemetryStore.GameDriverNameSetting, name);
    }
}
