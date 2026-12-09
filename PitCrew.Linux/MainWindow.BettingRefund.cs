using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private Action<bool>? _refundVisibilityChanged;
    private Func<string, Task<JsonElement?>>? _refundGetFixture;
    private Func<string, object, Task<(int Status, JsonElement? Body)>>? _refundPostFixture;
    private Func<string, Task<string?>>? _refundConfirmFixture;

    private static bool RefundEligible(JsonElement book) => book.ValueKind == JsonValueKind.Object
        && book.TryGetProperty("eligible", out var flag) && flag.ValueKind == JsonValueKind.True
        && BetInt(book, "season_id") > 0 && BetInt(book, "round_number") > 0;

    private Control BettingRefundPanel()
    {
        var header = new TextBlock { FontSize = 15, FontWeight = FontWeight.SemiBold };
        var explanation = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var status = new TextBlock { Name = "refund_status", TextWrapping = TextWrapping.Wrap };
        var list = new StackPanel { Name = "refund_books", Spacing = 8 };
        var refresh = new Button { Name = "refund_refresh" };
        var more = new Button { Name = "refund_more", IsVisible = false };
        var panel = new StackPanel { Name = "refund_panel", Spacing = 8, Margin = new Thickness(12), Children = { header, explanation, refresh, status, list, more } };
        bool visible = false, busy = false; long generation = 0; int nextAfter = 0; Window? dialog = null;
        bool Valid(CancellationToken token, long request) => visible && Current(token) && token == _profile && request == generation;
        bool CanUse() => !_host.OfflineMode && _host.Api.IsLoggedIn || _host.OfflineMode && _refundGetFixture != null;
        async Task<JsonElement?> Get(CancellationToken token, string path)
        {
            if (_host.OfflineMode && _refundGetFixture != null) return await _refundGetFixture(path);
            Task<JsonElement?>? pending = null;
            return _host.UseProfile(token, h => pending = h.Api.GetJsonAsync(path)) ? await pending! : null;
        }
        async Task<(int Status, JsonElement? Body)> Post(CancellationToken token, string path, object payload)
        {
            if (_host.OfflineMode && _refundPostFixture != null) return await _refundPostFixture(path, payload);
            Task<(int, JsonElement?)>? pending = null;
            return _host.UseProfile(token, h => pending = h.Api.PostJsonWithStatusAsync(path, payload)) ? await pending! : (0, null);
        }
        async Task<string?> Confirm(string title)
        {
            if (_host.OfflineMode && _refundConfirmFixture != null) return await _refundConfirmFixture(title);
            var window = new Window { Title = L.Get("ui.refund.title"), Width = 500, SizeToContent = SizeToContent.Height,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = Navy };
            dialog = window;
            var reason = new TextBox { Name = "refund_reason", MaxLength = 255, PlaceholderText = L.Get("ui.refund.reason"), AcceptsReturn = true, MinHeight = 60 };
            var yes = new Button { Name = "refund_confirm", Content = L.Get("ui.refund.confirm"), IsEnabled = false };
            var no = new Button { Content = L.Get("x.cancel") };
            reason.TextChanged += (_, _) => yes.IsEnabled = !string.IsNullOrWhiteSpace(reason.Text);
            string? answer = null;
            yes.Click += (_, _) => { if (!string.IsNullOrWhiteSpace(reason.Text)) { answer = reason.Text.Trim(); window.Close(true); } };
            no.Click += (_, _) => window.Close(false);
            window.Content = new Border { Padding = new Thickness(22), Child = Stack(new TextBlock { Text = title + "\n\n" + L.Get("ui.refund.warning"), TextWrapping = TextWrapping.Wrap }, reason, Row(yes, no)) };
            try { return await window.ShowDialog<bool>(this) ? answer : null; }
            finally { if (ReferenceEquals(dialog, window)) dialog = null; }
        }
        async Task Refund(CancellationToken token, long request, JsonElement book, Button button)
        {
            if (busy || !Valid(token, request) || !RefundEligible(book)) return;
            busy = true; button.IsEnabled = false;
            try
            {
                var season = BetInt(book, "season_id"); var round = BetInt(book, "round_number");
                var title = BetText(book, "season_name") + " · " + L.Get("ui.bet.round_n", round) + " · " + BetText(book, "track");
                var reason = await Confirm(title);
                if (!Valid(token, request) || string.IsNullOrWhiteSpace(reason) || reason.Trim().Length > 255) return;
                var reply = await Post(token, $"/api/championship/secure/seasons/{season}/rounds/{round}/void", new { confirm = true, reason = reason.Trim() });
                if (!Valid(token, request)) return;
                if (reply.Status == 200 && reply.Body is { ValueKind: JsonValueKind.Object } body && body.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.True)
                {
                    status.Text = L.Get(body.TryGetProperty("replayed", out var replay) && replay.ValueKind == JsonValueKind.True ? "ui.refund.replayed" : "ui.refund.done");
                    button.IsEnabled = false; return;
                }
                var code = reply.Body is { } b ? BetText(b, "code") : "";
                status.Text = L.Get(reply.Status == 0 || reply.Status >= 500 ? "ui.refund.unknown" : code == "too_early" ? "ui.refund.too_early" : code == "result_exists" ? "ui.refund.result_exists" : "ui.refund.refused");
            }
            finally { busy = false; if (Valid(token, request) && status.Text != L.Get("ui.refund.done") && status.Text != L.Get("ui.refund.replayed")) button.IsEnabled = true; }
        }
        async Task Load(CancellationToken token, bool append)
        {
            if (!visible || !Current(token) || !CanUse()) { list.Children.Clear(); status.Text = L.Get("ui.refund.login"); return; }
            var request = ++generation; var cursor = append ? nextAfter : 0;
            if (!append) list.Children.Clear();
            more.IsVisible = false; status.Text = L.Get("x.loading");
            var root = await Get(token, "/api/championship/secure/refundable-books?after=" + cursor);
            if (!Valid(token, request)) return;
            if (root is not { ValueKind: JsonValueKind.Object } data || !data.TryGetProperty("success", out var success) || success.ValueKind != JsonValueKind.True || !data.TryGetProperty("books", out var books) || books.ValueKind != JsonValueKind.Array)
            { status.Text = L.Get("ui.refund.load_failed"); return; }
            status.Text = "";
            foreach (var book in books.EnumerateArray().Where(b => b.ValueKind == JsonValueKind.Object))
            {
                var title = BetText(book, "season_name") + " · " + L.Get("ui.bet.round_n", BetInt(book, "round_number")) + " · " + BetText(book, "track");
                var eligible = RefundEligible(book);
                var wait = BetInt(book, "wait_seconds");
                var detail = eligible ? L.Get("ui.refund.available") : wait > 0 ? L.Get("ui.refund.wait", (int)Math.Ceiling(wait / 3600.0)) : L.Get("ui.refund.wait_unknown");
                var action = new Button { Name = "refund_book_" + BetInt(book, "race_id"), Content = L.Get("ui.refund.action"), IsEnabled = eligible };
                action.Click += (_, _) => _ = Guarded(t => Refund(t, generation, book, action));
                list.Children.Add(new Border { Padding = new Thickness(10), Background = Brush.Parse("#08ffffff"), Child = Stack(new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap }, new TextBlock { Text = detail, TextWrapping = TextWrapping.Wrap }, action) });
            }
            if (list.Children.Count == 0) status.Text = L.Get("ui.refund.none");
            nextAfter = BetInt(data, "next_after"); more.IsVisible = nextAfter > 0;
        }
        refresh.Click += (_, _) => _ = Guarded(t => Load(t, false));
        more.Click += (_, _) => _ = Guarded(t => Load(t, true));
        _refundVisibilityChanged = now => { visible = now; generation++; if (!now) { dialog?.Close(false); dialog = null; } else _ = Guarded(t => Load(t, false)); };
        _profileRefresh.Add(() => { generation++; dialog?.Close(false); dialog = null; list.Children.Clear(); if (visible) _ = Guarded(t => Load(t, false)); });
        _translations.Add(() => { header.Text = L.Get("ui.refund.title"); explanation.Text = L.Get("ui.refund.explain"); refresh.Content = L.Get("ui.refund.refresh"); more.Content = L.Get("ui.refund.more"); if (visible) _ = Guarded(t => Load(t, false)); });
        header.Text = L.Get("ui.refund.title"); explanation.Text = L.Get("ui.refund.explain"); refresh.Content = L.Get("ui.refund.refresh"); more.Content = L.Get("ui.refund.more");
        return panel;
    }

    private async Task SmokeRefundAsync(Action<string, bool> check)
    {
        JsonElement Json(string value) => JsonSerializer.Deserialize<JsonElement>(value);
        var sent = new List<(string Path, string Payload)>();
        string? reason = null; int response = 200;
        _refundGetFixture = _ => Task.FromResult<JsonElement?>(Json("""{"success":true,"books":[{"race_id":11,"season_id":7,"season_name":"Cup","round_number":1,"track":"Spa","eligible":false,"wait_seconds":3600},{"race_id":12,"season_id":7,"season_name":"Cup","round_number":2,"track":"Monza","eligible":true}],"next_after":null}"""));
        _refundPostFixture = (path, payload) =>
        {
            sent.Add((path, JsonSerializer.Serialize(payload)));
            return Task.FromResult<(int, JsonElement?)>(response == 200 ? (200, Json("""{"success":true,"refunded":1}""")) : (response, null));
        };
        _refundConfirmFixture = _ => Task.FromResult(reason);
        try
        {
            Navigate("betting");
            var page = _pages["betting"];
            async Task Until(Func<bool> condition) { for (var i = 0; i < 100 && !condition(); i++) await Task.Delay(20); }
            await Until(() => FindNamed(page, "refund_book_12") != null);
            var waiting = (Button)FindNamed(page, "refund_book_11")!;
            var ready = (Button)FindNamed(page, "refund_book_12")!;
            check("refund_waiting_disabled", !waiting.IsEnabled && ready.IsEnabled);
            ready.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent)); await Task.Delay(60);
            check("refund_cancel_sends_nothing", sent.Count == 0);
            var delayed = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _refundConfirmFixture = _ => delayed.Task;
            ready.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            Navigate("dashboard"); delayed.SetResult("reason"); await Task.Delay(60);
            check("refund_hidden_sends_nothing", sent.Count == 0);
            _refundConfirmFixture = _ => Task.FromResult<string?>("  Test reason  ");
            Navigate("betting"); await Until(() => FindNamed(page, "refund_book_12") is Button { IsEnabled: true });
            ready = (Button)FindNamed(page, "refund_book_12")!;
            ready.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            await Until(() => sent.Count > 0);
            var payload = Json(sent[0].Payload);
            check("refund_confirm_sends_expected_race_once", sent.Count == 1 && sent[0].Path == "/api/championship/secure/seasons/7/rounds/2/void" && BetText(payload, "reason") == "Test reason" && payload.GetProperty("confirm").GetBoolean());
            check("refund_success_is_shown", ((TextBlock)FindNamed(page, "refund_status")!).Text == L.Get("ui.refund.done"));
            ((Button)FindNamed(page, "refund_refresh")!).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            await Until(() => FindNamed(page, "refund_book_12") is Button { IsEnabled: true });
            response = 0; ready = (Button)FindNamed(page, "refund_book_12")!;
            ready.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            await Until(() => sent.Count == 2);
            check("refund_missing_answer_not_retried", sent.Count == 2 && ((TextBlock)FindNamed(page, "refund_status")!).Text == L.Get("ui.refund.unknown"));
            Navigate("dashboard");
        }
        finally { _refundGetFixture = null; _refundPostFixture = null; _refundConfirmFixture = null; }
    }
}
