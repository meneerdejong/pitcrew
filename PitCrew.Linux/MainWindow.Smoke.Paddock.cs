using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private async Task SmokePaddockAsync(Action<string, bool> check)
    {
        static JsonElement Json(string text) { using var document = JsonDocument.Parse(text); return document.RootElement.Clone(); }
        var reads = new List<string>(); var writes = new List<(string Path, string Body)>(); var follows = new List<(int User, bool Remove)>();
        TaskCompletionSource<(bool Ok, JsonElement? Body)>? delayedLike = null;
        TaskCompletionSource<(bool Ok, JsonElement? Body)>? delayedReply = null;
        TaskCompletionSource<bool>? delayedFollow = null;
        var fixture = new PaddockFixture(path =>
        {
            reads.Add(path);
            if (path.StartsWith("/api/feed?", StringComparison.Ordinal)) return Task.FromResult<JsonElement?>(Json("""
                {"posts":[{"id":11,"user_id":7,"author_type":"user","author_name":"Tester","body":"First post","like_count":1,"comment_count":1,"user_liked":false},
                {"id":12,"author_type":"coach","coach_name":"fred","body":"Coach post","like_count":0,"comment_count":0}]}
                """));
            if (path == "/api/users/relationships") return Task.FromResult<JsonElement?>(Json("""{"relationships":[{"target_user_id":7,"type":"following"}]}"""));
            return Task.FromResult<JsonElement?>(Json("""{"comments":[{"coach_name":"jack","body":"Coach reply"}]}"""));
        }, (path, body) =>
        {
            writes.Add((path, JsonSerializer.Serialize(body)));
            if (path.EndsWith("/like", StringComparison.Ordinal)) return delayedLike?.Task
                ?? Task.FromResult<(bool, JsonElement?)>((true, Json("""{"liked":true,"like_count":2}""")));
            if (delayedReply != null) return delayedReply.Task;
            return Task.FromResult<(bool, JsonElement?)>((true, Json("""{"success":true}""")));
        }, (user, remove) => { follows.Add((user, remove)); return delayedFollow?.Task ?? Task.FromResult(true); });
        var previous = _paddockSetVisible; var page = PaddockPage(fixture); var visibility = _paddockSetVisible!;
        void Click(string name) => ((Button)FindNamed(page, name)!).RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        try
        {
            visibility(true); await Task.Delay(120);
            check("paddock_fake_loads_feed_and_coach_comments", FindNamed(page, "paddock_like_11") is Button
                && FindNamed(page, "paddock_like_12") is Button && reads.Contains("/api/feed/11/comments"));
            Click("paddock_like_11"); await Task.Delay(80);
            check("paddock_like_uses_server_response", writes.Count == 1 && writes[0].Path == "/api/feed/11/like"
                && ((Button)FindNamed(page, "paddock_like_11")!).Content?.ToString()?.StartsWith("♥") == true);
            Click("paddock_comments_11"); await Task.Delay(50);
            ((TextBox)FindNamed(page, "paddock_reply_11")!).Text = "Fixture reply"; await Task.Delay(50);
            Click("paddock_send_11"); await Task.Delay(100);
            using var reply = JsonDocument.Parse(writes[1].Body);
            check("paddock_reply_uses_post_endpoint", writes.Count == 2 && writes[1].Path == "/api/feed/11/comments"
                && reply.RootElement.GetProperty("body").GetString() == "Fixture reply");
            Click("paddock_author_11"); Click("paddock_follow_11"); await Task.Delay(50);
            check("paddock_unfollow_uses_relationship", follows.SequenceEqual([(7, true)]));
            ((RadioButton)FindNamed(page, "PaddockShowFollowing")!).IsChecked = true; await Task.Delay(100);
            check("paddock_following_filter_uses_api", reads.Contains("/api/feed?limit=30&following=1")
                && ((RadioButton)FindNamed(page, "PaddockShowAll")!).IsChecked == false);
            ((RadioButton)FindNamed(page, "PaddockShowAll")!).IsChecked = true; await Task.Delay(100);
            check("paddock_all_filter_can_be_restored", ((RadioButton)FindNamed(page, "PaddockShowFollowing")!).IsChecked == false);

            delayedFollow = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Click("paddock_author_11"); Click("paddock_follow_11"); visibility(false); visibility(true); await Task.Delay(100);
            Click("paddock_author_11");
            check("paddock_pending_follow_survives_tab_change", ((Button)FindNamed(page, "paddock_follow_11")!).IsEnabled == false);
            delayedFollow.SetResult(true); delayedFollow = null; await Task.Delay(120);
            Click("paddock_author_11");
            check("paddock_follow_reenabled_after_tab_change", ((Button)FindNamed(page, "paddock_follow_11")!).IsEnabled);

            Click("paddock_comments_11"); await Task.Delay(40);
            ((TextBox)FindNamed(page, "paddock_reply_11")!).Text = "Delayed reply"; await Task.Delay(40);
            delayedReply = new(TaskCreationOptions.RunContinuationsAsynchronously); Click("paddock_send_11");
            visibility(false); visibility(true); await Task.Delay(100); Click("paddock_comments_11");
            check("paddock_pending_reply_cannot_be_resent_after_tab_change", ((TextBox)FindNamed(page, "paddock_reply_11")!).IsEnabled == false
                && ((Button)FindNamed(page, "paddock_send_11")!).IsEnabled == false);
            var pendingCount = writes.Count; Click("paddock_send_11"); await Task.Delay(40);
            check("paddock_pending_reply_rejects_duplicate_action", writes.Count == pendingCount);
            delayedReply.SetResult((true, Json("""{"success":true}"""))); delayedReply = null; await Task.Delay(100);
            check("paddock_delayed_reply_clears_original_draft", ((TextBox)FindNamed(page, "paddock_reply_11")!).Text == ""
                && ((TextBox)FindNamed(page, "paddock_reply_11")!).IsEnabled);
            delayedLike = new(TaskCreationOptions.RunContinuationsAsynchronously); Click("paddock_like_11");
            RefreshProfile(); delayedLike.SetResult((true, Json("""{"liked":true,"like_count":99}"""))); await Task.Delay(100);
            check("paddock_old_profile_like_cannot_change_new_view", ((Button)FindNamed(page, "paddock_like_11")!).Content?.ToString()?.StartsWith("♡") == true);
        }
        finally { visibility(false); _paddockSetVisible = previous; }
    }
}
