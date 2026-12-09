using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace PitCrewSharp.App;

/// <summary>
/// Types into a game's own chat (7 November 2026, the owner: "many games have an in-game chat"). The chat key, the text and Enter
/// or Escape go out as keyboard input to whatever window is in front, so it first checks that this is not PitCrew. Keys go as
/// scan codes, which games that read the keyboard through DirectInput also see; the text goes as Unicode characters, which a
/// chat box gets as typed characters. Whether a game's chat takes them is that game's: tried in none yet.
/// </summary>
public static class GameChatTyper
{
    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort Vk, Scan;
        public uint Flags, Time;
        public IntPtr Extra;
    }

    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct Input
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public KeyboardInput Keyboard;
    }

    private const uint KeyboardType = 1, KeyUp = 0x0002, Unicode = 0x0004, ScanCode = 0x0008, Extended = 0x0001;
    private const ushort EnterScan = 0x1C, EscapeScan = 0x01;

    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, Input[] inputs, int size);
    [DllImport("user32.dll")] private static extern uint MapVirtualKey(uint code, uint mapType);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);

    /// <summary>The window in front belongs to another program than PitCrew (a game, one hopes).</summary>
    public static bool SomethingElseInFront(out string what)
    {
        what = "";
        GetWindowThreadProcessId(GetForegroundWindow(), out uint id);
        if (id == 0) return false;
        try { what = Process.GetProcessById((int)id).ProcessName; }
        catch (ArgumentException) { return false; }
        return id != (uint)Environment.ProcessId;
    }

    private static Input Key(ushort scan, bool up, bool extended = false) => new()
    {
        Type = KeyboardType,
        Keyboard = new KeyboardInput { Scan = scan, Flags = ScanCode | (up ? KeyUp : 0) | (extended ? Extended : 0) }
    };

    private static void Press(ushort scan, bool extended = false)
    {
        Send(Key(scan, false, extended));
        Thread.Sleep(30);
        Send(Key(scan, true, extended));
    }

    private static void Send(params Input[] inputs) => SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>());

    /// <summary>The scan code of a virtual key (MAPVK_VK_TO_VSC), 0 for none.</summary>
    public static ushort ScanOf(int virtualKey) => (ushort)MapVirtualKey((uint)virtualKey, 0);

    private static bool IsExtended(int virtualKey) => virtualKey is >= 0x21 and <= 0x2E or 0x6F or 0x90;   // arrows, home/end, ins/del, num /

    /// <summary>Opens the chat with its key and types the text, without sending it.</summary>
    public static void OpenAndType(int chatVirtualKey, string text)
    {
        Press(ScanOf(chatVirtualKey), IsExtended(chatVirtualKey));
        Thread.Sleep(250);   // the game opens its chat box
        foreach (char c in text)
        {
            Send(new Input { Type = KeyboardType, Keyboard = new KeyboardInput { Scan = c, Flags = Unicode } },
                 new Input { Type = KeyboardType, Keyboard = new KeyboardInput { Scan = c, Flags = Unicode | KeyUp } });
            Thread.Sleep(8);
        }
    }

    public static void Enter() => Press(EnterScan);

    /// <summary>Closes the chat without sending. Only while the chat is open: in a game, Escape alone opens its menu.</summary>
    public static void Escape() => Press(EscapeScan);
}
