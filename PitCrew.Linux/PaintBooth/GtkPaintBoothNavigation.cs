using System.Runtime.InteropServices;

namespace PitCrewSharp.LinuxApp.PaintBooth;

/// <summary>Fail-closed WebKitGTK navigation guard; the WebView 12.1.1 GTK Cancel callback alone does not ignore decisions.</summary>
internal sealed class GtkPaintBoothNavigation : IDisposable
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int DecisionCallback(IntPtr web, IntPtr decision, int type, IntPtr data);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void DestroyCallback(IntPtr widget, IntPtr data);
    private static readonly DecisionCallback Callback = Decide;
    private static readonly DestroyCallback OnWidgetDestroyed = WidgetDestroyed;
    private readonly Func<Uri?, bool> _allowed;
    private readonly Action<Uri?> _blocked;
    private IntPtr _view;
    private ulong _signal, _destroySignal;
    private GCHandle _self;
    private int _disposed;

    private GtkPaintBoothNavigation(IntPtr view, Func<Uri?, bool> allowed, Action<Uri?> blocked)
    { _view = view; _allowed = allowed; _blocked = blocked; }

    internal static async Task<GtkPaintBoothNavigation?> AttachAsync(IntPtr borrowedView, Func<Uri?, bool> allowed,
        Action<Uri?> blocked, Func<bool> current, Func<IntPtr, IntPtr, ulong>? connectForTest = null,
        Func<IntPtr, IntPtr, ulong>? connectDestroyForTest = null)
    {
        if (borrowedView == IntPtr.Zero) return null;
        // GObject references are thread-safe; keep the widget alive while the GLib attach is queued.
        var retained = g_object_ref(borrowedView);
        GtkPaintBoothNavigation? guard = null;
        try
        {
            await GtkPaintBoothMain.InvokeAsync(() =>
            {
                if (!current()) return;
                var candidate = new GtkPaintBoothNavigation(retained, allowed, blocked);
                candidate._self = GCHandle.Alloc(candidate);
                try
                {
                    var data = GCHandle.ToIntPtr(candidate._self);
                    candidate._signal = connectForTest == null
                        ? g_signal_connect_data(retained, "decide-policy", Callback, data, IntPtr.Zero, 0)
                        : connectForTest(retained, data);
                    if (candidate._signal == 0) { candidate._self.Free(); return; }
                    candidate._destroySignal = connectDestroyForTest == null
                        ? g_signal_connect_destroy(retained, "destroy", OnWidgetDestroyed, data, IntPtr.Zero, 0)
                        : connectDestroyForTest(retained, data);
                    if (candidate._destroySignal == 0)
                    {
                        g_signal_handler_disconnect(retained, candidate._signal); candidate._signal = 0;
                        candidate._self.Free(); return;
                    }
                    guard = candidate;
                }
                catch
                {
                    if (candidate._signal != 0) { g_signal_handler_disconnect(retained, candidate._signal); candidate._signal = 0; }
                    if (candidate._self.IsAllocated) candidate._self.Free();
                    throw;
                }
            });
            return guard;
        }
        finally
        {
            // Ownership moves to a guard only after successful signal registration.
            if (guard == null) g_object_unref(retained);
        }
    }
    private static int Decide(IntPtr web, IntPtr decision, int type, IntPtr data)
    {
        if (type is not (0 or 1)) return 0;
        try
        {
            var guard = (GtkPaintBoothNavigation?)GCHandle.FromIntPtr(data).Target;
            var action = webkit_navigation_policy_decision_get_navigation_action(decision);
            var request = action == IntPtr.Zero ? IntPtr.Zero : webkit_navigation_action_get_request(action);
            var uriPtr = request == IntPtr.Zero ? IntPtr.Zero : webkit_uri_request_get_uri(request);
            var text = uriPtr == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(uriPtr);
            Uri.TryCreate(text, UriKind.Absolute, out var uri);
            if (guard != null && Volatile.Read(ref guard._disposed) == 0 && type == 0 && guard._allowed(uri)) return 0;
            webkit_policy_decision_ignore(decision);
            guard?._blocked(uri);
            return 1;
        }
        catch (Exception)
        {
            // Never let a managed exception escape the callback, and never default to allowing the navigation.
            try { webkit_policy_decision_ignore(decision); } catch (Exception) { }
            return 1;
        }
    }
    private static void WidgetDestroyed(IntPtr widget, IntPtr data)
    {
        try { (GCHandle.FromIntPtr(data).Target as GtkPaintBoothNavigation)?.Dispose(); }
        catch (Exception) { /* Never throw across a native callback. */ }
    }
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _ = GtkPaintBoothMain.InvokeAsync(() =>
        {
            if (_signal != 0) { g_signal_handler_disconnect(_view, _signal); _signal = 0; }
            if (_destroySignal != 0) { g_signal_handler_disconnect(_view, _destroySignal); _destroySignal = 0; }
            if (_self.IsAllocated) _self.Free();
            if (_view != IntPtr.Zero) { g_object_unref(_view); _view = IntPtr.Zero; }
        });
    }
    [DllImport("libgobject-2.0.so.0", CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr g_object_ref(IntPtr value);
    [DllImport("libgobject-2.0.so.0", CallingConvention = CallingConvention.Cdecl)] private static extern void g_object_unref(IntPtr value);
    [DllImport("libgobject-2.0.so.0", CallingConvention = CallingConvention.Cdecl)] private static extern ulong g_signal_connect_data(IntPtr instance, [MarshalAs(UnmanagedType.LPUTF8Str)] string signal, DecisionCallback callback, IntPtr data, IntPtr destroy, int flags);
    [DllImport("libgobject-2.0.so.0", EntryPoint = "g_signal_connect_data", CallingConvention = CallingConvention.Cdecl)] private static extern ulong g_signal_connect_destroy(IntPtr instance, [MarshalAs(UnmanagedType.LPUTF8Str)] string signal, DestroyCallback callback, IntPtr data, IntPtr destroy, int flags);
    [DllImport("libgobject-2.0.so.0", CallingConvention = CallingConvention.Cdecl)] private static extern void g_signal_handler_disconnect(IntPtr instance, ulong handler);
    [DllImport("libwebkit2gtk-4.1.so.0", CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr webkit_navigation_policy_decision_get_navigation_action(IntPtr decision);
    [DllImport("libwebkit2gtk-4.1.so.0", CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr webkit_navigation_action_get_request(IntPtr action);
    [DllImport("libwebkit2gtk-4.1.so.0", CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr webkit_uri_request_get_uri(IntPtr request);
    [DllImport("libwebkit2gtk-4.1.so.0", CallingConvention = CallingConvention.Cdecl)] private static extern void webkit_policy_decision_ignore(IntPtr decision);
}
