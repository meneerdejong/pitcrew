using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private Action? _socialPushRefresh;
    private Action<bool>? _socialSetVisible;
    private Action<int, int, string>? _socialOpenChat;
    private Action<int, string>? _socialOpenVoice;
    private Action<int>? _socialShowWaiting;
    private int _socialWaitingFriends, _socialWaitingTeams;
    private long _socialFriendWaitingGeneration, _socialTeamWaitingGeneration;

    private void ShowSocialWaiting() => _socialShowWaiting?.Invoke(_socialWaitingFriends + _socialWaitingTeams);

    private async Task RefreshSocialWaitingAsync(CancellationToken token)
    {
        var client = SocialFor(token);
        if (client == null) return;
        var friendsGeneration = ++_socialFriendWaitingGeneration;
        var teamsGeneration = ++_socialTeamWaitingGeneration;
        var friendsTask = client.FriendRequestsAsync();
        var teamsTask = client.MyTeamsAsync();
        await Task.WhenAll(friendsTask, teamsTask);
        if (!Current(token) || token != _profile || token != _host.ProfileToken || _closing) return;
        if (friendsGeneration == _socialFriendWaitingGeneration && friendsTask.Result is { } friends)
            _socialWaitingFriends = friends.Incoming.Count;
        if (teamsGeneration == _socialTeamWaitingGeneration && teamsTask.Result is { } teams)
            _socialWaitingTeams = teams.Waiting.Count;
        ShowSocialWaiting();
    }

    // Capture credentials for the selected profile so a pending request cannot switch accounts.
    private SocialClient? SocialFor(CancellationToken token)
    {
        string? url = null, bearer = null;
        if (!_host.UseProfile(token, h => { if (!h.OfflineMode && h.Api.IsLoggedIn) { url = h.Api.BaseUrl; bearer = h.Api.AuthToken; } }) || url == null) return null;
        return new SocialClient(() => url, () => bearer);
    }

    private Control SocialPage()
    {
        var source = new Views.WindowsSourceLayout(action => _translations.Add(action));
        Action? findPlayer = null, findTeam = null, createTeam = null;
        source.Clicks["SocialFindPlayer_Click"] = () => findPlayer?.Invoke();
        source.Clicks["SocialFindTeam_Click"] = () => findTeam?.Invoke();
        source.Clicks["SocialCreateTeam_Click"] = () => createTeam?.Invoke();
        var page = source.Build("ChatSubContent_Social");
        T Get<T>(string name) where T : Control => (T)source.Named[name];
        var status = Get<TextBlock>("SocialStatusText");
        var friendsPanel = Get<StackPanel>("SocialFriendsPanel"); var teamsPanel = Get<StackPanel>("SocialTeamsPanel");
        var playersFound = Get<StackPanel>("SocialFoundPlayersPanel"); var teamsFound = Get<StackPanel>("SocialFoundTeamsPanel");
        var playerBox = Get<TextBox>("SocialFindPlayerBox"); var teamBox = Get<TextBox>("SocialFindTeamBox");
        var teamName = Get<TextBox>("SocialTeamNameBox"); var description = Get<TextBox>("SocialTeamDescriptionBox");
        List<SocialPlayer> friends = []; List<FriendRequest> incoming = [], outgoing = []; List<SocialTeam> myTeams = []; var expanded = new HashSet<int>(); bool visible = false;
        CancellationToken waitingProfile = default; bool hasWaitingProfile = false;
        long friendsGeneration = 0, teamsGeneration = 0, playersGeneration = 0, searchGeneration = 0;
        bool Valid(CancellationToken token) => Current(token) && token == _profile && token == _host.ProfileToken && !_closing;
        void Say(string key) => status.Text = L.Get(key);
        var privacy = SocialPrivacy(source, Say);
        TextBlock Note(string text) => new() { Text = text, FontSize = 10, Foreground = Brush.Parse("#80ffffff"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3) };
        TextBlock Heading(string key) => new() { Text = L.Get(key), FontSize = 10, FontWeight = FontWeight.Bold, Foreground = Red, Margin = new Thickness(0, 10, 0, 4) };
        Button ActionButton(string key, Func<CancellationToken, Task> action)
        {
            var button = new Button { Content = L.Get(key), FontSize = 10, Padding = new Thickness(8, 3), Margin = new Thickness(3, 0), Background = Brush.Parse("#20ffffff"), Foreground = Brushes.White, BorderThickness = new Thickness(0) };
            button.Click += (_, _) => _ = Guarded(async token => { button.IsEnabled = false; try { await action(token); } finally { button.IsEnabled = true; } });
            return button;
        }
        Control Line(string text, params Button[] buttons)
        {
            var row = new WrapPanel { Margin = new Thickness(0, 3) };
            row.Children.Add(new TextBlock { Text = text, FontSize = 11, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap });
            foreach (var button in buttons) row.Children.Add(button);
            return row;
        }
        async Task<bool> Confirm(string text, CancellationToken token)
        {
            var dialog = new Window { Title = "PitCrew", Width = 480, Height = 220, CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = Navy };
            var yes = new Button { Content = L.Get("ui.linux.continue") }; var no = new Button { Content = L.Get("x.cancel") };
            yes.Click += (_, _) => dialog.Close(true); no.Click += (_, _) => dialog.Close(false);
            dialog.Content = new Border { Padding = new Thickness(22), Child = Stack(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap }, Row(yes, no)) };
            return await dialog.ShowDialog<bool>(this) && Valid(token);
        }
        async Task Friends(CancellationToken token)
        {
            var request = ++friendsGeneration; var waitingRequest = ++_socialFriendWaitingGeneration; var client = SocialFor(token);
            if (client == null) { if (Valid(token)) { friendsPanel.Children.Clear(); Say("ui.social.login_first"); } return; }
            var friendTask = client.FriendsAsync(); var requestTask = client.FriendRequestsAsync();
            await Task.WhenAll(friendTask, requestTask);
            if (!Valid(token) || request != friendsGeneration) return;
            var list = await friendTask; var requests = await requestTask;
            if (list == null || requests == null) { Say("ui.social.failed"); return; }
            friends = list; incoming = requests.Incoming; outgoing = requests.Outgoing;
            if (waitingRequest == _socialFriendWaitingGeneration) { _socialWaitingFriends = incoming.Count; ShowSocialWaiting(); }
            friendsPanel.Children.Clear();
            if (requests.Incoming.Count + requests.Outgoing.Count > 0) friendsPanel.Children.Add(Heading("ui.social.requests"));
            foreach (var r in requests.Incoming)
                friendsPanel.Children.Add(Line(r.Name,
                    ActionButton("ui.social.accept", async t => { var c = SocialFor(t); if (c == null) return; var ok = await c.AcceptFriendAsync(r.Id); if (!Valid(t)) return; Say(ok ? "ui.social.now_friends" : "ui.social.failed"); await Friends(t); }),
                    ActionButton("ui.social.decline", async t => { var c = SocialFor(t); if (c == null) return; var ok = await c.DropFriendRequestAsync(r.Id); if (!Valid(t)) return; if (!ok) Say("ui.social.failed"); await Friends(t); })));
            foreach (var r in requests.Outgoing)
                friendsPanel.Children.Add(Line(L.Get("ui.social.waiting_for", r.Name), ActionButton("ui.social.cancel", async t => { var c = SocialFor(t); if (c == null) return; var ok = await c.DropFriendRequestAsync(r.Id); if (!Valid(t)) return; if (!ok) Say("ui.social.failed"); await Friends(t); })));
            friendsPanel.Children.Add(Heading("ui.social.friends"));
            if (friends.Count == 0) friendsPanel.Children.Add(Note(L.Get("ui.social.no_friends")));
            foreach (var f in friends)
                friendsPanel.Children.Add(Line((f.Online ? "🟢 " : "⚪ ") + f.Name,
                    ActionButton("ui.profile.open", t => ShowSocialPlayerAsync(f.Id, t, Say, Friends)),
                    ActionButton("ui.social.message", t => { if (Valid(t)) _socialOpenChat?.Invoke(0, f.Id, f.Name); return Task.CompletedTask; }),
                    ActionButton("ui.social.remove", async t => { if (!await Confirm(L.Get("ui.social.remove_sure", f.Name), t)) return; var c = SocialFor(t); if (c == null) return; var ok = await c.RemoveFriendAsync(f.Id); if (!Valid(t)) return; if (!ok) Say("ui.social.failed"); await Friends(t); })));
        }
        async Task Teams(CancellationToken token)
        {
            var request = ++teamsGeneration; var waitingRequest = ++_socialTeamWaitingGeneration; var client = SocialFor(token);
            if (client == null) { if (Valid(token)) { teamsPanel.Children.Clear(); Say("ui.social.login_first"); } return; }
            var mine = await client.MyTeamsAsync();
            if (!Valid(token) || request != teamsGeneration) return;
            if (mine == null) { Say("ui.social.failed"); return; }
            myTeams = mine.Teams;
            if (waitingRequest == _socialTeamWaitingGeneration) { _socialWaitingTeams = mine.Waiting.Count; ShowSocialWaiting(); }
            teamsPanel.Children.Clear();
            if (mine.Waiting.Count > 0) teamsPanel.Children.Add(Heading("ui.social.requests"));
            foreach (var w in mine.Waiting)
            {
                var line = w.Kind == "invite" ? L.Get("ui.social.invited_you", w.TeamName) : L.Get("ui.social.wants_in", w.Name, w.TeamName);
                teamsPanel.Children.Add(Line(line,
                    ActionButton("ui.social.accept", async t => { var c = SocialFor(t); if (c == null) return; var ok = await c.AcceptTeamAsync(w.Id); if (!Valid(t)) return; if (!ok) Say("ui.social.failed"); await Teams(t); }),
                    ActionButton("ui.social.decline", async t => { var c = SocialFor(t); if (c == null) return; var ok = await c.DropTeamInviteAsync(w.Id); if (!Valid(t)) return; if (!ok) Say("ui.social.failed"); await Teams(t); })));
            }
            teamsPanel.Children.Add(Heading("ui.social.my_teams"));
            if (mine.Teams.Count == 0) teamsPanel.Children.Add(Note(L.Get("ui.social.no_teams")));
            foreach (var team in mine.Teams)
            {
                var owner = team.OwnerId == _host.Api.UserId;
                var card = new StackPanel { Spacing = 4, Margin = new Thickness(0, 3, 0, 8) };
                card.Children.Add(new TextBlock { Text = L.Get("ui.social.team_line", team.Name, team.Members, team.Owner), Foreground = Brushes.White, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
                if (team.Description.Length > 0) card.Children.Add(Note(team.Description));
                card.Children.Add(Line("",
                    ActionButton("ui.social.team_chat", t => { if (Valid(t)) _socialOpenChat?.Invoke(team.ConversationId, 0, team.Name); return Task.CompletedTask; }),
                    ActionButton("ui.social.voice", async t => { var c = SocialFor(t); if (c == null) return; var room = await c.TeamVoiceAsync(team.Id); if (!Valid(t)) return; if (room is not { ChannelId: > 0 } value) { Say("ui.social.failed"); return; } _socialOpenVoice?.Invoke(value.ChannelId, value.Name); }),
                    ActionButton("ui.social.members", async t => { if (!expanded.Add(team.Id)) expanded.Remove(team.Id); await Teams(t); }),
                    ActionButton(owner ? "ui.social.delete_team" : "ui.social.leave", async t => { if (!await Confirm(L.Get(owner ? "ui.social.delete_sure" : "ui.social.leave_sure", team.Name), t)) return; var c = SocialFor(t); if (c == null) return; var ok = owner ? await c.DeleteTeamAsync(team.Id) : await c.LeaveAsync(team.Id); if (!Valid(t)) return; if (!ok) Say("ui.social.failed"); await Teams(t); })));
                if (owner && friends.Count > 0)
                {
                    var pick = new ComboBox { ItemsSource = friends, MinWidth = 140, ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<SocialPlayer>((item, _) => new TextBlock { Text = item?.Name }) };
                    var row = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
                    row.Children.Add(Note(L.Get("ui.social.invite_friend"))); row.Children.Add(pick);
                    row.Children.Add(ActionButton("ui.social.invite", async t => { if (pick.SelectedItem is not SocialPlayer friend) return; var c = SocialFor(t); if (c == null) return; var ok = await c.InviteAsync(team.Id, friend.Id); if (Valid(t)) Say(ok ? "ui.social.invited" : "ui.social.failed"); }));
                    card.Children.Add(row);
                }
                teamsPanel.Children.Add(new Border { Background = Brush.Parse("#10ffffff"), Padding = new Thickness(8), CornerRadius = new CornerRadius(6), Child = card });
                if (!expanded.Contains(team.Id)) continue;
                var members = await client.TeamMembersAsync(team.Id);
                if (!Valid(token) || request != teamsGeneration) return;
                if (members == null) { Say("ui.social.failed"); continue; }
                foreach (var member in members)
                {
                    var buttons = owner && member.Id != _host.Api.UserId ? new[] { ActionButton("ui.social.remove", async t => { if (!await Confirm(L.Get("ui.social.remove_member_sure", member.Name, team.Name), t)) return; var c = SocialFor(t); if (c == null) return; var ok = await c.RemoveMemberAsync(team.Id, member.Id); if (!Valid(t)) return; if (!ok) Say("ui.social.failed"); await Teams(t); }) } : Array.Empty<Button>();
                    card.Children.Add(Line(member.Name, new[] { ActionButton("ui.profile.open", t => ShowSocialPlayerAsync(member.Id, t, Say, Friends)) }.Concat(buttons).ToArray()));
                }

            }
        }
        async Task Load(CancellationToken token) { await Task.WhenAll(Friends(token), privacy.Load(token)); if (Valid(token)) await Teams(token); }
        findPlayer = () => _ = Guarded(async token =>
        {
            var generation = ++playersGeneration; playersFound.Children.Clear(); var client = SocialFor(token); var text = playerBox.Text?.Trim() ?? "";
            if (client == null) { Say("ui.social.login_first"); return; } if (text.Length < 2) return;
            await Friends(token); if (!Valid(token) || generation != playersGeneration) return;
            var found = await client.FindPlayersAsync(text); if (!Valid(token) || generation != playersGeneration) return;
            if (found == null) { Say("ui.social.failed"); return; } if (found.Count == 0) playersFound.Children.Add(Note(L.Get("ui.social.no_results")));
            foreach (var player in found)
            {
                Button relation;
                if (friends.Any(f => f.Id == player.Id)) { relation = ActionButton("ui.social.is_friend", _ => Task.CompletedTask); relation.IsEnabled = false; }
                else if (incoming.FirstOrDefault(r => r.UserId == player.Id) is { } request)
                    relation = ActionButton("ui.social.accept", async t => { var c = SocialFor(t); if (c == null) return; var ok = await c.AcceptFriendAsync(request.Id); if (!Valid(t)) return; Say(ok ? "ui.social.now_friends" : "ui.social.failed"); await Friends(t); if (Valid(t)) findPlayer?.Invoke(); });
                else if (outgoing.Any(r => r.UserId == player.Id)) { relation = ActionButton("ui.social.sent", _ => Task.CompletedTask); relation.IsEnabled = false; }
                else relation = ActionButton("ui.social.add_friend", async t => { var c = SocialFor(t); if (c == null) return; var result = await c.AskFriendAsync(player.Id); if (!Valid(t)) return; Say(result == null ? "ui.social.failed" : result == "friends" ? "ui.social.now_friends" : "ui.social.request_sent"); await Friends(t); if (Valid(t)) findPlayer?.Invoke(); });
                playersFound.Children.Add(Line(player.Name, ActionButton("ui.profile.open", t => ShowSocialPlayerAsync(player.Id, t, Say, Friends)), relation));
            }
        });
        findTeam = () => _ = Guarded(async token =>
        {
            var generation = ++searchGeneration; teamsFound.Children.Clear(); var client = SocialFor(token); if (client == null) { Say("ui.social.login_first"); return; }
            await Teams(token); if (!Valid(token) || generation != searchGeneration) return;
            var found = await client.FindTeamsAsync(teamBox.Text?.Trim() ?? ""); if (!Valid(token) || generation != searchGeneration) return;
            if (found == null) { Say("ui.social.failed"); return; } if (found.Count == 0) teamsFound.Children.Add(Note(L.Get("ui.social.no_results")));
            foreach (var team in found)
            {
                var member = myTeams.Any(t => t.Id == team.Id);
                var join = ActionButton(member ? "ui.social.member" : "ui.social.join", async t => { var c = SocialFor(t); if (c == null) return; var result = await c.JoinTeamAsync(team.Id); if (!Valid(t)) return; Say(result == null ? "ui.social.failed" : result == "member" ? "ui.social.joined" : "ui.social.join_sent"); await Teams(t); if (Valid(t)) findTeam?.Invoke(); });
                join.IsEnabled = !member;
                teamsFound.Children.Add(Line(L.Get("ui.social.team_line", team.Name, team.Members, team.Owner), join));
            }
        });
        createTeam = () => _ = Guarded(async token =>
        {
            var client = SocialFor(token); var name = teamName.Text?.Trim() ?? ""; if (client == null) { Say("ui.social.login_first"); return; } if (name.Length == 0) return;
            var result = await client.CreateTeamAsync(name, description.Text?.Trim() ?? ""); if (!Valid(token)) return;
            if (result.Length > 0) { Say(result == "name_taken" ? "ui.social.name_taken" : "ui.social.failed"); return; }
            teamName.Text = description.Text = ""; status.Text = L.Get("ui.social.team_made", name); await Teams(token);
        });
        _socialSetVisible = show => { if (visible == show) return; visible = show; if (show) _ = Guarded(Load); };
        _socialPushRefresh = () => { if (visible) _ = Guarded(Load); else _ = Guarded(RefreshSocialWaitingAsync); };
        _profileRefresh.Add(() => { privacy.Reset(); friendsGeneration++; teamsGeneration++; playersGeneration++; searchGeneration++; friends.Clear(); incoming.Clear(); outgoing.Clear(); myTeams.Clear(); if (!hasWaitingProfile || waitingProfile != _profile || _host.OfflineMode || !_host.Api.IsLoggedIn) { waitingProfile = _profile; hasWaitingProfile = true; _socialFriendWaitingGeneration++; _socialTeamWaitingGeneration++; _socialWaitingFriends = _socialWaitingTeams = 0; ShowSocialWaiting(); } expanded.Clear(); friendsPanel.Children.Clear(); teamsPanel.Children.Clear(); playersFound.Children.Clear(); teamsFound.Children.Clear(); status.Text = ""; playerBox.Text = teamBox.Text = teamName.Text = description.Text = ""; if (visible) _ = Guarded(Load); });
        _translations.Add(() => { if (visible) _ = Guarded(Load); });
        return page;
    }
    private async Task SmokeSocialAsync(Action<string, bool> check)
    {
        Navigate("community");
        var page = _pages["community"];
        var tab = (Button)FindNamed(page, "community_social")!;
        tab.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        await Task.Delay(100);
        var player = (TextBox)FindNamed(page, "SocialFindPlayerBox")!;
        var team = (TextBox)FindNamed(page, "SocialTeamNameBox")!;
        var status = (TextBlock)FindNamed(page, "SocialStatusText")!;
        var navBadge = (Border)FindNamed(_navigation["community"], "social_nav_badge")!;
        var tabBadge = (Border)FindNamed(page, "social_tab_badge")!;
        _socialWaitingFriends = 2; _socialWaitingTeams = 3; ShowSocialWaiting();
        check("social_waiting_badges_show_count", navBadge.IsVisible && tabBadge.IsVisible && ((TextBlock)tabBadge.Child!).Text == "5");
        _socialWaitingFriends = _socialWaitingTeams = 0; ShowSocialWaiting();
        check("social_waiting_badges_hide_when_empty", !navBadge.IsVisible && !tabBadge.IsVisible);
        check("social_page_visible_and_offline", player.IsEffectivelyVisible && status.Text == L.Get("ui.social.login_first"));
        player.Text = "private search"; team.Text = "private team";
        RefreshProfile();
        check("social_profile_refresh_clears_fields", string.IsNullOrEmpty(player.Text) && string.IsNullOrEmpty(team.Text));
        _host.UpdateSettings(s => s.Language = "nl");
        await Task.Delay(100);
        check("social_tab_translates", (tab.Content as Panel)?.Children.OfType<TextBlock>().FirstOrDefault()?.Text == L.Get("ui.social.tab"));
        _host.UpdateSettings(s => s.Language = "en");
        Navigate("dashboard");
    }

}
