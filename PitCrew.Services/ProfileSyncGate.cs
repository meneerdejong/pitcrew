namespace PitCrewSharp.Services;

/// <summary>One sync at a time, with a cancellation boundary whenever its profile changes.</summary>
public sealed class ProfileSyncGate
{
    private readonly object _lock = new();
    private CancellationTokenSource _profile = new();
    private bool _running;

    public CancellationToken ProfileToken { get { lock (_lock) return _profile.Token; } }

    public Lease? TryBegin()
    {
        lock (_lock)
        {
            if (_running) return null;
            _running = true;
            return new Lease(this, _profile.Token);
        }
    }

    public void ChangeProfile()
    {
        lock (_lock)
        {
            _profile.Cancel();
            _profile.Dispose();
            _profile = new CancellationTokenSource();
        }
    }

    public sealed class Lease : IDisposable
    {
        private ProfileSyncGate? _owner;
        public CancellationToken Token { get; }
        internal Lease(ProfileSyncGate owner, CancellationToken token) { _owner = owner; Token = token; }
        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            if (owner != null) lock (owner._lock) owner._running = false;
        }
    }
}
