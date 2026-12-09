#if !WINDOWS
using System.Runtime.InteropServices;

namespace PitCrewSharp.Services;

/// <summary>SDL2 reaches the session's PulseAudio/PipeWire/ALSA devices and Linux evdev controllers.</summary>
internal static class SdlNative
{
    private const string Library = "libSDL2-2.0.so.0";
    internal static readonly object Gate = new();
    internal static readonly object AudioGate = new();
    private static bool _audio, _joysticks;
    private static string _lastAudioError = "";
    private static Task? _audioStalled;
    private const string AudioStalled = "The Linux sound system is not responding; sound stays off until it does.";
    private static readonly TimeSpan AudioLimit = TimeSpan.FromSeconds(3);
    internal const ushort U8 = 0x0008, S16 = 0x8010, S32 = 0x8020, F32 = 0x8120;

    internal static void EnsureAudio()
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Native audio is supported on Windows and Linux.");
        lock (Gate)
        {
            if (_audio) return;
            try
            {
                if (SDL_InitSubSystem(0x10) != 0) throw Error("Cannot initialize Linux audio");
                string driver = Text(SDL_GetCurrentAudioDriver());
                if (driver is "dummy" or "disk")
                {
                    SDL_QuitSubSystem(0x10);
                    throw new InvalidOperationException("A real Linux audio backend is required; SDL dummy/disk audio is not supported.");
                }
                _audio = true;
            }
            catch (DllNotFoundException ex)
            {
                throw new InvalidOperationException("Linux audio requires SDL2 (libSDL2-2.0.so.0).", ex);
            }
        }
    }

    internal static void EnsureJoysticks()
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("This input backend requires Linux.");
        lock (Gate)
        {
            if (_joysticks) return;
            SDL_SetHint("SDL_JOYSTICK_ALLOW_BACKGROUND_EVENTS", "1");
            if (SDL_InitSubSystem(0x200 | 0x4000) != 0) throw Error("Cannot initialize Linux controllers");
            SDL_JoystickEventState(0); // Poll explicitly; do not accumulate an unconsumed native event queue.
            _joysticks = true;
        }
    }

    internal static string Text(IntPtr pointer) => Marshal.PtrToStringUTF8(pointer) ?? "";
    internal static InvalidOperationException Error(string operation) => new($"{operation}: {Text(SDL_GetError())}");

    internal static int DeviceCount(bool capture)
    {
        try { return RunAudio(() => CountDevices(capture)); }
        catch (InvalidOperationException ex) { return NoAudio(ex); }
    }

    private static int CountDevices(bool capture)
    {
        try
        {
            EnsureAudio();
            int count = SDL_GetNumAudioDevices(capture ? 1 : 0);
            if (count < 0) throw Error("Cannot list audio devices");
            _lastAudioError = "";
            return count;
        }
        catch (Exception ex) when (ex is InvalidOperationException or PlatformNotSupportedException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return NoAudio(ex);
        }
    }

    private static int NoAudio(Exception ex)
    {
        if (_lastAudioError != ex.Message) AppLog.Sync.Append($"Linux audio unavailable: {ex.Message}{Environment.NewLine}");
        _lastAudioError = ex.Message;
        return 0; // Opening a device still reports the actual error; an empty settings list is safe.
    }

    internal static string DeviceName(int index, bool capture) => RunAudio(() => ReadDeviceName(index, capture));

    internal static string ReadDeviceName(int index, bool capture)
    {
        if (index < 0 || index >= CountDevices(capture)) throw new ArgumentOutOfRangeException(nameof(index));
        // SDL may release removed-device names on its next enumeration. Copy the pointer while still on this worker.
        string name = Text(SDL_GetAudioDeviceName(index, capture ? 1 : 0));
        return name.Length == 0 ? throw Error("Cannot read audio device name") : name;
    }

    internal static bool AudioIsStalled { get { var stalled = _audioStalled; return stalled is { IsCompleted: false }; } }

    /// <summary>
    /// Runs one native audio call on its own worker, one at a time, and waits a bounded time. A sound server can stall inside
    /// libasound or PipeWire forever (with no server at all, pw_thread_loop_stop sometimes never returns), and these calls are
    /// made at session start with the host's state locked: an unbounded wait froze the whole app. A stalled call stays parked
    /// on its worker; sound is refused at once until it returns, and <paramref name="abandon"/> then gets its late result.
    /// </summary>
    internal static T RunAudio<T>(Func<T> call, Action<T>? abandon = null, TimeSpan? limit = null)
    {
        lock (AudioGate)
        {
            if (_audioStalled is { IsCompleted: false }) throw new InvalidOperationException(AudioStalled);
            var work = Task.Factory.StartNew(call, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            if (((IAsyncResult)work).AsyncWaitHandle.WaitOne(limit ?? AudioLimit)) return work.GetAwaiter().GetResult();
            _audioStalled = work.ContinueWith(late =>
            {
                if (late.IsCompletedSuccessfully) abandon?.Invoke(late.Result);
                AudioDevices.ReportSoundAvailable(true);
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            AppLog.Sync.Append($"{AudioStalled}{Environment.NewLine}");
            _ = Task.Run(() => AudioDevices.ReportSoundAvailable(false));   // callers hold locks of their own
            throw new InvalidOperationException(AudioStalled);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct AudioSpec
    {
        public int Frequency;
        public ushort Format;
        public byte Channels, Silence;
        public ushort Samples, Padding;
        public uint Size;
        public IntPtr Callback, UserData;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct JoystickGuid { public ulong First, Second; }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int SDL_InitSubSystem(uint flags);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern void SDL_QuitSubSystem(uint flags);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern IntPtr SDL_GetError();
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int SDL_SetHint([MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string value);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern IntPtr SDL_GetCurrentAudioDriver();
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int SDL_GetNumAudioDevices(int capture);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr SDL_GetAudioDeviceName(int index, int capture);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern uint SDL_OpenAudioDevice([MarshalAs(UnmanagedType.LPUTF8Str)] string? name, int capture, ref AudioSpec desired, out AudioSpec obtained, int changes);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern void SDL_CloseAudioDevice(uint device);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern void SDL_PauseAudioDevice(uint device, int pause);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int SDL_GetAudioDeviceStatus(uint device);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern uint SDL_GetQueuedAudioSize(uint device);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int SDL_QueueAudio(uint device, byte[] data, uint length);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern uint SDL_DequeueAudio(uint device, byte[] data, uint length);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern void SDL_ClearQueuedAudio(uint device);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int SDL_NumJoysticks();
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern void SDL_JoystickUpdate();
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int SDL_JoystickEventState(int state);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern IntPtr SDL_JoystickOpen(int index);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern void SDL_JoystickClose(IntPtr joystick);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern IntPtr SDL_JoystickName(IntPtr joystick);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern IntPtr SDL_JoystickGetSerial(IntPtr joystick);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern JoystickGuid SDL_JoystickGetGUID(IntPtr joystick);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int SDL_JoystickNumButtons(IntPtr joystick);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int SDL_JoystickGetAttached(IntPtr joystick);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern int SDL_JoystickInstanceID(IntPtr joystick);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern byte SDL_JoystickGetButton(IntPtr joystick, int button);
}
#endif
