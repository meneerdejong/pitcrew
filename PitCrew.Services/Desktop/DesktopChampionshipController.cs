using System.Text.Json;
using System.Globalization;
using PitCrewSharp.Core.Championship;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services.Desktop;

public sealed record DesktopChampionshipSnapshot(SeasonState? Season, CareerState? Career, bool Active, int AiLapsSaved);

/// <summary>The existing championship/career engine and AI lap ledger, bound to one local profile.</summary>
public sealed class DesktopChampionshipController
{
    private readonly object _gate = new();
    private readonly LocalTelemetryStore _store;
    private readonly string _directory;
    private readonly AiLapLog _laps = new();
    private readonly RetiredRaceWatch _retired = new();
    private ChampionshipEngine? _engine;
    private CareerState? _career;
    private string _seasonId = "", _game = "";
    private int _level = 5, _serverSeason, _session, _savedLaps;
    private bool _active, _captured, _logAi, _noMatchReported;
    private TelemetryData? _lastRace;
    private PendingClassification? _pending;
    private ChampionshipStartObservation? _startCandidate, _startObservation;
    private List<PendingChampionshipRound> _pendingRounds = [];
    private ChampionshipServerLedger _ledger = new();
    /// <summary>The season and round whose race just started: its book must shut before a result can be known.</summary>
    internal event Action<string, int>? RaceStarted;
    private sealed record ClassifiedDriver(string Name, int Position, bool Dnf);
    private sealed record PendingClassification(string SeasonId, int Round, string DetectedTrack, string Track, string Variation, string CarClass,
        string Player, int Position, bool PlayerOut, List<ClassifiedDriver> Cars, int LocalSessionId = 0, string Game = "");
    private string PendingPath => Path.Combine(_directory, "championship-pending-result.json");
    private string StartObservationPath => Path.Combine(_directory, "championship-start-observation.json");
    public bool HasPendingResult { get { lock (_gate) return _pending != null; } }
    /// <summary>Where the field goes by itself after a round and at a career season's start; null: nowhere (no game install, or a test).</summary>
    public Func<string?> GameFolder { get; set; } = () => null;
    public event Action? Changed;
    private string _status = "";
    public string Status { get { lock (_gate) return _pending == null ? _status : PendingMessage(_pending); } private set => _status = value; }
    private string PendingMessage(PendingClassification pending) => L.Get("ui.linux.result_mismatch", pending.CarClass, pending.Track,
        VehicleClasses.FindByFileName(_engine?.VehicleClassName ?? "")?.DisplayName ?? _engine?.VehicleClassName ?? "—",
        _engine?.Calendar.FirstOrDefault(r => r.RoundNumber == pending.Round)?.TrackDisplay ?? "—");
    private string SeasonPath => Path.Combine(_directory, "championship.json");
    private string CareerPath => Path.Combine(_directory, "career.json");
    private string ActivePath => Path.Combine(_directory, "desktop-championship-active.json");
    public DesktopChampionshipController(LocalTelemetryStore store, string profileDirectory)
    {
        _store = store; _directory = Path.GetFullPath(profileDirectory); Directory.CreateDirectory(_directory);
        try
        {
            if (File.Exists(SeasonPath))
            {
                var state = SeasonStore.Load(SeasonPath);
                _engine = ChampionshipEngine.Restore(state.VehicleClassName, state.CurrentRound, state.Drivers, state.Calendar, state.Feed, state.Player);
                _engine.FixedLevel = state.FixedLevel; _seasonId = state.SeasonId; _level = state.DifficultyLevel; _serverSeason = state.ServerSeasonId;
                _pendingRounds = state.PendingRounds ?? []; _ledger = state.Server ?? new();
                _active = !File.Exists(ActivePath) || JsonSerializer.Deserialize<bool>(File.ReadAllText(ActivePath));
            }
            _career = CareerState.Load(CareerPath); FinishCareer();
            if (File.Exists(PendingPath))
            {
                var pending = JsonSerializer.Deserialize<PendingClassification>(File.ReadAllText(PendingPath));
                // A season write may have committed before a later active/career write failed. Its completed round is
                // the durable acknowledgement, so a leftover pending file can never award that race twice.
                if (pending?.SeasonId == _seasonId && pending.Round > 0
                    && !_engine!.Calendar.Any(r => r.RoundNumber == pending.Round && r.Completed)) _pending = pending;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        { _active = false; Status = L.Get("ui.champ.tab_error", error.Message); }
        // A stored observation is retained for inspection but never restored
        // as evidence: a crash may have interrupted an attempted invalidation.
    }
    public DesktopChampionshipSnapshot Snapshot
    {
        get { lock (_gate) return new(Clone(State()), Clone(_career), _active, _savedLaps); }
    }
    private static T? Clone<T>(T? value) => value == null ? default : JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value));
    private SeasonState? State() => _engine == null ? null : new()
    {
        SeasonId = _seasonId, ServerSeasonId = _serverSeason, VehicleClassName = _engine.VehicleClassName,
        CurrentRound = _engine.CurrentRound, DifficultyLevel = _level, FixedLevel = _engine.FixedLevel,
        Drivers = _engine.Drivers.ToList(), Calendar = _engine.Calendar.ToList(), Feed = _engine.Feed.ToList(), Player = _engine.Player,
        PendingRounds = _pendingRounds, Server = _ledger
    };
    public void Generate(string classId, int count, int level, IReadOnlyList<SeasonRound> calendar, string language, string? playerName = null)
    {
        lock (_gate)
        {
            if (VehicleClasses.FindByFileName(classId) == null) throw new ArgumentException(L.Get("ui.champ.pick_class_first"));
            if (calendar.Count is < 1 or > 50) throw new ArgumentOutOfRangeException(nameof(calendar));
            if (File.Exists(SeasonPath)) File.Copy(SeasonPath, SeasonPath + ".previous", true);
            if (File.Exists(PendingPath)) File.Copy(PendingPath, PendingPath + ".previous", true);
            _level = Math.Clamp(level, DifficultyMapper.MinLevel, DifficultyMapper.MaxLevel);
            var freshCalendar = Clone(calendar.ToList())!;
            for (var i = 0; i < freshCalendar.Count; i++) { freshCalendar[i].RoundNumber = i + 1; freshCalendar[i].Completed = false; }
            _engine = new ChampionshipEngine(classId, ChampionshipEngine.GenerateField(language, Math.Clamp(count, 1, 30), _level, Random.Shared))
            { Calendar = freshCalendar, Player = new PlayerProfile { Name = playerName ?? "" } };
            _seasonId = Guid.NewGuid().ToString("N"); _serverSeason = 0; _ledger = new(); _captured = false; _active = false; _retired.Reset(); _pending = null; _noMatchReported = false;
            _startCandidate = null; _startObservation = null;
            Status = L.Get("ui.champ.generated_ready", _engine.Drivers.Count, _level, calendar.Count, calendar.Count(r => !string.IsNullOrWhiteSpace(r.TrackKey))); Save();
        }
        Changed?.Invoke();
    }
    public void Start()
    {
        lock (_gate) { if (_engine == null) throw new InvalidOperationException(L.Get("ui.champ.export_no_champ")); _active = true; Save(); }
        Changed?.Invoke();
    }
    internal bool SetServerSeasonId(string seasonId, int serverId)
    {
        lock (_gate)
        {
            if (serverId <= 0 || _engine == null || _seasonId != seasonId || (_serverSeason > 0 && _serverSeason != serverId)) return false;
            if (_serverSeason == serverId && _ledger.Protected) return true;
            _serverSeason = serverId; _ledger.Protected = true;
            try { Save(); }
            catch { _serverSeason = 0; _ledger.Protected = false; throw; }
            return true;
        }
    }
    /// <summary>A deep copy to work from; the outbox stays this controller's.</summary>
    internal SeasonState? SyncSeason() { lock (_gate) return _active ? Clone(State()) : null; }
    /// <summary>The ledger on disk before a request depends on it. False when this season is no longer the current one.</summary>
    internal bool UpdateLedger(string seasonId, Action<ChampionshipServerLedger> change)
    {
        lock (_gate)
        {
            if (_engine == null || _seasonId != seasonId) return false;
            change(_ledger); Save(); return true;
        }
    }
    internal bool SetRoundSync(string seasonId, string eventId, string state, string reason = "")
    {
        lock (_gate)
        {
            if (_seasonId != seasonId || _pendingRounds.FirstOrDefault(r => r.EventId == eventId) is not { } round) return false;
            round.SyncState = state; round.ReviewReason = reason; Save(); return true;
        }
    }
    /// <summary>The server has the result and its book is paid: nothing here is still needed to prove it.</summary>
    internal bool FinishRound(string seasonId, string eventId)
    {
        lock (_gate)
        {
            if (_seasonId != seasonId || _pendingRounds.RemoveAll(r => r.EventId == eventId) == 0) return false;
            Save(); return true;
        }
    }
    public void Stop() { lock (_gate) { _active = false; _retired.Reset(); Save(); } Changed?.Invoke(); }
    /// <summary>A line for the championship's status, for what the calendar did.</summary>
    public void SetStatus(string message) { lock (_gate) Status = message; Changed?.Invoke(); }
    public void UpdateCalendar(IReadOnlyList<SeasonRound> calendar)
    {
        lock (_gate)
        {
            if (_engine == null) return;
            if (_pending != null) throw new InvalidOperationException(Status);
            // Completed rounds are historical records. Editing an upcoming round cannot rewrite them.
            var completed = _engine.Calendar.Where(r => r.Completed).ToDictionary(r => r.RoundNumber);
            _engine.Calendar = calendar.Select(r => completed.GetValueOrDefault(r.RoundNumber) ?? Clone(r)!).ToList();
            foreach (var round in completed.Values) if (!_engine.Calendar.Any(r => r.RoundNumber == round.RoundNumber)) _engine.Calendar.Add(round);
            Save();
        }
        Changed?.Invoke();
    }
    public void Save()
    {
        lock (_gate)
        {
            if (State() is { } state) SeasonStore.Save(SeasonPath, state);
            _career?.Save(CareerPath);
            var temp = ActivePath + ".tmp"; File.WriteAllText(temp, JsonSerializer.Serialize(_active)); File.Move(temp, ActivePath, true);
            if (_pending != null) { var pendingTemp = PendingPath + ".tmp"; File.WriteAllText(pendingTemp, JsonSerializer.Serialize(_pending)); File.Move(pendingTemp, PendingPath, true); }
            else if (File.Exists(PendingPath)) File.Delete(PendingPath);
        }
    }
    public void StartCareer(string language, string? playerName = null)
    {
        lock (_gate)
        {
            if (_career is not { Active: true } || _career.Completed)
            { if (File.Exists(CareerPath)) File.Copy(CareerPath, CareerPath + ".previous", true); _career = new CareerState { Active = true }; }
            if (_career.CurrentSeasonId == _seasonId && _engine is { IsFinished: false }) throw new InvalidOperationException(L.Get("ui.career.season_running"));
            var plan = Career.PlanSeason(_career, f => LiveryDatabase.GetLiveries(f).Count, TrackDatabase.All,
                SeedData.GetInitialDrivers(language).Count, Random.Shared, out var problem);
            if (plan == null) throw new InvalidOperationException(problem == CareerPlanProblem.NoTracks ? L.Get("ui.champ.no_tracks") : L.Get("ui.career.no_class", L.Get("ui.career.step." + Career.Ladder[_career.Step].Key)));
            var calendar = plan.Calendar.Select((track, i) => new SeasonRound { RoundNumber = i + 1, TrackKey = track.Key, TrackSource = RoundTrackSource.Chosen, Laps = 10 }).ToArray();
            Generate(plan.Class.FileName, plan.FieldSize, plan.Level, calendar, language, playerName);
            Career.BeginSeason(_career, _engine!, _seasonId, plan.Class.FileName, plan.Level); _active = true; Save();
            var export = ExportToGame();
            if (!export.Ok) Status = (_status + "\n" + export.Message).TrimStart();
        }
        Changed?.Invoke();
    }
    public void StopCareer() { lock (_gate) { if (_career != null) _career.Active = false; Save(); } Changed?.Invoke(); }
    private void FinishCareer()
    {
        if (_engine?.IsFinished == true && _career is { Active: true } && _career.CurrentSeasonId == _seasonId)
        { Career.CloseSeason(_career, _engine); _career.Save(CareerPath); }
    }
    public SeasonRound? RoundPlanFor(TelemetryData frame)
    {
        lock (_gate)
        {
            if (!_active || _engine == null || _engine.IsFinished) return null;
            var track = TrackDatabase.Match(frame.TrackName, frame.TrackVariation);
            return Clone(track == null ? _engine.CurrentRoundPlan : ChampionshipEngine.RoundOnTrack(_engine.Calendar, track.Key));
        }
    }
    public void StartSession(int sessionId, string game)
    {
        bool pending;
        lock (_gate)
        {
            _session = sessionId; _game = game; _captured = false; _retired.Reset(); _lastRace = null; _savedLaps = 0; _logAi = false; _noMatchReported = false;
            _startCandidate = null; _startObservation = null;
            pending = _pending != null;
            if (IsAms2(game) && sessionId > 0 && Ams2Install.CustomAiDriversDir() is { } dir)
            { _laps.StartSession(sessionId, AiLapLog.ReadFiles(dir)); _logAi = true; }
        }
        if (pending) Changed?.Invoke();
    }
    public void Frame(TelemetryData frame, string game, bool fresh = true)
    {
        bool changed = false;
        lock (_gate)
        {
            if (!IsAms2(game) || !fresh || frame.GameState is GameState.IngameReplay or GameState.FrontEndReplay) return;
            if (_logAi)
            {
                foreach (var lap in _laps.Frame(frame, DateTime.UtcNow)) { _store.SaveAiLap(lap); _savedLaps++; }
                foreach (var duel in _laps.TakeDuels()) _store.SaveAiDuel(duel);
            }
            if (!_active || _engine == null || _engine.IsFinished || _captured || _pending != null || frame.SessionState != SessionState.Race) return;
            // Evidence is optional: an invalid or unserializable observation
            // must not stop the existing local race/result processing.
            try { ObserveRaceStart(frame, game); }
            catch (Exception error) when (error is JsonException or NotSupportedException or InvalidOperationException)
            { _startCandidate = null; _startObservation = null; }
            var participants = frame.Participants?.Where(p => p.IsActive && !string.IsNullOrWhiteSpace(p.Name)).ToList() ?? [];
            if (participants.Count == 0) return;
            var ownState = participants.FirstOrDefault(p => p.Name == frame.PlayerName)?.RaceState ?? frame.RaceState;
            var retired = _retired.Frame(participants, frame.PlayerName, ownState);
            if (retired != null || _retired.Waiting) _lastRace = frame;
            if (retired != null) changed = ProcessRound(frame, retired, true);
            else if (!frame.ViewingOtherCar && frame.RaceState == RaceState.Finished)
                changed = ProcessRound(frame, participants.Select(p => (p.Name, p.RacePosition, RetiredRaceWatch.IsOut(p.RaceState))).ToList(), false);
        }
        if (changed) Changed?.Invoke();
    }
    private void ObserveRaceStart(TelemetryData frame, string game)
    {
        if (_session <= 0 || _engine == null || !IsAms2(game) || !IsAms2(_game)
            || !string.Equals(game, _game, StringComparison.OrdinalIgnoreCase)
            || frame.ViewingOtherCar || frame.GameState != GameState.IngamePlaying) return;
        if (frame.RaceState is not (RaceState.NotStarted or RaceState.Racing)) return;
        var state = State()!;
        var track = TrackDatabase.Match(frame.TrackName, frame.TrackVariation);
        var match = track == null ? null : ChampionshipEngine.RoundOnTrack(_engine.Calendar, track.Key);
        var round = match != null && !match.Completed ? match.RoundNumber : _engine.CurrentRound;
        if (frame.RaceState == RaceState.NotStarted)
        {
            // A second pre-start phase can be a restart. The previous
            // observation must not be reused if the new write fails.
            if (_startObservation is { } prior && prior.SeasonId == _seasonId
                && prior.LocalSessionId == _session && prior.RoundNumber == round)
            {
                _startObservation = null;
                try { File.Delete(StartObservationPath); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
            if (_startCandidate is { } existing && DesktopChampionshipStartObservation.SameContext(existing, state, frame, _session, game, round)
                && DesktopChampionshipStartObservation.SameBeforeFrame(existing, frame)) return;
            _startCandidate = DesktopChampionshipStartObservation.Before(state, frame, _session, game, round);
            return;
        }
        if (_startCandidate is not { } before) return;
        _startCandidate = null; // never infer a transition if the candidate is stale or persisting fails
        if (!DesktopChampionshipStartObservation.SameContext(before, state, frame, _session, game, round)) return;
        var observation = DesktopChampionshipStartObservation.Racing(before, state, frame);
        try
        {
            var temporary = StartObservationPath + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(observation));
            File.Move(temporary, StartObservationPath, overwrite: true);
            _startObservation = observation;
            RaceStarted?.Invoke(_seasonId, observation.RoundNumber);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { _startObservation = null; }
    }
    public void StopSession()
    {
        bool changed = false;
        lock (_gate)
        {
            var order = _retired.Left();
            if (order != null && _lastRace != null && !_captured) changed = ProcessRound(_lastRace, order, true);
            _logAi = false; _session = 0; _lastRace = null;
        }
        if (changed) Changed?.Invoke();
    }
    public void ConfirmPendingResult(bool accept)
    {
        lock (_gate)
        {
            if (_pending is not { } result) return;
            if (accept && _engine?.Calendar.Count > 0 && !_engine.Calendar.Any(r => r.RoundNumber == result.Round))
                throw new InvalidOperationException(PendingMessage(result));
            _pending = null;
            if (accept && result.SeasonId == _seasonId)
            {
                var frame = new TelemetryData { TrackName = result.Track, TrackVariation = result.Variation, CarClass = result.CarClass,
                    PlayerName = result.Player, Position = result.Position };
                try
                {
                    ProcessRound(frame, result.Cars.Select(c => (c.Name, c.Position, c.Dnf)).ToList(), result.PlayerOut,
                        acceptMismatch: true, forcedRound: result.Round, detectedTrack: result.DetectedTrack,
                        recordedSession: result.LocalSessionId, recordedGame: result.Game);
                }
                catch { if (!_captured) _pending = result; throw; }
            }
            else
            {
                _captured = true;
                Status = L.Get("ui.linux.result_ignored");
            }
            Save();
        }
        Changed?.Invoke();
    }
    private bool ProcessRound(TelemetryData frame, List<(string Name, int Position, bool Dnf)> order, bool playerOut,
        bool acceptMismatch = false, int? forcedRound = null, string? detectedTrack = null, int? recordedSession = null, string? recordedGame = null)
    {
        if (_engine == null || _engine.IsFinished) return false;
        var track = TrackDatabase.Match(frame.TrackName, frame.TrackVariation);
        var targetRound = forcedRound ?? _engine.CurrentRound;
        var proposed = Clone(_engine.Calendar.FirstOrDefault(r => r.RoundNumber == targetRound));
        if (forcedRound == null && track != null)
        {
            var round = ChampionshipEngine.RoundOnTrack(_engine.Calendar, track.Key);
            if (round != null && !round.Completed) { targetRound = round.RoundNumber; proposed = Clone(round); }
            else if (proposed is { TrackKey.Length: 0 }) { proposed.TrackKey = track.Key; proposed.TrackSource = RoundTrackSource.Detected; }
        }
        if (forcedRound.HasValue && proposed?.Completed == true) { _captured = true; return false; }
        var verify = Ams2Verification.Verify(_engine.VehicleClassName, proposed, frame.CarClass ?? "", frame.TrackName ?? "", frame.TrackVariation ?? "");
        var results = _engine.MatchResults(order);
        if (results.Count == 0)
        {
            if (_noMatchReported) return false;
            _noMatchReported = true; Status = L.Get("ui.champ.no_match", targetRound, order.Count, _engine.Drivers.Count);
            try
            {
                File.WriteAllLines(Path.Combine(_directory, "champ_nomatch.txt"), order.Select(c => c.Name + "\t" + ChampionshipEngine.NameKey(c.Name))
                    .Concat(_engine.Drivers.Select(d => d.Name + "\t" + ChampionshipEngine.NameKey(d.Name))));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Status += "\n" + error.Message; }
            return true;
        }
        if (!verify.LooksOk && !acceptMismatch)
        {
            if (_pending != null) return false;
            // Class labels from shared memory are best-effort, not authoritative. Keep the actual classification until
            // the driver confirms it, including across restarts; never silently discard a valid race or assign it blindly.
            _pending = new(_seasonId, targetRound, proposed?.TrackSource == RoundTrackSource.Detected ? proposed.TrackKey : "", frame.TrackName ?? "", frame.TrackVariation ?? "", frame.CarClass ?? "", frame.PlayerName ?? "", frame.Position,
                playerOut, order.Select(c => new ClassifiedDriver(c.Name, c.Position, c.Dnf)).ToList(), _session, _game);
            Save(); return true;
        }
        // Only now may the plan move: cancelling a pending classification leaves the original calendar untouched.
        var rollback = Clone(State())!;
        var previousStatus = _status;
        _engine.AlignToRound(targetRound);
        if (_engine.CurrentRoundPlan is { TrackKey.Length: 0 } current)
        {
            var detected = detectedTrack ?? (proposed?.TrackSource == RoundTrackSource.Detected ? proposed.TrackKey : "");
            if (detected.Length > 0) { current.TrackKey = detected; current.TrackSource = RoundTrackSource.Detected; }
        }
        var position = order.FirstOrDefault(p => p.Name == frame.PlayerName).Position;
        if (position <= 0) position = frame.Position;
        _engine.Player.Name = frame.PlayerName ?? _engine.Player.Name;
        var number = _engine.CurrentRound;
        var before = _engine.Drivers.ToDictionary(d => d.Id, d => d.ChampionshipPoints);
        var playerBefore = _engine.Player.ChampionshipPoints;
        _engine.ProcessRaceResults(results, position > 0 ? new RaceResult { DriverId = 0, FinishingPosition = position, Dnf = playerOut } : null);
        var byId = _engine.Drivers.ToDictionary(d => d.Id);
        var byName = _engine.Drivers.GroupBy(d => ChampionshipEngine.NameKey(d.Name)).ToDictionary(g => g.Key, g => g.ToArray());
        var playerName = frame.PlayerName ?? "";
        var captured = order.Select(c =>
        {
            var samePlayer = playerName.Length > 0 && c.Name == playerName;
            var matches = byName.GetValueOrDefault(ChampionshipEngine.NameKey(c.Name)) ?? [];
            return new ChampionshipCapturedParticipant { Name = c.Name, Position = c.Position, Dnf = c.Dnf,
                DriverRef = samePlayer && matches.Length == 0 ? "player" : !samePlayer && matches.Length == 1 ? matches[0].Id.ToString(CultureInfo.InvariantCulture) : null };
        }).ToList();
        var matchCounts = results.GroupBy(r => r.DriverId).ToDictionary(g => g.Key, g => g.Count());
        var output = results.Select(r => new ChampionshipRoundResult { DriverRef = r.DriverId.ToString(CultureInfo.InvariantCulture),
            Name = byId[r.DriverId].Name, Position = r.FinishingPosition, Dnf = r.Dnf,
            PointsAwarded = matchCounts[r.DriverId] == 1 ? byId[r.DriverId].ChampionshipPoints - before[r.DriverId] : null }).ToList();
        if (position > 0) output.Add(new ChampionshipRoundResult { DriverRef = "player", Name = playerName, Position = position,
            Dnf = playerOut, PointsAwarded = _engine.Player.ChampionshipPoints - playerBefore });
        var observed = _startObservation;
        if (observed?.SeasonId != _seasonId || observed.RoundNumber != number
            || observed.LocalSessionId != (recordedSession ?? _session) || observed.Game != (recordedGame ?? _game)
            || observed.Track != (frame.TrackName ?? "") || observed.Variation != (frame.TrackVariation ?? "")
            || observed.CarClass != (frame.CarClass ?? "") || observed.PlayerName != (frame.PlayerName ?? "")) observed = null;
        _pendingRounds.Add(new PendingChampionshipRound { SeasonId = _seasonId, RoundNumber = number, EventId = Guid.NewGuid().ToString("N"),
            StartObservation = Clone(observed), BeforeResult = DesktopChampionshipStartObservation.CopySeason(rollback),
            AfterResult = DesktopChampionshipStartObservation.CopySeason(State()!),
            LocalSessionId = recordedSession ?? _session, Game = recordedGame ?? _game, Track = frame.TrackName ?? "", Variation = frame.TrackVariation ?? "", PlayerName = playerName,
            ClassificationComplete = captured.Count(c => c.DriverRef == "player") == 1 && captured.All(c => c.DriverRef != null && c.Position > 0)
                && captured.Select(c => c.DriverRef).Distinct().Count() == captured.Count
                && captured.Select(c => c.Position).Distinct().Count() == captured.Count && output.All(r => r.PointsAwarded.HasValue),
            CapturedOrder = captured, Results = output, Feed = Clone(_engine.Feed.Where(f => f.RoundNumber == number).ToList())! });
        // Commit the completed round and its outbox record together before separate career/active-file writes.
        _captured = true;
        try { Save(); }
        catch
        {
            // Save also writes other files after SeasonStore; a failure there must not undo a round already on disk.
            bool committed = false;
            try
            {
                var saved = SeasonStore.Load(SeasonPath);
                committed = saved.SeasonId == _seasonId && saved.Calendar.Any(r => r.RoundNumber == number && r.Completed)
                    && saved.PendingRounds.Any(r => r.SeasonId == _seasonId && r.RoundNumber == number);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException) { }
            if (!committed)
            {
                _engine = ChampionshipEngine.Restore(rollback.VehicleClassName, rollback.CurrentRound, rollback.Drivers, rollback.Calendar, rollback.Feed, rollback.Player);
                _engine.FixedLevel = rollback.FixedLevel; _pendingRounds = rollback.PendingRounds; _captured = false; _status = previousStatus;
            }
            throw;
        }
        // At once to the game too: the engine just set the field's form, morale and level by how you drove, and in memory only
        // the next race would be against exactly the same AI. Not before the commit, and a failure only costs that update.
        var exported = ExportToGame();
        var winner = results.FirstOrDefault(r => r.FinishingPosition == 1) is { } first ? byId[first.DriverId].Name : null;
        Status = L.Get("ui.champ.round_done", number, results.Count, winner != null ? L.Get("ui.champ.won_by", winner) : "", _engine.Feed.Count(f => f.RoundNumber == number),
            exported.Ok ? L.Get("ui.champ.field_updated") : L.Get("ui.champ.field_not_updated", exported.Message));
        FinishCareer(); Save(); return true;
    }
    /// <summary>The running field as it would race, or a new one when no season exists. The language comes from the drivers' country.</summary>
    public (IReadOnlyList<Driver> Drivers, string Language) ExportField(int count, int level, string language)
    {
        lock (_gate)
        {
            if (_engine is { Drivers.Count: > 0 } engine)
                return (engine.BuildRaceExportSnapshot(_level), SeedData.LanguageOfCountry(engine.Drivers[0].Country) ?? language);
            return (ChampionshipEngine.GenerateField(language, count, level, Random.Shared), language);
        }
    }

    public string ExportXml(string targetDirectory)
    {
        lock (_gate)
        {
            if (_engine == null) throw new InvalidOperationException(L.Get("ui.champ.export_no_champ"));
            var vehicle = VehicleClasses.FindByFileName(_engine.VehicleClassName) ?? throw new InvalidDataException(L.Get("ui.champ.pick_class_first"));
            var liveries = LiveryDatabase.GetLiveries(vehicle.FileName);
            if (liveries.Count == 0) throw new InvalidOperationException(L.Get("ui.champ.export_no_liveries", vehicle.DisplayName));
            var drivers = _engine.BuildGameField(_level, liveries, out var dropped);
            Directory.CreateDirectory(targetDirectory); var path = Path.Combine(targetDirectory, vehicle.FileName + ".xml");
            if (File.Exists(path) && !File.Exists(path + ".pitcrew.bak")) File.Copy(path, path + ".pitcrew.bak");
            XmlExporter.Export(drivers, path);
            Status = dropped > 0 ? L.Get("ui.champ.exported_dropped", drivers.Count, path, dropped, vehicle.DisplayName, liveries.Count) : L.Get("ui.champ.exported", drivers.Count, path);
            return path;
        }
    }
    private (bool Ok, string Message) ExportToGame()
    {
        var status = _status;
        try
        {
            if (GameFolder() is not { } folder) return (false, L.Get("ui.champ.export_no_install"));
            ExportXml(folder);
            return (true, _status);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException)
        { return (false, L.Get("ui.champ.export_failed", error.Message)); }
        finally { _status = status; }
    }
    private static bool IsAms2(string game) => game.Equals("AMS2", StringComparison.OrdinalIgnoreCase) || game.Contains("Automobilista", StringComparison.OrdinalIgnoreCase);
}
