#if !WINDOWS
namespace PitCrewSharp.Services;

/// <summary>Linux PTT: SDL2 evdev wheel buttons, X11 global keys, and focused frontend keys on Wayland.</summary>
public sealed partial class PushToTalkService : IDisposable
{
    public static readonly TimeSpan CaptureTimeout = TimeSpan.FromSeconds(15);
    private readonly object _gate = new();
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenSource? _stop;
    private Thread? _thread;
    private bool _disposed, _listening, _pressed;
    private int _key = 86;
    private int? _button;
    private Guid _device;
    private string _deviceName = "";
    private Action<string, int>? _keyCapture;
    private Action<int, Guid, string>? _buttonCapture;
    private long _captureUntil;
    private long _captureGeneration;
    private HashSet<int> _previousKeys = new();
    private bool _reopen = true;

    public bool IsPressed { get { lock (_gate) return _pressed; } }
    public event EventHandler<bool>? OnPttStateChanged;

    public void Initialize()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_thread != null) return;
            _stop = new CancellationTokenSource();
            var stopSource = _stop;
            _thread = new Thread(() => Run(stopSource)) { IsBackground = true, Name = "PitCrew Linux push-to-talk" };
            _thread.Start();
        }
        _ready.Task.Wait(TimeSpan.FromMilliseconds(500));
    }

    public void SetKeyboardKey(string keyName, int vkCode) { lock (_gate) _key = vkCode is > 0 and < 256 ? vkCode : 0; }
    public void SetKeyboardKeyByName(string keyName) { lock (_gate) _key = LinuxKeyNames.Code(keyName); }
    public void SetJoystickButton(int? button, Guid deviceGuid = default, string? deviceName = null)
    {
        lock (_gate) { _button = button is >= 0 ? button : null; _device = deviceGuid; _deviceName = deviceName ?? ""; _reopen = true; }
    }
    public void StartListening() { Initialize(); lock (_gate) _listening = true; }
    public void StopListening()
    {
        bool changed;
        lock (_gate) { _listening = false; changed = _pressed; _pressed = false; }
        if (changed) Notify(false);
    }

    public List<JoystickDeviceInfo> GetJoystickDevices()
    {
        var opened = LinuxJoystick.OpenAll();
        try { return opened.Select(j => new JoystickDeviceInfo { DeviceGuid = j.Id, Name = j.Name, ButtonCount = j.ButtonCount }).ToList(); }
        finally { lock (SdlNative.Gate) foreach (var joystick in opened) joystick.Dispose(); }
    }

    /// <summary>Bind one fresh press. Timeout reports an empty name/key zero; cancellation reports nothing.</summary>
    public void StartKeyCapture(Action<string, int> onCaptured)
    {
        ArgumentNullException.ThrowIfNull(onCaptured);
        Initialize();
        lock (_gate)
        {
            _captureGeneration++; _keyCapture = onCaptured; _buttonCapture = null;
            _previousKeys.UnionWith(LinuxKeyboardInput.Snapshot());
            _captureUntil = Environment.TickCount64 + (long)CaptureTimeout.TotalMilliseconds;
        }
    }
    public void StartJoystickCapture(Action<int, Guid, string> onCaptured)
    {
        ArgumentNullException.ThrowIfNull(onCaptured);
        Initialize();
        lock (_gate)
        {
            _captureGeneration++; _buttonCapture = onCaptured; _keyCapture = null; _reopen = true;
            _captureUntil = Environment.TickCount64 + (long)CaptureTimeout.TotalMilliseconds;
        }
    }
    public void StopCapture() { lock (_gate) { _captureGeneration++; _keyCapture = null; _buttonCapture = null; } }

    private void Run(CancellationTokenSource stopSource)
    {
        var token = stopSource.Token;
        using var keyboard = new LinuxX11Keyboard();
        var joysticks = new List<(LinuxJoystick Device, bool[] Previous)>();
        long lastDiscovery = Environment.TickCount64 - 1001;
        string lastError = "";
        long sampledCapture = -1;
        try
        {
            lock (_gate)
            {
                _previousKeys = keyboard.Read();
                _previousKeys.UnionWith(LinuxKeyboardInput.Snapshot());
            }
            _ready.TrySetResult();
            while (!token.IsCancellationRequested)
            {
                var keys = keyboard.Read(); keys.UnionWith(LinuxKeyboardInput.Snapshot());
                bool reopen, watchButtons;
                long captureGeneration;
                lock (_gate)
                {
                    watchButtons = _button.HasValue || _buttonCapture != null;
                    captureGeneration = _captureGeneration;
                    reopen = _reopen || Environment.TickCount64 - lastDiscovery > 1000;
                    _reopen = false;
                }
                (int Button, Guid Device, string Name)? found = null;
                bool wheelDown = false;
                try
                {
                    if (watchButtons && reopen)
                    {
                        lock (SdlNative.Gate)
                        {
                            // Preserve edges across discovery: reopening an attached wheel must not turn a fresh
                            // press into the baseline merely because the hotplug timer fired in this iteration.
                            var previousByInstance = joysticks.ToDictionary(j => j.Device.InstanceId, j => j.Previous);
                            var opened = LinuxJoystick.OpenAll();
                            foreach (var j in joysticks) j.Device.Dispose();
                            joysticks = opened.Select(j => (j, previousByInstance.TryGetValue(j.InstanceId, out var previous)
                                && previous.Length == j.ButtonCount ? previous : j.Buttons())).ToList();
                        }
                        lastDiscovery = Environment.TickCount64;
                    }
                    if (watchButtons)
                    {
                        lock (SdlNative.Gate)
                        {
                            SdlNative.SDL_JoystickUpdate();
                            int? boundButton;
                            LinuxJoystick? boundDevice;
                            lock (_gate)
                            {
                                boundButton = _button;
                                boundDevice = joysticks.Select(j => j.Device).FirstOrDefault(j => j.Attached && j.Id == _device)
                                    ?? joysticks.Select(j => j.Device).FirstOrDefault(j => j.Attached && _deviceName.Length > 0 && j.Name == _deviceName)
                                    ?? (_device == Guid.Empty && _deviceName.Length == 0 ? joysticks.Select(j => j.Device).FirstOrDefault(j => j.Attached) : null);
                            }
                            foreach (var (joystick, previous) in joysticks)
                            {
                                var now = joystick.Buttons();
                                if (ReferenceEquals(joystick, boundDevice) && boundButton is { } button && button < now.Length) wheelDown = now[button];
                                if (sampledCapture == captureGeneration)
                                    for (int i = 0; i < now.Length; i++)
                                        if (now[i] && !previous[i] && found == null) found = (i, joystick.Id, joystick.Name);
                                Array.Copy(now, previous, now.Length);
                            }
                        }
                    }
                    else if (joysticks.Count > 0)
                    {
                        lock (SdlNative.Gate) foreach (var j in joysticks) j.Device.Dispose();
                        joysticks.Clear();
                    }
                    lastError = "";
                }
                catch (Exception ex)
                {
                    if (lastError != ex.Message) AppLog.Sync.Append($"Linux input: {ex.Message}{Environment.NewLine}");
                    lastError = ex.Message;
                    token.WaitHandle.WaitOne(200);
                }

                bool? changed = null;
                Action? captured = null;
                lock (_gate)
                {
                    bool timedOut = Environment.TickCount64 >= _captureUntil;
                    if (_keyCapture is { } keyCapture)
                    {
                        int key = keys.Except(_previousKeys).Order().FirstOrDefault();
                        if (key != 0 || timedOut)
                        {
                            _keyCapture = null;
                            captured = () => keyCapture(key == 0 ? "" : LinuxKeyNames.Name(key), key);
                        }
                    }
                    else if (_buttonCapture is { } buttonCapture && (found != null || timedOut))
                    {
                        _buttonCapture = null;
                        var result = found;
                        captured = () => buttonCapture(result?.Button ?? -1, result?.Device ?? Guid.Empty, result?.Name ?? "");
                    }
                    _previousKeys = keys;
                    sampledCapture = captureGeneration;
                    bool pressed = _listening && ((_key != 0 && keys.Contains(_key)) || wheelDown);
                    if (pressed != _pressed) { _pressed = pressed; changed = pressed; }
                }
                if (!token.IsCancellationRequested)
                {
                    if (changed is { } pressed) Notify(pressed);
                    try
                    {
                        lock (_gate) if (captureGeneration != _captureGeneration) captured = null;
                        captured?.Invoke();
                    }
                    catch (Exception ex) { AppLog.Sync.Append($"Input binding handler: {ex.Message}{Environment.NewLine}"); }
                }
                token.WaitHandle.WaitOne(10);
            }
        }
        finally
        {
            _ready.TrySetResult();
            lock (SdlNative.Gate) foreach (var j in joysticks) j.Device.Dispose();
            lock (_gate)
            {
                if (ReferenceEquals(_stop, stopSource)) { _stop = null; _thread = null; }
                stopSource.Dispose();
            }
        }
    }

    private void Notify(bool pressed)
    {
        lock (_gate) if (pressed && (_disposed || !_listening || !_pressed)) return;
        try { OnPttStateChanged?.Invoke(this, pressed); }
        catch (Exception ex) { AppLog.Sync.Append($"PTT handler: {ex.Message}{Environment.NewLine}"); }
    }

    public void Dispose()
    {
        lock (_gate) { if (_disposed) return; _disposed = true; }
        StopCapture(); StopListening();
        Thread? thread;
        lock (_gate) { _stop?.Cancel(); thread = _thread; }
        if (thread != null && thread != Thread.CurrentThread) thread.Join(1000);
    }
}
#endif
