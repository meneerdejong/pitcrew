using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace PitCrewSharp.Services
{
    /// <summary>
    /// Global Push-to-Talk service that works even when AMS2 has focus.
    /// Supports keyboard (via low-level hook) and joystick/wheel buttons (via DirectInput).
    ///
    /// A wheel button is bound on the device it was pressed on: binding watches every attached controller with buttons,
    /// because on a rig the first one Windows lists is often the pedals or a shifter (on the owner's PC: P1000 pedals with no
    /// buttons, the SIMAGIC wheelbase second), and only listening to that one never saw a wheel press. The device is
    /// remembered by its instance GUID and name, so push-to-talk finds it again after a restart or when it is plugged back in.
    /// </summary>
    public class PushToTalkService : IDisposable
    {
        // Win32 interop for global keyboard hook
        private const int WH_KEYBOARD_LL = 13;
        private const int WM_KEYDOWN = 0x0100;
        private const int WM_KEYUP = 0x0101;
        private const int WM_SYSKEYDOWN = 0x0104;
        private const int WM_SYSKEYUP = 0x0105;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc callback, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll")]
        private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetModuleHandle(string? lpModuleName);

        private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

        // State
        private int _pttVirtualKey = 0x56; // 'V' key default
        private string _pttKeyName = "V";
        private int? _pttJoystickButton;
        private bool _isPressed;
        private bool _isListening;
        private bool _isCapturingKey;
        private Action<string, int>? _onKeyCaptured;  // (keyName, vkCode)

        // Wheel / joystick
        private SharpDX.DirectInput.DirectInput? _directInput;

        /// <summary>
        /// One DirectInput for the whole app, and one call into it at a time. Push-to-talk and the voice-note button
        /// (10 Oct 2026) each had their own and each looked for an absent wheel every two seconds on a pool thread: two
        /// device enumerations at once corrupted the native heap, and the app died in ntdll (0xc0000374) twice, both dumps in
        /// DirectInput.GetDevices from OpenJoystick.
        /// </summary>
        private static readonly object DiLock = new();
        private static SharpDX.DirectInput.DirectInput? _sharedDirectInput;
        private SharpDX.DirectInput.Joystick? _joystick;          // the bound device, opened while listening
        private CancellationTokenSource? _joystickCts;            // listening
        private CancellationTokenSource? _captureCts;             // binding
        private Guid _joystickGuid = Guid.Empty;
        private string _joystickName = "";

        /// <summary>How long binding waits for a press before it gives up.</summary>
        public static readonly TimeSpan CaptureTimeout = TimeSpan.FromSeconds(15);

        public bool IsPressed => _isPressed;

        /// <summary>true = PTT pressed, false = released</summary>
        public event EventHandler<bool>? OnPttStateChanged;

        private bool _initialized;

        private static void Log(string text) =>
            AppLog.Sync.Append($"[{DateTime.Now:HH:mm:ss.fff}] PushToTalk: {text}{Environment.NewLine}");

        /// <summary>
        /// The keyboard hook and DirectInput. Safe to call more than once: voice chat calls it when it starts (after logging
        /// in), and binding a key or a wheel button in the settings calls it first, so binding also works before that.
        /// Any thread: the keyboard hook runs on a thread of its own (KeyboardHook).
        /// </summary>
        public void Initialize()
        {
            if (_initialized) return;
            _initialized = true;

            // Global keyboard hook (one for every instance, on a thread of its own: see KeyboardHook)
            KeyboardHook.Add(this);

            // Initialize DirectInput for joystick (shared, see DiLock)
            try
            {
                lock (DiLock) _directInput = _sharedDirectInput ??= new SharpDX.DirectInput.DirectInput();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"PushToTalk: DirectInput init failed: {ex.Message}");
            }
        }

        public void SetKeyboardKey(string keyName, int vkCode)
        {
            _pttKeyName = keyName;
            _pttVirtualKey = vkCode;
        }

        /// <summary>Set PTT key by name only (for settings restore). Converts name back to vkCode.</summary>
        public void SetKeyboardKeyByName(string keyName)
        {
            int vkCode = VkCodeFromKeyName(keyName);
            if (vkCode > 0)
            {
                _pttKeyName = keyName;
                _pttVirtualKey = vkCode;
            }
        }

        /// <summary>
        /// The wheel button for push-to-talk and the device it is on. Without a device (a binding saved by an older version):
        /// the first attached controller that has that button, a wheel before anything else.
        /// </summary>
        public void SetJoystickButton(int? button, Guid deviceGuid = default, string? deviceName = null)
        {
            _pttJoystickButton = button;
            _joystickGuid = deviceGuid;
            _joystickName = deviceName ?? "";
            CloseJoystick();
            if (_isListening && button.HasValue) StartJoystickPolling();
        }

        public void StartListening()
        {
            _isListening = true;
            if (_pttJoystickButton.HasValue) StartJoystickPolling();
        }

        public void StopListening()
        {
            _isListening = false;
            try { _joystickCts?.Cancel(); } catch (ObjectDisposedException) { }
            if (_isPressed)
            {
                _isPressed = false;
                OnPttStateChanged?.Invoke(this, false);
            }
        }

        /// <summary>The attached game controllers that have buttons.</summary>
        public List<JoystickDeviceInfo> GetJoystickDevices()
        {
            var devices = new List<JoystickDeviceInfo>();
            if (_directInput == null) return devices;

            lock (DiLock)
            try
            {
                foreach (var dev in _directInput.GetDevices(SharpDX.DirectInput.DeviceClass.GameControl,
                             SharpDX.DirectInput.DeviceEnumerationFlags.AttachedOnly))
                {
                    int buttons = 0;
                    try
                    {
                        using var joy = new SharpDX.DirectInput.Joystick(_directInput, dev.InstanceGuid);
                        buttons = joy.Capabilities.ButtonCount;
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"PushToTalk: {dev.InstanceName}: {ex.Message}");
                    }
                    if (buttons > 0)
                        devices.Add(new JoystickDeviceInfo { DeviceGuid = dev.InstanceGuid, Name = dev.InstanceName, ButtonCount = buttons });
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"PushToTalk: GetJoystickDevices failed: {ex.Message}");
            }

            return devices;
        }

        /// <summary>Start capturing next keyboard key press</summary>
        public void StartKeyCapture(Action<string, int> onCaptured)
        {
            _isCapturingKey = true;
            _onKeyCaptured = onCaptured;
        }

        /// <summary>
        /// Waits for the next button press on any attached controller and reports (button, device, device name), on a
        /// background thread. A button that is already down when binding starts is not taken (some wheels hold one for a mode
        /// switch); it has to go down. No press within <see cref="CaptureTimeout"/>: reports button -1.
        /// </summary>
        public void StartJoystickCapture(Action<int, Guid, string> onCaptured)
        {
            CancelJoystickCapture();
            var di = _directInput;
            if (di == null)
            {
                onCaptured(-1, Guid.Empty, "");
                return;
            }
            var cts = new CancellationTokenSource(CaptureTimeout);
            _captureCts = cts;

            Task.Run(async () =>
            {
                var watched = new List<(SharpDX.DirectInput.Joystick Joy, Guid Guid, string Name, bool[] Down)>();
                (int Button, Guid Guid, string Name)? found = null;
                try
                {
                    lock (DiLock)
                    foreach (var dev in di.GetDevices(SharpDX.DirectInput.DeviceClass.GameControl,
                                 SharpDX.DirectInput.DeviceEnumerationFlags.AttachedOnly))
                    {
                        try
                        {
                            var joy = new SharpDX.DirectInput.Joystick(di, dev.InstanceGuid);
                            if (joy.Capabilities.ButtonCount == 0)
                            {
                                joy.Dispose();
                                continue;
                            }
                            joy.Acquire();
                            joy.Poll();
                            watched.Add((joy, dev.InstanceGuid, dev.InstanceName, (bool[])joy.GetCurrentState().Buttons.Clone()));
                        }
                        catch (Exception ex)
                        {
                            Debug.WriteLine($"PushToTalk: capture cannot open {dev.InstanceName}: {ex.Message}");
                        }
                    }

                    while (found == null && !cts.IsCancellationRequested)
                    {
                        foreach (var (joy, guid, name, down) in watched)
                        {
                            bool[] now;
                            try
                            {
                                lock (DiLock)
                                {
                                    joy.Poll();
                                    now = joy.GetCurrentState().Buttons;
                                }
                            }
                            catch (SharpDX.SharpDXException)
                            {
                                try { lock (DiLock) joy.Acquire(); } catch { }
                                continue;
                            }
                            for (int b = 0; b < now.Length && b < down.Length; b++)
                            {
                                if (now[b] && !down[b] && found == null) found = (b, guid, name);
                                down[b] = now[b];
                            }
                            if (found != null) break;
                        }
                        if (found == null) await Task.Delay(10, cts.Token);
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    Debug.WriteLine($"PushToTalk: capture failed: {ex.Message}");
                }
                finally
                {
                    lock (DiLock)
                    foreach (var w in watched)
                    {
                        try { w.Joy.Unacquire(); } catch { }
                        try { w.Joy.Dispose(); } catch { }
                    }
                }

                // Cancelled by a new binding or by StopCapture: nobody is waiting for an answer any more.
                if (!ReferenceEquals(_captureCts, cts)) return;
                _captureCts = null;
                if (found is { } f) onCaptured(f.Button, f.Guid, f.Name);
                else onCaptured(-1, Guid.Empty, "");
            });
        }

        public void StopCapture()
        {
            _isCapturingKey = false;
            _onKeyCaptured = null;
            CancelJoystickCapture();
        }

        private void CancelJoystickCapture()
        {
            var cts = _captureCts;
            _captureCts = null;
            try { cts?.Cancel(); } catch (ObjectDisposedException) { }
        }

        // --- Private helpers ---

        /// <summary>A key went down or up (on the KeyboardHook worker, never on the hook's own thread).</summary>
        private void OnKey(int vkCode, bool isDown, bool isUp)
        {
            // Key capture mode
            if (_isCapturingKey && isDown)
            {
                _isCapturingKey = false;
                string name = KeyNameFromVkCode(vkCode);
                _onKeyCaptured?.Invoke(name, vkCode);
                _onKeyCaptured = null;
            }
            // PTT mode
            else if (_isListening && vkCode == _pttVirtualKey)
            {
                if (isDown && !_isPressed)
                {
                    _isPressed = true;
                    OnPttStateChanged?.Invoke(this, true);
                }
                else if (isUp && _isPressed)
                {
                    _isPressed = false;
                    OnPttStateChanged?.Invoke(this, false);
                }
            }
        }

        /// <summary>
        /// Opens the bound device: by its instance GUID, else by its name (Windows gave it a new GUID), else (a binding without
        /// a device) the first controller that has the button, a wheel first. False when it is not attached.
        /// </summary>
        private bool OpenJoystick()
        {
            CloseJoystick();
            var di = _directInput;
            if (di == null || !_pttJoystickButton.HasValue) return false;
            lock (DiLock)
            try
            {
                var attached = di.GetDevices(SharpDX.DirectInput.DeviceClass.GameControl,
                    SharpDX.DirectInput.DeviceEnumerationFlags.AttachedOnly);
                SharpDX.DirectInput.DeviceInstance? pick = null;
                if (_joystickGuid != Guid.Empty)
                    pick = attached.FirstOrDefault(d => d.InstanceGuid == _joystickGuid);
                if (pick == null && _joystickName.Length > 0)
                    pick = attached.FirstOrDefault(d => d.InstanceName == _joystickName);
                if (pick == null && _joystickGuid == Guid.Empty && _joystickName.Length == 0)
                {
                    foreach (var dev in attached.OrderBy(d => d.Type == SharpDX.DirectInput.DeviceType.Driving ? 0 : 1))
                    {
                        using var probe = new SharpDX.DirectInput.Joystick(di, dev.InstanceGuid);
                        if (probe.Capabilities.ButtonCount > _pttJoystickButton.Value)
                        {
                            pick = dev;
                            break;
                        }
                    }
                }
                if (pick == null) return false;

                // 14 Oct 2026: once Acquire never returned (from 2 s after the start for hours, holding DiLock, so no wheel
                // push-to-talk all session); not reproducible on its own (2 ms). The log shows it if it happens again.
                var sw = Stopwatch.StartNew();
                Log($"opening {pick.InstanceName}");
                var joy = new SharpDX.DirectInput.Joystick(di, pick.InstanceGuid);
                joy.Properties.BufferSize = 128;
                joy.Acquire();
                Log($"opened {pick.InstanceName} in {sw.ElapsedMilliseconds} ms");
                _joystick = joy;
                _joystickGuid = pick.InstanceGuid;
                _joystickName = pick.InstanceName;
                return true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"PushToTalk: cannot open the push-to-talk device: {ex.Message}");
                CloseJoystick();
                return false;
            }
        }

        private void CloseJoystick()
        {
            var joy = _joystick;
            _joystick = null;
            if (joy == null) return;
            lock (DiLock)
            {
                try { joy.Unacquire(); } catch { }
                try { joy.Dispose(); } catch { }
            }
        }

        /// <summary>
        /// Reads the bound button every 10 ms while listening, on a thread of its own. A device that is not there (the wheel
        /// switched on after the app, unplugged and back) is looked for again every five seconds.
        /// </summary>
        private void StartJoystickPolling()
        {
            // Only cancelled from outside, never disposed there: the thread disposes its own source when it ends. A source
            // disposed under a running thread made token.WaitHandle throw there and took the whole app down (BR-00012).
            try { _joystickCts?.Cancel(); } catch (ObjectDisposedException) { }
            var cts = new CancellationTokenSource();
            _joystickCts = cts;
            var token = cts.Token;

            new Thread(() =>
            {
                try { PollJoystick(token); }
                catch (Exception ex) { Debug.WriteLine($"PushToTalk: wheel polling stopped: {ex.Message}"); }
                finally { cts.Dispose(); }
            }) { IsBackground = true, Name = "PitCrew push-to-talk wheel" }.Start();
        }

        private void PollJoystick(CancellationToken token)
        {
            DateTime nextOpen = DateTime.MinValue;
            while (!token.IsCancellationRequested)
            {
                try
                {
                    if (_joystick == null && DateTime.UtcNow >= nextOpen)
                    {
                        if (!OpenJoystick()) nextOpen = DateTime.UtcNow.AddSeconds(5);
                    }
                    var joy = _joystick;
                    if (joy != null && _pttJoystickButton is int btn)
                    {
                        bool[] buttons;
                        lock (DiLock)
                        {
                            joy.Poll();
                            buttons = joy.GetCurrentState().Buttons;
                        }
                        if (btn >= 0 && btn < buttons.Length)
                        {
                            bool pressed = buttons[btn];
                            if (pressed && !_isPressed)
                            {
                                _isPressed = true;
                                OnPttStateChanged?.Invoke(this, true);
                            }
                            else if (!pressed && _isPressed)
                            {
                                _isPressed = false;
                                OnPttStateChanged?.Invoke(this, false);
                            }
                        }
                    }
                }
                catch (SharpDX.SharpDXException)
                {
                    // Device lost: let go of the button, open it again (now or in two seconds).
                    CloseJoystick();
                    if (_isPressed)
                    {
                        _isPressed = false;
                        OnPttStateChanged?.Invoke(this, false);
                    }
                }
                catch { }

                if (token.WaitHandle.WaitOne(10)) break;
            }
        }

        private static string KeyNameFromVkCode(int vkCode)
        {
            // Common keys
            return vkCode switch
            {
                0x08 => "Backspace",
                0x09 => "Tab",
                0x0D => "Enter",
                0x10 => "Shift",
                0x11 => "Ctrl",
                0x12 => "Alt",
                0x14 => "CapsLock",
                0x1B => "Escape",
                0x20 => "Space",
                >= 0x30 and <= 0x39 => ((char)vkCode).ToString(),
                >= 0x41 and <= 0x5A => ((char)vkCode).ToString(),
                >= 0x60 and <= 0x69 => $"Num{vkCode - 0x60}",
                >= 0x70 and <= 0x87 => $"F{vkCode - 0x6F}",
                0xC0 => "`",
                0xBD => "-",
                0xBB => "=",
                0xDB => "[",
                0xDD => "]",
                0xDC => "\\",
                0xBA => ";",
                0xDE => "'",
                0xBC => ",",
                0xBE => ".",
                0xBF => "/",
                _ => $"Key{vkCode}"
            };
        }

        private static int VkCodeFromKeyName(string keyName)
        {
            return keyName switch
            {
                "Backspace" => 0x08,
                "Tab" => 0x09,
                "Enter" => 0x0D,
                "Shift" => 0x10,
                "Ctrl" => 0x11,
                "Alt" => 0x12,
                "CapsLock" => 0x14,
                "Escape" => 0x1B,
                "Space" => 0x20,
                "`" => 0xC0,
                "-" => 0xBD,
                "=" => 0xBB,
                "[" => 0xDB,
                "]" => 0xDD,
                "\\" => 0xDC,
                ";" => 0xBA,
                "'" => 0xDE,
                "," => 0xBC,
                "." => 0xBE,
                "/" => 0xBF,
                _ => ResolveKeyName(keyName)
            };
        }

        private static int ResolveKeyName(string keyName)
        {
            // Single letter A-Z
            if (keyName.Length == 1 && keyName[0] >= 'A' && keyName[0] <= 'Z')
                return keyName[0]; // 0x41-0x5A

            // Single digit 0-9
            if (keyName.Length == 1 && keyName[0] >= '0' && keyName[0] <= '9')
                return keyName[0]; // 0x30-0x39

            // Numpad: Num0-Num9
            if (keyName.StartsWith("Num") && keyName.Length == 4 &&
                keyName[3] >= '0' && keyName[3] <= '9')
                return 0x60 + (keyName[3] - '0');

            // Function keys: F1-F24
            if (keyName.StartsWith("F") && keyName.Length >= 2 &&
                int.TryParse(keyName[1..], out int fNum) && fNum >= 1 && fNum <= 24)
                return 0x6F + fNum;

            // Key{vkCode} fallback format
            if (keyName.StartsWith("Key") && int.TryParse(keyName[3..], out int rawVk))
                return rawVk;

            return 0; // Unknown
        }

        public void Dispose()
        {
            StopListening();
            try { _joystickCts?.Cancel(); } catch (ObjectDisposedException) { }   // the polling thread disposes it

            KeyboardHook.Remove(this);

            CancelJoystickCapture();
            CloseJoystick();
            _directInput = null;   // shared (DiLock): not disposed here, the other button service still uses it
        }
        /// <summary>
        /// The low-level keyboard hook, one for every PushToTalkService (push-to-talk and the voice-note button), on a thread
        /// of its own. Windows hands every key press of every program (the game too) to the hook's thread and waits for the
        /// hook to return before the program gets it. It used to sit on the UI thread, so each key in the game waited while
        /// the UI thread was busy (a telemetry tick, a stall of 300 ms to 2 s in coaching.log), and with two services there
        /// were two hooks (14 Oct 2026, AMS2 frame drop investigation). The hook only queues the key; a worker thread hands it
        /// to the services in order.
        /// </summary>
        private static class KeyboardHook
        {
            [StructLayout(LayoutKind.Sequential)]
            private struct Msg
            {
                public IntPtr Hwnd;
                public uint Message;
                public IntPtr WParam;
                public IntPtr LParam;
                public uint Time;
                public int X;
                public int Y;
            }

            [DllImport("user32.dll")]
            private static extern int GetMessage(out Msg msg, IntPtr hwnd, uint min, uint max);

            private static readonly object Gate = new();
            private static readonly List<PushToTalkService> Services = new();
            private static readonly BlockingCollection<(int Vk, bool Down, bool Up)> Keys = new();
            private static LowLevelKeyboardProc? _proc;   // kept alive: Windows calls it
            private static IntPtr _hook;
            private static bool _started;

            public static void Add(PushToTalkService service)
            {
                lock (Gate)
                {
                    if (!Services.Contains(service)) Services.Add(service);
                    if (_started) return;
                    _started = true;
                }
                new Thread(HookLoop) { IsBackground = true, Name = "PitCrew keyboard hook", Priority = ThreadPriority.AboveNormal }.Start();
                new Thread(Deliver) { IsBackground = true, Name = "PitCrew keyboard keys" }.Start();
            }

            public static void Remove(PushToTalkService service)
            {
                lock (Gate) Services.Remove(service);
            }

            private static void HookLoop()
            {
                _proc = Callback;
                using (var process = Process.GetCurrentProcess())
                using (var module = process.MainModule)
                    _hook = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, GetModuleHandle(module?.ModuleName), 0);
                if (_hook == IntPtr.Zero)
                {
                    Debug.WriteLine("PushToTalk: Failed to install keyboard hook");
                    return;
                }
                // The hook is called from this loop; the thread ends with the process (and the hook with it).
                while (GetMessage(out _, IntPtr.Zero, 0, 0) > 0) { }
            }

            private static IntPtr Callback(int nCode, IntPtr wParam, IntPtr lParam)
            {
                if (nCode >= 0)
                {
                    int vkCode = Marshal.ReadInt32(lParam);
                    bool isDown = (int)wParam == WM_KEYDOWN || (int)wParam == WM_SYSKEYDOWN;
                    bool isUp = (int)wParam == WM_KEYUP || (int)wParam == WM_SYSKEYUP;
                    Keys.Add((vkCode, isDown, isUp));
                }
                return CallNextHookEx(_hook, nCode, wParam, lParam);
            }

            private static void Deliver()
            {
                foreach (var (vk, down, up) in Keys.GetConsumingEnumerable())
                {
                    PushToTalkService[] services;
                    lock (Gate) services = Services.ToArray();
                    foreach (var service in services)
                    {
                        try { service.OnKey(vk, down, up); }
                        catch (Exception ex) { Debug.WriteLine($"PushToTalk: key handler failed: {ex.Message}"); }
                    }
                }
            }
        }
    }
}
