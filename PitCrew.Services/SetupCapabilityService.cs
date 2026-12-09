using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PitCrewSharp.Core.Setup;

namespace PitCrewSharp.Services;

public enum SetupCapabilityWrite { Shared, Pending, Failed }

public sealed record SetupCapabilityRow(SetupParam Parameter, Axle Axle, SetupCapabilityState State,
    SetupCapabilityState OwnState, SetupCapabilitySource Source, int AdjustableVotes, int FixedVotes, bool Pending);

internal sealed record SetupCapabilityEdit(SetupParam Parameter, Axle Axle, SetupCapabilityState State)
{
    [JsonIgnore] public bool Rejected { get; set; }
}
internal sealed record SetupCapabilityVote(string Parameter, string Axle, int Adjustable, int Fixed, string? Mine);
internal sealed record SetupCapabilityResponse(SetupCapabilityVote[] Options, bool Rejected = false);

/// <summary>Account-scoped cache and outbox for what players report about a car's garage menu.</summary>
public sealed class SetupCapabilityService
{
    private sealed record Account(string BaseUrl, int User);
    private sealed record Auth(Account Account, string Token);
    private sealed record CarData(SetupCapabilityCar Car, List<SetupCapabilityVote> Votes, List<SetupCapabilityEdit> Pending);

    private readonly PitCrewApiClient _api;
    private readonly string _directory;
    private readonly object _lock = new();
    private readonly SemaphoreSlim _sync = new(1);
    private readonly Timer _retry;
    private readonly Dictionary<Account, List<CarData>> _accounts = new();
    private readonly HashSet<Account> _removed = new();
    private readonly Dictionary<SetupCapabilityCar, DateTime> _checkedAt = new();
    private Account? _activeAccount;
    private int _revision;

    public SetupCapabilityService(PitCrewApiClient api, string? directory = null)
    {
        _api = api;
        _directory = directory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PitCrew", "SetupCapabilities");
        _retry = new Timer(_ => RetryPending(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    public bool IsSignedIn => CurrentAuth() != null;
    public int Revision => Volatile.Read(ref _revision);

    private Auth? CurrentAuth() => _api.CapabilityAuth is { } auth ? new(new(auth.BaseUrl, auth.User), auth.Token) : null;
    internal void Stop() => _retry.Dispose();

    private void RetryPending()
    {
        if (CurrentAuth() is not { } auth || _sync.CurrentCount == 0) return;
        SetupCapabilityCar? car;
        lock (_lock)
            car = _removed.Contains(auth.Account) ? null
                : Load(auth.Account).Find(entry => entry.Pending.Count > 0)?.Car;
        if (car is { } pending) _ = RefreshAsync(pending);
    }

    internal void Forget(string baseUrl, int user)
    {
        var account = new Account(baseUrl, user);
        lock (_lock)
        {
            _removed.Add(account);
            _accounts.Remove(account);
            var path = FileFor(account);
            try { File.Delete(path); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            try { File.Delete(path + ".tmp"); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            Interlocked.Increment(ref _revision);
        }
    }

    private string FileFor(Account account)
    {
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(account.BaseUrl + "|" + account.User)));
        return Path.Combine(_directory, id + ".json");
    }

    private List<CarData> Load(Account account)
    {
        if (_accounts.TryGetValue(account, out var data)) return data;
        var path = FileFor(account);
        try
        {
            if (File.Exists(path))
                data = JsonSerializer.Deserialize<List<CarData>>(File.ReadAllText(path));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        return _accounts[account] = data ?? new();
    }

    private bool Save(Account account)
    {
        try
        {
            Directory.CreateDirectory(_directory);
            var path = FileFor(account);
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(_accounts[account]));
            File.Move(temporary, path, overwrite: true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    private CarData? Find(Account account, SetupCapabilityCar car) => Load(account).Find(entry => entry.Car.Matches(car));

    private CarData FindOrAdd(Account account, SetupCapabilityCar car)
    {
        if (Find(account, car) is { } found) return found;
        var data = new CarData(car, new(), new());
        Load(account).Add(data);
        return data;
    }

    public void Touch(SetupCapabilityCar car)
    {
        var account = CurrentAuth()?.Account;
        lock (_lock)
        {
            if (account != _activeAccount)
            {
                _activeAccount = account;
                _checkedAt.Clear();
                Interlocked.Increment(ref _revision);
            }
            if (account == null || _removed.Contains(account)
                || _checkedAt.TryGetValue(car, out var last) && DateTime.UtcNow - last < TimeSpan.FromMinutes(1))
                return;
            _checkedAt[car] = DateTime.UtcNow;
        }
        _ = RefreshAsync(car);
    }

    public async Task<bool> RefreshAsync(SetupCapabilityCar car, CancellationToken ct = default)
    {
        if (CurrentAuth() is not { } auth) return false;
        try { await _sync.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return false; }
        try
        {
            if (auth != CurrentAuth()) return false;
            (SetupCapabilityCar Car, SetupCapabilityEdit Edit)[] pending;
            lock (_lock)
            {
                if (_removed.Contains(auth.Account)) return false;
                pending = Load(auth.Account).SelectMany(entry => entry.Pending.Select(edit => (entry.Car, edit))).Take(24).ToArray();
            }

            foreach (var (target, edit) in pending)
            {
                if (auth != CurrentAuth()) return false;
                var response = await _api.SetupCapabilitiesAsync(auth.Account.BaseUrl, auth.Token, target, edit, ct).ConfigureAwait(false);
                if (response?.Options == null) return false;
                lock (_lock)
                {
                    if (_removed.Contains(auth.Account)) return false;
                    var data = FindOrAdd(auth.Account, target);
                    data.Pending.RemoveAll(item => ReferenceEquals(item, edit));
                    edit.Rejected = response.Rejected;
                    if (!response.Rejected) UpdateVotes(data, response.Options);
                    Save(auth.Account);
                    Interlocked.Increment(ref _revision);
                }
            }

            if (auth != CurrentAuth()) return false;
            var current = await _api.SetupCapabilitiesAsync(auth.Account.BaseUrl, auth.Token, car, null, ct).ConfigureAwait(false);
            if (current?.Options == null || current.Rejected) return false;
            lock (_lock)
            {
                if (_removed.Contains(auth.Account)) return false;
                var data = FindOrAdd(auth.Account, car);
                if (!data.Votes.SequenceEqual(current.Options))
                {
                    UpdateVotes(data, current.Options);
                    Save(auth.Account);
                    Interlocked.Increment(ref _revision);
                }
            }
            return auth == CurrentAuth();
        }
        finally { _sync.Release(); }
    }

    private static void UpdateVotes(CarData data, SetupCapabilityVote[] options)
    {
        data.Votes.Clear();
        data.Votes.AddRange(options);
    }

    public async Task<SetupCapabilityWrite> SetAsync(SetupCapabilityCar car, SetupParam parameter, Axle axle,
        SetupCapabilityState state, CancellationToken ct = default)
    {
        if (CurrentAuth() is not { } auth || ct.IsCancellationRequested
            || SetupCapabilityCar.From(car.Game, car.Car, car.CarClass) is not { } normalized || !Enum.IsDefined(parameter)
            || !SetupCapabilities.Axles(parameter).Contains(axle) || !Enum.IsDefined(state)) return SetupCapabilityWrite.Failed;
        car = normalized;
        var edit = new SetupCapabilityEdit(parameter, axle, state);
        lock (_lock)
        {
            if (auth != CurrentAuth() || _removed.Contains(auth.Account)) return SetupCapabilityWrite.Failed;
            var pending = FindOrAdd(auth.Account, car).Pending;
            var previous = pending.Find(p => p.Parameter == parameter && p.Axle == axle);
            if (previous != null) pending.Remove(previous);
            pending.Add(edit);
            if (!Save(auth.Account))
            {
                pending.Remove(edit);
                if (previous != null) pending.Add(previous);
                return SetupCapabilityWrite.Failed;
            }
            Interlocked.Increment(ref _revision);
        }
        await RefreshAsync(car, ct).ConfigureAwait(false);
        if (auth != CurrentAuth()) return SetupCapabilityWrite.Pending;
        lock (_lock)
            return edit.Rejected || _removed.Contains(auth.Account) ? SetupCapabilityWrite.Failed
                : Find(auth.Account, car)?.Pending.Any(p => p.Parameter == parameter && p.Axle == axle) == true
                ? SetupCapabilityWrite.Pending : SetupCapabilityWrite.Shared;
    }

    private static SetupCapabilityState ParseState(string? state) => state switch
    {
        "adjustable" => SetupCapabilityState.Adjustable,
        "fixed" => SetupCapabilityState.Fixed,
        _ => SetupCapabilityState.Unknown,
    };

    private (SetupCapabilityVote[] Votes, SetupCapabilityEdit[] Pending) Snapshot(SetupCapabilityCar car)
    {
        if (CurrentAuth() is not { } auth) return (Array.Empty<SetupCapabilityVote>(), Array.Empty<SetupCapabilityEdit>());
        lock (_lock)
            return !_removed.Contains(auth.Account) && Find(auth.Account, car) is { } data
                ? (data.Votes.ToArray(), data.Pending.ToArray())
                : (Array.Empty<SetupCapabilityVote>(), Array.Empty<SetupCapabilityEdit>());
    }

    private static SetupCapabilityState Opinion(SetupCapabilityVote vote, SetupCapabilityEdit? pending)
    {
        var mine = ParseState(vote.Mine);
        int yes = vote.Adjustable - (mine == SetupCapabilityState.Adjustable ? 1 : 0);
        int no = vote.Fixed - (mine == SetupCapabilityState.Fixed ? 1 : 0);
        // A pending withdrawal must also remove the old vote from the effective opinion.
        if (pending == null && mine != SetupCapabilityState.Unknown) return SetupCapabilityState.Unknown;
        return yes == no ? SetupCapabilityState.Unknown : yes > no ? SetupCapabilityState.Adjustable : SetupCapabilityState.Fixed;
    }

    public void Apply(CarSetupProfile profile, SetupCapabilityCar car, bool own)
    {
        var (votes, pending) = Snapshot(car);
        var settings = new Dictionary<(SetupParam, Axle), SetupCapabilityState>();
        foreach (var vote in votes)
        {
            if (!Enum.TryParse<SetupParam>(vote.Parameter, out var param) || !Enum.IsDefined(param)
                || !Enum.TryParse<Axle>(vote.Axle, out var axle) || !SetupCapabilities.Axles(param).Contains(axle))
                continue;
            if (!own && SetupCapabilities.Evidence(profile, param, axle).Source == SetupCapabilitySource.Game) continue;
            var edit = pending.FirstOrDefault(p => p.Parameter == param && p.Axle == axle);
            settings[(param, axle)] = own ? edit?.State ?? ParseState(vote.Mine) : Opinion(vote, edit);
        }
        if (own)
            foreach (var edit in pending) settings[(edit.Parameter, edit.Axle)] = edit.State;
        SetupCapabilities.Apply(profile, own ? SetupCapabilitySource.Own : SetupCapabilitySource.Community, settings);
    }

    public IReadOnlyList<SetupCapabilityRow> GetRows(SetupCapabilityCar car, CarSetupProfile? profile = null)
    {
        var baseline = SetupCatalog.For(car.Game, car.Car, car.CarClass);
        if (profile == null || SetupCapabilityCar.From(profile.Game, profile.Car, profile.CarClass) is not { } current || !car.Matches(current))
        {
            profile = SetupCatalog.For(car.Game, car.Car, car.CarClass);
            SetupCapabilities.Apply(profile, SetupCapabilitySource.Research, SetupCapabilitySeed.For(car));
        }
        var (votes, pending) = Snapshot(car);
        var rows = new List<SetupCapabilityRow>();
        foreach (var param in Enum.GetValues<SetupParam>())
        foreach (var axle in SetupCapabilities.Axles(param))
        {
            var vote = votes.FirstOrDefault(v => v.Parameter == param.ToString() && v.Axle == axle.ToString());
            var edit = pending.FirstOrDefault(p => p.Parameter == param && p.Axle == axle);
            var mine = edit?.State ?? ParseState(vote?.Mine);
            var evidence = SetupCapabilities.Evidence(profile, param, axle);
            if (evidence.Source == SetupCapabilitySource.Own && mine == SetupCapabilityState.Unknown)
                evidence = default;
            if (evidence.Source == SetupCapabilitySource.Unknown && profile.Limits.GetValueOrDefault((param, axle),
                    profile.Limits.GetValueOrDefault((param, Axle.Both))) == SetupLimit.Fixed)
                evidence = new(SetupCapabilityState.Fixed, SetupCapabilitySource.Game);
            if (evidence.Source == SetupCapabilitySource.Unknown && profile.SourceKey == "ui.carlo.src.setup_file" && profile.Has(param))
                evidence = new(SetupCapabilityState.Adjustable, SetupCapabilitySource.Game);
            if (evidence.Source is SetupCapabilitySource.Unknown or SetupCapabilitySource.Community)
            {
                var opinion = vote == null ? SetupCapabilityState.Unknown : Opinion(vote, edit);
                evidence = opinion != SetupCapabilityState.Unknown ? new(opinion, SetupCapabilitySource.Community)
                    : vote is { Adjustable: > 0, Fixed: > 0 } && vote.Adjustable == vote.Fixed
                        ? new(SetupCapabilityState.Unknown, SetupCapabilitySource.Disputed) : default;
            }
            if (evidence.Source == SetupCapabilitySource.Unknown && baseline.Has(param))
                evidence = new(SetupCapabilityState.Adjustable, SetupCapabilitySource.Class);
            if (mine != SetupCapabilityState.Unknown) evidence = new(mine, SetupCapabilitySource.Own);
            rows.Add(new(param, axle, evidence.State, mine, evidence.Source, vote?.Adjustable ?? 0, vote?.Fixed ?? 0, edit != null));
        }
        // What is known first (from the game, the garage, other drivers or the player), then the long tail of settings
        // nobody has said anything about: about seventy rows for every car, most of them empty for any one car.
        return rows.OrderBy(r => r.Source == SetupCapabilitySource.Unknown && r.OwnState == SetupCapabilityState.Unknown ? 1 : 0).ToList();
    }
}
