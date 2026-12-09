using System.Buffers;

namespace PitCrewSharp.Services;

/// <summary>Owns one native VR helper. UI rendering stays in Avalonia; compositor/GL IPC stays in the isolated process.</summary>
public sealed class LinuxVrOverlayService : IAsyncDisposable
{
    private readonly ILinuxVrBackend _backend;
    private readonly ArrayPool<byte> _framePool;
    private readonly SemaphoreSlim _startGate = new(1, 1);
    private readonly SemaphoreSlim _keyboardGate = new(1, 1);
    private readonly object _gate = new();
    private LinuxVrOverlayOptions _options = new();
    private Frame? _hud, _dashboard;
    private CancellationTokenSource? _run;
    private Task? _pump;
    private long _generation = 1, _sessionRevision;
    private long _keyboardRequestId = -1, _quitUntil;
    private int _clearing;
    private volatile bool _disposed, _active, _hudActive, _dashboardActive, _dashboardShown, _quit;
    private LinuxVrStatus _status = new(LinuxVrStatusKind.Stopped);
    private sealed class Frame : IDisposable
    {
        private byte[]? _pixels;
        private readonly ArrayPool<byte> _pool;
        public byte[] Pixels => _pixels ?? throw new ObjectDisposedException(nameof(Frame));
        public int Width { get; }
        public int Height { get; }
        public long Generation { get; }
        public long LayoutRevision { get; }
        public Frame(ArrayPool<byte> pool, byte[] source, int width, int height, long generation, long layoutRevision)
        {
            _pool = pool; Width = width; Height = height; Generation = generation; LayoutRevision = layoutRevision;
            int length = checked(width * height * 4);
            _pixels = pool.Rent(length);
            source.AsSpan(0, length).CopyTo(_pixels);
        }
        public void Dispose()
        {
            byte[]? pixels = Interlocked.Exchange(ref _pixels, null);
            if (pixels != null) _pool.Return(pixels, clearArray: true);
        }
    }

    public LinuxVrOverlayService() : this(new LinuxVrProcessBackend()) { }
    public LinuxVrOverlayService(ILinuxVrBackend backend, ArrayPool<byte>? framePool = null)
    {
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _framePool = framePool ?? ArrayPool<byte>.Shared;
    }
    public long ContentGeneration => Interlocked.Read(ref _generation);
    public bool IsSessionActive => _active;
    public bool IsOverlayActive => _active && _hudActive;
    public bool IsDashboardActive => _active && _dashboardActive;
    public bool IsDashboardShown => _active && _dashboardShown;
    public bool QuitRequested => _quit;
    public string LastError => _status.Kind is LinuxVrStatusKind.Active or LinuxVrStatusKind.Stopped ? "" : _status.Message;
    public LinuxVrStatus Status => _status;
    public event Action<LinuxVrDashboardInput>? DashboardInput;
    public event Action<LinuxVrKeyboardResult>? KeyboardResult;
    public event Action<LinuxVrStatus>? StatusChanged;
    public event Action<LinuxVrDashboardFrameSubmitted>? DashboardFrameSubmitted;

    public async Task<bool> StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_quit && Environment.TickCount64 < Interlocked.Read(ref _quitUntil)) return false;
        long revision = Interlocked.Read(ref _sessionRevision);
        await _startGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (revision != Interlocked.Read(ref _sessionRevision)) return false;
            if (Volatile.Read(ref _clearing) != 0) return false;
            if (_active) return true;
            if (_pump != null) await _pump.WaitAsync(TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
            SetStatus(new(LinuxVrStatusKind.Starting));
            long startingGeneration = ContentGeneration;
            var startingOptions = _options;
            await _backend.StartAsync(startingOptions, startingGeneration, cancellationToken).ConfigureAwait(false);
            if (ContentGeneration != startingGeneration) await _backend.ClearContentAsync(ContentGeneration, cancellationToken).ConfigureAwait(false);
            if (!ReferenceEquals(_options, startingOptions)) await _backend.ApplyOptionsAsync(_options, cancellationToken).ConfigureAwait(false);
            if (_disposed || cancellationToken.IsCancellationRequested || revision != Interlocked.Read(ref _sessionRevision))
            {
                await RetireAsync().ConfigureAwait(false);
                return false;
            }
            var run = new CancellationTokenSource();
            bool accepted;
            lock (_gate)
            {
                accepted = !_disposed && !cancellationToken.IsCancellationRequested && revision == Interlocked.Read(ref _sessionRevision);
                if (accepted) { _quit = false; _active = _hudActive = true; _dashboardActive = _options.DashboardEnabled; _run = run; }
            }
            if (!accepted) { run.Dispose(); await RetireAsync().ConfigureAwait(false); return false; }
            SetStatus(new(LinuxVrStatusKind.Active, ClientLibraryPath: _backend.ClientLibraryPath, CompositorConnected: true));
            _pump = Task.Run(() => PumpAsync(run));
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await RetireAsync().ConfigureAwait(false);
            SetStatus(new(LinuxVrStatusKind.Stopped));
            throw;
        }
        catch (Exception error)
        {
            await RetireAsync().ConfigureAwait(false);
            _active = _hudActive = _dashboardActive = _dashboardShown = false;
            if (_disposed || revision != Interlocked.Read(ref _sessionRevision)) SetStatus(new(LinuxVrStatusKind.Stopped));
            else SetError(error);
            return false;
        }
        finally { _startGate.Release(); }
    }

    public async Task ApplyOptionsAsync(LinuxVrOverlayOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ObjectDisposedException.ThrowIf(_disposed, this);
        bool disablingDashboard = _options.DashboardEnabled && !options.DashboardEnabled;
        _options = options.Validated();
        if (disablingDashboard)
        {
            long request = Interlocked.Exchange(ref _keyboardRequestId, -1);
            if (request >= 0) Invoke(KeyboardResult, new("", ContentGeneration, true, request));
        }
        if (_active) await _backend.ApplyOptionsAsync(_options, CancellationToken.None).ConfigureAwait(false);
    }

    public async Task RecenterAsync()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_active) await _backend.RecenterAsync(CancellationToken.None).ConfigureAwait(false);
    }

    public bool UpdateHudTexture(byte[] rgba, int width, int height, long generation) => Queue(false, rgba, width, height, generation);
    public bool UpdateDashboardTexture(byte[] rgba, int width, int height, long generation) => Queue(true, rgba, width, height, generation);
    public bool UpdateDashboardTexture(byte[] rgba, int width, int height, long generation, long layoutRevision) => Queue(true, rgba, width, height, generation, layoutRevision);
    public bool UpdateHudTexture(byte[] rgba, int width, int height) => UpdateHudTexture(rgba, width, height, ContentGeneration);
    public bool UpdateDashboardTexture(byte[] rgba, int width, int height) => UpdateDashboardTexture(rgba, width, height, ContentGeneration);
    private bool Queue(bool dashboard, byte[] rgba, int width, int height, long generation, long layoutRevision = 0)
    {
        if (_disposed || !_active || Volatile.Read(ref _clearing) != 0 || generation != ContentGeneration ||
            width <= 0 || height <= 0 || width > 4096 || height > 4096 || (long)width * height * 4 > 16 * 1024 * 1024 ||
            rgba == null || rgba.LongLength != (long)width * height * 4) return false;
        var frame = new Frame(_framePool, rgba, width, height, generation, layoutRevision);
        Frame? retired;
        lock (_gate)
        {
            if (_disposed || !_active || _clearing != 0 || generation != ContentGeneration || (dashboard && !_options.DashboardEnabled)) { frame.Dispose(); return false; }
            if (dashboard) { retired = _dashboard; _dashboard = frame; }
            else { retired = _hud; _hud = frame; }
        }
        retired?.Dispose();
        return true;
    }

    private void DropQueuedFrames()
    {
        Frame? hud, dashboard;
        lock (_gate) { hud = _hud; dashboard = _dashboard; _hud = _dashboard = null; }
        hud?.Dispose(); dashboard?.Dispose();
    }

    /// <summary>Privacy barrier. A failed native clear destroys this instance's helper before the task completes.</summary>
    public async Task ClearContentAsync()
    {
        long generation = Interlocked.Increment(ref _generation);
        long revision = Interlocked.Read(ref _sessionRevision);
        Interlocked.Increment(ref _clearing);
        Interlocked.Exchange(ref _keyboardRequestId, -1);
        DropQueuedFrames();
        try
        {
            if (_active) await _backend.ClearContentAsync(generation, CancellationToken.None).ConfigureAwait(false);
            else { Interlocked.Increment(ref _sessionRevision); await RetireAsync().ConfigureAwait(false); }
        }
        catch (Exception error)
        {
            await RetireAsync().ConfigureAwait(false); _active = _hudActive = _dashboardActive = _dashboardShown = false;
            if (_disposed || revision != Interlocked.Read(ref _sessionRevision)) SetStatus(new(LinuxVrStatusKind.Stopped));
            else SetError(error);
        }
        finally { Interlocked.Decrement(ref _clearing); }
    }

    public async Task ShowKeyboardAsync(string initial, bool password, bool multiline, int maxLength, long generation, long requestId = 0)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_active || generation != ContentGeneration || _clearing != 0 || !_options.DashboardEnabled) return;
        if (maxLength is < 1 or > 8192 || initial == null || initial.Length > maxLength || initial.Contains('\0') || requestId < 0) throw new ArgumentOutOfRangeException(nameof(maxLength));
        long previous;
        do
        {
            previous = Interlocked.Read(ref _keyboardRequestId);
            if (requestId > 0 && requestId < previous) return;
        } while (Interlocked.CompareExchange(ref _keyboardRequestId, requestId, previous) != previous);
        await _keyboardGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed || !_active || generation != ContentGeneration || _clearing != 0 || !_options.DashboardEnabled
                || Interlocked.Read(ref _keyboardRequestId) != requestId) return;
            await _backend.ShowKeyboardAsync(initial, password, multiline, maxLength, generation, CancellationToken.None, requestId).ConfigureAwait(false);
        }
        catch (LinuxVrException error) when (error.NativeError == -107)
        {
            if (generation == ContentGeneration && Interlocked.CompareExchange(ref _keyboardRequestId, -1, requestId) == requestId)
                Invoke(KeyboardResult, new("", generation, true, requestId));
        }
        finally { _keyboardGate.Release(); }
    }

    /// <summary>Retires only the matching owned keyboard, including a completed dialog still awaiting close.</summary>
    public async Task CancelKeyboardAsync(long generation, long requestId)
    {
        if (requestId < 0) throw new ArgumentOutOfRangeException(nameof(requestId));
        if (_disposed || generation != ContentGeneration) return;
        if (Interlocked.CompareExchange(ref _keyboardRequestId, -1, requestId) == requestId)
            Invoke(KeyboardResult, new("", generation, true, requestId));
        // Serialize with Show: cancellation must not overtake a show that has not reached the pipe yet.
        // The native identity check also permits canceling a completed A without disturbing a newer B.
        await _keyboardGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_disposed && _active && generation == ContentGeneration && _clearing == 0)
                await _backend.CancelKeyboardAsync(generation, requestId, CancellationToken.None).ConfigureAwait(false);
        }
        finally { _keyboardGate.Release(); }
    }

    private async Task PumpAsync(CancellationTokenSource run)
    {
        try
        {
            while (!run.IsCancellationRequested && !_disposed && _active)
            {
                var events = await _backend.PollAsync(CancellationToken.None).ConfigureAwait(false);
                if (run.IsCancellationRequested || _disposed || !_active) break;
                _hudActive = events.HudActive; _dashboardActive = events.DashboardActive; _dashboardShown = events.DashboardShown;
                if (events.QuitRequested) { _quit = true; Interlocked.Exchange(ref _quitUntil, Environment.TickCount64 + 15000); break; }
                foreach (var input in events.Input)
                    if (input.Generation == ContentGeneration && _clearing == 0 && _options.DashboardEnabled) Invoke(DashboardInput, input);
                foreach (var keyboard in events.Keyboard)
                    if (keyboard.Generation == ContentGeneration && _clearing == 0 && _options.DashboardEnabled && Interlocked.CompareExchange(ref _keyboardRequestId, -1, keyboard.RequestId) == keyboard.RequestId) Invoke(KeyboardResult, keyboard);
                Frame? hud, dashboard;
                lock (_gate) { hud = _hud; dashboard = _dashboard; _hud = _dashboard = null; }
                try
                {
                    if (Volatile.Read(ref _clearing) == 0)
                    {
                        if (hud != null && hud.Generation == ContentGeneration && await PublishAsync(false, hud).ConfigureAwait(false)) hud = null;
                        if (dashboard != null && dashboard.Generation == ContentGeneration && _options.DashboardEnabled && await PublishAsync(true, dashboard).ConfigureAwait(false)) dashboard = null;
                    }
                }
                finally { hud?.Dispose(); dashboard?.Dispose(); }
                await Task.Delay(20, run.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested) { }
        catch (Exception error) { if (!run.IsCancellationRequested && !_disposed) SetError(error); }
        finally
        {
            _active = _hudActive = _dashboardActive = _dashboardShown = false;
            DropQueuedFrames();
            if (!run.IsCancellationRequested)
            {
                using var stopping = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try { await _backend.StopAsync(stopping.Token).WaitAsync(stopping.Token).ConfigureAwait(false); }
                catch { _backend.Abort(); }
            }
            lock (_gate) { if (ReferenceEquals(_run, run)) _run = null; }
            run.Dispose();
            if (_quit && !_disposed) SetStatus(new(LinuxVrStatusKind.Stopped));
        }
    }

    private async Task<bool> PublishAsync(bool dashboard, Frame frame)
    {
        try
        {
            await _backend.SubmitFrameAsync(dashboard, frame.Pixels, frame.Width, frame.Height, frame.Generation, CancellationToken.None).ConfigureAwait(false);
            if (dashboard && _active && !_disposed && _clearing == 0 && _options.DashboardEnabled && frame.Generation == ContentGeneration)
                Invoke(DashboardFrameSubmitted, new(frame.Generation, frame.Width, frame.Height, frame.LayoutRevision));
        }
        catch (LinuxVrException error) when (error.NativeError == -107) { return false; }
        catch (LinuxVrException error) when (error.NativeError == -108)
        {
            lock (_gate)
            {
                if (_active && !_disposed && _clearing == 0 && frame.Generation == ContentGeneration)
                {
                    if (dashboard) { if (_dashboard == null && _options.DashboardEnabled) { _dashboard = frame; return true; } }
                    else if (_hud == null) { _hud = frame; return true; }
                }
            }
        }
        return false;
    }

    private Task RetireAsync() => Task.Run(_backend.Abort);

    public async Task StopAsync()
    {
        Interlocked.Increment(ref _sessionRevision);
        Interlocked.Increment(ref _generation);
        Interlocked.Exchange(ref _keyboardRequestId, -1);
        lock (_gate) _run?.Cancel();
        DropQueuedFrames();
        _active = _hudActive = _dashboardActive = _dashboardShown = false;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        bool acquired = false;
        try
        {
            try { await _startGate.WaitAsync(timeout.Token).ConfigureAwait(false); acquired = true; }
            catch (OperationCanceledException)
            {
                await RetireAsync().ConfigureAwait(false);
                using var finish = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await _startGate.WaitAsync(finish.Token).ConfigureAwait(false); acquired = true;
            }
            lock (_gate) _run?.Cancel();
            _active = _hudActive = _dashboardActive = _dashboardShown = false;
            using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await _backend.StopAsync(shutdown.Token).WaitAsync(shutdown.Token).ConfigureAwait(false); }
            catch { await RetireAsync().ConfigureAwait(false); }
            await RetireAsync().ConfigureAwait(false);
            var pump = _pump;
            if (pump != null) { try { await pump.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { } }
        }
        catch (OperationCanceledException) { await RetireAsync().ConfigureAwait(false); }
        finally { if (acquired) _startGate.Release(); SetStatus(new(LinuxVrStatusKind.Stopped)); }
    }

    private void SetError(Exception error)
    {
        var native = error as LinuxVrException;
        string message = native?.Message ?? $"OpenVR helper communication failed ({error.GetType().Name}).";
        SetStatus(new(native?.Kind ?? LinuxVrStatusKind.Error, message, native?.NativeError ?? 0, _backend.ClientLibraryPath));
    }
    private void SetStatus(LinuxVrStatus status) { _status = status; Invoke(StatusChanged, status); }
    private void Invoke<T>(Action<T>? handler, T value)
    {
        if (_disposed || handler == null) return;
        foreach (Action<T> subscriber in handler.GetInvocationList())
            try { subscriber(value); } catch { /* A UI callback cannot retire or resurrect the native session. */ }
    }
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await StopAsync().ConfigureAwait(false);
        await _backend.DisposeAsync().ConfigureAwait(false);
        // Do not dispose _startGate while an already queued StartAsync is still unwinding.
    }
}
