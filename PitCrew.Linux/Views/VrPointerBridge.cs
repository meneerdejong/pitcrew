using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.VisualTree;
using PitCrewSharp.Services;

namespace PitCrewSharp.LinuxApp;

/// <summary>One independent controller pointer through Avalonia's real input pipeline, pinned to Avalonia 12.1.</summary>
internal sealed class VrPointerBridge : IDisposable
{
    private readonly Pointer _pointer = new(Pointer.GetNextFreeId(), PointerType.Mouse, true);
    private readonly MouseDevice _mouse;
    private readonly Window _window;
    private IInputRoot? _root;
    private Action<RawInputEventArgs>? _input;
    private Visual? _inputVisualRoot;
    private bool _down, _disposed, _dispatching, _cancelPending;
    private Point _position;
    internal Action<TextBox>? TextBoxSelected { get; set; }
    internal bool HasCapture => _pointer.Captured != null;
    internal Point Position => _position;
    internal object Describe(Point point) => new
    {
        Root = _root?.GetType().FullName, PlatformInputAvailable = _input != null,
        RootElement = _inputVisualRoot?.GetType().FullName,
        WindowPoint = point, RootPoint = _inputVisualRoot == null ? null : _window.TranslatePoint(point, _inputVisualRoot),
        WindowHit = (_window.InputHitTest(point) as Control)?.GetType().Name,
        RootHit = _inputVisualRoot is IInputElement element ? (element.InputHitTest(
            _window.TranslatePoint(point, _inputVisualRoot) ?? point) as Control)?.GetType().Name : null
    };

    internal VrPointerBridge(Window window) { _window = window; _mouse = new MouseDevice(_pointer); }

    internal void Attach(VisualTreeAttachmentEventArgs args)
    {
        // Since Avalonia 12, the input root is the presentation source, not the Window itself.
        // Attachment supplies this public interface without reflecting private platform fields.
        _root = args.PresentationSource as IInputRoot;
        _inputVisualRoot = args.RootVisual;
        // The platform callback enters PresentationSource.HandleInputCore before IInputManager:
        // it fills the hit-test result used by hover, move, wheel and release processing.
        // Calling IInputManager directly bypasses that required step in Avalonia 12.
        _input = ((TopLevel)_window).PlatformImpl?.Input;
    }

    internal bool Dispatch(LinuxVrDashboardInput input, Size frameDipSize, PixelSize framePixelSize)
    {
        if (_disposed || _root == null || _input == null || framePixelSize.Width < 1 || framePixelSize.Height < 1
            || !float.IsFinite(input.X) || !float.IsFinite(input.Y) || !float.IsFinite(input.ScrollDelta)) return false;
        if (input.Kind == LinuxVrDashboardInputKind.Leave) { Cancel(); return true; }
        var point = input.Kind == LinuxVrDashboardInputKind.Scroll ? _position :
            new Point(input.X * frameDipSize.Width / framePixelSize.Width, input.Y * frameDipSize.Height / framePixelSize.Height);
        if (!double.IsFinite(point.X + point.Y) || Math.Abs(point.X) > 20000 || Math.Abs(point.Y) > 20000) return false;
        var inside = new Rect(frameDipSize).Contains(point);
        if (!inside && !_down) return false;
        if (input.Kind != LinuxVrDashboardInputKind.Scroll) _position = point;
        var rootPoint = _inputVisualRoot == null ? point : _window.TranslatePoint(point, _inputVisualRoot) ?? point;
        var timestamp = (ulong)Environment.TickCount64;
        var modifiers = _down ? RawInputModifiers.LeftMouseButton : RawInputModifiers.None;
        RawInputEventArgs raw;
        switch (input.Kind)
        {
            case LinuxVrDashboardInputKind.Down:
                if (_down || !inside) return false;
                _down = true;
                raw = new RawPointerEventArgs(_mouse, timestamp, _root, RawPointerEventType.LeftButtonDown,
                    rootPoint, RawInputModifiers.LeftMouseButton);
                break;
            case LinuxVrDashboardInputKind.Up:
                if (!_down) return false;
                _down = false;
                raw = new RawPointerEventArgs(_mouse, timestamp, _root, RawPointerEventType.LeftButtonUp, rootPoint, RawInputModifiers.None);
                break;
            case LinuxVrDashboardInputKind.Scroll:
                raw = new RawMouseWheelEventArgs(_mouse, timestamp, _root, rootPoint,
                    new Vector(0, Math.Clamp(input.ScrollDelta, -12, 12)), modifiers);
                break;
            default:
                raw = new RawPointerEventArgs(_mouse, timestamp, _root, RawPointerEventType.Move, rootPoint, modifiers);
                break;
        }
        _dispatching = true; var canceledDuringDispatch = false;
        try { _input(raw); }
        finally
        {
            _dispatching = false;
            if (_cancelPending) { _cancelPending = false; canceledDuringDispatch = true; Cancel(); }
        }
        if (!canceledDuringDispatch && input.Kind == LinuxVrDashboardInputKind.Up && inside)
        {
            var hit = _window.InputHitTest(point) as Visual;
            var field = hit?.GetSelfAndVisualAncestors().OfType<TextBox>().FirstOrDefault();
            if (field is { IsReadOnly: false, IsEffectivelyEnabled: true }) TextBoxSelected?.Invoke(field);
        }
        return true;
    }

    internal void Cancel()
    {
        _down = false;
        if (_dispatching) { _cancelPending = true; return; }
        if (_root != null && _input != null && !_disposed)
        {
            var rootPoint = _inputVisualRoot == null ? _position : _window.TranslatePoint(_position, _inputVisualRoot) ?? _position;
            _input(new RawPointerEventArgs(_mouse, (ulong)Environment.TickCount64,
                _root, RawPointerEventType.CancelCapture, rootPoint, RawInputModifiers.None));
            _input(new RawPointerEventArgs(_mouse, (ulong)Environment.TickCount64,
                _root, RawPointerEventType.LeaveWindow, rootPoint, RawInputModifiers.None));
        }
        _pointer.Capture(null);
    }
    public void Dispose() { if (_disposed) return; Cancel(); _disposed = true; _mouse.Dispose(); }
}
