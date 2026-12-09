namespace PitCrewSharp.LinuxApp.PaintBooth;

/// <summary>Coalesces visibility changes and gives a transient script failure a bounded retry.</summary>
internal sealed class PaintBoothVisibilitySync : IDisposable
{
    private const int MaximumAttempts = 3;
    private readonly object _gate = new();
    private readonly Func<long, Task<bool>> _apply;
    private readonly TimeSpan _attemptTimeout, _retryDelay;
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationToken _stopToken;
    private long _revision;
    private int _outstanding;
    private bool _running, _disposed, _waitingForCapacity;

    internal PaintBoothVisibilitySync(Func<long, Task<bool>> apply, TimeSpan attemptTimeout, TimeSpan retryDelay)
    {
        _apply = apply;
        _attemptTimeout = attemptTimeout;
        _retryDelay = retryDelay;
        _stopToken = _stop.Token;
    }

    internal void Request()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _revision++;
            if (_running) return;
            if (_waitingForCapacity && _outstanding >= MaximumAttempts) return;
            _waitingForCapacity = false;
            _running = true;
        }
        _ = RunAsync();
    }

    private async Task RunAsync()
    {
        long handledRevision = 0;
        try
        {
            while (true)
            {
                long revision;
                lock (_gate) { if (_disposed) return; revision = _revision; }
                handledRevision = revision;
                for (var attempt = 0; attempt < MaximumAttempts; attempt++)
                {
                    lock (_gate) { if (_disposed) return; if (_revision != revision) break; }
                    bool applied = false;
                    var operation = StartAttempt(revision);
                    if (operation == null) return; // All native calls are still pending; wait for a real completion.
                    try { applied = await operation.WaitAsync(_attemptTimeout, _stopToken); }
                    catch (OperationCanceledException) when (_stopToken.IsCancellationRequested) { return; }
                    catch (Exception) { /* Adapter not ready, navigation in progress, or timed out. */ }
                    lock (_gate)
                    {
                        if (_disposed) return;
                        if (_revision != revision) break;
                        if (applied) return;
                    }
                    if (attempt + 1 < MaximumAttempts) await Task.Delay(_retryDelay, _stopToken);
                }
                lock (_gate) { if (_disposed || _revision == revision) return; }
            }
        }
        catch (OperationCanceledException) when (_stopToken.IsCancellationRequested) { }
        finally
        {
            bool restart;
            lock (_gate)
            {
                _running = false;
                restart = !_disposed && (_waitingForCapacity ? _outstanding < MaximumAttempts : _revision != handledRevision);
                if (restart) { _waitingForCapacity = false; _running = true; }
            }
            if (restart) _ = RunAsync();
        }
    }

    private Task<bool>? StartAttempt(long revision)
    {
        Task<bool> operation;
        lock (_gate)
        {
            if (_disposed || revision != _revision) return null;
            if (_outstanding >= MaximumAttempts) { _waitingForCapacity = true; return null; }
            _outstanding++;
            // Dispose and starting the native request are serialized: once Dispose returns, no
            // new call can begin. InvokeScript itself returns a task without waiting for WebKit.
            try { operation = _apply(revision) ?? Task.FromResult(false); }
            catch (Exception error) { operation = Task.FromException<bool>(error); }
        }
        _ = ObserveCompletionAsync(operation);
        return operation;
    }

    // A timeout does not cancel WebKit. Count the original call until it really completes and
    // observe late exceptions; resume only the newest request when a slot actually becomes free.
    private async Task ObserveCompletionAsync(Task<bool> operation)
    {
        try { await operation; }
        catch (Exception) { }
        bool restart;
        lock (_gate)
        {
            _outstanding--;
            restart = !_disposed && _waitingForCapacity && !_running && _outstanding < MaximumAttempts;
            if (restart) { _waitingForCapacity = false; _running = true; }
        }
        if (restart) _ = RunAsync();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _stop.Cancel();
        _stop.Dispose();
    }
}
