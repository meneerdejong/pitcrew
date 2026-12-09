using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.App;

/// <summary>
/// PaintBooth in the dashboard. The painter is a web page, served by the app's own helper on 127.0.0.1:4590 and shown in
/// WebView2. A WebView2 cannot draw inside the main window: that window is transparent (AllowsTransparency), and a child window
/// of a layered window stays invisible. So the painter lives in this borderless window, owned by the main window and kept
/// exactly over the PaintBooth tab (<see cref="Dock"/>). "Own window" turns it into a normal, resizable window for serious
/// painting; closing that puts it back in the tab.
/// </summary>
internal sealed class PaintBoothView : Window
{
    public const string Origin = "http://127.0.0.1:4590";

    private readonly WebView2 _web = new() { DefaultBackgroundColor = System.Drawing.Color.FromArgb(0x10, 0x10, 0x14) };
    private Task? _start;
    private string? _token;
    private string? _tokenScriptId;
    private bool _pageReady;
    private bool _ownerClosing;
    private Rect _docked = Rect.Empty;

    /// <summary>In its own window instead of over the tab.</summary>
    public bool PoppedOut { get; private set; }

    /// <summary>Why the painter cannot be shown (no WebView2 runtime, ...), or null. The tab shows it instead.</summary>
    public string? Problem { get; private set; }

    /// <summary>Something the tab shows changed: popped out or back, or a problem.</summary>
    public event Action? Changed;

    public event Action<string, string>? Log;

    public PaintBoothView(Window owner)
    {
        Owner = owner;
        Title = "PitCrew PaintBooth";
        Icon = owner.Icon;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = owner.Topmost;
        Background = new SolidColorBrush(Color.FromRgb(0x10, 0x10, 0x14));
        Content = _web;
        owner.Closing += (_, _) => _ownerClosing = true;
        Closing += (_, e) =>
        {
            // The close button of the own window: back into the tab, not gone.
            if (PoppedOut && !_ownerClosing) { e.Cancel = true; DockBack(); }
        };
    }

    /// <summary>PitCrew closes: really close (the own window's close button only puts it back in the tab).</summary>
    public void CloseForGood()
    {
        _ownerClosing = true;
        Close();
    }

    /// <summary>Over <paramref name="target"/> (the tab's viewport), in screen coordinates; shown if it was not.</summary>
    public void Dock(FrameworkElement target)
    {
        if (PoppedOut || Problem != null) return;
        var source = PresentationSource.FromVisual(target);
        if (source?.CompositionTarget == null) return;
        var fromDevice = source.CompositionTarget.TransformFromDevice;
        var rect = new Rect(fromDevice.Transform(target.PointToScreen(new Point(0, 0))),
                            fromDevice.Transform(target.PointToScreen(new Point(target.ActualWidth, target.ActualHeight))));
        if (rect != _docked)
        {
            _docked = rect;
            Left = rect.Left;
            Top = rect.Top;
            Width = rect.Width;
            Height = rect.Height;
        }
        if (!IsVisible) Show();
    }

    /// <summary>The tab is not showing (another tab, drawer closed, window minimised).</summary>
    public void Undock()
    {
        if (!PoppedOut && IsVisible) Hide();
    }

    public void PopOut()
    {
        if (PoppedOut) { Activate(); return; }
        PoppedOut = true;
        _docked = Rect.Empty;
        Topmost = false;             // a big painting window should not stay on top of everything, like the HUD does
        WindowStyle = WindowStyle.SingleBorderWindow;
        ResizeMode = ResizeMode.CanResize;
        ShowInTaskbar = true;
        var area = SystemParameters.WorkArea;
        Width = Math.Min(1500, area.Width - 60);
        Height = Math.Min(950, area.Height - 60);
        Left = area.Left + (area.Width - Width) / 2;
        Top = area.Top + (area.Height - Height) / 2;
        if (!IsVisible) Show();
        Activate();
        Log?.Invoke("PaintBooth", "own window");
        Changed?.Invoke();
    }

    public void DockBack()
    {
        if (!PoppedOut) return;
        PoppedOut = false;
        WindowState = WindowState.Normal;
        Topmost = Owner?.Topmost ?? false;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Hide();
        Log?.Invoke("PaintBooth", "back in the dashboard");
        Changed?.Invoke();       // the main window docks it again if the tab is showing
    }

    /// <summary>Starts WebView2 and loads the painter, once (again after a failure).</summary>
    public Task EnsureStartedAsync() => _start ??= StartAsync();

    private async Task StartAsync()
    {
        try
        {
            // Not next to the exe (Program Files is read-only): the browser profile (the painter's settings, the cache).
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PitCrew", "WebView2");
            var env = await CoreWebView2Environment.CreateAsync(null, folder);
            await _web.EnsureCoreWebView2Async(env);
            var core = _web.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            // Only the painter in here; its links (the helper download, PitCrew's website) open in the normal browser.
            core.NewWindowRequested += (_, e) => { e.Handled = true; OpenOutside(e.Uri); };
            core.NavigationStarting += (_, e) =>
            {
                if (IsPainter(e.Uri) || e.Uri.StartsWith("blob:", StringComparison.Ordinal) || e.Uri.StartsWith("data:", StringComparison.Ordinal)) return;
                e.Cancel = true;
                OpenOutside(e.Uri);
            };
            // What the painter answers to the gallery's "open this livery" (it runs on after ExecuteScriptAsync returns).
            core.WebMessageReceived += (_, e) =>
            {
                if (!IsPainter(e.Source)) return;
                try
                {
                    using var doc = JsonDocument.Parse(e.WebMessageAsJson);
                    var m = doc.RootElement;
                    if (!m.TryGetProperty("livery", out var lid)) return;
                    if (m.TryGetProperty("error", out var err))
                        Log?.Invoke("PaintBoothError", $"open livery {lid}: {err}");
                    else
                        Log?.Invoke("PaintBooth", $"livery {lid}: {(m.TryGetProperty("result", out var r) ? r.ToString() : "done")}");
                }
                catch (JsonException) { /* not ours */ }
            };
            core.NavigationCompleted += (_, e) =>
            {
                _pageReady = e.IsSuccess && IsPainter(core.Source);
                if (!e.IsSuccess) Log?.Invoke("PaintBoothError", $"page did not load: {e.WebErrorStatus}");
            };
            await ApplyTokenAsync();
            core.Navigate(Origin + "/");
            Problem = null;
            Log?.Invoke("PaintBooth", "started");
        }
        catch (WebView2RuntimeNotFoundException)
        {
            Fail(L.Get("ui.paintbooth.no_webview"), "no WebView2 runtime");
        }
        catch (Exception ex)
        {
            Fail(L.Get("ui.paintbooth.failed", ex.Message), ex.Message);
        }
    }

    private void Fail(string text, string log)
    {
        Problem = text;
        Log?.Invoke("PaintBoothError", log);
        Undock();
        Changed?.Invoke();
    }

    /// <summary>After a failure (the tab's Reload): try to start again.</summary>
    public void Retry()
    {
        if (Problem == null) return;
        Problem = null;
        _start = null;
        Changed?.Invoke();
    }

    /// <summary>
    /// The PitCrew login for the painter (sharing to the gallery, your own private liveries): the painter reads it from its
    /// localStorage, like on the website. Only on the painter's own address; null (logged out) removes it.
    /// </summary>
    public async Task SetTokenAsync(string? token)
    {
        _token = token;
        if (_web.CoreWebView2 != null) await ApplyTokenAsync();
    }

    private async Task ApplyTokenAsync()
    {
        var core = _web.CoreWebView2;
        if (_tokenScriptId != null) core.RemoveScriptToExecuteOnDocumentCreated(_tokenScriptId);
        var write = _token == null
            ? "localStorage.removeItem('pitcrew_token')"
            : $"localStorage.setItem('pitcrew_token', {JsonSerializer.Serialize(_token)})";
        var script = $"if (location.origin === '{Origin}') {{ try {{ {write}; window.dispatchEvent(new Event('paintbooth-host-auth-changed')); }} catch (e) {{ }} }}";
        _tokenScriptId = await core.AddScriptToExecuteOnDocumentCreatedAsync(script);
        if (_pageReady) await core.ExecuteScriptAsync(script);
    }

    public void Reload()
    {
        if (_web.CoreWebView2 == null) return;
        _web.CoreWebView2.Navigate(Origin + "/");
    }

    /// <summary>
    /// A livery from the app's gallery, in the painter: painted onto your own car when <paramref name="apply"/> and it is that
    /// car, otherwise shown on the shared car model. A painter without the host API (an older standalone helper on the port)
    /// or one that is still loading gets it as ?livery= in the address.
    /// </summary>
    public async Task OpenLiveryAsync(int id, bool apply)
    {
        await EnsureStartedAsync();
        var core = _web.CoreWebView2;
        if (core == null) return;
        bool hostApi = _pageReady && await core.ExecuteScriptAsync("typeof window.paintBooth === 'object'") == "true";
        if (hostApi)
        {
            // The painter's answer comes back as a web message (see WebMessageReceived): logged, so a livery that does not
            // open says why.
            await core.ExecuteScriptAsync(
                "(function () { var post = function (m) { try { window.chrome.webview.postMessage(m); } catch (e) { } };" +
                $" window.paintBooth.openLivery({id}, {(apply ? "true" : "false")}).then(function (r) {{ post({{ livery: {id}, result: String(r) }}); }}," +
                " function (e) { var s = document.getElementById('status'); if (s) s.textContent = 'Could not open this livery: ' + e.message;" +
                $" post({{ livery: {id}, error: String(e && e.message || e) }}); }}); }})()");
        }
        else
        {
            core.Navigate($"{Origin}/?livery={id}");
        }
        Log?.Invoke("PaintBooth", $"open livery {id}{(apply ? " (apply)" : "")} via {(hostApi ? "host API" : "address")}");
    }

    /// <summary>The car in the painter now, to offer "Apply to my car" in the gallery; null when unknown.</summary>
    public async Task<(string Game, string Id, bool Own)?> CurrentCarAsync()
    {
        if (!_pageReady || _web.CoreWebView2 == null) return null;
        try
        {
            var result = await _web.CoreWebView2.ExecuteScriptAsync(
                "JSON.stringify(window.paintBooth && window.paintBooth.currentCar ? window.paintBooth.currentCar() : null)");
            // ExecuteScriptAsync gives the result as JSON: here a JSON string that holds the JSON of the car.
            var inner = JsonSerializer.Deserialize<string>(result);
            if (string.IsNullOrEmpty(inner) || inner == "null") return null;
            using var doc = JsonDocument.Parse(inner);
            var r = doc.RootElement;
            string? game = r.TryGetProperty("game", out var g) && g.ValueKind == JsonValueKind.String ? g.GetString() : null;
            string? car = r.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.String ? i.GetString() : null;
            bool own = r.TryGetProperty("own", out var o) && o.ValueKind == JsonValueKind.True;
            return game != null && car != null ? (game, car, own) : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return null; }
    }

    private static bool IsPainter(string? uri) =>
        Uri.TryCreate(uri, UriKind.Absolute, out var u) && u.Scheme == "http" && u.Port == 4590 && (u.Host is "127.0.0.1" or "localhost");

    private void OpenOutside(string uri)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")) return;
        try { Process.Start(new ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true }); }
        catch (Exception ex) { Log?.Invoke("PaintBoothError", $"open {u.Host}: {ex.Message}"); }
    }
}
