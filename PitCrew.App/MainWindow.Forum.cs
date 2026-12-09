using System;
using System.Globalization;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.App;

/// <summary>
/// The community forum in the app (Community > Forum): the website had it, the app did not (10 Oct 2026). Topics (pinned
/// first, then by latest activity), a topic with its replies and a reply box, and a new topic. Same server routes as the
/// website (/api/forum/...); the list is loaded when the forum is opened or after posting, no polling.
/// </summary>
public partial class MainWindow
{
    private static readonly SolidColorBrush ForumDim = new(Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush ForumCard = new(Color.FromArgb(0x12, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush ForumAccent = new(Color.FromRgb(0x4E, 0xCD, 0xC4));

    private async Task LoadForumListAsync()
    {
        ForumPanel.Children.Clear();
        if (!_apiClient.IsLoggedIn) { ForumPanel.Children.Add(ForumNote(L.Get("ui.forum.login"))); return; }

        var top = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var newBtn = ForumButton(L.Get("ui.forum.new_topic"), primary: true);
        newBtn.Click += (s, e) => ShowForumNewTopic();
        DockPanel.SetDock(newBtn, Dock.Right);
        top.Children.Add(newBtn);
        top.Children.Add(new TextBlock { Text = "📋 " + L.Get("ui.forum.topics"), Foreground = Brushes.White, FontSize = 13,
            FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        ForumPanel.Children.Add(top);

        var json = await _apiClient.GetJsonAsync("/api/forum/topics?page=1&limit=50");
        if (json is not { } root || !root.TryGetProperty("topics", out var topics) || topics.ValueKind != JsonValueKind.Array)
        {
            ForumPanel.Children.Add(ForumNote(L.Get("ui.forum.load_failed")));
            return;
        }
        if (topics.GetArrayLength() == 0) { ForumPanel.Children.Add(ForumNote(L.Get("ui.forum.empty"))); return; }

        foreach (var t in topics.EnumerateArray())
        {
            int id = t.TryGetProperty("id", out var i) ? i.GetInt32() : 0;
            string title = Text(t, "title");
            bool pinned = Flag(t, "is_pinned"), locked = Flag(t, "is_locked");
            int replies = t.TryGetProperty("reply_count", out var rc) && rc.ValueKind == JsonValueKind.Number ? rc.GetInt32() : 0;
            string when = ForumTime(Text(t, "last_reply_at") is { Length: > 0 } lr ? lr : Text(t, "created_at"));

            var card = new Border { Background = ForumCard, CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 0, 0, 6), Cursor = System.Windows.Input.Cursors.Hand };
            var stack = new StackPanel();
            stack.Children.Add(new TextBlock { Text = (pinned ? "📌 " : "") + (locked ? "🔒 " : "") + title, Foreground = Brushes.White,
                FontSize = 12, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            stack.Children.Add(new TextBlock { Text = L.Get("ui.forum.meta", Text(t, "author_name"), replies, when),
                Foreground = ForumDim, FontSize = 10, Margin = new Thickness(0, 2, 0, 0) });
            card.Child = stack;
            card.MouseLeftButtonUp += (s, e) => _ = OpenForumTopicAsync(id);
            ForumPanel.Children.Add(card);
        }
    }

    private async Task OpenForumTopicAsync(int topicId)
    {
        LogAction("ForumTopic", $"open {topicId}");
        ForumPanel.Children.Clear();
        var back = ForumButton("← " + L.Get("ui.forum.back"), primary: false);
        back.HorizontalAlignment = HorizontalAlignment.Left;
        back.Click += (s, e) => _ = LoadForumListAsync();
        ForumPanel.Children.Add(back);

        var json = await _apiClient.GetJsonAsync($"/api/forum/topics/{topicId}");
        if (json is not { } root || !root.TryGetProperty("topic", out var topic) || topic.ValueKind != JsonValueKind.Object)
        {
            ForumPanel.Children.Add(ForumNote(L.Get("ui.forum.load_failed")));
            return;
        }

        ForumPanel.Children.Add(new TextBlock { Text = Text(topic, "title"), Foreground = Brushes.White, FontSize = 15,
            FontWeight = FontWeights.Bold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 6) });
        ForumPanel.Children.Add(ForumPost(Text(topic, "author_name"), Text(topic, "created_at"), Text(topic, "body"), accent: true));

        if (root.TryGetProperty("replies", out var replies) && replies.ValueKind == JsonValueKind.Array)
            foreach (var r in replies.EnumerateArray())
                ForumPanel.Children.Add(ForumPost(Text(r, "author_name"), Text(r, "created_at"), Text(r, "body"), accent: false));

        if (Flag(topic, "is_locked")) { ForumPanel.Children.Add(ForumNote("🔒 " + L.Get("ui.forum.locked"))); return; }

        var box = ForumTextBox(L.Get("ui.forum.reply_placeholder"), 70);
        var send = ForumButton(L.Get("ui.forum.reply"), primary: true);
        send.HorizontalAlignment = HorizontalAlignment.Right;
        send.Click += async (s, e) =>
        {
            var body = box.Text.Trim();
            if (body.Length == 0) return;
            send.IsEnabled = false;
            var (ok, resp) = await _apiClient.PostJsonAsync($"/api/forum/topics/{topicId}/replies", new { body });
            send.IsEnabled = true;
            if (!ok) { ShowChat(L.Get("ui.forum.post_failed", ServerError(resp))); return; }
            await OpenForumTopicAsync(topicId);
        };
        ForumPanel.Children.Add(box);
        ForumPanel.Children.Add(send);
    }

    private void ShowForumNewTopic()
    {
        ForumPanel.Children.Clear();
        ForumPanel.Children.Add(new TextBlock { Text = "✏️ " + L.Get("ui.forum.new_topic"), Foreground = Brushes.White, FontSize = 14,
            FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) });
        var title = ForumTextBox(L.Get("ui.forum.title_placeholder"), 0);
        title.MaxLength = 200;
        var body = ForumTextBox(L.Get("ui.forum.body_placeholder"), 140);
        body.MaxLength = 5000;
        ForumPanel.Children.Add(title);
        ForumPanel.Children.Add(body);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = ForumButton(L.Get("ui.forum.cancel"), primary: false);
        cancel.Click += (s, e) => _ = LoadForumListAsync();
        var post = ForumButton(L.Get("ui.forum.post"), primary: true);
        post.Click += async (s, e) =>
        {
            if (title.Text.Trim().Length == 0 || body.Text.Trim().Length == 0) { ShowChat(L.Get("ui.forum.need_both")); return; }
            post.IsEnabled = false;
            var (ok, resp) = await _apiClient.PostJsonAsync("/api/forum/topics", new { title = title.Text.Trim(), body = body.Text.Trim() });
            post.IsEnabled = true;
            if (!ok) { ShowChat(L.Get("ui.forum.post_failed", ServerError(resp))); return; }
            LogAction("ForumTopic", "created");
            if (resp is { } r && r.TryGetProperty("topic", out var t) && t.TryGetProperty("id", out var id))
                await OpenForumTopicAsync(id.GetInt32());
            else
                await LoadForumListAsync();
        };
        buttons.Children.Add(cancel);
        buttons.Children.Add(post);
        ForumPanel.Children.Add(buttons);
        title.Focus();
    }

    // ── small helpers ──

    private static UIElement ForumPost(string author, string created, string body, bool accent)
    {
        var card = new Border { Background = ForumCard, CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(accent ? 0 : 16, 0, 0, 6),
            BorderBrush = accent ? ForumAccent : Brushes.Transparent, BorderThickness = new Thickness(accent ? 2 : 0, 0, 0, 0) };
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = $"{author} · {ForumTime(created)}", Foreground = ForumAccent, FontSize = 10 });
        stack.Children.Add(new TextBlock { Text = body, Foreground = new SolidColorBrush(Color.FromRgb(0xDD, 0xDD, 0xDD)), FontSize = 12,
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0) });
        card.Child = stack;
        return card;
    }

    private static TextBox ForumTextBox(string placeholder, double height)
    {
        var box = new TextBox
        {
            Background = new SolidColorBrush(Color.FromArgb(0x20, 0xFF, 0xFF, 0xFF)), Foreground = Brushes.White,
            CaretBrush = Brushes.White, BorderThickness = new Thickness(0), Padding = new Thickness(8, 6, 8, 6), FontSize = 12,
            Margin = new Thickness(0, 4, 0, 6), TextWrapping = TextWrapping.Wrap, AcceptsReturn = height > 0,
            VerticalScrollBarVisibility = height > 0 ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled,
            ToolTip = placeholder,
        };
        if (height > 0) box.Height = height;
        // A grey hint while empty (WPF has no placeholder)
        var hint = new VisualBrush(new TextBlock { Text = placeholder, Foreground = ForumDim, FontSize = 12, Margin = new Thickness(8, 6, 0, 0) })
        { AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top, Stretch = Stretch.None };
        void Hint() => box.Background = box.Text.Length == 0 ? hint : new SolidColorBrush(Color.FromArgb(0x20, 0xFF, 0xFF, 0xFF));
        box.TextChanged += (s, e) => Hint();
        Hint();
        return box;
    }

    private static Button ForumButton(string text, bool primary) => new()
    {
        Content = text, Foreground = Brushes.White, BorderThickness = new Thickness(0), Padding = new Thickness(12, 5, 12, 5),
        FontSize = 11, Cursor = System.Windows.Input.Cursors.Hand, Margin = new Thickness(6, 0, 0, 0),
        Background = new SolidColorBrush(primary ? Color.FromRgb(0xE6, 0x39, 0x46) : Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF)),
    };

    private static TextBlock ForumNote(string text) =>
        new() { Text = text, Foreground = ForumDim, FontSize = 11, Margin = new Thickness(4, 12, 4, 0), TextWrapping = TextWrapping.Wrap };

    private static string Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static bool Flag(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.Number && v.GetInt32() != 0);

    /// <summary>The server's times are UTC (ending in Z): shown in local time, as a date and time in the app's language.</summary>
    private static string ForumTime(string iso) =>
        DateTime.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt)
            ? dt.ToLocalTime().ToString("g", L.Culture) : "";

    private static string ServerError(JsonElement? body) =>
        body is { } b && b.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() ?? "" : "";
}
