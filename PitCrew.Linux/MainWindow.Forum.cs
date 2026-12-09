using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    // The Community container calls this when the forum actually becomes visible or hidden.
    private Action<bool>? _forumSetVisible;
    private sealed record ForumFixture(Func<string, Task<JsonElement?>> Get,
        Func<string, object, Task<(bool Ok, JsonElement? Body)>> Post);

    private static async Task<(bool Ok, JsonElement? Body)> ForumSafePostAsync(Func<bool> current,
        Func<Task<(bool Ok, JsonElement? Body)>> post)
    {
        if (!current()) return (false, null);
        return await post();
    }

    private static string ForumText(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object
        && e.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
    private static int ForumNumber(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object
        && e.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) ? n : 0;
    private static bool ForumFlag(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var value)
        && (value.ValueKind == JsonValueKind.True || value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) && n != 0);
    private static string ForumTime(string iso) => DateTime.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var date)
        ? date.ToLocalTime().ToString("g", L.Culture) : "";

    private Control ForumPage(ForumFixture? fixture = null)
    {
        var panel = new StackPanel { Margin = new Thickness(15) };
        var root = new ScrollViewer { Name = "forum_page", Content = panel };
        bool visible = false, sending = false, loading = false;
        long readGeneration = 0, mutationGeneration = 0;
        string view = "list", titleDraft = "", bodyDraft = "", notice = "";
        var replies = new Dictionary<int, string>();
        int topicId = 0;
        JsonElement? listData = null, topicData = null;
        bool loggedIn() => fixture != null || !_host.OfflineMode && _host.Api.IsLoggedIn;
        bool isCurrent(CancellationToken token, long generation) => Current(token) && token == _profile && visible && generation == readGeneration;
        TextBlock Label(string text, double size = 11, string color = "#80ffffff") => new()
        { Text = text, FontSize = size, Foreground = Brush.Parse(color), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 6) };
        Button Command(string text, Action action, bool primary = false)
        {
            var button = new Button { Content = text, IsEnabled = !sending, FontSize = 11, Foreground = Brushes.White,
                Background = Brush.Parse(primary ? "#e63946" : "#30ffffff"), BorderThickness = new Thickness(0),
                Padding = new Thickness(12, 5), Margin = new Thickness(0, 0, 6, 6) };
            button.Click += (_, _) => { if (!sending) action(); }; return button;
        }
        TextBox Editor(string name, string text, string hint, bool multiline, int limit, Action<string> update)
        {
            var box = new TextBox { Name = name, Text = text, PlaceholderText = hint, MaxLength = limit, IsEnabled = !sending,
                AcceptsReturn = multiline, TextWrapping = TextWrapping.Wrap, MinHeight = multiline ? 90 : 0, Margin = new Thickness(0, 4, 0, 6) };
            var owner = _profile; var generation = mutationGeneration;
            box.TextChanged += (_, _) => { if (Current(owner) && owner == _profile && generation == mutationGeneration) update(box.Text ?? ""); };
            return box;
        }
        Border PostCard(JsonElement post, bool accent)
        {
            var stack = new StackPanel();
            stack.Children.Add(Label(ForumText(post, "author_name") + " · " + ForumTime(ForumText(post, "created_at")), 10, "#4ecdc4"));
            stack.Children.Add(Label(ForumText(post, "body"), 12, "#dddddd"));
            return new Border { Background = Brush.Parse("#12ffffff"), CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 8),
                Margin = new Thickness(accent ? 0 : 16, 0, 0, 6), BorderBrush = Brush.Parse(accent ? "#4ecdc4" : "#00000000"),
                BorderThickness = new Thickness(accent ? 2 : 0, 0, 0, 0), Child = stack };
        }
        void Render()
        {
            panel.Children.Clear();
            if (!loggedIn()) { panel.Children.Add(Label(L.Get("ui.forum.login"))); return; }
            if (notice.Length > 0) panel.Children.Add(Label(notice == "ui.forum.post_failed"
                ? L.Get(notice, L.Get("ui.chat.not_sent")) : L.Get(notice), 11, "#ff6b6b"));
            if (view == "new")
            {
                panel.Children.Add(Label("✏️ " + L.Get("ui.forum.new_topic"), 14, "#ffffff"));
                panel.Children.Add(Editor("forum_title", titleDraft, L.Get("ui.forum.title_placeholder"), false, 200, value => titleDraft = value));
                panel.Children.Add(Editor("forum_new_body", bodyDraft, L.Get("ui.forum.body_placeholder"), true, 5000, value => bodyDraft = value));
                var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
                row.Children.Add(Command(L.Get("ui.forum.cancel"), () => { view = "list"; notice = ""; _ = Guarded(LoadList); }));
                var post = Command(L.Get("ui.forum.post"), () => _ = Guarded(PostNew), true); post.Name = "forum_post_topic";
                row.Children.Add(post); panel.Children.Add(row);
                return;
            }
            if (view == "topic")
            {
                var back = Command("← " + L.Get("ui.forum.back"), () => { view = "list"; notice = ""; _ = Guarded(LoadList); });
                back.Name = "forum_back"; panel.Children.Add(back);
                if (loading) { panel.Children.Add(Label(L.Get("ui.dashboard.loading"))); return; }
                if (topicData is not { ValueKind: JsonValueKind.Object } rootData || !rootData.TryGetProperty("topic", out var topic)
                    || topic.ValueKind != JsonValueKind.Object) { panel.Children.Add(Label(L.Get("ui.forum.load_failed"))); return; }
                panel.Children.Add(Label(ForumText(topic, "title"), 15, "#ffffff")); panel.Children.Add(PostCard(topic, true));
                if (rootData.TryGetProperty("replies", out var items) && items.ValueKind == JsonValueKind.Array)
                    foreach (var reply in items.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object)) panel.Children.Add(PostCard(reply, false));
                if (ForumFlag(topic, "is_locked")) { panel.Children.Add(Label("🔒 " + L.Get("ui.forum.locked"))); return; }
                var replyTopic = topicId;
                panel.Children.Add(Editor("forum_reply", replies.GetValueOrDefault(replyTopic, ""), L.Get("ui.forum.reply_placeholder"), true, 5000,
                    value => replies[replyTopic] = value));
                var send = Command(L.Get("ui.forum.reply"), () => _ = Guarded(PostReply), true); send.Name = "forum_post_reply";
                panel.Children.Add(send); return;
            }
            var top = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            top.Children.Add(Label("📋 " + L.Get("ui.forum.topics"), 13, "#ffffff"));
            var create = Command(L.Get("ui.forum.new_topic"), () => { view = "new"; readGeneration++; notice = ""; Render(); }, true);
            create.Name = "forum_new_topic"; Grid.SetColumn(create, 1); top.Children.Add(create); panel.Children.Add(top);
            if (loading) { panel.Children.Add(Label(L.Get("ui.dashboard.loading"))); return; }
            if (listData is not { ValueKind: JsonValueKind.Object } list || !list.TryGetProperty("topics", out var topics) || topics.ValueKind != JsonValueKind.Array)
            { panel.Children.Add(Label(L.Get("ui.forum.load_failed"))); return; }
            if (topics.GetArrayLength() == 0) panel.Children.Add(Label(L.Get("ui.forum.empty")));
            foreach (var topic in topics.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object))
            {
                var id = ForumNumber(topic, "id"); if (id <= 0) continue;
                var last = ForumText(topic, "last_reply_at"); if (last.Length == 0) last = ForumText(topic, "created_at");
                var body = new StackPanel(); body.Children.Add(Label((ForumFlag(topic, "is_pinned") ? "📌 " : "") +
                    (ForumFlag(topic, "is_locked") ? "🔒 " : "") + ForumText(topic, "title"), 12, "#ffffff"));
                body.Children.Add(Label(L.Get("ui.forum.meta", ForumText(topic, "author_name"), ForumNumber(topic, "reply_count"), ForumTime(last)), 10));
                var button = new Button { Name = "forum_topic_" + id, Content = body, IsEnabled = !sending,
                    HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Background = Brush.Parse("#12ffffff"), BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(10, 8), Margin = new Thickness(0, 0, 0, 6) };
                button.Click += (_, _) => { if (sending) return; topicId = id; view = "topic"; topicData = null; notice = ""; _ = Guarded(LoadTopic); };
                panel.Children.Add(button);
            }
        }
        async Task LoadList(CancellationToken token)
        {
            var request = ++readGeneration; listData = null; loading = true;
            if (!loggedIn()) { Render(); return; }
            Render();
            Task<JsonElement?>? pending = null;
            if (fixture != null) pending = fixture.Get("/api/forum/topics?page=1&limit=50");
            else if (!_host.UseProfile(token, h => pending = h.Api.GetJsonAsync("/api/forum/topics?page=1&limit=50"))) return;
            var data = await pending!;
            if (!isCurrent(token, request) || view != "list") return;
            listData = data; loading = false; Render();
        }
        async Task LoadTopic(CancellationToken token)
        {
            var request = ++readGeneration; var selected = topicId; topicData = null; loading = true; Render();
            Task<JsonElement?>? pending = null;
            if (fixture != null) pending = fixture.Get($"/api/forum/topics/{selected}");
            else if (!_host.UseProfile(token, h => pending = h.Api.GetJsonAsync($"/api/forum/topics/{selected}"))) return;
            var data = await pending!;
            if (!isCurrent(token, request) || view != "topic" || topicId != selected) return;
            topicData = data; loading = false; Render();
        }
        async Task Submit(CancellationToken token, string path, object payload, bool newTopic, int selected)
        {
            if (sending || !visible || !loggedIn() || token != _profile || !Current(token)) return;
            var generation = ++mutationGeneration; readGeneration++; sending = true; notice = ""; Render();
            try
            {
                var result = await ForumSafePostAsync(() => visible && Current(token) && token == _profile && generation == mutationGeneration,
                    () =>
                    {
                        if (fixture != null) return fixture.Post(path, payload);
                        Task<(bool Ok, JsonElement? Body)>? pending = null;
                        return _host.UseProfile(token, h => pending = h.Api.PostJsonAsync(path, payload)) ? pending! : Task.FromResult<(bool, JsonElement?)>((false, null));
                    });
                if (!Current(token) || token != _profile || generation != mutationGeneration) return;
                if (!result.Ok) { notice = "ui.forum.post_failed"; return; }
                if (newTopic)
                {
                    titleDraft = bodyDraft = "";
                    var id = result.Body is { ValueKind: JsonValueKind.Object } value && value.TryGetProperty("topic", out var t) ? ForumNumber(t, "id") : 0;
                    topicId = id; view = id > 0 ? "topic" : "list"; topicData = listData = null;
                }
                else { replies.Remove(selected); topicId = selected; view = "topic"; topicData = null; }
            }
            catch (OperationCanceledException) when (!Current(token) || token != _profile) { }
            catch (Exception) { if (Current(token) && token == _profile && generation == mutationGeneration) notice = "ui.forum.post_failed"; }
            finally
            {
                if (Current(token) && token == _profile && generation == mutationGeneration)
                {
                    sending = false;
                    if (visible && notice.Length == 0) { if (view == "topic") await LoadTopic(token); else await LoadList(token); }
                    else if (visible) Render();
                }
            }
        }
        Task PostNew(CancellationToken token)
        {
            var title = titleDraft.Trim(); var body = bodyDraft.Trim();
            if (title.Length == 0 || body.Length == 0) { notice = "ui.forum.need_both"; Render(); return Task.CompletedTask; }
            return Submit(token, "/api/forum/topics", new { title, body }, true, 0);
        }
        Task PostReply(CancellationToken token)
        {
            var selected = topicId; var body = replies.GetValueOrDefault(selected, "").Trim();
            if (selected <= 0 || body.Length == 0) return Task.CompletedTask;
            return Submit(token, $"/api/forum/topics/{selected}/replies", new { body }, false, selected);
        }
        _forumSetVisible = show =>
        {
            if (visible == show) return;
            visible = show; readGeneration++;
            if (!show) return;
            if (sending || view == "new" || !loggedIn()) { Render(); return; }
            if (view == "topic") _ = Guarded(LoadTopic); else _ = Guarded(LoadList);
        };
        _translations.Add(() => { if (visible) Render(); });
        _profileRefresh.Add(() =>
        {
            readGeneration++; mutationGeneration++; sending = loading = false; view = "list"; topicId = 0;
            titleDraft = bodyDraft = notice = ""; replies.Clear(); listData = topicData = null;
            if (visible) _ = Guarded(LoadList); else panel.Children.Clear();
        });
        return root;
    }
}
