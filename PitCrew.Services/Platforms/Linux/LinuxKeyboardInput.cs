using System.Runtime.InteropServices;
using System.Collections.Concurrent;

namespace PitCrewSharp.Services;

/// <summary>Focused-window key events from the desktop frontend. On Wayland no global keyboard capture is claimed.</summary>
public static class LinuxKeyboardInput
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, int> Down = new(StringComparer.OrdinalIgnoreCase);
#if !WINDOWS
    private static readonly ConcurrentDictionary<(string?, string?, string?), Lazy<bool>> Capabilities = new();
#endif
    public static bool HasGlobalKeyboard
    {
        get
        {
#if !WINDOWS
            var environment = (Environment.GetEnvironmentVariable("XDG_SESSION_TYPE"), Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"), Environment.GetEnvironmentVariable("DISPLAY"));
            return Capabilities.GetOrAdd(environment, _ => new Lazy<bool>(() =>
            {
                using var reader = new LinuxX11Keyboard();
                return reader.Available;
            })).Value;
#else
            return false;
#endif
        }
    }

    public static void ReportKey(string keyName, bool isDown)
    {
        int key = LinuxKeyNames.Code(keyName);
        if (key == 0) return;
        // Left/right modifiers share a saved virtual key, but releasing one must not release the other.
        lock (Gate) { if (isDown) Down[keyName] = key; else Down.Remove(keyName); }
    }

    public static void ReleaseAll() { lock (Gate) Down.Clear(); }
    internal static HashSet<int> Snapshot() { lock (Gate) return Down.Values.ToHashSet(); }
}

internal static class LinuxKeyNames
{
    private static readonly Dictionary<string, int> Special = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Backspace"] = 8, ["Back"] = 8, ["Tab"] = 9, ["Enter"] = 13, ["Return"] = 13,
        ["Shift"] = 16, ["LeftShift"] = 16, ["RightShift"] = 16, ["Ctrl"] = 17,
        ["Control"] = 17, ["LeftCtrl"] = 17, ["RightCtrl"] = 17, ["Alt"] = 18, ["LeftAlt"] = 18, ["RightAlt"] = 18,
        ["CapsLock"] = 20, ["Capital"] = 20, ["Escape"] = 27, ["Space"] = 32,
        ["PageUp"] = 33, ["Prior"] = 33, ["PageDown"] = 34, ["Next"] = 34,
        ["End"] = 35, ["Home"] = 36, ["Left"] = 37, ["Up"] = 38, ["Right"] = 39, ["Down"] = 40,
        ["Insert"] = 45, ["Delete"] = 46, ["`"] = 192, ["OemTilde"] = 192, ["-"] = 189, ["OemMinus"] = 189,
        ["="] = 187, ["OemPlus"] = 187, ["["] = 219, ["OemOpenBrackets"] = 219,
        ["]"] = 221, ["OemCloseBrackets"] = 221, ["\\"] = 220, ["OemPipe"] = 220,
        [";"] = 186, ["OemSemicolon"] = 186, ["'"] = 222, ["OemQuotes"] = 222,
        [","] = 188, ["OemComma"] = 188, ["."] = 190, ["OemPeriod"] = 190, ["/"] = 191, ["OemQuestion"] = 191,
        ["Oem1"] = 186, ["Oem2"] = 191, ["Oem3"] = 192, ["Oem4"] = 219, ["Oem5"] = 220,
        ["Oem6"] = 221, ["Oem7"] = 222, ["Oem102"] = 226, ["OemBackslash"] = 226
    };

    internal static int Code(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return 0;
        if (Special.TryGetValue(name, out int special)) return special;
        if (name.Length == 1 && char.IsAsciiLetterOrDigit(name[0])) return char.ToUpperInvariant(name[0]);
        if (name.Length == 2 && name[0] == 'D' && char.IsAsciiDigit(name[1])) return name[1];
        string number = name.StartsWith("NumPad", StringComparison.OrdinalIgnoreCase) ? name[6..]
            : name.StartsWith("Num", StringComparison.OrdinalIgnoreCase) ? name[3..] : "";
        if (int.TryParse(number, out int n) && n is >= 0 and <= 9) return 96 + n;
        if (name.StartsWith('F') && int.TryParse(name[1..], out n) && n is >= 1 and <= 24) return 111 + n;
        if (name.StartsWith("Key", StringComparison.OrdinalIgnoreCase) && int.TryParse(name[3..], out n) && n is > 0 and < 256) return n;
        return 0;
    }

    internal static string Name(int code) => code switch
    {
        8 => "Backspace", 9 => "Tab", 13 => "Enter", 16 => "Shift", 17 => "Ctrl", 18 => "Alt", 20 => "CapsLock",
        27 => "Escape", 32 => "Space", 33 => "PageUp", 34 => "PageDown", 35 => "End", 36 => "Home",
        37 => "Left", 38 => "Up", 39 => "Right", 40 => "Down", 45 => "Insert", 46 => "Delete",
        >= 48 and <= 57 or >= 65 and <= 90 => ((char)code).ToString(),
        >= 96 and <= 105 => $"Num{code - 96}", >= 112 and <= 135 => $"F{code - 111}",
        192 => "`", 189 => "-", 187 => "=", 219 => "[", 221 => "]", 220 => "\\", 186 => ";", 222 => "'", 188 => ",", 190 => ".", 191 => "/", 226 => "OemBackslash",
        _ => $"Key{code}"
    };

    internal static IEnumerable<(int Code, string Symbol)> XSymbols()
    {
        foreach (int code in Enumerable.Range(48, 10).Concat(Enumerable.Range(65, 26)))
            yield return (code, ((char)code).ToString());
        for (int n = 1; n <= 24; n++) yield return (111 + n, $"F{n}");
        for (int n = 0; n <= 9; n++) yield return (96 + n, $"KP_{n}");
        foreach (var item in new[]
        {
            (8, "BackSpace"), (9, "Tab"), (13, "Return"), (16, "Shift_L"), (16, "Shift_R"),
            (17, "Control_L"), (17, "Control_R"), (18, "Alt_L"), (18, "Alt_R"), (20, "Caps_Lock"),
            (27, "Escape"), (32, "space"), (33, "Prior"), (34, "Next"), (35, "End"), (36, "Home"),
            (37, "Left"), (38, "Up"), (39, "Right"), (40, "Down"), (45, "Insert"), (46, "Delete"),
            (192, "grave"), (189, "minus"), (187, "equal"), (219, "bracketleft"), (221, "bracketright"),
            (220, "backslash"), (186, "semicolon"), (222, "apostrophe"), (188, "comma"), (190, "period"), (191, "slash"), (226, "less")
        }) yield return item;
    }
}

#if !WINDOWS
/// <summary>XQueryKeymap on its own display connection; disabled on Wayland rather than misrepresenting Xwayland as global.</summary>
internal sealed class LinuxX11Keyboard : IDisposable
{
    private IntPtr _display;
    private readonly Dictionary<byte, int> _keys = new();
    internal bool Available => _display != IntPtr.Zero;

    internal LinuxX11Keyboard()
    {
        if (!OperatingSystem.IsLinux() || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"))
            || string.Equals(Environment.GetEnvironmentVariable("XDG_SESSION_TYPE"), "wayland", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY"))) return;
        try
        {
            XInitThreads();
            _display = XOpenDisplay(null);
            if (_display == IntPtr.Zero) return;
            foreach (var (code, symbol) in LinuxKeyNames.XSymbols())
            {
                byte keycode = XKeysymToKeycode(_display, XStringToKeysym(symbol));
                if (keycode != 0) _keys.TryAdd(keycode, code);
            }
        }
        catch (DllNotFoundException) { Dispose(); }
    }

    internal HashSet<int> Read()
    {
        var result = new HashSet<int>();
        if (_display == IntPtr.Zero) return result;
        var map = new byte[32];
        XQueryKeymap(_display, map);
        foreach (var (key, code) in _keys) if ((map[key / 8] & (1 << (key % 8))) != 0) result.Add(code);
        return result;
    }

    public void Dispose()
    {
        if (_display != IntPtr.Zero) { XCloseDisplay(_display); _display = IntPtr.Zero; }
    }
    private const string X11 = "libX11.so.6";
    [DllImport(X11, CallingConvention = CallingConvention.Cdecl)] private static extern int XInitThreads();
    [DllImport(X11, CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr XOpenDisplay([MarshalAs(UnmanagedType.LPUTF8Str)] string? name);
    [DllImport(X11, CallingConvention = CallingConvention.Cdecl)] private static extern int XCloseDisplay(IntPtr display);
    [DllImport(X11, CallingConvention = CallingConvention.Cdecl)] private static extern nuint XStringToKeysym([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(X11, CallingConvention = CallingConvention.Cdecl)] private static extern byte XKeysymToKeycode(IntPtr display, nuint key);
    [DllImport(X11, CallingConvention = CallingConvention.Cdecl)] private static extern int XQueryKeymap(IntPtr display, [Out] byte[] keys);
}
#endif
