using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private Action? _textChatOpen, _textChatVisibilityChanged;
    private Func<bool>? _textChatVisible;
    private Action<int, int, string>? _textChatTestSelect;
    private sealed class TextChatPushBinding : IDisposable
    {
        private readonly VoiceChatManager _voice;
        private readonly EventHandler<System.Text.Json.JsonElement> _message, _ownMessage;
        private readonly EventHandler<(int UserId, bool Online)> _presence;
        private readonly EventHandler _reconnected;
        public TextChatPushBinding(VoiceChatManager voice, Action wake, Action<System.Text.Json.JsonElement>? incoming = null, Action? own = null, Action? reconnect = null)
        {
            _voice = voice;
            _message = (_, data) => { incoming?.Invoke(data); wake(); };
            _ownMessage = (_, _) => { own?.Invoke(); wake(); };
            _presence = (_, _) => wake(); _reconnected = (_, _) => { reconnect?.Invoke(); wake(); };
            voice.OnChatMessage += _message; voice.OnOwnChatMessage += _ownMessage;
            voice.OnPresence += _presence; voice.OnSignalingReconnected += _reconnected;
        }
        public void Dispose()
        {
            _voice.OnChatMessage -= _message; _voice.OnOwnChatMessage -= _ownMessage;
            _voice.OnPresence -= _presence; _voice.OnSignalingReconnected -= _reconnected;
        }
    }
    private static bool TextChatPushCurrent(object oldVoice, object currentVoice, CancellationToken oldToken,
        CancellationToken currentToken, long oldBinding, long currentBinding) =>
        ReferenceEquals(oldVoice, currentVoice) && oldToken == currentToken && !oldToken.IsCancellationRequested && oldBinding == currentBinding;

    private sealed class TextChatRefreshGate
    {
        private bool _running, _pending;
        public async Task RunAsync(Func<Task> refresh)
        {
            if (_running) { _pending = true; return; }
            _running = true;
            try { do { _pending = false; await refresh(); } while (_pending); }
            finally { _running = false; }
        }
    }
    private static string TextChatDraftKey(int conversation, int user) => user > 0 ? "u:" + user : conversation > 0 ? "c:" + conversation : "";
    private static void TextChatClearUnread(List<Dictionary<string, object>> conversations, StackPanel panel, int id, bool success)
    {
        if (!success) return;
        foreach (var item in conversations.Where(c => c.TryGetValue("id", out var value) && int.TryParse(value?.ToString(), out var cid) && cid == id)) item["unread_count"] = 0;
        foreach (var button in panel.Children.OfType<Button>().Where(b => b.Tag is int cid && cid == id))
            if (button.Content is string text && text.StartsWith("🔴 ", StringComparison.Ordinal)) button.Content = "💬 " + text[3..];
    }
    private sealed record TextChatSendResult(int ConversationId, bool Sent);

    // The first message creates a conversation. Check its original profile and recipient again before each write.
    private static async Task<TextChatSendResult> SendTextChatAsync(int conversation, int user, string message,
        Func<bool> current, Func<int, Task<int>> create, Func<int, string, Task<bool>> send)
    {
        if (!current()) return new(conversation, false);
        if (conversation <= 0)
        {
            if (user <= 0) return new(0, false);
            conversation = await create(user);
            if (conversation <= 0 || !current()) return new(conversation, false);
        }
        if (!current()) return new(conversation, false);
        return new(conversation, await send(conversation, message));
    }

    private Control TextChatPage(Control externalLinks)
    {
        var source = new Views.WindowsSourceLayout(action => _translations.Add(action));
        int activeConversation = 0, pendingUser = 0;
        string partner = "";
        long targetGeneration = 0, messagesGeneration = 0, listGeneration = 0;
        bool sending = false, paddockVisible = true, textVisible = false, voiceVisible = false, forumVisible = false, socialVisible = false, wasVisible = false;
        bool ChatVisible() => _dashboardExpanded && _dashboardRoute == "community" && textVisible && !_closing;
        _textChatVisible = ChatVisible;
        var drafts = new Dictionary<string, string>();
        var refreshGate = new TextChatRefreshGate();
        TextChatPushBinding? pushBinding = null;
        VoiceChatManager? pushVoice = null;
        CancellationToken pushProfile = default;
        long pushGeneration = 0;
        var conversations = new List<Dictionary<string, object>>();
        var announcedUnread = new Dictionary<int, int>();
        var unreadGate = new TextChatRefreshGate();
        var unreadText = new TextBlock { Foreground = Brushes.White, FontSize = 9, FontWeight = FontWeight.Bold,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var unreadBadge = new Border { Name = "chat_unread_badge", Background = Red, CornerRadius = new CornerRadius(7),
            MinWidth = 14, Padding = new Thickness(3, 0), Margin = new Thickness(5, 0, 0, 0), IsVisible = false, Child = unreadText };
        var communityNav = _navigation["community"];
        var navCaption = (Control)communityNav.Content!;
        communityNav.Content = null;
        var navContent = new StackPanel { Orientation = Orientation.Horizontal };
        var socialNavText = new TextBlock { Foreground = Brushes.White, FontSize = 9, FontWeight = FontWeight.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var socialNavBadge = new Border { Name = "social_nav_badge", Background = Red, CornerRadius = new CornerRadius(7), MinWidth = 14, Padding = new Thickness(3, 0), Margin = new Thickness(5, 0, 0, 0), IsVisible = false, Child = socialNavText };
        navContent.Children.Add(navCaption); navContent.Children.Add(unreadBadge); navContent.Children.Add(socialNavBadge); communityNav.Content = navContent;
        void ShowUnread(int total)
        {
            unreadBadge.IsVisible = total > 0;
            unreadText.Text = total > 99 ? "99+" : total.ToString();
        }
        static int UnreadNumber(Dictionary<string, object> item, string key) =>
            item.TryGetValue(key, out var value) && int.TryParse(value?.ToString(), out var number) ? Math.Max(0, number) : 0;
        static string UnreadString(Dictionary<string, object> item, string key) =>
            item.TryGetValue(key, out var value) ? value?.ToString() ?? "" : "";
        static string ShortMessage(string text) => text.Length > 60 ? text[..60] + "…" : text;
        // Pushes carry the message immediately; this fetch supplies the authoritative count. A
        // coalescing gate prevents an older request from restoring a count after marking read.
        bool pendingUnreadAnnouncement = false, hasUnreadProfile = false;
        CancellationToken unreadProfile = default;
        Task RefreshUnread(bool announce)
        {
            pendingUnreadAnnouncement |= announce;
            return unreadGate.RunAsync(async () =>
            {
                var shouldAnnounce = pendingUnreadAnnouncement; pendingUnreadAnnouncement = false;
                var token = _profile;
                if (!Current(token) || _host.OfflineMode || !_host.Api.IsLoggedIn) { ShowUnread(0); return; }
                Task<List<Dictionary<string, object>>?>? request = null;
                if (!_host.UseProfile(token, h => request = h.Api.GetConversationsAsync())) return;
                var list = await request!;
                if (!Current(token) || list == null) return;
                var total = 0;
                foreach (var item in list)
                {
                    var id = UnreadNumber(item, "id"); var count = UnreadNumber(item, "unread_count");
                    total = (int)Math.Min(int.MaxValue, (long)total + count);
                    if (shouldAnnounce && count > announcedUnread.GetValueOrDefault(id) && !(ChatVisible() && id == activeConversation))
                        AppendHudMessage(L.Get("ui.chat.new_message", UnreadString(item, "partner_name"), ShortMessage(UnreadString(item, "last_message"))));
                    announcedUnread[id] = count;
                }
                ShowUnread(total);
            });
        }
        Action? sendClick = null;
        source.Clicks["ChatMessageSend_Click"] = () => sendClick?.Invoke();
        var content = source.Build("ChatSubContent_Text");
        content.IsVisible = false; Grid.SetRow(content, 1);
        T Get<T>(string name) where T : Control => (T)source.Named[name];
        var usersPanel = Get<StackPanel>("ChatOnlineUsersPanel");
        var conversationsPanel = Get<StackPanel>("ChatConversationsPanel");
        var messagesPanel = Get<StackPanel>("ChatMessagesPanel");
        var messagesScroll = Get<ScrollViewer>("ChatMessagesScroll");
        var header = Get<TextBlock>("ChatHeaderText");
        var input = Get<TextBox>("ChatMessageInput");
        var bar = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(15, 10, 15, 0) };
        var subtabs = new StackPanel { Orientation = Orientation.Horizontal };
        Action<int>? showTab = null;
        var paddockTab = Button("x.paddock", () => showTab?.Invoke(0));
        var textTab = Button("x.text", () => showTab?.Invoke(1));
        var voiceTab = Button("x.voice", () => showTab?.Invoke(2));
        var forumTab = Button("x.forum", () => showTab?.Invoke(3));
        var websiteTab = Button("x.website_label", () => showTab?.Invoke(4));
        var socialTab = Button("ui.social.tab", () => showTab?.Invoke(5)); socialTab.Name = "community_social";
        var socialCaption = (Control)socialTab.Content!; socialTab.Content = null;
        var socialTabText = new TextBlock { Foreground = Brushes.White, FontSize = 9, FontWeight = FontWeight.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var socialTabBadge = new Border { Name = "social_tab_badge", Background = Red, CornerRadius = new CornerRadius(7), MinWidth = 14, Padding = new Thickness(3, 0), Margin = new Thickness(5, 0, 0, 0), IsVisible = false, Child = socialTabText };
        var socialTabContent = new StackPanel { Orientation = Orientation.Horizontal };
        socialTabContent.Children.Add(socialCaption); socialTabContent.Children.Add(socialTabBadge); socialTab.Content = socialTabContent;
        _socialShowWaiting = count =>
        {
            socialNavBadge.IsVisible = socialTabBadge.IsVisible = count > 0;
            socialNavText.Text = socialTabText.Text = count > 99 ? "99+" : count.ToString();
        };
        ShowSocialWaiting();
        var showroomTab = Button("ui.social.showroom", () => showTab?.Invoke(6)); showroomTab.Name = "community_showroom";
        paddockTab.Name = "community_paddock"; textTab.Name = "community_text"; voiceTab.Name = "community_voice"; forumTab.Name = "community_forum";
        foreach (var tab in new[] { paddockTab, textTab, voiceTab, forumTab, websiteTab, socialTab, showroomTab })
        { tab.Padding = new Thickness(14, 6); tab.FontSize = 11; tab.BorderThickness = new Thickness(0); tab.CornerRadius = new CornerRadius(0); }
        subtabs.Children.Add(paddockTab); subtabs.Children.Add(textTab); subtabs.Children.Add(voiceTab); subtabs.Children.Add(forumTab); subtabs.Children.Add(websiteTab); subtabs.Children.Add(socialTab); subtabs.Children.Add(showroomTab);
        var refresh = Button("x.refresh", () => { if (textVisible) _ = Guarded(QueueRefresh); else if (voiceVisible) _communityVoiceRefresh?.Invoke(); });
        var tabScroller = new ScrollViewer { Content = subtabs, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        Grid.SetColumn(refresh, 1); bar.Children.Add(tabScroller); bar.Children.Add(refresh);
        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        var paddock = PaddockPage(); Grid.SetRow(paddock, 1);
        var voice = CommunityVoicePage(); voice.IsVisible = false; Grid.SetRow(voice, 1);
        var forum = ForumPage(); forum.IsVisible = false; Grid.SetRow(forum, 1);
        var social = SocialPage(); social.IsVisible = false; Grid.SetRow(social, 1);
        var showroom = GalleryPage(); showroom.IsVisible = false; Grid.SetRow(showroom, 1);
        externalLinks.IsVisible = false; Grid.SetRow(externalLinks, 1);
        root.Children.Add(bar); root.Children.Add(paddock); root.Children.Add(content); root.Children.Add(voice); root.Children.Add(forum); root.Children.Add(externalLinks); root.Children.Add(social); root.Children.Add(showroom);
        void ShowTab(int selectedTab)
        {
            paddockVisible = selectedTab == 0; textVisible = selectedTab == 1; voiceVisible = selectedTab == 2; forumVisible = selectedTab == 3; socialVisible = selectedTab == 5;
            _gallerySelected = selectedTab == 6; showroom.IsVisible = _gallerySelected;
            paddock.IsVisible = paddockVisible; content.IsVisible = textVisible; voice.IsVisible = voiceVisible; forum.IsVisible = forumVisible; social.IsVisible = socialVisible; externalLinks.IsVisible = selectedTab == 4; refresh.IsVisible = textVisible || voiceVisible;
            foreach (var (button, selected) in new[] { (paddockTab, paddockVisible), (textTab, textVisible), (voiceTab, voiceVisible), (forumTab, forumVisible), (websiteTab, selectedTab == 4), (socialTab, socialVisible), (showroomTab, _gallerySelected) })
            {
                button.Background = selected ? Brush.Parse("#30e63946") : Brushes.Transparent;
                button.Foreground = selected ? Brushes.White : Brush.Parse("#80ffffff");
                button.FontWeight = selected ? FontWeight.SemiBold : FontWeight.Normal;
            }
            _textChatVisibilityChanged?.Invoke();
        }
        showTab = ShowTab;
        paddockTab.Background = Brush.Parse("#30e63946"); paddockTab.Foreground = Brushes.White; paddockTab.FontWeight = FontWeight.SemiBold;
        textTab.Background = voiceTab.Background = forumTab.Background = websiteTab.Background = socialTab.Background = showroomTab.Background = Brushes.Transparent; textTab.Foreground = voiceTab.Foreground = forumTab.Foreground = websiteTab.Foreground = socialTab.Foreground = showroomTab.Foreground = Brush.Parse("#80ffffff");
        string Text(Dictionary<string, object> item, string key) => item.TryGetValue(key, out var value) ? value?.ToString() ?? "" : "";
        int Number(Dictionary<string, object> item, string key) => item.TryGetValue(key, out var value) && int.TryParse(value?.ToString(), out var number) ? number : 0;
        TextBlock Note(string key, string color = "#60ffffff") => new() { Text = L.Get(key), Foreground = Brush.Parse(color),
            FontSize = 10, Margin = new Thickness(8, 4), TextWrapping = TextWrapping.Wrap };
        Button Entry(string text, Action action, bool selected = false)
        {
            var button = new Button { Content = text, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
                Background = selected ? Brush.Parse("#20e63946") : Brushes.Transparent, Foreground = Brushes.White,
                BorderThickness = new Thickness(0), Padding = new Thickness(8, 4), FontSize = 10 };
            button.Click += (_, _) => { if (!sending) action(); }; return button;
        }
        void ShowEmptyChat()
        {
            messagesPanel.Children.Clear(); messagesPanel.Children.Add(Note("ui.chat.no_messages"));
            header.Text = "💬 " + partner; input.IsEnabled = true;
        }
        async Task LoadMessages(CancellationToken token, int conversation, long target)
        {
            var request = ++messagesGeneration;
            Task<List<Dictionary<string, object>>?>? pending = null;
            if (!_host.UseProfile(token, h => pending = h.Api.GetMessagesAsync(conversation))) return;
            var messages = await pending!;
            if (!Current(token) || request != messagesGeneration || target != targetGeneration || conversation != activeConversation) return;
            messagesPanel.Children.Clear();
            if (messages == null) { messagesPanel.Children.Add(Note("ui.chat.messages_load_error", "#ff6b6b")); return; }
            if (messages.Count == 0) messagesPanel.Children.Add(Note("ui.chat.no_messages"));
            foreach (var message in messages)
            {
                var mine = message.TryGetValue("is_mine", out var value) && value is bool yes && yes;
                var created = Text(message, "created_at");
                var when = DateTime.TryParse(created, out var date) ? date.ToLocalTime().ToString("g", L.Culture) : created;
                var body = new StackPanel();
                body.Children.Add(new TextBlock { Text = Text(message, "sender_name") + " · " + when, FontSize = 9, Foreground = Brush.Parse("#60ffffff") });
                body.Children.Add(new TextBlock { Text = Text(message, "body"), FontSize = 11, Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap });
                messagesPanel.Children.Add(new Border { Child = body, Background = Brush.Parse(mine ? "#15e63946" : "#10ffffff"),
                    CornerRadius = new CornerRadius(6), Padding = new Thickness(8, 4), Margin = new Thickness(mine ? 40 : 0, 2, mine ? 0 : 40, 2),
                    HorizontalAlignment = mine ? HorizontalAlignment.Right : HorizontalAlignment.Left });
            }
            messagesScroll.ScrollToEnd();
            if (messages.Count > 0 && ChatVisible())
            {
                Task<(bool Ok, System.Text.Json.JsonElement? Body)>? mark = null;
                if (_host.UseProfile(token, h => mark = h.Api.PostJsonAsync($"/api/conversations/{conversation}/read", new { })))
                {
                    var result = await mark!;
                    if (Current(token))
                    {
                        if (request == messagesGeneration && target == targetGeneration && conversation == activeConversation && ChatVisible())
                            TextChatClearUnread(conversations, conversationsPanel, conversation, result.Ok);
                        if (result.Ok) { announcedUnread[conversation] = 0; _ = Guarded(_ => RefreshUnread(false)); }
                    }
                }
            }
        }
        void OpenConversation(int conversation, int user, string name)
        {
            if (sending) return;
            var previous = TextChatDraftKey(activeConversation, pendingUser);
            if (previous.Length > 0) drafts[previous] = input.Text ?? "";
            targetGeneration++; messagesGeneration++; activeConversation = conversation; pendingUser = user; partner = name;
            var next = TextChatDraftKey(conversation, user);
            input.Text = next.Length > 0 ? drafts.GetValueOrDefault(next, "") : ""; ShowEmptyChat();
            if (conversation > 0) _ = Guarded(token => LoadMessages(token, conversation, targetGeneration));
            else input.Focus();
        }
        _socialOpenChat = (conversation, user, name) =>
        {
            ShowTab(1);
            if (conversation > 0 || user <= 0) { OpenConversation(conversation, user, name); return; }
            OpenConversation(0, user, name);
            var target = targetGeneration;
            input.IsEnabled = false;
            _ = Guarded(async token =>
            {
                Task<List<Dictionary<string, object>>?>? pending = null;
                if (!_host.UseProfile(token, h => pending = h.Api.GetConversationsAsync())) return;
                var list = await pending!;
                if (!Current(token) || target != targetGeneration) return;
                input.IsEnabled = true;
                if (list == null) { SetStatus(L.Get("ui.chat.conversations_load_error")); return; }
                var existing = list.FirstOrDefault(c => Number(c, "other_user_id") == user);
                if (existing != null) OpenConversation(Number(existing, "id"), user, name);
            });
        };
        _socialOpenVoice = (id, name) => { ShowTab(2); _communityVoiceJoinTeam?.Invoke(id, name); };
        if (_host.OfflineMode) _textChatTestSelect = OpenConversation;
        async Task LoadLists(CancellationToken token)
        {
            var request = ++listGeneration;
            if (_host.OfflineMode || !_host.Api.IsLoggedIn)
            {
                usersPanel.Children.Clear(); usersPanel.Children.Add(Note("ui.chat.not_logged_in", "#ffd93d")); usersPanel.Children.Add(Note("ui.chat.login_prompt"));
                conversationsPanel.Children.Clear(); messagesPanel.Children.Clear(); header.Text = L.Get("ui.chat.login_to_chat"); input.IsEnabled = false;
                return;
            }
            Task<List<Dictionary<string, object>>?>? usersTask = null, conversationsTask = null;
            if (!_host.UseProfile(token, h => { usersTask = h.Api.GetOnlineUsersAsync(); conversationsTask = h.Api.GetConversationsAsync(); })) return;
            await Task.WhenAll(usersTask!, conversationsTask!);
            if (!Current(token) || request != listGeneration) return;
            var users = await usersTask!; var fetched = await conversationsTask!;
            usersPanel.Children.Clear();
            if (users == null) usersPanel.Children.Add(Note("ui.chat.online_load_error", "#ff6b6b"));
            else if (users.Count == 0) usersPanel.Children.Add(Note("ui.chat.no_players_online"));
            else foreach (var user in users)
            {
                var id = Number(user, "user_id"); var name = Text(user, "username");
                if (id <= 0) continue;
                usersPanel.Children.Add(Entry((Text(user, "last_active_source") == "app" ? "🎮 " : "🌐 ") + name, () =>
                {
                    var existing = conversations.FirstOrDefault(c => Number(c, "other_user_id") == id);
                    OpenConversation(existing == null ? 0 : Number(existing, "id"), id, name);
                }));
            }
            conversationsPanel.Children.Clear();
            if (fetched == null) { conversationsPanel.Children.Add(Note("ui.chat.conversations_load_error", "#ff6b6b")); return; }
            conversations = fetched;
            if (conversations.Count == 0) conversationsPanel.Children.Add(Note("ui.chat.no_conversations"));
            foreach (var conversation in conversations)
            {
                var id = Number(conversation, "id"); if (id <= 0) continue;
                var name = Text(conversation, "partner_name"); var last = Text(conversation, "last_message");
                if (last.Length > 25) last = last[..25] + "…";
                var caption = (Number(conversation, "unread_count") > 0 ? "🔴 " : "💬 ") + name + ": " + last;
                var otherUser = Number(conversation, "other_user_id");
                var button = Entry(caption, () => OpenConversation(id, otherUser, name), id == activeConversation);
                button.Tag = id; conversationsPanel.Children.Add(button);
            }
        }
        async Task RefreshAll(CancellationToken token)
        {
            await LoadLists(token);
            if (!Current(token) || sending || activeConversation <= 0 || !ChatVisible()) return;
            await LoadMessages(token, activeConversation, targetGeneration);
        }
        Task QueueRefresh(CancellationToken _) => refreshGate.RunAsync(async () =>
        {
            var currentProfile = _profile;
            if (Current(currentProfile) && ChatVisible()) await RefreshAll(currentProfile);
        });
        async Task Send(CancellationToken token)
        {
            if (sending || _host.OfflineMode || !_host.Api.IsLoggedIn || string.IsNullOrWhiteSpace(input.Text)
                || (activeConversation <= 0 && pendingUser <= 0)) return;
            var text = input.Text.Trim(); var conversation = activeConversation; var user = pendingUser; var target = targetGeneration;
            input.Text = ""; input.IsEnabled = false; sending = true;
            bool StillCurrent() => Current(token) && target == targetGeneration;
            try
            {
                var result = await SendTextChatAsync(conversation, user, text, StillCurrent,
                    async id =>
                    {
                        Task<Dictionary<string, object>?>? pending = null;
                        if (!_host.UseProfile(token, h => pending = h.Api.CreateConversationAsync(id))) return 0;
                        var created = await pending!;
                        return created == null ? 0 : Number(created, "conversation_id");
                    },
                    async (id, body) =>
                    {
                        Task<bool>? pending = null;
                        return _host.UseProfile(token, h => pending = h.Api.SendMessageAsync(id, body)) && await pending!;
                    });
                if (!StillCurrent()) return;
                if (result.ConversationId > 0)
                {
                    var oldKey = TextChatDraftKey(activeConversation, pendingUser);
                    if (oldKey.Length > 0) drafts.Remove(oldKey);
                    activeConversation = result.ConversationId; pendingUser = user;
                }
                if (!result.Sent)
                {
                    input.Text = text; SetStatus(L.Get("ui.chat.send_failed", L.Get("ui.chat.not_sent"))); return;
                }
                await LoadMessages(token, activeConversation, target);
                if (StillCurrent()) await LoadLists(token);
            }
            catch (Exception error) when (StillCurrent())
            {
                input.Text = text; SetStatus(L.Get("ui.chat.send_failed", error.Message));
            }
            finally
            {
                if (StillCurrent()) { sending = false; input.IsEnabled = true; }
            }
        }
        void BindChatPush()
        {
            VoiceChatManager? currentVoice = null;
            var profile = _profile;
            if (!_host.UseProfile(profile, h => currentVoice = h.Voice) || currentVoice == null) return;
            if (pushBinding != null && ReferenceEquals(pushVoice, currentVoice) && pushProfile == profile) return;
            pushBinding?.Dispose();
            pushVoice = currentVoice; pushProfile = profile; var revision = ++pushGeneration;
            var boundVoice = currentVoice;
            bool BindingCurrent() => !_closing && TextChatPushCurrent(boundVoice, _host.Voice, profile, _host.ProfileToken, revision, pushGeneration);
            void RefreshFromPush(bool announce) => Dispatcher.UIThread.Post(() =>
            {
                if (BindingCurrent()) _ = Guarded(_ => RefreshUnread(announce));
            });
            pushBinding = new TextChatPushBinding(boundVoice, () => Dispatcher.UIThread.Post(() =>
            {
                if (!BindingCurrent()) return;
                if (ChatVisible() && !sending) _ = Guarded(QueueRefresh);
            }), data =>
            {
                var copy = data.Clone();
                Dispatcher.UIThread.Post(() =>
                {
                    if (!BindingCurrent()) return;
                    var id = copy.ValueKind == System.Text.Json.JsonValueKind.Object && copy.TryGetProperty("conversation_id", out var conv) && conv.ValueKind == System.Text.Json.JsonValueKind.Number && conv.TryGetInt32(out var value) ? value : 0;
                    if (!(ChatVisible() && id > 0 && id == activeConversation)
                        && copy.ValueKind == System.Text.Json.JsonValueKind.Object && copy.TryGetProperty("message", out var message) && message.ValueKind == System.Text.Json.JsonValueKind.Object)
                    {
                        var from = message.TryGetProperty("sender_name", out var sender) && sender.ValueKind == System.Text.Json.JsonValueKind.String ? sender.GetString() ?? "" : "";
                        var body = message.TryGetProperty("body", out var bodyValue) && bodyValue.ValueKind == System.Text.Json.JsonValueKind.String ? bodyValue.GetString() ?? "" : "";
                        AppendHudMessage(L.Get("ui.chat.new_message", from, ShortMessage(body)));
                    }
                    _ = Guarded(_ => RefreshUnread(false));
                });
            }, () => RefreshFromPush(false), () => RefreshFromPush(true));
        }
        sendClick = () => _ = Guarded(Send);
        input.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; _ = Guarded(Send); } };
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        timer.Tick += (_, _) => { if (ChatVisible() && !sending && !_host.OfflineMode && _host.Api.IsLoggedIn) _ = Guarded(QueueRefresh); };
        timer.Start(); Closed += (_, _) => { timer.Stop(); pushGeneration++; pushBinding?.Dispose(); pushBinding = null; };
        _textChatVisibilityChanged = () =>
        {
            _paddockSetVisible?.Invoke(_dashboardExpanded && _dashboardRoute == "community" && paddockVisible && !_closing);
            _communityVoiceSetVisible?.Invoke(_dashboardExpanded && _dashboardRoute == "community" && voiceVisible && !_closing);
            _forumSetVisible?.Invoke(_dashboardExpanded && _dashboardRoute == "community" && forumVisible && !_closing);
            _socialSetVisible?.Invoke(_dashboardExpanded && _dashboardRoute == "community" && socialVisible && !_closing);
            _galleryVisibilityChanged?.Invoke();
            var visible = ChatVisible();
            if (visible == wasVisible) return;
            wasVisible = visible;
            if (visible) _ = Guarded(QueueRefresh);
            else { listGeneration++; messagesGeneration++; }
        };
        _textChatOpen = () => _textChatVisibilityChanged?.Invoke();
        var language = L.Lang;
        _translations.Add(() =>
        {
            if (language == L.Lang) return;
            language = L.Lang;
            if (ChatVisible()) _ = Guarded(QueueRefresh);
        });
        _profileRefresh.Add(() =>
        {
            targetGeneration++; messagesGeneration++; listGeneration++; sending = false; activeConversation = pendingUser = 0; partner = "";
            conversations.Clear(); drafts.Clear(); input.Text = ""; input.IsEnabled = false; usersPanel.Children.Clear(); conversationsPanel.Children.Clear(); messagesPanel.Children.Clear();
            if (!hasUnreadProfile || unreadProfile != _profile)
            {
                hasUnreadProfile = true; unreadProfile = _profile; announcedUnread.Clear(); ShowUnread(0);
            }
            header.Text = L.Get("x.select_a_conversation");
            BindChatPush();
            _ = Guarded(_ => RefreshUnread(true));
            if (ChatVisible()) _ = Guarded(QueueRefresh);
        });
        return root;
    }

    private async Task SmokeTextChatAsync(Action<string, bool> check)
    {
        var created = 0; var sent = 0; var current = true;
        Task<int> Create(int id) { created++; return Task.FromResult(id + 100); }
        Task<bool> Send(int id, string body) { sent++; return Task.FromResult(id == 107 && body == "test"); }
        var first = await SendTextChatAsync(0, 7, "test", () => current, Create, Send);
        check("text_chat_first_send_creates_once", first.Sent && first.ConversationId == 107 && created == 1 && sent == 1);
        var existing = await SendTextChatAsync(107, 0, "test", () => current, Create, Send);
        check("text_chat_existing_does_not_create", existing.Sent && created == 1 && sent == 2);
        var invalidated = await SendTextChatAsync(0, 7, "test", () => current,
            id => { current = false; return Task.FromResult(107); }, Send);
        check("text_chat_profile_change_stops_pending_send", !invalidated.Sent && sent == 2);
        check("text_chat_draft_key_survives_new_conversation", TextChatDraftKey(0, 7) == TextChatDraftKey(107, 7));
        var failed = await SendTextChatAsync(107, 0, "test", () => true, Create, (_, _) => Task.FromResult(false));
        check("text_chat_failed_send_reported", !failed.Sent && failed.ConversationId == 107);
        using (var voice = new VoiceChatManager())
        {
            var notifications = 0;
            var binding = new TextChatPushBinding(voice, () => notifications++);
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            using var payload = System.Text.Json.JsonDocument.Parse("{}");
            void FireJson(string name) => (typeof(VoiceChatManager).GetField(name, flags)?.GetValue(voice) as EventHandler<System.Text.Json.JsonElement>)?.Invoke(voice, payload.RootElement);
            void FirePresence() => (typeof(VoiceChatManager).GetField("OnPresence", flags)?.GetValue(voice) as EventHandler<(int UserId, bool Online)>)?.Invoke(voice, (42, true));
            void FireReconnect() => (typeof(VoiceChatManager).GetField("OnSignalingReconnected", flags)?.GetValue(voice) as EventHandler)?.Invoke(voice, EventArgs.Empty);
            FireJson("OnChatMessage"); FireJson("OnOwnChatMessage"); FirePresence(); FireReconnect();
            check("text_chat_push_subscribes_all_events", notifications == 4);
            binding.Dispose();
            FireJson("OnChatMessage"); FireJson("OnOwnChatMessage"); FirePresence(); FireReconnect();
            check("text_chat_push_detaches_all_events", notifications == 4);
            using var cancelled = new CancellationTokenSource(); var token = cancelled.Token;
            check("text_chat_push_rejects_old_identity", TextChatPushCurrent(voice, voice, token, token, 1, 1)
                && !TextChatPushCurrent(voice, new object(), token, token, 1, 1)
                && !TextChatPushCurrent(voice, voice, token, token, 1, 2));
            cancelled.Cancel();
            check("text_chat_push_rejects_cancelled_profile", !TextChatPushCurrent(voice, voice, token, token, 1, 1));
        }
        var gate = new TextChatRefreshGate(); var entered = 0;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstRefresh = gate.RunAsync(async () => { entered++; if (entered == 1) await release.Task; });
        await gate.RunAsync(() => { entered += 100; return Task.CompletedTask; });
        await gate.RunAsync(() => { entered += 100; return Task.CompletedTask; });
        check("text_chat_refresh_does_not_overlap", entered == 1);
        release.SetResult(); await firstRefresh;
        check("text_chat_refresh_coalesces_pending", entered == 2);
        var fakePanel = new StackPanel(); var fakeButton = new Button { Tag = 42, Content = "🔴 Player: hi" }; fakePanel.Children.Add(fakeButton);
        var fakeConversations = new List<Dictionary<string, object>> { new() { ["id"] = 42, ["unread_count"] = 1 } };
        TextChatClearUnread(fakeConversations, fakePanel, 42, false);
        check("text_chat_failed_mark_stays_unread", (int)fakeConversations[0]["unread_count"] == 1);
        TextChatClearUnread(fakeConversations, fakePanel, 42, true);
        check("text_chat_successful_mark_clears_unread", (int)fakeConversations[0]["unread_count"] == 0 && (fakeButton.Content as string)?.StartsWith("💬 ") == true);
        Navigate("community");
        var page = _pages["community"];
        check("community_opens_native_paddock", (FindNamed(page, "paddock_page") as Control)?.IsVisible == true);
        ((Button)FindNamed(page, "community_text")!).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        var input = (TextBox)FindNamed(page, "ChatMessageInput")!;
        check("text_chat_offline_login", ((TextBlock)FindNamed(page, "ChatHeaderText")!).Text == L.Get("ui.chat.login_to_chat") && !input.IsEnabled);
        _textChatTestSelect?.Invoke(0, 11, "A"); input.Text = "draft A";
        _textChatTestSelect?.Invoke(0, 12, "B"); input.Text = "draft B";
        _textChatTestSelect?.Invoke(0, 11, "A");
        check("text_chat_drafts_stay_with_recipient", input.Text == "draft A");
        _textChatTestSelect?.Invoke(0, 12, "B");
        check("text_chat_second_draft_restored", input.Text == "draft B");
        Navigate("settings");
        check("text_chat_visible_while_settings_open", _textChatVisible?.Invoke() == true);
        ToggleDrawer(false); await Task.Delay(100);
        check("text_chat_hidden_with_dashboard", _textChatVisible?.Invoke() == false);
        ToggleDrawer(false); await Task.Delay(100);
        check("text_chat_reopens_with_dashboard", _textChatVisible?.Invoke() == true);
        RefreshProfile();
        check("text_chat_profile_clears_private_messages", ((StackPanel)FindNamed(page, "ChatMessagesPanel")!).Children.Count == 0
            && string.IsNullOrEmpty(((TextBox)FindNamed(page, "ChatMessageInput")!).Text));
        ((Button)FindNamed(page, "community_forum")!).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        check("community_opens_native_forum", (FindNamed(page, "forum_page") as Control)?.IsVisible == true
            && _textChatVisible?.Invoke() == false);
        Navigate("dashboard");
    }
}
