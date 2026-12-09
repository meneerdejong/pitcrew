using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform;
using PitCrewSharp.LinuxApp.PaintBooth;
using PitCrewSharp.LinuxApp.Views;

internal static class Probe
{
    internal static int Fails;
    [STAThread] private static int Main(string[] args)
    {
        var b = AppBuilder.Configure<ProbeApp>().UsePlatformDetect(); if (args.FirstOrDefault() == "wayland") b.UseWayland();
        b.StartWithClassicDesktopLifetime(args); return Fails == 0 ? 0 : 1;
    }
}
internal sealed class ProbeApp : Application
{
    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var window = new PaintBoothDemoWindow(Assembly.GetExecutingAssembly()) { Width = 480, Height = 320 };
            desktop.MainWindow = window;
            _ = new Runner(window, desktop).Run();
        }
        base.OnFrameworkInitializationCompleted();
    }
}
internal sealed class Runner(PaintBoothDemoWindow window, IClassicDesktopStyleApplicationLifetime desktop)
{
    private int fails;
    private void Check(string name, bool passed) { Console.WriteLine((passed ? "PASS " : "FAIL ") + name); if (!passed) fails++; }
    internal async Task Run()
    {
        try
        {
            using var helperTrap = TrapServer.TryFixedPort(4590);
            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(3) };
            var root = await http.GetAsync(window.Origin);
            var csp = string.Join(" ", root.Headers.GetValues("Content-Security-Policy"));
            Check("owned_site_and_csp", root.StatusCode == HttpStatusCode.OK && csp.Contains("connect-src 'self'") && csp.Contains("form-action 'none'"));
            Check("helper_api_unavailable", (await http.GetAsync(new Uri(window.Origin, "api/helper"))).StatusCode == HttpStatusCode.NotFound);
            using var request = new HttpRequestMessage(HttpMethod.Get, window.Origin); request.Headers.Host = "attacker.invalid";
            var hostDenied = false; try { using var ignored = await http.SendAsync(request); } catch (HttpRequestException) { hostDenied = true; }
            Check("foreign_host_rejected", hostDenied);
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window.Browser.NavigationCompleted += (_, e) => { if (e.IsSuccess) ready.TrySetResult(); };
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(15)); await Task.Delay(7000);
            var page = await window.Browser.InvokeScript("JSON.stringify({status:document.querySelector('#status')?.textContent,webgl:!!document.querySelector('#gl')?.getContext('webgl2'),helper:getComputedStyle(document.querySelector('#helperRow')).display,account:getComputedStyle(document.querySelector('#galleryAccount').closest('details')).display})");
            Console.WriteLine("PAGE=" + page);
            Check("real_painter_demo_webgl_and_disabled_account_helper", page?.Contains("Example car loaded") == true && page.Contains("\"webgl\":true") && page.Contains("\"helper\":\"none\"") && page.Contains("\"account\":\"none\""));
            var paint = await window.Browser.InvokeScript("(()=>{document.querySelector('#colorAll').click();return document.querySelector('#status').textContent})()");
            Check("demo_paint_action_works", paint?.Contains("Coloured all panels") == true);
            var gtk = (IGtkWebViewPlatformHandle)window.Browser.TryGetPlatformHandle()!;
            var frame = await GtkWebSnapshot.CaptureAsync(gtk.WebKitWebView, CancellationToken.None);
            Check("native_snapshot_supported_at_small_window", frame is { Width: > 0, Height: > 0 });
            window.Demo.IsVisible = false; await Task.Delay(700);
            window.Demo.IsVisible = true; await Task.Delay(1500);
            var againGtk = window.Browser.TryGetPlatformHandle() as IGtkWebViewPlatformHandle;
            var shownFrame = againGtk == null ? null : await GtkWebSnapshot.CaptureAsync(againGtk.WebKitWebView, CancellationToken.None);
            var firstRed = RedPixels(frame); var shownRed = RedPixels(shownFrame);
            var sameStatus = await window.Browser.InvokeScript("document.querySelector('#status')?.textContent || ''");
            Console.WriteLine("HIDE_SHOW_RED_BEFORE=" + firstRed + " AFTER=" + shownRed + " STATUS=" + sameStatus);
            Check("hidden_visible_preserves_paint", firstRed > 200 && shownRed > firstRed * 0.8 && shownRed < firstRed * 1.2 && sameStatus?.Contains("Coloured all panels") == true);
            var thrown = await FailedConnectionProbe(gtk.WebKitWebView, true);
            var zero = await FailedConnectionProbe(gtk.WebKitWebView, false);
            var destroyThrown = await FailedDestroyConnectionProbe(gtk.WebKitWebView, true);
            var destroyZero = await FailedDestroyConnectionProbe(gtk.WebKitWebView, false);
            for (var i = 0; i < 3 && (thrown.Marker.IsAlive || zero.Marker.IsAlive || destroyThrown.Marker.IsAlive || destroyZero.Marker.IsAlive); i++)
            { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); await Task.Delay(50); }
            Check("failed_native_signal_registration_releases_gc_handles", thrown.Expected && zero.Expected && destroyThrown.Expected && destroyZero.Expected && !thrown.Marker.IsAlive && !zero.Marker.IsAlive && !destroyThrown.Marker.IsAlive && !destroyZero.Marker.IsAlive);
            using var trap = new TrapServer();
            await window.Browser.InvokeScript("(()=>{window.__test=new Image();window.__test.src='" + trap.Origin + "image';fetch('" + trap.Origin + "steal',{mode:'no-cors'}).catch(()=>{});navigator.sendBeacon('" + trap.Origin + "beacon','fake');return true})()");
            await Task.Delay(1000);
            Check("csp_blocks_other_local_origin", trap.Requests == 0);
            if (helperTrap != null)
            {
                await window.Browser.InvokeScript("(()=>{fetch('http://127.0.0.1:4590/api/helper',{mode:'no-cors'}).catch(()=>{});return true})()");
                await Task.Delay(500);
                Check("csp_blocks_fixed_helper_port", helperTrap.Requests == 0);
            }
            else Console.WriteLine("SKIP fixed_helper_port_already_in_use");
            window.Browser.Navigate(trap.Origin); await Task.Delay(700);
            Check("native_guard_blocks_other_top_navigation", trap.Requests == 0 && (await window.Browser.InvokeScript("location.origin"))?.Contains(window.Origin.GetLeftPart(UriPartial.Authority)) == true);
            var guardField = typeof(PaintBoothDemoView).GetField("_navigation", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var guard = guardField.GetValue(window.Demo)!;
            var disposedField = typeof(GtkPaintBoothNavigation).GetField("_disposed", BindingFlags.Instance | BindingFlags.NonPublic)!;
            bool guardActiveAtDetach = false;
            window.Browser.AdapterDestroyed += (_, _) => guardActiveAtDetach |= (int)disposedField.GetValue(guard)! == 0;
            var readyAgain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window.Content = null; await Task.Delay(500);
            window.Browser.NavigationCompleted += (_, e) => { if (e.IsSuccess) readyAgain.TrySetResult(); };
            window.Content = window.Demo;
            await readyAgain.Task.WaitAsync(TimeSpan.FromSeconds(12));
            string? again = null;
            for (int i = 0; i < 30; i++)
            {
                await Task.Delay(300);
                again = await window.Browser.InvokeScript("document.querySelector('#status')?.textContent || ''");
                if (again?.Contains("Example car loaded") == true) break;
            }
            Console.WriteLine("REATTACH_STATUS=" + again);
            Check("dashboard_detach_and_reattach_reloads_demo", again?.Contains("Example car loaded") == true);
            Check("native_guard_active_when_adapter_destroyed", guardActiveAtDetach);
            Check("native_guard_cleaned_after_widget_destroy", (int)disposedField.GetValue(guard)! == 1);
            await window.Browser.InvokeScript("(()=>{fetch('" + trap.Origin + "after-reattach',{mode:'no-cors'}).catch(()=>{});return true})()"); await Task.Delay(400);
            Check("restrictions_remain_after_dashboard_reattach", trap.Requests == 0);
            gtk = (IGtkWebViewPlatformHandle)window.Browser.TryGetPlatformHandle()!;
            var owned = gtk.WebKitWebView; g_object_ref(owned);
            var port = window.Origin.Port; window.Close(); await Task.Delay(500);
            Check("closed_window_keeps_owned_server_while_native_reference_exists", !CanBind(port) && (await http.GetAsync(window.Origin)).StatusCode == HttpStatusCode.OK);
            await GtkPaintBoothMain.InvokeAsync(() => g_object_unref(owned));
            await Task.Delay(700);
            Check("owned_server_remains_alive_until_process_exit", !CanBind(port) && (await http.GetAsync(window.Origin)).StatusCode == HttpStatusCode.OK);
            Console.WriteLine("ORIGIN_PORT=" + port);
        }
        catch (Exception e) { Console.WriteLine("FAIL exception " + e); fails++; }
        finally { window.Close(); await Task.Delay(1000); Probe.Fails = fails; Console.WriteLine("FAILURES=" + fails); desktop.Shutdown(); }
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static async Task<(WeakReference Marker, bool Expected)> FailedConnectionProbe(IntPtr view, bool throwing)
    {
        var marker = new object(); var weak = new WeakReference(marker);
        try
        {
            var result = await GtkPaintBoothNavigation.AttachAsync(view, MarkerPredicate(marker), _ => { }, () => true,
                (_, _) => throwing ? throw new DllNotFoundException("synthetic signal failure") : 0UL);
            return (weak, !throwing && result == null);
        }
        catch (DllNotFoundException) { return (weak, throwing); }
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static async Task<(WeakReference Marker, bool Expected)> FailedDestroyConnectionProbe(IntPtr view, bool throwing)
    {
        var marker = new object(); var weak = new WeakReference(marker);
        try
        {
            var result = await GtkPaintBoothNavigation.AttachAsync(view, MarkerPredicate(marker), _ => { }, () => true,
                null, (_, _) => throwing ? throw new DllNotFoundException("synthetic destroy signal failure") : 0UL);
            return (weak, !throwing && result == null);
        }
        catch (DllNotFoundException) { return (weak, throwing); }
    }
    private static Func<Uri?, bool> MarkerPredicate(object marker) => _ => { GC.KeepAlive(marker); return true; };

    private static int RedPixels(GtkWebSnapshot.RawFrame? frame)
    {
        if (frame == null) return 0;
        var red = 0;
        for (int y = 0; y < frame.Height; y++) for (int x = 0; x < frame.Width; x++)
        { var i = y * frame.Stride + x * 4; if (frame.Bytes[i+2] > 140 && frame.Bytes[i+2] > frame.Bytes[i+1] * 1.3 && frame.Bytes[i+2] > frame.Bytes[i] * 1.3) red++; }
        return red;
    }
    private static bool CanBind(int port)
    {
        var listener = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
        try { listener.Start(); return true; } catch (SocketException) { return false; } finally { listener.Stop(); }
    }
    [DllImport("libgobject-2.0.so.0")] private static extern IntPtr g_object_ref(IntPtr obj);
    [DllImport("libgobject-2.0.so.0")] private static extern void g_object_unref(IntPtr obj);
}
internal sealed class TrapServer : IDisposable
{
    private readonly TcpListener listener;
    private readonly CancellationTokenSource stop = new();
    internal Uri Origin { get; }
    internal int Requests;
    internal TrapServer(int port = 0) { listener = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true }; listener.Start(); Origin = new Uri("http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port + "/"); _ = Run(); }
    internal static TrapServer? TryFixedPort(int port) { try { return new TrapServer(port); } catch (SocketException) { return null; } }
    private async Task Run()
    {
        while (!stop.IsCancellationRequested)
        {
            TcpClient c; try { c = await listener.AcceptTcpClientAsync(stop.Token); } catch (Exception) { return; }
            _ = Task.Run(async () => { using (c) try { var b = new byte[1024]; if (await c.GetStream().ReadAsync(b, stop.Token) > 0) Interlocked.Increment(ref Requests); } catch (Exception) { } });
        }
    }
    public void Dispose() { stop.Cancel(); listener.Stop(); stop.Dispose(); }
}
