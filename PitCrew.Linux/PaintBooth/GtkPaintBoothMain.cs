using System.Runtime.InteropServices;

namespace PitCrewSharp.LinuxApp.PaintBooth;

/// <summary>Dispatches GTK work onto GLib's default context, which need not be Avalonia's UI thread.</summary>
internal static class GtkPaintBoothMain
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int SourceCallback(IntPtr data);
    private static readonly SourceCallback Callback = Run;
    private sealed record Work(Action Action, TaskCompletionSource Completion);
    internal static Task InvokeAsync(Action action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var state = GCHandle.Alloc(new Work(action, completion));
        try
        {
            var context = g_main_context_default();
            if (context == IntPtr.Zero) throw new InvalidOperationException("GLib context unavailable");
            g_main_context_invoke_full(context, 0, Callback, GCHandle.ToIntPtr(state), IntPtr.Zero);
        }
        catch (Exception error)
        {
            if (state.IsAllocated) state.Free();
            completion.TrySetException(error);
        }
        return completion.Task;
    }
    private static int Run(IntPtr data)
    {
        var handle = GCHandle.FromIntPtr(data);
        var work = (Work)handle.Target!;
        try { work.Action(); work.Completion.TrySetResult(); }
        catch (Exception error) { work.Completion.TrySetException(error); }
        finally { handle.Free(); }
        return 0;
    }
    [DllImport("libglib-2.0.so.0", CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr g_main_context_default();
    [DllImport("libglib-2.0.so.0", CallingConvention = CallingConvention.Cdecl)] private static extern void g_main_context_invoke_full(IntPtr context, int priority, SourceCallback callback, IntPtr data, IntPtr notify);
}
