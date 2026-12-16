using PitCrewSharp.Core.Championship;
using System.Globalization;
using System.Text.Json;
using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.Setup;
using PitCrewSharp.Core.Strategy;
using PitCrewSharp.Core.Timing;

namespace PitCrewSharp.Services.Desktop;

public sealed partial class LinuxDesktopHost
{
    private readonly CuePlayer _cues = new();
    private readonly DeltaTimer _delta = new();
    private DeltaMode _deltaMode = DeltaMode.SessionBest;
    private string _deltaCombination = "";
    private long _deltaGeneration;
    private long _deltaPersonalLoadGeneration = -1;
    private CancellationTokenSource _deltaSessionCancellation = new();
    private void EndDeltaReferenceWork() { _deltaSessionCancellation.Cancel(); }
    private RacePlan _racePlan = new();
    private bool _useChampionshipPlan = true, _cornerWet;
    private DateTime _lastAutoSync;
    public DesktopChampionshipController Championship { get; private set; } = null!;
    public RacePlan RacePlan { get { lock (_state) return _racePlan.Clone(); } }
    public bool UseChampionshipPlan => _useChampionshipPlan;
    public StrategySnapshot? Strategy { get; private set; }
    public SetupAdvice? CarloSetupAdvice { get; private set; }
    public TrackCornerMap? CornerMap => Engine.CornerCoach?.Map;
    public float? DeltaSeconds { get { lock (_state) return _delta.Delta(_deltaMode); } }
    public DeltaMode SelectedDeltaMode { get { lock (_state) return _deltaMode; } }
    public DeltaMode EffectiveDeltaMode { get { lock (_state) return _delta.Effective(_deltaMode); } }
    public bool SetDeltaMode(CancellationToken profile, DeltaMode mode)
    {
        if (mode is not (DeltaMode.SessionBest or DeltaMode.PersonalBest or DeltaMode.LastLap or DeltaMode.Optimal or DeltaMode.OtherPlayer)) return false;
        lock (_state)
        {
            if (_disposed || profile.IsCancellationRequested || profile != ProfileToken) return false;
            Store.SaveCoachSetting("ui_delta_mode", ((int)mode).ToString(CultureInfo.InvariantCulture));
            _deltaMode = mode;
        }
        Notify(); return true;
    }
    public float FuelPerLap => Engine.Engineer?.LatestSnapshot?.LitresPerLap ?? 0;
    public float? FuelLaps => Frame?.FuelLiters is > 0 && FuelPerLap > 0 ? Frame.FuelLiters / FuelPerLap : null;

    private void InitializeCoaches()
    {
        ChangeTalkBackSession();
        EndDeltaReferenceWork(); _deltaSessionCancellation.Dispose(); _deltaSessionCancellation = new();
        _deltaCombination = ""; _deltaGeneration++;
        var savedMode = Store.GetCoachSetting("ui_delta_mode");
        _deltaMode = int.TryParse(savedMode, NumberStyles.Integer, CultureInfo.InvariantCulture, out var deltaValue)
            && (DeltaMode)deltaValue is DeltaMode.SessionBest or DeltaMode.PersonalBest or DeltaMode.LastLap or DeltaMode.Optimal or DeltaMode.OtherPlayer
            ? (DeltaMode)deltaValue : DeltaMode.SessionBest;
        RestoreRival();
        _participants = new ParticipantTracker();
        var engine = new CoachingEngine(Responses, Tts)
        {
            SetupCapabilities = _api.SetupCapabilityService,
        };
        Engine = engine;
        InitializeExperiment(engine);
        engine.SetParticipantTracker(_participants);
        engine.SetAiServices(Ai, _screenshots);
        engine.InitCornerCoach(new CornerCoachPhrases(Responses), _cues);
        engine.OnCoachMessage += (_, message) => { lock (_state) if (ReferenceEquals(Engine, engine) && !_disposed) AddMessage(message.Persona, message.Message); };
        engine.OnCornerMapReady += (_, map) => { lock (_state) if (ReferenceEquals(Engine, engine) && _frame is { } f)
            { Store.SaveCoachTrackMap(GameName, f.TrackName, f.TrackVariation ?? "", map); _cornerCoachSent.Clear(); } };
        engine.OnCoachFocus += (turn, kind, rung) => { lock (_state) if (ReferenceEquals(Engine, engine) && _frame is { } f)
            Store.SaveCoachFocus(GameName, f.TrackName, f.TrackVariation ?? "", f.CarName, CurrentSessionId, turn, kind.ToString(), (int)rung); };
        engine.OnCarloStrategy += (_, snapshot) => { lock (_state) if (ReferenceEquals(Engine, engine)) Strategy = snapshot; };
        engine.OnCarloSetupAdvice += (_, advice) => { lock (_state) if (ReferenceEquals(Engine, engine)) CarloSetupAdvice = advice; };
        engine.OnCarloMeasurement += (_, history) => { lock (_state) if (ReferenceEquals(Engine, engine) && _frame is { } f)
            Store.SaveCoachSetting(CarloKey(f), JsonSerializer.Serialize(new StoredMeasurement { History = history, SavedAt = DateTime.UtcNow })); };
        _corners = new CornerDetectionService(_screenshots, Store);
        _cornerAnalysis = new CornerAnalysisEngine(Store, Responses);
        _corners.OnTrackLearned += (_, track) => { lock (_state) if (ReferenceEquals(Engine, engine))
            { engine.SetTrackLayout(track); _cornerAnalysis.AnalyzeCorners(track, _api.Username ?? ""); } };
        _modes = new DesktopModeController(Store, engine, _state, () => _api, () => ProfileToken,
            () => CurrentSessionId, () => OfflineMode, (action, text) => Log(action + ": " + text));
        Championship = new DesktopChampionshipController(Store, _profileDirectory);
        if (!OfflineMode) Championship.GameFolder = Ams2Install.CustomAiDriversDir;
        Championship.Changed += Notify;
        Championship.RaceStarted += CloseBookOnRaceStart;
        _championshipSyncStatus = new(ChampionshipSyncState.Idle);
        Strategy = null; CarloSetupAdvice = null; _delta.Reset(0); _cornerWet = false;
    }

    private string GameName => _activeReader?.GameName ?? _currentGame;
    private string CarloKey(TelemetryData frame) => $"ui_carlo_hist|{GameName}|{frame.TrackName}|{frame.CarName}";
    private sealed class StoredMeasurement
    {
        public EngineerHistory? History { get; set; }
        public DateTime SavedAt { get; set; }
    }
    private void LoadCoachPreferences()
    {
        _racePlan = new(); _useChampionshipPlan = true;
        try { if (Store.GetCoachSetting("ui_carlo_plan") is { } plan) _racePlan = JsonSerializer.Deserialize<RacePlan>(plan) ?? new(); }
        catch (JsonException error) { Log(error.Message); }
        if (bool.TryParse(Store.GetCoachSetting("ui_carlo_use_champ"), out var use)) _useChampionshipPlan = use;
        ApplyRacePlan();
    }
    /// <summary>
    /// The plan the player made by hand (the fields, or what he told Carlo). It belongs to the race he is in, or to the first
    /// one that starts when no game is connected (RacePlan.MadeFor): it does not go along to another track or another game.
    /// </summary>
    public void SetRacePlan(RacePlan plan)
    {
        lock (_state)
        {
            _racePlan = plan.Clone();
            _racePlan.Source = "handmatig";
            _racePlan.MadeAt = DateTime.UtcNow;
            _racePlan.MadeFor = Frame is { TrackName.Length: > 0 } frame ? RacePlan.RaceKey(GameName, frame.TrackName, frame.TrackVariation) : "";
            Store.SaveCoachSetting("ui_carlo_plan", JsonSerializer.Serialize(_racePlan));
            ApplyRacePlan();
        }
        Notify();
    }
    /// <summary>Goes up when the host itself changed the plan made by hand (a new race dropped the old race's facts): the screen reads it again.</summary>
    public int RacePlanRevision { get; private set; }
    public void SetUseChampionshipPlan(bool use)
    {
        lock (_state) { _useChampionshipPlan = use; Store.SaveCoachSetting("ui_carlo_use_champ", use.ToString()); ApplyRacePlan(); }
        Notify();
    }
    private void ApplyRacePlan() => Engine.SetRacePlan(_useChampionshipPlan && Frame is { } frame
        ? Championship.RoundPlanFor(frame)?.ToRacePlan() ?? _racePlan.Clone() : _racePlan.Clone());

    private void StartCoachContext(TelemetryData frame, int sessionId)
    {
        ChangeTalkBackSession();
        EndDeltaReferenceWork(); _deltaSessionCancellation.Dispose(); _deltaSessionCancellation = new();
        var combination = $"{GameName}|{frame.TrackName}|{frame.TrackVariation}|{frame.CarName}|{frame.TrackLength:F0}";
        ++_deltaGeneration;
        var knownCombination = LocalTelemetryStore.KnownDeltaCircuit(GameName, frame.TrackName, frame.TrackVariation, frame.CarName, frame.TrackLength);
        _delta.Reset(frame.TrackLength, keepPersonalBest: knownCombination && combination == _deltaCombination);
        _deltaCombination = combination;
        StartRivalForSession(frame, _deltaGeneration);
        Championship.StartSession(sessionId, GameName);
        // A plan made by hand for another race (another track, another game, or saved before plans knew their race) does not
        // hold here: its length, stops and forecast go, the rest stays. The same rule as the Windows app (11 November 2026).
        var planHere = _racePlan.ForRace(RacePlan.RaceKey(GameName, frame.TrackName, frame.TrackVariation), out bool planChanged, out bool planDropped);
        if (planChanged)
        {
            if (planDropped) Log($"CarloPlan: made for another race, not used here: {_racePlan.Describe()} (made for '{_racePlan.MadeFor}')");
            _racePlan = planHere;
            Store.SaveCoachSetting("ui_carlo_plan", JsonSerializer.Serialize(_racePlan));
            RacePlanRevision++;
        }
        ApplyRacePlan();
        var game = GameName;
        QueuePersonalBest(frame, sessionId);
        var path = Store.GetDatabasePath();
        var token = ProfileToken;
        var engine = Engine;
        var wet = frame.RainDensity > 0.05f;
        _cornerWet = wet;
        engine.SetCornerWet(wet);
        QueueCornerRival(frame, sessionId, wet);
        QueueWork(async () =>
        {
            var context = await Task.Run(() =>
            {
                using var read = LocalTelemetryStore.OpenForReading(path);
                var map = read.LoadCoachTrackMap(game, frame.TrackName, frame.TrackVariation ?? "");
                var traces = read.GetCoachHistorySessions(game, frame.TrackName, frame.TrackVariation ?? "", frame.CarName, sessionId, 8, wet)
                    .Select(id => (Id: id, Trace: CoachReplay.Replay(read.ReadCoachSamples(id), frame.TrackLength))).ToList();
                if (map == null && frame.TrackLength >= 500)
                {
                    var fastest = traces.Select(t => CoachReplay.FastestCleanLap(t.Trace)).Where(t => t != null)
                        .OrderBy(t => t!.Value.LapTime).FirstOrDefault();
                    if (fastest != null) map = TrackCornerMap.Build(fastest.Value.Window, frame.TrackLength);
                }
                var history = new List<CornerRun>();
                if (map != null)
                {
                    map.ClearNames();
                    var (names, exact) = CornerNameCatalog.For(game, frame.TrackName, frame.TrackVariation ?? "");
                    map.ApplyNames(names, exact);
                    foreach (var (id, trace) in traces)
                        history.AddRange(CoachReplay.TopPerTurn(CoachReplay.MeasureAll(trace, map, $"history:{id}")));
                }
                return (Map: map, History: history,
                    // The same sessions lap by lap, for the driver's own best corners as one lap (CombinedLap)
                    Laps: traces.SelectMany(t => CoachReplay.GridLaps(t.Trace, $"history:{t.Id}")).ToList(),
                    Focus: read.GetCoachFocusTurn(game, frame.TrackName, frame.TrackVariation ?? "", frame.CarName, sessionId),
                    Bests: read.GetRecentPracticeBests(game, frame.TrackName, frame.TrackVariation ?? "", frame.CarName, sessionId, 3, wet),
                    Memories: read.GetSessionMemories(game, frame.TrackName, frame.TrackVariation ?? "", sessionId),
                    Carlo: read.LoadCarloHistory(game, frame.TrackName, frame.CarName, sessionId));
            });
            lock (_state)
            {
                if (token.IsCancellationRequested || !ReferenceEquals(engine, Engine) || CurrentSessionId != sessionId) return;
                if (context.Map != null) Store.SaveCoachTrackMap(game, frame.TrackName, frame.TrackVariation ?? "", context.Map);
                engine.ApplyCornerData(context.Map, context.History);
                engine.AddCornerHistoryLaps(context.Laps);
                engine.SetPracticeContext(context.Focus, context.Bests);
                engine.SetSessionRecall(new SessionRecall(context.Memories, frame.CarName, wet));
                EngineerHistory? weekend = null;
                try
                {
                    if (Store.GetCoachSetting(CarloKey(frame)) is { } json && JsonSerializer.Deserialize<StoredMeasurement>(json) is { } saved
                        && DateTime.UtcNow - saved.SavedAt < TimeSpan.FromDays(3)) weekend = saved.History;
                }
                catch (JsonException error) { Log(error.Message); }
                engine.SetCarloHistory(weekend ?? context.Carlo);
            }
        });
    }

    private void QueuePersonalBest(TelemetryData frame, int sessionId)
    {
        if (sessionId <= 0 || _deltaPersonalLoadGeneration == _deltaGeneration
            || !LocalTelemetryStore.KnownDeltaCircuit(GameName, frame.TrackName, frame.TrackVariation, frame.CarName, frame.TrackLength)) return;
        var generation = _deltaPersonalLoadGeneration = _deltaGeneration;
        var path = Store.GetDatabasePath(); var token = ProfileToken; var engine = Engine;
        var sessionToken = _deltaSessionCancellation.Token;
        var game = GameName; var track = frame.TrackName; var variation = frame.TrackVariation; var car = frame.CarName; var length = frame.TrackLength;
        QueueWork(async () =>
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token, sessionToken, _lifetime.Token);
            var best = await Task.Run(() =>
            {
                using var read = LocalTelemetryStore.OpenForReading(path);
                return read.GetPersonalBestTrace(game, track, variation, car, length, cancellation.Token);
            }, cancellation.Token);
            lock (_state)
            {
                if (_disposed || cancellation.IsCancellationRequested || token != ProfileToken || generation != _deltaGeneration
                    || !ReferenceEquals(engine, Engine) || CurrentSessionId != sessionId) return;
                if (best != null && (_delta.PersonalBest == null || best.LapTime < _delta.PersonalBest.LapTime)) _delta.PersonalBest = best;
            }
            Notify();
        });
    }

    private void RestoreCoachVoices()
    {
        if (Ai.LoadedCoachVoices != null)
            foreach (var (coach, voice) in Ai.LoadedCoachVoices)
            {
                if (Settings.CoachVoices.ContainsKey(coach) || string.IsNullOrWhiteSpace(voice.ModelFile)) continue;
                Settings.CoachVoices[coach] = voice.ModelFile;
                Settings.CoachSpeeds[coach] = voice.Speed;
                Settings.CoachPitches[coach] = voice.Pitch;
            }
        ApplySettings();
    }

    private static int ResolveDevice(string name, int fallback, bool capture)
    {
        if (string.IsNullOrEmpty(name)) return fallback;
        try
        {
            int count = capture ? AudioDevices.InputCount : AudioDevices.OutputCount;
            for (int i = 0; i < count; i++) if (string.Equals(name, capture ? AudioDevices.InputName(i) : AudioDevices.OutputName(i), StringComparison.Ordinal)) return i;
        }
        catch { }
        return -1;
    }

    private void LoadCompatiblePreferences()
    {
        string? Get(string key) => Store.GetCoachSetting("ui_" + key);
        bool Flag(string key, bool value) => bool.TryParse(Get(key), out var parsed) ? parsed : value;
        Settings.TalkBackEnabled = Flag("talkback", Settings.TalkBackEnabled);
        Settings.TalkRoute = TalkRoutePressRouter.Normalize(Get("talk_route"), Settings.TalkBackEnabled);
        Settings.WakeWordEnabled = Flag("voicenote_wake_word", Settings.WakeWordEnabled);
        Settings.VoiceNoteUsePtt = Flag("voicenote_use_ptt", Settings.VoiceNoteUsePtt);
        Settings.VoiceNoteKey = Get("voicenote_key") ?? Settings.VoiceNoteKey;
        Settings.GameChatKey = Get("game_chat_key") ?? Settings.GameChatKey;
        Settings.AutoSync = Flag("auto_sync", Settings.AutoSync);
        Settings.JackEnabled = Flag("jack_enabled", Settings.JackEnabled);
        Settings.JackCountdownEnabled = Flag("jack_countdown", Settings.JackCountdownEnabled);
        // The same keys as Windows (MainWindow.BrakeTrainer): one choice for the count-down, and the meter apart from it
        if (Get("countdown") is { } countdown) (Settings.JackCountdownEnabled, Settings.BrakeBeeps) = (countdown == "jack", countdown == "beeps");
        Settings.BrakeMeter = Flag("brake_trainer", Settings.BrakeMeter);
        if (int.TryParse(Get("beep_volume"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var beeps)) Settings.BeepVolume = Math.Clamp(beeps, 10, 200);
        Settings.JackBrief = Flag("jack_brief", Settings.JackBrief);
        if (int.TryParse(Get("jack_cue_shift"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var cueShift)) Settings.JackCueShiftMs = Math.Clamp(cueShift, -300, 300);
        foreach (var coach in new[] { "Jack", "Carlo", "Fred" })
            foreach (var session in new[] { "Practice", "Qualify", "Race", "TimeAttack" })
                if (int.TryParse(Get(coach.ToLowerInvariant() + "_" + session.ToLowerInvariant() + "_freq"), out var frequency))
                    Settings.CoachFrequencies[coach + "_" + session] = Math.Clamp(frequency, 0, 100);
        Settings.CarloEnabled = Flag("carlo_enabled", Settings.CarloEnabled);
        Settings.FredEnabled = Flag("fred_enabled", Settings.FredEnabled);
        Settings.SpotterEnabled = Flag("max_spotter", Settings.SpotterEnabled);
        Settings.SpotterGlow = Flag("spotter_glow", Get("max_spotter") != null ? Settings.SpotterEnabled : Settings.SpotterGlow);
        Settings.PushToTalkKey = Get("ptt_keyboard_key") ?? Settings.PushToTalkKey;
        Settings.VoiceMode = Get("audio_mode") ?? Settings.VoiceMode;
        if (int.TryParse(Get("ptt_joystick_button"), out var button)) Settings.PushToTalkButton = button >= 0 ? button : null;
        if (Guid.TryParse(Get("ptt_joystick_device"), out var device)) Settings.PushToTalkDevice = device;
        Settings.PushToTalkDeviceName = Get("ptt_joystick_device_name") ?? Settings.PushToTalkDeviceName;
        if (int.TryParse(Get("tts_volume"), out var volume)) Settings.Volume = Math.Clamp(volume / 100f, 0, 2);
        if (int.TryParse(Get("drift_mode"), out var mode) && mode is >= 0 and <= 4) Settings.HudMode = new[] { "Auto", "Race", "Drift", "Destruction", "Rally" }[mode];
    }
    private void SaveCompatiblePreferences()
    {
        void Set(string key, object? value) => Store.SaveCoachSetting("ui_" + key, Convert.ToString(value, CultureInfo.InvariantCulture) ?? "");
        Set("talkback", Settings.TalkBackEnabled.ToString().ToLowerInvariant());
        Set("talk_route", TalkRoutePressRouter.Normalize(Settings.TalkRoute, Settings.TalkBackEnabled));
        Set("voicenote_wake_word", Settings.WakeWordEnabled.ToString().ToLowerInvariant());
        Set("voicenote_use_ptt", Settings.VoiceNoteUsePtt.ToString().ToLowerInvariant()); Set("voicenote_key", Settings.VoiceNoteKey);
        Set("game_chat_key", Settings.GameChatKey);
        Set("auto_sync", Settings.AutoSync); Set("jack_enabled", Settings.JackEnabled); Set("carlo_enabled", Settings.CarloEnabled);
        Set("countdown", Settings.BrakeBeeps ? "beeps" : Settings.JackCountdownEnabled ? "jack" : "off");
        Set("brake_trainer", Settings.BrakeMeter); Set("beep_volume", Math.Clamp(Settings.BeepVolume, 10, 200));
        Set("jack_countdown", Settings.JackCountdownEnabled); Set("jack_brief", Settings.JackBrief);
        Set("jack_cue_shift", Math.Clamp(Settings.JackCueShiftMs, -300, 300));
        foreach (var coach in new[] { "Jack", "Carlo", "Fred" })
            foreach (var session in new[] { "Practice", "Qualify", "Race", "TimeAttack" })
                Set(coach.ToLowerInvariant() + "_" + session.ToLowerInvariant() + "_freq",
                    Math.Clamp(Settings.CoachFrequencies.GetValueOrDefault(coach + "_" + session, 100), 0, 100));
        Set("fred_enabled", Settings.FredEnabled); Set("max_spotter", Settings.SpotterEnabled);
        Set("spotter_glow", Settings.SpotterGlow);
        Set("ptt_keyboard_key", Settings.PushToTalkKey); Set("audio_mode", Settings.VoiceMode);
        Set("ptt_joystick_button", Settings.PushToTalkButton ?? -1); Set("ptt_joystick_device", Settings.PushToTalkDevice);
        Set("ptt_joystick_device_name", Settings.PushToTalkDeviceName); Set("tts_volume", (int)Math.Round(Settings.Volume * 100));
        Set("drift_mode", Array.IndexOf(new[] { "Auto", "Race", "Drift", "Destruction", "Rally" }, Settings.HudMode));
    }
}
