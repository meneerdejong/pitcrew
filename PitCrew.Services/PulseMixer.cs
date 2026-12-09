#if !WINDOWS
using System.Runtime.InteropServices;

namespace PitCrewSharp.Services;

/// <summary>
/// The per-program volumes of the sound server, over one lasting connection (PipeWire's pulse socket, through libpulse): a step every
/// 20 ms is one message, not a process. Used from one thread, the ducker's; it never runs on the UI or the read loop, so a stuck
/// server can only cost the ducking. Every wait is bounded.
/// </summary>
public sealed class PulseMixer : IDisposable
{
    private const string Lib = "libpulse.so.0";
    private const int ContextReady = 4, ContextFailed = 5, ContextTerminated = 6, OperationRunning = 0, NoAutoSpawn = 1;
    private const int Channels = 32, VolumeSize = 4 + Channels * 4;
    // pa_sink_input_info on 64-bit Linux: a stable ABI; only the fields read here
    private const int IndexAt = 0, VolumeAt = 172, ProplistAt = 344;

    [DllImport(Lib)] private static extern nint pa_threaded_mainloop_new();
    [DllImport(Lib)] private static extern void pa_threaded_mainloop_free(nint loop);
    [DllImport(Lib)] private static extern int pa_threaded_mainloop_start(nint loop);
    [DllImport(Lib)] private static extern void pa_threaded_mainloop_stop(nint loop);
    [DllImport(Lib)] private static extern void pa_threaded_mainloop_lock(nint loop);
    [DllImport(Lib)] private static extern void pa_threaded_mainloop_unlock(nint loop);
    [DllImport(Lib)] private static extern nint pa_threaded_mainloop_get_api(nint loop);
    [DllImport(Lib)] private static extern nint pa_context_new(nint api, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(Lib)] private static extern int pa_context_connect(nint context, nint server, int flags, nint spawn);
    [DllImport(Lib)] private static extern int pa_context_get_state(nint context);
    [DllImport(Lib)] private static extern void pa_context_disconnect(nint context);
    [DllImport(Lib)] private static extern void pa_context_unref(nint context);
    [DllImport(Lib)] private static extern nint pa_context_get_sink_input_info_list(nint context, SinkInputCallback callback, nint data);
    [DllImport(Lib)] private static extern nint pa_context_set_sink_input_volume(nint context, uint index, nint volume, nint callback, nint data);
    [DllImport(Lib)] private static extern int pa_operation_get_state(nint operation);
    [DllImport(Lib)] private static extern void pa_operation_cancel(nint operation);
    [DllImport(Lib)] private static extern void pa_operation_unref(nint operation);
    [DllImport(Lib)] private static extern nint pa_proplist_gets(nint list, [MarshalAs(UnmanagedType.LPUTF8Str)] string key);
    [DllImport(Lib)] private static extern uint pa_sw_volume_from_linear(double value);
    [DllImport(Lib)] private static extern double pa_sw_volume_to_linear(uint value);
    [DllImport(Lib)] private static extern uint pa_sw_volume_multiply(uint a, uint b);

    private delegate void SinkInputCallback(nint context, nint info, int end, nint data);

    public sealed record Stream(uint Index, int Pid, IReadOnlyList<string> Names, uint[] Volume);

    public static uint FromLinear(double value) => pa_sw_volume_from_linear(value);
    public static float ToLinear(uint value) => (float)pa_sw_volume_to_linear(value);
    public static uint Scale(uint level, float factor) => factor >= 1f ? level : pa_sw_volume_multiply(level, pa_sw_volume_from_linear(factor));

    public PulseMixer(Action<string> log) { _log = log; _onStream = OnStream; }

    private readonly Action<string> _log;
    private readonly SinkInputCallback _onStream;
    private readonly object _gate = new();
    private readonly nint _volume = Marshal.AllocHGlobal(VolumeSize);
    private List<Stream> _collecting = [];
    private nint _loop, _context, _last;
    private long _retryAt;
    private bool _toldNoServer;

    public bool Connected => _context != 0 && Locked(() => pa_context_get_state(_context)) == ContextReady;

    private T Locked<T>(Func<T> action)
    {
        pa_threaded_mainloop_lock(_loop);
        try { return action(); }
        finally { pa_threaded_mainloop_unlock(_loop); }
    }

    /// <summary>A live connection, or none for now: no sound server is not a fault, and it is tried again a little later.</summary>
    private bool Connect()
    {
        if (_context != 0)
        {
            if (Locked(() => pa_context_get_state(_context)) == ContextReady) return true;
            Close();
        }
        if (Environment.TickCount64 < _retryAt) return false;
        _retryAt = Environment.TickCount64 + 5000;
        _loop = pa_threaded_mainloop_new();
        if (_loop == 0 || pa_threaded_mainloop_start(_loop) < 0) { Close(); return false; }
        var ready = Locked(() =>
        {
            _context = pa_context_new(pa_threaded_mainloop_get_api(_loop), "PitCrew");
            return _context != 0 && pa_context_connect(_context, 0, NoAutoSpawn, 0) >= 0;
        });
        for (int i = 0; ready && i < 100; i++)
        {
            var state = Locked(() => pa_context_get_state(_context));
            if (state == ContextReady) { _toldNoServer = false; _log("connected to the sound server"); return true; }
            if (state is ContextFailed or ContextTerminated) break;
            Thread.Sleep(20);
        }
        if (!_toldNoServer) { _toldNoServer = true; _log("no sound server to talk to"); }
        Close();
        return false;
    }

    private bool Wait(nint operation)
    {
        if (operation == 0) return false;
        var ended = false;
        for (int i = 0; i < 50 && !ended; i++)
        {
            ended = Locked(() => pa_operation_get_state(operation)) != OperationRunning;
            if (!ended) Thread.Sleep(10);
        }
        Locked(() => { if (!ended) pa_operation_cancel(operation); pa_operation_unref(operation); return 0; });
        return ended;
    }

    /// <summary>The streams playing now; null when the server cannot say.</summary>
    public IReadOnlyList<Stream>? Streams()
    {
        if (!Connect()) return null;
        lock (_gate) _collecting = [];
        var answered = Wait(Locked(() => pa_context_get_sink_input_info_list(_context, _onStream, 0)));
        lock (_gate) return answered ? _collecting : null;
    }

    private void OnStream(nint context, nint info, int end, nint data)
    {
        if (end != 0 || info == 0) return;
        var channels = Marshal.ReadByte(info, VolumeAt);
        var volume = new uint[Math.Min((int)channels, Channels)];
        for (int i = 0; i < volume.Length; i++) volume[i] = (uint)Marshal.ReadInt32(info, VolumeAt + 4 + i * 4);
        var properties = Marshal.ReadIntPtr(info, ProplistAt);
        string? Property(string key) => Marshal.PtrToStringUTF8(pa_proplist_gets(properties, key));
        int.TryParse(Property("application.process.id"), out var pid);
        var stream = new Stream((uint)Marshal.ReadInt32(info, IndexAt), pid, Names(pid, Property("application.process.binary"), Property("application.name")), volume);
        lock (_gate) _collecting.Add(stream);
    }

    /// <summary>
    /// What a stream may be called, in the game detection's terms: the file name without .exe. A Windows game under Proton shows up
    /// as its .exe, Linux cuts a process name at 15 characters, and a sandboxed Steam can hide the real pid, so all of them count.
    /// </summary>
    public static IReadOnlyList<string> Names(int pid, string? binary, string? application)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return;
            var file = name[(name.LastIndexOfAny(['\\', '/']) + 1)..].Trim();
            if (file.Length == 0) return;
            names.Add(file);
            if (file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && file.Length > 4) names.Add(file[..^4]);
        }
        Add(binary); Add(application);
        if (pid <= 0) return names.ToArray();
        try
        {
            Add(File.ReadAllText($"/proc/{pid}/comm").TrimEnd('\n'));
            var line = File.ReadAllText($"/proc/{pid}/cmdline");
            var end = line.IndexOf('\0');
            Add(end >= 0 ? line[..end] : line);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return names.ToArray();
    }

    /// <summary>Sends the level for each channel; it does not wait for the answer, so a step costs the 20 ms clock nothing.</summary>
    public bool SetVolume(uint index, uint[] levels)
    {
        if (_context == 0 || !Connected) return false;
        Marshal.WriteByte(_volume, (byte)levels.Length);
        for (int i = 0; i < levels.Length; i++) Marshal.WriteInt32(_volume, 4 + i * 4, (int)levels[i]);
        return Locked(() =>
        {
            var operation = pa_context_set_sink_input_volume(_context, index, _volume, 0, 0);
            if (operation == 0) return false;
            if (_last != 0) pa_operation_unref(_last);
            _last = operation;
            return true;
        });
    }

    /// <summary>Waits for the last level to arrive, before PitCrew goes.</summary>
    public void Finish()
    {
        if (_last == 0) return;
        var last = _last; _last = 0;
        Wait(last);
    }

    private void Close()
    {
        if (_loop != 0 && _context != 0)
            Locked(() => { if (_last != 0) pa_operation_unref(_last); _last = 0; pa_context_disconnect(_context); pa_context_unref(_context); _context = 0; return 0; });
        if (_loop != 0) { pa_threaded_mainloop_stop(_loop); pa_threaded_mainloop_free(_loop); _loop = 0; }
    }

    public void Dispose()
    {
        try { Close(); }
        catch (DllNotFoundException) { }
        Marshal.FreeHGlobal(_volume);
    }
}
#endif
