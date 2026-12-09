using System.Runtime.InteropServices;

namespace PitCrewSharp.LinuxApp.Views;

internal sealed record LinuxWebFrame(int Width, int Height, byte[] Rgba);

/// <summary>Owns only the snapshot operation, not the GTK widget obtained from Avalonia.</summary>
internal static class GtkWebSnapshot
{
    internal sealed record RawFrame(int Width, int Height, int Stride, bool Opaque, byte[] Bytes);
    private const int MaxDimension = 4096, MaxPixels = 4_000_000, MaxRawBytes = 32_000_000;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void ReadyCallback(IntPtr source, IntPtr result, IntPtr userData);
    private static readonly ReadyCallback Callback = Complete;

    internal static Task<RawFrame?> CaptureAsync(IntPtr borrowedView, CancellationToken token)
    {
        if (borrowedView == IntPtr.Zero || token.IsCancellationRequested) return Task.FromResult<RawFrame?>(null);
        var pending = new Pending(borrowedView, token);
        return pending.Start();
    }

    private sealed class Pending(IntPtr borrowedView, CancellationToken token)
    {
        private readonly object _sync = new();
        private readonly TaskCompletionSource<RawFrame?> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private IntPtr _view, _cancel;
        private bool _finished;
        private GCHandle _self;
        private CancellationTokenRegistration _registration;

        internal Task<RawFrame?> Start()
        {
            try
            {
                // Keep the GObject alive even if the control is detached before the native callback.
                _view = g_object_ref(borrowedView);
                _cancel = g_cancellable_new();
                if (_view == IntPtr.Zero || _cancel == IntPtr.Zero) throw new InvalidOperationException("WebKit snapshot unavailable");
                _self = GCHandle.Alloc(this);
                _registration = token.Register(Cancel);
                _ = BeginAsync();
            }
            catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or InvalidOperationException)
            { Finish(null); }
            return _done.Task;
        }

        private async Task BeginAsync()
        {
            try { await GtkMain.InvokeAsync(() => webkit_web_view_get_snapshot(_view, 0, 0, _cancel, Callback, GCHandle.ToIntPtr(_self))); }
            catch (Exception) { Finish(null); }
        }

        private void Cancel()
        {
            lock (_sync) if (!_finished && _cancel != IntPtr.Zero) g_cancellable_cancel(_cancel);
        }

        internal void Finish(RawFrame? frame)
        {
            lock (_sync)
            {
                if (_finished) return;
                _finished = true;
            }
            _registration.Dispose();
            if (_cancel != IntPtr.Zero) { g_object_unref(_cancel); _cancel = IntPtr.Zero; }
            if (_view != IntPtr.Zero) { g_object_unref(_view); _view = IntPtr.Zero; }
            if (_self.IsAllocated) _self.Free();
            _done.TrySetResult(token.IsCancellationRequested ? null : frame);
        }
    }

    private static void Complete(IntPtr source, IntPtr result, IntPtr userData)
    {
        Pending? pending = null; IntPtr surface = IntPtr.Zero, error = IntPtr.Zero;
        RawFrame? frame = null;
        try
        {
            pending = GCHandle.FromIntPtr(userData).Target as Pending;
            surface = webkit_web_view_get_snapshot_finish(source, result, out error);
            if (surface == IntPtr.Zero || cairo_surface_status(surface) != 0 || cairo_surface_get_type(surface) != 0) return;
            var width = cairo_image_surface_get_width(surface); var height = cairo_image_surface_get_height(surface);
            var stride = cairo_image_surface_get_stride(surface); var format = cairo_image_surface_get_format(surface);
            if (!BitConverter.IsLittleEndian || width is < 1 or > MaxDimension || height is < 1 or > MaxDimension
                || (long)width * height > MaxPixels || stride < (long)width * 4 || stride > (long)width * 4 + 4096
                || (long)stride * height > MaxRawBytes || format is not (0 or 1)) return;
            cairo_surface_flush(surface);
            var data = cairo_image_surface_get_data(surface);
            if (data == IntPtr.Zero) return;
            var bytes = new byte[checked(stride * height)];
            Marshal.Copy(data, bytes, 0, bytes.Length);
            frame = new(width, height, stride, format == 1, bytes);
        }
        catch (Exception) { /* Never allow a managed exception to escape a native callback. */ }
        finally
        {
            try { if (surface != IntPtr.Zero) cairo_surface_destroy(surface); if (error != IntPtr.Zero) g_error_free(error); }
            finally { pending?.Finish(frame); }
        }
    }

    internal static LinuxWebFrame Convert(RawFrame frame, CancellationToken token)
    {
        var rgba = new byte[checked(frame.Width * frame.Height * 4)];
        for (var y = 0; y < frame.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            for (var x = 0; x < frame.Width; x++)
            {
                var src = y * frame.Stride + x * 4; var dst = (y * frame.Width + x) * 4;
                var alpha = frame.Opaque ? 255 : frame.Bytes[src + 3];
                byte Straight(byte c) => alpha == 0 ? (byte)0 : (byte)Math.Min(255, (c * 255 + alpha / 2) / alpha);
                rgba[dst] = Straight(frame.Bytes[src + 2]); rgba[dst + 1] = Straight(frame.Bytes[src + 1]);
                rgba[dst + 2] = Straight(frame.Bytes[src]); rgba[dst + 3] = (byte)alpha;
            }
        }
        return new(frame.Width, frame.Height, rgba);
    }

    [DllImport("libwebkit2gtk-4.1.so.0", CallingConvention = CallingConvention.Cdecl)] private static extern void webkit_web_view_get_snapshot(IntPtr view, int region, int options, IntPtr cancellation, ReadyCallback callback, IntPtr data);
    [DllImport("libwebkit2gtk-4.1.so.0", CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr webkit_web_view_get_snapshot_finish(IntPtr view, IntPtr result, out IntPtr error);
    [DllImport("libgio-2.0.so.0", CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr g_cancellable_new();
    [DllImport("libgio-2.0.so.0", CallingConvention = CallingConvention.Cdecl)] private static extern void g_cancellable_cancel(IntPtr cancellation);
    [DllImport("libgobject-2.0.so.0", CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr g_object_ref(IntPtr obj);
    [DllImport("libgobject-2.0.so.0", CallingConvention = CallingConvention.Cdecl)] private static extern void g_object_unref(IntPtr obj);
    [DllImport("libglib-2.0.so.0", CallingConvention = CallingConvention.Cdecl)] private static extern void g_error_free(IntPtr error);
    [DllImport("libcairo.so.2", CallingConvention = CallingConvention.Cdecl)] private static extern int cairo_surface_status(IntPtr surface);
    [DllImport("libcairo.so.2", CallingConvention = CallingConvention.Cdecl)] private static extern int cairo_surface_get_type(IntPtr surface);
    [DllImport("libcairo.so.2", CallingConvention = CallingConvention.Cdecl)] private static extern void cairo_surface_flush(IntPtr surface);
    [DllImport("libcairo.so.2", CallingConvention = CallingConvention.Cdecl)] private static extern void cairo_surface_destroy(IntPtr surface);
    [DllImport("libcairo.so.2", CallingConvention = CallingConvention.Cdecl)] private static extern int cairo_image_surface_get_width(IntPtr surface);
    [DllImport("libcairo.so.2", CallingConvention = CallingConvention.Cdecl)] private static extern int cairo_image_surface_get_height(IntPtr surface);
    [DllImport("libcairo.so.2", CallingConvention = CallingConvention.Cdecl)] private static extern int cairo_image_surface_get_stride(IntPtr surface);
    [DllImport("libcairo.so.2", CallingConvention = CallingConvention.Cdecl)] private static extern int cairo_image_surface_get_format(IntPtr surface);
    [DllImport("libcairo.so.2", CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr cairo_image_surface_get_data(IntPtr surface);
}
