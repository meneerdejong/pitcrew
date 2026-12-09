using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using Avalonia;
using Avalonia.Platform;

namespace PitCrewSharp.LinuxApp;

/// <summary>
/// Works around a race in Avalonia.Wayland 12.1.4 and 12.1.5 that kills the process with a NullReferenceException in
/// WXdgTopLevel.OnConfigureBatchComplete. The WSurface constructor hands the half-built object to the Wayland thread, and WXdgTopLevel
/// assigns _topLevelEventSink only after that base constructor returns. When the UI thread loses the CPU in between, the compositor's
/// first configure finds the field empty. Each lookup of the windowing platform comes right before a new window, so a lookup queues a
/// job that keeps the Wayland thread from connecting the next toplevel until its constructor is done. If the internals differ from
/// what this expects the gate stays out of the way, and LinuxWaylandWindowStress shows the crash again.
/// </summary>
internal static class WaylandWindowOpenGate
{
    const int TimeoutMs = 100;
    const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    static object? _worker;
    static MethodInfo? _postOob;
    static Queue<Action>? _queue;
    static FieldInfo? _eventSink;
    static Type? _topLevelType;
    static int _matched, _timedOut;

    public static int Matched => Volatile.Read(ref _matched);
    public static int TimedOut => Volatile.Read(ref _timedOut);

    public static bool Install()
    {
        // The reference assembly hides the locator's members, so everything on it goes through reflection.
        var locator = typeof(AvaloniaLocator).GetProperty("CurrentMutable", BindingFlags.Static | BindingFlags.Public)?.GetValue(null);
        if (locator is null) return false;
        var getService = locator.GetType().GetMethod("GetService", [typeof(Type)]);
        if (getService?.Invoke(locator, [typeof(IWindowingPlatform)]) is not IWindowingPlatform platform
            || platform.GetType().FullName != "Avalonia.Wayland.WaylandTopLevelFactory") return false;
        var client = platform.GetType().GetField("_client", Instance)?.GetValue(platform);
        _worker = client?.GetType().GetField("_worker", Instance)?.GetValue(client);
        _postOob = _worker?.GetType().GetMethod("PostOob", Instance);
        _queue = _worker?.GetType().GetField("_queue", Instance)?.GetValue(_worker) as Queue<Action>;
        _topLevelType = platform.GetType().Assembly.GetType("Avalonia.Wayland.Server.Persistent.WXdgTopLevel");
        _eventSink = _topLevelType?.GetField("_topLevelEventSink", Instance);
        if (_postOob is null || _queue is null || _eventSink is null) return false;
        var registration = locator.GetType().GetMethods().First(m => m.Name == "Bind" && m.IsGenericMethodDefinition)
            .MakeGenericMethod(typeof(IWindowingPlatform)).Invoke(locator, null);
        var toFunc = registration?.GetType().GetMethod("ToFunc")?.MakeGenericMethod(typeof(IWindowingPlatform));
        if (toFunc is null) return false;
        Func<IWindowingPlatform> lookup = () =>
        {
            _postOob.Invoke(_worker, [(Action)HoldUntilConstructed]);
            return platform;
        };
        toFunc.Invoke(registration, [lookup]);
        return true;
    }

    // Runs on the Wayland thread, in front of the job that connects the new toplevel.
    static void HoldUntilConstructed()
    {
        var clock = Stopwatch.StartNew();
        var spinner = new SpinWait();
        while (clock.ElapsedMilliseconds < TimeoutMs)
        {
            Action[] pending;
            lock (_queue!) pending = _queue.ToArray();
            foreach (var job in pending)
                if (TopLevelIn(job) is { } topLevel && _eventSink!.GetValue(topLevel) is not null)
                {
                    Interlocked.Increment(ref _matched);
                    return;
                }
            spinner.SpinOnce();
        }
        Interlocked.Increment(ref _timedOut);
    }

    static object? TopLevelIn(Action job)
    {
        if (job.Target is not { } closure) return null;
        foreach (var field in closure.GetType().GetFields(Instance))
            if (field.FieldType == _topLevelType || field.FieldType.IsAssignableFrom(_topLevelType) && field.FieldType != typeof(object))
                return field.GetValue(closure) is { } value && value.GetType() == _topLevelType ? value : null;
        return null;
    }
}
