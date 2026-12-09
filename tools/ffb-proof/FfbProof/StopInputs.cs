using System.Runtime.InteropServices;
using SharpDX.DirectInput;

namespace FfbProof;

/// <summary>
/// The emergency stop, on something that is not the wheel: a wheel gone wild can not be reached for its buttons. Listens on its own
/// threads, so a slow force loop can not hold it up. A key is watched two ways, because GetAsyncKeyState did not see Pause/Break
/// during a drive in LMU (6 November): that call, and Windows' raw keyboard input, which also reaches a window in the background.
/// </summary>
public sealed class StopInputs
{
    private const int WmInput = 0x00FF, HeaderSize = 24, KeyFlagsOffset = 26, VKeyOffset = 30;
    private const uint RidInput = 0x10000003, InputSink = 0x100;

    [StructLayout(LayoutKind.Sequential)]
    private struct RawInputDevice { public ushort UsagePage, Usage; public uint Flags; public IntPtr Target; }

    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterRawInputDevices(RawInputDevice[] devices, uint count, uint size);
    [DllImport("user32.dll")] private static extern uint GetRawInputData(IntPtr input, uint command, byte[]? data, ref uint size, uint headerSize);

    private readonly Keys _key;
    private readonly string? _deviceName;
    private readonly int _button;
    private readonly Action<string> _heard;
    private volatile string? _stoppedBy;

    /// <param name="key">The stop key, or None.</param>
    /// <param name="deviceName">Part of the name of a game controller that is not the wheel, or null.</param>
    /// <param name="button">Its stop button, from 1.</param>
    /// <param name="heard">Told of every press seen, the stop or not, on a listening thread.</param>
    public StopInputs(Keys key, string? deviceName, int button, Action<string> heard)
    {
        _key = key;
        _deviceName = deviceName;
        _button = button;
        _heard = heard;
    }

    /// <summary>What stopped it, or null. Stays set.</summary>
    public string? StoppedBy => _stoppedBy;

    public void Start(string wheelName)
    {
        new Thread(ListenToKeyboard) { IsBackground = true, Name = "stop keyboard" }.Start();
        new Thread(() => Poll(wheelName)) { IsBackground = true, Name = "stop poll" }.Start();
    }

    private void Hear(string what, bool isStop)
    {
        if (isStop) _stoppedBy ??= what;
        _heard(what + (isStop ? " (the stop)" : ""));
    }

    private void ListenToKeyboard()
    {
        _ = new RawKeyboard(this);
        Application.Run();
    }

    private void Poll(string wheelName)
    {
        using var input = new DirectInput();
        using var window = new Form();
        var devices = input.GetDevices(DeviceClass.GameControl, DeviceEnumerationFlags.AttachedOnly)
            .Where(d => !d.ProductName.Contains("vJoy", StringComparison.OrdinalIgnoreCase) && !d.ProductName.Equals(wheelName, StringComparison.OrdinalIgnoreCase))
            .Select(d => (Name: d.ProductName, Device: new WheelDevice(input, d, window.Handle, forForce: false), Held: new bool[256]))
            .ToList();
        _heard("Listening to: " + (devices.Count == 0 ? "no other controllers" : string.Join(", ", devices.Select(d => d.Name))));

        bool keyHeld = false;
        while (true)
        {
            if (_key != Keys.None)
            {
                bool now = (GetAsyncKeyState((int)_key) & 0x8000) != 0;
                if (now && !keyHeld) Hear($"key {_key}, GetAsyncKeyState", true);
                keyHeld = now;
            }
            foreach (var (name, device, held) in devices)
            {
                bool[] buttons = device.Read().Buttons;
                for (int b = 0; b < buttons.Length && b < held.Length; b++)
                {
                    if (buttons[b] && !held[b])
                        Hear($"{name} button {b + 1}", _deviceName != null && name.Contains(_deviceName, StringComparison.OrdinalIgnoreCase) && b + 1 == _button);
                    held[b] = buttons[b];
                }
            }
            Thread.Sleep(2);
        }
    }

    private sealed class RawKeyboard : NativeWindow
    {
        private readonly StopInputs _owner;
        private readonly byte[] _buffer = new byte[64];
        private ushort _held;

        public RawKeyboard(StopInputs owner)
        {
            _owner = owner;
            CreateHandle(new CreateParams());
            var device = new[] { new RawInputDevice { UsagePage = 1, Usage = 6, Flags = InputSink, Target = Handle } };
            if (!RegisterRawInputDevices(device, 1, (uint)Marshal.SizeOf<RawInputDevice>()))
                _owner._heard("Raw keyboard input refused, error " + Marshal.GetLastWin32Error());
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WmInput)
            {
                uint size = (uint)_buffer.Length;
                if (GetRawInputData(m.LParam, RidInput, _buffer, ref size, HeaderSize) != uint.MaxValue)
                {
                    ushort key = BitConverter.ToUInt16(_buffer, VKeyOffset);
                    bool released = (BitConverter.ToUInt16(_buffer, KeyFlagsOffset) & 1) != 0;
                    if (released) { if (key == _held) _held = 0; }
                    else if (key != _held)
                    {
                        _held = key;
                        // Never letters, digits or punctuation: this sees all typing, in every program, and must not write it down.
                        bool isStop = (Keys)key == _owner._key;
                        if (isStop || (Keys)key is >= Keys.F1 and <= Keys.F24 or Keys.Pause or Keys.Scroll)
                            _owner.Hear($"key {(Keys)key}, raw input", isStop);
                    }
                }
            }
            base.WndProc(ref m);
        }
    }
}
