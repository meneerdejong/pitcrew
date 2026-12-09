namespace PitCrewSharp.Services.Desktop;

/// <summary>Rename may be visible, but durability was not confirmed. Do not blindly delete the final entry.</summary>
internal sealed class PublicationUncertainException(Exception? inner = null)
    : IOException("The handoff may already be visible; independently inspect and reverify it", inner);

/// <summary>A failed staging operation could not be safely cleaned; the generated pending id may remain.</summary>
internal sealed class StagingCleanupException(string pending, Exception? original, Exception cleanup)
    : IOException("Staging may remain under " + pending, original == null ? cleanup : new AggregateException(original, cleanup))
{
    public string Pending { get; } = pending;
}

/// <summary>
/// Unconnected signed-handoff composition. Caller supplies an independently secured root and
/// current trust/time/version; this neither bootstraps trust nor authorizes installation. Each
/// instance owns its own root descriptor. A later consumer must authenticate exact stable bytes
/// again under its own cross-process install lock and rollback policy.
/// </summary>
internal sealed class PreparedHandoff : IDisposable
{
    private readonly object _state = new();
    private readonly NativeStore.Root _root;
    private readonly NativeStore.Directory _stage;
    private readonly LinuxSignedChannelOffer _offer;
    private readonly string _pending, _ready;
    private bool _attempted, _disposed, _busy;

    private PreparedHandoff(NativeStore.Root root, NativeStore.Directory stage, LinuxSignedChannelOffer offer, string pending, string ready)
        => (_root, _stage, _offer, _pending, _ready) = (root, stage, offer, pending, ready);

    public string Pending => _pending;
    public string Ready => _ready;

    /// <summary>
    /// Stages and authenticates the original receipt and exact package on a worker. The caller must
    /// keep the supplied root and source valid until staging has finished; the returned handoff owns
    /// a separate root descriptor. Callbacks must be thread-safe. Syscalls may block and streams must
    /// honor cancellation; cancellation cannot interrupt every filesystem operation. There is no
    /// built-in deadline: caller must enforce a deadline and an appropriate idle-read policy.
    /// </summary>
    public static Task<PreparedHandoff> StageAsync(NativeStore.Root root, LinuxSignedChannelOffer offer, Stream source,
        Func<IReadOnlyDictionary<string, byte[]>> trustedKeys, Func<DateTimeOffset> clock,
        Func<Version> installedVersion, CancellationToken token, Action<string>? stageCreatedForTest = null,
        Action<string>? afterMkdirForTest = null, Action<string>? stagedForTest = null)
    {
        ArgumentNullException.ThrowIfNull(root); ArgumentNullException.ThrowIfNull(offer);
        ArgumentNullException.ThrowIfNull(source); ArgumentNullException.ThrowIfNull(trustedKeys);
        ArgumentNullException.ThrowIfNull(clock); ArgumentNullException.ThrowIfNull(installedVersion);
        return Task.Run(async () =>
        {
            token.ThrowIfCancellationRequested();
            if (offer.Revalidate(trustedKeys(), clock(), installedVersion()) == null)
                throw new InvalidDataException("Trust, version or expiry prevents staging");
            token.ThrowIfCancellationRequested();
            var owned = root.Duplicate();
            try
            {
                var pending = "pending-" + Guid.NewGuid().ToString("N");
                var ready = "ready-" + Guid.NewGuid().ToString("N");
                var stage = owned.CreateStage(pending, afterMkdirForTest);
                try
                {
                    stageCreatedForTest?.Invoke(pending);
                    var receipt = LinuxSignedUpdateReceipt.Export(offer);
                    using (var file = stage.CreateFile("receipt.bin")) { await file.WriteAsync(receipt, token).ConfigureAwait(false); NativeStore.Root.SyncFileChecked(file); }
                    using (var file = stage.CreateFile("package.bin"))
                    {
                        var buffer = new byte[81920]; long total = 0;
                        while (true)
                        {
                            int read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, offer.Release.Size + 1 - total)), token).ConfigureAwait(false);
                            token.ThrowIfCancellationRequested();
                            if (read == 0) break;
                            total += read;
                            if (total > offer.Release.Size) throw new InvalidDataException("Package exceeds signed size");
                            await file.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                        }
                        if (total != offer.Release.Size) throw new InvalidDataException("Package is incomplete");
                        NativeStore.Root.SyncFileChecked(file);
                    }
                    stagedForTest?.Invoke(pending);
                    stage.CheckOnlyPair();
                    using (var r = stage.OpenFile("receipt.bin"))
                    using (var p = stage.OpenFile("package.bin"))
                    {
                        // Bind the exact re-opened envelope to the same offer revalidated under guard.
                        // Export is bounded by the signed-channel envelope limit.
                        var stored = new byte[receipt.Length + 1]; int count = 0;
                        while (count < stored.Length)
                        {
                            int read = await r.ReadAsync(stored.AsMemory(count), token).ConfigureAwait(false);
                            if (read == 0) break;
                            count += read;
                        }
                        if (count != receipt.Length || !stored.AsSpan(0, count).SequenceEqual(receipt))
                            throw new InvalidDataException("Staged receipt differs from the original offer");
                        r.Position = 0;
                        var verified = await LinuxSignedUpdateReceipt.AuthenticateAsync(r, p, trustedKeys, clock, installedVersion, token).ConfigureAwait(false);
                        if (verified == null || verified.Release.Version != offer.Release.Version || verified.Release.Sha256 != offer.Release.Sha256)
                            throw new InvalidDataException("Staged receipt or package is not authenticated");
                    }
                    token.ThrowIfCancellationRequested();
                    stage.Sync(); owned.Sync();
                    token.ThrowIfCancellationRequested();
                    return new PreparedHandoff(owned, stage, offer, pending, ready);
                }
                catch (Exception original)
                {
                    stage.Dispose();
                    try { owned.Discard(pending); }
                    catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
                    { throw new StagingCleanupException(pending, original, cleanup); }
                    throw;
                }
            }
            catch { owned.Dispose(); throw; }
        }, CancellationToken.None);
    }

    /// <summary>
    /// Both guards must execute their callback synchronously at most once on the calling worker
    /// thread. The outer publication guard serializes close intent through parent fsync; the inner
    /// profile guard serializes trust, version and original profile generation through rename.
    /// Returning false without invoking refuses publication. Late, repeated and cross-thread
    /// callbacks are rejected. Guards, callbacks and suppliers must not swallow failures, and must
    /// cooperate with every state mutation they claim to guard. This method runs on a worker; waiting
    /// for a synchronous guard or filesystem syscall may not be cancellable. After rename is attempted
    /// any error, including cancellation, is uncertain and the final is never blindly removed.
    /// </summary>
    public async Task<string> PublishAsync(Func<Func<bool>, bool> publicationGuard, Func<Action, bool> profileGuard,
        Func<IReadOnlyDictionary<string, byte[]>> trustedKeys, Func<DateTimeOffset> clock,
        Func<Version> installedVersion, CancellationToken token, Action<string>? phase = null)
    {
        ArgumentNullException.ThrowIfNull(publicationGuard); ArgumentNullException.ThrowIfNull(profileGuard);
        ArgumentNullException.ThrowIfNull(trustedKeys); ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(installedVersion);
        BeginOperation();
        try
        {
            return await Task.Run(() =>
            {
                int thread = Environment.CurrentManagedThreadId, active = 1, called = 0;
                Exception? callbackError = null;
                try
                {
                    bool accepted = publicationGuard(() =>
                    {
                        if (Environment.CurrentManagedThreadId != thread || Volatile.Read(ref active) == 0 || Interlocked.Exchange(ref called, 1) != 0)
                        {
                            var violation = new InvalidOperationException("Publication callback must be synchronous and invoked once");
                            Interlocked.CompareExchange(ref callbackError, violation, null);
                            throw violation;
                        }
                        try { return PublishUnderGate(profileGuard, trustedKeys, clock, installedVersion, token, phase); }
                        catch (Exception error) { Interlocked.CompareExchange(ref callbackError, error, null); throw; }
                    });
                    var observedError = Volatile.Read(ref callbackError);
                    if (observedError != null) throw observedError;
                    if (called == 0 && !accepted) throw new OperationCanceledException("Publication guard refused publication");
                    if (called != 1 || !accepted) throw new InvalidOperationException("Publication guard outcome was inconsistent");
                    return _ready;
                }
                catch (Exception error) when (_attempted && error is not PublicationUncertainException)
                { throw new PublicationUncertainException(error); }
                finally { Volatile.Write(ref active, 0); }
            }, CancellationToken.None).ConfigureAwait(false);
        }
        finally { EndOperation(); }
    }

    private bool PublishUnderGate(Func<Action, bool> profileGuard, Func<IReadOnlyDictionary<string, byte[]>> trustedKeys,
        Func<DateTimeOffset> clock, Func<Version> installedVersion, CancellationToken token, Action<string>? phase)
    {
        int thread = Environment.CurrentManagedThreadId, active = 1, called = 0;
        bool moved = false; Exception? callbackError = null;
        try
        {
            _stage.CheckOnlyPair(); token.ThrowIfCancellationRequested();
            bool accepted = profileGuard(() =>
            {
                if (Environment.CurrentManagedThreadId != thread || Volatile.Read(ref active) == 0 || Interlocked.Exchange(ref called, 1) != 0)
                {
                    var violation = new InvalidOperationException("Profile callback must be synchronous and invoked once");
                    Interlocked.CompareExchange(ref callbackError, violation, null);
                    throw violation;
                }
                try
                {
                    token.ThrowIfCancellationRequested();
                    if (_offer.Revalidate(trustedKeys(), clock(), installedVersion()) == null)
                        throw new InvalidDataException("Trust, version or expiry changed");
                    phase?.Invoke("before-rename");
                    token.ThrowIfCancellationRequested();
                    _attempted = true;
                    _root.RenameNoReplace(_pending, _ready, _stage);
                    moved = true;
                }
                catch (Exception error) { Interlocked.CompareExchange(ref callbackError, error, null); throw; }
            });
            var observedError = Volatile.Read(ref callbackError);
            if (observedError != null) throw observedError;
            if (called == 0 && !accepted) throw new OperationCanceledException("Profile guard refused publication");
            if (!accepted || called != 1 || !moved) throw new InvalidOperationException("Profile guard outcome was inconsistent");
            _root.CheckReadyMatches(_ready, _stage);
            phase?.Invoke("after-rename");
            _root.Sync();
            token.ThrowIfCancellationRequested();
            return true;
        }
        finally { Volatile.Write(ref active, 0); }
    }

    private void BeginOperation()
    {
        lock (_state)
        {
            if (_disposed || _attempted || _busy) throw new InvalidOperationException("Handoff is disposed, attempted or busy");
            _busy = true;
        }
    }
    private void EndOperation() { lock (_state) _busy = false; }

    /// <summary>Dispose only when no publication or discard is in progress; never performs cleanup.</summary>
    public void Dispose()
    {
        lock (_state)
        {
            if (_disposed) return;
            if (_busy) throw new InvalidOperationException("Handoff is busy");
            _disposed = true;
        }
        _stage.Dispose(); _root.Dispose();
    }

    /// <summary>Explicit conservative cleanup; may block and is forbidden during publication.</summary>
    public void DiscardPending()
    {
        BeginOperation();
        try
        {
            try { _root.Discard(_pending); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            { throw new StagingCleanupException(_pending, null, cleanup); }
            lock (_state) _disposed = true;
            _stage.Dispose(); _root.Dispose();
        }
        finally { EndOperation(); }
    }
}
