using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services.Desktop;

public sealed partial class LinuxDesktopHost
{
    private readonly DesktopRealRaceContext _realRaceContext = new();
    private sealed record NoteRoute(string Value);
    private CancellationTokenSource _talkBackSession = new();
    private VoiceNoteService? _notes;
    private SpeechRecognizer? _recognizer;
    private WakeWordService? _wake;
    private CancellationTokenSource? _wakeStart;
    private TalkRoutePressRouter? _talkRoutePress;
    private string _radioRoute = "coaches";
    private string _radioConfiguration = "";
    public bool SpeechModelReady => TalkBack.Understands(Settings.Language)
        && _recognizer?.IsInstalled(Settings.Language) == true;
    public bool TalkBackReady => _radioRoute == "coaches" && SpeechModelReady;
    public bool WakeWordListening => _wake?.IsListening == true;
    public string VoiceNoteFolder => Path.Combine(ProfileDirectory, "VoiceNotes");

    // A question can start in the menu as well as during a race. Each session transition invalidates it.
    private void ChangeTalkBackSession()
    {
        _talkBackSession.Cancel(); _talkBackSession.Dispose(); _talkBackSession = new();
    }

    private void ApplyRadioSettings()
    {
        if (!_started || _disposed) return;
        Volatile.Write(ref _radioRoute, TalkRoutePressRouter.Normalize(Settings.TalkRoute, Settings.TalkBackEnabled));
        if (_notes == null)
        {
            var notes = _notes = new VoiceNoteService { OutputFolder = VoiceNoteFolder };
            var recognizer = _recognizer = new SpeechRecognizer { ReleaseAfterUse = true };
            var profile = ProfileToken;
            var noteRoutes = new System.Runtime.CompilerServices.ConditionalWeakTable<VoiceNoteContext, NoteRoute>();
            notes.ContextProvider = () =>
            {
                lock (_state)
                {
                    var frame = Frame;
                    var context = new VoiceNoteContext
                    {
                        Game = GameName, Track = frame?.TrackName ?? "", Car = frame?.CarName ?? "",
                        Session = frame?.SessionState.ToString() ?? "", Lap = frame?.CurrentLap ?? 0,
                        LapDistance = frame?.LapDistance ?? 0, Position = frame?.Position ?? 0, Language = Settings.Language,
                        RecentLines = Messages.TakeLast(6).Select(m => new VoiceNoteLine
                        { At = m.At, Coach = m.Coach, Text = m.Text, SecondsBefore = (DateTime.Now - m.At).TotalSeconds }).ToList(),
                    };
                    noteRoutes.Add(context, new NoteRoute(Volatile.Read(ref _radioRoute)));
                    return context;
                }
            };
            notes.Listener = (samples, rate, context) =>
            {
                var route = context != null && noteRoutes.TryGetValue(context, out var saved) ? saved.Value : "note";
                // The game's own chat: the message, or the yes or no to it (LinuxDesktopHost.GameChat.cs)
                if (route == "game" && context?.WokenBy == null)
                    return profile.IsCancellationRequested ? null : GameChatHeard(recognizer, samples, rate, context?.Language ?? Settings.Language, profile);
                if (profile.IsCancellationRequested || !SpeechModelReady
                    || !TalkRoutePressRouter.ShouldListen(route, context?.WokenBy != null)) return null;
                var language = context?.Language ?? "en";
                var heard = recognizer.Transcribe(samples, rate, language);
                if (context?.WokenBy is { } coach)
                {
                    var rest = TalkBack.WithoutWakePhrase(heard, coach, language);
                    heard = TalkBack.CoachSpokenTo(rest, language) == null ? coach + ", " + rest : rest;
                }
                if (profile.IsCancellationRequested || string.IsNullOrWhiteSpace(heard)) return null;
                string? answer;
                lock (_state) { if (profile.IsCancellationRequested) return null; answer = AnswerRadio(heard, context); }
                return new VoiceNoteHeard(heard, answer);
            };
            notes.OnSaved += (_, result) => { lock (_state) if (!profile.IsCancellationRequested && !_disposed)
                AddMessage("PitCrew", L.Get("ui.voicenote.saved", (int)Math.Round(result.Length.TotalSeconds))); };
            notes.OnSilent += (_, device) => { lock (_state) if (!profile.IsCancellationRequested && !_disposed) AddMessage("PitCrew", L.Get("ui.voicenote.silent", device)); };
            recognizer.OnDiagnostic += Log;
            var voice = _voice;
            var router = _talkRoutePress = new TalkRoutePressRouter(
                () => Volatile.Read(ref _radioRoute), () => voice.CurrentChannelId.HasValue,
                voice.NoteButtonTalk, () => _ = Task.Run(() =>
                {
                    lock (_state) if (!profile.IsCancellationRequested && !_disposed)
                        AddMessage("PitCrew", L.Get("ui.talk_route.no_voice_chat"));
                    if (!profile.IsCancellationRequested) Notify();
                }));
            notes.RouteButton = pressed =>
            {
                var decision = router.Decide(pressed);
                return TalkRoutePressRouter.ForNoteButton(decision, pressed,
                    (context, route) => { noteRoutes.Remove(context); noteRoutes.Add(context, new NoteRoute(route)); });
            };
            notes.Start();
            _voice.Ptt.OnPttStateChanged += (_, pressed) =>
            {
                if (profile.IsCancellationRequested) return;
                if (!pressed || Settings.VoiceNoteUsePtt && !_voice.CurrentChannelId.HasValue) notes.SetPressed(pressed);
            };
        }
        _notes.InputDevice = Settings.InputDevice; _notes.InputDeviceName = Settings.InputDeviceName;
        _notes.BeepDevice = Settings.OutputDevice;
        _notes.Button.SetKeyboardKeyByName(Settings.VoiceNoteKey);
        var configuration = $"{Settings.Language}|{Settings.InputDevice}|{Settings.InputDeviceName}|{Settings.WakeWordEnabled}|{SpeechModelReady}";
        if (_radioConfiguration == configuration) return;
        _radioConfiguration = configuration;
        _wakeStart?.Cancel(); _wakeStart?.Dispose(); _wakeStart = null;
        _wake?.Dispose(); _wake = null;
        var folder = Path.Combine(Tts.ModelsPath, WakeWordService.FolderName);
        if (!Settings.WakeWordEnabled || !SpeechModelReady || !WakeWordService.IsInstalled(folder)) return;
        var wake = _wake = new WakeWordService(_notes, folder)
        {
            CoachSpeech = () => (Tts.IsSpeaking, Tts.SecondsSinceSpeechEnded),
            InputDevice = Settings.InputDevice, InputDeviceName = Settings.InputDeviceName,
        };
        var start = _wakeStart = CancellationTokenSource.CreateLinkedTokenSource(ProfileToken, _lifetime.Token);
        var token = start.Token;
        QueueWork(() => { wake.Start(token); return Task.CompletedTask; });
    }

    public async Task<bool> DownloadSpeechModelAsync(IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        SpeechRecognizer recognizer; string language; CancellationToken profile;
        lock (_state) { ApplyRadioSettings(); recognizer = _recognizer ?? throw new InvalidOperationException(); language = Settings.Language; profile = ProfileToken; }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(profile, cancellationToken, _lifetime.Token);
        var ok = await recognizer.DownloadAsync(language, progress, linked.Token);
        lock (_state) { linked.Token.ThrowIfCancellationRequested(); _radioConfiguration = ""; ApplyRadioSettings(); }
        Notify(); return ok;
    }
    public string? SubmitRadioText(string text)
    {
        lock (_state) return AnswerRadio(text, _notes?.ContextProvider?.Invoke());
    }
    private string? AnswerRadio(string heard, VoiceNoteContext? context)
    {
        var request = TalkBack.Understand(heard, Settings.Language);
        if (request == null)
        {
            var coach = TalkBack.AiQuestion(heard, Settings.Language);
            if (coach != null && Ai.TalkBackAi && Ai.IsConfigured)
            {
                var token = ProfileToken; var ai = Ai; var engine = Engine; var language = Settings.Language; var api = _api;
                var path = Store.GetDatabasePath(); var sessionId = CurrentSessionId; var question = L.Get("chat.radio_question", heard);
                var session = _talkBackSession.Token;
                QueueWork(async () =>
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, session, _lifetime.Token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(45));
                    using var read = LocalTelemetryStore.OpenForReading(path);
                    var tools = new Ai.CoachTools(read).For(coach, sessionId);
                    var realRace = OfflineMode ? null : await _realRaceContext.GetAsync(api, token, coach, heard, language, timeout.Token);
                    lock (_state)
                        if (_disposed || timeout.IsCancellationRequested || token != ProfileToken || !ReferenceEquals(api, _api)
                            || !ReferenceEquals(ai, Ai) || !ReferenceEquals(engine, Engine) || Settings.Language != language
                            || CurrentSessionId != sessionId) return;
                    var answer = await ai.ChatWithToolsAsync(coach, question, tools,
                        answerTokens: 160, lang: language, context: realRace, ct: timeout.Token, remember: false);
                    lock (_state) if (!_disposed && !timeout.IsCancellationRequested && token == ProfileToken && ReferenceEquals(api, _api)
                        && ReferenceEquals(ai, Ai) && ReferenceEquals(engine, Engine) && Settings.Language == language
                        && CurrentSessionId == sessionId && !answer.Failed)
                        engine.SayAnswer(TalkBack.FirstSentences(answer.Text, 2), coach);
                });
                return coach;
            }
            return null;
        }
        var lines = context?.RecentLines ?? [];
        if (request.Ask == TalkBackAsk.RaceStatus || request.Ask is TalkBackAsk.Leader or TalkBackAsk.FastestLap && request.Coach == "Fred")
            return Engine.AskFred(request);
        if (TalkBack.ForJack(request.Ask) && request.Ask != TalkBackAsk.Gear) return Engine.AskJack(request);
        if (request.Ask == TalkBackAsk.MuteThat) return Engine.MuteLast(request.Coach);
        if (TalkBack.IsReaction(request.Ask)) return Engine.React(request, lines.LastOrDefault()?.Coach ?? "");
        if (request.ForCarlo) return Engine.AnswerQuestion(request.Ask);
        if (request.Ask == TalkBackAsk.SetupFact && request.Setup is { } setup) return Engine.TellSetup(setup);
        if (request.Ask == TalkBackAsk.RaceInfo && request.Race is { } race)
        { race.ApplyTo(_racePlan); SetRacePlan(_racePlan); return Engine.ConfirmRaceInfo(race); }
        if (request.Ask is TalkBackAsk.Corner or TalkBackAsk.Traffic or TalkBackAsk.NoTraffic or TalkBackAsk.Gear) return Engine.TellJack(request);
        if (request.Ask == TalkBackAsk.Repeat)
        {
            var line = lines.LastOrDefault(l => request.Coach.Length == 0 || request.Coach == l.Coach);
            return line != null && Engine.SayAgain(line.Coach, line.Text) ? line.Coach : null;
        }
        if (request.Ask == TalkBackAsk.Quiet)
            return Engine.SetQuiet(request.Everyone || request.Coach.Length == 0 ? ["Jack", "Carlo", "Fred"] : [request.Coach], true);
        if (request.Ask == TalkBackAsk.TalkAgain)
            return Engine.SetQuiet(request.Coach.Length > 0 && !request.Everyone ? [request.Coach] : Engine.QuietCoaches(), false);
        return null;
    }

    private void StopRadio()
    {
        _wakeStart?.Cancel(); _wakeStart?.Dispose(); _wakeStart = null;
        _wake?.Dispose(); _wake = null;
        _talkRoutePress?.Dispose(); _talkRoutePress = null;
        _notes?.Dispose(); _notes = null;
        _recognizer?.Dispose(); _recognizer = null;
        _radioConfiguration = "";
    }
}
