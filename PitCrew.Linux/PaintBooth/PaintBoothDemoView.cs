using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;

namespace PitCrewSharp.LinuxApp.PaintBooth;

/// <summary>Offline, unauthenticated demo. The containing dashboard or window owns and disposes the view.</summary>
internal sealed class PaintBoothDemoView : ContentControl, IDisposable
{
    private readonly PaintBoothDemoServer _server;
    private readonly NativeWebView _browser = new();
    private GtkPaintBoothNavigation? _navigation;
    private int _generation, _disposed;
    private readonly PaintBoothVisibilitySync _visibility;
    internal Uri Origin => _server.Origin;
    internal NativeWebView Browser => _browser;

    internal PaintBoothDemoView(Assembly assets)
    {
        if (!OperatingSystem.IsLinux() || !NativeLibrary.TryLoad("libwebkit2gtk-4.1.so.0", out var webkit))
            throw new PlatformNotSupportedException("WebKitGTK 4.1 is unavailable.");
        NativeLibrary.Free(webkit);
        _server = PaintBoothDemoServer.ForProcess(assets);
        _visibility = new PaintBoothVisibilitySync(ApplyVisibilityAsync, TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(150));
        _browser.EnvironmentRequested += (_, e) =>
        {
            e.EnableDevTools = false;
            if (e is GtkWebViewEnvironmentRequestedEventArgs gtk)
            { gtk.ExperimentalOffscreen = true; gtk.EphemeralDataManager = true; }
        };
        _browser.AdapterCreated += async (_, _) => await AttachNavigationAsync();
        _browser.NavigationCompleted += (_, e) => { if (e.IsSuccess) SyncVisibility(); };
        _browser.AdapterDestroyed += (_, _) =>
        {
            _generation++;
            // The guard disconnects itself on the native widget destroy signal, after this event.
            _navigation = null;
        };
        PropertyChanged += (_, e) => { if (e.Property == IsVisibleProperty) SyncVisibility(); };
        AttachedToVisualTree += (_, _) => SyncVisibility();
        Content = _browser;
    }

    // NativeWebView can finish a script after another tab switch. Number each change and let the
    // page ignore stale scripts; NavigationCompleted repeats the latest state after a reload.
    internal void SyncVisibility() => _visibility.Request();

    private async Task<bool> ApplyVisibilityAsync(long revision)
    {
        if (Volatile.Read(ref _disposed) != 0) return false;
        var minimized = TopLevel.GetTopLevel(this) is Window { WindowState: WindowState.Minimized };
        var script = PaintBoothFrameGate.Script(Origin, !IsEffectivelyVisible || minimized, revision);
        var answer = (await _browser.InvokeScript(script))?.Trim();
        return answer is "true" or "\"true\"";
    }

    private async Task AttachNavigationAsync()
    {
        var generation = ++_generation;
        if (Volatile.Read(ref _disposed) != 0 || _browser.TryGetPlatformHandle() is not IGtkWebViewPlatformHandle gtk || gtk.WebKitWebView == IntPtr.Zero) return;
        try
        {
            var guard = await GtkPaintBoothNavigation.AttachAsync(gtk.WebKitWebView, IsOwnOrigin, _ => { },
                () => Volatile.Read(ref _disposed) == 0 && generation == Volatile.Read(ref _generation));
            if (guard == null) return;
            // The adapter can be destroyed while GTK is attaching the signal. If this view has
            // since been replaced, release the retained widget and callbacks immediately.
            if (Volatile.Read(ref _disposed) != 0 || generation != Volatile.Read(ref _generation))
            { guard.Dispose(); return; }
            _navigation = guard;
            _browser.Navigate(Origin);
        }
        catch (Exception) { /* Fail closed: do not load the page without the native navigation guard. */ }
    }

    private bool IsOwnOrigin(Uri? uri) => uri is { IsAbsoluteUri: true } && uri.Scheme == Uri.UriSchemeHttp &&
        uri.Host == "127.0.0.1" && uri.Port == Origin.Port && uri.UserInfo.Length == 0;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _visibility.Dispose();
        void Detach() { _generation++; _browser.IsVisible = false; Content = null; }
        if (Dispatcher.UIThread.CheckAccess()) Detach(); else Dispatcher.UIThread.Post(Detach);
        // The process-owned read-only origin stays reserved through asynchronous GTK teardown.
    }
}
