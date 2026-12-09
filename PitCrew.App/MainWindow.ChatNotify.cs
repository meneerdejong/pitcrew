using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.App;

/// <summary>
/// Chat messages a player does not see: the unread count was only in the conversation list inside the Community tab, so a
/// message from the owner to a player who reported a bug (10 Oct 2026) would wait until he happened to open that tab. Now the
/// server pushes each message (Socket.IO "new_message", once the app joined its chat room): a red count on the Community tab,
/// one line in the HUD text box, and the open chat shows it at once. Presence (online/offline) is pushed the same way. The
/// list is fetched only when the tab opens, at the start, and after a reconnect (what came in meanwhile): no polling.
///
/// And chats nobody wrote in: a click on a player's name created the conversation on the server at once, so a look at a
/// name left an empty chat with him (four in October). Now the chat opens empty and exists from its first message.
/// </summary>
public partial class MainWindow
{
    private int _pendingDmUserId;
    private DispatcherTimer? _chatUnreadTimer;
    private readonly Dictionary<int, int> _unreadSeen = new();   // conversation -> unread count already announced
    private bool _chatSending;   // this window is sending and reloads the chat itself afterwards

    /// <summary>Opens the chat with this player: the existing one with its messages, or an empty one that is created when
    /// the first message is sent.</summary>
    private async Task OpenDmAsync(int userId, string partnerName)
    {
        _activeChatPartnerName = partnerName;
        var conversations = await _apiClient.GetConversationsAsync();
        var existing = conversations?.FirstOrDefault(c =>
            c.TryGetValue("other_user_id", out var o) && Convert.ToInt32(o) == userId);
        if (existing != null && existing.TryGetValue("id", out var id))
        {
            _pendingDmUserId = 0;
            _activeChatConversationId = Convert.ToInt32(id);
            await LoadChatMessagesAsync(_activeChatConversationId, partnerName);
            return;
        }

        _pendingDmUserId = userId;
        _activeChatConversationId = 0;
        LogAction("ChatOpenNew", $"userId={userId} (created when the first message is sent)");
        ChatHeaderText.Text = $"💬 {partnerName}";
        ChatMessageInput.IsEnabled = true;
        ChatMessagesPanel.Children.Clear();
        ChatMessagesPanel.Children.Add(new TextBlock
        {
            Text = L.Get("ui.chat.no_messages"),
            Foreground = new SolidColorBrush(Color.FromArgb(0x60, 0xFF, 0xFF, 0xFF)),
            FontSize = 11, Margin = new Thickness(4, 20, 4, 0),
            HorizontalAlignment = HorizontalAlignment.Center
        });
        ChatMessageInput.Focus();
    }

    /// <summary>Listens to the chat the server pushes (once, when the window is loaded).</summary>
    private void StartChatUnreadWatch()
    {
        if (_chatUnreadTimer != null) return;
        _voiceChatManager.OnChatMessage += (s, data) => Dispatcher.BeginInvoke(() => OnChatPushed(data));
        _voiceChatManager.OnOwnChatMessage += (s, data) => Dispatcher.BeginInvoke(() => OnOwnChatPushed(data));
        _voiceChatManager.OnPresence += (s, p) => Dispatcher.BeginInvoke(() =>
        {
            if (IsCommunityTabShown()) _ = LoadChatTabAsync();   // only when someone really came or went
        });
        _voiceChatManager.OnSocialPush += (s, push) => Dispatcher.BeginInvoke(() => OnSocialPushed(push.Kind, push.Data));
        _voiceChatManager.OnSignalingReconnected += (s, e) => Dispatcher.BeginInvoke(() => _ = CheckChatUnreadAsync());
        // Once, soon after the start: messages that came in while the app was closed.
        _chatUnreadTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
        _chatUnreadTimer.Tick += async (s, e) => { _chatUnreadTimer!.Stop(); await CheckChatUnreadAsync(); await CheckSocialWaitingAsync(); };
        _chatUnreadTimer.Start();
    }

    /// <summary>The Community tab of the dashboard is open and the window is shown.</summary>
    private bool IsCommunityTabShown() => _dashboardActiveTab == 4 && DashContent4?.IsVisible == true;

    /// <summary>A message pushed by the server: in the open chat at once, otherwise a count on the tab and a line in the HUD.</summary>
    private void OnChatPushed(System.Text.Json.JsonElement data)
    {
        try
        {
            int convId = data.TryGetProperty("conversation_id", out var c) && c.ValueKind == System.Text.Json.JsonValueKind.Number ? c.GetInt32() : 0;
            string from = "", body = "";
            if (data.TryGetProperty("message", out var m) && m.ValueKind == System.Text.Json.JsonValueKind.Object)
            {
                if (m.TryGetProperty("sender_name", out var sn)) from = sn.GetString() ?? "";
                if (m.TryGetProperty("body", out var b)) body = b.GetString() ?? "";
            }
            LogAction("ChatPushed", $"conv {convId} from {from}");
            if (convId > 0 && convId == _activeChatConversationId && IsCommunityTabShown())
            {
                _ = LoadChatMessagesAsync(convId, _activeChatPartnerName);   // reads it, so no count
                return;
            }
            ShowChat(L.Get("ui.chat.new_message", from, Truncate(body, 60)));
            _ = CheckChatUnreadAsync();   // the count on the tab, from the server
        }
        catch (Exception ex)
        {
            LogAction("ChatPushed", $"failed: {ex.Message}");
        }
    }

    /// <summary>The player's own message from another session, such as the website: the open chat and the list follow, without
    /// an announcement. While this window sends it reloads anyway, and two loads at once would show the messages twice.</summary>
    private void OnOwnChatPushed(System.Text.Json.JsonElement data)
    {
        if (_chatSending || !IsCommunityTabShown()) return;   // opening the tab loads everything
        try
        {
            int convId = data.TryGetProperty("conversation_id", out var c) && c.ValueKind == System.Text.Json.JsonValueKind.Number ? c.GetInt32() : 0;
            LogAction("ChatOwnPushed", $"conv {convId}");
            if (convId > 0 && convId == _activeChatConversationId)
                _ = LoadChatMessagesAsync(convId, _activeChatPartnerName);
            _ = LoadChatTabAsync();
        }
        catch (Exception ex)
        {
            LogAction("ChatOwnPushed", $"failed: {ex.Message}");
        }
    }

    private async Task CheckChatUnreadAsync()
    {
        if (!_apiClient.IsLoggedIn) { ShowChatUnread(0); return; }
        try
        {
            var conversations = await _apiClient.GetConversationsAsync();
            if (conversations == null) return;
            int total = 0;
            foreach (var c in conversations)
            {
                int convId = c.TryGetValue("id", out var i) ? Convert.ToInt32(i) : 0;
                int unread = c.TryGetValue("unread_count", out var u) ? Convert.ToInt32(u) : 0;
                total += unread;
                int seen = _unreadSeen.GetValueOrDefault(convId);
                // New since the last look (and not the chat that is open on screen): say from whom, once.
                if (unread > seen && convId != _activeChatConversationId)
                {
                    var from = c.TryGetValue("partner_name", out var p) ? p?.ToString() ?? "" : "";
                    var last = c.TryGetValue("last_message", out var m) ? m?.ToString() ?? "" : "";
                    ShowChat(L.Get("ui.chat.new_message", from, Truncate(last, 60)));
                    LogAction("ChatUnread", $"conv {convId}: {unread} unread from {from}");
                }
                _unreadSeen[convId] = unread;
            }
            ShowChatUnread(total);
        }
        catch (Exception ex)
        {
            LogAction("ChatUnread", $"check failed: {ex.Message}");
        }
    }

    private int _chatUnreadTotal;

    /// <summary>Unread messages plus the friend and team requests waiting for a yes (MainWindow.Social.cs), as the website counts.</summary>
    private void ShowChatUnread(int total)
    {
        _chatUnreadTotal = total;
        if (ChatUnreadBadge == null) return;
        total += _socialWaitingFriends + _socialWaitingTeams;
        ChatUnreadBadge.Visibility = total > 0 ? Visibility.Visible : Visibility.Collapsed;
        ChatUnreadText.Text = total > 99 ? "99+" : total.ToString();
    }
}
