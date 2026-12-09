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
    private Action<bool>? _paddockSetVisible;
    private sealed record PaddockFixture(Func<string, Task<JsonElement?>> Get,
        Func<string, object, Task<(bool Ok, JsonElement? Body)>> Post, Func<int, bool, Task<bool>> Follow);
    private sealed class PaddockPost
    {
        public int Id, UserId, Likes, CommentCount;
        public string Author = "", Coach = "", Text = "", Time = "";
        public bool IsCoach, Liked, ReplyOpen, AuthorOpen, LikeBusy, CommentsBusy;
        public JsonElement[]? Comments;
        public string Draft = "";
        public long CommentGeneration;
    }
    private static string PaddockText(JsonElement item, string key) => item.ValueKind == JsonValueKind.Object
        && item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
    private static int PaddockNumber(JsonElement item, string key) => item.ValueKind == JsonValueKind.Object
        && item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) ? n : 0;
    private static bool PaddockBool(JsonElement item, string key) => item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value)
        && (value.ValueKind == JsonValueKind.True || value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) && n != 0);
    private static string PaddockMoment(string iso)
    {
        if (!DateTime.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var date)) return "";
        var age = DateTime.UtcNow - date.ToUniversalTime();
        if (age.TotalMinutes < 1) return L.Get("ui.paddock.now");
        if (age.TotalMinutes < 60) return L.Get("ui.paddock.minutes_ago", (int)age.TotalMinutes);
        if (age.TotalHours < 24) return L.Get("ui.paddock.hours_ago", (int)age.TotalHours);
        if (age.TotalDays < 7) return L.Get("ui.paddock.days_ago", (int)age.TotalDays);
        return date.ToLocalTime().ToString("d MMM", L.Culture);
    }
    private static string PaddockCoach(string coach) => coach.ToLowerInvariant() switch
    { "jack" => "Jack", "carlo" => "Carlo", "fred" => "Fred & Ed", "max" => "Max", _ => "PitCrew" };
    private static string PaddockCoachColor(string coach) => coach.ToLowerInvariant() switch
    { "jack" => "#4ecdc4", "carlo" => "#e63946", "fred" => "#ffd93d", "max" => "#6c5ce7", _ => "#457b9d" };
    private static string PaddockRole(string coach) => coach.ToLowerInvariant() switch
    { "jack" => L.Get("ui.paddock.role_jack"), "carlo" => L.Get("ui.paddock.role_carlo"),
      "fred" => L.Get("ui.paddock.role_fred"), "max" => L.Get("ui.paddock.role_max"), _ => "PitCrew" };

    private Control PaddockPage(PaddockFixture? fixture = null)
    {
        var all = new RadioButton(); var following = new RadioButton();
        var source = new Views.WindowsSourceLayout(action => _translations.Add(action));
        var root = source.Build("ChatSubContent_Paddock", new Dictionary<string, Control>
        { ["PaddockShowAll"] = all, ["PaddockShowFollowing"] = following });
        root.Name = "paddock_page"; root.IsVisible = true;
        var feed = (StackPanel)source.Named["FredFeedList"];
        var search = (TextBox)source.Named["FredCommunitySearch"];
        bool visible = false, filter = false, updatingFilter = false, relationshipsKnown = false, loading = false;
        long generation = 0; var posts = new List<PaddockPost>(); var relations = new Dictionary<int, string>();
        long identityGeneration = 0;
        var busyAuthors = new Dictionary<int, object>(); var pendingReplies = new Dictionary<int, object>(); var drafts = new Dictionary<int, string>();
        bool loggedIn() => fixture != null || !_host.OfflineMode && _host.Api.IsLoggedIn;
        bool CurrentView(CancellationToken token, long request) => visible && Current(token) && token == _profile && request == generation;
        bool CurrentPost(CancellationToken token, long request, PaddockPost post) => CurrentView(token, request) && posts.Contains(post);
        Task<JsonElement?>? Get(CancellationToken token, string path)
        {
            if (fixture != null) return fixture.Get(path);
            Task<JsonElement?>? pending = null;
            return _host.UseProfile(token, h => pending = h.Api.GetJsonAsync(path)) ? pending : null;
        }
        Task<(bool Ok, JsonElement? Body)>? Post(CancellationToken token, string path, object body)
        {
            if (fixture != null) return fixture.Post(path, body);
            Task<(bool Ok, JsonElement? Body)>? pending = null;
            return _host.UseProfile(token, h => pending = h.Api.PostJsonAsync(path, body)) ? pending : null;
        }
        TextBlock Label(string value, double size = 11, string color = "#80ffffff") => new()
        { Text = value, FontSize = size, Foreground = Brush.Parse(color), TextWrapping = TextWrapping.Wrap };
        Button ActionButton(string text, string name, Action action, bool enabled = true, string color = "#80ffffff")
        {
            var button = new Button { Name = name, Content = text, IsEnabled = enabled, FontSize = 11, Foreground = Brush.Parse(color),
                Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(0, 4, 18, 4) };
            button.Click += (_, _) => action(); return button;
        }
        void Render()
        {
            feed.Children.Clear();
            if (!loggedIn()) { feed.Children.Add(Label(L.Get("ui.paddock.login_first"))); return; }
            if (loading) { feed.Children.Add(Label(L.Get("ui.dashboard.loading"))); return; }
            var selected = posts.Where(p => string.IsNullOrWhiteSpace(search.Text)
                || p.Author.Contains(search.Text, StringComparison.OrdinalIgnoreCase) || p.Text.Contains(search.Text, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (selected.Length == 0) { feed.Children.Add(Label(L.Get(filter ? "ui.paddock.empty_following" : "ui.paddock.empty"))); return; }
            foreach (var post in selected)
            {
                var name = post.IsCoach ? PaddockCoach(post.Coach) : post.Author;
                var color = post.IsCoach ? PaddockCoachColor(post.Coach) : "#457b9d";
                var content = new StackPanel();
                var header = new StackPanel { Orientation = Orientation.Horizontal };
                var avatar = new Border { Width = 36, Height = 36, CornerRadius = new CornerRadius(18), Background = Brush.Parse(color),
                    Margin = new Thickness(0, 0, 8, 0), Child = new TextBlock { Text = name.Length > 0 ? name[..1].ToUpperInvariant() : "?",
                        Foreground = Brushes.White, FontWeight = FontWeight.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } };
                var heading = new StackPanel(); heading.Children.Add(Label(name + "  ·  " + PaddockMoment(post.Time), 12, "#ffffff"));
                heading.Children.Add(Label(post.IsCoach ? PaddockRole(post.Coach) : L.Get("ui.bet.col_driver"), 10));
                header.Children.Add(avatar); header.Children.Add(heading); content.Children.Add(header);
                var body = Label(post.Text, 13, "#dddddd"); body.Margin = new Thickness(0, 8); content.Children.Add(body);
                if (post.Likes > 0 || post.CommentCount > 0) content.Children.Add(Label((post.Likes > 0 ? "♥ " + post.Likes : "")
                    + (post.Likes > 0 && post.CommentCount > 0 ? "     " : "") + (post.CommentCount > 0 ? "💬 " + post.CommentCount : ""), 11, "#e63946"));
                var actions = new StackPanel { Orientation = Orientation.Horizontal };
                actions.Children.Add(ActionButton((post.Liked ? "♥ " : "♡ ") + L.Get("ui.paddock.like"), "paddock_like_" + post.Id,
                    () => _ = Guarded(token => ToggleLike(token, post)), !post.LikeBusy, post.Liked ? "#e63946" : "#80ffffff"));
                actions.Children.Add(ActionButton(L.Get("ui.paddock.comments"), "paddock_comments_" + post.Id, () =>
                {
                    post.ReplyOpen = !post.ReplyOpen; Render();
                    if (post.ReplyOpen && post.Comments == null && !post.CommentsBusy) _ = Guarded(token => LoadComments(token, post));
                }));
                if (!post.IsCoach && post.UserId > 0 && post.UserId != _host.Api.UserId && relationshipsKnown)
                {
                    actions.Children.Add(ActionButton("⋯", "paddock_author_" + post.Id, () => { post.AuthorOpen = !post.AuthorOpen; Render(); }));
                    var relation = relations.GetValueOrDefault(post.UserId, "");
                    if (post.AuthorOpen && (relation.Length == 0 || relation == "following"))
                        actions.Children.Add(ActionButton(relation == "following" ? L.Get("ui.paddock.following") : L.Get("ui.paddock.follow", name.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? name),
                            "paddock_follow_" + post.Id, () => _ = Guarded(token => ToggleFollow(token, post.UserId)), !busyAuthors.ContainsKey(post.UserId), "#ffd93d"));
                }
                content.Children.Add(actions);
                if (post.Comments != null)
                {
                    foreach (var comment in post.Comments)
                    {
                        var coach = PaddockText(comment, "coach_name"); var author = coach.Length > 0 ? PaddockCoach(coach) : PaddockText(comment, "author_name");
                        var bubble = new StackPanel(); bubble.Children.Add(Label(author + "  " + PaddockMoment(PaddockText(comment, "created_at")), 10, "#4ecdc4"));
                        bubble.Children.Add(Label(PaddockText(comment, "body"), 12, "#dddddd"));
                        content.Children.Add(new Border { Child = bubble, Background = Brush.Parse("#0affffff"), CornerRadius = new CornerRadius(10),
                            Padding = new Thickness(12, 8), Margin = new Thickness(28, 0, 0, 8) });
                    }
                    if (post.Comments.Length == 0 && post.ReplyOpen) content.Children.Add(Label(L.Get("ui.paddock.no_comments")));
                }
                if (post.ReplyOpen)
                {
                    var owner = _profile; var request = generation;
                    var reply = new TextBox { Name = "paddock_reply_" + post.Id, Text = post.Draft, MaxLength = 1000,
                        AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 34, IsEnabled = !pendingReplies.ContainsKey(post.Id),
                        PlaceholderText = L.Get("ui.paddock.reply_hint") };
                    reply.TextChanged += (_, _) => { if (CurrentPost(owner, request, post)) { post.Draft = reply.Text ?? ""; drafts[post.Id] = post.Draft; } };
                    content.Children.Add(reply);
                    content.Children.Add(ActionButton(L.Get("ui.paddock.reply_send"), "paddock_send_" + post.Id,
                        () => _ = Guarded(token => SendComment(token, post)), !pendingReplies.ContainsKey(post.Id), "#4ecdc4"));
                }
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
                row.Children.Add(new Border { Width = 3, Background = Brush.Parse(color), CornerRadius = new CornerRadius(2), Margin = new Thickness(0, 0, 10, 0) });
                Grid.SetColumn(content, 1); row.Children.Add(content);
                feed.Children.Add(new Border { Child = row, Background = Brush.Parse("#15ffffff"), CornerRadius = new CornerRadius(12),
                    Padding = new Thickness(14, 12), Margin = new Thickness(0, 0, 0, 10) });
            }
        }
        async Task LoadComments(CancellationToken token, PaddockPost post)
        {
            var request = generation; var serial = ++post.CommentGeneration; post.CommentsBusy = true;
            var pending = Get(token, $"/api/feed/{post.Id}/comments"); if (pending == null) return;
            var data = await pending;
            if (!CurrentPost(token, request, post) || serial != post.CommentGeneration) return;
            post.CommentsBusy = false;
            if (data is not { ValueKind: JsonValueKind.Object } rootData || !rootData.TryGetProperty("comments", out var items) || items.ValueKind != JsonValueKind.Array)
            { SetStatus(L.Get("ui.paddock.comments_failed")); Render(); return; }
            post.Comments = items.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object).ToArray();
            post.CommentCount = post.Comments.Length; Render();
        }
        async Task Refresh(CancellationToken token)
        {
            var request = ++generation; loading = true; Render();
            if (!loggedIn()) { loading = false; Render(); return; }
            var feedTask = Get(token, filter ? "/api/feed?limit=30&following=1" : "/api/feed?limit=30");
            var relationTask = Get(token, "/api/users/relationships");
            if (feedTask == null || relationTask == null) return;
            await Task.WhenAll(feedTask, relationTask);
            if (!CurrentView(token, request)) return;
            var body = await feedTask; var relationshipData = await relationTask; posts.Clear(); relations.Clear(); relationshipsKnown = false; loading = false;
            if (body is not { ValueKind: JsonValueKind.Object } data || !data.TryGetProperty("posts", out var list) || list.ValueKind != JsonValueKind.Array)
            { feed.Children.Clear(); feed.Children.Add(Label(L.Get("ui.paddock.load_failed"))); return; }
            if (relationshipData is { ValueKind: JsonValueKind.Object } relationshipRoot && relationshipRoot.TryGetProperty("relationships", out var relationships)
                && relationships.ValueKind == JsonValueKind.Array)
            {
                relationshipsKnown = true;
                foreach (var relationship in relationships.EnumerateArray())
                { var id = PaddockNumber(relationship, "target_user_id"); if (id > 0) relations[id] = PaddockText(relationship, "type"); }
            }
            foreach (var item in list.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object))
            {
                var id = PaddockNumber(item, "id"); if (id <= 0) continue;
                var time = PaddockText(item, "scheduled_at");
                var author = PaddockText(item, "author_name");
                posts.Add(new PaddockPost { Id = id, UserId = PaddockNumber(item, "user_id"), Author = author.Length == 0 ? L.Get("ui.bet.col_driver") : author,
                    Coach = PaddockText(item, "coach_name"), IsCoach = PaddockText(item, "author_type") == "coach", Text = PaddockText(item, "body"),
                    Time = time.Length == 0 ? PaddockText(item, "created_at") : time, Likes = PaddockNumber(item, "like_count"),
                    CommentCount = PaddockNumber(item, "comment_count"), Liked = PaddockBool(item, "user_liked"), Draft = drafts.GetValueOrDefault(id, "") });
            }
            Render();
            foreach (var post in posts.Where(p => p.CommentCount > 0)) _ = Guarded(t => LoadComments(t, post));
        }
        async Task ToggleLike(CancellationToken token, PaddockPost post)
        {
            var request = generation; if (!CurrentPost(token, request, post) || post.LikeBusy) return;
            post.LikeBusy = true; Render();
            var pending = Post(token, $"/api/feed/{post.Id}/like", new { });
            if (pending == null) { post.LikeBusy = false; return; }
            var result = await pending;
            if (!CurrentPost(token, request, post)) return;
            post.LikeBusy = false;
            if (result.Ok && result.Body is { ValueKind: JsonValueKind.Object } data && data.TryGetProperty("liked", out var liked)
                && liked.ValueKind is JsonValueKind.True or JsonValueKind.False && data.TryGetProperty("like_count", out var count)
                && count.ValueKind == JsonValueKind.Number && count.TryGetInt32(out var n))
            { post.Liked = liked.GetBoolean(); post.Likes = n; Render(); }
            else { SetStatus(L.Get("ui.paddock.load_failed")); await Refresh(token); } // A toggle timeout has unknown outcome: reread, never retry it.
        }
        async Task SendComment(CancellationToken token, PaddockPost post)
        {
            var request = generation; var identity = identityGeneration; var original = post.Draft; var body = original.Trim();
            if (!CurrentPost(token, request, post) || pendingReplies.ContainsKey(post.Id) || body.Length == 0) return;
            var operation = new object(); pendingReplies[post.Id] = operation; drafts[post.Id] = original; Render();
            bool sameIdentity() => Current(token) && token == _profile && identity == identityGeneration;
            bool ownsPending() => pendingReplies.TryGetValue(post.Id, out var current) && ReferenceEquals(current, operation);
            try
            {
                var pending = Post(token, $"/api/feed/{post.Id}/comments", new { body });
                var result = pending == null ? (Ok: false, Body: (JsonElement?)null) : await pending;
                if (!sameIdentity() || !ownsPending()) return;
                pendingReplies.Remove(post.Id);
                if (result.Ok && drafts.GetValueOrDefault(post.Id) == original)
                {
                    drafts.Remove(post.Id);
                    foreach (var current in posts.Where(p => p.Id == post.Id && p.Draft == original)) current.Draft = "";
                }
                var displayed = posts.FirstOrDefault(p => p.Id == post.Id);
                if (!result.Ok) SetStatus(L.Get("ui.paddock.reply_failed"));
                if (visible && displayed != null)
                {
                    if (result.Ok) await LoadComments(token, displayed); else Render();
                }
            }
            finally
            {
                if (sameIdentity() && ownsPending()) { pendingReplies.Remove(post.Id); if (visible) Render(); }
            }
        }
        async Task ToggleFollow(CancellationToken token, int user)
        {
            var request = generation; var identity = identityGeneration;
            if (!CurrentView(token, request) || !relationshipsKnown || busyAuthors.ContainsKey(user)) return;
            var type = relations.GetValueOrDefault(user, ""); if (type.Length > 0 && type != "following") return;
            var remove = type == "following"; var operation = new object(); busyAuthors[user] = operation; Render();
            bool sameIdentity() => Current(token) && token == _profile && identity == identityGeneration;
            bool ownsPending() => busyAuthors.TryGetValue(user, out var current) && ReferenceEquals(current, operation);
            try
            {
                Task<bool>? pending = null;
                if (fixture != null) pending = fixture.Follow(user, remove);
                else _host.UseProfile(token, h => pending = remove ? h.Api.RemoveRelationshipAsync(user) : h.Api.AddRelationshipAsync(user, "following"));
                var ok = pending != null && await pending;
                if (!sameIdentity() || !ownsPending()) return;
                busyAuthors.Remove(user);
                if (CurrentView(token, request) && ok) { if (remove) relations.Remove(user); else relations[user] = "following"; Render(); }
                else if (visible) { if (!ok) SetStatus(L.Get("ui.paddock.load_failed")); await Refresh(token); }
            }
            finally { if (sameIdentity() && ownsPending()) { busyAuthors.Remove(user); if (visible) Render(); } }
        }
        void ChangeFilter(bool value)
        {
            if (updatingFilter || filter == value || !CanEdit) return;
            filter = value;
            updatingFilter = true; all.IsChecked = !value; following.IsChecked = value; updatingFilter = false;
            if (fixture == null) TryAction(() => _host.UseProfile(_profile, h => h.Store.SaveCoachSetting("ui_paddock_following", value.ToString())));
            if (visible) _ = Guarded(Refresh);
        }
        all.IsCheckedChanged += (_, _) => { if (all.IsChecked == true) ChangeFilter(false); };
        following.IsCheckedChanged += (_, _) => { if (following.IsChecked == true) ChangeFilter(true); };
        search.TextChanged += (_, _) => { if (visible) Render(); };
        _paddockSetVisible = show => { if (show == visible) return; visible = show; generation++;
            if (show) _ = Guarded(Refresh); };
        _translations.Add(() => { if (visible) Render(); });
        _profileRefresh.Add(() =>
        {
            generation++; identityGeneration++; posts.Clear(); relations.Clear(); drafts.Clear(); busyAuthors.Clear(); pendingReplies.Clear(); relationshipsKnown = loading = false;
            filter = false;
            if (fixture == null) _host.UseProfile(_profile, h => filter = bool.TryParse(h.Store.GetCoachSetting("ui_paddock_following"), out var saved) && saved);
            updatingFilter = true; all.IsChecked = !filter; following.IsChecked = filter; updatingFilter = false;
            search.Text = ""; if (visible) _ = Guarded(Refresh); else feed.Children.Clear();
        });
        updatingFilter = true; all.IsChecked = true; updatingFilter = false;
        return root;
    }
}
