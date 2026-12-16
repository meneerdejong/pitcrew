using System.Collections.Concurrent;
using System.Text.Json;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services.Desktop;

public sealed record DesktopCoachLine(DateTime At, string Coach, string Text);

/// <summary>The native desktop lifecycle. The Windows application keeps its existing host and UI.</summary>
public sealed partial class LinuxDesktopHost : IAsyncDisposable, SessionHost.IHooks, SessionRecorder.IHooks
{
    private readonly object _state = new();
    private readonly SemaphoreSlim _accounts = new(1, 1);
    private readonly ProfileSyncGate _sync = new();
    private readonly Func<PitCrewApiClient> _apiFactory;
    private readonly Func<PitCrewApiClient, string, Task> _saveCredentials;
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _login;
    private readonly ConcurrentQueue<DesktopCoachLine> _messages = new();
    private readonly ConcurrentDictionary<int, Task> _background = new();
    private int _workId;
    private readonly Dictionary<string, ITelemetryReader> _readers = new();
    private ParticipantTracker _participants = new();
    private readonly Dictionary<string, string> _context = new();
    private readonly ScreenshotService _screenshots = new();
    private CornerDetectionService _corners = null!;
    private CornerAnalysisEngine _cornerAnalysis = null!;
    private RaceDataSummarizer _summary;
    private SessionHost _host = null!;
    private SessionRecorder _recorder;
    private DesktopModeController _modes = null!;
    private PitCrewApiClient _api;
    private VoiceChatManager _voice = new();
    private OfflineCoachingService _offline = null!;
    private Task? _loop, _startup;
    private long _accountGeneration;
    private bool _deferredAnonymous;
    private bool _started;
    private bool _disposed;
    private string _profile = "";
    private string _profileDirectory = "";
    private string _currentGame = "";
    private readonly bool _autoChampionshipSync;
    private TelemetryData? _frame;
    private ITelemetryReader? _activeReader;
    private int _appliedInput = int.MinValue, _appliedOutput = int.MinValue;
    private string? _appliedVoiceMode;

    public event Action? Changed;
    public event Action<TelemetryData>? FrameAvailable;
    public event Action<DesktopCoachLine>? CoachMessage;
    public event Action<string>? Diagnostic;

    public string DataRoot { get; }
    public bool OfflineMode { get; }
    public CancellationToken ProfileToken => _sync.ProfileToken;
    public string ProfileName => _profile;
    public string ProfileDirectory => _profileDirectory;
    public string CurrentGame => _currentGame;
    public TelemetryData? Frame => _frame;
    public bool IsRecording => _recorder.SessionId > 0;
    public int CurrentSessionId => _recorder.SessionId;
    public int RecordedFrames => _recorder.RecordCount;
    public PitCrewApiClient Api => _api;
    public VoiceChatManager Voice => _voice;
    public LocalTelemetryStore Store { get; private set; } = new();
    public TtsService Tts { get; } = new();
    public ResponseManager Responses { get; } = new();
    public CoachingEngine Engine { get; private set; } = null!;
    public DesktopModeSnapshot ModeSnapshot { get { lock (_state) return _modes.Snapshot; } }
    public AiChatService Ai { get; private set; } = new();
    public VoiceManagerService Voices { get; } = new();
    public LinuxDesktopSettings Settings { get; private set; } = new();
    public IReadOnlyList<DesktopCoachLine> Messages => _messages.ToArray();

    public void SetReplayViewing(bool enabled)
    {
        lock (_state) Engine.SetReplayViewing(enabled);
        Notify();
    }
    public static IReadOnlyList<string> SupportedGames { get; } = ["Auto", "AMS2", "AC", "ACC", "LMU", "RR", "BNG", "DR2", "RBR", "ACR", "ACE"];

    public LinuxDesktopHost(string? dataRoot = null, bool offline = false, Func<PitCrewApiClient>? apiFactory = null,
        Func<PitCrewApiClient, string, Task>? saveCredentials = null, TimeSpan? retentionDelay = null, bool autoChampionshipSync = true)
    {
        OfflineMode = offline;
        _autoChampionshipSync = autoChampionshipSync;
        _retentionDelay = retentionDelay ?? TimeSpan.FromSeconds(20);
        DataRoot = Path.GetFullPath(dataRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PitCrew"));
        var newRoot = !Directory.Exists(DataRoot);
        Directory.CreateDirectory(DataRoot);
        if (newRoot) Restrict(DataRoot, directory: true);
        _apiFactory = apiFactory ?? (() => new PitCrewApiClient(offline ? new OfflineHandler() : null));
        _saveCredentials = saveCredentials ?? ((api, path) => api.SaveCredentialsAsync(path));
        _api = NewApi();
        _recorder = new SessionRecorder(Store, () => _activeReader?.GameName ?? _currentGame, this);
        _summary = new RaceDataSummarizer(Store);
        Tts.OnDiagnostic += (_, message) => Log(message, "tts");
        lock (_state) OpenProfile("");
        LoadServerCoachTextCache();
        AudioDevices.SoundAvailabilityChanged += OnSoundAvailability;
    }

    private void OnSoundAvailability(bool available)
    {
        lock (_state)
        {
            if (_disposed) return;
            AddMessage("PitCrew", L.Get(available ? "ui.sound.back" : "ui.sound.stalled"));
        }
        Notify();
    }

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        lock (_state)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_startup != null && (!_startup.IsCompleted || _started)) return _startup;
            return _startup = Task.Run(() => StartCoreAsync(cancellationToken), _lifetime.Token);
        }
    }

    private async Task StartCoreAsync(CancellationToken cancellationToken)
    {
        using var start = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var token = start.Token;
        await _accounts.WaitAsync(token);
        lock (_state) _started = true;
        try
        {
            token.ThrowIfCancellationRequested();
            var pointer = Path.Combine(DataRoot, "active-profile.json");
            if (File.Exists(pointer))
            {
                var name = JsonSerializer.Deserialize<string>(await File.ReadAllTextAsync(pointer, token));
                if (!string.IsNullOrWhiteSpace(name))
                {
                    var candidate = NewApi();
                    var folder = ResolveProfile(name);
                    if (await candidate.LoadCredentialsAsync(Path.Combine(folder, "credentials.json")))
                    {
                        lock (_state) { token.ThrowIfCancellationRequested(); Adopt(candidate, candidate.Username ?? name); }
                    }
                    else candidate.Dispose();
                }
            }
            token.ThrowIfCancellationRequested();
            await Task.Run(() => Tts.Initialize(AppContext.BaseDirectory, Path.Combine(DataRoot, "Voices")), token);
            lock (_state)
            {
                token.ThrowIfCancellationRequested();
                Voices.Initialize(Tts.VoicesPath, Tts.LegacyVoicesPaths);
                _radioConfiguration = "";
                ApplySettings();
                BuildReaders();
                _loop = Task.Run(ReadLoopAsync, _lifetime.Token);
                QueueWelcome();
                StartGameDucker();
            }
            if (_api.IsLoggedIn && !OfflineMode)
            {
                var voice = _voice; var profile = ProfileToken;
                QueueWork(async () => { if (!profile.IsCancellationRequested) await voice.ConnectSignalingAsync(); });
                QueueChampionshipSync();
                QueueServerCoachTexts();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { lock (_state) _started = false; throw; }
        catch (Exception error)
        {
            lock (_state) { if (_loop == null) { _started = false; foreach (var reader in _readers.Values) reader.Dispose(); _readers.Clear(); } }
            Log(error.Message); throw;
        }
        finally { _accounts.Release(); }
        Notify();
    }

    public void UpdateSettings(Action<LinuxDesktopSettings> change)
    {
        lock (_state) UpdateSettings(ProfileToken, change);
    }

    public bool UpdateSettings(CancellationToken expectedProfile, Action<LinuxDesktopSettings> change)
    {
        lock (_state)
        {
            if (_disposed || expectedProfile.IsCancellationRequested || expectedProfile != ProfileToken) return false;
            var previousLanguage = Settings.Language;
            change(Settings);
            ApplySettings();
            WriteJson(Path.Combine(_profileDirectory, "desktop_settings.json"), Settings);
            SaveCompatiblePreferences();
            if (previousLanguage != Settings.Language) QueueServerCoachTexts();
        }
        Notify();
        return true;
    }

    private void ApplySettings()
    {
        ApplyGameFolders();
        if (!new[] { "en", "nl", "de", "fr", "es", "it", "pl", "ko", "ru", "pt", "ja" }.Contains(Settings.Language)) Settings.Language = "en";
        LocalizationService.Instance.SetLanguage(Settings.Language);
        Responses.SetLanguage(Settings.Language);
        Tts.Language = Settings.Language;
        Tts.Volume = Math.Clamp(Settings.Volume, 0, 2);
        Settings.InputDevice = ResolveDevice(Settings.InputDeviceName, Settings.InputDevice, true);
        Settings.OutputDevice = ResolveDevice(Settings.OutputDeviceName, Settings.OutputDevice, false);
        Tts.DeviceNumber = Settings.OutputDevice;
        _cues.Volume = Tts.Volume;
        if (_gameDucker != null) { _gameDucker.Enabled = Settings.DuckGame; _gameDucker.Depth = Math.Clamp(Settings.DuckDepth, 20, 90) / 100f; }
        Engine.TtsEnabled = Settings.VoicesEnabled;
        Engine.JackEnabled = Settings.JackEnabled;
        Engine.CornerCountdownEnabled = Settings.JackCountdownEnabled && !Settings.BrakeBeeps;
        Engine.BrakeBeepVolume = (Settings.BeepVolume = Math.Clamp(Settings.BeepVolume, 10, 200)) / 100f;
        // Only when it changes: switching it stops the beeps that are sounding
        if (Engine.BrakeTrainerSound != Settings.BrakeBeeps) Engine.BrakeTrainerSound = Settings.BrakeBeeps;
        if (Engine.BrakeTrainerEnabled != (Settings.BrakeMeter || Settings.BrakeBeeps)) Engine.BrakeTrainerEnabled = Settings.BrakeMeter || Settings.BrakeBeeps;
        Engine.CornerBriefEnabled = Settings.JackBrief;
        Engine.CornerCueShiftMs = Settings.JackCueShiftMs = Math.Clamp(Settings.JackCueShiftMs, -300, 300);
        foreach (var coach in new[] { "Jack", "Carlo", "Fred" })
            foreach (var session in new[] { "Practice", "Qualify", "Race", "TimeAttack" })
                Engine.SetSessionFrequency(coach, session, Settings.CoachFrequencies.GetValueOrDefault(coach + "_" + session, 100));
        Engine.CarloEnabled = Settings.CarloEnabled;
        Engine.FredEnabled = Settings.FredEnabled;
        Engine.SpotterEnabled = Settings.SpotterEnabled || Settings.SpotterGlow;
        Engine.SpotterSpoken = Settings.SpotterEnabled;
        if (_appliedInput != Settings.InputDevice) { _voice.Capture.SetInputDevice(Settings.InputDevice); _appliedInput = Settings.InputDevice; }
        if (_appliedOutput != Settings.OutputDevice) { _voice.Playback.SetOutputDevice(Settings.OutputDevice); _appliedOutput = Settings.OutputDevice; }
        _voice.Ptt.SetKeyboardKeyByName(Settings.PushToTalkKey);
        _voice.Ptt.SetJoystickButton(Settings.PushToTalkButton, Settings.PushToTalkDevice, Settings.PushToTalkDeviceName);
        if (_appliedVoiceMode != Settings.VoiceMode)
        {
            var mode = Enum.TryParse<AudioMode>(Settings.VoiceMode, true, out var selected) ? selected
                : (Settings.VoiceMode.Equals("openmic", StringComparison.OrdinalIgnoreCase) || Settings.VoiceMode.Equals("open", StringComparison.OrdinalIgnoreCase)) ? AudioMode.OpenMic : AudioMode.PushToTalk;
            _voice.SetAudioMode(mode);
            _appliedVoiceMode = Settings.VoiceMode;
        }
        LoadCoachPrompts();
        ApplyRadioSettings();
        ApplyCloudVoices();
        foreach (var coach in new[] { "Jack", "Carlo", "Fred" })
        {
            var model = Settings.CoachVoices.GetValueOrDefault(coach) ?? TtsService.DefaultVoiceFor(coach);
            Tts.SetCoachVoice(coach, model, Settings.CoachSpeeds.GetValueOrDefault(coach, coach == "Carlo" ? 1.1f : coach == "Fred" ? 1.2f : 1f));
            Tts.Voices[coach].Pitch = Settings.CoachPitches.GetValueOrDefault(coach, 1f);
        }
    }

    public async Task<LoginResult> LoginAsync(string username, string password, CancellationToken cancellationToken = default)
    {
        lock (_state) if (IsRecording) return new LoginResult { Error = L.Get("ui.account.finish_recording") };
        CancellationTokenSource request;
        CancellationToken requestToken;
        long generation;
        lock (_state)
        {
            _login?.Cancel();
            _login = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
            request = _login;
            requestToken = request.Token;
            generation = ++_accountGeneration;
        }
        PitCrewApiClient? candidate = null;
        AiChatService? candidateAi = null;
        string? stagedCredentials = null;
        bool acquired = false;
        try
        {
            await _accounts.WaitAsync(requestToken);
            acquired = true;
            candidate = NewApi();
            var result = await candidate.LoginAsync(username, password, requestToken);
            requestToken.ThrowIfCancellationRequested();
            if (!result.Success) return result;
            var name = candidate.Username ?? username;
            string path;
            lock (_state) { requestToken.ThrowIfCancellationRequested(); path = ResolveProfile(name); }
            var newDirectory = !Directory.Exists(path); Directory.CreateDirectory(path);
            if (newDirectory) Restrict(path, directory: true);
            candidateAi = new AiChatService();
            await candidateAi.LoadSettingsAsync(Path.Combine(path, "ai_settings.json"), requestToken);
            requestToken.ThrowIfCancellationRequested();
            stagedCredentials = Path.Combine(path, ".credentials-" + Guid.NewGuid().ToString("N") + ".tmp");
            await _saveCredentials(candidate, stagedCredentials);
            requestToken.ThrowIfCancellationRequested();
            Restrict(stagedCredentials);
            lock (_state)
            {
                requestToken.ThrowIfCancellationRequested();
                if (generation != _accountGeneration || IsRecording || _disposed) throw new OperationCanceledException(requestToken);
                // No identity becomes active until its settings and complete credentials are ready.
                File.Move(stagedCredentials, Path.Combine(path, "credentials.json"), overwrite: true);
                stagedCredentials = null;
                var promotedApi = candidate; var promotedAi = candidateAi;
                candidate = null; candidateAi = null;
                Adopt(promotedApi, name, promotedAi);
                RestoreCoachVoices();
                if (!OfflineMode)
                {
                    var voice = _voice; var profile = ProfileToken;
                    QueueWork(async () => { if (!profile.IsCancellationRequested) await voice.ConnectSignalingAsync(); });
                    QueueChampionshipSync();
                    QueueServerCoachTexts();
                }
            }
            Notify();
            return result;
        }
        finally
        {
            candidate?.Dispose(); candidateAi?.Dispose();
            try
            {
                if (stagedCredentials != null && File.Exists(stagedCredentials))
                    try { File.Delete(stagedCredentials); } catch (IOException error) { Log(error.Message); }
                lock (_state) if (ReferenceEquals(_login, request)) _login = null;
            }
            finally { if (acquired) _accounts.Release(); request.Dispose(); }
        }
    }

    public async Task LogoutAsync()
    {
        PitCrewApiClient closingApi;
        lock (_state)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (IsRecording) throw new InvalidOperationException(L.Get("ui.account.finish_recording"));
            closingApi = _api;
            InvalidateIdentity();
        }
        await _accounts.WaitAsync();
        try { lock (_state)
        {
            if (_disposed || !ReferenceEquals(closingApi, _api)) return;
            _api.Logout();
            DeleteCredentials();
            Adopt(NewApi(), "");
        } }
        finally { _accounts.Release(); }
        Notify();
    }

    private void OnExpired(PitCrewApiClient api)
    {
        lock (_state)
        {
            if (_disposed || !ReferenceEquals(api, _api)) return;
            InvalidateIdentity();
            DeleteCredentials();
            if (IsRecording) _deferredAnonymous = true;
            else Adopt(NewApi(), "");
            AddMessage("PitCrew", L.Get("ui.sync.session_expired"));
            Notify();
        }
    }

    private void InvalidateIdentity()
    {
        ++_accountGeneration;
        Engine.TtsEnabled = false;
        StopRadio();
        _login?.Cancel();
        _sync.ChangeProfile();
        _voice.StopForIdentityChange();
        Tts.Stop();
        Ai.ResetProfileSettings();
        ApplyCloudVoices();
    }

    private PitCrewApiClient NewApi()
    {
        var api = _apiFactory();
        api.OnTokenExpired += (_, _) => OnExpired(api);
        api.OnAccountGone += (_, _) => OnExpired(api);
        return api;
    }

    private void Adopt(PitCrewApiClient candidate, string name, AiChatService? preparedAi = null)
    {
        PreparedProfile? prepared = null;
        var previousProfile = _profile;
        bool pointerPublished = false;
        try
        {
            prepared = PrepareProfile(name);
            WriteJson(Path.Combine(DataRoot, "active-profile.json"), name);
            pointerPublished = true;
            var debugFile = CloseDebugRecording();
            _modes.FinishRuns();
            Championship.StopSession();
            _modes.Dispose();
            StopRadio();
            _cues.StopAll();
            Engine.TtsEnabled = false;
            _sync.ChangeProfile();
            _voice.StopForIdentityChange();
            _voice.Dispose();
            _voice = new VoiceChatManager();
            _appliedInput = _appliedOutput = int.MinValue;
            _appliedVoiceMode = null;
            var previous = _api;
            _api = candidate;
            if (!ReferenceEquals(previous, candidate)) previous.Dispose();
            Ai.ResetProfileSettings();
            Ai.Dispose();
            Ai = preparedAi ?? new AiChatService();
            OpenProfile(name, prepared);
            prepared = null;
            if (debugFile != null) AddMessage("PitCrew", L.Get("ui.debug.saved", Path.GetFileName(debugFile), Path.GetDirectoryName(debugFile) ?? ""));
            if (_api.IsLoggedIn) _voice.Initialize(_api);
            RebuildSessionHost();
        }
        catch
        {
            if (prepared != null && !ReferenceEquals(prepared.Store, Store)) prepared.Store.Dispose();
            if (!ReferenceEquals(candidate, _api))
            {
                candidate.Dispose();
                if (pointerPublished)
                    try { WriteJson(Path.Combine(DataRoot, "active-profile.json"), previousProfile); } catch (IOException error) { Log(error.Message); }
            }
            if (preparedAi != null && !ReferenceEquals(preparedAi, Ai)) preparedAi.Dispose();
            throw;
        }
    }

    private sealed record PreparedProfile(string Directory, LocalTelemetryStore Store, LinuxDesktopSettings Settings, string? AiJson);
    private PreparedProfile PrepareProfile(string name)
    {
        var path = ResolveProfile(name);
        bool newDirectory = !Directory.Exists(path); Directory.CreateDirectory(path);
        if (newDirectory) Restrict(path, directory: true);
        var settings = Path.Combine(path, "desktop_settings.json");
        LinuxDesktopSettings preferences;
        if (Directory.Exists(settings)) throw new IOException("The PitCrew settings path is a directory");
        try { preferences = File.Exists(settings) ? JsonSerializer.Deserialize<LinuxDesktopSettings>(File.ReadAllText(settings)) ?? new() : new(); }
        catch (JsonException) { preferences = new(); }
        preferences.Language ??= "en"; preferences.Game ??= "Auto"; preferences.HudMode ??= "Auto";
        preferences.VoiceMode ??= "ptt"; preferences.PushToTalkKey ??= "V"; preferences.VoiceNoteKey ??= "";
        preferences.CoachFrequencies ??= new(StringComparer.Ordinal);
        preferences.CoachVoices ??= new(StringComparer.Ordinal); preferences.CoachSpeeds ??= new(StringComparer.Ordinal);
        preferences.CoachPitches ??= new(StringComparer.Ordinal); preferences.GameFolders ??= new(StringComparer.Ordinal);
        var aiPath = Path.Combine(path, "ai_settings.json");
        var aiJson = File.Exists(aiPath) ? File.ReadAllText(aiPath) : null;
        var store = new LocalTelemetryStore();
        try
        {
            if (!store.Initialize(path)) throw new IOException("Unable to open the PitCrew profile database");
            return new(path, store, preferences, aiJson);
        }
        catch { store.Dispose(); throw; }
    }

    private void OpenProfile(string name, PreparedProfile? prepared = null)
    {
        prepared ??= PrepareProfile(name);
        var previousStore = Store;
        var previousRecorder = _recorder;
        Store = prepared.Store;
        _recorder = new SessionRecorder(Store, () => _activeReader?.GameName ?? _currentGame, this)
        {
            UtcNow = previousRecorder.UtcNow, Now = previousRecorder.Now,
            CanStartSession = () => !_deferredAnonymous,
            NextSessionMayStartInMenu = previousRecorder.NextSessionMayStartInMenu,
        };
        previousStore.Dispose();
        _profile = name;
        _profileDirectory = prepared.Directory;
        Settings = prepared.Settings;
        if (prepared.AiJson != null) Ai.RestoreSettingsJson(prepared.AiJson);
        _messages.Clear(); _cornerCoachSent.Clear(); _context.Clear(); _frame = null;
        _summary = new RaceDataSummarizer(Store);
        InitializeCoaches();
        _offline = new OfflineCoachingService(Store, Ai, null, _api);
        LoadCompatiblePreferences(); LoadCoachPreferences(); RestoreCoachVoices();
        LinuxCoachTexts.Load(Store, Responses);
        RebuildSessionHost();
        StartRetention();
    }

    private void RebuildSessionHost() => _host = new SessionHost(this, _recorder, Engine, _participants,
        _corners, _cornerAnalysis, _voice, _summary, Ai, _context);

    private string ResolveProfile(string name)
    {
        var users = Path.Combine(DataRoot, "Users");
        var path = Path.GetFullPath(string.IsNullOrWhiteSpace(name) ? Path.Combine(DataRoot, "Anonymous")
            : Path.Combine(users, UserFolders.FolderName(name, users)));
        if (!path.StartsWith(DataRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new IOException("Invalid PitCrew profile path");
        return path;
    }

    private void DeleteCredentials()
    {
        var file = Path.Combine(_profileDirectory, "credentials.json");
        if (File.Exists(file)) File.Delete(file);
        WriteJson(Path.Combine(DataRoot, "active-profile.json"), "");
    }

    public IReadOnlyList<SessionInfo> GetSessions() { lock (_state) return Store.GetAllSessions(); }
    public IReadOnlyList<SyncLapTime> GetLaps(int sessionId) { lock (_state) return Store.GetLapTimesForSession(sessionId); }
    public SyncStats GetSyncStats() { lock (_state) return Store.GetSyncStats(); }
    public Task<CoachingResult> ReportAsync(int sessionId, string coach, bool useAi = false)
    {
        OfflineCoachingService service;
        lock (_state) service = _offline;
        return service.ReportAsync(sessionId, coach, useAi);
    }
    public Task<SetupAdviceResult?> SetupAdviceAsync(int sessionId)
    {
        OfflineCoachingService service;
        lock (_state) service = _offline;
        return service.SetupAdviceAsync(sessionId);
    }
    public Task<string> ChatAsync(string coach, string message)
    {
        lock (_state) return Ai.ChatAsync(coach, message, _context.GetValueOrDefault(coach), Settings.Language);
    }
    public Task<string> ChatAsync(CancellationToken expectedProfile, string coach, string message)
    {
        lock (_state) return _disposed || expectedProfile.IsCancellationRequested || expectedProfile != ProfileToken
            ? Task.FromResult("") : Ai.ChatAsync(coach, message, _context.GetValueOrDefault(coach), Settings.Language);
    }
    /// <summary>Capture an owned service or change a synchronous controller while the profile cannot change.</summary>
    public bool UseProfile(CancellationToken expectedProfile, Action<LinuxDesktopHost> action)
    {
        lock (_state)
        {
            if (_disposed || expectedProfile.IsCancellationRequested || expectedProfile != ProfileToken) return false;
            action(this); return true;
        }
    }
    public Task SaveAiSettingsAsync()
    {
        lock (_state) return Ai.SaveSettingsAsync(Path.Combine(_profileDirectory, "ai_settings.json"));
    }
    public Task<bool> UpdateAiSettingsAsync(CancellationToken expectedProfile, Action<AiChatService> change)
    {
        lock (_state)
        {
            if (_disposed || expectedProfile.IsCancellationRequested || expectedProfile != ProfileToken) return Task.FromResult(false);
            change(Ai);
            ApplyCloudVoices();
            return SaveOwnedAsync(Ai, Path.Combine(_profileDirectory, "ai_settings.json"), expectedProfile);
        }
        static async Task<bool> SaveOwnedAsync(AiChatService ai, string path, CancellationToken profile)
        { await ai.SaveSettingsAsync(path); return !profile.IsCancellationRequested; }
    }
    public Task<IReadOnlyList<string>> FetchAiModelsAsync(CancellationToken expectedProfile, string provider, string? key,
        string? url, CancellationToken cancellationToken = default)
    {
        lock (_state)
        {
            if (_disposed || expectedProfile.IsCancellationRequested || expectedProfile != ProfileToken)
                return Task.FromResult<IReadOnlyList<string>>([]);
            return Ai.FetchModelsAsync(provider, key, url, cancellationToken);
        }
    }
    public bool SetCoachPrompt(CancellationToken expectedProfile, string coach, string prompt)
    {
        lock (_state)
        {
            if (_disposed || expectedProfile.IsCancellationRequested || expectedProfile != ProfileToken) return false;
            SetCoachPrompt(coach, prompt); return true;
        }
    }
    public void SetCoachPrompt(string coach, string prompt)
    {
        lock (_state) { Store.SaveCoachSetting(PromptKey(coach), prompt); Ai.SetCustomPrompt(coach, prompt); }
    }
    private string PromptKey(string coach) => coach.ToLowerInvariant() + "_system_prompt" + (Settings.Language == "nl" ? "" : "_" + Settings.Language);
    private void LoadCoachPrompts()
    {
        foreach (var coach in new[] { "Jack", "Carlo", "Fred" })
            Ai.SetCustomPrompt(coach, Store.GetCoachSetting(PromptKey(coach)) ?? Store.GetCoachSetting(coach + "_system_prompt") ?? "");
    }
    public string GetCoachPrompt(string coach) { lock (_state) return Ai.GetPrompt(coach, Settings.Language); }
    public Task ConnectVoiceAsync() { lock (_state) return _api.IsLoggedIn ? _voice.ConnectSignalingAsync() : Task.CompletedTask; }

    private void AddMessage(string coach, string message)
    {
        var entry = new DesktopCoachLine(DateTime.Now, coach, message);
        RecordDebugEvent("coach", message);
        _messages.Enqueue(entry);
        while (_messages.Count > 300) _messages.TryDequeue(out _);
        CoachMessage?.Invoke(entry);
    }
    private void Notify() { if (!_disposed) Changed?.Invoke(); }
    private void Log(string message) => Log(message, "action");
    private void Log(string message, string kind)
    {
        var clean = LogRedactor.RedactSecrets(message);
        RecordDebugEvent(kind, clean);
        Diagnostic?.Invoke(clean);
    }

    private void QueueWork(Func<Task> action)
    {
        var id = Interlocked.Increment(ref _workId);
        var profile = ProfileToken;
        var task = Task.Run(async () =>
        {
            try { await action(); }
            catch (OperationCanceledException) { }
            catch (Exception error) { lock (_state) if (!profile.IsCancellationRequested && !_disposed) Log(error.Message); }
        });
        _background[id] = task;
        _ = task.ContinueWith(_ => _background.TryRemove(id, out var ignored), TaskScheduler.Default);
    }

    private static void Restrict(string path, bool directory = false)
    {
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, directory
            ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            : UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }
    private static void WriteJson<T>(string path, T value)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true }));
            Restrict(temporary);
            File.Move(temporary, path, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    private sealed class OfflineHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Network disabled for the isolated desktop test");
    }
}
