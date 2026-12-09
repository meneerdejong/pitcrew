using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private async Task ShowSocialPlayerAsync(int userId, CancellationToken token, Action<string> say, Func<CancellationToken, Task> refreshFriends)
    {
        bool Valid() => Current(token) && token == _profile && token == _host.ProfileToken && !_closing;
        var client = SocialFor(token);
        if (client == null) { if (Valid()) say("ui.social.login_first"); return; }
        var page = await client.PlayerAsync(userId);
        if (!Valid()) return;
        if (page == null) { say("ui.social.failed"); return; }

        JsonElement? sessions = null;
        if (!page.SessionsHidden)
        {
            Task<JsonElement?>? request = null;
            if (!_host.UseProfile(token, h => request = h.Api.GetCommunityUserSessionsAsync(userId))) return;
            sessions = await request!;
            if (!Valid()) return;
        }

        var body = new StackPanel { Margin = new Thickness(16) };
        var window = new Window { Title = page.Name, Width = 460, Height = 560, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Navy, Foreground = Brushes.White, Content = new ScrollViewer { Content = body } };
        TextBlock Note(string text) => new() { Text = text, FontSize = 10, Foreground = Brush.Parse("#80ffffff"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2) };
        TextBlock Heading(string key) => new() { Text = L.Get(key), FontSize = 10, FontWeight = FontWeight.Bold, Foreground = Red, Margin = new Thickness(0, 10, 0, 4) };
        TextBlock Line(string text) => new() { Text = text, FontSize = 11, Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2) };
        Button ActionButton(string key, Func<Task> action)
        {
            var button = new Button { Content = L.Get(key), FontSize = 10, Padding = new Thickness(8, 3), Margin = new Thickness(3, 0), Background = Brush.Parse("#20ffffff"), Foreground = Brushes.White, BorderThickness = new Thickness(0) };
            button.Click += (_, _) => _ = Guarded(async _ => { button.IsEnabled = false; try { if (Valid()) await action(); } finally { button.IsEnabled = true; } });
            return button;
        }
        async Task Done(string? result)
        {
            if (!Valid()) return;
            window.Close();
            if (result != null) say(result);
            await refreshFriends(token);
        }
        body.Children.Add(new TextBlock { Text = page.Name, FontSize = 18, FontWeight = FontWeight.Bold, Foreground = Brushes.White });
        if (DateTime.TryParse(page.Since, out var since)) body.Children.Add(Note(L.Get("ui.profile.member_since", since.ToString("d", L.Culture))));
        var actions = new WrapPanel { Margin = new Thickness(-3, 6, 0, 0) };
        if (page.Relation == "none")
            actions.Children.Add(ActionButton("ui.social.add_friend", async () => { var result = await client.AskFriendAsync(page.Id); await Done(result == null ? "ui.social.failed" : result == "friends" ? "ui.social.now_friends" : "ui.social.request_sent"); }));
        if (page.Relation == "received")
            actions.Children.Add(ActionButton("ui.social.accept", async () => await Done(await client.AcceptFriendAsync(page.RequestId) ? "ui.social.now_friends" : "ui.social.failed")));
        if (page.Relation is "received" or "sent")
            actions.Children.Add(ActionButton(page.Relation == "sent" ? "ui.social.cancel" : "ui.social.decline", async () => await Done(await client.DropFriendRequestAsync(page.RequestId) ? null : "ui.social.failed")));
        if (page.Relation != "self")
            actions.Children.Add(ActionButton("ui.social.message", () => { window.Close(); _socialOpenChat?.Invoke(0, page.Id, page.Name); return Task.CompletedTask; }));
        body.Children.Add(actions);

        var hidden = L.Get("ui.profile.hidden");
        body.Children.Add(Heading("ui.profile.stats"));
        if (page.Stats == null) body.Children.Add(Note(hidden));
        else foreach (var (key, value) in page.Stats) body.Children.Add(Line($"{L.Get("ui.profile." + key)}: {value}"));
        body.Children.Add(Heading("ui.profile.teams"));
        if (page.Teams == null) body.Children.Add(Note(hidden));
        else foreach (var team in page.Teams) body.Children.Add(Line(team));
        body.Children.Add(Heading("ui.profile.recent"));
        if (page.SessionsHidden) body.Children.Add(Note(hidden));
        else
        {
            var shown = 0;
            if (sessions is { ValueKind: JsonValueKind.Object } answer && answer.TryGetProperty("sessions", out var list) && list.ValueKind == JsonValueKind.Array)
                foreach (var session in list.EnumerateArray().Take(10))
                {
                    string Field(string name) => session.ValueKind == JsonValueKind.Object && session.TryGetProperty(name, out var value) ? value.ToString() : "";
                    body.Children.Add(Line($"{Field("track_name")} · {Field("car_name")}")); shown++;
                }
            if (shown == 0) body.Children.Add(Note(L.Get("ui.profile.no_sessions")));
        }
        body.Children.Add(Heading("ui.profile.presets"));
        if (page.Presets == null) body.Children.Add(Note(hidden));
        else foreach (var preset in page.Presets) body.Children.Add(Line(preset));

        // The profile is private to the account that opened it; close it when that account changes.
        var registration = token.Register(() => Dispatcher.UIThread.Post(window.Close));
        window.Closed += (_, _) => registration.Dispose();
        if (!Valid()) { registration.Dispose(); return; }
        window.Show(this);
    }
}
