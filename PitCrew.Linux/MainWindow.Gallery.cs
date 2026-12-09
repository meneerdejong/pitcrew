using System.Net.Http.Headers;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private Action? _galleryVisibilityChanged;
    private bool _gallerySelected;
    private Func<bool>? _galleryVisible;
    private CancellationToken _galleryTestImageToken;
    private Func<string, object?[], Task<JsonElement?>>? _galleryFixture;
    private static readonly HttpClient GalleryImages = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(10) };
    private sealed record GalleryGame(string Code, string Label) { public override string ToString() => Label; }
    private enum GalleryDeleteResult { Cancelled, Stale, Failed, Deleted }
    private static async Task<GalleryDeleteResult> DeleteGalleryWithConfirmation(Func<Task<bool>> confirm, Func<bool> current, Func<Task<bool>> delete)
    {
        if (!await confirm()) return GalleryDeleteResult.Cancelled;
        if (!current()) return GalleryDeleteResult.Stale;
        return await delete() ? GalleryDeleteResult.Deleted : GalleryDeleteResult.Failed;
    }
    private static string GalleryText(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
    private static int GalleryInt(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) ? n : 0;
    private static bool GalleryBool(JsonElement e, string name, bool fallback = false) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var value)
        && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : fallback;
    private static Uri GalleryPainterUri(string origin, int id)
    {
        var root = new Uri(origin);
        if (root.Scheme != Uri.UriSchemeHttp || root.Host != "127.0.0.1" || id <= 0) throw new ArgumentException("PaintBooth origin or livery");
        return new Uri(root, "?livery=" + id.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }
    private static Uri? GalleryThumbnailUri(string? baseAddress, int id)
    {
        if (id <= 0 || !Uri.TryCreate(baseAddress, UriKind.Absolute, out var root) || root.Scheme != Uri.UriSchemeHttps
            || root.UserInfo.Length > 0 || root.Query.Length > 0 || root.Fragment.Length > 0) return null;
        var path = root.GetLeftPart(UriPartial.Path).TrimEnd('/') + "/api/liveries/" + id.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/thumb?w=640";
        return Uri.TryCreate(path, UriKind.Absolute, out var result) ? result : null;
    }
    private static bool GalleryImageSafe(byte[] bytes)
    {
        if (bytes.Length == 0 || bytes.Length > 4_000_000) return false;
        try
        {
            using var data = SkiaSharp.SKData.CreateCopy(bytes); using var codec = SkiaSharp.SKCodec.Create(data);
            if (codec == null || codec.EncodedFormat is not (SkiaSharp.SKEncodedImageFormat.Png or SkiaSharp.SKEncodedImageFormat.Jpeg or SkiaSharp.SKEncodedImageFormat.Webp)) return false;
            var info = codec.Info;
            return info.Width > 0 && info.Height > 0 && info.Width <= 2048 && info.Height <= 2048 && (long)info.Width * info.Height <= 4_000_000;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException) { return false; }
    }
    private Control GalleryPage()
    {
        var source = new Views.WindowsSourceLayout(action => _translations.Add(action));
        Action? refreshAction = null, previousAction = null, nextAction = null;
        source.Clicks["GalleryRefresh_Click"] = () => refreshAction?.Invoke();
        source.Clicks["GalleryPrev_Click"] = () => previousAction?.Invoke();
        source.Clicks["GalleryNext_Click"] = () => nextAction?.Invoke();
        var page = source.Build("DashContentGallery"); page.IsVisible = true;
        T Get<T>(string name) where T : Control => (T)source.Named[name];
        var game = Get<ComboBox>("GalleryGameCombo"); var mine = Get<CheckBox>("GalleryMineCheck");
        var cards = Get<WrapPanel>("GalleryPanel"); var pager = Get<Control>("GalleryPager");
        var previous = Get<Button>("GalleryPrevButton"); var next = Get<Button>("GalleryNextButton");
        var pageText = Get<TextBlock>("GalleryPageText"); var status = Get<TextBlock>("GalleryStatusText");
        int pageNumber = 1; long generation = 0; bool hasMore = false, filling = false, wasVisible = false;
        bool Visible() => _dashboardExpanded && _dashboardRoute == "community" && _gallerySelected && !_closing;
        _galleryVisible = Visible;
        CancellationTokenSource? pageRequest = null;
        var imageSlots = new SemaphoreSlim(4, 4);
        var bitmaps = new List<Bitmap>();
        var games = new[] { new GalleryGame("", L.Get("ui.gallery.all_games")), new GalleryGame("ams2", "Automobilista 2"),
            new GalleryGame("ac", "Assetto Corsa"), new GalleryGame("beamng", "BeamNG.drive"), new GalleryGame("lmu", "Le Mans Ultimate") };
        filling = true; game.ItemsSource = games; game.SelectedIndex = 0; filling = false;
        bool Valid(CancellationToken token, long request) => Current(token) && request == generation;
        void ClearCards()
        {
            pageRequest?.Cancel(); pageRequest?.Dispose(); pageRequest = null;
            cards.Children.Clear(); foreach (var bitmap in bitmaps) bitmap.Dispose(); bitmaps.Clear();
        }
        async Task<JsonElement?> List(CancellationToken token, int pageIndex, string gameCode, bool isMine)
        {
            if (_host.OfflineMode && _galleryFixture != null) return await _galleryFixture("list", [pageIndex, gameCode, isMine]);
            Task<JsonElement?>? pending = null;
            return _host.UseProfile(token, h => pending = h.Api.GetLiveriesAsync(pageIndex, 24, gameCode, isMine)) ? await pending! : null;
        }
        async Task<byte[]?> Thumbnail(CancellationToken token, int id)
        {
            if (_host.OfflineMode) return null;
            string? baseAddress = null, accessToken = null;
            if (!_host.UseProfile(token, h => { baseAddress = h.Api.BaseUrl; accessToken = h.Api.AuthToken; })) return null;
            var uri = GalleryThumbnailUri(baseAddress, id); if (uri == null) return null;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token); deadline.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                using var message = new HttpRequestMessage(HttpMethod.Get, uri);
                if (!string.IsNullOrEmpty(accessToken)) message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                using var response = await GalleryImages.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
                if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength is > 4_000_000) return null;
                await using var input = await response.Content.ReadAsStreamAsync(deadline.Token);
                using var buffer = new MemoryStream(); var chunk = new byte[16384]; int length;
                while ((length = await input.ReadAsync(chunk, deadline.Token)) > 0)
                { if (buffer.Length + length > 4_000_000) return null; buffer.Write(chunk, 0, length); }
                return buffer.ToArray();
            }
            catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException or ArgumentException) { return null; }
        }
        async Task LoadThumb(CancellationToken token, long request, Image image, TextBlock warning, int id)
        {
            if (id <= 0 || _host.OfflineMode) return;
            try
            {
                await imageSlots.WaitAsync(token);
                byte[]? bytes;
                try { bytes = await Thumbnail(token, id); }
                finally { imageSlots.Release(); }
                if (!Valid(token, request) || token.IsCancellationRequested) return;
                if (bytes == null) { warning.IsVisible = true; return; }
                var bitmap = await Task.Run(() =>
                {
                    if (!GalleryImageSafe(bytes)) return null;
                    using var data = new MemoryStream(bytes); return new Bitmap(data);
                }, token);
                if (!Valid(token, request) || token.IsCancellationRequested) { bitmap?.Dispose(); return; }
                if (bitmap == null) { warning.IsVisible = true; return; }
                bitmaps.Add(bitmap); image.Source = bitmap; warning.IsVisible = false;
            }
            catch (Exception error) when (error is OperationCanceledException or IOException or InvalidOperationException or ArgumentException) { if (Valid(token, request)) warning.IsVisible = true; }
        }
        async Task<bool> ConfirmDelete(string title)
        {
            var dialog = new Window { Title = "PaintBooth", Width = 480, Height = 200, CanResize = false,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = Navy };
            var yes = new Button { Content = L.Get("ui.linux.continue") }; var no = new Button { Content = L.Get("x.cancel") };
            yes.Click += (_, _) => dialog.Close(true); no.Click += (_, _) => dialog.Close(false);
            dialog.Content = new Border { Padding = new Thickness(22), Child = Stack(new TextBlock { Text = L.Get("ui.gallery.delete_confirm", title), TextWrapping = TextWrapping.Wrap }, Row(yes, no)) };
            return await dialog.ShowDialog<bool>(this);
        }
        async Task Delete(CancellationToken token, long request, int id, string title)
        {
            bool CanDelete() => Valid(token, request) && mine.IsChecked == true && (_host.Api.IsLoggedIn || _host.OfflineMode && _galleryFixture != null);
            var result = await DeleteGalleryWithConfirmation(() => ConfirmDelete(title), CanDelete, async () =>
            {
                if (_host.OfflineMode && _galleryFixture != null)
                {
                    var fake = await _galleryFixture("delete", [id]);
                    return fake is { ValueKind: JsonValueKind.Object } f && GalleryBool(f, "success");
                }
                Task<bool>? pending = null;
                return _host.UseProfile(token, h => pending = h.Api.DeleteLiveryAsync(id)) && await pending!;
            });
            if (!CanDelete()) return;
            if (result == GalleryDeleteResult.Deleted) await Load(token);
            else if (result == GalleryDeleteResult.Failed) status.Text = L.Get("ui.gallery.delete_failed");
        }
        async Task Open(CancellationToken token, long request, int id)
        {
            if (!Valid(token, request) || _host.OfflineMode || id <= 0) return;
            var url = _integrations.StartPaintBooth(typeof(MainWindow).Assembly);
            if (Valid(token, request)) await Launcher.LaunchUriAsync(GalleryPainterUri(url, id));
        }
        Button ActionButton(string key, Func<CancellationToken, Task> action)
        {
            bool busy = false;
            var button = new Button { Content = L.Get(key), FontSize = 10, Padding = new Thickness(10, 4), Margin = new Thickness(0, 0, 6, 4),
                Background = Brush.Parse("#30e63946"), Foreground = Brushes.White, BorderThickness = new Thickness(0) };
            button.Click += async (_, _) =>
            {
                if (busy) return; busy = true;
                try { await Guarded(action, button); } finally { busy = false; }
            };
            return button;
        }
        Control Card(JsonElement item, CancellationToken token, long request, bool isMine)
        {
            var id = GalleryInt(item, "id"); var title = GalleryText(item, "title"); var code = GalleryText(item, "game");
            var carId = GalleryText(item, "car_id"); var car = GalleryText(item, "car_name"); if (car.Length == 0) car = carId;
            var hasModel = GalleryBool(item, "has_mesh"); var isPublic = GalleryBool(item, "is_public");
            var image = new Image { Height = 124, Stretch = Stretch.UniformToFill };
            var warning = new TextBlock { Text = L.Get("ui.gallery.error"), TextWrapping = TextWrapping.Wrap, FontSize = 10, IsVisible = false };
            _ = LoadThumb(token, request, image, warning, id);
            var buttons = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
            if (hasModel && isPublic && id > 0)
            {
                var open = ActionButton("ui.gallery.open", nextToken => Open(nextToken, request, id)); open.Name = "gallery_open_" + id; buttons.Children.Add(open);
            }
            if (isMine && id > 0)
            {
                var delete = ActionButton("ui.gallery.delete", nextToken => Delete(nextToken, request, id, title)); delete.Name = "gallery_delete_" + id; buttons.Children.Add(delete);
            }
            var shortGame = code switch { "ams2" => "AMS2", "ac" => "AC", "beamng" => "BeamNG", "lmu" => "LMU", _ => code };
            var meta = L.Get("ui.gallery.meta", shortGame, car, GalleryText(item, "username")); if (!isPublic) meta += " · " + L.Get("ui.gallery.private");
            var body = new StackPanel { Margin = new Thickness(10, 8, 10, 10) };
            body.Children.Add(new TextBlock { Text = title, Foreground = Brushes.White, FontSize = 12, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            body.Children.Add(new TextBlock { Text = meta, Foreground = Brush.Parse("#90ffffff"), FontSize = 10, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 0) });
            if (!hasModel) body.Children.Add(new TextBlock { Text = L.Get("ui.gallery.no_model"), Foreground = Brush.Parse("#70ffffff"), FontSize = 10, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) });
            body.Children.Add(buttons);
            var content = new StackPanel(); content.Children.Add(image); content.Children.Add(warning); content.Children.Add(body);
            return new Border { Name = "gallery_livery_" + id, Width = 236, Margin = new Thickness(0, 0, 12, 12), CornerRadius = new CornerRadius(8), ClipToBounds = true,
                Background = Brush.Parse("#14ffffff"), BorderBrush = Brush.Parse("#20ffffff"), BorderThickness = new Thickness(1), Child = content };
        }
        async Task Load(CancellationToken token)
        {
            var request = ++generation; ClearCards();
            var isMine = mine.IsChecked == true && (_host.Api.IsLoggedIn || _host.OfflineMode && _galleryFixture != null);
            mine.IsVisible = _host.Api.IsLoggedIn || _host.OfflineMode && _galleryFixture != null;
            if (!mine.IsVisible) { filling = true; mine.IsChecked = false; filling = false; }
            game.IsVisible = !isMine;
            var gameCode = (game.SelectedItem as GalleryGame)?.Code ?? "";
            status.Text = L.Get("ui.gallery.loading"); pager.IsVisible = false;
            if (_host.OfflineMode && _galleryFixture == null) { status.Text = L.Get("ui.gallery.error"); return; }
            pageRequest = CancellationTokenSource.CreateLinkedTokenSource(token); var imageToken = pageRequest.Token;
            if (_host.OfflineMode) _galleryTestImageToken = imageToken;
            var response = await List(token, pageNumber, gameCode, isMine);
            if (!Valid(token, request)) return;
            if (response is not { ValueKind: JsonValueKind.Object } root || !root.TryGetProperty("liveries", out var entries) || entries.ValueKind != JsonValueKind.Array)
            { status.Text = L.Get("ui.gallery.error"); return; }
            foreach (var entry in entries.EnumerateArray()) if (entry.ValueKind == JsonValueKind.Object) cards.Children.Add(Card(entry, imageToken, request, isMine));
            var total = GalleryInt(root, "total"); var pages = Math.Max(1, (total + 23) / 24); hasMore = GalleryBool(root, "has_more");
            pager.IsVisible = pages > 1; pageText.Text = L.Get("ui.gallery.page", pageNumber, pages);
            previous.Opacity = pageNumber > 1 ? 1 : .3; next.Opacity = hasMore ? 1 : .3;
            status.Text = cards.Children.Count > 0 ? "" : L.Get(isMine ? "ui.gallery.empty_mine" : "ui.gallery.empty");
        }
        refreshAction = () => _ = Guarded(Load);
        previousAction = () => { if (pageNumber > 1) { pageNumber--; _ = Guarded(Load); } };
        nextAction = () => { if (hasMore) { pageNumber++; _ = Guarded(Load); } };
        game.SelectionChanged += (_, _) => { if (!filling && CanEdit) { pageNumber = 1; _ = Guarded(Load); } };
        mine.IsCheckedChanged += (_, _) => { if (!filling && CanEdit) { pageNumber = 1; _ = Guarded(Load); } };
        _galleryVisibilityChanged = () =>
        {
            var visible = Visible();
            if (visible == wasVisible) return;
            wasVisible = visible;
            if (visible) _ = Guarded(Load);
            else { generation++; ClearCards(); }
        };
        _translations.Add(() =>
        {
            var selected = (game.SelectedItem as GalleryGame)?.Code ?? ""; filling = true;
            try { games[0] = new GalleryGame("", L.Get("ui.gallery.all_games")); game.ItemsSource = games.ToArray(); game.SelectedItem = games.FirstOrDefault(g => g.Code == selected); }
            finally { filling = false; }
            if (Visible()) _ = Guarded(Load);
        });
        _profileRefresh.Add(() =>
        {
            generation++; ClearCards(); pageNumber = 1; hasMore = false; status.Text = ""; pager.IsVisible = false;
            filling = true; mine.IsChecked = false; game.SelectedIndex = 0; filling = false;
            if (Visible()) _ = Guarded(Load);
        });
        Closed += (_, _) => { generation++; ClearCards(); imageSlots.Dispose(); };
        return page;
    }
    private async Task SmokeGalleryAsync(Action<string, bool> check)
    {
        var writes = 0;
        var cancelled = await DeleteGalleryWithConfirmation(() => Task.FromResult(false), () => true, () => { writes++; return Task.FromResult(true); });
        var stale = await DeleteGalleryWithConfirmation(() => Task.FromResult(true), () => false, () => { writes++; return Task.FromResult(true); });
        var deleted = await DeleteGalleryWithConfirmation(() => Task.FromResult(true), () => true, () => { writes++; return Task.FromResult(true); });
        check("gallery_delete_requires_confirmation_and_current_profile", cancelled == GalleryDeleteResult.Cancelled && stale == GalleryDeleteResult.Stale && deleted == GalleryDeleteResult.Deleted && writes == 1);
        check("gallery_thumbnail_preserves_api_prefix", GalleryThumbnailUri("https://example.org:8443/pitcrew/", 7)?.ToString() == "https://example.org:8443/pitcrew/api/liveries/7/thumb?w=640"
            && GalleryThumbnailUri("https://example.org", 7)?.ToString() == "https://example.org/api/liveries/7/thumb?w=640"
            && GalleryThumbnailUri("http://example.org/pitcrew", 7) == null && GalleryThumbnailUri("https://example.org/pitcrew?key=value", 7) == null);
        check("gallery_painter_url_is_local_without_credentials", GalleryPainterUri("http://127.0.0.1:4590/", 7).ToString() == "http://127.0.0.1:4590/?livery=7");
        check("gallery_rejects_invalid_thumbnail", !GalleryImageSafe([1, 2, 3]) && !GalleryImageSafe(new byte[4_000_001]));
        var delayed = new TaskCompletionSource<JsonElement?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var hiddenResponse = new TaskCompletionSource<JsonElement?>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool delayForHide = false;
        var calls = new List<(int Page, string Game, bool Mine)>();
        JsonElement Json(string value) => JsonSerializer.Deserialize<JsonElement>(value);
        _galleryFixture = (action, args) =>
        {
            if (action != "list") return Task.FromResult<JsonElement?>(null);
            int number = (int)args[0]!; string code = (string)args[1]!; bool mine = (bool)args[2]!;
            calls.Add((number, code, mine));
            if (calls.Count == 1) return delayed.Task;
            if (delayForHide) { delayForHide = false; return hiddenResponse.Task; }
            var id = mine ? 3 : number == 2 ? 2 : 1;
            return Task.FromResult<JsonElement?>(Json($"{{\"liveries\":[{{\"id\":{id},\"title\":\"Fixture\",\"game\":\"ams2\",\"car_id\":\"car\",\"username\":\"Tester\",\"has_mesh\":true,\"is_public\":{(mine ? "false" : "true")}}}],\"total\":48,\"has_more\":{(number == 1 ? "true" : "false")}}}"));
        };
        try
        {
            Navigate("community");
            var page = _pages["community"];
            ((Button)FindNamed(page, "community_showroom")!).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            await Task.Delay(50);
            var panel = (WrapPanel)FindNamed(page, "GalleryPanel")!;
            var game = (ComboBox)FindNamed(page, "GalleryGameCombo")!;
            game.SelectedIndex = 1; await Task.Delay(100);
            delayed.SetResult(Json("{\"liveries\":[{\"id\":99,\"title\":\"Stale\"}],\"total\":1,\"has_more\":false}"));
            await Task.Delay(100);
            check("gallery_stale_page_does_not_overwrite_filter", panel.Children.OfType<Border>().Any(c => c.Name == "gallery_livery_1") && panel.Children.OfType<Border>().All(c => c.Name != "gallery_livery_99"));
            check("gallery_public_open_action", FindNamed(page, "gallery_open_1") != null && FindNamed(page, "gallery_delete_1") == null);
            ((Button)FindNamed(page, "GalleryNextButton")!).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            await Task.Delay(100);
            check("gallery_pagination", calls.Any(c => c.Page == 2 && c.Game == "ams2") && FindNamed(page, "gallery_livery_2") != null);
            ((CheckBox)FindNamed(page, "GalleryMineCheck")!).IsChecked = true;
            await Task.Delay(100);
            check("gallery_mine_resets_page_and_shows_delete", calls.Any(c => c.Page == 1 && c.Mine) && FindNamed(page, "gallery_delete_3") != null && !game.IsVisible);
            check("gallery_private_livery_has_no_public_browser_action", FindNamed(page, "gallery_open_3") == null);
            check("showroom_in_community_without_gallery_navigation", !_navigation.ContainsKey("gallery") && _galleryVisible?.Invoke() == true);
            ((Button)FindNamed(page, "community_paddock")!).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            check("showroom_hides_on_other_community_tab", _galleryVisible?.Invoke() == false && panel.Children.Count == 0);
            ((Button)FindNamed(page, "community_showroom")!).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            await Task.Delay(100);
            delayForHide = true; ((CheckBox)FindNamed(page, "GalleryMineCheck")!).IsChecked = false;
            Navigate("settings");
            check("gallery_stays_visible_with_settings_open", _galleryVisible?.Invoke() == true);
            var previousToken = _galleryTestImageToken;
            ToggleDrawer(false); await Task.Delay(100);
            hiddenResponse.SetResult(Json("{\"liveries\":[{\"id\":88,\"title\":\"Hidden\"}],\"total\":1,\"has_more\":false}"));
            await Task.Delay(50);
            check("gallery_hidden_cancels_thumbnails", _galleryVisible?.Invoke() == false && previousToken.IsCancellationRequested && panel.Children.Count == 0);
            ToggleDrawer(false); await Task.Delay(100);
            check("gallery_reopen_loads_again", _galleryVisible?.Invoke() == true && panel.Children.Count > 0 && !_galleryTestImageToken.IsCancellationRequested);
            RefreshProfile();
            check("gallery_profile_discards_old_cards", panel.Children.OfType<Border>().All(c => c.Name != "gallery_livery_3"));
            Navigate("dashboard");
        }
        finally { _galleryFixture = null; }
    }

}
