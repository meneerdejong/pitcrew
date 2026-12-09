using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.App;

/// <summary>
/// Community > Friends and teams (6 November 2026). A friendship takes two; a team has its own chat and voice room, and being
/// a member is the only key. The server pushes a nudge when something changes for this player (SignalingService OnSocialPush):
/// a line in the HUD, and this tab reloads when it is open.
/// </summary>
public partial class MainWindow
{
    private SocialClient? _socialClient;
    private SocialClient Social => _socialClient ??= new SocialClient(() => _apiClient.BaseUrl, () => _apiClient.AuthToken);

    private List<SocialPlayer> _socialFriends = new();
    private List<FriendRequest> _socialIncoming = new(), _socialOutgoing = new();
    private List<SocialTeam> _socialMyTeams = new();
    private int _socialWaitingFriends, _socialWaitingTeams;
    private readonly HashSet<int> _socialOpenTeams = new();

    private static readonly Brush SocialDim = new SolidColorBrush(Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF));
    private static readonly Brush SocialAccent = new SolidColorBrush(Color.FromRgb(0xE6, 0x39, 0x46));

    private static Button SocialButton(string text, Func<Task> click, bool strong = false)
    {
        var button = new Button
        {
            Content = text, Padding = new Thickness(8, 3, 8, 3), FontSize = 10, Margin = new Thickness(4, 0, 0, 0),
            Background = new SolidColorBrush(strong ? Color.FromArgb(0x30, 0xE6, 0x39, 0x46) : Color.FromArgb(0x20, 0xFF, 0xFF, 0xFF)),
            Foreground = Brushes.White, BorderThickness = new Thickness(0), Cursor = System.Windows.Input.Cursors.Hand
        };
        button.Click += async (_, _) =>
        {
            button.IsEnabled = false;
            try { await click(); }
            finally { button.IsEnabled = true; }
        };
        return button;
    }

    private static TextBlock SocialHeading(string text) => new()
    {
        Text = text, FontSize = 10, FontWeight = FontWeights.Bold, Foreground = SocialAccent, Margin = new Thickness(0, 10, 0, 4)
    };

    private static TextBlock SocialNote(string text) => new()
    {
        Text = text, FontSize = 10, Foreground = SocialDim, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 2)
    };

    /// <summary>One line: text on the left, buttons on the right.</summary>
    private static DockPanel SocialRow(string text, params Button[] buttons)
    {
        var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2), LastChildFill = true };
        var right = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var button in buttons) right.Children.Add(button);
        DockPanel.SetDock(right, Dock.Right);
        row.Children.Add(right);
        row.Children.Add(new TextBlock
        {
            Text = text, Foreground = Brushes.White, FontSize = 11, VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        return row;
    }

    private void SocialSay(string text) => SocialStatusText.Text = text;

    private async Task LoadSocialAsync()
    {
        if (!_apiClient.IsLoggedIn)
        {
            SocialSay(L.Get("ui.social.login_first"));
            SocialFriendsPanel.Children.Clear();
            SocialTeamsPanel.Children.Clear();
            return;
        }
        await Task.WhenAll(LoadSocialFriendsAsync(), LoadSocialTeamsAsync(), LoadSocialPrivacyAsync());
    }

    private bool _socialPrivacyFilling;

    private async Task LoadSocialPrivacyAsync()
    {
        if (await Social.MyPrivacyAsync() is not { } show) return;
        _socialPrivacyFilling = true;
        SocialShowStats.IsChecked = show.GetValueOrDefault("stats", true);
        SocialShowSessions.IsChecked = show.GetValueOrDefault("sessions", true);
        SocialShowTeams.IsChecked = show.GetValueOrDefault("teams", true);
        SocialShowPresets.IsChecked = show.GetValueOrDefault("presets", true);
        _socialPrivacyFilling = false;
    }

    private async void SocialPrivacy_Changed(object sender, RoutedEventArgs e)
    {
        // IsChecked="True" in the XAML fires this while the window is built, before there is an API client (0.8.7 test, 7 Nov 2026)
        if (_socialPrivacyFilling || !IsLoaded || _apiClient?.IsLoggedIn != true) return;
        bool ok = await Social.SetMyPrivacyAsync(new Dictionary<string, bool>
        {
            ["stats"] = SocialShowStats.IsChecked == true, ["sessions"] = SocialShowSessions.IsChecked == true,
            ["teams"] = SocialShowTeams.IsChecked == true, ["presets"] = SocialShowPresets.IsChecked == true
        });
        if (!ok) SocialSay(L.Get("ui.social.failed"));
    }

    /// <summary>A player's page, in its own window. It closes itself after a friend action, so a new look shows the new state.</summary>
    private async Task ShowPlayerAsync(int userId)
    {
        var page = await Social.PlayerAsync(userId);
        if (page == null) { ShowChat(L.Get("ui.social.failed")); return; }
        var body = new StackPanel { Margin = new Thickness(16) };
        var window = new Window
        {
            Title = page.Name, Owner = this, Width = 460, Height = 560, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = new SolidColorBrush(Color.FromRgb(0x14, 0x18, 0x28)), Foreground = Brushes.White,
            Content = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = body }
        };
        body.Children.Add(new TextBlock { Text = page.Name, FontSize = 18, FontWeight = FontWeights.Bold, Foreground = Brushes.White });
        if (DateTime.TryParse(page.Since, out var since))
            body.Children.Add(SocialNote(L.Get("ui.profile.member_since", since.ToString("d", L.Culture))));

        var actions = new WrapPanel { Margin = new Thickness(-4, 6, 0, 0) };
        Func<Task> done = async () => { window.Close(); if (SocialTabShown) await LoadSocialFriendsAsync(); };
        if (page.Relation == "none")
            actions.Children.Add(SocialButton(L.Get("ui.social.add_friend"), async () =>
            {
                ShowChat(await Social.AskFriendAsync(page.Id) == null ? L.Get("ui.social.failed") : L.Get("ui.social.request_sent"));
                await done();
            }, strong: true));
        if (page.Relation == "received")
            actions.Children.Add(SocialButton(L.Get("ui.social.accept"), async () =>
            {
                ShowChat(await Social.AcceptFriendAsync(page.RequestId) ? L.Get("ui.social.now_friends") : L.Get("ui.social.failed"));
                await done();
            }, strong: true));
        if (page.Relation is "received" or "sent")
            actions.Children.Add(SocialButton(L.Get(page.Relation == "sent" ? "ui.social.cancel" : "ui.social.decline"), async () =>
            {
                await Social.DropFriendRequestAsync(page.RequestId);
                await done();
            }));
        if (page.Relation != "self")
            actions.Children.Add(SocialButton(L.Get("ui.social.message"), async () =>
            {
                window.Close();
                ChatSubTab_Click(ChatSubTabText, new RoutedEventArgs());
                await OpenDmAsync(page.Id, page.Name);
            }));
        body.Children.Add(actions);

        string hidden = L.Get("ui.profile.hidden");
        body.Children.Add(SocialHeading(L.Get("ui.profile.stats")));
        if (page.Stats == null) body.Children.Add(SocialNote(hidden));
        else foreach (var (key, value) in page.Stats) body.Children.Add(SocialRow($"{L.Get("ui.profile." + key)}: {value}"));

        body.Children.Add(SocialHeading(L.Get("ui.profile.teams")));
        if (page.Teams == null) body.Children.Add(SocialNote(hidden));
        else foreach (var team in page.Teams) body.Children.Add(SocialRow(team));

        body.Children.Add(SocialHeading(L.Get("ui.profile.recent")));
        if (page.SessionsHidden) body.Children.Add(SocialNote(hidden));
        else
        {
            var sessions = await _apiClient.GetCommunityUserSessionsAsync(userId);
            int shown = 0;
            if (sessions is { } answer && answer.TryGetProperty("sessions", out var list))
                foreach (var session in list.EnumerateArray().Take(10))
                {
                    string Field(string name) => session.TryGetProperty(name, out var v) ? v.ToString() : "";
                    body.Children.Add(SocialRow($"{Field("track_name")} · {Field("car_name")}"));
                    shown++;
                }
            if (shown == 0) body.Children.Add(SocialNote(L.Get("ui.profile.no_sessions")));
        }

        body.Children.Add(SocialHeading(L.Get("ui.profile.presets")));
        if (page.Presets == null) body.Children.Add(SocialNote(hidden));
        else foreach (var preset in page.Presets) body.Children.Add(SocialRow(preset));
        window.Show();
    }

    private async Task LoadSocialFriendsAsync()
    {
        var friends = await Social.FriendsAsync();
        var requests = await Social.FriendRequestsAsync();
        if (friends == null || requests == null) { SocialSay(L.Get("ui.social.failed")); return; }
        _socialFriends = friends;
        _socialIncoming = requests.Incoming;
        _socialOutgoing = requests.Outgoing;
        _socialWaitingFriends = requests.Incoming.Count;
        ShowSocialWaiting();

        var panel = SocialFriendsPanel;
        panel.Children.Clear();
        if (requests.Incoming.Count + requests.Outgoing.Count > 0) panel.Children.Add(SocialHeading(L.Get("ui.social.requests")));
        foreach (var r in requests.Incoming)
        {
            panel.Children.Add(SocialRow($"{r.Name} · {L.Get("ui.social.wants_friend")}",
                SocialButton(L.Get("ui.social.accept"), async () =>
                {
                    SocialSay(await Social.AcceptFriendAsync(r.Id) ? L.Get("ui.social.now_friends") : L.Get("ui.social.failed"));
                    await LoadSocialFriendsAsync();
                }, strong: true),
                SocialButton(L.Get("ui.social.decline"), async () =>
                {
                    await Social.DropFriendRequestAsync(r.Id);
                    await LoadSocialFriendsAsync();
                })));
        }
        foreach (var r in requests.Outgoing)
        {
            panel.Children.Add(SocialRow(L.Get("ui.social.waiting_for", r.Name),
                SocialButton(L.Get("ui.social.cancel"), async () =>
                {
                    await Social.DropFriendRequestAsync(r.Id);
                    await LoadSocialFriendsAsync();
                })));
        }

        panel.Children.Add(SocialHeading(L.Get("ui.social.friends")));
        if (friends.Count == 0) panel.Children.Add(SocialNote(L.Get("ui.social.no_friends")));
        foreach (var f in friends)
        {
            panel.Children.Add(SocialRow((f.Online ? "🟢 " : "⚪ ") + f.Name,
                SocialButton(L.Get("ui.profile.open"), () => ShowPlayerAsync(f.Id)),
                SocialButton(L.Get("ui.social.message"), async () =>
                {
                    ChatSubTab_Click(ChatSubTabText, new RoutedEventArgs());
                    await OpenDmAsync(f.Id, f.Name);
                }),
                SocialButton(L.Get("ui.social.remove"), async () =>
                {
                    if (!SocialConfirm(L.Get("ui.social.remove_sure", f.Name))) return;
                    await Social.RemoveFriendAsync(f.Id);
                    await LoadSocialFriendsAsync();
                })));
        }
    }

    private static bool SocialConfirm(string text) =>
        MessageBox.Show(text, "PitCrew", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;

    private async void SocialFindPlayer_Click(object sender, RoutedEventArgs e)
    {
        string text = SocialFindPlayerBox.Text.Trim();
        SocialFoundPlayersPanel.Children.Clear();
        if (text.Length < 2 || !_apiClient.IsLoggedIn) return;
        var found = await Social.FindPlayersAsync(text);
        if (found == null) { SocialSay(L.Get("ui.social.failed")); return; }
        if (found.Count == 0) SocialFoundPlayersPanel.Children.Add(SocialNote(L.Get("ui.social.no_results")));
        foreach (var player in found)
        {
            SocialFoundPlayersPanel.Children.Add(SocialRow(player.Name,
                SocialButton(L.Get("ui.profile.open"), () => ShowPlayerAsync(player.Id)),
                SocialRelationButton(player)));
        }
    }

    /// <summary>What a found player is to this player, as the website's search shows it: one action, or a plain label.</summary>
    private Button SocialRelationButton(SocialPlayer player)
    {
        static Button Label(Button b) { b.IsEnabled = false; return b; }
        if (_socialFriends.Any(f => f.Id == player.Id)) return Label(SocialButton(L.Get("ui.social.is_friend"), () => Task.CompletedTask));
        if (_socialIncoming.FirstOrDefault(r => r.UserId == player.Id) is { } incoming)
            return SocialButton(L.Get("ui.social.accept"), async () =>
            {
                SocialSay(await Social.AcceptFriendAsync(incoming.Id) ? L.Get("ui.social.now_friends") : L.Get("ui.social.failed"));
                await LoadSocialFriendsAsync();
            }, strong: true);
        if (_socialOutgoing.Any(r => r.UserId == player.Id)) return Label(SocialButton(L.Get("ui.social.sent"), () => Task.CompletedTask));
        return SocialButton(L.Get("ui.social.add_friend"), async () =>
        {
            var status = await Social.AskFriendAsync(player.Id);
            SocialSay(status == null ? L.Get("ui.social.failed")
                : status == "friends" ? L.Get("ui.social.now_friends") : L.Get("ui.social.request_sent"));
            await LoadSocialFriendsAsync();
        }, strong: true);
    }

    /// <summary>Requests waiting for this player's yes: on the Community tab and on its Players and teams tab.</summary>
    private void ShowSocialWaiting()
    {
        int waiting = _socialWaitingFriends + _socialWaitingTeams;
        SocialWaitingBadge.Visibility = waiting > 0 ? Visibility.Visible : Visibility.Collapsed;
        SocialWaitingText.Text = waiting > 99 ? "99+" : waiting.ToString();
        ShowChatUnread(_chatUnreadTotal);
    }

    private async Task LoadSocialTeamsAsync()
    {
        var mine = await Social.MyTeamsAsync();
        if (mine == null) { SocialSay(L.Get("ui.social.failed")); return; }
        _socialMyTeams = mine.Teams;
        _socialWaitingTeams = mine.Waiting.Count;
        ShowSocialWaiting();

        var panel = SocialTeamsPanel;
        panel.Children.Clear();
        if (mine.Waiting.Count > 0) panel.Children.Add(SocialHeading(L.Get("ui.social.requests")));
        foreach (var w in mine.Waiting)
        {
            string line = w.Kind == "invite" ? L.Get("ui.social.invited_you", w.TeamName) : L.Get("ui.social.wants_in", w.Name, w.TeamName);
            panel.Children.Add(SocialRow(line,
                SocialButton(L.Get("ui.social.accept"), async () =>
                {
                    if (!await Social.AcceptTeamAsync(w.Id)) SocialSay(L.Get("ui.social.failed"));
                    await LoadSocialTeamsAsync();
                }, strong: true),
                SocialButton(L.Get("ui.social.decline"), async () =>
                {
                    await Social.DropTeamInviteAsync(w.Id);
                    await LoadSocialTeamsAsync();
                })));
        }

        panel.Children.Add(SocialHeading(L.Get("ui.social.my_teams")));
        if (mine.Teams.Count == 0) panel.Children.Add(SocialNote(L.Get("ui.social.no_teams")));
        foreach (var team in mine.Teams) panel.Children.Add(SocialTeamCard(team));
    }

    private UIElement SocialTeamCard(SocialTeam team)
    {
        bool owner = team.OwnerId == _apiClient.UserId;
        var card = new StackPanel { Margin = new Thickness(0, 2, 0, 8) };
        card.Children.Add(new TextBlock
        {
            Text = L.Get("ui.social.team_line", team.Name, team.Members, team.Owner), Foreground = Brushes.White, FontSize = 11, FontWeight = FontWeights.SemiBold
        });
        if (team.Description.Length > 0) card.Children.Add(SocialNote(team.Description));

        var actions = new WrapPanel { Margin = new Thickness(-4, 4, 0, 0) };
        actions.Children.Add(SocialButton(L.Get("ui.social.team_chat"), async () =>
        {
            ChatSubTab_Click(ChatSubTabText, new RoutedEventArgs());
            _pendingDmUserId = 0;
            _activeChatConversationId = team.ConversationId;
            _activeChatPartnerName = team.Name;
            await LoadChatMessagesAsync(team.ConversationId, team.Name);
        }, strong: true));
        actions.Children.Add(SocialButton(L.Get("ui.social.voice"), async () =>
        {
            if (await Social.TeamVoiceAsync(team.Id) is not { } room) { SocialSay(L.Get("ui.social.failed")); return; }
            ChatSubTab_Click(ChatSubTabVoice, new RoutedEventArgs());
            await JoinVoiceRoomAsync(room.ChannelId, room.Name, teamRoom: true);
        }, strong: true));
        actions.Children.Add(SocialButton(L.Get("ui.social.members"), async () =>
        {
            if (!_socialOpenTeams.Add(team.Id)) _socialOpenTeams.Remove(team.Id);
            await LoadSocialTeamsAsync();
        }));
        actions.Children.Add(owner
            ? SocialButton(L.Get("ui.social.delete_team"), async () =>
            {
                if (!SocialConfirm(L.Get("ui.social.delete_sure", team.Name))) return;
                if (!await Social.DeleteTeamAsync(team.Id)) SocialSay(L.Get("ui.social.failed"));
                await LoadSocialTeamsAsync();
            })
            : SocialButton(L.Get("ui.social.leave"), async () =>
            {
                if (!SocialConfirm(L.Get("ui.social.leave_sure", team.Name))) return;
                if (!await Social.LeaveAsync(team.Id)) SocialSay(L.Get("ui.social.failed"));
                await LoadSocialTeamsAsync();
            }));
        card.Children.Add(actions);

        // The owner invites a friend straight from the card, as on the website
        if (owner && _socialFriends.Count > 0)
        {
            var pick = new ComboBox { FontSize = 10, MinWidth = 160, DisplayMemberPath = nameof(SocialPlayer.Name), ItemsSource = _socialFriends };
            var line = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
            line.Children.Add(new TextBlock { Text = L.Get("ui.social.invite_friend"), Foreground = SocialDim, FontSize = 10, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
            line.Children.Add(pick);
            line.Children.Add(SocialButton(L.Get("ui.social.invite"), async () =>
            {
                if (pick.SelectedItem is not SocialPlayer friend) return;
                SocialSay(await Social.InviteAsync(team.Id, friend.Id) ? L.Get("ui.social.invited") : L.Get("ui.social.failed"));
            }, strong: true));
            card.Children.Add(line);
        }

        if (_socialOpenTeams.Contains(team.Id))
        {
            var members = new StackPanel { Margin = new Thickness(10, 4, 0, 0) };
            card.Children.Add(members);
            _ = FillSocialMembersAsync(team, owner, members);
        }
        return new Border { Background = new SolidColorBrush(Color.FromArgb(0x10, 0xFF, 0xFF, 0xFF)), CornerRadius = new CornerRadius(6), Padding = new Thickness(8), Margin = new Thickness(0, 0, 0, 6), Child = card };
    }

    private async Task FillSocialMembersAsync(SocialTeam team, bool owner, StackPanel panel)
    {
        var members = await Social.TeamMembersAsync(team.Id);
        if (members == null) return;
        foreach (var member in members)
        {
            var buttons = owner && member.Id != _apiClient.UserId
                ? new[] { SocialButton(L.Get("ui.social.remove"), async () =>
                    {
                        if (!SocialConfirm(L.Get("ui.social.remove_member_sure", member.Name, team.Name))) return;
                        await Social.RemoveMemberAsync(team.Id, member.Id);
                        await LoadSocialTeamsAsync();
                    }) }
                : Array.Empty<Button>();
            panel.Children.Add(SocialRow(member.Name, new[] { SocialButton(L.Get("ui.profile.open"), () => ShowPlayerAsync(member.Id)) }.Concat(buttons).ToArray()));
        }
    }

    private async void SocialCreateTeam_Click(object sender, RoutedEventArgs e)
    {
        string name = SocialTeamNameBox.Text.Trim();
        if (name.Length == 0 || !_apiClient.IsLoggedIn) return;
        string problem = await Social.CreateTeamAsync(name, SocialTeamDescriptionBox.Text.Trim());
        if (problem.Length > 0)
        {
            SocialSay(problem == "name_taken" ? L.Get("ui.social.name_taken") : L.Get("ui.social.failed"));
            return;
        }
        SocialTeamNameBox.Text = SocialTeamDescriptionBox.Text = "";
        SocialSay(L.Get("ui.social.team_made", name));
        await LoadSocialTeamsAsync();
    }

    private async void SocialFindTeam_Click(object sender, RoutedEventArgs e)
    {
        SocialFoundTeamsPanel.Children.Clear();
        if (!_apiClient.IsLoggedIn) return;
        var found = await Social.FindTeamsAsync(SocialFindTeamBox.Text.Trim());
        if (found == null) { SocialSay(L.Get("ui.social.failed")); return; }
        if (found.Count == 0) SocialFoundTeamsPanel.Children.Add(SocialNote(L.Get("ui.social.no_results")));
        foreach (var team in found)
        {
            bool member = _socialMyTeams.Any(t => t.Id == team.Id);
            var join = member
                ? SocialButton(L.Get("ui.social.member"), () => Task.CompletedTask)
                : SocialButton(L.Get("ui.social.join"), async () =>
                {
                    var status = await Social.JoinTeamAsync(team.Id);
                    SocialSay(status == null ? L.Get("ui.social.failed") : status == "member" ? L.Get("ui.social.joined") : L.Get("ui.social.join_sent"));
                    await LoadSocialTeamsAsync();
                }, strong: true);
            join.IsEnabled = !member;
            SocialFoundTeamsPanel.Children.Add(SocialRow(L.Get("ui.social.team_line", team.Name, team.Members, team.Owner), join));
        }
    }

    private bool SocialTabShown => IsCommunityTabShown() && ChatSubContent_Social.Visibility == Visibility.Visible;

    /// <summary>The server's nudge: what changed for this player.</summary>
    private void OnSocialPushed(string kind, JsonElement data)
    {
        switch (kind)
        {
            case "friend_changed":
                bool friends = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("status", out var status) && status.GetString() == "friends";
                ShowChat(L.Get(friends ? "ui.social.push_friends" : "ui.social.push_request"));
                break;
            case "team_changed":
                ShowChat(L.Get("ui.social.push_team"));
                break;
        }
        if (SocialTabShown) _ = LoadSocialAsync();
        else _ = RefreshSocialWaitingAsync();
    }

    private async Task RefreshSocialWaitingAsync()
    {
        if (!_apiClient.IsLoggedIn) return;
        if (await Social.FriendRequestsAsync() is { } requests) { _socialIncoming = requests.Incoming; _socialOutgoing = requests.Outgoing; _socialWaitingFriends = requests.Incoming.Count; }
        if (await Social.MyTeamsAsync() is { } teams) { _socialMyTeams = teams.Teams; _socialWaitingTeams = teams.Waiting.Count; }
        ShowSocialWaiting();
    }

    /// <summary>Once after the start: what came in while the app was closed.</summary>
    private async Task CheckSocialWaitingAsync()
    {
        if (!_apiClient.IsLoggedIn) return;
        await RefreshSocialWaitingAsync();
        int waiting = _socialWaitingFriends + _socialWaitingTeams;
        if (waiting > 0) ShowChat(L.Get("ui.social.waiting_count", waiting));
    }
}
