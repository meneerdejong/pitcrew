using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PitCrewSharp.Services.Desktop;

/// <summary>
/// Types into a game's own chat on Linux (8 November 2026, the owner: "remake PitCrew for Linux using X11"). Games under Proton draw
/// through Xwayland, so the X server can take the keys: the XTest extension presses the chat key, types the text and presses Enter
/// or Escape for the window that has the keyboard focus. That window must belong to another process than PitCrew; a native
/// Wayland window in front is not visible to X at all and nothing is typed. Text goes through one spare key code at a time, mapped
/// to the character's keysym, so accents and other scripts arrive without guessing the keyboard layout. Needs libX11 and libXtst,
/// which every desktop with Xwayland has; without them, or without DISPLAY, <see cref="Available"/> is false.
/// </summary>
public static class X11ChatTyper
{
    private const string X11 = "libX11.so.6", Xtst = "libXtst.so.6";
    private const long AnyPropertyType = 0;
    private const int Success = 0, NoSymbol = 0;

    [DllImport(X11)] private static extern IntPtr XOpenDisplay(IntPtr name);
    [DllImport(X11)] private static extern int XCloseDisplay(IntPtr display);
    [DllImport(X11)] private static extern int XFlush(IntPtr display);
    [DllImport(X11)] private static extern int XSync(IntPtr display, bool discard);
    [DllImport(X11)] private static extern int XGetInputFocus(IntPtr display, out IntPtr focus, out int revert);
    [DllImport(X11)] private static extern IntPtr XInternAtom(IntPtr display, string name, bool onlyIfExists);
    [DllImport(X11)] private static extern int XGetWindowProperty(IntPtr display, IntPtr window, IntPtr property, long offset, long length,
        bool delete, IntPtr type, out IntPtr actualType, out int actualFormat, out ulong items, out ulong bytesAfter, out IntPtr data);
    [DllImport(X11)] private static extern int XQueryTree(IntPtr display, IntPtr window, out IntPtr root, out IntPtr parent,
        out IntPtr children, out uint count);
    [DllImport(X11)] private static extern int XFree(IntPtr data);
    [DllImport(X11)] private static extern IntPtr XStringToKeysym(string name);
    [DllImport(X11)] private static extern byte XKeysymToKeycode(IntPtr display, IntPtr keysym);
    [DllImport(X11)] private static extern int XDisplayKeycodes(IntPtr display, out int min, out int max);
    [DllImport(X11)] private static extern IntPtr XGetKeyboardMapping(IntPtr display, byte first, int count, out int perKeycode);
    [DllImport(X11)] private static extern int XChangeKeyboardMapping(IntPtr display, int first, int perKeycode, IntPtr[] keysyms, int count);
    [DllImport(Xtst)] private static extern bool XTestQueryExtension(IntPtr display, out int eventBase, out int errorBase, out int major, out int minor);
    [DllImport(Xtst)] private static extern int XTestFakeKeyEvent(IntPtr display, uint keycode, bool press, ulong delay);

    /// <summary>An X server to talk to, with XTest. Asked once.</summary>
    public static bool Available => _available.Value;

    private static readonly Lazy<bool> _available = new(() =>
    {
        if (!OperatingSystem.IsLinux() || string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY"))) return false;
        try
        {
            var display = XOpenDisplay(IntPtr.Zero);
            if (display == IntPtr.Zero) return false;
            try { return XTestQueryExtension(display, out _, out _, out _, out _); }
            finally { XCloseDisplay(display); }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return false; }
    });

    /// <summary>The keysym of a chosen key: one character as itself ("c", "/"), otherwise an X name ("F2", "Return").</summary>
    public static IntPtr KeysymOf(string key)
    {
        if (string.IsNullOrEmpty(key)) return IntPtr.Zero;
        if (key.Length == 1) return CharKeysym(char.ToLowerInvariant(key[0]));
        return XStringToKeysym(key);
    }

    /// <summary>Latin-1 characters are their own keysym; the rest are 0x01000000 + the code point (the X convention).</summary>
    public static IntPtr CharKeysym(char c) => (IntPtr)(c < 0x100 ? c : 0x01000000 + c);

    /// <summary>The process of the window with the keyboard focus, or 0 when X can not tell (no focus, a Wayland window in front).</summary>
    public static int FocusedProcess()
    {
        var display = XOpenDisplay(IntPtr.Zero);
        if (display == IntPtr.Zero) return 0;
        try
        {
            XGetInputFocus(display, out var window, out _);
            var pidAtom = XInternAtom(display, "_NET_WM_PID", true);
            for (int depth = 0; window.ToInt64() > 1 && pidAtom != IntPtr.Zero && depth < 8; depth++)
            {
                if (XGetWindowProperty(display, window, pidAtom, 0, 1, false, (IntPtr)AnyPropertyType, out _, out int format,
                        out ulong items, out _, out var data) == Success && data != IntPtr.Zero)
                {
                    int pid = format == 32 && items > 0 ? (int)Marshal.ReadInt64(data) : 0;
                    XFree(data);
                    if (pid > 0) return pid;
                }
                if (XQueryTree(display, window, out var root, out var parent, out var children, out _) == 0) break;
                if (children != IntPtr.Zero) XFree(children);
                if (parent == root || parent == IntPtr.Zero) break;
                window = parent;
            }
            return 0;
        }
        finally { XCloseDisplay(display); }
    }

    /// <summary>Something other than PitCrew has the keyboard: its process name, for the log.</summary>
    public static bool SomethingElseInFront(out string what)
    {
        what = "";
        int pid = FocusedProcess();
        if (pid <= 0) return false;
        try { what = Process.GetProcessById(pid).ProcessName; } catch (ArgumentException) { return false; }
        return pid != Environment.ProcessId;
    }

    private static void Press(IntPtr display, byte keycode)
    {
        XTestFakeKeyEvent(display, keycode, true, 0);
        XFlush(display);
        Thread.Sleep(30);
        XTestFakeKeyEvent(display, keycode, false, 0);
        XFlush(display);
    }

    private static void PressKeysym(IntPtr keysym)
    {
        var display = XOpenDisplay(IntPtr.Zero);
        if (display == IntPtr.Zero) return;
        try
        {
            byte code = XKeysymToKeycode(display, keysym);
            if (code != 0) Press(display, code);
        }
        finally { XCloseDisplay(display); }
    }

    /// <summary>A key code without symbols, borrowed for typing; 0 when the keyboard has none free.</summary>
    private static byte SpareKeycode(IntPtr display)
    {
        XDisplayKeycodes(display, out int min, out int max);
        var map = XGetKeyboardMapping(display, (byte)min, max - min + 1, out int per);
        if (map == IntPtr.Zero) return 0;
        try
        {
            for (int code = max; code >= min; code--)
            {
                bool empty = true;
                for (int i = 0; i < per && empty; i++)
                    empty = Marshal.ReadIntPtr(map, ((code - min) * per + i) * IntPtr.Size) == IntPtr.Zero;
                if (empty) return (byte)code;
            }
            return 0;
        }
        finally { XFree(map); }
    }

    /// <summary>Opens the chat with its key and types the text, without sending it. False when nothing could be typed.</summary>
    public static bool OpenAndType(string chatKey, string text)
    {
        var display = XOpenDisplay(IntPtr.Zero);
        if (display == IntPtr.Zero) return false;
        byte spare = 0;
        try
        {
            byte chat = XKeysymToKeycode(display, KeysymOf(chatKey));
            spare = SpareKeycode(display);
            if (chat == 0 || spare == 0) return false;
            Press(display, chat);
            Thread.Sleep(250);   // the game opens its chat box
            foreach (char c in text)
            {
                // The same keysym twice: one alone would read as a (lower, upper) pair, and "G" would arrive as "g"
                var keysym = CharKeysym(c);
                XChangeKeyboardMapping(display, spare, 2, new[] { keysym, keysym }, 1);
                XSync(display, false);
                Thread.Sleep(12);   // clients see the mapping change before the key
                Press(display, spare);
            }
            return true;
        }
        finally
        {
            if (spare != 0) { XChangeKeyboardMapping(display, spare, 2, new[] { (IntPtr)NoSymbol, (IntPtr)NoSymbol }, 1); XSync(display, false); }
            XCloseDisplay(display);
        }
    }

    public static void Enter() => PressKeysym(XStringToKeysym("Return"));

    /// <summary>Closes the chat without sending. Only while the chat is open: in a game, Escape alone opens its menu.</summary>
    public static void Escape() => PressKeysym(XStringToKeysym("Escape"));
}
