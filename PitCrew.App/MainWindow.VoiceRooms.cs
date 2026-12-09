using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

using RoomAccess = PitCrewSharp.Services.PitCrewApiClient.RoomAccess;

namespace PitCrewSharp.App;

/// <summary>
/// Voice rooms beyond the open ones (owner, 26 Oct 2026): team rooms with a password, and one click to go from the open
/// race room (or the PitCrew Lobby) to the team room and back. The last team room is remembered, its password encrypted
/// for this Windows user (TeamRoomMemory). The password goes to the server once per room over HTTPS; the server keeps a hash.
/// </summary>
public partial class MainWindow
{
    /// <summary>A room in the channel list, for the click.</summary>
    private sealed record VoiceRoomTag(int Id, string Name, bool Locked, bool Unlocked);

    private TeamRoomMemory? _teamRoomMemory;
    private TeamRoomMemory TeamRooms => _teamRoomMemory ??= new TeamRoomMemory(
        key => _localStore.GetCoachSetting(key),
        (key, value) => _localStore.SaveCoachSetting(key, value));

    private static string RoomIcon(bool locked, bool race) => locked ? "🔒" : race ? "🏁" : "🔊";

    /// <summary>What a refused password means, in the driver's language.</summary>
    private static string RoomAccessText(RoomAccess access) => access switch
    {
        RoomAccess.WrongPassword => L.Get("ui.voice.wrong_password"),
        RoomAccess.TooManyTries => L.Get("ui.voice.too_many_tries"),
        _ => L.Get("ui.voice.room_failed"),
    };

    /// <summary>
    /// One click: into the team room, beside the room you are in; in it, out of it again (and into the open room when that was
    /// the only room). Two rooms at once since 10 November 2026: before, the click went from one to the other.
    /// </summary>
    private async void VoiceQuickSwitch_Click(object sender, RoutedEventArgs e)
    {
        if (!_apiClient.IsLoggedIn)
        {
            SetVoiceStatus(L.Get("ui.voice.login_first"));
            return;
        }
        LogAction("VoiceQuickSwitch", _voiceChatManager.InTeamRoom ? "out of the team room" : "to the team room");
        if (_voiceChatManager.TeamChannelId is int team)
        {
            bool only = !_voiceChatManager.RoomChannelId.HasValue;
            await _voiceChatManager.LeaveChannelAsync(team);
            if (only) await SwitchToPublicRoomAsync();
            UpdateVoiceSubTabState();
            UpdateVoicePeersPanel();
            _ = LoadVoiceChannelListAsync();
        }
        else await SwitchToTeamRoomAsync(choose: false);
    }

    /// <summary>The pencil next to the switch: another team room (name and password), joined at once.</summary>
    private async void VoiceTeamRoomEdit_Click(object sender, RoutedEventArgs e)
    {
        if (!_apiClient.IsLoggedIn)
        {
            SetVoiceStatus(L.Get("ui.voice.login_first"));
            return;
        }
        await SwitchToTeamRoomAsync(choose: true);
    }

    private async Task SwitchToPublicRoomAsync()
    {
        var room = await _apiClient.GetPublicRoomAsync();
        if (room.ChannelId is not int id)
        {
            ShowChat(L.Get("ui.voice.room_failed"));
            return;
        }
        await JoinVoiceRoomAsync(id, room.Name, teamRoom: false);
    }

    /// <summary>The remembered team room, or (none, its password changed, or <paramref name="choose"/>) the dialog first.</summary>
    private async Task SwitchToTeamRoomAsync(bool choose)
    {
        var remembered = choose ? null : TeamRooms.Load();
        PitCrewApiClient.VoiceRoomResult? room = null;
        string? problem = null;
        if (remembered is { } known)
        {
            room = await _apiClient.JoinTeamRoomAsync(known.Name, known.Password);
            if (room.Access != RoomAccess.Granted) { problem = RoomAccessText(room.Access); room = null; }
        }
        if (room == null)
        {
            string? chosenName = null, chosenPassword = null;
            var shown = ShowRoomDialog(L.Get("ui.voice.team_room_title"), L.Get("ui.voice.team_room_text"),
                L.Get("ui.voice.team_room_join"), L.Get("ui.voice.new_channel_cancel"),
                askName: true, presetName: remembered?.Name ?? TeamRooms.LastName, passwordRequired: true, firstProblem: problem,
                submit: async (n, p) =>
                {
                    var result = await _apiClient.JoinTeamRoomAsync(n, p);
                    if (result.Access != RoomAccess.Granted) return RoomAccessText(result.Access);
                    room = result;
                    chosenName = n;
                    chosenPassword = p;
                    return null;
                });
            if (!shown || room == null) return;
            TeamRooms.Save(chosenName!, chosenPassword!);
        }
        await JoinVoiceRoomAsync(room.ChannelId!.Value, room.Name, teamRoom: true);
    }

    /// <summary>A locked room clicked in the list: its password first (unless given before), then in.</summary>
    private async Task JoinLockedRoomAsync(VoiceRoomTag room)
    {
        if (!room.Unlocked)
        {
            string? given = null;
            var shown = ShowRoomDialog(L.Get("ui.voice.locked_title", room.Name), L.Get("ui.voice.locked_text"),
                L.Get("ui.voice.team_room_join"), L.Get("ui.voice.new_channel_cancel"),
                askName: false, presetName: room.Name, passwordRequired: true, firstProblem: null,
                submit: async (_, p) =>
                {
                    var access = await _apiClient.UnlockVoiceChannelAsync(room.Id, p);
                    if (access != RoomAccess.Granted) return RoomAccessText(access);
                    given = p;
                    return null;
                });
            if (!shown || given == null) return;
            TeamRooms.Save(room.Name, given);   // the last team room, for the quick switch
        }
        await JoinVoiceRoomAsync(room.Id, room.Name, teamRoom: true);
    }

    /// <summary>The quick-switch button says where a click goes; the pencil is there once a team room is known.</summary>
    private void UpdateVoiceQuickSwitch()
    {
        if (VoiceQuickSwitchBtn == null || _voiceChatManager == null) return;
        if (_voiceChatManager.InTeamRoom)
        {
            VoiceQuickSwitchBtn.Content = L.Get("ui.voice.leave_team_room");
            VoiceQuickSwitchBtn.ToolTip = L.Get("ui.voice.leave_team_room_tip");
        }
        else
        {
            var name = TeamRooms.LastName;
            VoiceQuickSwitchBtn.Content = name == null ? L.Get("ui.voice.switch_to_team") : L.Get("ui.voice.switch_to_team_named", name);
            VoiceQuickSwitchBtn.ToolTip = L.Get("ui.voice.switch_to_team_tip");
        }
    }

    /// <summary>
    /// The dialog for a room: its name (when <paramref name="askName"/>) and a password, hidden as typed. <paramref name="submit"/>
    /// returns null when it worked, else the reason, and the dialog stays open. Returns false for "Cancel".
    /// </summary>
    private bool ShowRoomDialog(string title, string text, string okLabel, string cancelLabel, bool askName, string? presetName,
        bool passwordRequired, string? firstProblem, Func<string, string, Task<string?>> submit)
    {
        var accent = new SolidColorBrush(Color.FromRgb(0xE6, 0x39, 0x46));
        var fieldBackground = new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF));
        var label = new SolidColorBrush(Color.FromRgb(0xC8, 0xCC, 0xD4));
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
            Text = title, FontSize = 15, FontWeight = FontWeights.Bold, TextWrapping = TextWrapping.Wrap,
            Foreground = Brushes.White, Margin = new Thickness(0, 0, 0, 8),
        });
        panel.Children.Add(new TextBlock
        {
            Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = label, Margin = new Thickness(0, 0, 0, 12),
        });
        var nameBox = new TextBox
        {
            MaxLength = 100, FontSize = 13, Padding = new Thickness(8, 5, 8, 5), BorderThickness = new Thickness(0),
            Background = fieldBackground, Foreground = Brushes.White, CaretBrush = Brushes.White, Text = presetName ?? "",
        };
        if (askName)
        {
            panel.Children.Add(new TextBlock { Text = L.Get("ui.voice.room_name"), FontSize = 11, Foreground = label, Margin = new Thickness(0, 0, 0, 3) });
            panel.Children.Add(nameBox);
        }
        var passwordBox = new PasswordBox
        {
            MaxLength = 128, FontSize = 13, Padding = new Thickness(8, 5, 8, 5), BorderThickness = new Thickness(0),
            Background = fieldBackground, Foreground = Brushes.White, CaretBrush = Brushes.White,
        };
        panel.Children.Add(new TextBlock
        {
            Text = L.Get(passwordRequired ? "ui.voice.room_password" : "ui.voice.room_password_optional"),
            FontSize = 11, Foreground = label, Margin = new Thickness(0, askName ? 10 : 0, 0, 3),
        });
        panel.Children.Add(passwordBox);
        var error = new TextBlock
        {
            Foreground = accent, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0),
            Text = firstProblem ?? "", Visibility = firstProblem == null ? Visibility.Collapsed : Visibility.Visible,
        };
        panel.Children.Add(error);
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0),
        };
        var cancel = new Button
        {
            Content = cancelLabel, Padding = new Thickness(14, 5, 14, 5), Margin = new Thickness(0, 0, 8, 0),
            Background = new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)), Foreground = Brushes.White,
            BorderThickness = new Thickness(0), Cursor = Cursors.Hand, IsCancel = true,
        };
        var ok = new Button
        {
            Content = okLabel, Padding = new Thickness(14, 5, 14, 5), Background = accent,
            Foreground = Brushes.White, BorderThickness = new Thickness(0), Cursor = Cursors.Hand, IsDefault = true,
        };
        buttons.Children.Add(cancel);
        buttons.Children.Add(ok);
        panel.Children.Add(buttons);
        dialog.Content = panel;

        bool done = false;
        ok.Click += async (_, _) =>
        {
            var name = nameBox.Text.Trim();
            var password = passwordBox.Password;
            if (name.Length == 0) return;
            void Show(string problem) { error.Text = problem; error.Visibility = Visibility.Visible; }
            if ((passwordRequired || password.Length > 0) && password.Trim().Length < MinRoomPassword)
            {
                Show(L.Get("ui.voice.password_too_short", MinRoomPassword));
                return;
            }
            ok.IsEnabled = false;
            var problem = await submit(name, password);
            ok.IsEnabled = true;
            if (problem != null)
            {
                Show(problem);
                passwordBox.SelectAll();
                return;
            }
            done = true;
            dialog.Close();
        };
        dialog.Loaded += (_, _) =>
        {
            if (askName && nameBox.Text.Length == 0) nameBox.Focus();
            else passwordBox.Focus();
        };
        dialog.ShowDialog();
        passwordBox.Clear();
        return done;
    }

    /// <summary>The server's minimum (routes/voice_routes.py MIN_ROOM_PASSWORD), checked here first.</summary>
    private const int MinRoomPassword = 4;
}
