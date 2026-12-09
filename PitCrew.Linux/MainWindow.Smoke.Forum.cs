using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private async Task SmokeForumAsync(Action<string, bool> check)
    {
        static JsonElement Json(string value) { using var document = JsonDocument.Parse(value); return document.RootElement.Clone(); }
        var requests = new List<(string Path, string Body)>(); bool locked = false;
        TaskCompletionSource<(bool Ok, JsonElement? Body)>? delayed = null;
        TaskCompletionSource<JsonElement?>? delayedRead = null;
        var fixture = new ForumFixture(path => !path.Contains("?page=") && delayedRead != null ? delayedRead.Task : Task.FromResult<JsonElement?>(path.Contains("?page=")
                ? Json("""{"topics":[{"id":1,"title":"Fixture","author_name":"Tester","reply_count":1,"is_pinned":true}]}""")
                : Json(locked ? """{"topic":{"id":1,"title":"Fixture","is_locked":true},"replies":[]}"""
                    : """{"topic":{"id":1,"title":"Fixture","is_locked":false,"body":"Existing"},"replies":[]}""")),
            (path, body) =>
            {
                requests.Add((path, JsonSerializer.Serialize(body)));
                return delayed?.Task ?? Task.FromResult<(bool, JsonElement?)>((true,
                    path == "/api/forum/topics" ? Json("""{"topic":{"id":1}}""") : Json("""{"success":true}""")));
            });
        var previous = _forumSetVisible; var page = ForumPage(fixture); var visibility = _forumSetVisible!;
        void Click(string name) => ((Button)FindNamed(page, name)!).RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        try
        {
            visibility(true); await Task.Delay(80);
            check("forum_fake_lists_native_topics", FindNamed(page, "forum_topic_1") is Button);
            delayedRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Click("forum_topic_1"); Click("forum_back"); await Task.Delay(40);
            delayedRead.SetResult(Json("""{"topic":{"id":1,"title":"Old"},"replies":[]}""")); delayedRead = null; await Task.Delay(50);
            check("forum_late_topic_cannot_replace_list", FindNamed(page, "forum_topic_1") is Button && FindNamed(page, "forum_reply") == null);
            Click("forum_topic_1"); await Task.Delay(80);
            var reply = (TextBox)FindNamed(page, "forum_reply")!; reply.Text = "Fixture reply"; await Task.Delay(40);
            Click("forum_post_reply"); await Task.Delay(100);
            check("forum_fake_posts_reply_with_real_contract", requests.Count == 1 && requests[0].Path == "/api/forum/topics/1/replies"
                && JsonDocument.Parse(requests[0].Body).RootElement.GetProperty("body").GetString() == "Fixture reply");
            Click("forum_back"); await Task.Delay(50); locked = true; Click("forum_topic_1"); await Task.Delay(60);
            check("forum_locked_topic_cannot_be_replied_to", FindNamed(page, "forum_reply") == null && FindNamed(page, "forum_post_reply") == null);
            Click("forum_back"); await Task.Delay(50); Click("forum_new_topic");
            Click("forum_post_topic"); await Task.Delay(40);
            check("forum_empty_topic_is_not_sent", requests.Count == 1);
            ((TextBox)FindNamed(page, "forum_title")!).Text = "New topic";
            ((TextBox)FindNamed(page, "forum_new_body")!).Text = "Fixture body"; await Task.Delay(40);
            Click("forum_post_topic"); await Task.Delay(100);
            using var posted = JsonDocument.Parse(requests[1].Body);
            check("forum_fake_creates_topic_with_real_contract", requests.Count == 2 && requests[1].Path == "/api/forum/topics"
                && posted.RootElement.GetProperty("title").GetString() == "New topic" && posted.RootElement.GetProperty("body").GetString() == "Fixture body");
            locked = false; visibility(false); visibility(true); await Task.Delay(80);
            reply = (TextBox)FindNamed(page, "forum_reply")!; reply.Text = "Old profile"; await Task.Delay(40);
            delayed = new(TaskCreationOptions.RunContinuationsAsynchronously); Click("forum_post_reply");
            RefreshProfile(); delayed.SetResult((true, Json("""{"success":true}"""))); await Task.Delay(100);
            check("forum_late_post_cannot_restore_previous_profile", FindNamed(page, "forum_reply") == null && FindNamed(page, "forum_new_topic") != null);
            var calls = requests.Count;
            var rejected = await ForumSafePostAsync(() => false, () => { requests.Add(("unexpected", "")); return Task.FromResult<(bool, JsonElement?)>((true, null)); });
            check("forum_stale_profile_never_starts_post", !rejected.Ok && requests.Count == calls);
        }
        finally { visibility(false); _forumSetVisible = previous; }
    }
}
