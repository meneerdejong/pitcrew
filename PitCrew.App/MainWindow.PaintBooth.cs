using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PitCrewSharp.Services.Localization;
using PitCrewSharp.Services.PaintBooth;

namespace PitCrewSharp.App;

/// <summary>
/// PaintBooth: de livery-schilder van PitCrew. De schilder zelf is een webpagina. Wat een browser niet kan is de auto's uit de
/// eigen spelinstallatie lezen en een klaar gemaakte livery in de map van het spel zetten. Dat doet deze helper, op
/// 127.0.0.1:4590 en nergens anders; zie PaintBoothServer voor wie hem mag aanroepen. Vanaf 0.8.3 serveert de helper ook de
/// schilder zelf, en staat die in het dashboard (tab PaintBooth, zie <see cref="PaintBoothView"/>), met ernaast de gallerij van
/// wat anderen deelden (tab Gallery, hier met de app zelf gebouwd).
///
/// De helper draait zolang PitCrew draait. Hij leest niets en schrijft niets zolang PaintBooth hem niet vraagt.
/// </summary>
public partial class MainWindow
{
    private const int PaintBoothTab = 7;
    private const int GalleryTab = 8;
    private const int GalleryPageSize = 24;

    private readonly PaintBoothServer _paintBoothServer = new() { Site = new EmbeddedSite(typeof(MainWindow).Assembly).Get };
    private PaintBoothView? _paintBoothView;

    private void StartPaintBoothHelper()
    {
        try
        {
            if (_paintBoothServer.Start())
                LogAction("PaintBoothHelper", $"listening on 127.0.0.1:{_paintBoothServer.Port}");
            else
                // Most likely the standalone PaintBooth Helper: it serves the same painter, so the tab still works.
                LogAction("PaintBoothHelper", _paintBoothServer.LastError ?? "start failed");
        }
        catch (Exception ex)
        {
            // PaintBooth is een extra: als de poort niet open kan mag PitCrew zelf daar niet door haperen.
            LogAction("PaintBoothHelperError", ex.Message);
        }

        // The painter's window follows the tab: moved, resized, minimised, another tab, the drawer closed.
        LocationChanged += (_, _) => UpdatePaintBoothView();
        SizeChanged += (_, _) => UpdatePaintBoothView();
        StateChanged += (_, _) => UpdatePaintBoothView();
        IsVisibleChanged += (_, _) => UpdatePaintBoothView();
        // Also the first time: when the tab is chosen its content has no size yet, that comes with the next layout pass.
        PaintBoothViewport.LayoutUpdated += (_, _) =>
        {
            if (_dashboardActiveTab == PaintBoothTab || _paintBoothView?.IsVisible == true) UpdatePaintBoothView();
        };
        _apiClient.OnLoginStatusChanged += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            if (_paintBoothView != null) _ = _paintBoothView.SetTokenAsync(PaintBoothToken());
        });
    }

    private void StopPaintBoothHelper()
    {
        try { _paintBoothView?.CloseForGood(); } catch { /* bij het afsluiten niet meer relevant */ }
        try { _paintBoothServer.Dispose(); } catch { /* bij het afsluiten niet meer relevant */ }
    }

    /// <summary>
    /// The login for the painter, only for PitCrew's own server: the painter always talks to api.pitcrewdrive.nl, and a token
    /// of another server means nothing there.
    /// </summary>
    private string? PaintBoothToken() =>
        _apiClient.IsLoggedIn && _apiClient.BaseUrl.TrimEnd('/').Equals("https://api.pitcrewdrive.nl", StringComparison.OrdinalIgnoreCase)
            ? _apiClient.AuthToken : null;

    private PaintBoothView PaintBoothViewInstance()
    {
        if (_paintBoothView != null) return _paintBoothView;
        var view = new PaintBoothView(this);
        view.Log += (action, detail) => LogAction(action, detail);
        view.Changed += () => { ShowPaintBoothState(); UpdatePaintBoothView(); };
        _ = view.SetTokenAsync(PaintBoothToken());
        _paintBoothView = view;
        return view;
    }

    /// <summary>Keeps the painter over the PaintBooth tab while that shows, and out of sight otherwise.</summary>
    private void UpdatePaintBoothView()
    {
        bool showing = _dashboardExpanded && _dashboardActiveTab == PaintBoothTab && IsVisible && WindowState != WindowState.Minimized
                       && PaintBoothViewport.IsVisible && PaintBoothViewport.ActualWidth > 20 && PaintBoothViewport.ActualHeight > 20;
        if (!showing)
        {
            _paintBoothView?.Undock();
            return;
        }
        var view = PaintBoothViewInstance();
        _ = view.EnsureStartedAsync();
        view.Dock(PaintBoothViewport);
    }

    /// <summary>What the tab itself says (under the painter's window, so only seen without it).</summary>
    private void ShowPaintBoothState()
    {
        var view = _paintBoothView;
        PaintBoothMessage.Text = view?.Problem ?? (view?.PoppedOut == true ? L.Get("ui.paintbooth.popped_out") : L.Get("ui.paintbooth.loading"));
        PaintBoothDockButton.Visibility = view?.PoppedOut == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private void PaintBoothPop_Click(object sender, RoutedEventArgs e)
    {
        var view = PaintBoothViewInstance();
        _ = view.EnsureStartedAsync();
        view.PopOut();
    }

    private void PaintBoothDock_Click(object sender, RoutedEventArgs e) => _paintBoothView?.DockBack();

    private void PaintBoothReload_Click(object sender, RoutedEventArgs e)
    {
        LogAction("PaintBooth", "reload");
        if (_paintBoothView?.Problem != null) { _paintBoothView.Retry(); UpdatePaintBoothView(); return; }     // tries WebView2 again
        _paintBoothView?.Reload();
    }

    private void PaintBoothBrowser_Click(object sender, RoutedEventArgs e)
    {
        LogAction("PaintBooth", "open in browser");
        try { Process.Start(new ProcessStartInfo(PaintBoothView.Origin + "/") { UseShellExecute = true }); }
        catch (Exception ex) { LogAction("PaintBoothError", ex.Message); }
    }

    // ═══════════════════════════════════════════════════════════════
    // Gallery: what PitCrew users shared from PaintBooth
    // ═══════════════════════════════════════════════════════════════

    private int _galleryPage = 1;
    private bool _galleryLoading;
    private readonly Dictionary<int, BitmapImage> _galleryThumbs = new();
    private static readonly (string Key, string Name, string Short)[] GalleryGames =
    {
        ("ams2", "Automobilista 2", "AMS2"), ("ac", "Assetto Corsa", "AC"), ("beamng", "BeamNG.drive", "BeamNG"), ("lmu", "Le Mans Ultimate", "LMU"),
    };

    private async Task LoadGalleryTabAsync()
    {
        if (_galleryLoading) return;
        _galleryLoading = true;
        try
        {
            if (GalleryGameCombo.Items.Count == 0)
            {
                GalleryGameCombo.Items.Add(new ComboBoxItem { Content = L.Get("ui.gallery.all_games"), Tag = "" });
                foreach (var g in GalleryGames) GalleryGameCombo.Items.Add(new ComboBoxItem { Content = g.Name, Tag = g.Key });
                GalleryGameCombo.SelectedIndex = 0;
            }
            GalleryMineCheck.Visibility = _apiClient.IsLoggedIn ? Visibility.Visible : Visibility.Collapsed;
            if (!_apiClient.IsLoggedIn) GalleryMineCheck.IsChecked = false;
            bool mine = GalleryMineCheck.IsChecked == true;
            // The server's list of your own has no game filter. (Hidden rather than disabled: see GalleryCard.)
            GalleryGameCombo.Visibility = mine ? Visibility.Collapsed : Visibility.Visible;
            string game = (GalleryGameCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "";

            GalleryStatusText.Text = L.Get("ui.gallery.loading");
            var result = await _apiClient.GetLiveriesAsync(_galleryPage, GalleryPageSize, game, mine);
            var car = _paintBoothView != null ? await _paintBoothView.CurrentCarAsync() : null;

            GalleryPanel.Children.Clear();
            if (result is not { } r || !r.TryGetProperty("liveries", out var list) || list.ValueKind != JsonValueKind.Array)
            {
                GalleryStatusText.Text = L.Get("ui.gallery.error");
                GalleryPager.Visibility = Visibility.Collapsed;
                return;
            }
            foreach (var livery in list.EnumerateArray()) GalleryPanel.Children.Add(GalleryCard(livery, car, mine));

            int total = r.TryGetProperty("total", out var t) && t.TryGetInt32(out var tv) ? tv : list.GetArrayLength();
            int pages = Math.Max(1, (total + GalleryPageSize - 1) / GalleryPageSize);
            _galleryHasMore = r.TryGetProperty("has_more", out var more) && more.ValueKind == JsonValueKind.True;
            // One page: no pager. Otherwise the arrow that leads nowhere is faded (not disabled: see GalleryCard).
            GalleryPager.Visibility = pages > 1 ? Visibility.Visible : Visibility.Collapsed;
            GalleryPageText.Text = L.Get("ui.gallery.page", _galleryPage, pages);
            GalleryPrevButton.Opacity = _galleryPage > 1 ? 1 : 0.3;
            GalleryNextButton.Opacity = _galleryHasMore ? 1 : 0.3;
            GalleryStatusText.Text = list.GetArrayLength() > 0 ? "" : L.Get(mine ? "ui.gallery.empty_mine" : "ui.gallery.empty");
        }
        catch (Exception ex)
        {
            LogAction("GalleryError", ex.Message);
            GalleryStatusText.Text = L.Get("ui.gallery.error");
        }
        finally
        {
            _galleryLoading = false;
        }
    }

    private FrameworkElement GalleryCard(JsonElement l, (string Game, string Id, bool Own)? car, bool mine)
    {
        static string Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        int id = l.TryGetProperty("id", out var idv) && idv.TryGetInt32(out var i) ? i : 0;
        string title = Str(l, "title"), game = Str(l, "game"), carId = Str(l, "car_id");
        string carName = Str(l, "car_name") is { Length: > 0 } n ? n : carId;
        bool hasModel = l.TryGetProperty("has_mesh", out var hm) && hm.ValueKind == JsonValueKind.True;
        bool isPublic = !l.TryGetProperty("is_public", out var pub) || pub.ValueKind != JsonValueKind.False;
        // Apply: the painter has your own copy of this very car loaded (from your game files).
        bool canApply = car is { Own: true } c && c.Game == game && c.Id == carId;

        var thumb = new Image { Height = 124, Stretch = Stretch.UniformToFill };
        _ = LoadGalleryThumbAsync(thumb, id);
        // The picture is only the preview: clicking it shows the livery on the car in 3D (the painter, in the PaintBooth tab).
        if (hasModel)
        {
            thumb.Cursor = System.Windows.Input.Cursors.Hand;
            thumb.ToolTip = L.Get("ui.gallery.view_hint");
            thumb.MouseLeftButtonUp += async (_, _) => await OpenLiveryInPaintBoothAsync(id, false);
        }

        string gameShort = GalleryGames.FirstOrDefault(g => g.Key == game).Short ?? game;
        var meta = L.Get("ui.gallery.meta", gameShort, carName, Str(l, "username"));
        if (!isPublic) meta += " · " + L.Get("ui.gallery.private");

        // (No disabled buttons: WPF's default disabled look is a white block on this dark panel.)
        var buttons = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        if (hasModel) buttons.Children.Add(GalleryButton(L.Get("ui.gallery.open"), async () => await OpenLiveryInPaintBoothAsync(id, false)));
        if (canApply) buttons.Children.Add(GalleryButton(L.Get("ui.gallery.apply"), async () => await OpenLiveryInPaintBoothAsync(id, true)));
        if (mine) buttons.Children.Add(GalleryButton(L.Get("ui.gallery.delete"), async () => await DeleteLiveryAsync(id, title)));

        var body = new StackPanel { Margin = new Thickness(10, 8, 10, 10) };
        body.Children.Add(new TextBlock { Text = title, Foreground = Brushes.White, FontSize = 12, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        body.Children.Add(new TextBlock { Text = meta, Foreground = new SolidColorBrush(Color.FromArgb(0x90, 0xFF, 0xFF, 0xFF)), FontSize = 10, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 0) });
        if (!hasModel)
            body.Children.Add(new TextBlock { Text = L.Get("ui.gallery.no_model"), Foreground = new SolidColorBrush(Color.FromArgb(0x70, 0xFF, 0xFF, 0xFF)), FontSize = 10, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) });
        body.Children.Add(buttons);

        var stack = new StackPanel();
        stack.Children.Add(thumb);
        stack.Children.Add(body);
        return new Border
        {
            Width = 236, Margin = new Thickness(0, 0, 12, 12), CornerRadius = new CornerRadius(8), ClipToBounds = true,
            Background = new SolidColorBrush(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x20, 0xFF, 0xFF, 0xFF)), BorderThickness = new Thickness(1),
            Child = stack,
        };
    }

    private static Button GalleryButton(string text, Func<Task> action)
    {
        var b = new Button
        {
            Content = text, FontSize = 10, Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 0, 6, 4), Cursor = System.Windows.Input.Cursors.Hand,
            Background = new SolidColorBrush(Color.FromArgb(0x30, 0xE6, 0x39, 0x46)), Foreground = Brushes.White, BorderThickness = new Thickness(0),
        };
        bool busy = false;
        b.Click += async (_, _) =>
        {
            if (busy) return;
            busy = true;
            b.Opacity = 0.5;
            try { await action(); } finally { busy = false; b.Opacity = 1; }
        };
        return b;
    }

    private async Task LoadGalleryThumbAsync(Image target, int id)
    {
        if (id <= 0) return;
        if (!_galleryThumbs.TryGetValue(id, out var bitmap))
        {
            var bytes = await _apiClient.GetLiveryThumbAsync(id);
            if (bytes == null) return;
            try
            {
                bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.DecodePixelWidth = 472;
                bitmap.StreamSource = new MemoryStream(bytes);
                bitmap.EndInit();
                bitmap.Freeze();
                _galleryThumbs[id] = bitmap;
            }
            catch (Exception ex) when (ex is NotSupportedException or FileFormatException or InvalidOperationException) { return; }
        }
        target.Source = bitmap;
    }

    /// <summary>A livery from the gallery in the painter: the PaintBooth tab opens with it.</summary>
    private async Task OpenLiveryInPaintBoothAsync(int id, bool apply)
    {
        if (id <= 0) return;
        if (_dashboardActiveTab != PaintBoothTab && _paintBoothView?.PoppedOut != true) SetDashboardActiveTab(PaintBoothTab);
        var view = PaintBoothViewInstance();
        if (view.PoppedOut) view.Activate();
        await view.OpenLiveryAsync(id, apply);
    }

    private async Task DeleteLiveryAsync(int id, string title)
    {
        if (MessageBox.Show(this, L.Get("ui.gallery.delete_confirm", title), "PaintBooth", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        LogAction("GalleryDelete", id.ToString());
        if (await _apiClient.DeleteLiveryAsync(id))
        {
            _galleryThumbs.Remove(id);
            await LoadGalleryTabAsync();
        }
        else
        {
            GalleryStatusText.Text = L.Get("ui.gallery.delete_failed");
        }
    }

    private void GalleryGameCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _galleryLoading) return;
        _galleryPage = 1;
        _ = LoadGalleryTabAsync();
    }

    private void GalleryMine_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _galleryLoading) return;
        _galleryPage = 1;
        _ = LoadGalleryTabAsync();
    }

    private void GalleryRefresh_Click(object sender, RoutedEventArgs e) => _ = LoadGalleryTabAsync();

    private void GalleryPrev_Click(object sender, RoutedEventArgs e)
    {
        if (_galleryPage <= 1) return;
        _galleryPage--;
        _ = LoadGalleryTabAsync();
    }

    private void GalleryNext_Click(object sender, RoutedEventArgs e)
    {
        if (!_galleryHasMore) return;
        _galleryPage++;
        _ = LoadGalleryTabAsync();
    }

    private bool _galleryHasMore;
}
