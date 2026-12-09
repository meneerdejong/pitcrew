using System.Diagnostics;
using PitCrewSharp.Core.Models;

namespace PitCrewSharp.Services;

/// <summary>
/// A telemetry frame through everything that doesn't need a screen, in the order the app's timer always did it: the verdict
/// on the frame, Max the spotter, the coaches' modes, the recording and the session (SessionRecorder), the field, the
/// coaches' analysis, corner detection, the voice-chat race, the AI coaches' context, the setup and the frame itself.
///
/// Moved out of MainWindow as it was (Docs/LINUX-SUPPORT.md, stage 1, slice 2). What is still the window's comes back
/// through <see cref="IHooks"/> at its moment: the screen (HUD, pedals, VR overlay, dashboard, title), and for now the
/// logic that lives in the window's partial files (corner weather, the AC proximity source, the drift/destruction/rally
/// modes, the AI laps, the championship, the delta), which later slices move here one at a time.
/// </summary>
public sealed class SessionHost
{
    /// <summary>The window's part of a frame, in the order it ran.</summary>
    public interface IHooks
    {
        /// <summary>First, for every frame: the app's own bookkeeping (when the last frame came, the corner weather).</summary>
        void FrameArrived(TelemetryData t);

        /// <summary>After the spotter: the HUD, the pedal graph, the VR overlay.</summary>
        void Show(TelemetryData t);

        /// <summary>The HUD mode as the coaches need it, read before the session work.</summary>
        bool DriftMode();
        bool DestructionMode();
        bool RallyMode();

        /// <summary>Before the session work: the drift data source (the AC app must see that we listen).</summary>
        void BeforeSession(TelemetryData t);

        /// <summary>The voices on or off, at the start of the session work.</summary>
        bool VoicesOn();

        /// <summary>A replay or another car on screen: no session work this tick.</summary>
        void OtherCarFrame(TelemetryData t);

        /// <summary>The recording took the frame: the delta, the live dashboard.</summary>
        void SessionFrame(TelemetryData t);

        /// <summary>The field was updated (the AI laps).</summary>
        void FieldUpdated(TelemetryData t);

        /// <summary>The coaches analysed the frame (the championship's finish).</summary>
        void Analysed(TelemetryData t);

        /// <summary>After the session work: the drift, destruction and rally modes.</summary>
        void AfterSession(TelemetryData t);

        /// <summary>Every three seconds: the frame in the window title, for watching.</summary>
        void ShowStatus(TelemetryData t);
    }

    private readonly IHooks _hooks;
    private readonly SessionRecorder _recorder;
    private readonly CoachingEngine _coachingEngine;
    private readonly ParticipantTracker _participantTracker;
    private readonly CornerDetectionService _cornerDetectionService;
    private readonly CornerAnalysisEngine _cornerAnalysisEngine;
    private readonly VoiceChatManager _voiceChatManager;
    private readonly RaceDataSummarizer _dataSummarizer;
    private readonly AiChatService _aiChatService;
    private readonly Dictionary<string, string> _trainedContext;

    private int _dataSummarizerCounter;
    private int _liveContextCounter;
    private DateTime _lastDebugOutput = DateTime.MinValue;

    public SessionHost(IHooks hooks, SessionRecorder recorder, CoachingEngine coachingEngine, ParticipantTracker participantTracker,
        CornerDetectionService cornerDetectionService, CornerAnalysisEngine cornerAnalysisEngine, VoiceChatManager voiceChatManager,
        RaceDataSummarizer dataSummarizer, AiChatService aiChatService, Dictionary<string, string> trainedContext)
    {
        _hooks = hooks;
        _recorder = recorder;
        _coachingEngine = coachingEngine;
        _participantTracker = participantTracker;
        _cornerDetectionService = cornerDetectionService;
        _cornerAnalysisEngine = cornerAnalysisEngine;
        _voiceChatManager = voiceChatManager;
        _dataSummarizer = dataSummarizer;
        _aiChatService = aiChatService;
        _trainedContext = trainedContext;
    }

    /// <summary>One frame from the game (not null).</summary>
    public void Tick(TelemetryData t)
    {
        _coachingEngine.TtsEnabled = _hooks.VoicesOn();
        bool watching = _coachingEngine.UpdateReplayViewing(t, _recorder.GameName);
        _hooks.FrameArrived(t);

        // Live driving, a new frame, the player's own car: decided once for everything below.
        _recorder.Classify(t, watching);

        // The spotter before anything else (the HUD, the VR overlay, the session work): "car left" may not be late.
        // The modes it checks are the previous tick's.
        if (!watching) _coachingEngine.UpdateSpotter(t);

        _hooks.Show(t);

        // AMS2 and RaceRoom: their setup screen, in the garage too (where no frame counts as driving), whatever the frame is
        // taken for: only a picture that reads as the setup screen is used.
        if (!watching) _coachingEngine.WatchSetupScreen(t, _recorder.GameName);

        if (watching)
        {
            _recorder.HoldForReplay();
            _hooks.ShowStatus(t);
            return;
        }

        // Vóór de sessie: bepaalt Jacks opening. Drift en destructie: geen race-commentaar.
        _coachingEngine.DriftMode = _hooks.DriftMode();
        _coachingEngine.DestructionMode = _hooks.DestructionMode();
        _coachingEngine.RallyMode = _hooks.RallyMode();
        _hooks.BeforeSession(t); // los van drift-modus: de AC-app moet zien dat we luisteren
        HandleSession(t);
        _hooks.AfterSession(t);

        // Feed telemetry to corner detection (20Hz): the corner passes it saves are driving data too.
        if (_recorder.LiveFilter.Recordable)
            _cornerDetectionService.ProcessTelemetry(t);

        // Feed telemetry to voice chat for race detection
        _voiceChatManager.UpdateTelemetry(t);

        // Update AI chat context snapshot every 5 seconds (every 100th tick at 20Hz)
        _dataSummarizerCounter++;
        if (_dataSummarizerCounter >= 100)
        {
            _dataSummarizerCounter = 0;
            _dataSummarizer.SetLiveSession(t, _cornerDetectionService.CurrentTrack, _cornerAnalysisEngine, _coachingEngine);
        }

        // Update trained context for AI coaches every 30 seconds (600 ticks at 20Hz)
        _liveContextCounter++;
        if (_aiChatService.IsConfigured && _liveContextCounter >= 600)
        {
            _liveContextCounter = 0;
            _trainedContext["Jack"] = _dataSummarizer.GetPersonaContext("Jack");
            _trainedContext["Carlo"] = _dataSummarizer.GetPersonaContext("Carlo");
            _trainedContext["Fred"] = _dataSummarizer.GetPersonaContext("Fred");
        }

        // Debug output every 3 seconds when connected
        if ((DateTime.Now - _lastDebugOutput).TotalSeconds >= 3)
        {
            Debug.WriteLine($"[Telemetry] {t.DebugSummary}");
            Debug.WriteLine($"[Session] IsRacing={t.IsRacing}, GameState={t.GameState}, SessionState={t.SessionState}, CurrentSessionId={_recorder.SessionId}");
            Debug.WriteLine($"[Tyres] Wear=[{t.TyreWear[0]:F3},{t.TyreWear[1]:F3},{t.TyreWear[2]:F3},{t.TyreWear[3]:F3}] Pressure=[{t.TyrePressure[0]:F1},{t.TyrePressure[1]:F1},{t.TyrePressure[2]:F1},{t.TyrePressure[3]:F1}] TempL=[{t.TyreTempLeft[0]:F0},{t.TyreTempLeft[1]:F0},{t.TyreTempLeft[2]:F0},{t.TyreTempLeft[3]:F0}]");
            _lastDebugOutput = DateTime.Now;

            // Also show in title for visual debugging
            _hooks.ShowStatus(t);
        }

        // Capture full car setup on first frame with speed > 5 m/s (avoids loading screen zeros)
        _recorder.CaptureSetupIfDue(t);

        // Only the player's live driving is recorded (LiveFrameFilter).
        _recorder.SaveTelemetryIfLive(t);
    }

    private void HandleSession(TelemetryData t)
    {
        // Update coaching engine TTS setting
        _coachingEngine.TtsEnabled = _hooks.VoicesOn();

        // The recording: live frames, session start and change, laps (SessionRecorder). False for a replay or another car on
        // screen: nothing more this tick.
        if (!_recorder.Frame(t))
        {
            _hooks.OtherCarFrame(t);
            return;
        }
        _hooks.SessionFrame(t);

        // Update participant tracker (1Hz internally)
        _participantTracker.Update(t);
        _hooks.FieldUpdated(t);

        // Run coaching analysis (checks fuel, tyres, position, etc.)
        _coachingEngine.AnalyzeTelemetry(t);
        _hooks.Analysed(t);

        // Session end - when we exit to menu
        _recorder.EndIfInMenu(t);
    }
}
