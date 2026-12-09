using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PitCrewSharp.Core.Experiments;

namespace PitCrewSharp.Services.Desktop;

public sealed record DesktopExperimentSnapshot(ExperimentWeek? Week, bool Joined, bool Share, ExperimentEvent? Progress,
    ExperimentOutcome? Outcome, bool Pending, bool Conflict, bool Rejected, bool Shared, bool Sending, bool StorageAvailable, bool ChoicesEnabled, JsonElement? Summary,
    bool Running, bool IsScore, int LapsDone, int CountA, int CountB, string? Next);

public sealed partial class LinuxDesktopHost
{
    private const string ExperimentOrdering = "strict-driven-at-seconds-v1";
    private const string ExperimentWeekKey = "ui_experiment_week", ExperimentJoinKey = "ui_experiment_joined",
        ExperimentShareKey = "ui_experiment_share", ExperimentResultsKey = "ui_linux_experiment_results_v1";
    private sealed class ExperimentResultEntry
    {
        public ExperimentResultEntry() { }
        public string Id { get; set; } = "";
        public string Week { get; set; } = "";
        public string Game { get; set; } = "";
        public ExperimentOutcome Outcome { get; set; } = new();
        public Dictionary<string, object?> Payload { get; set; } = new();
        public bool Pending { get; set; }
        public bool Conflict { get; set; }
        public bool Rejected { get; set; }
        public bool Shared { get; set; }
    }
    private readonly SemaphoreSlim _experimentSendGate = new(1, 1);
    private CoachingEngine? _experimentBoundEngine;
    private ExperimentWeek? _experimentWeek, _experimentSessionWeek;
    private List<ExperimentResultEntry> _experimentResults = [];
    private ExperimentEvent? _experimentProgress;
    private bool _experimentJoined, _experimentShare, _experimentSending;
    private bool _experimentStorageAvailable;
    private JsonElement? _experimentSummary;
    private long _experimentLoadGeneration;
    private static readonly JsonSerializerOptions ExperimentJson = new() { NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals };
    private static string ExperimentWeekId(ExperimentWeek week) => week.WeekStart.ToString("yyyy-MM-dd");

    public DesktopExperimentSnapshot ExperimentSnapshot
    {
        get
        {
            lock (_state)
            {
                var week = _experimentWeek;
                var result = week == null ? null : _experimentResults.Where(r => r.Week == ExperimentWeekId(week))
                    .OrderByDescending(r => r.Outcome.DrivenAtUtc).FirstOrDefault();
                var run = Engine.Experiment;
                var sameWeek = week != null && _experimentSessionWeek != null && ExperimentWeekId(week) == ExperimentWeekId(_experimentSessionWeek)
                    && week.Experiment.Slug == _experimentSessionWeek.Experiment.Slug;
                return new(week, _experimentJoined, _experimentShare, _experimentProgress, result?.Outcome,
                    result?.Pending ?? false, result?.Conflict ?? false, result?.Rejected ?? false, result?.Shared ?? false, _experimentSending,
                    _experimentStorageAvailable, _experimentStorageAvailable && !_deferredAnonymous, _experimentSummary,
                    sameWeek && run is { Done: false }, run?.IsScore ?? false, run?.LapsDone ?? 0, run?.CountA ?? 0, run?.CountB ?? 0, run?.Next);
            }
        }
    }
    private void InitializeExperiment(CoachingEngine engine)
    {
        if (ReferenceEquals(_experimentBoundEngine, engine)) return;
        _experimentBoundEngine = engine;
        _experimentWeek = _experimentSessionWeek = null; _experimentProgress = null; _experimentSummary = null; _experimentSending = false;
        _experimentJoined = false; _experimentShare = Store.GetCoachSetting(ExperimentShareKey) != "False";
        _experimentLoadGeneration++;
        _experimentStorageAvailable = true;
        try
        {
            _experimentResults = JsonSerializer.Deserialize<List<ExperimentResultEntry>>(Store.GetCoachSetting(ExperimentResultsKey) ?? "[]", ExperimentJson) ?? [];
            if (_experimentResults.Any(r => r == null || string.IsNullOrWhiteSpace(r.Id) || string.IsNullOrWhiteSpace(r.Week)
                || r.Outcome == null || r.Payload == null)) throw new JsonException("Invalid saved experiment results");
        }
        catch (Exception error) when (error is JsonException or NotSupportedException) { _experimentResults = []; _experimentStorageAvailable = false; Log("Experiment: " + error.Message); }
        try
        {
            if (Store.GetCoachSetting(ExperimentWeekKey) is { Length: > 0 } cached)
            {
                using var document = JsonDocument.Parse(cached);
                var week = ExperimentWeek.FromJson(document.RootElement);
                if (week is { Experiment.CanRun: true } && week.IsOn(DateTime.UtcNow)) { _experimentWeek = week; _experimentSummary = week.Summary; }
            }
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentOutOfRangeException)
        { Log("Experiment: invalid cached week: " + error.Message); }
        _experimentJoined = _experimentWeek != null && Store.GetCoachSetting(ExperimentJoinKey) == ExperimentWeekId(_experimentWeek);
        var profile = ProfileToken; var profileStore = Store;
        engine.OnExperimentEvent += (_, value) =>
        {
            lock (_state)
            {
                if (_disposed || profile.IsCancellationRequested || profile != ProfileToken || !ReferenceEquals(engine, Engine)) return;
                _experimentProgress = value;
            }
            Notify();
        };
        engine.OnExperimentDone += (_, outcome) => ExperimentCompleted(engine, profileStore, profile, outcome);
    }
    private bool ExperimentStartWithB(ExperimentWeek week)
    {
        var who = _api.Username ?? Environment.UserName;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{who}|{ExperimentWeekId(week)}|{week.Experiment.Slug}"));
        return (hash[0] & 1) != 0;
    }
    // Called immediately before CoachingEngine.OnSessionStart while the host profile lock is held.
    private void PrepareExperimentSession()
    {
        var week = _experimentWeek;
        if (!_experimentStorageAvailable || week == null || !week.IsOn(DateTime.UtcNow) || !week.Experiment.CanRun) week = null;
        _experimentSessionWeek = week; _experimentProgress = null;
        Engine.SetExperiment(week, week != null && _experimentJoined, week != null && ExperimentStartWithB(week));
    }
    public bool SetExperimentChoice(CancellationToken profile, bool joined, bool share)
    {
        lock (_state)
        {
            if (_disposed || profile.IsCancellationRequested || profile != ProfileToken || _experimentWeek == null || _experimentSending
                || !_experimentStorageAvailable || _deferredAnonymous) return false;
            var pendingBefore = _experimentResults.Select(result => (Result: result, result.Pending)).ToArray();
            if (!share) foreach (var result in _experimentResults) result.Pending = false;
            try
            {
                Store.SaveExperimentSettingsAtomically(new Dictionary<string, string>
                {
                    [ExperimentJoinKey] = joined ? ExperimentWeekId(_experimentWeek) : "",
                    [ExperimentShareKey] = share ? "True" : "False",
                    [ExperimentResultsKey] = JsonSerializer.Serialize(_experimentResults, ExperimentJson)
                });
            }
            catch (Exception error)
            {
                foreach (var (result, pending) in pendingBefore) result.Pending = pending;
                _experimentStorageAvailable = false; Engine.SetExperiment(null, false, false);
                Log("Experiment: " + error.Message); return false;
            }
            _experimentJoined = joined; _experimentShare = share;
            // Opting out cancels an active run; opting in takes effect on the next session, like Windows.
            if (!joined) Engine.SetExperiment(null, false, false);
        }
        Notify();
        return true;
    }
    private void SaveExperimentResults() => Store.SaveCoachSetting(ExperimentResultsKey, JsonSerializer.Serialize(_experimentResults, ExperimentJson));

    public async Task ReloadExperimentAsync(CancellationToken profile, string language)
    {
        PitCrewApiClient api; long request; bool canNetwork;
        lock (_state)
        {
            if (_disposed || profile.IsCancellationRequested || profile != ProfileToken) return;
            api = _api; request = ++_experimentLoadGeneration; canNetwork = !OfflineMode && !_deferredAnonymous;
        }
        JsonElement? answer = canNetwork ? await api.GetJsonAsync($"/api/experiment/current?lang={Uri.EscapeDataString(language)}") : null;
        lock (_state)
        {
            if (_disposed || profile.IsCancellationRequested || profile != ProfileToken || request != _experimentLoadGeneration || !ReferenceEquals(api, _api)) return;
            if (answer is { ValueKind: JsonValueKind.Object } body && body.TryGetProperty("week", out var raw))
            {
                ExperimentWeek? week;
                try { week = raw.ValueKind == JsonValueKind.Object ? ExperimentWeek.FromJson(raw) : null; }
                catch (Exception error) when (error is InvalidOperationException or ArgumentOutOfRangeException)
                { Log("Experiment: invalid server week: " + error.Message); return; }
                _experimentWeek = week is { Experiment.CanRun: true } && week.IsOn(DateTime.UtcNow) ? week : null;
                _experimentSummary = _experimentWeek?.Summary;
                Store.SaveCoachSetting(ExperimentWeekKey, _experimentWeek == null ? "" : raw.GetRawText());
            }
            else if (_experimentWeek != null && !_experimentWeek.IsOn(DateTime.UtcNow)) _experimentWeek = null;
            _experimentJoined = _experimentWeek != null && Store.GetCoachSetting(ExperimentJoinKey) == ExperimentWeekId(_experimentWeek);
        }
        Notify();
        await FlushExperimentAsync(profile, language);
    }
    private void ExperimentCompleted(CoachingEngine engine, LocalTelemetryStore profileStore, CancellationToken profile, ExperimentOutcome outcome)
    {
        bool canSend;
        lock (_state)
        {
            var week = _experimentSessionWeek;
            var activeProfile = !profile.IsCancellationRequested && profile == ProfileToken;
            // A revoked login can be deferred until the current recording finishes. Its store and engine are still the
            // original driver's; save locally there, but never start a network operation using its invalidated token.
            if (_disposed || !ReferenceEquals(profileStore, Store) || !ReferenceEquals(engine, Engine)
                || (!activeProfile && !_deferredAnonymous)
                || !_experimentStorageAvailable || week == null || week.Experiment.Slug != outcome.Slug || !week.IsOn(outcome.DrivenAtUtc)) return;
            canSend = activeProfile;
            var game = string.IsNullOrWhiteSpace(engine.GameName) ? "?" : engine.GameName!;
            var old = _experimentResults.FirstOrDefault(r => r.Week == ExperimentWeekId(week) && r.Game == game);
            if (old != null && old.Outcome.DrivenAtUtc >= outcome.DrivenAtUtc) return;
            var entry = new ExperimentResultEntry { Id = Guid.NewGuid().ToString("N"), Week = ExperimentWeekId(week), Game = game,
                Outcome = outcome, Pending = _experimentShare, Payload = ExperimentPayload(week, engine, outcome) };
            var previous = _experimentResults.ToList();
            _experimentResults.RemoveAll(r => r.Week == entry.Week && r.Game == entry.Game);
            _experimentResults.Add(entry);
            try { SaveExperimentResults(); }
            catch (Exception error)
            {
                _experimentResults = previous; _experimentStorageAvailable = false; Engine.SetExperiment(null, false, false);
                Log("Experiment: " + error.Message);
            }
        }
        Notify();
        if (canSend) QueueWork(() => FlushExperimentAsync(profile, Settings.Language));
    }
    private static Dictionary<string, object?> ExperimentPayload(ExperimentWeek week, CoachingEngine engine, ExperimentOutcome outcome)
    {
        static string? Clip(string? value, int length) => value == null || value.Length <= length ? value : value[..length];
        static double? Finite(float? value) => value is float number && float.IsFinite(number) ? Math.Round(number, 4) : null;
        var turn = engine.Experiment?.Turn; var primary = outcome.Primary;
        return new Dictionary<string, object?>
        {
            ["week_start"] = ExperimentWeekId(week), ["slug"] = outcome.Slug, ["game"] = Clip(engine.GameName, 60) ?? "?",
            ["car"] = Clip(engine.CarNameNow, 120), ["track"] = Clip(engine.TrackNameNow, 120),
            ["corner"] = Clip(turn == null ? null : turn.Name is { Length: > 0 } name ? $"T{turn.Number} ({name})" : $"T{turn.Number}", 80),
            ["start_variant"] = outcome.StartVariant.Length > 0 ? outcome.StartVariant : null, ["passes_a"] = outcome.PassesA, ["passes_b"] = outcome.PassesB,
            ["measure"] = primary?.Measure ?? week.Experiment.Measures.FirstOrDefault() ?? "", ["value_a"] = Finite(primary?.A), ["value_b"] = Finite(primary?.B),
            ["difference"] = Finite(primary?.Difference), ["noise"] = Finite(primary?.Noise), ["is_clear"] = primary?.Clear ?? false,
            ["score"] = Finite(outcome.Score), ["target_met"] = outcome.TargetMet,
            ["measures"] = outcome.Measures.Select(m => new Dictionary<string, object?> { ["id"] = m.Measure, ["a"] = Finite(m.A), ["b"] = Finite(m.B),
                ["diff"] = Finite(m.Difference), ["noise"] = Finite(m.Noise), ["clear"] = m.Clear }).ToArray(),
            ["driven_at"] = outcome.DrivenAtUtc.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ"),
            ["app_version"] = typeof(LinuxDesktopHost).Assembly.GetName().Version?.ToString(3)
        };
    }
    public async Task FlushExperimentAsync(CancellationToken profile, string language)
    {
        await _experimentSendGate.WaitAsync(profile);
        try
        {
            PitCrewApiClient api;
            lock (_state)
            {
                if (_disposed || profile.IsCancellationRequested || profile != ProfileToken || OfflineMode || _deferredAnonymous || !_api.IsLoggedIn || !_experimentShare
                    || !_experimentStorageAvailable || !_experimentResults.Any(r => r.Pending && !r.Conflict && !r.Rejected)) return;
                api = _api; _experimentSending = true;
            }
            Notify();
            // Check immediately before sending. The distinct route also fails closed if a failover reaches an older server.
            var capability = await api.GetJsonAsync($"/api/experiment/current?lang={Uri.EscapeDataString(language)}");
            lock (_state)
                if (_disposed || profile.IsCancellationRequested || profile != ProfileToken || !ReferenceEquals(api, _api)
                    || !_experimentShare || _deferredAnonymous || capability is not { ValueKind: JsonValueKind.Object } root
                    || !root.TryGetProperty("result_ordering", out var value) || value.ValueKind != JsonValueKind.String
                    || value.GetString() != ExperimentOrdering) return;
            while (true)
            {
                ExperimentResultEntry? entry; Task<(bool Ok, JsonElement? Body)> pending;
                lock (_state)
                {
                    if (_disposed || profile.IsCancellationRequested || profile != ProfileToken || !ReferenceEquals(api, _api)
                        || !_experimentShare || !_experimentStorageAvailable || _deferredAnonymous) return;
                    entry = _experimentResults.FirstOrDefault(r => r.Pending && !r.Conflict && !r.Rejected);
                    if (entry == null) return;
                    // Start while the captured API still belongs to this profile; later answers are checked again below.
                    pending = api.PostJsonAsync("/api/experiment/result-ordered", entry.Payload);
                }
                var (ok, body) = await pending;
                lock (_state)
                {
                    if (_disposed || profile.IsCancellationRequested || profile != ProfileToken || !ReferenceEquals(api, _api)) return;
                    var current = _experimentResults.FirstOrDefault(r => r.Id == entry.Id);
                    if (current == null) continue; // A newer result owns this week/game now.
                    var wasPending = current.Pending; var wasConflict = current.Conflict; var wasRejected = current.Rejected;
                    var wasShared = current.Shared; var oldSummary = _experimentSummary;
                    try
                    {
                        if (ok && body is { ValueKind: JsonValueKind.Object } response && response.TryGetProperty("accepted", out var accepted)
                            && accepted.ValueKind == JsonValueKind.True)
                        {
                            current.Pending = false; current.Conflict = current.Rejected = false; current.Shared = true;
                            if (response.TryGetProperty("summary", out var summary) && summary.ValueKind == JsonValueKind.Object
                                && _experimentWeek != null && current.Week == ExperimentWeekId(_experimentWeek)) _experimentSummary = summary.Clone();
                            SaveExperimentResults();
                        }
                        else if (body is { ValueKind: JsonValueKind.Object } refused && refused.TryGetProperty("reason", out var reason)
                                 && reason.ValueKind == JsonValueKind.String && reason.GetString() is "older" or "same_time")
                        { current.Conflict = true; SaveExperimentResults(); }
                        else if (body is { ValueKind: JsonValueKind.Object } failure && failure.TryGetProperty("error", out var error)
                                 && error.ValueKind == JsonValueKind.String && error.GetString() is "the week is closed" or "not this week's experiment"
                                     or "not driven in the week of the experiment" or "not enough passes" or "difference is required" or "score is required")
                        { current.Rejected = true; SaveExperimentResults(); }
                        else return; // Unknown, unsupported or transient failure: retain it for retry.
                    }
                    catch (Exception error)
                    {
                        current.Pending = wasPending; current.Conflict = wasConflict; current.Rejected = wasRejected; current.Shared = wasShared;
                        _experimentSummary = oldSummary; _experimentStorageAvailable = false; Log("Experiment: " + error.Message); return;
                    }
                }
                Notify();
            }
        }
        finally
        {
            lock (_state) { if (!profile.IsCancellationRequested && profile == ProfileToken) _experimentSending = false; }
            _experimentSendGate.Release(); Notify();
        }
    }
}
