namespace PitCrewSharp.LinuxApp;

/// <summary>
/// Serializes the final update move with window shutdown, without blocking the UI on an in-flight
/// filesystem operation. A close attempt invalidates old tickets even if an edit flush later fails.
/// Publication takes this gate before the host's profile lock; shutdown never takes the host lock here.
/// The guarded callback must be synchronous and must not await the UI thread.
/// </summary>
internal sealed class LinuxUpdatePublicationGate
{
    private readonly object _state = new();
    private readonly SemaphoreSlim _publication = new(1, 1);
    private long _generation;
    private bool _closing;

    public bool TryBegin(out long ticket)
    {
        lock (_state) { ticket = _generation; return !_closing; }
    }
    public bool IsCurrent(long ticket)
    {
        lock (_state) return !_closing && ticket == _generation;
    }
    public bool TryPublish(long ticket, Func<bool> publish, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(publish);
        _publication.Wait(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_state) if (_closing || ticket != _generation) return false;
            cancellationToken.ThrowIfCancellationRequested();
            return publish();
        }
        finally { _publication.Release(); }
    }
    public async Task BeginCloseAsync()
    {
        // Publish the close intent immediately, before asynchronously waiting for an earlier move.
        lock (_state) { _closing = true; _generation++; }
        await _publication.WaitAsync().ConfigureAwait(false);
        _publication.Release();
    }
    public void ResumeAfterFailedClose()
    {
        lock (_state) _closing = false; // Do not restore old tickets.
    }
}

/// <summary>Owned on the UI thread; cancellation callbacks finish before the linked source is disposed.</summary>
internal sealed class LinuxUpdateCancellationScope : IAsyncDisposable
{
    private readonly CancellationTokenSource _source;
    private Task _cancelCompletion = Task.CompletedTask;
    private bool _cancelRequested;

    public LinuxUpdateCancellationScope(CancellationToken profile, CancellationToken lifetime) =>
        _source = CancellationTokenSource.CreateLinkedTokenSource(profile, lifetime);
    public CancellationToken Token => _source.Token;
    public void Cancel()
    {
        if (_cancelRequested) return;
        _cancelRequested = true;
        _cancelCompletion = _source.CancelAsync();
    }
    public async ValueTask DisposeAsync()
    {
        try { await _cancelCompletion.ConfigureAwait(false); }
        finally { _source.Dispose(); }
    }
}
