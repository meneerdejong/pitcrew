using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Core.Timing;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;
using IOPath = System.IO.Path;
using RaceSpotter = PitCrewSharp.Core.Coaching.RaceSpotter;

namespace PitCrewSharp.App;

public partial class MainWindow : Window
{
    private ITelemetryReader _memoryReader;
    private readonly PitCrewApiClient _apiClient;
    private readonly TtsService _ttsService;
    private readonly LocalTelemetryStore _localStore;
    private readonly ResponseManager _responseManager;
    private readonly CoachingEngine _coachingEngine;
    private readonly DispatcherTimer _telemetryTimer;
    private readonly DebugRecorder _debugRecorder;
    private readonly AiChatService _aiChatService;

    /// <summary>The coaches' reports, ratings and setup advice from the local data (OfflineCoachingService), for a session the
    /// server has nothing on.</summary>
    private OfflineCoachingService? _offlineCoaching;
    private OfflineCoachingService OfflineCoaching => _offlineCoaching ??= new OfflineCoachingService(_localStore, _aiChatService, null, _apiClient) { Tools = AiCoachTools, FocusPlanned = SaveFocusPlan };
    private readonly RaceDataSummarizer _dataSummarizer;
    private readonly VoiceManagerService _voiceManager;
    private readonly VoiceChatManager _voiceChatManager;
    private readonly ScreenshotService _screenshotService;
    private readonly CornerDetectionService _cornerDetectionService;
    private readonly CornerAnalysisEngine _cornerAnalysisEngine;
    /// <summary>Speelt Jacks aftel-woorden zonder vertraging af (zie CuePlayer).</summary>
    private readonly CuePlayer _cuePlayer = new();
    private readonly ElevenLabsTtsService _elevenLabsTts = new();
    private readonly CustomApiTtsService _customApiTts = new();
    private CancellationTokenSource? _langPackDownloadCts;
    private LanguagePackManager? _langPackManager;
    private string _aiSettingsPath;
    private bool _cornerSessionStarted;
    private Dictionary<string, string> _trainedContext = new();
    
    private string _credentialsPath;
    private string _pitcrewFolder;
    /// <summary>The reference laps from the archive (%LOCALAPPDATA%\PitCrew\Reference), Jack's yardstick per track and car.</summary>
    private readonly ReferenceLapStore _referenceLaps = new();
    // The session being recorded (its id, track, car, laps, frames saved): SessionRecorder, see MainWindow.Recording.cs.
    private bool _settingsExpanded;
    private bool _dashboardExpanded;
    private bool _miniHudMode;
    private double _savedFullWidth;
    private double _savedFullLeft;
    private const double HudOnlyHeight = 140;
    private const double DefaultDashboardHeight = 700;
    private const double DefaultSettingsHeight = 350;
    private int _dashboardActiveTab;
    private int _dashboardSelectedSessionId;
    private int _dashLiveRefreshCounter;
    private List<ComboItem> _allCombos = new();
    private List<DashboardSession> _allSessions = new();
    private string _selectedTrack = "";
    private string _selectedTrackVariation = "";
    private string _selectedCar = "";
    private int _activeChatConversationId;
    private string _activeChatPartnerName = "";
    private string? _lastCoachMessageText;

    // VR overlay
    private VrDetectionService? _vrDetection;
    private VrOverlayService? _vrOverlay;
    private VrSettings _vrSettings = new();
    private int _vrFrameCounter;
    private byte[]? _vrPixelBuffer;
    private System.Windows.Threading.DispatcherTimer? _vrRenderTimer;
    private static void VrLog(string msg)
    {
        var line = $"[{DateTime.Now:HH:mm:ss.fff}] {msg}";
        System.Diagnostics.Debug.WriteLine(line);
        AppLog.Vr.Append(line + "\n");
    }

    // Multi-driver tracking for Fred commentary
    private ParticipantTracker _participantTracker = new();
    /// <summary>Fred en Ed op een PitCrew-server: contact, afsnijden, kicks en vertrekkers uit de AMS2 dedicated server.</summary>
    private Ams2ServerFeed? _ams2Feed;

    // Pedal graph data (last 3 seconds at 20Hz = 60 points)
    private readonly Queue<float> _throttleHistory = new();
    private readonly Queue<float> _brakeHistory = new();
    private const int GraphPoints = 60;

    // Data tracking
    private DateTime _lastDbUpdate = DateTime.MinValue;
    private DateTime _lastAutoSync = DateTime.MinValue;
    private bool _syncInProgress;
    private readonly ProfileSyncGate _profileSync = new();
    private Task _voiceIdentityStopped = Task.CompletedTask;
    private bool _voiceUiWired;
    private bool _loginRunning;

    // Delta timer: PitCrew.Core.Timing.DeltaTimer, fed in HandleSession and shown by UpdateDeltaTimer
    private readonly DeltaTimer _delta = new();
    private DeltaMode _deltaMode = DeltaMode.SessionBest;
    private float _sessionBestLap;      // best valid lap this session (live dashboard, session summary)
    private int _deltaGeneration;       // a new session: references still loading for the old one are dropped
    private string _deltaCombination = "";  // game, track, layout, car and length of the last delta session
    private string _deltaTrack = "";    // track and length of the session the delta runs for
    private float _deltaTrackLength;

    // Other player delta reference ("rival")
    private string? _deltaPlayerName;    // selected player username
    private int _deltaPlayerUserId;      // selected player user id
    private float _deltaPlayerBestLap;   // selected player's best lap time
    private int _deltaPlayerSessionId;   // the chosen session on the server
    private string? _deltaPlayerTrack;   // where that session was driven: the rival only counts there
    private LapTrace? _deltaPlayerTrace; // the rival's lap as distance -> time; null: only its lap time is known
    private float _otherPlayersBestLap;  // no rival chosen: the fastest lap of other drivers on this track and car (server)
    private bool _isRestoringSettings; // suppresses auto-save during settings restore
    private volatile bool _closing;    // the window is closing: services are being disposed, background work must stop quietly
    private UiStallWatch? _stallWatch;
    private PerfWatch? _perfWatch;
    private long _lastTelemetryAt = long.MinValue;   // Environment.TickCount64 of the last frame read (PerfWatch)

    // Popup notification
    private DispatcherTimer? _popupTimer;

    // Community tab online users refresh timer

    // Tyre canvas pre-created elements: Left (FL=0,RL=1) + Right (FR=0,RR=1) × 3 bars + 2 labels + 2 brake discs each
    private readonly System.Windows.Shapes.Rectangle[] _tyreBarRectsLeft = new System.Windows.Shapes.Rectangle[6];
    private readonly System.Windows.Shapes.Rectangle[] _tyreBarRectsRight = new System.Windows.Shapes.Rectangle[6];
    private readonly TextBlock[] _tyreTempLabelsLeft = new TextBlock[2];
    private readonly TextBlock[] _tyreTempLabelsRight = new TextBlock[2];
    private readonly System.Windows.Shapes.Ellipse[] _brakeDiscsLeft = new System.Windows.Shapes.Ellipse[2];
    private readonly System.Windows.Shapes.Ellipse[] _brakeDiscsRight = new System.Windows.Shapes.Ellipse[2];
    private readonly TextBlock[] _brakeTempLabelsLeft = new TextBlock[2];
    private readonly TextBlock[] _brakeTempLabelsRight = new TextBlock[2];
    private readonly float[] _brakeTempAvg = new float[4]; // EMA per wheel: FL, FR, RL, RR

    /// <summary>
    /// Demping van de remtemperatuur op de HUD. De HUD loopt op 20 Hz, dus met de oude
    /// 0,05 duurde het ruim drie seconden voor het getal een remzone bijhield - je zag
    /// het zichtbaar achterlopen. Met 0,3 is de helft er binnen twee tikken en blijft
    /// het trillen er toch uit. Bandentemperaturen worden niet gedempt; die zijn
    /// vanzelf rustig genoeg.
    /// </summary>
    private const float BrakeTempSmoothing = 0.3f;

    /// <summary>Gedempte remtemperatuur voor dit wiel; 0 of minder laat de oude waarde staan.</summary>
    private float SmoothBrakeTemp(int wheel, float raw)
    {
        if (raw <= 0) return _brakeTempAvg[wheel];
        _brakeTempAvg[wheel] = _brakeTempAvg[wheel] > 0
            ? _brakeTempAvg[wheel] + (raw - _brakeTempAvg[wheel]) * BrakeTempSmoothing
            : raw;
        return _brakeTempAvg[wheel];
    }

    // Info scroll history
    private readonly List<string> _infoHistory = new();

    // Slip angle canvas elements
    private readonly RotateTransform _carRotateTransform = new();
    private System.Windows.Shapes.Rectangle? _carBodyRect;
    private System.Windows.Shapes.Rectangle? _carOversteerGlow;
    private System.Windows.Shapes.Rectangle? _carUndersteerGlow;
    private System.Windows.Shapes.Ellipse? _carNoseIndicator;
    private readonly System.Windows.Shapes.Rectangle[] _carWheelRects = new System.Windows.Shapes.Rectangle[4];
    private TextBlock? _slipAngleLabel;

    public MainWindow()
    {
        App.StartupLog("MainWindow() BEGIN");
        App.StartupLog("  InitializeComponent...");
        InitializeComponent();
        App.StartupLog("  InitializeComponent OK");

        try
        {
            App.StartupLog("  Creating services...");
            PrepareReplayIfAsked();   // --replay: recorded sessions instead of a game (MainWindow.Replay.cs)
            _memoryReader = (ITelemetryReader?)_replay ?? new AMS2SharedMemoryReader();
            _apiClient = new PitCrewApiClient();
            _ttsService = new TtsService();
            _localStore = new LocalTelemetryStore();
            _localStore.WriteLog = msg => LogAction("TelemetryDb", msg);
            _recorder = new SessionRecorder(_localStore, () => _memoryReader.GameName, this);   // MainWindow.Recording.cs
            _responseManager = new ResponseManager();
            _coachingEngine = new CoachingEngine(_responseManager, _ttsService)
            {
                SetupCapabilities = _apiClient.SetupCapabilityService,
            };
            UseReplayClocks();
            _debugRecorder = new DebugRecorder(_apiClient);
            _aiChatService = new AiChatService();
            _dataSummarizer = new RaceDataSummarizer(_localStore);
            _voiceManager = new VoiceManagerService();
            _voiceChatManager = new VoiceChatManager();
            _screenshotService = new ScreenshotService();
            _cornerDetectionService = new CornerDetectionService(_screenshotService, _localStore);
            _cornerAnalysisEngine = new CornerAnalysisEngine(_localStore, _responseManager);
            _host = new SessionHost(this, Recorder, _coachingEngine, _participantTracker, _cornerDetectionService,   // MainWindow.Host.cs
                _cornerAnalysisEngine, _voiceChatManager, _dataSummarizer, _aiChatService, _trainedContext);
            _coachingEngine.InitCornerCoach(new CornerCoachPhrases(_responseManager), _cuePlayer);
            _coachingEngine.SetParticipantTracker(_participantTracker);
            _ams2Feed = new Ams2ServerFeed(_coachingEngine.Commentary);
            _ams2Feed.Start();
            _coachingEngine.SetAiServices(_aiChatService, _screenshotService);
            App.StartupLog("  Services OK");

        }
        catch (Exception ex)
        {
            App.StartupLog($"  SERVICES FAILED: {ex.GetType().Name}: {ex.Message}");
            // Log which service failed to initialize
            var logDir = IOPath.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PitCrew");
            Directory.CreateDirectory(logDir);
            var logPath = IOPath.Combine(logDir, "crash.log");
            var root = ex;
            while (root.InnerException != null) root = root.InnerException;
            File.AppendAllText(logPath, LogRedactor.RedactSecrets(
                $"\n\n=== {DateTime.Now:yyyy-MM-dd HH:mm:ss} ===\n[Constructor Init Failed]\n{ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}\n--- Root Cause ---\n{root.GetType().Name}: {root.Message}\n{root.StackTrace}"));
            throw; // Re-throw so the crash handler also catches it
        }

        // Base PitCrew folder
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        _pitcrewFolder = IOPath.Combine(appData, "PitCrew");
        Directory.CreateDirectory(_pitcrewFolder);
        // Default credentials path (will be switched to per-user on login)
        _credentialsPath = IOPath.Combine(_pitcrewFolder, "credentials.json");
        _aiSettingsPath = IOPath.Combine(_pitcrewFolder, "ai_settings.json");

        // Events
        _memoryReader.ConnectionChanged += OnGameConnectionChanged;
        _apiClient.OnLoginStatusChanged += OnServerStatusChanged;
        _apiClient.OnAccountGone += OnAccountGone;
        _apiClient.OnTokenExpired += OnTokenExpired;
        _debugRecorder.OnStatusMessage += OnDebugRecorderStatus;
        _ttsService.OnDiagnostic += OnTtsDiagnostic;

        // Corner detection events
        _cornerDetectionService.OnTrackLearned += (s, track) =>
        {
            // Remap detected corner numbers to match official ShapeCorner numbering
            RemapCornerNumbers(track);
            _cornerAnalysisEngine.AnalyzeCorners(track, _apiClient.Username ?? "driver");
            _coachingEngine.SetTrackLayout(track);
            System.Diagnostics.Debug.WriteLine($"[Corners] Track learned: {track.TrackName} with {track.Corners.Count} corners");
        };
        // De oude hoekanalyse praatte hier mee in de chat ("focus op bocht 2, 5
        // en 8") met nummers die met niets overeenkwamen. Jacks bochtcoaching
        // komt nu uit de CornerCoach; zijn bochtkaart wordt hier bewaard.
        // The corner Jack works on: remembered per car and track, so the next session checks it first (spaced review).
        _coachingEngine.OnCoachFocus += (turn, kind, rung) => Dispatcher.BeginInvoke(() =>
        {
            if (string.IsNullOrEmpty(_currentTrackName)) return;
            _localStore.SaveCoachFocus(_memoryReader.GameName ?? "", _currentTrackName, _currentTrackVariation, _currentCarName,
                _currentSessionId, turn, kind.ToString(), (int)rung);
            LogAction("CoachFocus", $"T{turn} {kind} (rung {rung})");
        });
        _coachingEngine.OnCornerMapReady += (s, map) => Dispatcher.Invoke(() =>
        {
            if (map.Provisional || string.IsNullOrEmpty(_currentTrackName)) return;
            _localStore.SaveCoachTrackMap(_memoryReader.GameName ?? "", _currentTrackName, _currentTrackVariation, map);
        });

        // Telemetry timer (20Hz)
        _telemetryTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _telemetryTimer.Tick += OnTelemetryTick;
        _ratingsTimer.Tick += async (_, _) => await RefreshRatingsAsync(evenIfRecent: true);
        _ratingsTimer.Start();

        // Initialize graph queues
        for (int i = 0; i < GraphPoints; i++)
        {
            _throttleHistory.Enqueue(0);
            _brakeHistory.Enqueue(0);
        }

        // Initialize popup timer
        _popupTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _popupTimer.Tick += (s, a) =>
        {
            _popupTimer.Stop();
            // Fade out popup
            var fadeOut = new System.Windows.Media.Animation.DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(500));
            fadeOut.Completed += (s2, a2) => PopupBorder.Visibility = Visibility.Collapsed;
            PopupBorder.BeginAnimation(OpacityProperty, fadeOut);
        };

        App.StartupLog("  InitTyreCanvas...");
        // Initialize tyre canvas elements (4 wheels × 3 bars)
        InitTyreCanvas();
        App.StartupLog("  InitTyreCanvas OK");
        App.StartupLog("  InitSlipAngleCanvas...");
        // Initialize slip angle canvas elements
        InitSlipAngleCanvas();
        App.StartupLog("  InitSlipAngleCanvas OK");

        Loaded += OnLoaded;
        Closing += OnClosing;
        App.StartupLog("MainWindow() END");
    }

    #region Window Events

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
            DragMove();
    }

    /// <summary>Log a user action or app event to the debug recorder (if recording)</summary>
    private void LogAction(string action, string? detail = null)
    {
        var msg = detail != null ? $"{action}: {detail}" : action;
        _debugRecorder.RecordEvent("action", msg);
        SyncLog(msg); // Also write to sync.log for persistent logging
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) { LogAction("CloseButton"); Close(); }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e)
    {
        LogAction("MinimizeButton");
        this.WindowState = WindowState.Minimized;
    }

    private void MiniHudToggle_Click(object sender, RoutedEventArgs e)
    {
        _miniHudMode = !_miniHudMode;
        LogAction("MiniHudToggle", _miniHudMode ? "Mini" : "Full");

        if (_miniHudMode)
        {
            // Close dashboard/settings if open
            if (_dashboardExpanded) DashboardToggle_Click(this, e);
            if (_settingsExpanded) SettingsToggle_Click(this, e);

            // Save current window dimensions
            _savedFullWidth = this.Width;
            _savedFullLeft = this.Left;

            // Hide full HUD elements (kolom 9 en het blok boven de pedalen: ApplyHudModeVisibility)
            HudCol0.Visibility = Visibility.Collapsed;
            HudCol1.Visibility = Visibility.Collapsed;
            HudCol2.Visibility = Visibility.Collapsed;
            HudCol3.Visibility = Visibility.Collapsed;
            HudCol4.Visibility = Visibility.Collapsed;
            SlipAnglePanel.Visibility = Visibility.Collapsed;
            HudCol11.Visibility = Visibility.Collapsed;
            HudStatusPanel.Visibility = Visibility.Collapsed;

            // Tyres, gear and tyres as a car, the block of the mode over a slim pedal trace (MainWindow.MiniHud.cs);
            // the window as wide as that, once it is laid out.
            ApplyMiniLayout(true);
            this.MinWidth = 150;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(FitMiniWidth));
        }
        else
        {
            // Show all full HUD elements
            HudCol0.Visibility = Visibility.Visible;
            HudCol1.Visibility = Visibility.Visible;
            HudCol2.Visibility = Visibility.Visible;
            HudCol3.Visibility = Visibility.Visible;
            HudCol4.Visibility = Visibility.Visible;
            SlipAnglePanel.Visibility = Visibility.Visible;
            HudCol11.Visibility = Visibility.Visible;
            HudStatusPanel.Visibility = Visibility.Visible;
            ApplyMiniLayout(false);

            // Restore window dimensions (the minimum is measured again once column 9 is back: ApplyHudModeVisibility)
            FitFullWidth();
            this.Width = Math.Max(MinWidth, _savedFullWidth);
            this.Left = _savedFullLeft;
        }

        // Kolom 9 en het blok boven de pedalen horen bij de modus (race, drift, destructie, rally).
        ApplyHudModeVisibility();

        MiniHudToggle.Content = _miniHudMode ? "◼" : "▬";
        MiniHudToggle.ToolTip = _miniHudMode ? L.Get("ui.hud.tooltip_full") : L.Get("ui.hud.tooltip_mini");
    }

    private void SettingsToggle_Click(object sender, RoutedEventArgs e)
    {
        // Measure actual Row 0 height before toggle (HUD offset from window top)
        double oldHudOffset = MainLayoutGrid.RowDefinitions[0].ActualHeight;

        _settingsExpanded = !_settingsExpanded;
        LogAction("SettingsToggle", _settingsExpanded ? "Open" : "Close");
        if (!_settingsExpanded) SavePendingNow();   // what was typed just before closing is kept too (MainWindow.AutoSave)
        SettingsPanel.Visibility = _settingsExpanded ? Visibility.Visible : Visibility.Collapsed;
        UpdateHudCornerRadius();
        UpdateRailButtons();
        AdjustWindowHeight();

        // Force layout so Row 0 ActualHeight reflects the new state
        UpdateLayout();

        // Compensate if Row 0 (*) absorbed a size difference — keeps HUD at same screen Y
        double newHudOffset = MainLayoutGrid.RowDefinitions[0].ActualHeight;
        this.Top += oldHudOffset - newHudOffset;

        if (this.Top < SystemParameters.VirtualScreenTop)
            this.Top = SystemParameters.VirtualScreenTop;

        if (_settingsExpanded)
        {
            SetActiveTab(_activeTab);
            UpdateSettingsInfo();
            FitSettingsHeight();   // the texts above just changed
        }
    }

    // Auto-detect: process names for each supported game
    private static readonly string[] AMS2Processes = { "AMS2AVX", "AMS2" };
    private static readonly string[] ACProcesses = { "acs", "acs_x86" };
    private DateTime _lastGameDetectCheck = DateTime.MinValue;
    private int _noGameChecks;   // game checks in a row without any game process; a frame from the game resets it
    private string _currentGameType = "AMS2"; // Track which reader is active

    /// <summary>Korte naam voor het HUD-label.</summary>
    private static string GameLabelFor(string gameType) => gameType switch
    {
        "AC" => "AC",
        "ACC" => "ACC",
        "RR" => "RR",
        "LMU" => "LMU",
        "BNG" => "BNG",
        "DR2" => "DR2",
        "RBR" => "RBR",
        "ACR" => "ACR",
        "ACE" => "ACE",
        _ => "AMS2"
    };

    /// <summary>
    /// Auto-detect which game is running and switch reader if needed.
    /// Called from OnTelemetryTick when current reader returns null (not connected).
    /// Checks every 2 seconds to avoid excessive process scanning.
    /// </summary>
    private void AutoDetectGame()
    {
        if (Replaying) return;   // a replay has its one reader
        if ((DateTime.Now - _lastGameDetectCheck).TotalSeconds < 2) return;
        _lastGameDetectCheck = DateTime.Now;

        // Check which game processes are running
        string? detectedGame = null;
        if (ProcessCheck.AnyRunning(AMS2Processes))
            detectedGame = "AMS2";

        if (detectedGame == null && ProcessCheck.AnyRunning(ACProcesses))
            detectedGame = "AC";

        if (detectedGame == null && AcCompetizioneSharedMemoryReader.IsGameProcessRunning()) detectedGame = "ACC";
        if (detectedGame == null && RaceRoomSharedMemoryReader.IsGameProcessRunning()) detectedGame = "RR";

        if (detectedGame == null && LMUSharedMemoryReader.IsGameProcessRunning())
            detectedGame = "LMU";

        if (detectedGame == null && BeamNGUdpReader.IsGameProcessRunning())
            detectedGame = "BNG";

        if (detectedGame == null && DirtRally2UdpReader.IsGameProcessRunning())
            detectedGame = "DR2";

        if (detectedGame == null && RbrUdpReader.IsGameProcessRunning())
            detectedGame = "RBR";

        if (detectedGame == null && AcrSharedMemoryReader.IsGameProcessRunning())
            detectedGame = "ACR";

        if (detectedGame == null && AcEvoSharedMemoryReader.IsGameProcessRunning())
            detectedGame = "ACE";

        CheckGameWaiting(detectedGame);

        // The game was shut down without going back to its menu (RaceRoom closed from the race result, 13 December 2026): no
        // frame ever said FrontEnd, and the session stayed "recording" until another game started. Two checks in a row
        // without any game process (about 4 s) close it, as the Linux host does when its game disappears.
        if (detectedGame == null)
        {
            if (++_noGameChecks >= 2 && (_recordingProfileSwitch.IsDeferred || Recorder.SessionId > 0))
            {
                LogAction("Recording", $"{_currentGameType} closed: session ended");
                Recorder.EndSession();
            }
            return;
        }
        _noGameChecks = 0;

        // Same game — nothing to do
        if (detectedGame == _currentGameType) return;

        // Different game detected — switch reader
        _debugRecorder.RecordEvent("game_switch", $"Switching from {_currentGameType} to {detectedGame}");
        System.Diagnostics.Debug.WriteLine($"[AutoDetect] Switching from {_currentGameType} to {detectedGame}");

        // The old game's session ends here, while its reader still exists (ForgetSessionForNewGame would close it too).
        if (_recordingProfileSwitch.IsDeferred || Recorder.SessionId > 0) Recorder.EndSession();
        _memoryReader.Disconnect();
        _memoryReader.ConnectionChanged -= OnGameConnectionChanged;
        _memoryReader.Dispose();
        _coachingEngine.SetReplayViewing(false);

        _memoryReader = detectedGame switch
        {
            "AC" => new ACSharedMemoryReader(),
            "ACC" => new AcCompetizioneSharedMemoryReader(),
            "RR" => new RaceRoomSharedMemoryReader(),
            "LMU" => new LMUSharedMemoryReader(),
            "BNG" => new BeamNGUdpReader(),
            // DiRT Rally 2.0 stuurt naar de poort in zijn eigen instellingen; daar luisteren we.
            "DR2" => new DirtRally2UdpReader(PitCrewSharp.Services.Integrations.Rally.RallyTelemetrySetup.ReadDirtRally2().Port),
            "RBR" => new RbrUdpReader(PitCrewSharp.Services.Integrations.Rally.RallyTelemetrySetup.RbrPort),
            // Assetto Corsa Rally: shared memory in de ACC-indeling, niets aan te zetten.
            "ACR" => new AcrSharedMemoryReader(),
            // Assetto Corsa EVO: its own shared memory (acevo_pmf_*), nothing to switch on.
            "ACE" => new AcEvoSharedMemoryReader(),
            _ => new AMS2SharedMemoryReader()
        };
        LogAction("GameReader", $"{detectedGame}: {_memoryReader.GameName}");

        _memoryReader.ConnectionChanged += OnGameConnectionChanged;
        _currentGameType = detectedGame;

        // Reset session state for new game
        Recorder.ForgetSessionForNewGame();

        // Update UI
        Dispatcher.Invoke(() =>
        {
            GameLabel.Text = GameLabelFor(detectedGame);
            Ams2Dot.Fill = new SolidColorBrush(Color.FromRgb(255, 107, 107));
        });
    }

    private void TopmostCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (TopmostCheck == null) return; // XAML-load guard
        Topmost = TopmostCheck.IsChecked ?? true;
        SaveUiSetting("always_on_top", (TopmostCheck.IsChecked ?? true).ToString());
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            App.StartupLog("OnLoaded BEGIN");

            // Show version from assembly (set in PitCrew.App.csproj <Version>)
            var version = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
            var versionStr = version != null ? $"{version.Major}.{version.Minor}.{version.Build}" : "?";
            VersionText.Text = $"PITCREW v{versionStr}";
            Title = $"PitCrew HUD v{versionStr}";
            FitFullWidthAtStart();   // as narrow as the HUD allows (MainWindow.HudRail.cs)

            if (!Replaying) StartPaintBoothHelper();

            App.StartupLog("  TTS init...");
            // Init TTS
            if (!Replaying) _ttsService.Initialize(AppDomain.CurrentDomain.BaseDirectory);   // a replay: no voices, the lines as text
            _ttsService.OnSpeak += OnTtsSpeak;
            _coachingEngine.OnCoachMessage += OnCoachMessage;
            StartAiCoachTools();
            StartAutoSave();   // every setting keeps itself (MainWindow.AutoSave)
            if (!Replaying) StartVoiceNotes();
            if (!Replaying) StartChatUnreadWatch();
            _coachingEngine.OnAwareness += msg => LogAction("Awareness", msg);   // flags, race control, own offs (sync.log)
            _coachingEngine.OnSpotter += msg => LogAction("Spotter", msg);       // Max: alongside, hazards ahead, rivals in the pits
            _coachingEngine.OnPitSetupAdvice += OnPitSetupAdvice;

            App.StartupLog("  FindAndLoadUserCredentials...");
            // Try to find existing per-user credentials first
            var foundCredentials = !Replaying && await FindAndLoadUserCredentials();
            App.StartupLog($"  Credentials: {foundCredentials}");
            LogAction("AutoLogin", foundCredentials ? $"OK user={_apiClient.Username}" : "No credentials found");
            // The PitCrew server's AI drivers into AMS2's custom AI files (MainWindow.ServerAi.cs)
            if (!Replaying) StartServerAiSync();

            App.StartupLog("  LocalStore init...");
            // Init local storage — SwitchToUserStorage already initialized if credentials found
            bool storeReady = foundCredentials;
            if (!storeReady)
            {
                App.StartupLog("  LocalStore: no creds, initializing default...");
                storeReady = _localStore.Initialize(null);
            }

            if (storeReady)
            {
                App.StartupLog("  LocalStore: reading record count...");
                _localRecordCount = _localStore.TotalRecords;
                App.StartupLog($"  LocalStore: records={_localRecordCount}");
                LogAction("DBInit", $"OK path={_localStore.GetDatabasePath()}, records={_localStore.TotalRecords}");

                App.StartupLog("  LocalStore: LoadUiSettings...");
                LoadUiSettings();
                ApplyReplayWindow();
                App.StartupLog("  LocalStore: LoadUiSettings OK");
            }
            else
            {
                var errMsg = _localStore.LastInitError ?? L.Get("ui.error.unknown");
                LogAction("DBInit", $"FAILED: {errMsg}");
                ShowChat(L.Get("ui.startup.database_error", errMsg));
            }
            App.StartupLog("  LocalStore OK");

            // Carlo: raceplan en strategie (na de instellingen: het plan staat in de database).
            try { InitCarlo(); }
            catch (Exception ex) { LogAction("CarloInitError", ex.Message); }
            // Carlo's setup test card (MainWindow.SetupTest.cs)
            try { InitSetupTest(); }
            catch (Exception ex) { LogAction("SetupTestInitError", ex.Message); }
            try { InitJackEvidence(); }
            catch (Exception ex) { LogAction("JackEvidenceInitError", ex.Message); }
            // The first ride, for a profile that never drove (MainWindow.FirstRide.cs)
            try { InitFirstRide(); }
            catch (Exception ex) { LogAction("FirstRideInitError", ex.Message); }

            // The trays' text size (Settings > General), after the database: the size is kept there
            try { InitTextSize(); }
            catch (Exception ex) { LogAction("TextSizeError", ex.Message); }

            // Update login UI if credentials were loaded
            if (foundCredentials)
            {
                App.StartupLog("  LoginUI + VoiceChat init...");
                UpdateLoginUI(true, _apiClient.Username);
                InitializeVoiceChat();
                // Connect SocketIO for online presence
                _ = ConnectPresenceAsync();
                ApplyDebugUploadPreference();
            }

            // Het kampioenschap moet in het geheugen staan voordat er gereden
            // wordt, niet pas als iemand het tabblad opent.
            if (EnsureChampionshipLoaded())
            {
                App.StartupLog("  Championship season loaded");

                // En de stand op de server bijtrekken als die achterloopt.
                _ = SyncChampStandingsAsync();
            }

            App.StartupLog("  CheckForUpdateAsync...");
            // Check for updates
            if (!Replaying) await CheckForUpdateAsync();
            App.StartupLog("  CheckForUpdateAsync OK");

            // Load AI settings
            if (await _aiChatService.LoadSettingsAsync(_aiSettingsPath))
            {
                // The URL goes first: selecting the provider loads its model list, which needs it (Ollama).
                if (_aiChatService.Provider == "ollama")
                    OllamaUrlBox.Text = _aiChatService.OllamaUrl;
                SelectAiProvider(_aiChatService.Provider);   // also fills in the saved model and refreshes the list
                AiCalmLinesCheck.IsChecked = _aiChatService.CalmLines;
                AiTalkBackCheck.IsChecked = _aiChatService.TalkBackAi;
                ApplyCalmMoments();   // MainWindow.AiCoach
            }
            LocalizeAiSettingsPanel();
            AiTabLoaded();   // from now on a change in the AI tab is the driver's, and kept (MainWindow.AutoSave)
            LocalizeBugReportUi();

            // Load custom coach prompts for the saved coaching language from local DB and push to LLM
            LoadCustomPromptsForLanguage(_localStore.GetCoachSetting("coaching_lang") ?? "en");

            // Initialize ElevenLabs if configured
            if (!string.IsNullOrEmpty(_aiChatService.ElevenLabsApiKey))
            {
                _elevenLabsTts.Configure(_aiChatService.ElevenLabsApiKey);
                foreach (var kvp in _aiChatService.ElevenLabsVoices)
                    _elevenLabsTts.CoachVoices[kvp.Key] = kvp.Value;
            }

            // Initialize Custom API TTS if configured
            if (!string.IsNullOrEmpty(_aiChatService.CustomTtsApiUrl))
            {
                _customApiTts.Configure(
                    _aiChatService.CustomTtsApiUrl,
                    _aiChatService.CustomTtsApiKey,
                    _aiChatService.CustomTtsModel,
                    _aiChatService.CustomTtsPreset);
                foreach (var kvp in _aiChatService.CustomTtsVoices)
                    _customApiTts.CoachVoices[kvp.Key] = kvp.Value;
            }
            ApplyExternalVoice();
            ShowTtsProvider(_aiChatService.TtsProvider);

            // Populate analysis track selector
            PopulateAnalysisTrackSelector();

            // Initialize voice manager and load voice settings
            if (!string.IsNullOrEmpty(_ttsService.VoicesPath))
            {
                _voiceManager.Initialize(_ttsService.VoicesPath, _ttsService.LegacyVoicesPaths);
            }
            LoadVoiceSettings();

            // Initialize language pack manager BEFORE SpeakStartup so translations are loaded
            if (!Replaying) InitializeLanguagePacks();

            // Startup message via coaching engine (na LoadVoiceSettings + InitializeLanguagePacks zodat taal correct is): a
            // returning player is welcomed back by name, with a suggestion from last time (WelcomeBack)
            _ = SpeakWelcomeAsync();

            // The experiment of the week on the overview (MainWindow.Experiment.cs)
            if (!Replaying) InitExperiment();

            // Koppel API base URL voor server-side prompts
            _aiChatService.SetApiBaseUrl(_apiClient.BaseUrl);

            // VR overlay initialization
            if (!Replaying) InitializeVrSettings();

            _telemetryTimer.Start();

            // Een crash van de vorige keer: pas vragen als het venster staat en de login klaar is.
            Dispatcher.BeginInvoke(new Action(PromptPendingCrash), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
#if DEBUG
            // PitCrew.exe --hud-demo [race|drift|destruction|rally]: the mini HUD with made-up values (MainWindow.MiniHud.cs).
            StartHudDemoIfAsked();
#endif
            _stallWatch ??= new UiStallWatch(Dispatcher, SyncLog);   // freezes of the UI thread go to sync.log
            _perfWatch ??= new PerfWatch(   // the app's CPU and memory while a game runs, once a minute in sync.log
                () => Environment.TickCount64 - Interlocked.Read(ref _lastTelemetryAt) < 5000, SyncLog);
            App.StartupLog("OnLoaded COMPLETE");
        }
        catch (Exception ex)
        {
            var fullError = ex.ToString();
            App.StartupLog($"OnLoaded EXCEPTION: {fullError}");
            // Show error to user without crashing
            try
            {
                ShowChat(L.Get("ui.startup.error", ex.Message));
            }
            catch { }
            // Still start the telemetry timer so the HUD is at least partially functional
            try { _telemetryTimer.Start(); } catch { }
        }
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        LogAction("AppClosing");
        try { SavePendingNow(); } catch { }   // a setting changed in the last second (MainWindow.AutoSave)
        _closing = true;
        _profileSync.ChangeProfile();
        _wakeWordStart?.Cancel();
        _telemetryTimer.Stop();
        CloseTrackMeasurements();
        _langPackDownloadCts?.Cancel();
        _vrDetection?.Dispose();
        _vrOverlay?.Dispose();
        VoiceLabWindow.Session.Shutdown();   // a training saves and stops; the lab resumes it next time
        _debugRecorder.Dispose(); // Saves recording if active
        _voiceChatManager.Dispose();
        _ams2Feed?.Dispose();
        try { _wakeWord?.Dispose(); } catch { }   // before the notes: it may be feeding one
        try { _voiceNotes.Dispose(); } catch { }
        _talkBackDownload?.Cancel();
        try { _speechRecognizer.Dispose(); } catch { }
        FinishModeRuns();
        _localStore.EndSession();
        _memoryReader.Dispose();
        _apiClient.Dispose();
        _gameDucker?.Dispose();   // the game's slider back where it was
        _ttsService.Dispose();
        _cuePlayer.Dispose();
        _localStore.Dispose();
        _aiChatService.Dispose();
        _elevenLabsTts.Dispose();
        _customApiTts.Dispose();
        _screenshotService.Dispose();
        _stallWatch?.Dispose();
        _perfWatch?.Dispose();
        StopPaintBoothHelper();
    }

    #endregion

    #region Debug Recording

    private void RecordDebug_Click(object sender, RoutedEventArgs e)
    {
        if (_debugRecorder.IsRecording)
        {
            LogAction("DebugStop");
#if DEBUG
            StopTrackResearch();
#endif
            var path = _debugRecorder.StopRecording();
            RecordDebugBtn.Content = L.Get("ui.debug.record");
            RecordDebugBtn.Background = new SolidColorBrush(Color.FromRgb(255, 107, 107));

            if (path != null)
                ShowChat(L.Get("ui.debug.saved", IOPath.GetFileName(path), IOPath.GetDirectoryName(path)));
        }
        else
        {
            try
            {
                _debugRecorder.StartRecording();
#if DEBUG
                StartTrackResearch();
#endif
            }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
            {
                // Neither Documents nor the app's own folder took the file: say so, the app goes on
#if DEBUG
                StopTrackResearch();
#endif
                if (_debugRecorder.IsRecording) _debugRecorder.StopRecording();
                LogAction("DebugStartFailed", ex.Message);
                ShowChat(L.Get("ui.debug.write_failed", ex.Message));
                return;
            }
            LogAction("DebugStart", $"path={_debugRecorder.OutputPath}");
            RecordDebugBtn.Content = L.Get("ui.debug.stop");
            RecordDebugBtn.Background = new SolidColorBrush(Color.FromRgb(230, 57, 70)); // Brighter red
            ShowChat(L.Get("ui.debug.recording"));
        }
    }

    private void OnDebugRecorderStatus(object? sender, string message)
    {
        Dispatcher.Invoke(() => ShowChat(message));
    }

    private void DebugUploadCheck_Changed(object sender, RoutedEventArgs e)
    {
        var on = DebugUploadCheck.IsChecked ?? false;
        _debugRecorder.UploadToServer = on;
        if (!_isRestoringSettings) SaveUiSetting("debug_upload", on.ToString());
    }

    /// <summary>
    /// A debug recording is uploaded to the server once you are logged in, unless you switched that off.
    /// The choice is remembered (a local-only ui_ setting): it used to switch itself back on at every start.
    /// </summary>
    private void ApplyDebugUploadPreference()
    {
        var off = string.Equals(_localStore.GetCoachSetting("ui_debug_upload"), "False", StringComparison.OrdinalIgnoreCase);
        var wasRestoring = _isRestoringSettings;
        _isRestoringSettings = true;   // showing the saved choice must not save it again
        try { DebugUploadCheck.IsChecked = !off; }
        finally { _isRestoringSettings = wasRestoring; }
        _debugRecorder.UploadToServer = !off;
    }

    private readonly Dictionary<string, DateTime> _ttsProblemLogged = new();

    private void OnTtsDiagnostic(object? sender, string message)
    {
        _debugRecorder.RecordEvent("tts", message);
        System.Diagnostics.Debug.WriteLine($"[TTS Diag] {message}");

        // Where the voices were found and whether the first line came out: once per start, the first thing to look at when
        // someone hears nothing. And every voice model loaded or let go: about 220 MB and a second of a core each, what the
        // app's memory and late lines come down to (23 October 2026: five coaches on five Piper voices, three kept loaded).
        if (message.StartsWith("[TTS] Voices", StringComparison.Ordinal) || message.StartsWith("[TTS] SelfTest", StringComparison.Ordinal)
            || message.StartsWith("[TTS] Supertonic loaded", StringComparison.Ordinal) || message.StartsWith("[TTS] Released", StringComparison.Ordinal)
            || (message.StartsWith("[TTS] Piper voice", StringComparison.Ordinal) && message.Contains(" loaded in ", StringComparison.Ordinal)))
        {
            LogAction("Tts", message.Length > 300 ? message[..300] : message);
            return;
        }

        // What goes wrong with the sound (a voice that cannot be loaded, a line without audio) belongs in sync.log: "no sound"
        // was the second real drive's report about Serena, and the log said nothing. Once a minute per kind of problem.
        bool problem = message.Contains("failed to load", StringComparison.OrdinalIgnoreCase)
                       || message.Contains("not found", StringComparison.OrdinalIgnoreCase)
                       || message.Contains("unusable", StringComparison.OrdinalIgnoreCase)
                       || message.Contains("cannot be used", StringComparison.OrdinalIgnoreCase)
                       || message.Contains("Model missing", StringComparison.OrdinalIgnoreCase)
                       || message.Contains("No audio", StringComparison.OrdinalIgnoreCase)
                       || message.Contains("made no sound", StringComparison.OrdinalIgnoreCase)
                       || message.Contains("Exception", StringComparison.OrdinalIgnoreCase);
        // A line that waited behind other speech, or was dropped: what "tardy" and "I did not hear him" come down to. Not rate limited,
        // they are rare now.
        if (message.StartsWith("[TTS] late", StringComparison.Ordinal) || message.StartsWith("[TTS] dropped", StringComparison.Ordinal))
        {
            LogAction("TtsLate", message.Length > 300 ? message[..300] : message);
            return;
        }
        if (!problem) return;
        var key = message.Length > 60 ? message[..60] : message;
        lock (_ttsProblemLogged)
        {
            if (_ttsProblemLogged.TryGetValue(key, out var at) && (DateTime.UtcNow - at).TotalSeconds < 60) return;
            _ttsProblemLogged[key] = DateTime.UtcNow;
        }
        LogAction("TtsProblem", message.Length > 300 ? message[..300] : message);
    }

    /// <summary>
    /// Build current app diagnostics snapshot for debug recording
    /// </summary>
    private AppDiagnostics BuildDiagnostics()
    {
        return new AppDiagnostics
        {
            CurrentSessionId = _currentSessionId,
            LocalRecordCount = _localRecordCount,
            SharedMemoryConnected = _memoryReader.IsConnected,
            TtsAvailable = _ttsService.SpeechAvailable,
            TtsSpeaking = _ttsService.IsSpeaking,
            DbInitialized = _localStore.IsInitialized,
            DbPath = _localStore.GetDatabasePath(),
            DbSizeBytes = _localStore.GetDatabaseSize(),
            DbTotalRecords = _localStore.TotalRecords,
            LastCoachMessage = _lastCoachMessageText,
            LastError = _localStore.LastInitError
        };
    }

    #endregion

    #region TTS and Chat

    private readonly List<(string Text, DateTime At)> _shownCoachLines = new();

    private void OnTtsSpeak(object? sender, string message)
    {
        RememberHeardLine(message);
        // Update chat display (TTS service sends this when it starts speaking). Posted, not waited for: the voice does not
        // wait for a UI thread that is busy. A coach line was already shown when the coach said it (OnCoachMessage):
        // showing it again here put every remark twice in the HUD's text box (8 October).
        lock (_shownCoachLines)
        {
            _shownCoachLines.RemoveAll(l => (DateTime.UtcNow - l.At).TotalSeconds > 60);
            int i = _shownCoachLines.FindIndex(l => l.Text == message);
            if (i >= 0) { _shownCoachLines.RemoveAt(i); return; }
        }
        Dispatcher.BeginInvoke(() => ShowChat(message));
    }

    private void OnCoachMessage(object? sender, (string Message, string Persona) e)
    {
        // Update chat display (coaching engine sends this for visual feedback)
        var displayMessage = $"[{e.Persona}] {e.Message}";
        lock (_shownCoachLines) _shownCoachLines.Add((e.Message, DateTime.UtcNow));
        RememberCoachLine(e.Persona, e.Message);
        Dispatcher.Invoke(() => ShowChat(displayMessage));
        _lastCoachMessageText = displayMessage;
        _debugRecorder.RecordEvent("coach", displayMessage);
        AppendCoachLog(e.Persona, e.Message);
    }

    /// <summary>
    /// Schrijft elke uitgesproken coachregel naar coaching.log, met tijd en naam.
    ///
    /// Tot nu toe gingen die regels alleen naar Debug.WriteLine - onzichtbaar
    /// buiten een debugger. Daardoor was na een race niet na te gaan wat Jack,
    /// Carlo of Fred nu werkelijk gezegd hadden, en of het klopte. Dit bestand
    /// maakt dat zichtbaar.
    /// </summary>
    private void AppendCoachLog(string persona, string message)
    {
        // Loggen mag het rijden nooit in de weg zitten: AppLog gooit nooit en houdt het bestand klein.
        AppLog.Coaching.Append($"[{DateTime.Now:HH:mm:ss.fff}] {persona,-6} {message}{Environment.NewLine}");
    }

    private void OnPitSetupAdvice(object? sender, List<(string Trigger, string Message)> advice)
    {
        // Update Carlo dashboard with live pit setup advice
        Dispatcher.Invoke(() =>
        {
            var adviceText = string.Join("\n\n", advice.Select(a => $"• {a.Message}"));
            DashCarloAdvice.Text = adviceText;
        });
    }

    private void ShowChat(string message)
    {
        // (The floating teal popup above the HUD is gone: it hung half outside the window, cut off, and stuck out at
        // the sides of the mini HUD (8 October). The full HUD's text box below keeps every message.)

        // Also append to scrollable info panel (persistent); it holds still while scrolled back (MainWindow.InfoLines.cs)
        AddInfoLine(message);
    }

    #endregion

    #region Login/Register

    private async void LoginButton_Click(object sender, RoutedEventArgs e)
    {
        if (_loginRunning) return;
        _loginRunning = true;
        try
        {
        if (_currentSessionId > 0) { ShowChat(L.Get("ui.account.finish_recording")); return; }
        var username = UsernameBox.Text.Trim();
        var password = PasswordBox.Password;
        LogAction("LoginButton", $"user={username}");

        if (string.IsNullOrEmpty(username) || string.IsNullOrEmpty(password))
        {
            ShowChat(L.Get("ui.account.enter_credentials"));
            return;
        }

        var profileToken = _profileSync.ProfileToken;
        var result = await _apiClient.LoginAsync(username, password, profileToken);
        if (profileToken.IsCancellationRequested) return;

        if (result.Success)
        {
            LogAction("LoginSuccess", $"user={username}");
            // Switch to per-user storage
            SwitchToUserStorage(username);
            var signedInProfile = _profileSync.ProfileToken;
            await ReloadProfileSettingsAsync();
            if (signedInProfile.IsCancellationRequested || !_apiClient.IsLoggedIn) return;
            await _apiClient.SaveCredentialsAsync(_credentialsPath);
            // This profile's own coach lines, and PitCrew's updates now that the server answers
            LoadUserCoachTexts();
            _ = RefreshCoachTextsFromServerAsync(_responseManager.CurrentLanguage);
            UpdateLoginUI(true, username);
            ApplyDebugUploadPreference();
            UpdateSettingsInfo();
            ShowChat(L.Get("ui.account.welcome_back", username));
            InitializeVoiceChat();
            // Connect SocketIO for online presence
            _ = ConnectPresenceAsync();
        }
        else
        {
            LogAction("LoginFailed", result.Error);
            ShowChat(result.Error ?? L.Get("ui.account.login_failed"));
        }
        }
        finally { _loginRunning = false; }
    }

    private async void RegisterButton_Click(object sender, RoutedEventArgs e)
    {
        var username = UsernameBox.Text.Trim();
        var password = PasswordBox.Password;

        if (string.IsNullOrEmpty(username) || string.IsNullOrEmpty(password))
        {
            ShowChat(L.Get("ui.account.enter_credentials"));
            return;
        }

        if (AccountNameProblem(username) is { } problem)
        {
            ShowChat(problem);
            return;
        }

        var result = await _apiClient.RegisterAsync(username, $"{username}@pitcrew.local", password);

        if (result.Success)
        {
            ShowChat(L.Get("ui.account.created"));
        }
        else
        {
            ShowChat(result.Error ?? L.Get("ui.account.register_failed"));
        }
    }

    private void LogoutButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentSessionId > 0) { ShowChat(L.Get("ui.account.finish_recording")); return; }
        LogAction("LogoutButton");
        InvalidateProfileOperations();
        _apiClient.Logout();
        if (File.Exists(_credentialsPath))
            File.Delete(_credentialsPath);

        SwitchToAnonymousStorage(profileInvalidated: true);
        ShowChat(L.Get("ui.account.logged_out"));
    }

    // async void: een uitzondering hierin komt nergens terecht en neemt het hele
    // proces mee. Alles opvangen dus - een mislukte ratingophaling mag de app
    // niet afsluiten.
    private async void UpdateLoginUI(bool loggedIn, string? username)
    {
        try
        {
            LoginSection.Visibility = loggedIn ? Visibility.Collapsed : Visibility.Visible;
            LoggedInSection.Visibility = loggedIn ? Visibility.Visible : Visibility.Collapsed;
            if (loggedIn)
            {
                LoggedInText.Text = L.Get("ui.account.logged_in_as", username);
                // A name that is an email address is public: ask for another. Then, once, whether sessions may go to the server.
                if (!PromptRenameIfEmail()) PromptAutoSyncOnce();
                _ = RefreshSteamAsync();
                _ = RefreshRecoveryStatusAsync();
                _ = LoadDisplayNameAsync();
                ExportMyDataButton.Content = L.Get("ui.account.export_button");
                DeleteAccountButton.Content = L.Get("ui.account.delete_button");
                if (_experimentStarted) _ = LoadExperimentAsync();   // your own result this week, and one waiting to be sent
                await LoadRatingsAsync();
            }
            else
            {
                if (_experimentStarted) ShowExperimentCard();
                RatingsPanel.Visibility = Visibility.Collapsed;
                HudRatingBadge.Visibility = Visibility.Collapsed;
                _coachingEngine.PlayerSpokenName = "";   // logged out: Fred and Ed use the game's name again
            }
        }
        catch (Exception ex)
        {
            LogAction("UpdateLoginUIError", ex.Message);
        }
    }

    private void SwitchToUserStorage(string username)
    {
        InvalidateProfileOperations();
        App.StartupLog($"    [Switch] BEGIN username={username}");
        var usersRoot = IOPath.Combine(_pitcrewFolder, "Users");
        var userFolder = IOPath.Combine(usersRoot, UserFolders.FolderName(username, usersRoot));
        Directory.CreateDirectory(userFolder);

        _credentialsPath = IOPath.Combine(userFolder, "credentials.json");
        _aiSettingsPath = IOPath.Combine(userFolder, "ai_settings.json");

        var userDataFolder = IOPath.Combine(userFolder, "Data");
        App.StartupLog($"    [Switch] LocalStore.Initialize({userDataFolder})...");
        _offlineCoaching = null;   // another database: its reports and cache are another driver's
        if (_localStore.Initialize(userDataFolder))
        {
            _localRecordCount = _localStore.TotalRecords;
            App.StartupLog($"    [Switch] DB OK, records={_localStore.TotalRecords}");
            StartRetention(_localStore.GetDatabasePath());
            // NOTE: LoadUiSettings is handled in OnLoaded after full init
        }
        else
        {
            App.StartupLog("    [Switch] LocalStore.Initialize FAILED");
        }

        // Migrate legacy credentials if they exist in root folder
        var legacyCreds = IOPath.Combine(_pitcrewFolder, "credentials.json");
        if (File.Exists(legacyCreds) && legacyCreds != _credentialsPath)
        {
            try { File.Delete(legacyCreds); } catch { }
        }
        var legacyAi = IOPath.Combine(_pitcrewFolder, "ai_settings.json");
        if (File.Exists(legacyAi) && legacyAi != _aiSettingsPath)
        {
            try
            {
                if (!File.Exists(_aiSettingsPath))
                    File.Move(legacyAi, _aiSettingsPath);
                else
                    File.Delete(legacyAi);
            }
            catch { }
        }
        App.StartupLog("    [Switch] END");
    }

    private async Task<bool> FindAndLoadUserCredentials()
    {
        try
        {
            App.StartupLog("    [Creds] START");
            // First check per-user folders
            var usersFolder = IOPath.Combine(_pitcrewFolder, "Users");
            App.StartupLog($"    [Creds] usersFolder={usersFolder}, exists={Directory.Exists(usersFolder)}");
            if (Directory.Exists(usersFolder))
            {
                var dirs = Directory.GetDirectories(usersFolder);
                App.StartupLog($"    [Creds] Found {dirs.Length} user dirs");
                foreach (var userDir in dirs)
                {
                    var credsPath = IOPath.Combine(userDir, "credentials.json");
                    App.StartupLog($"    [Creds] Checking {credsPath}, exists={File.Exists(credsPath)}");
                    if (File.Exists(credsPath))
                    {
                        App.StartupLog("    [Creds] Loading credentials...");
                        if (await _apiClient.LoadCredentialsAsync(credsPath))
                        {
                            App.StartupLog("    [Creds] LoadCredentialsAsync OK");
                            var username = _apiClient.Username ?? IOPath.GetFileName(userDir);
                            App.StartupLog($"    [Creds] SwitchToUserStorage({username})...");
                            SwitchToUserStorage(username);
                            App.StartupLog("    [Creds] SwitchToUserStorage OK");
                            return true;
                        }
                        App.StartupLog("    [Creds] LoadCredentialsAsync returned false");
                    }
                }
            }

            // Fallback: check legacy root credentials
            var legacyCreds = IOPath.Combine(_pitcrewFolder, "credentials.json");
            App.StartupLog($"    [Creds] Legacy check: {legacyCreds}, exists={File.Exists(legacyCreds)}");
            if (File.Exists(legacyCreds))
            {
                App.StartupLog("    [Creds] Loading legacy credentials...");
                if (await _apiClient.LoadCredentialsAsync(legacyCreds))
                {
                    var username = _apiClient.Username;
                    App.StartupLog($"    [Creds] Legacy loaded, username={username}");
                    if (!string.IsNullOrEmpty(username))
                    {
                        SwitchToUserStorage(username);
                        await _apiClient.SaveCredentialsAsync(_credentialsPath);
                        App.StartupLog("    [Creds] Legacy migrated OK");
                        return true;
                    }
                }
            }

            App.StartupLog("    [Creds] No credentials found");
            return false;
        }
        catch (Exception ex)
        {
            App.StartupLog($"    [Creds] EXCEPTION: {ex}");
            return false;
        }
    }

    private void SyncLog(string message)
    {
        // Same instance as PitCrewApiClient.SyncFileLog: one lock, one rotation for sync.log.
        var line = $"[{DateTime.Now:HH:mm:ss.fff}] {message}";
        AppLog.Sync.Append(line + Environment.NewLine);
        System.Diagnostics.Debug.WriteLine($"[Sync] {message}");
    }

    private async void SyncButton_Click(object sender, RoutedEventArgs e)
    {
        LogAction("SyncButton", "pressed");
        await PerformSyncAsync();
    }

    /// <summary>
    /// Performs full data sync (push + pull). Called by Sync button and auto-sync during/after session.
    /// When silent=true (auto-sync), no ShowChat messages are displayed to avoid cluttering the hub.
    /// </summary>
    private async Task PerformSyncAsync(bool silent = false)
    {
        if (_accountActionBusy || _profileSwitching) return;
        using var lease = _profileSync.TryBegin();
        if (lease == null) return;
        _syncInProgress = true;
        try
        {
            await PerformSyncCoreAsync(silent, lease.Token);
        }
        catch (OperationCanceledException)
        {
            SyncLog("Sync stopped: profile changed or window closed");
        }
        catch (Exception ex) when (_closing && ex is ObjectDisposedException or InvalidOperationException)
        {
            // Closing the window while a sync is still pulling: the database and the HTTP client are
            // disposed under it. The rest of the sync is picked up next time (push is per unsynced flag,
            // pull per offset), so this ends quietly instead of raising an error dialog on exit.
            SyncLog($"Sync stopped: the app is closing ({ex.GetType().Name})");
        }
        catch (Exception ex)
        {
            SyncLog($"Sync failed: {ex.Message}");
            if (!silent) ShowSyncResult(L.Get("ui.coach.sync_error", ex.Message));
        }
        finally { _syncInProgress = false; }
    }

    /// <summary>A sync's message, in the HUD's text box and under the button: the box is behind the settings drawer.</summary>
    private void ShowSyncResult(string message)
    {
        ShowChat(message);
        SyncResultText.Text = message;
        SyncResultText.Visibility = Visibility.Visible;
    }

    /// <summary>Corner passes sent per sync at most (batches of PitCrewApiClient.CornerBatchSize).</summary>
    private const int CornerBatchesPerSync = 20;

    private async Task PerformSyncCoreAsync(bool silent, CancellationToken cancellationToken)
    {
        SyncLog("=== SYNC STARTED ===");

        if (!_apiClient.IsLoggedIn)
        {
            SyncLog("ABORT: Not logged in");
            if (!silent) ShowSyncResult(L.Get("ui.sync.login_first"));
            return;
        }
        SyncLog($"Logged in: {_apiClient.IsLoggedIn}");

        var stats = _localStore.GetSyncStats();
        SyncLog($"Stats: UnsyncedSessions={stats.UnsyncedSessions}, UnsyncedTelemetry={stats.UnsyncedTelemetry}, UnsyncedLapTimes={stats.UnsyncedLapTimes}");

        bool hasPushWork = stats.UnsyncedSessions > 0 || stats.UnsyncedTelemetry > 0 || stats.UnsyncedLapTimes > 0
            || _localStore.HasPendingTelemetryBatches();

        // Analyse on every sync, not only after an upload: the server only runs what is still waiting, so a session whose
        // analysis failed earlier (server busy, lap times late) is picked up next time and the ratings follow.
        bool analyse = true;
        if (!silent)
        {
            if (hasPushWork)
                ShowSyncResult(L.Get("ui.sync.syncing", stats.UnsyncedSessions, stats.UnsyncedTelemetry));
            else
                ShowSyncResult(L.Get("ui.sync.checking_new"));
        }

        bool currentWaits = false;   // the session being recorded: "up to date" would not be true (6 November 2026, the owner)
        int successCount = 0;
        int totalTelemetry = 0;
        int totalLapTimes = 0;

        // ====== PUSH PHASE ======
        if (hasPushWork)
        {
        var unsyncedSessions = _localStore.GetUnsyncedSessions();
        SyncLog($"GetUnsyncedSessions returned {unsyncedSessions.Count} sessions");

        foreach (var session in unsyncedSessions)
        {
            // The session that is still being recorded waits for the sync at its end. Uploaded "until done" while the car
            // drove, the loop never was: every round found the one or two frames recorded since the last one. On 2 October it
            // made 22,000 requests in 48 minutes, each with a database read and write on the UI thread. And a session analysed
            // on the server halfway through is not analysed again.
            if (session.LocalId == _localStore.CurrentSessionId)
            {
                SyncLog($"Skipping session {session.LocalId}: still recording, uploaded when it ends");
                currentWaits = true;
                continue;
            }
            SyncLog($"Processing new session: LocalId={session.LocalId}, Track={session.Track}, Game={session.GameName}");

            // 1. Create session on server (no telemetry payload, sent separately)
            var lapTimes = _localStore.GetUnsyncedLapTimes(session.LocalId);
            SyncLog($"  LapTimes to sync: {lapTimes.Count}");
            var result = await _apiClient.SyncSessionAsync(session, new List<SyncTelemetry>(), new List<SyncLapTime>(), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (!result.Success)
            {
                SyncLog($"  SESSION SYNC FAILED: {result.Error}");
                if (result.Error == "TOKEN_EXPIRED")
                {
                    if (!silent) ShowChat(L.Get("ui.sync.session_expired"));
                    SyncLog("ABORT: Token expired, stopping sync");
                    return;
                }
                if (result.Error == PitCrewApiClient.SessionDeleted)
                {
                    // Deleted on the website: it stays on this PC and is no longer offered to the server
                    _localStore.ForgetServerCopy(session.LocalId);
                    SyncLog($"  Session {session.LocalId} was deleted on the server: kept here, not uploaded again");
                    continue;
                }
                if (!silent) ShowChat(L.Get("ui.sync.session_failed", session.Track, result.Error));
                continue;
            }

            int serverSessionId = result.ServerSessionId;
            SyncLog($"  Session created on server: serverSessionId={serverSessionId}");
            // At once, not after the telemetry: an app closed halfway through the upload left a server session it no longer
            // knew, and the next sync made a second one with the rest of the telemetry (review PC-005, 11 Oct 2026). With
            // the id stored the rest goes to the same session through the resume below (GetPartialSyncedSessions).
            _localStore.StoreServerSessionId(session.LocalId, serverSessionId);
            successCount++;

            // 2. Mark lap times as synced individually: only the ones the server took (review PC-002, 11 Oct 2026: one lap
            // that got through marked every lap of the session synced, and a failed one was never sent again)
            if (result.LapTimesSynced > 0)
            {
                _localStore.MarkLapTimesSynced(result.SyncedLapIds);
                totalLapTimes += result.LapTimesSynced;
                SyncLog($"  LapTimes synced: {result.LapTimesSynced}");
            }

            // 3. Upload ALL telemetry in batches until done
            const int batchSize = PitCrewApiClient.TelemetryBatchSize;
            bool telemetryFailed = false;
            int sessionTelemetry = 0;
            while (true)
            {
                var batch = _localStore.GetTelemetryUploadBatch(session.LocalId, serverSessionId, batchSize, _apiClient.PrepareTelemetryBatch);
                SyncLog($"  Batch: {(batch?.RowIds.Count ?? 0)} records for session {session.LocalId}");
                if (batch == null) break;

                var sw = System.Diagnostics.Stopwatch.StartNew();
                var batchSent = await _apiClient.SendPreparedTelemetryBatchAsync(batch, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (batchSent)
                {
                    sw.Stop();
                    _localStore.CompleteTelemetryUploadBatch(session.LocalId, batch);
                    totalTelemetry += (batch?.RowIds.Count ?? 0);
                    sessionTelemetry += (batch?.RowIds.Count ?? 0);
                    SyncLog($"  Batch OK: {(batch?.RowIds.Count ?? 0)} records in {sw.ElapsedMilliseconds}ms (total: {totalTelemetry})");
                    if (!silent) ShowChat(L.Get("ui.sync.telemetry_sent", totalTelemetry, session.Track));
                }
                else
                {
                    sw.Stop();
                    SyncLog($"  BATCH FAILED after {sw.ElapsedMilliseconds}ms for session {session.Track}");
                    if (!silent) ShowChat(L.Get("ui.sync.batch_failed", session.Track));
                    telemetryFailed = true;
                    break;
                }
            }

            if (telemetryFailed && _apiClient.WasDeletedOnServer(serverSessionId))
            {
                // Deleted on the website while it was being uploaded: it stays on this PC and is not retried
                _localStore.ForgetServerCopy(session.LocalId);
                SyncLog($"  Session {session.LocalId} was deleted on the server during the upload: kept here, not uploaded again");
                continue;
            }

            // 4. Mark session as synced ONLY if all telemetry uploaded successfully
            if (!telemetryFailed)
            {
                _localStore.MarkSessionSynced(session.LocalId, serverSessionId);
                SyncLog($"  Session FULLY synced: {sessionTelemetry} telemetry records");
                _ = UploadCornerCoachAsync(session.LocalId, serverSessionId);   // Jack's corner work for the website
            }
            else
            {
                // Store server_id so we can resume telemetry upload later, but keep synced=0
                _localStore.StoreServerSessionId(session.LocalId, serverSessionId);
                SyncLog($"  Session PARTIALLY synced: {sessionTelemetry} of ? records, will retry");
                if (!silent) ShowChat(L.Get("ui.sync.partial", session.Track));
            }
        }

        // 5. Resume telemetry upload for partially synced sessions (server_id set but telemetry unsynced)
        var partialSessions = _localStore.GetPartialSyncedSessions();
        SyncLog($"GetPartialSyncedSessions returned {partialSessions.Count} sessions");
        foreach (var (localId, serverId, track) in partialSessions)
        {
            if (localId == _localStore.CurrentSessionId)
            {
                SyncLog($"Skipping partial session {localId}: still recording, uploaded when it ends");
                currentWaits = true;
                continue;
            }
            SyncLog($"Resuming partial session: LocalId={localId}, ServerId={serverId}, Track={track}");
            const int batchSize = PitCrewApiClient.TelemetryBatchSize;
            bool resumed = false;
            bool allDone = true;
            int sessionTelemetry = 0;
            while (true)
            {
                var batch = _localStore.GetTelemetryUploadBatch(localId, serverId, batchSize, _apiClient.PrepareTelemetryBatch);
                SyncLog($"  Resume batch: {(batch?.RowIds.Count ?? 0)} records for session {localId}");
                if (batch == null) break;

                if (!resumed)
                {
                    if (!silent) ShowChat(L.Get("ui.sync.resuming_telemetry", track));
                    resumed = true;
                }

                var sw = System.Diagnostics.Stopwatch.StartNew();
                var batchSent = await _apiClient.SendPreparedTelemetryBatchAsync(batch, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (batchSent)
                {
                    sw.Stop();
                    _localStore.CompleteTelemetryUploadBatch(localId, batch);
                    totalTelemetry += (batch?.RowIds.Count ?? 0);
                    sessionTelemetry += (batch?.RowIds.Count ?? 0);
                    SyncLog($"  Resume batch OK: {(batch?.RowIds.Count ?? 0)} records in {sw.ElapsedMilliseconds}ms (total: {totalTelemetry})");
                    if (!silent) ShowChat(L.Get("ui.sync.telemetry_sent", totalTelemetry, track));
                }
                else
                {
                    sw.Stop();
                    SyncLog($"  RESUME BATCH FAILED after {sw.ElapsedMilliseconds}ms for {track}");
                    allDone = false;
                    if (_apiClient.WasDeletedOnServer(serverId))
                    {
                        _localStore.ForgetServerCopy(localId);   // deleted on the website: kept here, not retried
                        SyncLog($"  Session {localId} was deleted on the server: kept here, not uploaded again");
                        break;
                    }
                    if (!silent) ShowChat(L.Get("ui.sync.resume_failed", track));
                    break;
                }
            }

            if (allDone)
            {
                _localStore.MarkSessionSynced(localId, serverId);
                successCount++;
                _ = UploadCornerCoachAsync(localId, serverId);   // Jack's corner work for the website
                SyncLog($"  Partial session COMPLETED: {sessionTelemetry} telemetry records");
            }
            else
            {
                SyncLog($"  Partial session STILL INCOMPLETE: {sessionTelemetry} records sent this round");
            }
        }

        UpdateSettingsInfo();
        SyncLog($"=== PUSH COMPLETE: {successCount} sessions, {totalTelemetry} telemetry, {totalLapTimes} lap times ===");
        if (!silent && (successCount > 0 || totalTelemetry > 0 || totalLapTimes > 0))
            ShowChat(L.Get("ui.sync.upload_done", successCount, totalTelemetry, totalLapTimes));

        analyse = true;
        } // end hasPushWork

        // ====== ORPHANED LAP TIMES: sync lap times for already-synced sessions ======
        var sessionsWithOrphanedLaps = _localStore.GetSessionsWithUnsyncedLapTimes();
        if (sessionsWithOrphanedLaps.Count > 0)
        {
            SyncLog($"Found {sessionsWithOrphanedLaps.Count} synced sessions with unsynced lap times");
            foreach (var (localId, serverId, track) in sessionsWithOrphanedLaps)
            {
                var orphanedLaps = _localStore.GetUnsyncedLapTimes(localId);
                SyncLog($"  Session {localId} ({track}): {orphanedLaps.Count} orphaned lap times");
                var syncedIds = new List<int>();
                foreach (var lap in orphanedLaps)
                {
                    var lapSent = await _apiClient.SendLapTimeAsync(serverId, lap);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (lapSent)
                        syncedIds.Add(lap.LocalId);
                }
                if (syncedIds.Count == 0 && _apiClient.WasDeletedOnServer(serverId))
                {
                    _localStore.ForgetServerCopy(localId);   // deleted on the website: its laps stay here, not retried
                    SyncLog($"  Session {localId} was deleted on the server: its laps stay here");
                    continue;
                }
                int syncedCount = syncedIds.Count;
                if (syncedCount > 0)
                {
                    _localStore.MarkLapTimesSynced(syncedIds);
                    totalLapTimes += syncedCount;
                    SyncLog($"  Synced {syncedCount} orphaned lap times for {track}");
                    if (!silent) ShowChat(L.Get("ui.sync.laps_synced", syncedCount, track));
                }
            }
            UpdateSettingsInfo();
            analyse = true;
        }

        // ====== CORNER PASSES: the corner detection's passes of sessions on the server (CornerPassUpload) ======
        // Before the analysis, which summarises them per corner.
        var (cornerPasses, _) = await CornerPassUpload.RunAsync(_localStore, _apiClient.SendCornerPassesAsync, CornerBatchesPerSync, SyncLog, cancellationToken);
        if (cornerPasses > 0) analyse = true;

        // The durable queue survives a lost completion response or restart. Never release analysis before every frame/lap ACK.
        foreach (var (localId, serverId) in _localStore.GetReadyUploadCompletions())
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool completed = await _apiClient.CompleteSessionUploadAsync(serverId, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (completed) _localStore.MarkUploadCompletionSent(localId, serverId);
        }

        // Analyse and update ratings only now, after the lap times. The analysis used to run between the telemetry and the lap
        // times of a session; the server's run-all skips sessions it analysed before, so best lap, average, consistency and
        // laps stayed empty on the Jack tab (28 September).
        if (analyse)
        {
            try
            {
                var runResult = await _apiClient.RunAnalysisAllAsync();
                cancellationToken.ThrowIfCancellationRequested();
                if (runResult != null && runResult.Analyzed > 0)
                {
                    SyncLog($"Analysis completed: {runResult.Analyzed} sessions analyzed");
                    if (!silent) ShowChat(L.Get("ui.sync.sessions_analyzed", runResult.Analyzed));
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                SyncLog($"Analysis error: {ex.Message}");
            }
        }

        // Drift-runs zijn klein en los van sessies: altijd meesturen.
        cancellationToken.ThrowIfCancellationRequested();
        await UploadDriftRunsAsync();
        cancellationToken.ThrowIfCancellationRequested();
        await UploadModeRunsAsync();
        cancellationToken.ThrowIfCancellationRequested();

        // ====== PULL PHASE ======
        SyncLog("=== PULL PHASE STARTED ===");
        if (!silent) ShowChat(L.Get("ui.sync.checking_server"));
        int pullCount = 0;
        int pullTelemetry = 0;
        int pullLaps = 0;

        try
        {
            pullCount = await CloudCache.RefreshIndexAsync(cancellationToken, count => { if (!silent && count % 10 == 0) ShowChat(L.Get("ui.sync.index_progress", count)); });

        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            SyncLog($"PULL PHASE ERROR: {ex.Message}");
            if (!silent) ShowChat(L.Get("ui.sync.pull_error", ex.Message));
        }

        // Final summary
        SyncLog($"=== SYNC COMPLETE: Push={successCount}s/{totalTelemetry}t/{totalLapTimes}l, Pull={pullCount}s/{pullTelemetry}t/{pullLaps}l ===");
        if (!silent)
        {
            if (pullCount > 0)
                ShowSyncResult(L.Get("ui.sync.index_ready", pullCount));
            else if (successCount > 0 || totalTelemetry > 0)
                ShowSyncResult(L.Get("ui.sync.complete_uploaded", successCount, totalTelemetry, totalLapTimes));
            else if (!currentWaits)
                ShowSyncResult(L.Get("ui.sync.up_to_date"));
            if (currentWaits) ShowSyncResult(L.Get("ui.sync.current_waits"));
        }

        cancellationToken.ThrowIfCancellationRequested();
        await LoadRatingsAsync();
        UpdateSettingsInfo();
    }

    private void ResetSyncButton_Click(object sender, RoutedEventArgs e)
    {
        if (_syncInProgress) return;
        var result = MessageBox.Show(
            L.Get("ui.sync.reset_confirm"),
            L.Get("ui.sync.reset_title"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (result == MessageBoxResult.Yes)
        {
            LogAction("ResetSync", "User confirmed reset");
            _localStore.ResetSyncStatus();
            UpdateSettingsInfo();
            var stats = _localStore.GetSyncStats();
            LogAction("ResetSyncDone", $"After reset: sessions={stats.UnsyncedSessions}, telemetry={stats.UnsyncedTelemetry}, laptimes={stats.UnsyncedLapTimes}");
            ShowChat(L.Get("ui.sync.reset_done"));
        }
    }

    private void UpdateSettingsInfo()
    {
        if (_closing) return;   // the database is disposed while the window closes
        DbPathText.Text = L.Get("ui.settings.db_path", _localStore.GetDatabasePath());
        var sizeKb = _localStore.GetDatabaseSize() / 1024.0;
        DbSizeText.Text = L.Get("ui.settings.db_size", sizeKb, _localStore.TotalRecords);
        var stats = _localStore.GetSyncStats();
        UnsyncedSessionsText.Text = L.Get("ui.settings.sessions_waiting", stats.UnsyncedSessions);
        UnsyncedTelemetryText.Text = L.Get("ui.settings.telemetry_records", stats.UnsyncedTelemetry);
        UnsyncedLapTimesText.Text = L.Get("ui.settings.lap_times", stats.UnsyncedLapTimes);
        UnsyncedCoachText.Text = L.Get("ui.settings.coach_settings", _localStore.GetUnsyncedCoachSettingsCount());
        UpdateBeamNGStatus();
        UpdateAcStatus();
        UpdateRallyStatus();
        FillDriftModeCombo(); // ook als het herstellen van instellingen eerder misging
    }

    #endregion

    #region Telemetry

    private void OnTelemetryTick(object? sender, EventArgs e)
    {
        var t = _memoryReader.ReadTelemetry();
        NoteRaceRoomState();
        NoteGripChannels(t);
        EnrichTrackLimits(t);
#if DEBUG
        _trackResearch?.Record(_currentGameType, t, _currentGameType == "AMS2" ? _trackGeometry.Status.ToString() : null, Replaying);
#endif
        if (Replaying) ReplayTick();

        // Auto-detect game when current reader has no data
        if (t == null)
        {
            AutoDetectGame();
        }
        else
        {
            _noGameChecks = 0;
        }
        if (t != null && string.IsNullOrEmpty(GameLabel.Text))
        {
            // First successful read — show which game we're connected to
            GameLabel.Text = GameLabelFor(_currentGameType);
        }

        // Record to debug log (even null frames are useful - shows connection state)
        if (_debugRecorder.IsRecording)
        {
            _debugRecorder.RecordFrame(t, BuildDiagnostics());
        }
        
        if (t == null) { _coachingEngine.CheckReplayFeed(); return; }
        // The frame through the coaches, the recording and the rest, in their order (SessionHost); the screen's part and the
        // logic still in this window come back through its hooks (MainWindow.Host.cs).
        _host.Tick(t);
    }

    /// <summary>
    /// The time to the car in front and the car behind in the standings, from the field's timing points (ParticipantTracker,
    /// as Fred measures his gaps); null where there is no such car or no measure yet.
    /// </summary>
    private (float? Ahead, float? Behind) FieldGaps()
    {
        var field = _participantTracker.Field;
        var me = field.FirstOrDefault(d => d.IsPlayer);
        if (me == null) return (null, null);
        var ahead = field.FirstOrDefault(d => d.Position == me.Position - 1);
        var behind = field.FirstOrDefault(d => d.Position == me.Position + 1);
        return (ahead != null ? _participantTracker.GapBetween(ahead.Name, me.Name) : null,
                behind != null ? _participantTracker.GapBetween(me.Name, behind.Name) : null);
    }

    /// <summary>De brandstofstrategie voor de HUD; dezelfde rekensom die Carlo doet.</summary>
    private readonly PitCrewSharp.Core.FuelModel _hudFuel = new();

    // Boven dit deel van het toerental is opschakelen optimaal - de gear-doos
    // knippert dan. Vlak onder de begrenzer, want zonder de vermogenskromme per
    // auto is dat de veilige algemene grens.
    private const float ShiftFlashRpmFraction = 0.97f;
    // With the power curve (the car's measured engine): the flash starts this share of the gear's own shift point.
    private const float ShiftFlashLead = 0.985f;
    private static readonly Brush GearBoxNormal = new SolidColorBrush(Color.FromRgb(0xE6, 0x39, 0x46));
    private static readonly Brush GearBoxShift = new SolidColorBrush(Color.FromRgb(0x39, 0xE6, 0x4E));

    private void UpdateUI(TelemetryData t)
    {
        // Speed & Gear
        SpeedText.Text = ((int)t.SpeedKph).ToString();
        // Gear-doos knippert als opschakelen optimaal is (volle en mini-HUD).
        ShowGear(t.Gear, t.RPM, t.MaxRPM, t.NumGears, _coachingEngine?.UpshiftRpm(t.Gear));

        // RPM (vertical bar)
        RpmText.Text = $"{(int)Math.Max(0, t.RPM)}";
        var rpmPct = t.MaxRPM > 0 ? Math.Clamp(t.RPM / t.MaxRPM, 0f, 1f) : 0f;
        RpmBar.Height = rpmPct * 50;
        RpmBar.Background = rpmPct > 0.9 ? Brushes.Red : rpmPct > 0.75 ? Brushes.Orange : DeltaAheadBrush;

        // Lap delta timer — main timer shows delta, not lap time
        UpdateDeltaTimer(t);

        // Gap to car ahead / behind: the game's own, else the field's timing (ACC gave none on 26 October 2026, AC has none)
        // A game's "no car there" is zero or negative (Le Mans Ultimate gives -1 behind the last car, and showed "-1.00s").
        var (fieldAhead, fieldBehind) = t.SplitTimeAhead <= 0 || t.SplitTimeBehind <= 0 ? FieldGaps() : (null, null);
        float splitAhead = t.SplitTimeAhead > 0 ? t.SplitTimeAhead : fieldAhead ?? 0;
        float splitBehind = t.SplitTimeBehind > 0 ? t.SplitTimeBehind : fieldBehind ?? 0;
        var gapAhead = splitAhead > 0 ? $"{splitAhead:F2}s" : "";
        var gapBehind = splitBehind > 0 ? $"{splitBehind:F2}s" : "";
        GapAheadText.Text = gapAhead;
        GapBehindText.Text = gapBehind;
        // Mini-HUD: hetzelfde; een streepje als er niemand voor of achter je zit.
        MiniGapAheadText.Text = gapAhead.Length > 0 ? gapAhead : "—";
        MiniGapBehindText.Text = gapBehind.Length > 0 ? gapBehind : "—";

        // Track/Car/Session info
        TrackText.Text = string.IsNullOrEmpty(t.TrackName) ? L.Get("ui.hud.no_track") : t.TrackName;
        CarText.Text = string.IsNullOrEmpty(t.CarName) ? L.Get("ui.hud.no_car") : t.CarName;
        SessionText.Text = t.SessionState.ToString();

        // Position & Fuel
        PositionText.Text = t.Position > 0 ? $"{t.Position}/{t.NumParticipants}" : "-/-";
        FuelText.Text = $"{t.FuelLiters:F1}L";

        // Brandstofstrategie: tijd en ronden tot leeg.
        if (!_coachingEngine.ReplayWatching && !_coachingEngine.ReplayViewingOverride)
            _hudFuel.Update(t.FuelLiters, (int)t.LapsCompleted, t.LastLapTime, t.PitMode != PitMode.None);
        var litersNu = t.FuelLiters;
        var rondenTotLeeg = _hudFuel.LapsTillEmpty(litersNu);
        var secTotLeeg = _hudFuel.SecondsTillEmpty(litersNu);
        if (rondenTotLeeg >= 0)
        {
            FuelLapsText.Text = L.Get("ui.hud.laps_remaining", rondenTotLeeg);
            FuelTimeText.Text = secTotLeeg >= 0
                ? $"{(int)(secTotLeeg / 60)}:{(int)(secTotLeeg % 60):00}"
                : "--:--";
        }
        else
        {
            FuelLapsText.Text = L.Get("ui.hud.laps_none");
            FuelTimeText.Text = "--:--";
        }
        MiniFuelLapsText.Text = FuelLapsText.Text;
        MiniFuelTimeText.Text = FuelTimeText.Text;

        // Tyre info & slip angle
        UpdateTyreInfo(t);
        UpdateSlipAngleCar(t);
        ShowBrakeMeter();   // the brake trainer's meter on top of the HUD (MainWindow.BrakeTrainer)
    }

    private void UpdatePedalGraph(float throttle, float brake)
    {
        // Add new values, remove old
        _throttleHistory.Dequeue();
        _throttleHistory.Enqueue(throttle);
        _brakeHistory.Dequeue();
        _brakeHistory.Enqueue(brake);
        
        // Build polyline points
        var throttlePoints = new PointCollection();
        var brakePoints = new PointCollection();
        
        double canvasHeight = PedalCanvas.Height;
        double canvasWidth = PedalCanvas.Width;
        double xStep = canvasWidth / (GraphPoints - 1);
        
        int i = 0;
        foreach (var val in _throttleHistory)
        {
            double x = i * xStep;
            double y = canvasHeight - (val * canvasHeight);
            throttlePoints.Add(new Point(x, y));
            i++;
        }
        
        i = 0;
        foreach (var val in _brakeHistory)
        {
            double x = i * xStep;
            double y = canvasHeight - (val * canvasHeight);
            brakePoints.Add(new Point(x, y));
            i++;
        }
        
        ThrottleLine.Points = throttlePoints;
        BrakeLine.Points = brakePoints;
    }

    #region Tyre & Slip Angle Visualization

    private void InitTyreCanvas()
    {
        // Split: Left canvas = FL(top)+RL(bottom), Right canvas = FR(top)+RR(bottom)
        // Each canvas ~38px wide × 65px tall, 2 wheels stacked
        // Left canvas: outer|mid|inner|brake  (bars left, brake right = inner/toward car)
        // Right canvas: brake|inner|mid|outer  (brake left = inner/toward car, bars right)
        double barW = 6, barMaxH = 20, gap = 1;
        double groupW = barW * 3 + gap * 2; // ~20px
        double brakeR = 5; // brake disc radius
        double[] wheelY = { 9, 40 }; // top wheel, bottom wheel (9px leaves room for temp label above)
        Canvas[] canvases = { TyreCanvasLeft, TyreCanvasRight };
        System.Windows.Shapes.Rectangle[][] barArrays = { _tyreBarRectsLeft, _tyreBarRectsRight };
        TextBlock[][] labelArrays = { _tyreTempLabelsLeft, _tyreTempLabelsRight };
        System.Windows.Shapes.Ellipse[][] brakeArrays = { _brakeDiscsLeft, _brakeDiscsRight };
        TextBlock[][] brakeLabelArrays = { _brakeTempLabelsLeft, _brakeTempLabelsRight };

        for (int side = 0; side < 2; side++)
        {
            var canvas = canvases[side];
            // Left: bars at x=2, brake disc at x=25. Right: brake disc at x=8, bars at x=16.
            double wheelX = side == 0 ? 2 : 16;
            double brakeX = side == 0 ? 28 : 8;

            for (int w = 0; w < 2; w++)
            {
                // Temp label above each wheel
                var label = new TextBlock
                {
                    FontSize = 7, Foreground = new SolidColorBrush(Color.FromRgb(170, 170, 170)),
                    TextAlignment = TextAlignment.Center, Width = groupW
                };
                Canvas.SetLeft(label, wheelX);
                Canvas.SetTop(label, wheelY[w] - 9);
                canvas.Children.Add(label);
                labelArrays[side][w] = label;

                // 3-zone tyre temperature bars
                for (int b = 0; b < 3; b++)
                {
                    var rect = new System.Windows.Shapes.Rectangle
                    {
                        Width = barW, Height = barMaxH,
                        Fill = new SolidColorBrush(Color.FromRgb(51, 51, 51)),
                        RadiusX = 1, RadiusY = 1
                    };
                    Canvas.SetLeft(rect, wheelX + b * (barW + gap));
                    Canvas.SetTop(rect, wheelY[w]);
                    canvas.Children.Add(rect);
                    barArrays[side][w * 3 + b] = rect;
                }

                // Brake temp label above brake disc
                var brakeLabel = new TextBlock
                {
                    FontSize = 7, Foreground = new SolidColorBrush(Color.FromRgb(170, 170, 170)),
                    TextAlignment = TextAlignment.Center, Width = brakeR * 2 + 4
                };
                Canvas.SetLeft(brakeLabel, brakeX - brakeR - 2);
                Canvas.SetTop(brakeLabel, wheelY[w] - 9);
                canvas.Children.Add(brakeLabel);
                brakeLabelArrays[side][w] = brakeLabel;

                // Brake disc (circle on the inner side of the tyre)
                var disc = new System.Windows.Shapes.Ellipse
                {
                    Width = brakeR * 2, Height = brakeR * 2,
                    Fill = new SolidColorBrush(Color.FromRgb(51, 51, 51)),
                    Stroke = new SolidColorBrush(Color.FromArgb(40, 255, 255, 255)),
                    StrokeThickness = 0.5
                };
                Canvas.SetLeft(disc, brakeX - brakeR);
                Canvas.SetTop(disc, wheelY[w] + barMaxH / 2 - brakeR);
                canvas.Children.Add(disc);
                brakeArrays[side][w] = disc;
            }
        }
    }

    private void InitSlipAngleCanvas()
    {
        double cx = SlipAngleCanvas.Width / 2, cy = 24;
        double carW = 30, carH = 48;

        // Direction arrow (static, always points up)
        var arrow = new System.Windows.Shapes.Line
        {
            X1 = cx, Y1 = cy + 8, X2 = cx, Y2 = cy - 16,
            Stroke = new SolidColorBrush(Color.FromArgb(60, 78, 205, 196)),
            StrokeThickness = 1.2,
            StrokeDashArray = new DoubleCollection { 3, 3 }
        };
        SlipAngleCanvas.Children.Add(arrow);

        // Arrowhead
        var arrowHead1 = new System.Windows.Shapes.Line { X1 = cx, Y1 = cy - 16, X2 = cx - 3, Y2 = cy - 11, Stroke = arrow.Stroke, StrokeThickness = 1.2 };
        var arrowHead2 = new System.Windows.Shapes.Line { X1 = cx, Y1 = cy - 16, X2 = cx + 3, Y2 = cy - 11, Stroke = arrow.Stroke, StrokeThickness = 1.2 };
        SlipAngleCanvas.Children.Add(arrowHead1);
        SlipAngleCanvas.Children.Add(arrowHead2);

        // Car body group (rotatable)
        var carCanvas = new Canvas { Width = carW + 20, Height = carH + 10, RenderTransformOrigin = new Point(0.5, 0.5) };
        carCanvas.RenderTransform = _carRotateTransform;
        Canvas.SetLeft(carCanvas, cx - (carW + 20) / 2);
        Canvas.SetTop(carCanvas, cy - (carH + 10) / 2);
        SlipAngleCanvas.Children.Add(carCanvas);

        double offX = 10, offY = 5; // offset within carCanvas

        // Car body rect
        _carBodyRect = new System.Windows.Shapes.Rectangle
        {
            Width = carW, Height = carH,
            Fill = new SolidColorBrush(Color.FromArgb(15, 255, 255, 255)),
            Stroke = new SolidColorBrush(Color.FromRgb(102, 102, 102)),
            StrokeThickness = 1, RadiusX = 8, RadiusY = 8
        };
        Canvas.SetLeft(_carBodyRect, offX);
        Canvas.SetTop(_carBodyRect, offY);
        carCanvas.Children.Add(_carBodyRect);

        // Understeer glow (front)
        _carUndersteerGlow = new System.Windows.Shapes.Rectangle
        {
            Width = carW, Height = carH * 0.35, Opacity = 0,
            RadiusX = 8, RadiusY = 8,
            Fill = new SolidColorBrush(Color.FromArgb(180, 230, 57, 70))
        };
        Canvas.SetLeft(_carUndersteerGlow, offX);
        Canvas.SetTop(_carUndersteerGlow, offY);
        carCanvas.Children.Add(_carUndersteerGlow);

        // Oversteer glow (rear)
        _carOversteerGlow = new System.Windows.Shapes.Rectangle
        {
            Width = carW, Height = carH * 0.35, Opacity = 0,
            RadiusX = 8, RadiusY = 8,
            Fill = new SolidColorBrush(Color.FromArgb(180, 230, 57, 70))
        };
        Canvas.SetLeft(_carOversteerGlow, offX);
        Canvas.SetTop(_carOversteerGlow, offY + carH * 0.65);
        carCanvas.Children.Add(_carOversteerGlow);

        // Nose indicator
        _carNoseIndicator = new System.Windows.Shapes.Ellipse
        {
            Width = 5, Height = 5,
            Fill = new SolidColorBrush(Color.FromRgb(78, 205, 196))
        };
        Canvas.SetLeft(_carNoseIndicator, offX + carW / 2 - 2.5);
        Canvas.SetTop(_carNoseIndicator, offY + 3);
        carCanvas.Children.Add(_carNoseIndicator);

        // Wheels (4 small rectangles)
        double wW = 5, wH = 10;
        double[][] wheelPos = {
            new[] { offX - wW + 1, offY + carH * 0.15 },       // FL
            new[] { offX + carW - 1, offY + carH * 0.15 },      // FR
            new[] { offX - wW + 1, offY + carH * 0.65 },       // RL
            new[] { offX + carW - 1, offY + carH * 0.65 }       // RR
        };
        for (int i = 0; i < 4; i++)
        {
            _carWheelRects[i] = new System.Windows.Shapes.Rectangle
            {
                Width = wW, Height = wH,
                Fill = new SolidColorBrush(Color.FromRgb(85, 85, 85)),
                RadiusX = 1, RadiusY = 1
            };
            Canvas.SetLeft(_carWheelRects[i], wheelPos[i][0]);
            Canvas.SetTop(_carWheelRects[i], wheelPos[i][1]);
            carCanvas.Children.Add(_carWheelRects[i]);
        }

        // Slip angle label (below everything, not rotated); next to the canvas, not in it, so it is never clipped
        _slipAngleLabel = new TextBlock
        {
            FontSize = 9, FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(Color.FromRgb(78, 205, 196)),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 51, 0, 0)
        };
        SlipAnglePanel.Children.Add(_slipAngleLabel);
    }

    private void UpdateTyreInfo(TelemetryData t)
    {
        double barMaxH = 20;
        // Telemetry wheel order: 0=FL, 1=FR, 2=RL, 3=RR
        // Left canvas: wheel 0=FL(top), 1=RL(bottom) → telemetry idx 0,2
        // Right canvas: wheel 0=FR(top), 1=RR(bottom) → telemetry idx 1,3
        int[] leftIdx = { 0, 2 };   // FL, RL
        int[] rightIdx = { 1, 3 };  // FR, RR
        float[][] zoneTemps = {
            new[] { t.TyreTempLeft[0], t.TyreTempCenter[0], t.TyreTempRight[0] },
            new[] { t.TyreTempLeft[1], t.TyreTempCenter[1], t.TyreTempRight[1] },
            new[] { t.TyreTempLeft[2], t.TyreTempCenter[2], t.TyreTempRight[2] },
            new[] { t.TyreTempLeft[3], t.TyreTempCenter[3], t.TyreTempRight[3] }
        };
        float[] wear = t.TyreWear;

        // A bar's height is the tyre life left (1 = new). Every reader gives the worn fraction (0 = new, 1 = finished), AC
        // too since it converts its grip percentage (TyreWearScale); the HUD still read AC as "percent left", so an AC tyre
        // showed as worn flat. The middle bar no longer follows the pressure either: AMS2 gives kPa, so it was always full
        // there, while AC's psi pulled it down to three quarters.

        // Update left side (FL top, RL bottom)
        for (int w = 0; w < 2; w++)
        {
            int ti = leftIdx[w];
            float wearFactor = Math.Clamp(1.0f - wear[ti], 0f, 1f);
            for (int b = 0; b < 3; b++)
            {
                int idx = w * 3 + b;
                _tyreBarRectsLeft[idx].Fill = CachedBrush(TyreColor(zoneTemps[ti][b]));
                double h = barMaxH * wearFactor;
                _tyreBarRectsLeft[idx].Height = Math.Max(2, h);
                double baseY = w == 0 ? 9 : 40;
                Canvas.SetTop(_tyreBarRectsLeft[idx], baseY + (barMaxH - Math.Max(2, h)));
            }
            float avg = (zoneTemps[ti][0] + zoneTemps[ti][1] + zoneTemps[ti][2]) / 3f;
            _tyreTempLabelsLeft[w].Text = avg > 0 ? $"{(int)avg}°" : "";
            _tyreTempLabelsLeft[w].Foreground = CachedBrush(TyreColor(avg));
            int brakeIdx = leftIdx[w];
            float brakeT = SmoothBrakeTemp(brakeIdx, t.BrakeTemp[brakeIdx]);
            _brakeDiscsLeft[w].Fill = CachedBrush(BrakeColor(brakeT, rear: w == 1));
            _brakeTempLabelsLeft[w].Text = brakeT > 0 ? $"{(int)brakeT}°" : "";
            _brakeTempLabelsLeft[w].Foreground = CachedBrush(BrakeColor(brakeT, rear: w == 1));
        }

        // Update right side (FR top, RR bottom)
        for (int w = 0; w < 2; w++)
        {
            int ti = rightIdx[w];
            float wearFactor = Math.Clamp(1.0f - wear[ti], 0f, 1f);
            for (int b = 0; b < 3; b++)
            {
                int idx = w * 3 + b;
                _tyreBarRectsRight[idx].Fill = CachedBrush(TyreColor(zoneTemps[ti][b]));
                double h = barMaxH * wearFactor;
                _tyreBarRectsRight[idx].Height = Math.Max(2, h);
                double baseY = w == 0 ? 9 : 40;
                Canvas.SetTop(_tyreBarRectsRight[idx], baseY + (barMaxH - Math.Max(2, h)));
            }
            float avg = (zoneTemps[ti][0] + zoneTemps[ti][1] + zoneTemps[ti][2]) / 3f;
            _tyreTempLabelsRight[w].Text = avg > 0 ? $"{(int)avg}°" : "";
            _tyreTempLabelsRight[w].Foreground = CachedBrush(TyreColor(avg));
            int brakeIdxR = rightIdx[w];
            float brakeTR = SmoothBrakeTemp(brakeIdxR, t.BrakeTemp[brakeIdxR]);
            _brakeDiscsRight[w].Fill = CachedBrush(BrakeColor(brakeTR, rear: w == 1));
            _brakeTempLabelsRight[w].Text = brakeTR > 0 ? $"{(int)brakeTR}°" : "";
            _brakeTempLabelsRight[w].Foreground = CachedBrush(BrakeColor(brakeTR, rear: w == 1));
        }
    }

    private void UpdateSlipAngleCar(TelemetryData t)
    {
        // Calculate body slip angle from LocalVelocity
        float vx = t.LocalVelocity[0]; // lateral
        float vz = t.LocalVelocity[2]; // forward
        float slipAngleDeg = 0;
        if (Math.Abs(vz) > 1.0f)
            slipAngleDeg = (float)(Math.Atan2(vx, Math.Abs(vz)) * 180.0 / Math.PI);

        // Detect oversteer / understeer (matching website logic)
        float steerVal = t.Steering; // -1..1
        float steerAbs = Math.Abs(steerVal);
        float slipAbs = Math.Abs(slipAngleDeg);
        float expectedSlip = steerAbs * 8f;
        bool isOversteer = false, isUndersteer = false;
        float overIntensity = 0, underIntensity = 0;

        if (slipAbs > 3)
        {
            bool counterSteering = (steerVal > 0 && slipAngleDeg > 0) || (steerVal < 0 && slipAngleDeg < 0);
            if (counterSteering || slipAbs > expectedSlip * 1.5f)
            {
                isOversteer = true;
                overIntensity = Math.Min((slipAbs - 3) / 5f, 1f);
            }
        }
        if (!isOversteer && steerAbs > 0.15f)
        {
            if (slipAbs < expectedSlip * 0.5f)
            {
                isUndersteer = true;
                underIntensity = Math.Min((steerAbs - 0.15f) / 0.4f, 1f) * Math.Max(0, 1 - slipAbs / Math.Max(expectedSlip * 0.5f, 0.1f));
            }
        }

        // Update rotation
        _carRotateTransform.Angle = -slipAngleDeg;

        // Update glows
        if (_carOversteerGlow != null)
            _carOversteerGlow.Opacity = isOversteer ? 0.7 * overIntensity : 0;
        if (_carUndersteerGlow != null)
            _carUndersteerGlow.Opacity = isUndersteer ? 0.7 * underIntensity : 0;

        // Nose indicator color
        if (_carNoseIndicator != null)
            _carNoseIndicator.Fill = isUndersteer ? DeltaBehindBrush : DeltaAheadBrush;

        // Slip angle label
        if (_slipAngleLabel != null)
        {
            var slipColor = slipAbs < 3 ? Color.FromRgb(78, 205, 196) : (slipAbs < 8 ? Color.FromRgb(255, 217, 61) : Color.FromRgb(230, 57, 70));
            _slipAngleLabel.Foreground = CachedBrush(slipColor);
            // Only the number: "Slip -12.3°" was wider than the car, so the column grew and shrank with the text
            _slipAngleLabel.Text = slipAngleDeg.ToString("F1", L.Culture) + "°";
        }
    }

    private static readonly SolidColorBrush DeltaAheadBrush = Frozen(Color.FromRgb(78, 205, 196));
    private static readonly SolidColorBrush DeltaBehindBrush = Frozen(Color.FromRgb(230, 57, 70));

    // Frozen brushes per colour for the HUD's per-tick colours (tyre and brake temperatures, slip angle): the HUD made ~45
    // new brushes per tick at 20 ticks a second, and every new brush forces a redraw even when the colour did not change.
    private static readonly Dictionary<Color, SolidColorBrush> _brushCache = new();
    private static SolidColorBrush CachedBrush(Color c)
    {
        if (_brushCache.TryGetValue(c, out var b)) return b;
        if (_brushCache.Count > 2048) _brushCache.Clear();
        return _brushCache[c] = Frozen(c);
    }

    private static SolidColorBrush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    /// <summary>
    /// The delta of the running lap in the chosen mode, with the mode's tag next to it on both HUDs. The delta itself is
    /// DeltaTimer's (fed in HandleSession): empty while the timer does not run or there is no reference lap yet.
    /// </summary>
    private void UpdateDeltaTimer(TelemetryData t)
    {
        LogDeltaSplit(t);
        string tag = L.Get(_delta.Effective(_deltaMode) switch
        {
            DeltaMode.OtherPlayer => "ui.delta.tag.other_player",
            DeltaMode.PersonalBest => "ui.delta.tag.personal_best",
            DeltaMode.LastLap => "ui.delta.tag.last_lap",
            DeltaMode.Optimal => "ui.delta.tag.optimal",
            _ => "ui.delta.tag.session_best",
        });
        if (DeltaModeText.Text != tag) DeltaModeText.Text = tag;
        if (MiniDeltaModeText.Text != tag) MiniDeltaModeText.Text = tag;

        if (_delta.Delta(_deltaMode) is float delta)
        {
            string deltaStr = delta >= 0 ? $"+{delta:F2}" : $"{delta:F2}";
            var brush = delta <= 0 ? DeltaAheadBrush : DeltaBehindBrush;
            CurrentLapText.Text = deltaStr;
            CurrentLapText.Foreground = brush;
            MiniLapText.Text = deltaStr;
            MiniLapText.Foreground = brush;
        }
        else
        {
            CurrentLapText.Text = "";
            MiniLapText.Text = "";
        }
    }

    private int _deltaSplitSector = -1;

    /// <summary>
    /// At each sector line in AMS2: the game's own split (mSplitTime, the time against a best lap at the last sector line;
    /// the game does not say which best, nor does it share its live delta) next to this app's deltas, in sync.log as
    /// "DeltaSplit". After a drive that shows which lap the game compares with and how far apart the two are.
    /// </summary>
    private void LogDeltaSplit(TelemetryData t)
    {
        if (_currentGameType != "AMS2" || t.CurrentLapTime <= 0) { _deltaSplitSector = -1; return; }
        int sector = t.CurrentSector;
        if (sector == _deltaSplitSector) return;
        bool first = _deltaSplitSector < 0;
        _deltaSplitSector = sector;
        if (first) return;
        string D(DeltaMode m) => _delta.Delta(m) is float d ? d.ToString("+0.000;-0.000", System.Globalization.CultureInfo.InvariantCulture) : "-";
        LogAction("DeltaSplit", string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"lap {t.LapsCompleted + 1} sector {sector} at {t.LapDistance:F0} m: game {t.SplitTime:+0.000;-0.000} | SB {D(DeltaMode.SessionBest)} PB {D(DeltaMode.PersonalBest)} LAST {D(DeltaMode.LastLap)} OPT {D(DeltaMode.Optimal)} | best {t.BestLapTime:F3} pb {t.PersonalBestLapTime:F3}"));
    }

    /// <summary>
    /// A new session: the delta starts over for this track. Your personal best here with this car comes from the saved laps (read
    /// in the background), the rival's lap counts if it was driven on this track, and without a rival the fastest lap of other
    /// drivers here is fetched as a lap time.
    /// </summary>
    private async void StartDeltaSession(TelemetryData t)
    {
        int generation = ++_deltaGeneration;
        StartPersonalDeltaLoading();
        // Your best lap of the session before only carries over on the same track, layout and car (qualifying into the race,
        // before its frames are saved). In the career of 8 October the race at Buskerud kept the kart lap of Granja Viana as
        // personal best: a delta from the first lap on a track never driven, and -2.4 s against a lap that was not this track's.
        string combination = $"{_memoryReader.GameName}|{t.TrackName}|{t.TrackVariation}|{t.CarName}|{t.TrackLength:F0}";
        bool knownCombination = LocalTelemetryStore.KnownDeltaCircuit(_memoryReader.GameName, t.TrackName, t.TrackVariation, t.CarName, t.TrackLength);
        bool sameCombination = knownCombination && combination == _deltaCombination;
        _deltaCombination = combination;
        _delta.Reset(t.TrackLength, keepPersonalBest: sameCombination);
        _sessionBestLap = 0;
        _otherPlayersBestLap = 0;
        _deltaTrack = t.TrackName ?? "";
        _deltaTrackLength = t.TrackLength;
        ApplyDeltaPlayer();
        if (_deltaMode == DeltaMode.OtherPlayer && _deltaPlayerSessionId > 0 && !RivalDrivenHere())
            ShowChat(L.Get("ui.delta.other_track", _deltaPlayerTrack ?? ""));

        string track = t.TrackName ?? "", car = t.CarName ?? "";
        TryLoadPersonalDelta(t);
        try
        {
            if (!_apiClient.IsLoggedIn) return;
            // A rival chosen before logging in (the lap is fetched when there is a session to use it in).
            if (_deltaPlayerSessionId > 0 && _deltaPlayerTrace == null && RivalDrivenHere())
                await LoadOtherPlayerTraceAsync(_deltaPlayerUserId, _deltaPlayerSessionId);
            var others = await _apiClient.GetOtherPlayersBestLapAsync(track, car);
            if (generation != _deltaGeneration) return;
            _otherPlayersBestLap = others ?? 0;
            ApplyDeltaPlayer();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Delta] References for {track} / {car}: {ex.Message}");
        }
    }

    /// <summary>The chosen rival's session was on the track of this session (or there is no session yet to tell).</summary>
    private bool RivalDrivenHere() =>
        string.IsNullOrEmpty(_deltaPlayerTrack) || string.IsNullOrEmpty(_deltaTrack)
        || string.Equals(_deltaPlayerTrack, _deltaTrack, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The rival for the delta: the chosen driver's lap where it was driven here (as a trace, or as a lap time spread over your
    /// own best lap), and without a chosen driver the fastest lap of the others here, as a lap time.
    /// </summary>
    private void ApplyDeltaPlayer()
    {
        bool chosen = _deltaPlayerSessionId > 0 && _deltaPlayerBestLap > 0;
        bool here = chosen && RivalDrivenHere();
        _delta.OtherPlayer = here ? _deltaPlayerTrace : null;
        _delta.OtherPlayerLapTime = here ? _deltaPlayerBestLap : chosen ? 0f : _otherPlayersBestLap;
    }

    /// <summary>
    /// The rival's fastest valid lap of the chosen session as distance and lap time from the server, made into a trace the way
    /// the delta makes your own laps. Until 2 October 2026 the app asked the sync route for the raw telemetry, which only gives
    /// your own sessions (another driver's: 404), and stepped 2,000 rows a page through pages of 1,000: the rival delta always
    /// fell back to a lap time spread over your own lap. False when the server has no usable lap (or not the route yet).
    /// </summary>
    private async Task<bool> LoadOtherPlayerTraceAsync(int userId, int sessionId)
    {
        try
        {
            var resp = await _apiClient.GetCommunityLapTraceAsync(userId, sessionId);
            if (resp is not { } json || !json.TryGetProperty("trace", out var points)
                || points.ValueKind != System.Text.Json.JsonValueKind.Array)
                return false;
            float lapTime = GetJsonFloat(json, "lap_time");
            float length = GetJsonFloat(json, "track_length");
            if (length <= 0) length = _deltaTrackLength;
            var frames = new List<(float Distance, float Time)>();
            foreach (var p in points.EnumerateArray())
                if (p.ValueKind == System.Text.Json.JsonValueKind.Array && p.GetArrayLength() >= 2)
                    frames.Add((p[0].GetSingle(), p[1].GetSingle()));
            // Assetto Corsa sessions recorded before 28 September 2026 hold the place on the track's spline (0..1), not metres.
            if (length > 100 && frames.Count > 0 && frames.Max(f => f.Distance) <= 1.01f)
                frames = frames.Select(f => (f.Distance * length, f.Time)).ToList();
            var trace = LapTrace.FromFrames(frames, length, lapTime);
            if (trace == null || trace.Irregular || (length > 0 && trace.EndDistance - trace.StartDistance < length * 0.9f))
            {
                LogAction("DeltaRival", $"session {sessionId}: no usable lap ({frames.Count} points)");
                return false;
            }
            if (userId != _deltaPlayerUserId || sessionId != _deltaPlayerSessionId) return false;   // another rival chosen meanwhile
            _deltaPlayerTrace = trace;
            _deltaPlayerBestLap = lapTime;
            SaveUiSetting("delta_player_best_lap", lapTime.ToString("F4", System.Globalization.CultureInfo.InvariantCulture));
            ApplyDeltaPlayer();
            LogAction("DeltaRival", $"session {sessionId}: {FormatTime(lapTime)}, {trace.Count} points");
            return true;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Delta] Rival lap of session {sessionId}: {ex.Message}");
            return false;
        }
    }

    private static Color TyreColor(float temp)
    { var (r, g, b) = PitCrewSharp.Core.Setup.HeatColors.Tyre(temp); return Color.FromRgb(r, g, b); }

    private static Color BrakeColor(float temp, bool rear = false)
    { var (r, g, b) = PitCrewSharp.Core.Setup.HeatColors.Brake(temp, rear); return Color.FromRgb(r, g, b); }

    private void DeltaModeCombo_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_debugRecorder == null) return; // XAML-load guard: fires during InitializeComponent before constructor fields init
        if (_isRestoringSettings) return; // Don't trigger popup during settings restore
        _deltaMode = (DeltaMode)Math.Clamp(DeltaModeCombo.SelectedIndex, 0, 4);
        SaveUiSetting("delta_mode", DeltaModeCombo.SelectedIndex.ToString());
        LogAction("DeltaMode", _deltaMode.ToString());

        // Choose the rival when that mode is picked
        if (_deltaMode == DeltaMode.OtherPlayer)
        {
            _ = ShowDeltaPlayerPopupAsync();
        }
    }

    /// <summary>
    /// Shows a popup where the user can select another PitCrew player to compare delta against.
    /// Loads community profiles, shows their sessions, and uses the best lap as reference.
    /// </summary>
    private async Task ShowDeltaPlayerPopupAsync()
    {
        if (!_apiClient.IsLoggedIn)
        {
            ShowChat(L.Get("ui.delta.login_first"));
            return;
        }

        // === Custom borderless popup window ===
        var popup = new Window
        {
            Width = 400, Height = 500,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ResizeMode = ResizeMode.NoResize
        };

        // Outer border with rounded corners and shadow
        var outerBorder = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x16, 0x16, 0x2B)),
            CornerRadius = new CornerRadius(12),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 0x4E, 0xCD, 0xC4)),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(10), // space for shadow effect
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                Color = Colors.Black, BlurRadius = 20, ShadowDepth = 0, Opacity = 0.6
            }
        };

        var rootPanel = new DockPanel();
        outerBorder.Child = rootPanel;
        popup.Content = outerBorder;

        // === Title bar ===
        var titleBar = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0x20, 0x4E, 0xCD, 0xC4)),
            CornerRadius = new CornerRadius(12, 12, 0, 0),
            Padding = new Thickness(16, 10, 12, 10)
        };
        var titleGrid = new Grid();
        titleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        titleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var headerText = new TextBlock
        {
            Text = L.Get("ui.delta.select_player"),
            FontSize = 13, FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(Color.FromRgb(0x4E, 0xCD, 0xC4)),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(headerText, 0);
        titleGrid.Children.Add(headerText);

        var closeBtn = new Button
        {
            Content = "✕", FontSize = 14,
            Background = Brushes.Transparent, Foreground = new SolidColorBrush(Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(0), Padding = new Thickness(8, 2, 8, 2),
            Cursor = System.Windows.Input.Cursors.Hand,
            VerticalAlignment = VerticalAlignment.Center
        };
        closeBtn.Click += (s, ev) => popup.Close();
        Grid.SetColumn(closeBtn, 1);
        titleGrid.Children.Add(closeBtn);

        titleBar.Child = titleGrid;
        titleBar.MouseLeftButtonDown += (s, ev) => popup.DragMove();
        DockPanel.SetDock(titleBar, Dock.Top);
        rootPanel.Children.Add(titleBar);

        // === Content area ===
        var contentPanel = new StackPanel { Margin = new Thickness(16, 12, 16, 16) };

        // Search box
        var searchBorder = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0x15, 0xFF, 0xFF, 0xFF)),
            CornerRadius = new CornerRadius(6),
            Margin = new Thickness(0, 0, 0, 10)
        };
        var searchBox = new TextBox
        {
            Background = Brushes.Transparent,
            Foreground = Brushes.White,
            CaretBrush = Brushes.White,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(10, 7, 10, 7),
            FontSize = 11
        };
        searchBorder.Child = searchBox;
        contentPanel.Children.Add(searchBorder);

        // Scrollable list
        var listPanel = new StackPanel();
        var scrollViewer = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxHeight = 360,
            Content = listPanel
        };
        contentPanel.Children.Add(scrollViewer);

        rootPanel.Children.Add(contentPanel);

        // Loading indicator
        listPanel.Children.Add(new TextBlock
        {
            Text = L.Get("ui.delta.loading_players"),
            Foreground = new SolidColorBrush(Color.FromArgb(0x60, 0xFF, 0xFF, 0xFF)),
            FontSize = 11, Margin = new Thickness(0, 20, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Center
        });

        popup.Show();

        // Load community users
        if (_communityUsersCache == null)
        {
            var resp = await _apiClient.GetCommunityProfilesAsync();
            if (resp.HasValue && resp.Value.TryGetProperty("profiles", out var profiles) &&
                profiles.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                _communityUsersCache = new List<CommunityUserItem>();
                foreach (var u in profiles.EnumerateArray())
                {
                    _communityUsersCache.Add(new CommunityUserItem
                    {
                        UserId = GetJsonInt(u, "id"),
                        Username = GetJsonString(u, "username"),
                        Level = GetJsonString(u, "xp_level"),
                        SafetyClass = GetJsonString(u, "safety_class"),
                        SafetyRating = GetJsonFloat(u, "safety_rating"),
                        TotalXp = GetJsonInt(u, "total_xp"),
                        SessionsCompleted = GetJsonInt(u, "sessions_completed")
                    });
                }
            }
        }

        // Helper: create a styled user card
        Border MakeUserCard(CommunityUserItem user)
        {
            var card = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(0x10, 0xFF, 0xFF, 0xFF)),
                CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 8, 12, 8),
                Margin = new Thickness(0, 0, 0, 4), Cursor = System.Windows.Input.Cursors.Hand
            };
            card.MouseEnter += (s, ev) => card.Background = new SolidColorBrush(Color.FromArgb(0x25, 0x4E, 0xCD, 0xC4));
            card.MouseLeave += (s, ev) => card.Background = new SolidColorBrush(Color.FromArgb(0x10, 0xFF, 0xFF, 0xFF));
            card.Tag = user;

            var sp = new StackPanel { Orientation = Orientation.Horizontal };
            sp.Children.Add(new TextBlock
            {
                Text = "🏎️", FontSize = 18, VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 0)
            });
            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            info.Children.Add(new TextBlock
            {
                Text = user.Username, FontSize = 12, FontWeight = FontWeights.SemiBold,
                Foreground = Brushes.White
            });
            info.Children.Add(new TextBlock
            {
                Text = L.Get("ui.delta.player_line", user.Level, user.SafetyClass, user.SessionsCompleted),
                FontSize = 9, Foreground = new SolidColorBrush(Color.FromArgb(0x70, 0xFF, 0xFF, 0xFF))
            });
            sp.Children.Add(info);
            card.Child = sp;
            return card;
        }

        void BuildUserCards(string? filter)
        {
            listPanel.Children.Clear();
            var users = _communityUsersCache;
            if (users == null || users.Count == 0)
            {
                listPanel.Children.Add(new TextBlock
                {
                    Text = L.Get("ui.delta.no_players_found"),
                    Foreground = new SolidColorBrush(Color.FromArgb(0x60, 0xFF, 0xFF, 0xFF)),
                    FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(0, 20, 0, 0)
                });
                return;
            }

            // Add current user at the top ("Mijn sessies") so they can compare against
            // their own times in different cars on the same track
            if (_apiClient.UserId.HasValue && _apiClient.Username != null)
            {
                bool matchesFilter = string.IsNullOrEmpty(filter) ||
                    _apiClient.Username.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                    L.Get("ui.delta.my_sessions").Contains(filter, StringComparison.OrdinalIgnoreCase);

                if (matchesFilter)
                {
                    var ownUser = new CommunityUserItem
                    {
                        UserId = _apiClient.UserId.Value,
                        Username = _apiClient.Username,
                        Level = "★", SafetyClass = "", SessionsCompleted = 0
                    };
                    // Find own user in cache for accurate stats
                    var cached = users.FirstOrDefault(u => u.UserId == _apiClient.UserId.Value);
                    if (cached != null) ownUser = cached;

                    var ownCard = MakeUserCard(ownUser);
                    // Give "Mijn sessies" card a highlight border
                    ownCard.BorderBrush = new SolidColorBrush(Color.FromRgb(0x4E, 0xCD, 0xC4));
                    ownCard.BorderThickness = new Thickness(1);
                    // Override subtitle to say "Mijn sessies"
                    if (ownCard.Child is StackPanel sp2 && sp2.Children.Count > 1 &&
                        sp2.Children[1] is StackPanel info2 && info2.Children.Count > 1 &&
                        info2.Children[1] is TextBlock subtitle)
                    {
                        subtitle.Text = L.Get("ui.delta.my_sessions_label");
                    }
                    ownCard.MouseLeftButtonUp += async (s, ev) =>
                    {
                        await ShowPlayerSessionsAsync(popup, listPanel, headerText, searchBorder, ownUser, MakeUserCard, BuildUserCards);
                    };
                    listPanel.Children.Add(ownCard);
                }
            }

            var filtered = string.IsNullOrEmpty(filter) ? users :
                users.Where(u => u.Username.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();

            foreach (var user in filtered)
            {
                // Skip own user (already added at top)
                if (_apiClient.UserId.HasValue && user.UserId == _apiClient.UserId.Value) continue;

                var card = MakeUserCard(user);
                card.MouseLeftButtonUp += async (s, ev) =>
                {
                    if (s is Border b && b.Tag is CommunityUserItem u)
                        await ShowPlayerSessionsAsync(popup, listPanel, headerText, searchBorder, u, MakeUserCard, BuildUserCards);
                };
                listPanel.Children.Add(card);
            }
        }

        BuildUserCards(null);
        searchBox.TextChanged += (s, ev) => BuildUserCards(searchBox.Text?.Trim());
        searchBox.Focus();
    }

    /// <summary>
    /// Shows sessions for a selected player in the delta popup.
    /// </summary>
    private async Task ShowPlayerSessionsAsync(
        Window popup, StackPanel listPanel, TextBlock headerText, Border searchBorder,
        CommunityUserItem user, Func<CommunityUserItem, Border> makeUserCard, Action<string?> rebuildUsers)
    {
        headerText.Text = $"🏎️ {user.Username}";
        searchBorder.Visibility = Visibility.Collapsed;
        listPanel.Children.Clear();
        listPanel.Children.Add(new TextBlock
        {
            Text = L.Get("ui.delta.loading_sessions"),
            Foreground = new SolidColorBrush(Color.FromArgb(0x60, 0xFF, 0xFF, 0xFF)),
            FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 20, 0, 0)
        });

        var sessionsResp = await _apiClient.GetCommunityUserSessionsAsync(user.UserId);
        listPanel.Children.Clear();

        // Back button
        var backBtn = new Border
        {
            Background = Brushes.Transparent,
            Cursor = System.Windows.Input.Cursors.Hand,
            Margin = new Thickness(0, 0, 0, 8)
        };
        backBtn.Child = new TextBlock
        {
            Text = L.Get("ui.delta.back_to_players"), FontSize = 11,
            Foreground = new SolidColorBrush(Color.FromRgb(0x4E, 0xCD, 0xC4))
        };
        backBtn.MouseLeftButtonUp += (s, ev) =>
        {
            headerText.Text = L.Get("ui.delta.select_player");
            searchBorder.Visibility = Visibility.Visible;
            rebuildUsers(null);
        };
        listPanel.Children.Add(backBtn);

        if (sessionsResp.HasValue && sessionsResp.Value.TryGetProperty("sessions", out var sessions) &&
            sessions.ValueKind == System.Text.Json.JsonValueKind.Array)
        {
            foreach (var s in sessions.EnumerateArray())
            {
                var sessionId = GetJsonInt(s, "id");
                var track = GetJsonString(s, "track_name");
                var car = GetJsonString(s, "car_name");
                var laps = GetJsonInt(s, "total_laps");
                var bestLap = GetJsonFloat(s, "best_lap_time");

                var card = new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(0x10, 0xFF, 0xFF, 0xFF)),
                    CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 8, 12, 8),
                    Margin = new Thickness(0, 0, 0, 4), Cursor = System.Windows.Input.Cursors.Hand
                };
                card.MouseEnter += (s2, ev) => card.Background = new SolidColorBrush(Color.FromArgb(0x25, 0x4E, 0xCD, 0xC4));
                card.MouseLeave += (s2, ev) => card.Background = new SolidColorBrush(Color.FromArgb(0x10, 0xFF, 0xFF, 0xFF));

                var row = new Grid();
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var leftInfo = new StackPanel();
                leftInfo.Children.Add(new TextBlock
                {
                    Text = track, FontSize = 11, FontWeight = FontWeights.SemiBold,
                    Foreground = Brushes.White
                });
                leftInfo.Children.Add(new TextBlock
                {
                    Text = $"{car}  ·  {L.Get("ui.delta.laps_count", laps)}", FontSize = 9,
                    Foreground = new SolidColorBrush(Color.FromArgb(0x70, 0xFF, 0xFF, 0xFF))
                });
                Grid.SetColumn(leftInfo, 0);
                row.Children.Add(leftInfo);

                if (bestLap > 0)
                {
                    var lapText = new TextBlock
                    {
                        Text = FormatTime(bestLap), FontSize = 12,
                        FontFamily = new FontFamily("Consolas"),
                        FontWeight = FontWeights.Bold,
                        Foreground = new SolidColorBrush(Color.FromRgb(0x4E, 0xCD, 0xC4)),
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    Grid.SetColumn(lapText, 1);
                    row.Children.Add(lapText);
                }
                card.Child = row;

                // Capture values
                var capturedBestLap = bestLap;
                var capturedTrack = track;
                var capturedCar = car;
                var capturedUserId = user.UserId;
                var capturedUsername = user.Username;
                var capturedSessionId = sessionId;

                card.MouseLeftButtonUp += async (sender, ev) =>
                {
                    float referenceLap = capturedBestLap;

                    // If no best_lap_time in session list, try to load from session report
                    if (referenceLap <= 0)
                    {
                        var report = await _apiClient.GetCommunitySessionReportAsync(capturedUserId, capturedSessionId);
                        if (report.HasValue)
                        {
                            if (report.Value.TryGetProperty("laps", out var lapsArr) &&
                                lapsArr.ValueKind == System.Text.Json.JsonValueKind.Array)
                            {
                                float best = float.MaxValue;
                                foreach (var l in lapsArr.EnumerateArray())
                                {
                                    var lt = GetJsonFloat(l, "lap_time");
                                    if (lt > 0 && lt < best) best = lt;
                                }
                                if (best < float.MaxValue) referenceLap = best;
                            }
                            if (referenceLap <= 0 && report.Value.TryGetProperty("session", out var sess))
                                referenceLap = GetJsonFloat(sess, "best_lap_time");
                        }
                    }

                    if (referenceLap > 0)
                    {
                        _deltaPlayerName = capturedUsername;
                        _deltaPlayerUserId = capturedUserId;
                        _deltaPlayerBestLap = referenceLap;
                        _deltaPlayerSessionId = capturedSessionId;
                        _deltaPlayerTrack = capturedTrack;
                        _deltaPlayerTrace = null;
                        SaveUiSetting("delta_player_name", capturedUsername);
                        SaveUiSetting("delta_player_user_id", capturedUserId.ToString());
                        SaveUiSetting("delta_player_best_lap", referenceLap.ToString("F4", System.Globalization.CultureInfo.InvariantCulture));
                        SaveUiSetting("delta_player_track", capturedTrack);
                        SaveUiSetting("delta_player_car", capturedCar);
                        SaveUiSetting("delta_player_session_id", capturedSessionId.ToString());
                        ApplyDeltaPlayer();

                        ShowChat(L.Get("ui.delta.reference_set", capturedUsername, FormatTime(referenceLap), capturedTrack, capturedCar));
                        ShowChat(L.Get("ui.delta.downloading_reference"));

                        // The lap as distance -> time, for a delta that follows the rival through every corner
                        if (await LoadOtherPlayerTraceAsync(capturedUserId, capturedSessionId))
                            ShowChat(L.Get("ui.delta.reference_loaded", _deltaPlayerTrace?.Count ?? 0));
                        else
                            ShowChat(L.Get("ui.delta.telemetry_unavailable"));
                        if (!RivalDrivenHere())
                            ShowChat(L.Get("ui.delta.other_track", capturedTrack));

                        popup.Close();
                    }
                    else
                    {
                        ShowChat(L.Get("ui.delta.no_lap_time", capturedUsername));
                    }
                };

                listPanel.Children.Add(card);
            }

            if (!sessions.EnumerateArray().Any())
            {
                listPanel.Children.Add(new TextBlock
                {
                    Text = L.Get("ui.delta.no_sessions_found"),
                    Foreground = new SolidColorBrush(Color.FromArgb(0x60, 0xFF, 0xFF, 0xFF)),
                    FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(0, 20, 0, 0)
                });
            }
        }
        else
        {
            listPanel.Children.Add(new TextBlock
            {
                Text = L.Get("ui.delta.no_sessions_available"),
                Foreground = new SolidColorBrush(Color.FromArgb(0x60, 0xFF, 0xFF, 0xFF)),
                FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 20, 0, 0)
            });
        }
    }

    #endregion

    private void UpdateDataStatus(bool recording)
    {
        DataDot.Fill = recording 
            ? new SolidColorBrush(Color.FromRgb(78, 205, 196))
            : new SolidColorBrush(Color.FromRgb(128, 128, 128));
        
        if (!recording)
            DataCountText.Text = "";
    }

    #endregion

    #region Tab Navigation

    private int _activeTab = 1;   // General, the first tab

    private void TabHeader_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tagStr && int.TryParse(tagStr, out int tabIndex))
        {
            string[] tabNames = { "Account&Sync", "General", "AI", "VoicesTexts", "Sound", "VR", "Coaches" };
            LogAction("SettingsTab", tabIndex < tabNames.Length ? tabNames[tabIndex] : $"Tab{tabIndex}");
            SetActiveTab(tabIndex);
        }
    }

    private void SetActiveTab(int index)
    {
        _activeTab = index;

        // Hide all tab contents
        TabContent0.Visibility = Visibility.Collapsed;
        TabContent1.Visibility = Visibility.Collapsed;
        TabContent2.Visibility = Visibility.Collapsed;
        TabContent3.Visibility = Visibility.Collapsed;
        TabContent4.Visibility = Visibility.Collapsed;
        TabContent5.Visibility = Visibility.Collapsed;
        TabContent6.Visibility = Visibility.Collapsed;

        // The tab buttons by TabContent index; their places in the bar are another order (General, Account, Coaches,
        // Voices & texts, Sound, AI, VR). Since 27 Oct 2026 index 1 is General and 6 the coaches; the championship
        // builder that had 6 is in the dashboard's Championship tab (MainWindow.Championship.cs).
        var tabs = new Button?[] { TabAccount, TabGeneral, TabAI, TabCoachBeheer, TabGeluid, TabVR, TabCoaches };
        var contents = new FrameworkElement[] { TabContent0, TabContent1, TabContent2, TabContent3, TabContent4, TabContent5, TabContent6 };

        var inactiveColor = new SolidColorBrush(Colors.Transparent);
        var activeBg = new SolidColorBrush(Color.FromArgb(0x30, 0xE6, 0x39, 0x46));
        var activeFg = new SolidColorBrush(Colors.White);
        var inactiveFg = new SolidColorBrush(Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF));

        foreach (var tab in tabs)
        {
            if (tab == null) continue;
            tab.Background = inactiveColor;
            tab.Foreground = inactiveFg;
            tab.FontWeight = FontWeights.Normal;
        }

        if (index >= 0 && index < tabs.Length)
        {
            contents[index].Visibility = Visibility.Visible;
            if (tabs[index] != null)
            {
                tabs[index]!.Background = activeBg;
                tabs[index]!.Foreground = activeFg;
                tabs[index]!.FontWeight = FontWeights.SemiBold;
            }
        }

        if (index == 0)
        {
            UpdateSettingsInfo();
            _ = RefreshRatingsAsync();
        }
        if (index == 3) _ = LoadCoachBeheerAsync();
        FitSettingsHeight();
    }

    #endregion

    #region Dashboard Panel

    private void DashboardToggle_Click(object sender, RoutedEventArgs e)
    {
        // Measure actual Row 0 height before toggle (HUD offset from window top)
        double oldHudOffset = MainLayoutGrid.RowDefinitions[0].ActualHeight;

        _dashboardExpanded = !_dashboardExpanded;
        LogAction("DashboardToggle", _dashboardExpanded ? "Open" : "Close");
        DashboardPanel.Visibility = _dashboardExpanded ? Visibility.Visible : Visibility.Collapsed;
        UpdateHudCornerRadius();
        UpdateRailButtons();
        AdjustWindowHeight();

        // Force layout so Row 0 ActualHeight reflects the new state
        UpdateLayout();

        // Adjust Top using actual rendered heights so HUD stays at exact same screen Y
        double newHudOffset = MainLayoutGrid.RowDefinitions[0].ActualHeight;
        this.Top += oldHudOffset - newHudOffset;

        // Ensure window doesn't go above screen top
        if (this.Top < SystemParameters.VirtualScreenTop)
            this.Top = SystemParameters.VirtualScreenTop;

        // The settings drawer, when open, keeps the height its tab needs and the window stays on the screen
        // (closing the dashboard left it at 350 DIP, cut off; MainWindow.SettingsFit.cs)
        FitSettingsHeight();

        if (_dashboardExpanded)
        {
            SetDashboardActiveTab(_dashboardActiveTab);
            _ = LoadDashboardDataAsync();
        }
        else
        {
            UpdatePaintBoothView();                  // drawer closed: the painter out of sight
        }
    }

    private void UpdateLiveDashboardSession()
    {
        if (_allSessions.Count == 0 || !_allSessions[0].IsLive) return;
        var live = _allSessions[0];
        live.Laps = _lastLap;
        live.BestLap = _sessionBestLap;
        // Refresh the list binding to update the UI
        Dispatcher.Invoke(() =>
        {
            ShowDashSessions();
        });
    }

    private void UpdateHudCornerRadius()
    {
        // Corner radius depends on which panels are open
        if (_dashboardExpanded && _settingsExpanded)
            MainHudBorder.CornerRadius = new CornerRadius(0);
        else if (_dashboardExpanded)
            MainHudBorder.CornerRadius = new CornerRadius(0, 0, 12, 12);
        else if (_settingsExpanded)
            MainHudBorder.CornerRadius = new CornerRadius(12, 12, 0, 0);
        else
            MainHudBorder.CornerRadius = new CornerRadius(12);
    }

    /// <summary>
    /// Adjust window height when panels are toggled open/closed.
    /// Sets height to exact target for clean HUD positioning.
    /// Row 0 switches between Star (dashboard open) and 0 (dashboard closed)
    /// so no empty space appears above the HUD.
    /// </summary>
    private void AdjustWindowHeight()
    {
        _settingsFitHeight = 0;       // a new layout: FitSettingsHeight starts from the height set here
        _settingsUserSized = false;
        // Toggle Row 0 between * (dashboard fills available space) and 0 (no empty gap)
        if (_dashboardExpanded)
            MainLayoutGrid.RowDefinitions[0].Height = new GridLength(1, GridUnitType.Star);
        else
            MainLayoutGrid.RowDefinitions[0].Height = new GridLength(0);

        double targetHeight;

        if (_dashboardExpanded && _settingsExpanded)
            targetHeight = HudOnlyHeight + DefaultDashboardHeight + DefaultSettingsHeight;
        else if (_dashboardExpanded)
            targetHeight = HudOnlyHeight + DefaultDashboardHeight;
        else if (_settingsExpanded)
            targetHeight = HudOnlyHeight + DefaultSettingsHeight;
        else
            targetHeight = HudOnlyHeight;

        this.Height = targetHeight;
    }

    private void DashTabHeader_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tagStr && int.TryParse(tagStr, out int tabIndex))
        {
            string[] dashNames = { "Overzicht", "Jack", "Carlo", "Fred & Ed", "Community", "Leaderboard", "Championship", "PaintBooth", "Gallery", "Betting", "Quiz" };
            LogAction("DashTab", tabIndex < dashNames.Length ? dashNames[tabIndex] : $"Tab{tabIndex}");
            SetDashboardActiveTab(tabIndex);
        }
    }

    private void SetDashboardActiveTab(int index)
    {
        // The gallery is Community > Showroom since 7 Nov 2026; its old tab (8) stays hidden so the numbers after it keep
        bool toGallery = index == GalleryTab;
        if (toGallery) index = 4;
        _dashboardActiveTab = index;

        var tabs = new[] { DashTabOverview, DashTabJack, DashTabCarlo, DashTabFred, DashTabChat, DashTabLeaderboard, DashTabChampionship,
                           DashTabPaintBooth, DashTabGallery, DashTabBetting, DashTabQuiz };
        // Toggle visibility on ScrollViewer parents (not inner grids) to prevent hit-test overlap
        var contents = new FrameworkElement[] { DashScroll0, DashScroll1, DashScroll2, DashScroll3, DashContent4, DashScroll5, DashScroll6,
                                                DashContentPaintBooth, DashTabGallery, DashScroll7, DashScroll8 };
        if (index < 0 || index >= tabs.Length) index = _dashboardActiveTab = 0;

        var inactiveBg = new SolidColorBrush(Colors.Transparent);
        var activeBg = new SolidColorBrush(Color.FromArgb(0x30, 0xE6, 0x39, 0x46));
        var activeFg = new SolidColorBrush(Colors.White);
        var inactiveFg = new SolidColorBrush(Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF));

        for (int i = 0; i < tabs.Length; i++)
        {
            tabs[i].Background = i == index ? activeBg : inactiveBg;
            tabs[i].Foreground = i == index ? activeFg : inactiveFg;
            tabs[i].FontWeight = i == index ? FontWeights.SemiBold : FontWeights.Normal;
            contents[i].Visibility = i == index ? Visibility.Visible : Visibility.Collapsed;
        }

        // Track and car only mean something for the tabs that show your own sessions
        DashSelectionBar.Visibility = index <= 3 ? Visibility.Visible : Visibility.Collapsed;

        // Load coach data when switching to Jack/Carlo tabs and a session is selected
        // Fred (tab 3) uses session list instead of auto-loading
        if (index > 0 && index < 3 && _dashboardSelectedSessionId > 0)
        {
            _ = LoadCoachTabDataAsync(index);
        }

        // Load Fred sub-tab specific data (community/real races don't need session selection)
        if (index == 3)
        {
            if (_fredActiveSubTab == "reports") BuildFredSessionsList();
            else if (_fredActiveSubTab == "realraces") _ = LoadFredRealRacesTabAsync();
        }

        // Load chat data when switching to Community tab
        if (index == 4)
        {
            // Once on opening; after that the server pushes what changes (MainWindow.ChatNotify.cs). A refresh every
            // 15 seconds rebuilt the whole tab, which flickered.
            _ = LoadChatTabAsync();
            if (_activeChatConversationId > 0) _ = LoadChatMessagesAsync(_activeChatConversationId, _activeChatPartnerName);
            if (ChatSubContent_Paddock.Visibility == Visibility.Visible) LoadPaddockSubTab();
        }

        // Load leaderboard data
        if (index == 5)
        {
            _ = LoadLeaderboardTabAsync();
        }

        // Load championship data (field pushed here by AMS2AIManager)
        if (index == 6)
        {
            _ = LoadChampionshipTabAsync();
        }

        // PaintBooth: the painter's window over the tab (or away); the gallery: a page of liveries
        UpdatePaintBoothView();
        if (toGallery) ChatSubTab_Click(ChatSubTabGallery, new RoutedEventArgs());

        // Load betting data
        if (index == 9)
        {
            _ = LoadBettingTabAsync();
        }

        // Load quiz data
        if (index == 10)
        {
            _ = LoadQuizTabAsync();
        }
    }

    private bool _dashCarLoading;
    private string _dashPreferredCar = "";
    private int _dashChosenSessionId;

    /// <summary>
    /// A recent session on the Overview: open it on Jack's tab, with its track and car chosen above. The tiles had a hand cursor
    /// and did nothing when clicked (28 September).
    /// </summary>
    private void DashSessionItem_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not DashboardSession s || s.Id <= 0) return;
        LogAction("DashSessionOpen", $"{s.Id} {s.Track} {s.Car}");
        var tracks = (DashTrackSelector.ItemsSource as IEnumerable<TrackSelectorItem>)?.ToList() ?? new List<TrackSelectorItem>();
        var track = tracks.FirstOrDefault(t => t.TrackName == s.Track && t.TrackVariation == (s.TrackVariation ?? ""))
                    ?? tracks.FirstOrDefault(t => t.TrackName == s.Track);
        _dashChosenSessionId = s.Id;
        if (track == null)
        {
            _dashboardSelectedSessionId = s.Id;
            _dashChosenSessionId = 0;
        }
        else if (!Equals(DashTrackSelector.SelectedItem, track))
        {
            _dashPreferredCar = s.Car;
            DashTrackSelector.SelectedItem = track;          // chooses the car and, through _dashChosenSessionId, this session
        }
        else if (!string.IsNullOrEmpty(s.Car) && !Equals(DashCarSelector.SelectedItem, s.Car) && (DashCarSelector.ItemsSource as IEnumerable<string>)?.Contains(s.Car) == true)
        {
            DashCarSelector.SelectedItem = s.Car;
        }
        else
        {
            SelectDashboardSession(track, DashCarSelector.SelectedItem as string ?? "");
        }
        SetDashboardActiveTab(1);
    }

    private void DashTrackSelector_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (DashTrackSelector?.SelectedItem is not TrackSelectorItem selected) return;

        _selectedTrack = selected.TrackName;
        _selectedTrackVariation = selected.TrackVariation;

        // The cars this driver has used on the track, most laps first: the first one is where the shelf starts (or the car of
        // the session driven last, when the shelf has just opened).
        var cars = CarsOnTrack(selected);
        string car = cars.Contains(_dashPreferredCar) ? _dashPreferredCar : cars.FirstOrDefault() ?? "";
        _dashPreferredCar = "";
        _dashCarLoading = true;
        try
        {
            DashCarSelector.ItemsSource = cars;
            DashCarSelector.SelectedItem = car.Length > 0 ? car : null;
            DashCarSelector.IsEnabled = cars.Count > 0;
        }
        finally
        {
            _dashCarLoading = false;
        }

        SelectDashboardSession(selected, car);
    }

    private void DashCarSelector_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_dashCarLoading || DashCarSelector.SelectedItem is not string car
            || DashTrackSelector.SelectedItem is not TrackSelectorItem track) return;
        SelectDashboardSession(track, car);
    }

    /// <summary>The cars this driver has used on a track, most laps first.</summary>
    private List<string> CarsOnTrack(TrackSelectorItem track)
    {
        var sessions = _allSessions.Where(s => s.Track == track.TrackName && (s.TrackVariation ?? "") == track.TrackVariation).ToList();
        if (sessions.Count == 0) sessions = _allSessions.Where(s => s.Track == track.TrackName).ToList();

        var cars = sessions.Where(s => !string.IsNullOrEmpty(s.Car))
            .GroupBy(s => s.Car).OrderByDescending(g => g.Sum(s => s.Laps)).Select(g => g.Key).ToList();
        foreach (var combo in _allCombos.Where(c => c.TrackName == track.TrackName && !string.IsNullOrEmpty(c.CarName)))
            if (!cars.Contains(combo.CarName)) cars.Add(combo.CarName);
        return cars;
    }

    /// <summary>What Jack, Carlo and Fred show: the session on this track and car with the most laps (then the newest).</summary>
    private void SelectDashboardSession(TrackSelectorItem selected, string car)
    {
        bool ThisCar(string? sessionCar) => car.Length == 0 || sessionCar == car;

        // Find representative session for this track+variation: most laps, most recent
        // First try exact match on track+variation, then fall back to track-only match
        var matching = _allSessions
            .Where(s => s.Track == selected.TrackName && (s.TrackVariation ?? "") == selected.TrackVariation && ThisCar(s.Car))
            .OrderByDescending(s => s.Laps)
            .ThenByDescending(s => s.Date)
            .ToList();

        if (matching.Count == 0)
        {
            // Fallback: match on track name only (server sessions may not have track_variation)
            matching = _allSessions
                .Where(s => s.Track == selected.TrackName && ThisCar(s.Car))
                .OrderByDescending(s => s.Laps)
                .ThenByDescending(s => s.Date)
                .ToList();
        }

        _selectedCar = car;
        // Nothing found is no session: the one before stayed chosen, so a track never driven here (the list also holds the
        // community's tracks) showed the previous track again, Monza after Monza (15 Oct 2026).
        _dashboardSelectedSessionId = 0;
        if (matching.Count > 0)
        {
            _dashboardSelectedSessionId = matching[0].Id;
            if (car.Length == 0) _selectedCar = matching[0].Car; // Keep for backward compat where needed
        }
        else
        {
            // No sessions found — try to get car from combos
            var combo = _allCombos.FirstOrDefault(c => c.TrackName == selected.TrackName && c.TrackVariation == selected.TrackVariation && ThisCar(c.CarName))
                     ?? _allCombos.FirstOrDefault(c => c.TrackName == selected.TrackName && ThisCar(c.CarName));
            if (combo != null)
            {
                _selectedCar = combo.CarName;
                var ids = combo.SessionIds.Split(',', StringSplitOptions.RemoveEmptyEntries);
                if (ids.Length > 0 && int.TryParse(ids[0], out var sid))
                    _dashboardSelectedSessionId = sid;
            }
        }
        // A session clicked on the Overview: that one, not the one with the most laps.
        if (_dashChosenSessionId > 0 && matching.Any(s => s.Id == _dashChosenSessionId))
            _dashboardSelectedSessionId = _dashChosenSessionId;
        _dashChosenSessionId = 0;
        UpdateDashSelectionInfo(selected, car);

        // Always load coach tab data when track changes
        if (_dashboardActiveTab > 0 && _dashboardActiveTab < 4)
            _ = LoadCoachTabDataAsync(_dashboardActiveTab);
        else
            _ = LoadCoachTabDataAsync(1);

        // If Fred tab is active with reports sub-tab, rebuild session list
        if (_dashboardActiveTab == 3 && _fredActiveSubTab == "reports")
            BuildFredSessionsList();
    }

    /// <summary>"3 sessions · 41 laps" for the chosen track and car, so it is clear what the tabs below are about.</summary>
    private void UpdateDashSelectionInfo(TrackSelectorItem track, string car)
    {
        if (car.Length == 0)
        {
            DashSelectionInfo.Text = L.Get("ui.dashboard.no_car");
            return;
        }
        var sessions = _allSessions.Where(s => s.Track == track.TrackName && (s.TrackVariation ?? "") == track.TrackVariation && s.Car == car).ToList();
        if (sessions.Count > 0)
        {
            DashSelectionInfo.Text = L.Get("ui.dashboard.selection_info", sessions.Count, sessions.Sum(s => s.Laps));
            return;
        }
        var combo = _allCombos.FirstOrDefault(c => c.TrackName == track.TrackName && c.CarName == car);
        DashSelectionInfo.Text = combo == null ? "" : L.Get("ui.dashboard.selection_info", combo.SessionCount, combo.TotalLaps);
    }

    /// <summary>The shelf opens on what was driven last, not on the first track in the alphabet.</summary>
    private void SelectLastDrivenTrack(List<TrackSelectorItem> tracks)
    {
        if (tracks.Count == 0 || DashTrackSelector.SelectedIndex >= 0) return;
        var last = _allSessions.FirstOrDefault(s => !string.IsNullOrEmpty(s.Track));
        TrackSelectorItem? pick = null;
        if (last != null)
        {
            string variation = last.TrackVariation ?? "";
            pick = tracks.FirstOrDefault(t => t.TrackName == last.Track && t.TrackVariation == variation
                                              && (string.IsNullOrEmpty(last.Game) || t.GameName == last.Game))
                   ?? tracks.FirstOrDefault(t => t.TrackName == last.Track && t.TrackVariation == variation);
            _dashPreferredCar = last.Car ?? "";
        }
        DashTrackSelector.SelectedItem = pick ?? tracks[0];
    }

    private async Task LoadDashboardDataAsync()
    {
        try
        {
            if (_apiClient.IsLoggedIn)
            {
                // Set welcome text immediately (even if API calls fail)
                Dispatcher.Invoke(() =>
                {
                    DashWelcomeText.Text = L.Get("ui.dashboard.welcome", _apiClient.Username);
                    DashSubText.Text = L.Get("ui.dashboard.loading");
                });

                // Load stats from server
                var stats = await _apiClient.GetStatsAsync();
                if (stats.HasValue)
                {
                    var s = stats.Value;
                    Dispatcher.Invoke(() =>
                    {
                        DashStatSessions.Text = GetJsonInt(s, "total_sessions").ToString();
                        // Kilometres, not laps (a lap of Monza is not one of a kart track). An older server does not send them.
                        DashStatLaps.Text = s.TryGetProperty("total_distance_km", out _)
                            ? GetJsonInt(s, "total_distance_km").ToString("N0", L.Culture) : "—";
                        DashStatTelemetry.Text = FormatNumber(GetJsonInt(s, "total_telemetry_points"));
                        DashSubText.Text = L.Get("ui.dashboard.select_session");
                    });
                }
                else
                {
                    // API failed (possibly expired token) - show local data instead
                    Dispatcher.Invoke(() =>
                    {
                        DashSubText.Text = L.Get("ui.dashboard.server_unavailable");
                    });
                }

                // Load profile for member since date
                var profile = await _apiClient.GetProfileAsync();
                if (profile.HasValue)
                {
                    var p = profile.Value;
                    Dispatcher.Invoke(() =>
                    {
                        if (p.TryGetProperty("member_since", out var ms))
                        {
                            var dateStr = ms.GetString();
                            if (DateTime.TryParse(dateStr, out var dt))
                                DashStatMemberSince.Text = dt.ToString("MMM yyyy", L.Culture);
                        }
                    });
                }

                // Load ratings (server-first, local fallback)
                var ratings = await _apiClient.GetRatingsAsync();
                if (ratings != null)
                {
                    Dispatcher.Invoke(() =>
                    {
                        DashSafetyBadge.Text = $"Safety: {ratings.SafetyRating:F1}";
                        DashXpBadge.Text = $"XP: {ratings.TotalXp}";
                    });
                }
                else
                {
                    // Local fallback for ratings badge
                    try
                    {
                        var localCalc = new LocalRatingCalculator(_localStore);
                        var localRatings = localCalc.GetCurrentRatings();
                        if (localRatings != null && localRatings.SessionsCompleted > 0)
                        {
                            Dispatcher.Invoke(() =>
                            {
                                DashSafetyBadge.Text = $"Safety: {localRatings.SafetyRating:F1}";
                                DashXpBadge.Text = $"XP: {localRatings.TotalXp}";
                            });
                        }
                    }
                    catch { }
                }

                // Load rating history chart for overview (server-first, local fallback)
                try
                {
                    var ratingHistory = await _apiClient.GetRatingHistoryAsync();
                    if (ratingHistory.HasValue && ratingHistory.Value.TryGetProperty("history", out var histArr) &&
                        histArr.ValueKind == System.Text.Json.JsonValueKind.Array)
                    {
                        var historyList = new List<(float sr, int xp)>();
                        foreach (var h in histArr.EnumerateArray())
                            historyList.Add((GetJsonFloat(h, "safety_rating"), GetJsonInt(h, "total_xp")));
                        if (historyList.Count > 1)
                        {
                            Dispatcher.Invoke(() =>
                            {
                                DrawOverviewRatingChart(historyList);
                                OverviewRatingChartPanel.Visibility = Visibility.Visible;
                            });
                        }
                    }
                    else
                    {
                        // Local fallback for rating history
                        var localCalc = new LocalRatingCalculator(_localStore);
                        var localHistory = localCalc.GetRatingHistory();
                        if (localHistory.Count > 1)
                        {
                            var historyList = localHistory.Select(h => (h.SafetyRating, h.TotalXp)).ToList();
                            Dispatcher.Invoke(() =>
                            {
                                DrawOverviewRatingChart(historyList);
                                OverviewRatingChartPanel.Visibility = Visibility.Visible;
                            });
                        }
                    }
                }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[Overview] Rating chart error: {ex.Message}"); }

                // Load sessions list
                var sessions = await _apiClient.GetSessionsListAsync();
                if (!sessions.HasValue) { LoadCachedDashboard(); return; }
                _dashboardUsesLocalSessions = false;
                if (sessions.HasValue && sessions.Value.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    _allSessions.Clear();
                    foreach (var item in sessions.Value.EnumerateArray())
                    {
                        int serverLaps = GetJsonInt(item, "total_laps");
                        if (serverLaps == 0)
                            serverLaps = GetJsonInt(item, "lap_count");
                        int localId = GetJsonInt(item, "id");

                        // If server doesn't report laps, count from local DB
                        if (serverLaps == 0)
                        {
                            // Try to find local session by server_id
                            var localLaps = _localStore.GetLapCountByServerId(localId);
                            if (localLaps > 0) serverLaps = localLaps;
                        }

                        _allSessions.Add(new DashboardSession
                        {
                            Id = localId,
                            Track = GetJsonString(item, "track_name"),
                            TrackVariation = GetJsonString(item, "track_variation"),
                            Car = GetJsonString(item, "car_name"),
                            Game = GetJsonString(item, "game_name"),
                            SessionType = GetJsonString(item, "session_type"),
                            Date = GetJsonString(item, "created_at"),
                            Laps = serverLaps
                        });
                    }

                    // Insert live session at top if currently racing. The list holds SERVER ids (the tabs ask the server about them):
                    // the live session's local id went to the server as if it were one, and the server answered 403 for another
                    // driver's session (8 times on 28 September). Until the live session has been synced it has no server id: then
                    // the entry is only shown, not asked about.
                    int liveServerId = _currentSessionId > 0 ? _localStore.GetServerSessionId(_currentSessionId) : 0;
                    if (_currentSessionId > 0 && !string.IsNullOrEmpty(_currentTrackName))
                    {
                        _allSessions.RemoveAll(x => liveServerId > 0 && x.Id == liveServerId);
                        _allSessions.Insert(0, new DashboardSession
                        {
                            Id = liveServerId > 0 ? liveServerId : -_currentSessionId,
                            Track = _currentTrackName,
                            TrackVariation = _currentTrackVariation,
                            Car = _currentCarName,
                            Game = _memoryReader?.GameName ?? "",
                            SessionType = _currentSessionType,
                            Date = "LIVE",
                            Laps = _lastLap,
                            IsLive = true,
                            BestLap = _sessionBestLap
                        });
                    }

                    Dispatcher.Invoke(() =>
                    {
                        ShowDashSessions();
                    });
                }

                // Load track+car+game combos
                var combosResp = await _apiClient.GetTrackCarCombosAsync();
                if (combosResp.HasValue)
                {
                    var cr = combosResp.Value;
                    if (cr.TryGetProperty("combos", out var combosArr) && combosArr.ValueKind == System.Text.Json.JsonValueKind.Array)
                    {
                        _allCombos.Clear();
                        foreach (var c in combosArr.EnumerateArray())
                        {
                            _allCombos.Add(new ComboItem
                            {
                                TrackName = GetJsonString(c, "track_name"),
                                TrackVariation = GetJsonString(c, "track_variation"),
                                CarName = GetJsonString(c, "car_name"),
                                GameName = GetJsonString(c, "game_name"),
                                SessionCount = GetJsonInt(c, "session_count"),
                                TotalLaps = GetJsonInt(c, "total_laps"),
                                SessionIds = GetJsonString(c, "session_ids")
                            });
                        }
                    }
                }

                // Load ALL tracks from all users for the track selector
                var allTracksResp = await _apiClient.GetAllTracksAsync();
                var trackItems = new List<TrackSelectorItem>();
                if (allTracksResp.HasValue &&
                    allTracksResp.Value.TryGetProperty("tracks", out var tracksArr) &&
                    tracksArr.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    foreach (var t in tracksArr.EnumerateArray())
                    {
                        trackItems.Add(new TrackSelectorItem(
                            GetJsonString(t, "track_name"),
                            GetJsonString(t, "track_variation"),
                            GetJsonString(t, "game_name")));
                    }
                }

                // Fallback: if all-tracks endpoint failed, use own combos
                if (trackItems.Count == 0)
                {
                    trackItems = _allCombos
                        .GroupBy(c => new { c.TrackName, c.TrackVariation, c.GameName })
                        .Select(g => new TrackSelectorItem(g.Key.TrackName, g.Key.TrackVariation, g.Key.GameName))
                        .ToList();
                }

                Dispatcher.Invoke(() =>
                {
                    var sorted = trackItems.Distinct().OrderBy(t => t.ToString()).ToList();
                    DashTrackSelector.ItemsSource = sorted;
                    SelectLastDrivenTrack(sorted);
                });
            }
            else LoadCachedDashboard();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Dashboard] Error loading data: {ex.Message}");
        }
    }

    private bool _dashboardUsesLocalSessions;
    private void LoadCachedDashboard()
    {
        _dashboardUsesLocalSessions = true;
        // Local fallback
        Dispatcher.Invoke(() =>
        {
            DashWelcomeText.Text = L.Get("ui.dashboard.offline_title");
            DashSubText.Text = L.Get("ui.dashboard.offline_sub");
        });

        var localSessions = _localStore.GetAllSessions();
        if (localSessions.Any())
        {
            _allSessions = localSessions.Select(s => new DashboardSession
            {
                Id = s.Id,
                Track = s.Track,
                TrackVariation = s.TrackVariation,
                Car = s.Car,
                SessionType = s.SessionType,
                Date = s.StartedAt.ToString("g"),
                Laps = _localStore.GetLapTimesForSession(s.Id).Count
            }).ToList();

            // Build local combos from sessions (group by track+variation+car+game)
            _allCombos = _allSessions
                .GroupBy(s => new { s.Track, s.TrackVariation, s.Car, s.Game })
                .Select(g => new ComboItem
                {
                    TrackName = g.Key.Track,
                    TrackVariation = g.Key.TrackVariation ?? "",
                    CarName = g.Key.Car,
                    GameName = g.Key.Game ?? "",
                    SessionCount = g.Count(),
                    TotalLaps = g.Sum(s => s.Laps),
                    SessionIds = string.Join(",", g.Select(s => s.Id))
                }).ToList();

            Dispatcher.Invoke(() =>
            {
                DashStatSessions.Text = _allSessions.Count.ToString();
                DashStatLaps.Text = _allSessions.Sum(s => s.Laps).ToString();
                DashStatTelemetry.Text = FormatNumber(_localStore.TotalRecords);
                DashStatMemberSince.Text = L.Get("ui.dashboard.local");

                var tracks = _allCombos
                    .GroupBy(c => new { c.TrackName, c.TrackVariation, c.GameName })
                    .Select(g => new TrackSelectorItem(g.Key.TrackName, g.Key.TrackVariation, g.Key.GameName))
                    .OrderBy(t => t.ToString())
                    .ToList();
                DashTrackSelector.ItemsSource = tracks;
                ShowDashSessions();

                SelectLastDrivenTrack(tracks);
            });
        }
    }

    private async Task LoadCoachTabDataAsync(int tabIndex)
    {
        if (_dashboardSelectedSessionId <= 0)
        {
            // No session of this driver on the track: the previous track's drawing goes
            System.Threading.Interlocked.Increment(ref _circuitRequest);
            _circuitLap1Points = null;
            ClearCircuitLap2();
            DashJackCircuitImage.Source = null;
            DashJackCircuitStatus.Text = L.Get("ui.fred.no_sessions_track", _selectedTrack);
            // A track the player has not driven: the lap lists still offer everyone's laps on it to look at and compare
            if (tabIndex == 1 && _apiClient.IsLoggedIn && !string.IsNullOrEmpty(_selectedTrack))
            {
                _circuitSessionId = 0;
                // Nothing of the previous track stays: its corners, corridor and length
                _circuitCorridorLeft = null; _circuitCorridorRight = null; _circuitCorners = null;
                _circuitRenderer.ShapeCorners = null; _circuitRenderer.CornersAlongLap = false; _circuitRenderer.TrackLengthM = 0;
                SetCircuitTrackFromSelection();
                await LoadCircuitLapListAsync(0);
            }
            return;
        }
        var sessionId = _dashboardSelectedSessionId;
        if (tabIndex == 2) _ = ShowCarloCarAsync(sessionId);

        try
        {
            var profile = _profileSync.ProfileToken;
            if (_apiClient.IsLoggedIn && !_dashboardUsesLocalSessions)
            {
                if (!await EnsureCloudSessionAsync(sessionId, profile)) return;
                if (_dashboardSelectedSessionId != sessionId || profile.IsCancellationRequested) return;
                // Try to get analysis data
                var analysisResp = await _apiClient.GetAnalysisAsync(sessionId);

                // If no analysis exists yet, try to run one automatically
                if (!analysisResp.HasValue ||
                    (analysisResp.Value.TryGetProperty("success", out var suc) && !suc.GetBoolean()))
                {
                    System.Diagnostics.Debug.WriteLine($"[Dashboard] No analysis found for session {sessionId}, running analysis...");
                    var ran = await _apiClient.RunAnalysisAsync(sessionId);
                    if (ran) analysisResp = await _apiClient.GetAnalysisAsync(sessionId);
                }

                // Extract the nested analysis_json from the response
                System.Text.Json.JsonElement? analysisData = null;
                if (analysisResp.HasValue)
                {
                    var resp = analysisResp.Value;
                    // Navigate: response.analysis.analysis_json
                    if (resp.TryGetProperty("analysis", out var analysisObj))
                    {
                        if (analysisObj.TryGetProperty("analysis_json", out var ajson))
                            analysisData = ajson;
                        else
                            analysisData = analysisObj; // fallback: maybe flat structure
                    }
                }

                if (!analysisData.HasValue && _localStore.LocalSessionIdForServer(sessionId) is int cachedId)
                {
                    await LoadLocalCoachDataAsync(tabIndex, cachedId, sessionId);
                    if (tabIndex == 1)
                    {
                        await LoadJackControlAsync(sessionId, serverId: true);
                        await LoadJackCircuitTopViewAsync(sessionId, null);
                    }
                    return;
                }
                profile.ThrowIfCancellationRequested();
                if (_dashboardSelectedSessionId != sessionId) return;
                switch (tabIndex)
                {
                    case 1: // Jack
                        await LoadJackDataAsync(sessionId, analysisData);
                        await LoadJackControlAsync(sessionId, serverId: true);
                        break;
                    case 2: // Carlo
                        await LoadCarloDataAsync(sessionId, analysisData);
                        break;
                    case 3: // Fred
                        await LoadFredDataAsync(sessionId, analysisData, analysisResp);
                        break;
                }
            }
            else
            {
                // Local fallback — basic stats from local DB
                await LoadLocalCoachDataAsync(tabIndex, sessionId);
                if (tabIndex == 1)
                {
                    await LoadJackControlAsync(sessionId, serverId: false);
                    await LoadJackCircuitTopViewAsync(sessionId, null);
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Dashboard] Error loading coach tab {tabIndex}: {ex.Message}");
        }
    }

    private async Task LoadJackDataAsync(int sessionId, System.Text.Json.JsonElement? analysis)
    {
        if (analysis.HasValue)
        {
            var a = analysis.Value;
            Dispatcher.Invoke(() =>
            {
                // Navigate into driving_metrics sub-object
                if (a.TryGetProperty("driving_metrics", out var dm))
                {
                    DashJackBestLap.Text = FormatLapTime(GetJsonFloat(dm, "best_lap"));
                    DashJackAvgLap.Text = FormatLapTime(GetJsonFloat(dm, "average_lap"));
                    DashJackConsistency.Text = $"{GetJsonFloat(dm, "lap_consistency_std"):F3}s";
                    DashJackMaxSpeed.Text = $"{GetJsonFloat(dm, "max_speed_kph"):F0} km/h";
                    DashJackLaps.Text = GetJsonInt(a, "laps_completed").ToString();
                }
                else
                {
                    // Fallback: try flat structure
                    DashJackBestLap.Text = FormatLapTime(GetJsonFloat(a, "best_lap"));
                    DashJackAvgLap.Text = FormatLapTime(GetJsonFloat(a, "average_lap"));
                    DashJackConsistency.Text = $"{GetJsonFloat(a, "lap_consistency_std"):F3}s";
                    DashJackMaxSpeed.Text = $"{GetJsonFloat(a, "max_speed_kph"):F0} km/h";
                    DashJackLaps.Text = GetJsonInt(a, "laps_completed").ToString();
                }

                // Navigate into safety_metrics sub-object
                if (a.TryGetProperty("safety_metrics", out var sm))
                    DashJackOffTrack.Text = $"{GetJsonFloat(sm, "off_track_pct"):F1}%";
                else
                    DashJackOffTrack.Text = $"{GetJsonFloat(a, "off_track_pct"):F1}%";

                // Braking zones (may be in driving_metrics or top-level)
                System.Text.Json.JsonElement zones = default;
                bool hasZones = a.TryGetProperty("braking_zones", out zones);
                if (!hasZones && a.TryGetProperty("driving_metrics", out var dm2))
                    hasZones = dm2.TryGetProperty("braking_zones", out zones);
                if (hasZones && zones.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    var bzList = new List<BrakingZoneItem>();
                    int idx = 1;
                    foreach (var zone in zones.EnumerateArray())
                    {
                        float bpPct = GetJsonFloat(zone, "brake_pressure");
                        bzList.Add(new BrakingZoneItem
                        {
                            Position = L.Get("ui.jack.zone", idx++),
                            EntrySpeed = $"{GetJsonFloat(zone, "entry_speed"):F0} km/h",
                            MinSpeed = $"{GetJsonFloat(zone, "min_speed"):F0} km/h",
                            BrakePressure = $"{bpPct:F0}%",
                            BrakeBarWidth = Math.Clamp(bpPct * 1.2, 6, 120)
                        });
                        if (idx > 7) break;
                    }
                    DashJackBrakingZones.ItemsSource = bzList;
                    DashJackBrakingPanel.Visibility = bzList.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
                }
                else
                {
                    DashJackBrakingPanel.Visibility = Visibility.Collapsed;
                }
            });
        }

        // Coach advice, from the analysis in the chosen language (CoachAdviceBuilder). The server's advice was Dutch only, and
        // for a session analysed before its laps arrived it was an HTTP 500: the box kept "Select a session to receive advice".
        if (analysis.HasValue)
        {
            var text = CoachAdviceBuilder.Jack(analysis.Value);
            Dispatcher.Invoke(() => DashJackAdvice.Text = text);
        }

        // Sector deltas (from driving_metrics.sector_deltas)
        // The corner list numbers corners as the circuit and Jack do, from the app's own map (the server counts its own way)
        var listCorners = analysis.HasValue ? LocalMapCorners(_selectedTrack ?? "", _selectedTrackVariation ?? "",
            _allCombos.FirstOrDefault(c => c.TrackName == _selectedTrack && c.TrackVariation == _selectedTrackVariation)?.GameName ?? "",
            sessionId) : null;
        if (analysis.HasValue)
        {
            var a2 = analysis.Value;
            Dispatcher.Invoke(() =>
            {
                var dm = a2.TryGetProperty("driving_metrics", out var dmEl) ? dmEl : a2;
                if (dm.TryGetProperty("sector_deltas", out var sd) && sd.ValueKind == System.Text.Json.JsonValueKind.Object)
                {
                    var sectorItems = new List<SectorDeltaItem>();
                    foreach (var sectorKey in new[] { "sector1", "sector2", "sector3" })
                    {
                        if (sd.TryGetProperty(sectorKey, out var sec))
                        {
                            var delta = GetJsonFloat(sec, "delta");
                            var sn = sectorKey.Replace("sector", "S");
                            sectorItems.Add(new SectorDeltaItem
                            {
                                Sector = sn,
                                Best = $"{GetJsonFloat(sec, "best"):F3}",
                                Avg = $"{GetJsonFloat(sec, "avg"):F3}",
                                Delta = $"{(delta > 0 ? "+" : "")}{delta:F3}s",
                                DeltaBarWidth = Math.Clamp(Math.Abs(delta) * 240, 6, 120),
                                DeltaColor = delta > 0.01f ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE6, 0x39, 0x46))
                                    : delta < -0.01f ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x4E, 0xCD, 0xC4))
                                    : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x88, 0x88, 0x88))
                            });
                        }
                    }
                    if (sectorItems.Count > 0)
                    {
                        DashJackSectorDeltas.ItemsSource = sectorItems;
                        DashJackSectorPanel.Visibility = Visibility.Visible;
                    }
                }

                // Corner analysis (from driving_metrics.corner_analysis)
                if (dm.TryGetProperty("corner_analysis", out var ca) && ca.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    var cornerItems = new List<CornerAnalysisItem>();
                    var corners = new List<(float delta, System.Text.Json.JsonElement el)>();
                    foreach (var c in ca.EnumerateArray())
                    {
                        corners.Add((GetJsonFloat(c, "time_delta"), c));
                    }
                    // Sort by time delta descending (biggest time loss first), take top 5
                    corners.Sort((a3, b) => b.delta.CompareTo(a3.delta));
                    float maxDelta = corners.Count > 0 ? Math.Max(0.15f, corners.Max(x => Math.Abs(x.delta))) : 0.5f;
                    foreach (var (delta, c) in corners.Take(5))
                    {
                        var cType = c.TryGetProperty("corner_type", out var ctVal) && ctVal.ValueKind == System.Text.Json.JsonValueKind.String ? ctVal.GetString() : "";
                        var cornerNum = GetJsonInt(c, "corner_number");
                        float bp = GetJsonFloat(c, "avg_brake_point_dist");
                        if (bp <= 0) bp = GetJsonFloat(c, "avg_bp");
                        if (listCorners != null && bp > 0 && MapCornerAfter(listCorners, bp) is int official) cornerNum = official;
                        var suggestion = c.TryGetProperty("suggestion", out var sugVal) && sugVal.ValueKind == System.Text.Json.JsonValueKind.String ? sugVal.GetString() ?? "" : "";
                        var issue = c.TryGetProperty("primary_issue", out var issVal) && issVal.ValueKind == System.Text.Json.JsonValueKind.String ? issVal.GetString() ?? "" : "";
                        float entryKph = GetJsonFloat(c, "avg_entry_speed");
                        float apexKph = GetJsonFloat(c, "avg_apex_speed") is > 0 and var apex ? apex : GetJsonFloat(c, "avg_min_speed");
                        float exitKph = GetJsonFloat(c, "avg_exit_speed");
                        float trailPct = GetJsonFloat(c, "trail_braking_pct");

                        cornerItems.Add(new CornerAnalysisItem
                        {
                            CornerNumber = cornerNum,
                            Header = L.Get("ui.jack.corner", cornerNum) + (!string.IsNullOrEmpty(cType) ? $" ({cType})" : ""),
                            DeltaText = $"{(delta > 0 ? "+" : "")}{delta:F3}s",
                            DeltaColor = delta > 0.01f ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE6, 0x39, 0x46))
                                : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x4E, 0xCD, 0xC4)),
                            LossBarWidth = Math.Clamp((Math.Abs(delta) / maxDelta) * 110, 8, 110),
                            EntrySpeed = $"{entryKph:F0} km/h",
                            // The server calls the apex speed avg_min_speed (session_analyzer.py): read as avg_apex_speed it was 0
                            ApexSpeed = $"{apexKph:F0} km/h",
                            ExitSpeed = $"{exitKph:F0} km/h",
                            TrailBrake = $"{trailPct:F0}%",
                            EntryBarWidth = Math.Clamp((entryKph / 260.0) * 90, 6, 90),
                            ApexBarWidth = Math.Clamp((apexKph / 260.0) * 90, 6, 90),
                            ExitBarWidth = Math.Clamp((exitKph / 260.0) * 90, 6, 90),
                            TrailBrakeBarWidth = Math.Clamp((trailPct / 100.0) * 90, 4, 90),
                            Suggestion = !string.IsNullOrEmpty(issue) ? $"{issue}: {suggestion}" : suggestion,
                            SuggestionVisibility = string.IsNullOrEmpty(suggestion) ? Visibility.Collapsed : Visibility.Visible,
                            ScreenshotsVisibility = Visibility.Collapsed // Will be loaded async if available
                        });
                    }
                    if (cornerItems.Count > 0)
                    {
                        DashJackCornerList.ItemsSource = cornerItems;
                        DashJackCornerPanel.Visibility = Visibility.Visible;
                    }
                }
            });
        }

        // Load circuit top-view (async, non-blocking)
        _ = LoadJackCircuitTopViewAsync(sessionId, analysis);
    }

    // ── Circuit Top-View ──────────────────────────────────────────────

    private readonly CircuitTopViewRenderer _circuitRenderer = new();
    private readonly TelemetryPanelRenderer _telemetryPanelRenderer = new();
    private readonly TelemetryChartRenderer _chartRenderer = new();
    private bool _chartDragZooming;
    private double _chartDragStartDist;
    private Point _chartDragStartPos;
    private List<CircuitTopViewRenderer.LapPoint>? _circuitLap1Points;
    private List<CircuitTopViewRenderer.LapPoint>? _circuitLap2Points;
    private List<(double X, double Z)>? _circuitCorridorLeft;
    private List<(double X, double Z)>? _circuitCorridorRight;
    private List<CircuitTopViewRenderer.CornerMarker>? _circuitCorners;
    private List<CircuitTopViewRenderer.ShapeCorner>? _trackShapeCorners; // Pre-stored corner names from server
    private int _circuitSessionId;
    private string _circuitTrack = "", _circuitTrackVariation = "", _circuitCar = "", _circuitGame = "";
    /// <summary>A fastest lap offered in the lap lists ("fastest:n"), with its trace already fetched.</summary>
    private sealed record FastestLap(string Tag, string Label, List<CircuitTopViewRenderer.LapPoint> Points, double Time);
    private readonly List<FastestLap> _fastestLaps = new();
    private bool _circuitLapChanging;
    private bool _circuitPanning;
    private Point _circuitPanStart;
    private double _circuitPanStartX, _circuitPanStartZ;
    private System.Windows.Threading.DispatcherTimer? _circuitPlaybackTimer;
    private bool _updatingCircuitTimeline;

    /// <summary>
    /// Loads pre-stored track shape from server and renders a preview outline.
    /// This runs in the background while lap data is loading, giving immediate visual feedback.
    /// The preview is replaced by the full render once telemetry data arrives.
    /// </summary>
    private async Task LoadTrackShapePreviewAsync(string trackName, string variation, string game, Func<bool>? stale = null)
    {
        // The previous track's corners and centre line go first: a track without a stored shape kept them, and their numbers
        // were placed along the other circuit's line.
        _trackShapeCorners = null;
        _circuitRenderer.ShapeCorners = null;
        _circuitRenderer.CornersAlongLap = false;
        _circuitRenderer.ShapeCenterline = null;
        _circuitRenderer.TrackLengthM = 0;
        try
        {
            // The layout driven, and the game's short key the shapes are stored under (as for the corner names).
            string[] gameKeys = game.Contains("Automobilista", StringComparison.OrdinalIgnoreCase)
                ? new[] { game, "ams2" } : new[] { game };
            System.Text.Json.JsonElement shape = default;
            foreach (var key in gameKeys)
            {
                var shapeData = await _apiClient.GetTrackShapeAsync(trackName, variation, key);
                if (shapeData is { } d && d.TryGetProperty("shape", out var sh) && sh.ValueKind == System.Text.Json.JsonValueKind.Object)
                {
                    shape = sh;
                    break;
                }
            }
            if (stale?.Invoke() == true) return;
            if (shape.ValueKind != System.Text.Json.JsonValueKind.Object)
            {
                await ShowDrivenTrackShapeAsync(game, trackName, variation, stale);
                return;
            }

            // Parse centerline
            var centerline = new List<(double X, double Z)>();
            if (shape.TryGetProperty("centerline", out var clArr) &&
                clArr.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                foreach (var pt in clArr.EnumerateArray())
                {
                    double x = GetJsonFloat(pt, "x");
                    double z = GetJsonFloat(pt, "z");
                    centerline.Add((x, z));
                }
            }

            if (centerline.Count < 10)
            {
                await ShowDrivenTrackShapeAsync(game, trackName, variation, stale);
                return;
            }

            // Parse corners
            var corners = new List<CircuitTopViewRenderer.ShapeCorner>();
            if (shape.TryGetProperty("corners", out var cnArr) &&
                cnArr.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                foreach (var c in cnArr.EnumerateArray())
                {
                    string name = "";
                    float startM = 0, endM = 0;
                    bool overtaking = false;

                    if (c.TryGetProperty("name", out var nameEl))
                        name = nameEl.GetString() ?? "";
                    if (c.TryGetProperty("start_m", out var sEl))
                        startM = (float)sEl.GetDouble();
                    if (c.TryGetProperty("end_m", out var eEl))
                        endM = (float)eEl.GetDouble();
                    if (c.TryGetProperty("overtaking", out var oEl))
                        overtaking = oEl.GetBoolean();

                    if (!string.IsNullOrEmpty(name))
                        corners.Add(new CircuitTopViewRenderer.ShapeCorner(name, startM, endM, overtaking));
                }
            }

            // Store corners for later use in corner analysis engine
            _trackShapeCorners = corners.Count > 0 ? corners : null;

            // Get track length
            double trackLengthM = 0;
            if (shape.TryGetProperty("track_length_m", out var tlEl) &&
                tlEl.ValueKind == System.Text.Json.JsonValueKind.Number)
                trackLengthM = tlEl.GetDouble();

            // Store shape data in renderer for corner numbers on full render
            _circuitRenderer.ShapeCorners = corners.Count > 0 ? corners : null;
            _circuitRenderer.ShapeCenterline = centerline.Count >= 10 ? centerline : null;
            _circuitRenderer.TrackLengthM = trackLengthM;
            System.Diagnostics.Debug.WriteLine($"[Jack] Track shape loaded: corners={corners.Count}, centerline={centerline.Count}, trackLengthM={trackLengthM:F0}");

            // Only render preview if we have centerline AND no lap data has arrived yet
            if (centerline.Count >= 10 && _circuitLap1Points == null)
            {
                _circuitRenderer.Zoom = 1.0;
                _circuitRenderer.PanX = 0;
                _circuitRenderer.PanZ = 0;

                // Without corner numbers: the server list numbers them by place, at estimated distances (15 Oct 2026)
                var bitmap = _circuitRenderer.RenderShapeOnly(centerline, new List<CircuitTopViewRenderer.ShapeCorner>(), trackLengthM);
                if (bitmap != null)
                {
                    Dispatcher.Invoke(() =>
                    {
                        if (stale?.Invoke() == true) return;
                        DashJackCircuitImage.Source = bitmap;
                        DashJackCircuitStatus.Text = corners.Count > 0
                            ? L.Get("ui.circuit.shape_loaded_corners", corners.Count)
                            : L.Get("ui.circuit.shape_loaded");
                    });
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Jack] Track shape preview error: {ex.Message}");
            if (stale?.Invoke() != true) await ShowDrivenTrackShapeAsync(game, trackName, variation, stale);
        }
    }

    // A player's own recorded line is useful for a track with no server shape. It is not the centreline or an edge.
    private async Task ShowDrivenTrackShapeAsync(string game, string track, string variation, Func<bool>? stale)
    {
        var line = await Task.Run(() => _localStore.LoadDrivenTrackShape(game, track, variation));
        if (line == null || stale?.Invoke() == true || _circuitLap1Points != null) return;
        var points = line.Points.Select(p => (p.X, p.Z)).ToList();
        _circuitRenderer.Zoom = 1.0;
        _circuitRenderer.PanX = _circuitRenderer.PanZ = 0;
        var bitmap = _circuitRenderer.RenderShapeOnly(points, null, line.TrackLength);
        if (bitmap == null || stale?.Invoke() == true || _circuitLap1Points != null) return;
        DashJackCircuitImage.Source = bitmap;
        DashJackCircuitStatus.Text = L.Get("ui.circuit.driven_track_preview");
    }

    private void RerenderCircuit()
    {
        if (_circuitLap1Points == null || _circuitLap1Points.Count < 10) return;
        var bitmap = _circuitRenderer.Render(
            _circuitLap1Points, _circuitCorridorLeft, _circuitCorridorRight,
            _circuitCorners ?? new(), _circuitLap2Points);
        if (bitmap != null)
            DashJackCircuitImage.Source = bitmap;

        RerenderChart();
    }

    private void RerenderChart()
    {
        if (_circuitLap1Points == null || _circuitLap1Points.Count < 10) return;

        _chartRenderer.PlaybackProgress = _circuitRenderer.PlaybackProgress;
        // The corners along the lap, numbered as Jack says them; only from the app's own map (on the lap's own distances)
        _chartRenderer.Corners = _circuitRenderer.CornersAlongLap && _trackShapeCorners is { Count: > 0 } sc
            ? sc.Select((c, i) => ((double)c.Apex, $"T{(c.Number > 0 ? c.Number : i + 1)}")).ToList()
            : new();

        int chartWidth = (int)Math.Max(600,
            DashJackChartImage.ActualWidth > 10 ? DashJackChartImage.ActualWidth : 800);

        var chartBmp = _chartRenderer.Render(_circuitLap1Points, _circuitLap2Points, chartWidth);
        if (chartBmp != null)
            DashJackChartImage.Source = chartBmp;
    }

    private async Task LoadJackCircuitTopViewAsync(int sessionId, System.Text.Json.JsonElement? analysis)
    {
        // A newer request (another track or session picked meanwhile) owns the drawer: this one stops at its next step. Without
        // it a slow Monza load finished after the switch and its picture stayed on the next track (15 Oct 2026).
        int request = System.Threading.Interlocked.Increment(ref _circuitRequest);
        bool Stale() => request != System.Threading.Volatile.Read(ref _circuitRequest);
        try
        {
            _circuitSessionId = sessionId;
            _circuitLap1Points = null;

            // Store track/game for cross-session lap loading (all cars on this track)
            Dispatcher.Invoke(() =>
            {
                DashJackCircuitImage.Source = null; // the previous track's picture goes at once
                SetCircuitTrackFromSelection();
                DashJackCircuitStatus.Text = L.Get("ui.circuit.loading");
                DashJackCircuitPanel.Visibility = Visibility.Visible;
            });

            // Try to load pre-stored track shape as preview (non-blocking)
            // Awaited: it set the corners after the map's own had been put in (15 Oct 2026)
            if (!string.IsNullOrEmpty(_circuitTrack))
                await LoadTrackShapePreviewAsync(_circuitTrack, _circuitTrackVariation, _circuitGame, Stale);
            if (Stale()) return;

            // Session samples are cached on opening; use that cache for repeat visits and offline playback.
            List<CircuitTopViewRenderer.LapPoint> lapPoints;
            double lapTime = 0;

            var cachedLap = await CachedLapAsync(sessionId, "best", _profileSync.ProfileToken);
            if (Stale()) return;
            if (cachedLap.Points.Count >= 10)
            {
                lapPoints = cachedLap.Points; lapTime = cachedLap.Time;
            }
            else
            {
                // Local fallback: get best lap from local SQLite telemetry (any car on this track)
                var allTrackLaps = _localStore.GetAllLapsForTrack(_circuitTrack, _circuitTrackVariation)
                    .Where(l => l.SessionId == (_apiClient.IsLoggedIn && !_dashboardUsesLocalSessions ? _localStore.LocalSessionIdForServer(sessionId) : sessionId)).ToList();
                if (allTrackLaps.Count > 0)
                {
                    var best = allTrackLaps[0]; // already sorted by time ascending
                    // LapNumber komt uit lap_times; GetLapPositionsLocal zoekt de telemetry-ronde erbij
                    var localPoints = _localStore.GetLapPositionsLocal(best.SessionId, best.LapNumber, best.LapTime);
                    lapPoints = ConvertLocalLapPoints(localPoints);
                    lapTime = best.LapTime;
                }
                else
                {
                    // No lap of this session to draw: the lists still offer the other laps on this track, everyone's
                    Dispatcher.Invoke(() => DashJackCircuitStatus.Text = L.Get("ui.circuit.no_position_data"));
                    await LoadCircuitLapListAsync(sessionId);
                    return;
                }
            }

            if (lapPoints.Count < 10)
            {
                Dispatcher.Invoke(() => DashJackCircuitStatus.Text = L.Get("ui.circuit.insufficient_position_data"));
                await LoadCircuitLapListAsync(sessionId);
                return;
            }

            // Fetch corridor (optional)
            List<(double X, double Z)>? corridorLeft = null;
            List<(double X, double Z)>? corridorRight = null;
            var corridorData = await _apiClient.GetTrackCorridorAsync(sessionId);
            if (Stale()) return;
            if (corridorData.HasValue &&
                corridorData.Value.TryGetProperty("corridor", out var corrEl))
            {
                var left = new List<(double, double)>();
                var right = new List<(double, double)>();
                if (corrEl.TryGetProperty("left", out var lArr))
                    foreach (var lp in lArr.EnumerateArray())
                        left.Add((GetJsonFloat(lp, "x"), GetJsonFloat(lp, "z")));
                if (corrEl.TryGetProperty("right", out var rArr))
                    foreach (var rp in rArr.EnumerateArray())
                        right.Add((GetJsonFloat(rp, "x"), GetJsonFloat(rp, "z")));
                if (left.Count >= 3 && right.Count >= 3)
                {
                    corridorLeft = left;
                    corridorRight = right;
                }
            }

            // The app's own corner map for this track, when there is one: the corners where they really are on the lap, with
            // the circuit's numbers and names as Jack says them. The server's list numbered them by their place in a list with
            // estimated distances (Kansai, Monza: names on the wrong corners, numbers that did not match the guides).
            var mapCorners = await Task.Run(() => LocalMapCorners(_circuitTrack ?? "", _circuitTrackVariation ?? "", _circuitGame ?? "", sessionId));
            if (Stale()) return;
            // Without a map of its own no corner numbers: the server's list has estimated distances along another line and put
            // its numbers beside the track (Silverstone, Monza in LMU, 15 Oct 2026). No number is better than a wrong one.
            _trackShapeCorners = mapCorners;
            _circuitRenderer.ShapeCorners = mapCorners;
            _circuitRenderer.CornersAlongLap = mapCorners != null;

            // Extract corner markers from analysis
            var corners = new List<CircuitTopViewRenderer.CornerMarker>();
            if (analysis.HasValue)
            {
                var dm = analysis.Value.TryGetProperty("driving_metrics", out var dmEl)
                    ? dmEl : analysis.Value;
                if (dm.TryGetProperty("corner_analysis", out var ca) &&
                    ca.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    foreach (var c in ca.EnumerateArray())
                    {
                        int cornerNum = GetJsonInt(c, "corner_number");
                        float timeDelta = GetJsonFloat(c, "time_delta");
                        float bpDist = GetJsonFloat(c, "avg_brake_point_dist");
                        if (bpDist <= 0) bpDist = GetJsonFloat(c, "avg_bp");
                        if (bpDist <= 0) bpDist = GetJsonFloat(c, "brake_point_delta");

                        if (cornerNum > 0 && bpDist > 0)
                        {
                            // Map detected corner to nearest ShapeCorner by position
                            int mappedNum = MapToShapeCorner(bpDist, cornerNum);
                            corners.Add(new CircuitTopViewRenderer.CornerMarker(mappedNum, timeDelta, bpDist));
                        }
                    }
                }
            }

            // If server didn't provide track length, derive from lap telemetry
            if (_circuitRenderer.TrackLengthM < 100 && lapPoints.Count > 10)
                _circuitRenderer.TrackLengthM = lapPoints[^1].Dist;

            // Store data for re-rendering (zoom/pan/playback). A comparison lap chosen for the previous session goes: the lap list
            // below is refilled with "none" without the change handler running, and the old lap stayed drawn over the new track
            // (28 September: a Magione lap over Spa, "Jack shows different track layouts").
            _circuitLap1Points = lapPoints;
            ClearCircuitLap2();
            _circuitCorridorLeft = corridorLeft;
            _circuitCorridorRight = corridorRight;
            _circuitCorners = corners;

            // Reset view state
            _chartRenderer.ZoomStartDist = -1;
            _chartRenderer.ZoomEndDist = -1;
            _chartRenderer.PlaybackProgress = -1;
            _chartRenderer.HoverProgress = -1;
            _circuitRenderer.Zoom = 1.0;
            _circuitRenderer.PanX = 0;
            _circuitRenderer.PanZ = 0;
            _circuitRenderer.PlaybackProgress = -1;
            _circuitRenderer.HeatmapEnabled = true;
            _circuitRenderer.Lap1Label = L.Get("ui.circuit.best_lap");
            _circuitRenderer.Lap1Time = lapTime;
            _circuitRenderer.Lap2Time = 0;
            _circuitRenderer.AutoFollowPaused = false;

            // Render
            var bitmap = _circuitRenderer.Render(lapPoints, corridorLeft, corridorRight, corners);

            Dispatcher.Invoke(() =>
            {
                if (Stale()) return;
                if (bitmap != null)
                {
                    DashJackCircuitImage.Source = bitmap;
                    DashJackCircuitStatus.Text = corners.Count > 0
                        ? L.Get("ui.circuit.corners_status", corners.Count)
                        : L.Get("ui.circuit.zoom_status");
                    DashJackTimeline.Value = 0;
                    DashJackTimeline.IsEnabled = false;
                    DashJackPlayBtn.Content = "▶";

                    // Show telemetry panel 1 immediately with default values
                    var defaultBmp = _telemetryPanelRenderer.Render(
                        0, 0, 0, 0, 0, 0, 0, null, null,
                        _circuitRenderer.Lap1Label, CircuitTopViewRenderer.Lap1Color);
                    DashJackTelemetryImage1.Source = defaultBmp;
                    DashJackTelemetryImage1.Visibility = Visibility.Visible;

                    // Show telemetry panel 2 with default values (visible immediately)
                    var defaultBmp2 = _telemetryPanelRenderer.Render(
                        0, 0, 0, 0, 0, 0, 0, null, null,
                        L.Get("ui.circuit.lap2_label"), CircuitTopViewRenderer.Lap2Color);
                    DashJackTelemetryImage2.Source = defaultBmp2;
                    DashJackTelemetryImage2.Opacity = 1;

                    // Show chart panel and render initial chart
                    DashJackChartBorder.Visibility = Visibility.Visible;
                    DashJackChartLapLegend.Visibility = Visibility.Collapsed;
                    SetChartLap2LegendVisibility(Visibility.Collapsed);
                    RerenderChart();
                }
                else
                {
                    DashJackCircuitStatus.Text = L.Get("ui.circuit.cannot_render");
                }
            });

            // Load available laps for comparison selectors
            await LoadCircuitLapListAsync(sessionId);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Jack] Circuit topview error: {ex.Message}");
            Dispatcher.Invoke(() => DashJackCircuitStatus.Text = L.Get("ui.circuit.load_error"));
        }
    }

    /// <summary>The track, layout, car and game the circuit view and its lap lists are for: the pickers' choice.</summary>
    private void SetCircuitTrackFromSelection()
    {
        _circuitTrack = _selectedTrack;
        _circuitTrackVariation = _selectedTrackVariation;
        _circuitCar = _selectedCar; // kept for fallback APIs that require car
        // The game of the track picked (Spa exists in AMS2 and LMU); own combos when the picker has none.
        _circuitGame = DashTrackSelector.SelectedItem is TrackSelectorItem picked && picked.TrackName == _selectedTrack
                && picked.TrackVariation == _selectedTrackVariation && !string.IsNullOrEmpty(picked.GameName)
            ? picked.GameName
            : _allCombos.FirstOrDefault(c => c.TrackName == _selectedTrack && c.TrackVariation == _selectedTrackVariation)?.GameName ?? "";
    }

    private async Task LoadCircuitLapListAsync(int sessionId)
    {
        try
        {
            // The fastest laps to compare with, in parallel with the track's laps: on this layout in any car, in this car, and
            // in this car by someone else. "Community fastest" was the fastest in the player's own car only, and so most of
            // the time the player himself (15 November 2026).
            bool hasTrack = !string.IsNullOrEmpty(_circuitTrack);
            var fastestTasks = new[]
            {
                ("ui.circuit.fastest_track", hasTrack ? _apiClient.GetGlobalFastestLapAsync(_circuitTrack!, null, _circuitGame, _circuitTrackVariation) : null),
                ("ui.circuit.fastest_car", hasTrack && !string.IsNullOrEmpty(_circuitCar) ? _apiClient.GetGlobalFastestLapAsync(_circuitTrack!, _circuitCar, _circuitGame, _circuitTrackVariation) : null),
                ("ui.circuit.fastest_other", hasTrack && !string.IsNullOrEmpty(_circuitCar) ? _apiClient.GetGlobalFastestLapAsync(_circuitTrack!, _circuitCar, _circuitGame, _circuitTrackVariation, othersOnly: true) : null),
            };
            var globalTask = Task.WhenAll(fastestTasks.Where(f => f.Item2 != null).Select(f => f.Item2!));

            // Fetch ALL laps for this track+variation (any car, all users) from server
            System.Diagnostics.Debug.WriteLine($"[Jack] LoadCircuitLapList: track='{_circuitTrack}' variation='{_circuitTrackVariation}' sessionId={sessionId}");
            var trackLapsTask = !string.IsNullOrEmpty(_circuitTrack)
                ? _apiClient.GetTrackLapsAsync(_circuitTrack, _circuitTrackVariation, _circuitCar)
                : _apiClient.GetSessionLapsAsync(sessionId);

            await Task.WhenAll(globalTask, trackLapsTask);

            var trackLapsData = trackLapsTask.Result;
            System.Diagnostics.Debug.WriteLine($"[Jack] TrackLaps result: hasValue={trackLapsData.HasValue}");

            // Parse the fastest laps; the same lap twice (the fastest on the layout is also the fastest in this car) once
            _fastestLaps.Clear();
            var seenFastest = new HashSet<string>();
            foreach (var (key, task) in fastestTasks)
            {
                if (task?.Result is not { } fd || fd.TryGetProperty("no_data", out _)
                    || !fd.TryGetProperty("points", out var gPts) || gPts.ValueKind != System.Text.Json.JsonValueKind.Array)
                    continue;
                var pts = ParseLapPoints(gPts);
                // A fastest lap of another layout with the same name (or of another game's coordinates) is not drawn over this one
                if (pts.Count < 10 || (_circuitLap1Points is { Count: >= 10 } && !SameLayout(_circuitLap1Points, pts))) continue;
                string id = fd.TryGetProperty("session_id", out var fs) && fd.TryGetProperty("lap_number", out var fl) ? $"{fs}:{fl}" : key;
                if (!seenFastest.Add(id)) continue;
                double time = fd.TryGetProperty("lap_time", out var gLt) ? gLt.GetDouble() : 0;
                string user = fd.TryGetProperty("username", out var gUn) ? gUn.GetString() ?? "" : "";
                _fastestLaps.Add(new FastestLap($"fastest:{_fastestLaps.Count}", L.Get(key, user, FormatLapTime((float)time)), pts, time));
            }
            LogAction("LapList", $"{_circuitTrack} / {_circuitCar}: " + string.Join("; ", _fastestLaps.Select(f => f.Label)));

            // Build unified lap list from server or local data
            var allLaps = new List<PitCrewSharp.Services.TrackLapInfo>();
            string playerName = _apiClient.Username ?? L.Get("ui.circuit.player_me");

            // Try server data first
            bool hasServerData = false;
            if (trackLapsData.HasValue &&
                trackLapsData.Value.TryGetProperty("laps", out var lapsArr) &&
                lapsArr.ValueKind == System.Text.Json.JsonValueKind.Array &&
                lapsArr.GetArrayLength() > 0)
            {
                hasServerData = true;
                foreach (var lap in lapsArr.EnumerateArray())
                {
                    int sesId = 0;
                    if (lap.TryGetProperty("session_id", out var sidEl))
                        sesId = sidEl.GetInt32();
                    int lapNum = 0;
                    if (lap.TryGetProperty("lap_number", out var lnEl))
                        lapNum = lnEl.GetInt32();
                    float lapTime = 0;
                    if (lap.TryGetProperty("lap_time", out var ltEl))
                        lapTime = (float)ltEl.GetDouble();
                    else if (lap.TryGetProperty("formatted", out var fmtEl2))
                    {
                        // Parse formatted time as fallback (e.g. "1:23.456")
                        string fmt = fmtEl2.GetString() ?? "";
                        if (float.TryParse(fmt.Replace(":", "").Replace(".", ""), out _))
                            lapTime = ParseFormattedLapTime(fmt);
                    }

                    string car = "";
                    if (lap.TryGetProperty("car", out var carEl))
                        car = carEl.GetString() ?? "";
                    string sessType = "";
                    if (lap.TryGetProperty("session_type", out var stEl))
                        sessType = stEl.GetString() ?? "";
                    string user = playerName;
                    if (lap.TryGetProperty("username", out var unEl))
                        user = unEl.GetString() ?? playerName;
                    string lapGame = lap.TryGetProperty("game", out var gEl) ? gEl.GetString() ?? "" : "";
                    // The same track name in another sim is another track (a server that sends the game)
                    if (!SameSim(lapGame, _circuitGame)) continue;

                    if (lapTime > 0)
                    {
                        allLaps.Add(new PitCrewSharp.Services.TrackLapInfo
                        {
                            SessionId = sesId,
                            LapNumber = lapNum,
                            LapTime = lapTime,
                            Car = car,
                            SessionType = sessType,
                            PlayerName = user,
                            GameName = lapGame,
                        });
                    }
                }
            }

            // The player's own laps from this PC, in this sim, as far as the server's list does not have them: a session not
            // (yet) uploaded was missing from the list as soon as the server had any lap on the track, so a practice just driven
            // in the Dallara could not be loaded (22 November 2026).
            if (!string.IsNullOrEmpty(_circuitTrack))
            {
                var onServer = allLaps.Select(l => (l.SessionId, l.LapNumber)).ToHashSet();
                foreach (var ll in _localStore.GetAllLapsForTrack(_circuitTrack, _circuitTrackVariation))
                {
                    if (!SameSim(ll.GameName, _circuitGame)) continue;
                    if (hasServerData && ll.ServerSessionId > 0 && onServer.Contains((ll.ServerSessionId, ll.LapNumber))) continue;
                    ll.PlayerName = playerName;
                    ll.Local = true;
                    allLaps.Add(ll);
                }
            }

            // The car of this session first, then the rest; fastest first in each (owner, 22 November 2026)
            allLaps = allLaps
                .OrderBy(l => !string.IsNullOrEmpty(_circuitCar) && string.Equals(l.Car, _circuitCar, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(l => l.LapTime).ToList();

            // Determine column widths for alignment
            int timeColW = 10; // e.g. "1:23.456"
            int carColW = allLaps.Count > 0 ? Math.Min(20, Math.Max(6, allLaps.Max(l => l.Car.Length))) : 10;
            int typeColW = allLaps.Count > 0 ? Math.Min(12, Math.Max(4, allLaps.Max(l => FormatSessionType(l.SessionType).Length))) : 8;

            Dispatcher.Invoke(() =>
            {
                _circuitLapChanging = true;
                try
                {
                    DashJackLap1Select.Items.Clear();
                    DashJackLap2Select.Items.Clear();

                    // Default options
                    DashJackLap1Select.Items.Add(new ComboBoxItem { Content = L.Get("ui.circuit.best_lap_option"), Tag = "best" });
                    DashJackLap2Select.Items.Add(new ComboBoxItem { Content = L.Get("ui.circuit.none_option"), Tag = "" });

                    // The fastest laps: on this layout, in this car, by someone else in this car
                    foreach (var f in _fastestLaps)
                    {
                        DashJackLap1Select.Items.Add(new ComboBoxItem { Content = f.Label, Tag = f.Tag, Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0xD1, 0x66)) });
                        DashJackLap2Select.Items.Add(new ComboBoxItem { Content = f.Label, Tag = f.Tag, Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0xD1, 0x66)) });
                    }

                    // Column header
                    string header = L.Get("ui.circuit.col_time").PadRight(timeColW) + " " + L.Get("ui.circuit.col_car").PadRight(carColW) + " " + L.Get("ui.circuit.col_type").PadRight(typeColW) + " " + L.Get("ui.circuit.col_player");
                    DashJackLap1Select.Items.Add(new ComboBoxItem { Content = header, IsEnabled = false, Foreground = new SolidColorBrush(Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF)), FontSize = 8 });
                    DashJackLap2Select.Items.Add(new ComboBoxItem { Content = header, IsEnabled = false, Foreground = new SolidColorBrush(Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF)), FontSize = 8 });

                    bool firstLap = true;
                    foreach (var lap in allLaps)
                    {
                        string time = FormatLapTime(lap.LapTime);
                        string car = lap.Car.Length > carColW ? lap.Car.Substring(0, carColW) : lap.Car;
                        string type = FormatSessionType(lap.SessionType);
                        if (type.Length > typeColW) type = type.Substring(0, typeColW);
                        string player = string.IsNullOrEmpty(lap.PlayerName) ? playerName : lap.PlayerName;
                        if (player.Length > 12) player = player.Substring(0, 12);

                        string best = firstLap ? " ★" : "";
                        string label = time.PadRight(timeColW) + " " + car.PadRight(carColW) + " " + type.PadRight(typeColW) + " " + player + best;
                        string tag = lap.Local ? $"local:{lap.SessionId}:{lap.LapNumber}" : $"{lap.SessionId}:{lap.LapNumber}";

                        DashJackLap1Select.Items.Add(new ComboBoxItem { Content = label, Tag = tag });
                        DashJackLap2Select.Items.Add(new ComboBoxItem { Content = label, Tag = tag });
                        firstLap = false;
                    }

                    DashJackLap1Select.SelectedIndex = 0; // "Beste ronde"
                    DashJackLap2Select.SelectedIndex = 0; // "— geen —"
                }
                finally
                {
                    _circuitLapChanging = false;
                }
            });
        }
        catch (Exception ex)
        {
            _circuitLapChanging = false;
            System.Diagnostics.Debug.WriteLine($"[Jack] Lap list error: {ex.Message}");
        }
    }

    /// <summary>A lap of this PC's own database ("local:session:lap"), or null for any other tag.</summary>
    private (List<CircuitTopViewRenderer.LapPoint> Points, double Time)? LocalLap(string tag)
    {
        var parts = tag.Split(':');
        if (parts.Length != 3 || parts[0] != "local" || !int.TryParse(parts[1], out int session) || !int.TryParse(parts[2], out int lap))
            return null;
        double time = _localStore.GetLapTimesForSession(session).FirstOrDefault(l => l.LapNumber == lap)?.LapTime ?? 0;
        var points = ConvertLocalLapPoints(_localStore.GetLapPositionsLocal(session, lap, time > 0 ? time : null));
        LogAction("LapLoad", $"local {session}:{lap}: {points.Count} points, {time:F3} s");
        return (points, time);
    }

    /// <summary>Two names of the same sim ("Automobilista 2" and "AMS2"); an unknown name on either side passes.</summary>
    private static bool SameSim(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return true;
        string N(string g) => PitCrewSharp.Core.Setup.SetupCapabilityCar.From(g, "car", "class")?.Game ?? g.Trim();
        return string.Equals(N(a), N(b), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Format session type for display in lap selector (short labels).</summary>
    private static string FormatSessionType(string sessionType)
    {
        if (string.IsNullOrEmpty(sessionType)) return "—";
        return sessionType.ToLower() switch
        {
            "practice" => L.Get("ui.circuit.type_practice"),
            "qualifying" => L.Get("ui.circuit.type_qualifying"),
            "race" => L.Get("ui.circuit.type_race"),
            "time_trial" => "TT",
            "hotlap" => L.Get("ui.circuit.type_hotlap"),
            "test" => L.Get("ui.circuit.type_test"),
            _ => sessionType.Length > 8 ? sessionType.Substring(0, 8) : sessionType
        };
    }

    /// <summary>Parse formatted lap time string (e.g. "1:23.456") back to seconds.</summary>
    private static float ParseFormattedLapTime(string formatted)
    {
        try
        {
            if (formatted.Contains(':'))
            {
                var parts = formatted.Split(':');
                int minutes = int.Parse(parts[0]);
                float seconds = float.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture);
                return minutes * 60 + seconds;
            }
            return float.Parse(formatted, System.Globalization.CultureInfo.InvariantCulture);
        }
        catch { return 0; }
    }

    private async void DashJackLap1_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_circuitLapChanging || DashJackLap1Select.SelectedItem is not ComboBoxItem item) return;
        string? tag = item.Tag?.ToString();
        if (string.IsNullOrEmpty(tag)) return;

        try
        {
            if (_fastestLaps.FirstOrDefault(f => f.Tag == tag) is { } fastest)
            {
                ShowLap1(fastest.Points, fastest.Label, fastest.Time);
                return;
            }

            // Parse "sessionId:lapNumber" or plain lap number
            int fetchSessionId = _circuitSessionId;
            string lapSpec = tag;
            if (tag.Contains(':'))
            {
                var parts = tag.Split(':');
                if (int.TryParse(parts[0], out var sid)) fetchSessionId = sid;
                lapSpec = parts[1];
            }

            List<CircuitTopViewRenderer.LapPoint>? lapPoints = null;
            double lap1Time = 0;

            var profile = _profileSync.ProfileToken;
            var cachedLap = LocalLap(tag) ?? await CachedLapAsync(fetchSessionId, lapSpec, profile);
            if (profile.IsCancellationRequested || _circuitSessionId != (_dashboardSelectedSessionId)) return;
            lapPoints = cachedLap.Points; lap1Time = cachedLap.Time;

            if (lapPoints != null && lapPoints.Count >= 10)
                ShowLap1(lapPoints, item.Content?.ToString()?.Trim() ?? L.Get("ui.circuit.lap1_label"), lap1Time);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Jack] Lap1 load error: {ex.Message}");
        }
    }

    /// <summary>
    /// The first lap of the circuit view. When nothing was drawn yet (a track the player has not driven, a session without a
    /// usable lap) the view is set up for it first: the scale, the length of the track, the chart.
    /// </summary>
    private void ShowLap1(List<CircuitTopViewRenderer.LapPoint> points, string label, double time)
    {
        bool fresh = _circuitLap1Points is not { Count: >= 10 };
        _circuitLap1Points = points;
        _circuitRenderer.Lap1Label = label;
        _circuitRenderer.Lap1Time = time;
        if (fresh)
        {
            _circuitRenderer.Zoom = 1.0;
            _circuitRenderer.PanX = 0;
            _circuitRenderer.PanZ = 0;
            _circuitRenderer.PlaybackProgress = -1;
            _circuitRenderer.TrackLengthM = points[^1].Dist;
            _chartRenderer.ZoomStartDist = -1;
            _chartRenderer.ZoomEndDist = -1;
            _chartRenderer.PlaybackProgress = -1;
            DashJackCircuitPanel.Visibility = Visibility.Visible;
            DashJackChartBorder.Visibility = Visibility.Visible;
            DashJackCircuitStatus.Text = L.Get("ui.circuit.zoom_status");
        }
        RerenderCircuit();
    }

    /// <summary>No comparison lap: the second trace, its panel and its chart legend go.</summary>
    private void ClearCircuitLap2()
    {
        void Clear()
        {
            _circuitLap2Points = null;
            _circuitRenderer.Lap2Label = "";
            _circuitRenderer.Lap2Time = 0;
            DashJackTelemetryImage2.Opacity = 0;
            DashJackChartLapLegend.Visibility = Visibility.Collapsed;
            SetChartLap2LegendVisibility(Visibility.Collapsed);
        }
        if (Dispatcher.CheckAccess()) Clear(); else Dispatcher.Invoke(Clear);
    }

    /// <summary>
    /// Can two laps be drawn over each other? Only when they are the same layout: laps of one track name can be another
    /// configuration (AC records the layout poorly), and a trace of another layout lay across the map.
    /// </summary>
    private static bool SameLayout(List<CircuitTopViewRenderer.LapPoint> a, List<CircuitTopViewRenderer.LapPoint> b)
    {
        static (double MinX, double MaxX, double MinZ, double MaxZ) Box(List<CircuitTopViewRenderer.LapPoint> p) =>
            (p.Min(q => q.X), p.Max(q => q.X), p.Min(q => q.Z), p.Max(q => q.Z));
        var (ax0, ax1, az0, az1) = Box(a);
        var (bx0, bx1, bz0, bz1) = Box(b);
        double ix = Math.Max(0, Math.Min(ax1, bx1) - Math.Max(ax0, bx0));
        double iz = Math.Max(0, Math.Min(az1, bz1) - Math.Max(az0, bz0));
        double inter = ix * iz;
        double union = (ax1 - ax0) * (az1 - az0) + (bx1 - bx0) * (bz1 - bz0) - inter;
        return union > 0 && inter / union >= 0.6;
    }

    private async void DashJackLap2_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_circuitLapChanging || DashJackLap2Select.SelectedItem is not ComboBoxItem item) return;
        string? tag = item.Tag?.ToString();

        if (string.IsNullOrEmpty(tag))
        {
            // "— geen —" selected: clear lap 2
            ClearCircuitLap2();
            RerenderCircuit();
            return;
        }

        try
        {
            List<CircuitTopViewRenderer.LapPoint>? lapPoints = null;
            double lapTime = 0;

            if (_fastestLaps.FirstOrDefault(f => f.Tag == tag) is { } fastest)
            {
                lapPoints = fastest.Points;
                lapTime = fastest.Time;
            }
            else
            {
                // Parse "sessionId:lapNumber" or plain lap number
                int fetchSessionId = _circuitSessionId;
                string lapSpec = tag;
                if (tag.Contains(':'))
                {
                    var parts = tag.Split(':');
                    if (int.TryParse(parts[0], out var sid)) fetchSessionId = sid;
                    lapSpec = parts[1];
                }

                var profile = _profileSync.ProfileToken;
                var cachedLap = LocalLap(tag) ?? await CachedLapAsync(fetchSessionId, lapSpec, profile);
                if (profile.IsCancellationRequested || _circuitSessionId != _dashboardSelectedSessionId) return;
                lapPoints = cachedLap.Points; lapTime = cachedLap.Time;
            }

            if (lapPoints != null && lapPoints.Count >= 10 &&
                _circuitLap1Points is { Count: >= 10 } && !SameLayout(_circuitLap1Points, lapPoints))
            {
                ClearCircuitLap2();
                DashJackCircuitStatus.Text = L.Get("ui.circuit.lap2_other_layout");
                RerenderCircuit();
                return;
            }
            if (lapPoints != null && lapPoints.Count >= 10)
            {
                _circuitLap2Points = lapPoints;
                _circuitRenderer.Lap2Label = item.Content?.ToString()?.Trim() ?? L.Get("ui.circuit.lap2_label");
                _circuitRenderer.Lap2Time = lapTime;
                var defaultBmp2 = _telemetryPanelRenderer.Render(
                    0, 0, 0, 0, 0, 0, 0, null, null,
                    _circuitRenderer.Lap2Label, CircuitTopViewRenderer.Lap2Color);
                DashJackTelemetryImage2.Source = defaultBmp2;
                DashJackTelemetryImage2.Opacity = 1;
                DashJackChartLap1Label.Text = _circuitRenderer.Lap1Label;
                DashJackChartLap2Label.Text = _circuitRenderer.Lap2Label;
                DashJackChartLapLegend.Visibility = Visibility.Visible;
                SetChartLap2LegendVisibility(Visibility.Visible);
                RerenderCircuit();
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Jack] Lap2 load error: {ex.Message}");
        }
    }

    private List<CircuitTopViewRenderer.LapPoint> ParseLapPoints(System.Text.Json.JsonElement pointsArr)
    {
        var points = new List<CircuitTopViewRenderer.LapPoint>();
        foreach (var pt in pointsArr.EnumerateArray())
        {
            // Parse tyre temps: tt = [[outer,mid,inner], [outer,mid,inner], ...]
            double[][]? tyreTemps = null;
            if (pt.TryGetProperty("tt", out var ttEl) &&
                ttEl.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                var ttList = new List<double[]>();
                foreach (var corner in ttEl.EnumerateArray())
                {
                    if (corner.ValueKind == System.Text.Json.JsonValueKind.Array)
                    {
                        var zones = new List<double>();
                        foreach (var z in corner.EnumerateArray())
                            zones.Add(z.TryGetDouble(out var zv) ? zv : 0);
                        ttList.Add(zones.Count >= 3 ? zones.ToArray() : new[] { 0.0, 0.0, 0.0 });
                    }
                }
                if (ttList.Count >= 4) tyreTemps = ttList.ToArray();
            }

            // Parse brake temps: bt = [fl, fr, rl, rr]
            double[]? brakeTemps = null;
            if (pt.TryGetProperty("bt", out var btEl) &&
                btEl.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                var btList = new List<double>();
                foreach (var b in btEl.EnumerateArray())
                    btList.Add(b.TryGetDouble(out var bv) ? bv : 0);
                if (btList.Count >= 4) brakeTemps = btList.ToArray();
            }

            points.Add(new CircuitTopViewRenderer.LapPoint(
                GetJsonFloat(pt, "x"), GetJsonFloat(pt, "z"),
                GetJsonFloat(pt, "dist"), GetJsonFloat(pt, "speed"),
                GetJsonFloat(pt, "t"), GetJsonFloat(pt, "b"),
                GetJsonFloat(pt, "s"), GetJsonInt(pt, "g"),
                GetJsonFloat(pt, "c"), GetJsonFloat(pt, "sa"),
                tyreTemps, brakeTemps));
        }
        return CleanLapPoints(points);
    }

    /// <summary>One run from the line to the line, in metres (see <see cref="PitCrewSharp.Core.Coaching.LapPath.Clean"/>).</summary>
    private static List<CircuitTopViewRenderer.LapPoint> CleanLapPoints(List<CircuitTopViewRenderer.LapPoint> points) =>
        PitCrewSharp.Core.Coaching.LapPath.Clean(points, p => p.Dist, p => (p.X, p.Z), (p, d) => p with { Dist = d });

    /// <summary>Convert local SQLite telemetry points to CircuitTopViewRenderer.LapPoint records.</summary>
    private static List<CircuitTopViewRenderer.LapPoint> ConvertLocalLapPoints(
        List<LocalLapPositionPoint> localPoints)
    {
        return CleanLapPoints(CircuitTopViewRenderer.FromLocalPositions(localPoints));
    }

    private void DashJackCircuitImage_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        // Don't trigger click if we just finished panning
        if (_circuitPanning) return;

        var pos = e.GetPosition(DashJackCircuitImage);
        if (DashJackCircuitImage.ActualWidth <= 0 || DashJackCircuitImage.ActualHeight <= 0) return;

        double scaleX = _circuitRenderer.LastRenderWidth / DashJackCircuitImage.ActualWidth;
        double scaleY = _circuitRenderer.LastRenderHeight / DashJackCircuitImage.ActualHeight;
        var renderPos = new System.Windows.Point(pos.X * scaleX, pos.Y * scaleY);

        int closest = -1;
        double minDist = 20;
        foreach (var (num, sp) in _circuitRenderer.LastCornerPositions)
        {
            double d = Math.Sqrt(Math.Pow(sp.X - renderPos.X, 2) + Math.Pow(sp.Y - renderPos.Y, 2));
            if (d < minDist) { minDist = d; closest = num; }
        }

        if (closest > 0 && DashJackCornerList.ItemsSource is List<CornerAnalysisItem> items)
        {
            var idx = items.FindIndex(c => c.CornerNumber == closest);
            if (idx >= 0)
            {
                var container = DashJackCornerList.ItemContainerGenerator.ContainerFromIndex(idx) as FrameworkElement;
                container?.BringIntoView();
            }
        }
    }

    // ── Circuit Zoom / Pan / Playback ────────────────────────────────

    private void DashJackCircuitImage_Wheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
    {
        // Zoom-to-cursor: remember world position under mouse before zoom
        var mousePos = e.GetPosition(DashJackCircuitImage);
        double scaleX = _circuitRenderer.LastRenderWidth / Math.Max(1, DashJackCircuitImage.ActualWidth);
        double scaleY = _circuitRenderer.LastRenderHeight / Math.Max(1, DashJackCircuitImage.ActualHeight);
        var renderPos = new Point(mousePos.X * scaleX, mousePos.Y * scaleY);

        // Get world position under cursor before zoom
        var worldBefore = _circuitRenderer.ScreenToWorld(renderPos);

        // Apply zoom
        double factor = e.Delta > 0 ? 1.15 : (1.0 / 1.15);
        double newZoom = Math.Max(1, Math.Min(20, _circuitRenderer.Zoom * factor));
        _circuitRenderer.Zoom = newZoom;

        // Get world position under cursor after zoom
        var worldAfter = _circuitRenderer.ScreenToWorld(renderPos);

        // Adjust pan so the same world point stays under the cursor
        _circuitRenderer.PanX += worldBefore.X - worldAfter.X;
        _circuitRenderer.PanZ += worldBefore.Z - worldAfter.Z;

        // Reset pan when fully zoomed out
        if (newZoom <= 1.01)
        {
            _circuitRenderer.PanX = 0;
            _circuitRenderer.PanZ = 0;
            _circuitRenderer.AutoFollowPaused = false;
        }

        _circuitRenderer.ClampPan();

        // Resume auto-follow on zoom and center on dot
        _circuitRenderer.AutoFollowPaused = false;
        _circuitRenderer.UpdateAutoFollowPan(_circuitLap1Points);

        RerenderCircuit();
        e.Handled = true;
    }

    private void DashJackCircuitImage_RightDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        _circuitPanning = true;
        _circuitRenderer.AutoFollowPaused = true; // Manual pan pauses auto-follow
        _circuitPanStart = e.GetPosition(DashJackCircuitImage);
        _circuitPanStartX = _circuitRenderer.PanX;
        _circuitPanStartZ = _circuitRenderer.PanZ;
        DashJackCircuitImage.CaptureMouse();
        e.Handled = true;
    }

    private void DashJackCircuitImage_RightUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (_circuitPanning)
        {
            _circuitPanning = false;
            DashJackCircuitImage.ReleaseMouseCapture();
            e.Handled = true;
        }
    }

    private void DashJackCircuitImage_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_circuitPanning) return;

        var pos = e.GetPosition(DashJackCircuitImage);
        double scale = _circuitRenderer.LastBaseScale * _circuitRenderer.Zoom;
        if (scale <= 0) return;

        double scaleX = _circuitRenderer.LastRenderWidth / Math.Max(1, DashJackCircuitImage.ActualWidth);
        double scaleY = _circuitRenderer.LastRenderHeight / Math.Max(1, DashJackCircuitImage.ActualHeight);

        double dx = (pos.X - _circuitPanStart.X) * scaleX;
        double dy = (pos.Y - _circuitPanStart.Y) * scaleY;

        _circuitRenderer.PanX = _circuitPanStartX - dx / scale;
        _circuitRenderer.PanZ = _circuitPanStartZ + dy / scale; // Inverted Y
        _circuitRenderer.ClampPan();

        RerenderCircuit();
    }

    private void DashJackZoomReset_Click(object sender, RoutedEventArgs e)
    {
        _circuitRenderer.Zoom = 1.0;
        _circuitRenderer.PanX = 0;
        _circuitRenderer.PanZ = 0;
        _circuitRenderer.PlaybackProgress = -1;
        _circuitRenderer.AutoFollowPaused = false;
        _chartRenderer.ZoomStartDist = -1;
        _chartRenderer.ZoomEndDist = -1;
        _chartRenderer.PlaybackProgress = -1;
        _circuitPlaybackTimer?.Stop();
        DashJackPlayBtn.Content = "▶";
        DashJackTimeline.Value = 0;
        DashJackTimeline.IsEnabled = false;
        DashJackTimeLabel.Text = "";
        // Reset to default telemetry view (keep panel 1 visible)
        var defaultBmp = _telemetryPanelRenderer.Render(
            0, 0, 0, 0, 0, 0, 0, null, null,
            _circuitRenderer.Lap1Label, CircuitTopViewRenderer.Lap1Color);
        DashJackTelemetryImage1.Source = defaultBmp;
        DashJackTelemetryImage1.Visibility = Visibility.Visible;
        DashJackTelemetryImage2.Opacity = 0;
        RerenderCircuit();
    }

    private void DashJackPlay_Click(object sender, RoutedEventArgs e)
    {
        if (_circuitLap1Points == null || _circuitLap1Points.Count < 10) return;

        if (_circuitPlaybackTimer == null)
        {
            _circuitPlaybackTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(33) // ~30fps
            };
            _circuitPlaybackTimer.Tick += CircuitPlayback_Tick;
        }

        if (_circuitPlaybackTimer.IsEnabled)
        {
            // Pause
            _circuitPlaybackTimer.Stop();
            DashJackPlayBtn.Content = "▶";
        }
        else
        {
            // Play (reset if finished)
            if (_circuitRenderer.PlaybackProgress >= 1 || _circuitRenderer.PlaybackProgress < 0)
                _circuitRenderer.PlaybackProgress = 0;

            _circuitRenderer.AutoFollowPaused = false; // Resume auto-follow on play
            DashJackTimeline.IsEnabled = true;
            _circuitPlaybackTimer.Start();
            DashJackPlayBtn.Content = "⏸";
        }
    }

    private void CircuitPlayback_Tick(object? sender, EventArgs e)
    {
        if (_circuitLap1Points == null || _circuitLap1Points.Count < 2) return;

        double speed = GetCircuitPlaybackSpeed();

        // Estimate lap duration from data for smooth playback pacing
        double maxDist = _circuitLap1Points[^1].Dist;
        double avgSpeed = _circuitLap1Points.Where(p => p.Speed > 1).DefaultIfEmpty(_circuitLap1Points[0])
            .Average(p => p.Speed);
        double estLapTime = avgSpeed > 1 ? maxDist / (avgSpeed / 3.6) : 90;
        if (estLapTime < 10) estLapTime = 90;
        if (_circuitRenderer.Lap1Time > 10) estLapTime = _circuitRenderer.Lap1Time;   // the lap's own time, when known

        double progressPerTick = speed * 0.033 / estLapTime;
        _circuitRenderer.PlaybackProgress += progressPerTick;

        if (_circuitRenderer.PlaybackProgress >= 1)
        {
            _circuitRenderer.PlaybackProgress = 1;
            _circuitPlaybackTimer?.Stop();
            DashJackPlayBtn.Content = "▶";
        }

        // Auto-follow: center view on playback dot when zoomed in
        if (_circuitRenderer.AutoFollow && !_circuitRenderer.AutoFollowPaused && _circuitRenderer.Zoom > 1)
            _circuitRenderer.UpdateAutoFollowPan(_circuitLap1Points);

        _updatingCircuitTimeline = true;
        DashJackTimeline.Value = _circuitRenderer.PlaybackProgress;
        _updatingCircuitTimeline = false;

        // Update time label (M:SS / M:SS)
        UpdateCircuitTimeLabel();

        RerenderCircuit();
        UpdateTelemetryPanel();
    }

    private void UpdateTelemetryPanel()
    {
        if (_circuitLap1Points == null || _circuitRenderer.PlaybackProgress < 0) return;

        var pt1 = CircuitTopViewRenderer.FindPointAtProgress(
            _circuitLap1Points, _circuitRenderer.PlaybackProgress);
        if (pt1 == null) return;

        // Lap 1 panel (left of circuit)
        var bmp1 = _telemetryPanelRenderer.Render(
            pt1.Steering, pt1.Gear, pt1.Speed,
            pt1.Throttle, pt1.Brake, pt1.Clutch,
            pt1.SlipAngle, pt1.TyreTemps, pt1.BrakeTemps,
            _circuitRenderer.Lap1Label, CircuitTopViewRenderer.Lap1Color);
        DashJackTelemetryImage1.Source = bmp1;
        DashJackTelemetryImage1.Visibility = Visibility.Visible;

        // Lap 2 panel (if available)
        if (_circuitLap2Points != null && _circuitLap2Points.Count >= 10)
        {
            var pt2 = CircuitTopViewRenderer.FindPointAtProgress(
                _circuitLap2Points, _circuitRenderer.PlaybackProgress);
            if (pt2 != null)
            {
                var bmp2 = _telemetryPanelRenderer.Render(
                    pt2.Steering, pt2.Gear, pt2.Speed,
                    pt2.Throttle, pt2.Brake, pt2.Clutch,
                    pt2.SlipAngle, pt2.TyreTemps, pt2.BrakeTemps,
                    _circuitRenderer.Lap2Label, CircuitTopViewRenderer.Lap2Color);
                DashJackTelemetryImage2.Source = bmp2;
                DashJackTelemetryImage2.Opacity = 1;
            }
        }
        else
        {
            DashJackTelemetryImage2.Opacity = 0;
        }
    }

    private void DashJackTimeline_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updatingCircuitTimeline) return;
        if (DashJackTimeline == null) return;
        _circuitRenderer.PlaybackProgress = DashJackTimeline.Value;
        DashJackTimeline.IsEnabled = true;
        UpdateCircuitTimeLabel();
        RerenderCircuit();
        UpdateTelemetryPanel();
    }

    private double GetCircuitPlaybackSpeed()
    {
        if (DashJackSpeedSelect == null) return 1.0;
        return DashJackSpeedSelect.SelectedIndex switch
        {
            0 => 0.1,
            1 => 0.25,
            2 => 0.5,
            3 => 1.0,
            4 => 2.0,
            5 => 3.0,
            6 => 5.0,
            _ => 1.0
        };
    }

    private void DashJackSpeed_Changed(object sender, SelectionChangedEventArgs e)
    {
        // Speed is read on each playback tick, no extra action needed
    }

    /// <summary>
    /// Updates the time label next to the timeline: "M:SS / M:SS".
    /// Uses the longest lap time as total duration.
    /// </summary>
    private void UpdateCircuitTimeLabel()
    {
        double duration = Math.Max(_circuitRenderer.Lap1Time, _circuitRenderer.Lap2Time);
        if (duration <= 0)
        {
            // Estimate from distance/speed if no lap time available
            if (_circuitLap1Points != null && _circuitLap1Points.Count > 2)
            {
                double maxDist = _circuitLap1Points[^1].Dist;
                double avgSpd = _circuitLap1Points.Where(p => p.Speed > 1)
                    .DefaultIfEmpty(_circuitLap1Points[0]).Average(p => p.Speed);
                duration = avgSpd > 1 ? maxDist / (avgSpd / 3.6) : 90;
            }
            else duration = 90;
        }

        double current = _circuitRenderer.PlaybackProgress * duration;
        DashJackTimeLabel.Text = $"{FormatTimeMMSS(current)} / {FormatTimeMMSS(duration)}";
    }

    private static string FormatTimeMMSS(double seconds)
    {
        if (seconds <= 0) return "0:00";
        int m = (int)(seconds / 60);
        int s = (int)(seconds % 60);
        return $"{m}:{s:D2}";
    }

    private void SetChartLap2LegendVisibility(Visibility vis)
    {
        // Lap 2 legend row is now a single panel (DashJackChartLapLegend)
        // This method kept for compatibility with callers
    }

    // ── Chart Mouse Handlers ──────────────────────────────────────

    private void DashJackChartImage_LeftDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (_circuitLap1Points == null || _circuitLap1Points.Count < 10) return;

        var pos = e.GetPosition(DashJackChartImage);
        double dist = _chartRenderer.ScreenXToDist(pos.X, DashJackChartImage.ActualWidth);
        if (dist < 0) return;

        _chartDragZooming = true;
        _chartDragStartDist = dist;
        _chartDragStartPos = pos;
        DashJackChartImage.CaptureMouse();
        e.Handled = true;
    }

    private void DashJackChartImage_LeftUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (_circuitLap1Points == null || _circuitLap1Points.Count < 10) return;

        DashJackChartImage.ReleaseMouseCapture();

        var pos = e.GetPosition(DashJackChartImage);

        if (_chartDragZooming)
        {
            _chartDragZooming = false;
            double dragPixels = Math.Abs(pos.X - _chartDragStartPos.X);

            if (dragPixels > 8)
            {
                // Drag-zoom: zoom into selected distance range
                double endDist = _chartRenderer.ScreenXToDist(pos.X, DashJackChartImage.ActualWidth);
                if (endDist >= 0)
                {
                    double zs = Math.Min(_chartDragStartDist, endDist);
                    double ze = Math.Max(_chartDragStartDist, endDist);
                    if (ze - zs > 10) // minimum 10m
                    {
                        _chartRenderer.ZoomStartDist = zs;
                        _chartRenderer.ZoomEndDist = ze;
                        RerenderChart();
                    }
                }
            }
            else
            {
                // Click: set playback position
                double progress = _chartRenderer.ScreenXToProgress(pos.X,
                    DashJackChartImage.ActualWidth, _circuitLap1Points);
                if (progress >= 0 && progress <= 1)
                {
                    _circuitRenderer.PlaybackProgress = progress;
                    DashJackTimeline.IsEnabled = true;
                    _updatingCircuitTimeline = true;
                    DashJackTimeline.Value = progress;
                    _updatingCircuitTimeline = false;
                    UpdateCircuitTimeLabel();
                    RerenderCircuit();
                    UpdateTelemetryPanel();
                }
            }
        }

        e.Handled = true;
    }

    private void DashJackChartImage_RightDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        // Reset chart zoom to full lap view
        _chartRenderer.ZoomStartDist = -1;
        _chartRenderer.ZoomEndDist = -1;
        RerenderChart();
        e.Handled = true;
    }

    private void DashJackChartImage_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_circuitLap1Points == null || _circuitLap1Points.Count < 10) return;

        var pos = e.GetPosition(DashJackChartImage);
        double progress = _chartRenderer.ScreenXToProgress(pos.X,
            DashJackChartImage.ActualWidth, _circuitLap1Points);

        if (progress >= 0 && progress <= 1)
        {
            _chartRenderer.HoverProgress = progress;
            RerenderChart();
        }
    }

    private void DashJackChartImage_Wheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
    {
        if (_circuitLap1Points == null || _circuitLap1Points.Count < 10) return;

        var pos = e.GetPosition(DashJackChartImage);
        double mouseDist = _chartRenderer.ScreenXToDist(pos.X, DashJackChartImage.ActualWidth);
        if (mouseDist < 0) return;

        double maxDist = _circuitLap1Points[^1].Dist;
        double curStart = _chartRenderer.ZoomStartDist >= 0 ? _chartRenderer.ZoomStartDist : 0;
        double curEnd = _chartRenderer.ZoomEndDist > curStart ? _chartRenderer.ZoomEndDist : maxDist;
        double curRange = curEnd - curStart;

        double factor = e.Delta > 0 ? 0.7 : 1.4; // scroll up = zoom in
        double newRange = curRange * factor;

        // Minimum 50m visible
        if (newRange < 50) newRange = 50;

        // Maximum = full lap
        if (newRange >= maxDist)
        {
            _chartRenderer.ZoomStartDist = -1;
            _chartRenderer.ZoomEndDist = -1;
        }
        else
        {
            // Keep mouse position at same relative position in view
            double mouseRatio = (mouseDist - curStart) / curRange;
            double newStart = mouseDist - mouseRatio * newRange;
            double newEnd = newStart + newRange;

            // Clamp to track distance
            if (newStart < 0) { newEnd -= newStart; newStart = 0; }
            if (newEnd > maxDist) { newStart -= (newEnd - maxDist); newEnd = maxDist; }
            newStart = Math.Max(0, newStart);

            _chartRenderer.ZoomStartDist = newStart;
            _chartRenderer.ZoomEndDist = newEnd;
        }

        RerenderChart();
        e.Handled = true;
    }

    private void DashJackChartImage_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _chartRenderer.HoverProgress = -1;
        _chartDragZooming = false;
        RerenderChart();
    }

    /// <summary>
    /// One measured value next to a setup category, readable: "Max temps: FL 668 °C · FR 658 °C · RL 521 °C · RR 512 °C"
    /// instead of the server's raw JSON ("max_temps: {"fl":668,...}", seen 30 October 2026). Temperatures in °C, wear and
    /// other 0..1 shares in percent.
    /// </summary>
    internal static string SetupValueText(string name, System.Text.Json.JsonElement value) => SetupValueDisplay.Format(name, value);

    private readonly CarSetupRenderer _carSetupRenderer = new();
    private readonly PitCrewSharp.Services.PaintBooth.CarModelFinder _carModelFinder = new();
    private readonly Dictionary<string, CarModelViews?> _carModelViews = new();

    /// <summary>
    /// The model of a session's car, seen from above and from the side, from the games on this PC (the Paint Booth's readers);
    /// null when none of them has the car. Kept per car for the app's life.
    /// </summary>
    private async Task<CarModelViews?> CarModelAsync(int localSessionId)
    {
        var session = _localStore.GetAllSessions().FirstOrDefault(s => s.Id == localSessionId);
        if (session == null || string.IsNullOrEmpty(session.Car)) return null;
        string key = $"{session.Game}|{session.Car}";
        if (_carModelViews.TryGetValue(key, out var known)) return known;
        CarModelViews? views = null;
        try
        {
            if (await _carModelFinder.FindAsync(session.Game ?? "", session.Car) is { } found)
            {
                string source = found.Source switch { "ams2" => "Automobilista 2", "ac" => "Assetto Corsa", "bng" => "BeamNG.drive", _ => found.Source };
                // Read and drawn off the UI thread (0.1-0.6 s); the pictures are frozen, so the UI thread can show them
                views = await Task.Run(() => CarModelViews.Render(PitCrewSharp.Services.PaintBooth.GlbMesh.Load(found.GlbPath),
                    found.ModelName, found.SameGame, source));
            }
        }
        catch (Exception ex)
        {
            LogAction("CarloCar", $"model of {key}: {ex.Message}");
        }
        _carModelViews[key] = views;
        return views;
    }

    /// <summary>
    /// Carlo's drawing of the car for the session picked: from above and from the side, from this PC's copy of the session
    /// (also when the server has the session: its setup advice has no telemetry to draw with). Hidden without a local copy.
    /// </summary>
    private async Task ShowCarloCarAsync(int sessionId)
    {
        DashCarloCarPanel.Visibility = Visibility.Collapsed;
        DashCarloCarImage.Source = null;
        try
        {
            int? local = _apiClient.IsLoggedIn && !_dashboardUsesLocalSessions ? _localStore.LocalSessionIdForServer(sessionId) : sessionId;
            if (local is not int id) return;
            var picture = await OfflineCoaching.CarPictureAsync(id);
            if (_dashboardSelectedSessionId != sessionId || picture == null) return;
            var model = await CarModelAsync(id);
            if (_dashboardSelectedSessionId != sessionId) return;
            DashCarloCarImage.Source = _carSetupRenderer.Render(picture, model);
            DashCarloCarPanel.Visibility = Visibility.Visible;
            LogAction("CarloCar", $"{sessionId} local {id}: {picture.Wheels.Count(w => w.HasAnything)} wheels, "
                + $"side view {picture.HasSideView}, marks {string.Join(",", picture.Marks.Keys)}, "
                + (model != null ? $"model {model.ModelName} ({model.SourceName}), axles {model.FrontAxleZ:F2}/{model.RearAxleZ:F2} m" : "no model"));
        }
        catch (Exception ex)
        {
            LogAction("CarloCar", $"{sessionId}: {ex.Message}");
        }
    }

    /// <summary>Carlo's setup advice made on this PC (LocalSetupAdvisor) in the setup panels of his tab.</summary>
    private void ShowLocalSetupAdvice(SetupAdviceResult localAdvice)
    {
        // Map LocalSetupAdvisor output to UI
        var setupItems = new List<SetupCategoryItem>();
        var problems = new List<SetupProblemItem>();
        foreach (var cat in localAdvice.Categories)
        {
            var recs = new List<SetupRecItem>();
            foreach (var rec in cat.Recommendations)
            {
                recs.Add(new SetupRecItem
                {
                    Text = rec.Text,
                    Detail = rec.Detail,
                    SeverityColor = SeverityToBrush(rec.Severity)
                });
                if (rec.Severity == "red" || rec.Severity == "yellow")
                {
                    problems.Add(new SetupProblemItem
                    {
                        Icon = rec.Severity == "red" ? "🔴" : "🟡",
                        Text = rec.Text,
                        Detail = rec.Detail,
                        Adjustments = cat.Category,
                        SeverityColor = SeverityToBrush(rec.Severity),
                        SortOrder = rec.Severity == "red" ? 0 : 1
                    });
                }
            }
            var cvParts = cat.CurrentValues.Select(kv =>
                SetupValueText(kv.Key, System.Text.Json.JsonSerializer.SerializeToElement(kv.Value)));
            setupItems.Add(new SetupCategoryItem
            {
                Category = cat.Category,
                StatusColor = SeverityToBrush(cat.Status),
                CurrentValues = string.Join(" | ", cvParts),
                Recommendations = recs
            });
        }
        if (setupItems.Count > 0)
        {
            DashCarloSetupList.ItemsSource = setupItems;
            DashCarloSetupPanel.Visibility = Visibility.Visible;
        }
        problems.Sort((a, b) => a.SortOrder.CompareTo(b.SortOrder));
        if (problems.Count > 0)
        {
            DashCarloProblemsList.ItemsSource = problems;
            DashCarloProblemsPanel.Visibility = Visibility.Visible;
        }
        else
        {
            DashCarloProblemsPanel.Visibility = Visibility.Collapsed;
        }

        // Priority recommendations
        if (localAdvice.PriorityRecommendations.Count > 0)
        {
            var prioItems = new List<SetupPriorityItem>();
            int idx = 1;
            foreach (var rec in localAdvice.PriorityRecommendations)
            {
                prioItems.Add(new SetupPriorityItem
                {
                    Index = $"{idx++}.",
                    Text = rec.Text,
                    SeverityColor = SeverityToBrush(rec.Severity)
                });
            }
            DashCarloPriorityList.ItemsSource = prioItems;
            DashCarloPriorityPanel.Visibility = Visibility.Visible;
        }
    }

    private async Task LoadCarloDataAsync(int sessionId, System.Text.Json.JsonElement? analysis)
    {
        // Coach advice, from the analysis in the chosen language (it was the server's Dutch text: the 0.8.2 review on overtake.gg).
        if (analysis.HasValue)
        {
            var text = CoachAdviceBuilder.Carlo(analysis.Value);
            Dispatcher.Invoke(() => DashCarloAdvice.Text = text);
        }
        await Task.CompletedTask;

        // Setup advice (server-first, local fallback)
        try
        {
            var setupData = await _apiClient.GetSetupAdviceAsync(sessionId);
            if (!setupData.HasValue)
            {
                // Local fallback: Carlo's advice from this session's local data, with the community's setup for the track and car
                // (the list holds server ids: the local analysis had been given a server id, and so another session)
                try
                {
                    int localId = _localStore.GetLocalSessionIdByServerId(sessionId);
                    if (localId > 0 && await OfflineCoaching.SetupAdviceAsync(localId) is { Categories.Count: > 0 } localAdvice)
                        Dispatcher.Invoke(() => ShowLocalSetupAdvice(localAdvice));
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[SetupAdvice] Local fallback error: {ex.Message}");
                }
            }
            if (setupData.HasValue)
            {
                var sdRoot = setupData.Value;
                // Server returns { success, advice: { categories, priority_recommendations, narrative } }
                var sd = sdRoot.TryGetProperty("advice", out var adviceObj) ? adviceObj : sdRoot;
                Dispatcher.Invoke(() =>
                {
                    if (sd.TryGetProperty("categories", out var cats) && cats.ValueKind == System.Text.Json.JsonValueKind.Array)
                    {
                        var setupItems = new List<SetupCategoryItem>();
                        foreach (var cat in cats.EnumerateArray())
                        {
                            var status = cat.TryGetProperty("status", out var sVal) && sVal.ValueKind == System.Text.Json.JsonValueKind.String ? sVal.GetString() ?? "green" : "green";
                            var category = cat.TryGetProperty("category", out var cVal) && cVal.ValueKind == System.Text.Json.JsonValueKind.String ? cVal.GetString() ?? "" : "";

                            // Current values
                            var cvParts = new List<string>();
                            if (cat.TryGetProperty("current_values", out var cv) && cv.ValueKind == System.Text.Json.JsonValueKind.Object)
                            {
                                foreach (var prop in cv.EnumerateObject())
                                    cvParts.Add(SetupValueText(prop.Name, prop.Value));
                            }

                            // Recommendations
                            var recs = new List<SetupRecItem>();
                            if (cat.TryGetProperty("recommendations", out var recsArr) && recsArr.ValueKind == System.Text.Json.JsonValueKind.Array)
                            {
                                foreach (var rec in recsArr.EnumerateArray())
                                {
                                    var sev = rec.TryGetProperty("severity", out var sevVal) && sevVal.ValueKind == System.Text.Json.JsonValueKind.String ? sevVal.GetString() ?? "green" : "green";
                                    recs.Add(new SetupRecItem
                                    {
                                        Text = rec.TryGetProperty("text", out var tVal) && tVal.ValueKind == System.Text.Json.JsonValueKind.String ? tVal.GetString() ?? "" : "",
                                        Detail = rec.TryGetProperty("detail", out var dVal) && dVal.ValueKind == System.Text.Json.JsonValueKind.String ? dVal.GetString() ?? "" : "",
                                        SeverityColor = SeverityToBrush(sev)
                                    });
                                }
                            }

                            setupItems.Add(new SetupCategoryItem
                            {
                                Category = category,
                                StatusColor = SeverityToBrush(status),
                                CurrentValues = string.Join(" | ", cvParts),
                                Recommendations = recs
                            });
                        }
                        if (setupItems.Count > 0)
                        {
                            DashCarloSetupList.ItemsSource = setupItems;
                            DashCarloSetupPanel.Visibility = Visibility.Visible;
                        }
                    }

                    // Problems list (red/yellow issues extracted from all categories)
                    if (sd.TryGetProperty("categories", out var probCats) && probCats.ValueKind == System.Text.Json.JsonValueKind.Array)
                    {
                        var problems = new List<SetupProblemItem>();
                        foreach (var pCat in probCats.EnumerateArray())
                        {
                            if (pCat.TryGetProperty("recommendations", out var pRecs) && pRecs.ValueKind == System.Text.Json.JsonValueKind.Array)
                            {
                                foreach (var pRec in pRecs.EnumerateArray())
                                {
                                    var pSev = pRec.TryGetProperty("severity", out var pSevVal) && pSevVal.ValueKind == System.Text.Json.JsonValueKind.String ? pSevVal.GetString() ?? "green" : "green";
                                    if (pSev == "red" || pSev == "yellow")
                                    {
                                        var adjTexts = new List<string>();
                                        if (pRec.TryGetProperty("adjustments", out var adjArr) && adjArr.ValueKind == System.Text.Json.JsonValueKind.Array)
                                        {
                                            foreach (var adj in adjArr.EnumerateArray())
                                            {
                                                var label = adj.TryGetProperty("label", out var lv) && lv.ValueKind == System.Text.Json.JsonValueKind.String ? lv.GetString() ?? "" : "";
                                                var dir = adj.TryGetProperty("direction", out var dv) && dv.ValueKind == System.Text.Json.JsonValueKind.String ? dv.GetString() ?? "" : "";
                                                if (!string.IsNullOrEmpty(label))
                                                    adjTexts.Add(dir == "up" ? $"▲ {label}" : dir == "down" ? $"▼ {label}" : label);
                                            }
                                        }
                                        problems.Add(new SetupProblemItem
                                        {
                                            Icon = pSev == "red" ? "🔴" : "🟡",
                                            Text = pRec.TryGetProperty("text", out var ptVal) && ptVal.ValueKind == System.Text.Json.JsonValueKind.String ? ptVal.GetString() ?? "" : "",
                                            Detail = pRec.TryGetProperty("detail", out var pdVal) && pdVal.ValueKind == System.Text.Json.JsonValueKind.String ? pdVal.GetString() ?? "" : "",
                                            Adjustments = string.Join("  •  ", adjTexts),
                                            SeverityColor = SeverityToBrush(pSev),
                                            SortOrder = pSev == "red" ? 0 : 1
                                        });
                                    }
                                }
                            }
                        }
                        problems.Sort((a, b) => a.SortOrder.CompareTo(b.SortOrder));
                        if (problems.Count > 0)
                        {
                            DashCarloProblemsPanel.Visibility = Visibility.Visible;
                            DashCarloProblemsList.ItemsSource = problems;
                        }
                        else
                        {
                            DashCarloProblemsPanel.Visibility = Visibility.Collapsed;
                        }
                    }

                    // Priority recommendations
                    if (sd.TryGetProperty("priority_recommendations", out var pr) && pr.ValueKind == System.Text.Json.JsonValueKind.Array)
                    {
                        var prioItems = new List<SetupPriorityItem>();
                        int idx = 1;
                        foreach (var rec in pr.EnumerateArray())
                        {
                            var sev = rec.TryGetProperty("severity", out var sevVal) && sevVal.ValueKind == System.Text.Json.JsonValueKind.String ? sevVal.GetString() ?? "yellow" : "yellow";
                            prioItems.Add(new SetupPriorityItem
                            {
                                Index = $"{idx++}.",
                                Text = rec.TryGetProperty("text", out var tVal) && tVal.ValueKind == System.Text.Json.JsonValueKind.String ? tVal.GetString() ?? "" : "",
                                SeverityColor = SeverityToBrush(sev)
                            });
                        }
                        if (prioItems.Count > 0)
                        {
                            DashCarloPriorityList.ItemsSource = prioItems;
                            DashCarloPriorityPanel.Visibility = Visibility.Visible;
                        }
                    }

                });
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Setup advice load error: {ex.Message}");
        }
    }

    private async Task LoadFredDataAsync(int sessionId, System.Text.Json.JsonElement? analysis, System.Text.Json.JsonElement? fullResponse = null)
    {
        // Show detail view (hide session list)
        Dispatcher.Invoke(() =>
        {
            FredSessionsListView.Visibility = Visibility.Collapsed;
            FredReportDetailView.Visibility = Visibility.Visible;
        });

        if (analysis.HasValue)
        {
            var a = analysis.Value;
            Dispatcher.Invoke(() =>
            {
                // Track and car come from the analysis wrapper (not the analysis_json)
                if (fullResponse.HasValue && fullResponse.Value.TryGetProperty("analysis", out var wrapper))
                {
                    DashFredCircuit.Text = GetJsonString(wrapper, "track");
                    DashFredCar.Text = GetJsonString(wrapper, "car");
                }
                else
                {
                    DashFredCircuit.Text = GetJsonString(a, "track");
                    DashFredCar.Text = GetJsonString(a, "car");
                }

                DashFredLaps.Text = GetJsonInt(a, "laps_completed").ToString();

                // Best lap from driving_metrics
                if (a.TryGetProperty("driving_metrics", out var dm))
                    DashFredBestLap.Text = FormatLapTime(GetJsonFloat(dm, "best_lap"));
                else
                    DashFredBestLap.Text = FormatLapTime(GetJsonFloat(a, "best_lap"));

                // Crashes from safety_metrics
                if (a.TryGetProperty("safety_metrics", out var sm))
                    DashFredCrashes.Text = GetJsonInt(sm, "crash_count").ToString();
                else
                    DashFredCrashes.Text = GetJsonInt(a, "crash_count").ToString();

                // Duration in minutes from top-level
                var durationMin = GetJsonFloat(a, "duration_minutes");
                if (durationMin > 0)
                {
                    var dur = TimeSpan.FromMinutes(durationMin);
                    DashFredDuration.Text = dur.TotalHours >= 1
                        ? $"{(int)dur.TotalHours}h {dur.Minutes}m"
                        : $"{dur.Minutes}m {dur.Seconds}s";
                }
            });
        }

        // Ratings
        var ratings = await _apiClient.GetRatingsAsync();
        if (ratings != null)
        {
            Dispatcher.Invoke(() =>
            {
                DashFredSafety.Text = $"{ratings.SafetyRating:F1}";
                DashFredClass.Text = ratings.SafetyClass;
                DashFredXp.Text = FormatNumber(ratings.TotalXp);
                DashFredLevel.Text = ratings.XpLevel;
            });
        }

        // Fred & Ed commentary (dialogue format)
        var advice = await _apiClient.GetCoachAdviceAsync("Fred", sessionId);
        if (advice.HasValue)
        {
            var adviceText = GetJsonString(advice.Value, "advice");
            Dispatcher.Invoke(() => RenderFredEdDialogue(adviceText));
        }

        // Lap times table
        try
        {
            var lapData = await _apiClient.GetSessionLapsAsync(sessionId);
            if (lapData.HasValue && lapData.Value.TryGetProperty("laps", out var lapsArr) &&
                lapsArr.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                Dispatcher.Invoke(() =>
                {
                    var items = new List<FredLapTimeItem>();
                    float bestTime = float.MaxValue;

                    // First pass: find best valid lap
                    foreach (var l in lapsArr.EnumerateArray())
                    {
                        var lt = GetJsonFloat(l, "lap_time");
                        bool valid = true;
                        if (l.TryGetProperty("valid", out var vEl))
                            valid = vEl.ValueKind == System.Text.Json.JsonValueKind.True ||
                                   (vEl.ValueKind == System.Text.Json.JsonValueKind.Number && vEl.GetInt32() != 0);
                        if (lt > 0 && valid && lt < bestTime) bestTime = lt;
                    }

                    // Second pass: build items
                    foreach (var l in lapsArr.EnumerateArray())
                    {
                        var lt = GetJsonFloat(l, "lap_time");
                        var lapNum = GetJsonInt(l, "lap_number");
                        bool valid = true;
                        if (l.TryGetProperty("valid", out var vEl))
                            valid = vEl.ValueKind == System.Text.Json.JsonValueKind.True ||
                                   (vEl.ValueKind == System.Text.Json.JsonValueKind.Number && vEl.GetInt32() != 0);

                        bool isBest = lt > 0 && bestTime < float.MaxValue && Math.Abs(lt - bestTime) < 0.001f;
                        float delta = (lt > 0 && bestTime < float.MaxValue) ? lt - bestTime : 0;

                        var cyanBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x4E, 0xCD, 0xC4));
                        var redBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE6, 0x39, 0x46));
                        var dimBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x88, 0x88, 0x88));
                        var whiteBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Colors.White);

                        items.Add(new FredLapTimeItem
                        {
                            LapNumber = lapNum.ToString(),
                            Time = FormatLapTime(lt),
                            ValidIcon = valid ? "\u2713" : "\u2717",
                            Delta = isBest ? L.Get("ui.circuit.best_marker") : (delta > 0 ? $"+{delta:F3}" : "—"),
                            RowForeground = isBest ? cyanBrush : (!valid ? dimBrush : whiteBrush),
                            RowWeight = isBest ? FontWeights.Bold : FontWeights.Normal,
                            ValidColor = valid ? cyanBrush : redBrush,
                            DeltaColor = isBest ? cyanBrush : (delta > 0 ? redBrush : dimBrush),
                            StrikeThrough = valid ? null : TextDecorations.Strikethrough
                        });
                    }

                    FredLapTimesList.ItemsSource = items;
                    FredLapTimesPanel.Visibility = items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
                });
            }
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[Fred] Lap times error: {ex.Message}"); }

    }

    private void RenderFredEdDialogue(string adviceText)
    {
        FredEdDialoguePanel.Children.Clear();

        if (string.IsNullOrEmpty(adviceText) || adviceText == "—")
        {
            FredEdDialoguePanel.Children.Add(new TextBlock
            {
                Text = L.Get("ui.fred.select_session_hint"),
                Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0xC0, 0xFF, 0xFF, 0xFF)),
                FontSize = 11, TextWrapping = TextWrapping.Wrap
            });
            return;
        }

        var paragraphs = adviceText.Split(new[] { "\n\n" }, StringSplitOptions.RemoveEmptyEntries);
        foreach (var para in paragraphs)
        {
            var trimmed = para.Trim();
            if (string.IsNullOrEmpty(trimmed)) continue;

            // Detect if this is an Ed line (starts with "Ed:" or similar)
            bool isEd = trimmed.StartsWith("Ed:", StringComparison.OrdinalIgnoreCase) ||
                        trimmed.StartsWith("Ed ", StringComparison.OrdinalIgnoreCase);

            var borderColor = isEd
                ? System.Windows.Media.Color.FromRgb(0x5B, 0xC0, 0xEB)  // Cyan for Ed
                : System.Windows.Media.Color.FromRgb(0xFF, 0xD9, 0x3D); // Yellow for Fred

            var border = new Border
            {
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x0F,
                    borderColor.R, borderColor.G, borderColor.B)),
                BorderBrush = new System.Windows.Media.SolidColorBrush(borderColor),
                BorderThickness = new Thickness(3, 0, 0, 0),
                CornerRadius = new CornerRadius(0, 6, 6, 0),
                Padding = new Thickness(12, 8, 12, 8),
                Margin = new Thickness(0, 0, 0, 6)
            };

            var tb = new TextBlock
            {
                Text = trimmed,
                FontSize = 11,
                Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xDD, 0xDD, 0xDD)),
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 18
            };
            border.Child = tb;
            FredEdDialoguePanel.Children.Add(border);
        }
    }

    private void DrawOverviewRatingChart(List<(float sr, int xp)> history)
    {
        OverviewRatingCanvas.Children.Clear();
        double W = OverviewRatingCanvas.ActualWidth > 0 ? OverviewRatingCanvas.ActualWidth : 600;
        double H = 160;
        double padL = 50, padR = 20, padT = 20, padB = 30;
        double plotW = W - padL - padR;
        double plotH = H - padT - padB;

        float minSR = history.Min(h => h.sr);
        float maxSR = history.Max(h => h.sr);
        if (Math.Abs(maxSR - minSR) < 0.1f) { minSR -= 1; maxSR += 1; }
        int maxXP = Math.Max(100, history.Max(h => h.xp));

        // Grid lines
        for (int i = 0; i <= 4; i++)
        {
            double y = padT + (i / 4.0) * plotH;
            var line = new System.Windows.Shapes.Line
            {
                X1 = padL, Y1 = y, X2 = W - padR, Y2 = y,
                Stroke = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x15, 0xFF, 0xFF, 0xFF)),
                StrokeThickness = 1
            };
            OverviewRatingCanvas.Children.Add(line);
        }

        // Safety Rating polyline (cyan)
        var srLine = new System.Windows.Shapes.Polyline
        {
            Stroke = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x4E, 0xCD, 0xC4)),
            StrokeThickness = 2
        };
        for (int i = 0; i < history.Count; i++)
        {
            double x = padL + (history.Count > 1 ? (i / (double)(history.Count - 1)) * plotW : plotW / 2);
            double y = padT + plotH - ((history[i].sr - minSR) / (maxSR - minSR)) * plotH;
            srLine.Points.Add(new System.Windows.Point(x, y));
        }
        OverviewRatingCanvas.Children.Add(srLine);

        // XP polyline (purple dashed)
        var xpLine = new System.Windows.Shapes.Polyline
        {
            Stroke = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xA2, 0x9B, 0xFE)),
            StrokeThickness = 1.5,
            StrokeDashArray = new System.Windows.Media.DoubleCollection { 4, 3 }
        };
        for (int i = 0; i < history.Count; i++)
        {
            double x = padL + (history.Count > 1 ? (i / (double)(history.Count - 1)) * plotW : plotW / 2);
            double y = padT + plotH - (history[i].xp / (double)maxXP) * plotH;
            xpLine.Points.Add(new System.Windows.Point(x, y));
        }
        OverviewRatingCanvas.Children.Add(xpLine);

        // Legend
        AddCanvasText(OverviewRatingCanvas, $"Safety Rating ({minSR:F1} — {maxSR:F1})", padL, H - 14, 0x4E, 0xCD, 0xC4, 9);
        AddCanvasText(OverviewRatingCanvas, $"XP (0 — {maxXP})", padL + 200, H - 14, 0xA2, 0x9B, 0xFE, 9);
    }

    private static void AddCanvasText(System.Windows.Controls.Canvas canvas, string text, double x, double y, byte r, byte g, byte b, double fontSize)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = fontSize,
            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b))
        };
        System.Windows.Controls.Canvas.SetLeft(tb, x);
        System.Windows.Controls.Canvas.SetTop(tb, y);
        canvas.Children.Add(tb);
    }

    // ===== Fred Sub-Tab Switching =====
    private string _fredActiveSubTab = "reports";
    private List<CommunityUserItem>? _communityUsersCache;
    private Dictionary<string, System.Text.Json.JsonElement> _realRacesCache = new();
    private bool _fredRaceSeriesInitialized = false;

    private void FredSubTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tab)
        {
            _fredActiveSubTab = tab;
            LogAction("FredSubTab", tab);

            var tabs = new[] { FredSubTabReports, FredSubTabRaces };
            var panels = new FrameworkElement[] { FredReportsPanel, FredRealRacesPanel };
            var tagMap = new[] { "reports", "realraces" };

            var activeBg = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x30, 0xE6, 0x39, 0x46));
            var inactiveBg = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Colors.Transparent);
            var activeFg = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Colors.White);
            var inactiveFg = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF));

            for (int i = 0; i < tabs.Length; i++)
            {
                bool active = tagMap[i] == tab;
                tabs[i].Background = active ? activeBg : inactiveBg;
                tabs[i].Foreground = active ? activeFg : inactiveFg;
                tabs[i].FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
                panels[i].Visibility = active ? Visibility.Visible : Visibility.Collapsed;
            }

            if (tab == "reports") BuildFredSessionsList();
            else if (tab == "realraces") _ = LoadFredRealRacesTabAsync();
        }
    }

    private void BuildFredSessionsList()
    {
        FredSessionsListPanel.Children.Clear();
        FredSessionsListView.Visibility = Visibility.Visible;
        FredReportDetailView.Visibility = Visibility.Collapsed;

        // Get sessions for the selected track+variation (all cars). Only sessions the server knows (a live session that has not
        // been synced has no server id yet); and the same fallback as Jack and Carlo: the track name alone when no session has
        // this variation. Without it Fred said "No sessions found" where the other tabs did find the track (28 September).
        List<DashboardSession> sessions;
        string trackLabel = string.IsNullOrEmpty(_selectedTrackVariation) ? _selectedTrack : $"{_selectedTrack} [{_selectedTrackVariation}]";
        if (!string.IsNullOrEmpty(_selectedTrack))
        {
            sessions = _allSessions
                .Where(s => s.Id > 0 && s.Track == _selectedTrack && (s.TrackVariation ?? "") == _selectedTrackVariation)
                .OrderByDescending(s => s.Date)
                .Take(20)
                .ToList();
            if (sessions.Count == 0)
                sessions = _allSessions.Where(s => s.Id > 0 && s.Track == _selectedTrack).OrderByDescending(s => s.Date).Take(20).ToList();
            FredSessionsListHint.Text = L.Get("ui.fred.sessions_for_track", trackLabel);
        }
        else
        {
            sessions = _allSessions.Where(s => s.Id > 0).OrderByDescending(s => s.Date).Take(20).ToList();
            FredSessionsListHint.Text = L.Get("ui.fred.all_sessions");
        }

        if (sessions.Count == 0)
        {
            // The track list holds every driver's tracks: say it is this track that you have not driven.
            FredSessionsListHint.Text = string.IsNullOrEmpty(_selectedTrack) || _allSessions.Count == 0
                ? L.Get("ui.fred.no_sessions")
                : L.Get("ui.fred.no_sessions_track", DashTrackSelector.SelectedItem?.ToString() ?? trackLabel);
            return;
        }

        foreach (var s in sessions)
        {
            var border = new Border
            {
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x10, 0xFF, 0xFF, 0xFF)),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(12, 8, 12, 8),
                Margin = new Thickness(0, 0, 0, 4),
                Cursor = System.Windows.Input.Cursors.Hand,
                Tag = s.Id
            };
            border.MouseLeftButtonDown += FredSessionItem_Click;

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var trackText = new TextBlock { Text = s.Track, Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Colors.White), FontSize = 11, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(trackText, 0);
            grid.Children.Add(trackText);

            var carText = new TextBlock { Text = s.Car, Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF)), FontSize = 10, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(carText, 1);
            grid.Children.Add(carText);

            var typeText = new TextBlock { Text = $"{s.SessionType} • {s.Laps}r", Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x4E, 0xCD, 0xC4)), FontSize = 10, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(typeText, 2);
            grid.Children.Add(typeText);

            var dateDisplay = "";
            if (DateTime.TryParse(s.Date, out var dt)) dateDisplay = dt.ToString("dd MMM HH:mm");
            else dateDisplay = s.Date;
            var dateText = new TextBlock { Text = dateDisplay, Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x60, 0xFF, 0xFF, 0xFF)), FontSize = 10, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(dateText, 3);
            grid.Children.Add(dateText);

            border.Child = grid;
            FredSessionsListPanel.Children.Add(border);
        }
    }

    private void FredSessionItem_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (sender is Border border && border.Tag is int sessionId)
        {
            // Set the session and load Fred data
            _dashboardSelectedSessionId = sessionId;
            FredSessionsListView.Visibility = Visibility.Collapsed;
            FredReportDetailView.Visibility = Visibility.Visible;
            _ = LoadCoachTabDataAsync(3);
        }
    }

    private void FredReportBack_Click(object sender, RoutedEventArgs e)
    {
        FredReportDetailView.Visibility = Visibility.Collapsed;
        FredSessionsListView.Visibility = Visibility.Visible;
    }

    // ===== Fred Community Sub-Tab =====
    private async Task LoadFredCommunityTabAsync()
    {
        try
        {
            if (_communityUsersCache == null)
            {
                var resp = await _apiClient.GetCommunityProfilesAsync();
                if (resp.HasValue && resp.Value.TryGetProperty("profiles", out var profiles) &&
                    profiles.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    _communityUsersCache = new List<CommunityUserItem>();
                    foreach (var u in profiles.EnumerateArray())
                    {
                        _communityUsersCache.Add(new CommunityUserItem
                        {
                            UserId = GetJsonInt(u, "id"),
                            Username = GetJsonString(u, "username"),
                            Level = GetJsonString(u, "xp_level"),
                            SafetyClass = GetJsonString(u, "safety_class"),
                            SafetyRating = GetJsonFloat(u, "safety_rating"),
                            TotalXp = GetJsonInt(u, "total_xp"),
                            SessionsCompleted = GetJsonInt(u, "sessions_completed")
                        });
                    }
                }
            }

            Dispatcher.Invoke(() =>
            {
                FredCommunityProfilePanel.Visibility = Visibility.Collapsed;
                BuildCommunityUserCards(_communityUsersCache, null);
            });
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[Fred] Community load error: {ex.Message}"); }
    }

    private void BuildCommunityUserCards(List<CommunityUserItem>? users, string? filter)
    {
        FredCommunityUserList.Children.Clear();
        if (users == null || users.Count == 0)
        {
            FredCommunityUserList.Children.Add(new TextBlock
            {
                Text = L.Get("ui.fred.no_drivers_found"), Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF)),
                FontSize = 11, Margin = new Thickness(0, 8, 0, 0)
            });
            return;
        }

        var filtered = string.IsNullOrEmpty(filter) ? users :
            users.Where(u => u.Username.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();

        foreach (var user in filtered)
        {
            var card = new Border
            {
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x15, 0xFF, 0xFF, 0xFF)),
                CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 8, 12, 8),
                Margin = new Thickness(0, 0, 0, 6), Cursor = System.Windows.Input.Cursors.Hand
            };
            card.Tag = user.UserId;
            card.MouseLeftButtonUp += async (s, ev) =>
            {
                if (s is Border b && b.Tag is int uid)
                    await OpenCommunityProfileAsync(uid);
            };

            var sp = new StackPanel { Orientation = Orientation.Horizontal };
            sp.Children.Add(new TextBlock
            {
                Text = "🏎️", FontSize = 20, VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 0)
            });
            var info = new StackPanel();
            info.Children.Add(new TextBlock
            {
                Text = user.Username, FontSize = 12, FontWeight = FontWeights.Bold,
                Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Colors.White)
            });
            info.Children.Add(new TextBlock
            {
                Text = L.Get("ui.fred.player_line", user.Level, user.SafetyClass, user.SafetyRating, user.TotalXp, user.SessionsCompleted),
                FontSize = 9, Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF))
            });
            sp.Children.Add(info);
            card.Child = sp;
            FredCommunityUserList.Children.Add(card);
        }
    }

    private async Task OpenCommunityProfileAsync(int userId)
    {
        try
        {
            var profileResp = await _apiClient.GetCommunityUserProfileAsync(userId);
            var sessionsResp = await _apiClient.GetCommunityUserSessionsAsync(userId);

            Dispatcher.Invoke(() =>
            {
                FredCommunityUserList.Children.Clear();
                FredCommunityProfilePanel.Children.Clear();
                FredCommunityProfilePanel.Visibility = Visibility.Visible;

                // Back button
                var backBtn = new Button
                {
                    Content = L.Get("ui.fred.back_to_drivers"), Background = System.Windows.Media.Brushes.Transparent,
                    Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x4E, 0xCD, 0xC4)),
                    BorderThickness = new Thickness(0), FontSize = 11, Cursor = System.Windows.Input.Cursors.Hand,
                    Padding = new Thickness(0, 0, 0, 8)
                };
                backBtn.Click += (s, ev) => _ = LoadFredCommunityTabAsync();
                FredCommunityProfilePanel.Children.Add(backBtn);

                // Profile header
                if (profileResp.HasValue && profileResp.Value.TryGetProperty("profile", out var profile))
                {
                    var name = GetJsonString(profile, "username");
                    FredCommunityProfilePanel.Children.Add(new TextBlock
                    {
                        Text = $"🏎️ {name}", FontSize = 16, FontWeight = FontWeights.Bold,
                        Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0xD9, 0x3D)),
                        Margin = new Thickness(0, 0, 0, 8)
                    });

                    // Stats grid
                    var statsGrid = new UniformGrid { Columns = 3, Margin = new Thickness(0, 0, 0, 12) };
                    void AddStat(string label, string value)
                    {
                        var b = new Border
                        {
                            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x15, 0xFF, 0xFF, 0xFF)),
                            CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 6, 10, 6), Margin = new Thickness(2)
                        };
                        var sp = new StackPanel();
                        sp.Children.Add(new TextBlock { Text = label, FontSize = 9, Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF)), FontWeight = FontWeights.Bold });
                        sp.Children.Add(new TextBlock { Text = value, FontSize = 14, Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x4E, 0xCD, 0xC4)), FontWeight = FontWeights.Bold });
                        b.Child = sp;
                        statsGrid.Children.Add(b);
                    }
                    AddStat(L.Get("ui.fred.stat_level"), GetJsonString(profile, "xp_level"));
                    AddStat(L.Get("ui.fred.stat_class"), GetJsonString(profile, "safety_class"));
                    AddStat("SAFETY RATING", $"{GetJsonFloat(profile, "safety_rating"):F2}");
                    AddStat(L.Get("ui.fred.stat_total_xp"), GetJsonInt(profile, "total_xp").ToString());
                    AddStat(L.Get("ui.fred.stat_sessions"), GetJsonInt(profile, "sessions_completed").ToString());
                    AddStat(L.Get("ui.fred.stat_laps"), GetJsonInt(profile, "total_laps").ToString());
                    FredCommunityProfilePanel.Children.Add(statsGrid);
                }

                // Sessions list
                FredCommunityProfilePanel.Children.Add(new TextBlock
                {
                    Text = L.Get("ui.fred.sessions_header"), FontSize = 10, FontWeight = FontWeights.Bold,
                    Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xA8, 0xDA, 0xDC)),
                    Margin = new Thickness(0, 0, 0, 6)
                });

                if (sessionsResp.HasValue && sessionsResp.Value.TryGetProperty("sessions", out var sessions) &&
                    sessions.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    foreach (var s in sessions.EnumerateArray())
                    {
                        var sid = GetJsonInt(s, "id");
                        var sessionCard = new Border
                        {
                            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x10, 0xFF, 0xFF, 0xFF)),
                            CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 6, 10, 6),
                            Margin = new Thickness(0, 0, 0, 4), Cursor = System.Windows.Input.Cursors.Hand
                        };
                        sessionCard.Tag = new int[] { userId, sid };
                        sessionCard.MouseLeftButtonUp += async (sender, ev) =>
                        {
                            if (sender is Border b && b.Tag is int[] ids)
                                await LoadCommunityReportAsync(ids[0], ids[1]);
                        };

                        var row = new StackPanel { Orientation = Orientation.Horizontal };
                        row.Children.Add(new TextBlock
                        {
                            Text = GetJsonString(s, "track_name"), FontSize = 11, FontWeight = FontWeights.SemiBold,
                            Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Colors.White),
                            Margin = new Thickness(0, 0, 8, 0)
                        });
                        row.Children.Add(new TextBlock
                        {
                            Text = L.Get("ui.fred.session_laps", GetJsonString(s, "car_name"), GetJsonInt(s, "total_laps")),
                            FontSize = 10, Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF))
                        });
                        sessionCard.Child = row;
                        FredCommunityProfilePanel.Children.Add(sessionCard);
                    }
                }
            });
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[Fred] Profile load error: {ex.Message}"); }
    }

    private async Task LoadCommunityReportAsync(int userId, int sessionId)
    {
        try
        {
            var reportResp = await _apiClient.GetCommunitySessionReportAsync(userId, sessionId);
            if (!reportResp.HasValue) return;

            var report = reportResp.Value;
            Dispatcher.Invoke(() =>
            {
                FredCommunityProfilePanel.Children.Clear();

                // Back button
                var backBtn = new Button
                {
                    Content = L.Get("ui.fred.back_to_profile"), Background = System.Windows.Media.Brushes.Transparent,
                    Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x4E, 0xCD, 0xC4)),
                    BorderThickness = new Thickness(0), FontSize = 11, Cursor = System.Windows.Input.Cursors.Hand,
                    Padding = new Thickness(0, 0, 0, 8)
                };
                backBtn.Click += async (s, ev) => await OpenCommunityProfileAsync(userId);
                FredCommunityProfilePanel.Children.Add(backBtn);

                // Session info
                if (report.TryGetProperty("session", out var sess))
                {
                    FredCommunityProfilePanel.Children.Add(new TextBlock
                    {
                        Text = $"🎙 {GetJsonString(sess, "track_name")} — {GetJsonString(sess, "car_name")}",
                        FontSize = 14, FontWeight = FontWeights.Bold,
                        Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0xD9, 0x3D)),
                        Margin = new Thickness(0, 0, 0, 8)
                    });
                }

                // Commentary
                var adviceText = GetJsonString(report, "advice");
                if (!string.IsNullOrEmpty(adviceText) && adviceText != "—")
                {
                    var commentaryBorder = new Border
                    {
                        Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x10, 0xFF, 0xFF, 0xFF)),
                        CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 8, 12, 8),
                        Margin = new Thickness(0, 8, 0, 0)
                    };
                    var dialoguePanel = new StackPanel();
                    var paragraphs = adviceText.Split(new[] { "\n\n" }, StringSplitOptions.RemoveEmptyEntries);
                    foreach (var para in paragraphs)
                    {
                        var trimmed = para.Trim();
                        if (string.IsNullOrEmpty(trimmed)) continue;
                        bool isEd = trimmed.StartsWith("Ed:", StringComparison.OrdinalIgnoreCase);
                        var borderColor = isEd
                            ? System.Windows.Media.Color.FromRgb(0x5B, 0xC0, 0xEB)
                            : System.Windows.Media.Color.FromRgb(0xFF, 0xD9, 0x3D);
                        var block = new Border
                        {
                            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x0F, borderColor.R, borderColor.G, borderColor.B)),
                            BorderBrush = new System.Windows.Media.SolidColorBrush(borderColor),
                            BorderThickness = new Thickness(3, 0, 0, 0),
                            CornerRadius = new CornerRadius(0, 6, 6, 0),
                            Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(0, 0, 0, 6)
                        };
                        block.Child = new TextBlock { Text = trimmed, FontSize = 11, Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xDD, 0xDD, 0xDD)), TextWrapping = TextWrapping.Wrap };
                        dialoguePanel.Children.Add(block);
                    }
                    commentaryBorder.Child = dialoguePanel;
                    FredCommunityProfilePanel.Children.Add(commentaryBorder);
                }
            });
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[Fred] Community report error: {ex.Message}"); }
    }

    private void FredCommunitySearch_Changed(object sender, TextChangedEventArgs e)
    {
        if (_communityUsersCache == null) return;
        var filter = FredCommunitySearch.Text?.Trim();
        BuildCommunityUserCards(_communityUsersCache, filter);
        FredCommunityProfilePanel.Visibility = Visibility.Collapsed;
    }

    // ===== Fred Real Races Sub-Tab =====
    private static readonly Dictionary<string, (string Label, string Emoji, int From, int To)> RaceSeries = new()
    {
        ["f1"]        = ("Formula 1",  "\uD83C\uDFCE\uFE0F", 2005, 2026),
        ["motogp"]    = ("MotoGP",     "\uD83C\uDFCD\uFE0F", 2024, 2026),
        ["formula_e"] = ("Formula E",  "\u26A1",              2024, 2026),
        ["indycar"]   = ("IndyCar",    "\uD83C\uDDFA\uD83C\uDDF8", 2024, 2026),
        ["wec"]       = ("WEC",        "\uD83C\uDFC1",        2024, 2026),
        ["nascar"]    = ("NASCAR",     "\uD83E\uDD85",        2024, 2026),
    };
    private string _selectedRaceSeries = "f1";
    private int _selectedRaceSeason = 2026;

    private void InitFredRaceSeriesCombo()
    {
        if (_fredRaceSeriesInitialized) return;
        _fredRaceSeriesInitialized = true;

        FredRaceSeriesCombo.Items.Clear();
        foreach (var kv in RaceSeries)
        {
            FredRaceSeriesCombo.Items.Add(new ComboBoxItem
            {
                Content = $"{kv.Value.Emoji} {kv.Value.Label}",
                Tag = kv.Key
            });
        }
        FredRaceSeriesCombo.SelectedIndex = 0;

        UpdateSeasonCombo();
    }

    private void UpdateSeasonCombo()
    {
        if (!RaceSeries.TryGetValue(_selectedRaceSeries, out var info)) return;
        FredRaceSeasonCombo.Items.Clear();
        for (int y = info.To; y >= info.From; y--)
            FredRaceSeasonCombo.Items.Add(new ComboBoxItem { Content = y.ToString(), Tag = y });
        FredRaceSeasonCombo.SelectedIndex = 0;
    }

    private void FredRaceSeries_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (FredRaceSeriesCombo == null || FredRaceSeriesCombo.SelectedItem == null) return;
        if (FredRaceSeriesCombo.SelectedItem is ComboBoxItem item && item.Tag is string series)
        {
            _selectedRaceSeries = series;
            UpdateSeasonCombo();
            _ = LoadFredRealRacesTabAsync();
        }
    }

    private void FredRaceSeason_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (FredRaceSeasonCombo == null || FredRaceSeasonCombo.SelectedItem == null) return;
        if (FredRaceSeasonCombo.SelectedItem is ComboBoxItem item && item.Tag is int season)
        {
            _selectedRaceSeason = season;
            _ = LoadFredRealRacesTabAsync();
        }
    }

    private async Task LoadFredRealRacesTabAsync()
    {
        InitFredRaceSeriesCombo();

        try
        {
            var cacheKey = $"{_selectedRaceSeries}_{_selectedRaceSeason}";
            System.Text.Json.JsonElement? races = _realRacesCache.ContainsKey(cacheKey)
                ? _realRacesCache[cacheKey] : null;

            if (races == null)
            {
                var resp = await _apiClient.GetRealRacesAsync(_selectedRaceSeries, _selectedRaceSeason);
                if (resp.HasValue && resp.Value.TryGetProperty("races", out var racesArr))
                {
                    races = racesArr;
                    _realRacesCache[cacheKey] = racesArr;
                }
            }

            Dispatcher.Invoke(() =>
            {
                FredRaceDetailPanel.Visibility = Visibility.Collapsed;
                FredRaceDetailPanel.Children.Clear();
                BuildRaceListItems(races);
            });
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[Fred] Real races load error: {ex.Message}"); }
    }

    private void BuildRaceListItems(System.Text.Json.JsonElement? races)
    {
        FredRacesList.Children.Clear();
        if (!races.HasValue || races.Value.ValueKind != System.Text.Json.JsonValueKind.Array)
        {
            FredRacesList.Children.Add(new TextBlock
            {
                Text = L.Get("ui.races.no_races"), FontSize = 11,
                Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF)),
                Margin = new Thickness(0, 8, 0, 0)
            });
            return;
        }

        foreach (var race in races.Value.EnumerateArray())
        {
            var raceId = GetJsonString(race, "race_id");
            var raceName = GetJsonString(race, "race_name");
            var circuit = GetJsonString(race, "circuit_name");
            var date = GetJsonString(race, "date");
            var winner = GetJsonString(race, "winner");
            var status = GetJsonString(race, "status");
            bool isUpcoming = status == "upcoming";

            var borderColor = isUpcoming
                ? System.Windows.Media.Color.FromRgb(0x4E, 0xCD, 0xC4)
                : System.Windows.Media.Color.FromArgb(0x00, 0, 0, 0);

            var card = new Border
            {
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x10, 0xFF, 0xFF, 0xFF)),
                CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 8, 12, 8),
                Margin = new Thickness(0, 0, 0, 4), Cursor = System.Windows.Input.Cursors.Hand,
                BorderThickness = isUpcoming ? new Thickness(2, 0, 0, 0) : new Thickness(0),
                BorderBrush = isUpcoming ? new System.Windows.Media.SolidColorBrush(borderColor) : null
            };
            card.Tag = raceId;
            card.MouseLeftButtonUp += async (s, ev) =>
            {
                if (s is Border b && b.Tag is string rid)
                    await OpenRealRaceReportAsync(rid);
            };

            var sp = new StackPanel();
            var headerRow = new StackPanel { Orientation = Orientation.Horizontal };
            headerRow.Children.Add(new TextBlock
            {
                Text = raceName, FontSize = 12, FontWeight = FontWeights.SemiBold,
                Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Colors.White)
            });
            if (!string.IsNullOrEmpty(winner) && winner != "—")
            {
                headerRow.Children.Add(new TextBlock
                {
                    Text = $"  🏆 {winner}", FontSize = 10,
                    Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0xD9, 0x3D)),
                    VerticalAlignment = VerticalAlignment.Center
                });
            }
            sp.Children.Add(headerRow);
            sp.Children.Add(new TextBlock
            {
                Text = $"{circuit} — {date}", FontSize = 9,
                Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF))
            });
            card.Child = sp;
            FredRacesList.Children.Add(card);
        }
    }

    private async Task OpenRealRaceReportAsync(string raceId)
    {
        try
        {
            var reportResp = await _apiClient.GetRealRaceReportAsync(raceId, L.Lang);
            if (!reportResp.HasValue) return;

            // The server answers { success, report: { ... } }: read inside "report" (the name, results and Fred & Ed's text
            // were read at the top level and stayed empty, 28 September).
            var report = reportResp.Value.TryGetProperty("report", out var inner) && inner.ValueKind == System.Text.Json.JsonValueKind.Object
                ? inner : reportResp.Value;
            Dispatcher.Invoke(() =>
            {
                FredRacesList.Children.Clear();
                FredRaceDetailPanel.Children.Clear();
                FredRaceDetailPanel.Visibility = Visibility.Visible;

                // Back button
                var backBtn = new Button
                {
                    Content = L.Get("ui.races.back_to_races"), Background = System.Windows.Media.Brushes.Transparent,
                    Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x4E, 0xCD, 0xC4)),
                    BorderThickness = new Thickness(0), FontSize = 11, Cursor = System.Windows.Input.Cursors.Hand,
                    Padding = new Thickness(0, 0, 0, 8)
                };
                backBtn.Click += (s, ev) => _ = LoadFredRealRacesTabAsync();
                FredRaceDetailPanel.Children.Add(backBtn);

                var raceName = GetJsonString(report, "race_name");
                var circuitName = GetJsonString(report, "circuit_name");
                var status = GetJsonString(report, "status");
                bool isUpcoming = status == "upcoming";

                // Header
                FredRaceDetailPanel.Children.Add(new TextBlock
                {
                    Text = $"{(isUpcoming ? "📅" : "🏁")} {raceName}",
                    FontSize = 16, FontWeight = FontWeights.Bold,
                    Foreground = new System.Windows.Media.SolidColorBrush(isUpcoming
                        ? System.Windows.Media.Color.FromRgb(0x4E, 0xCD, 0xC4)
                        : System.Windows.Media.Color.FromRgb(0xFF, 0xD9, 0x3D)),
                    Margin = new Thickness(0, 0, 0, 4)
                });
                FredRaceDetailPanel.Children.Add(new TextBlock
                {
                    Text = circuitName, FontSize = 11,
                    Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF)),
                    Margin = new Thickness(0, 0, 0, 12)
                });

                // Results table (for completed races)
                if (!isUpcoming && report.TryGetProperty("results", out var results) &&
                    results.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    FredRaceDetailPanel.Children.Add(new TextBlock
                    {
                        Text = L.Get("ui.races.results_header"), FontSize = 10, FontWeight = FontWeights.Bold,
                        Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xA8, 0xDA, 0xDC)),
                        Margin = new Thickness(0, 0, 0, 6)
                    });

                    // Table header
                    var headerGrid = new Grid { Margin = new Thickness(0, 0, 0, 4) };
                    headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(35) });
                    headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
                    headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
                    headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(80) });
                    var headerLabels = new[] { L.Get("ui.races.col_pos"), L.Get("ui.races.col_driver"), L.Get("ui.races.col_team"), L.Get("ui.races.col_points") };
                    for (int i = 0; i < headerLabels.Length; i++)
                    {
                        var lbl = new TextBlock { Text = headerLabels[i], FontSize = 9, FontWeight = FontWeights.Bold, Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x60, 0xFF, 0xFF, 0xFF)) };
                        Grid.SetColumn(lbl, i);
                        headerGrid.Children.Add(lbl);
                    }
                    FredRaceDetailPanel.Children.Add(headerGrid);

                    foreach (var r in results.EnumerateArray())
                    {
                        var pos = GetJsonInt(r, "position");
                        var driver = GetJsonString(r, "driver");
                        var constructor = GetJsonString(r, "constructor");
                        var points = GetJsonInt(r, "points");
                        bool isFirst = pos == 1;

                        var rowGrid = new Grid { Margin = new Thickness(0, 1, 0, 1) };
                        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(35) });
                        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
                        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
                        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(80) });

                        var fg = isFirst
                            ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0xD9, 0x3D))
                            : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Colors.White);
                        var fw = isFirst ? FontWeights.Bold : FontWeights.Normal;

                        var posText = new TextBlock { Text = pos.ToString(), FontSize = 10, Foreground = fg, FontWeight = fw };
                        Grid.SetColumn(posText, 0);
                        rowGrid.Children.Add(posText);

                        var driverText = new TextBlock { Text = driver, FontSize = 10, Foreground = fg, FontWeight = fw };
                        Grid.SetColumn(driverText, 1);
                        rowGrid.Children.Add(driverText);

                        var teamText = new TextBlock { Text = constructor, FontSize = 10, Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF)) };
                        Grid.SetColumn(teamText, 2);
                        rowGrid.Children.Add(teamText);

                        var pointsText = new TextBlock { Text = points > 0 ? points.ToString() : "", FontSize = 10, Foreground = fg };
                        Grid.SetColumn(pointsText, 3);
                        rowGrid.Children.Add(pointsText);

                        FredRaceDetailPanel.Children.Add(rowGrid);
                    }
                }

                // Fred & Ed commentary
                var commentary = GetJsonString(report, "fred_commentary");
                if (!string.IsNullOrEmpty(commentary) && commentary != "—")
                {
                    FredRaceDetailPanel.Children.Add(new TextBlock
                    {
                        Text = isUpcoming ? L.Get("ui.races.preview_header") : L.Get("ui.races.commentary_header"),
                        FontSize = 10, FontWeight = FontWeights.Bold,
                        Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0xD9, 0x3D)),
                        Margin = new Thickness(0, 12, 0, 6)
                    });

                    var paragraphs = commentary.Split(new[] { "\n\n" }, StringSplitOptions.RemoveEmptyEntries);
                    foreach (var para in paragraphs)
                    {
                        var trimmed = para.Trim();
                        if (string.IsNullOrEmpty(trimmed)) continue;
                        bool isEd = trimmed.StartsWith("Ed:", StringComparison.OrdinalIgnoreCase);
                        var borderColor = isEd
                            ? System.Windows.Media.Color.FromRgb(0x5B, 0xC0, 0xEB)
                            : System.Windows.Media.Color.FromRgb(0xFF, 0xD9, 0x3D);
                        var block = new Border
                        {
                            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x0F, borderColor.R, borderColor.G, borderColor.B)),
                            BorderBrush = new System.Windows.Media.SolidColorBrush(borderColor),
                            BorderThickness = new Thickness(3, 0, 0, 0),
                            CornerRadius = new CornerRadius(0, 6, 6, 0),
                            Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(0, 0, 0, 6)
                        };
                        block.Child = new TextBlock { Text = trimmed, FontSize = 11, Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xDD, 0xDD, 0xDD)), TextWrapping = TextWrapping.Wrap };
                        FredRaceDetailPanel.Children.Add(block);
                    }
                }

                // Disclaimer
                FredRaceDetailPanel.Children.Add(new TextBlock
                {
                    Text = L.Get("ui.races.ai_disclaimer"),
                    FontSize = 9, FontStyle = FontStyles.Italic,
                    Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x60, 0xFF, 0xFF, 0xFF)),
                    Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap
                });
            });
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[Fred] Race report error: {ex.Message}"); }
    }

    /// <summary>
    /// The headline of Jack's tab (Docs/research/driving-coaching.md §10.3): how the same the brake points were, how close the
    /// laps were and how much minimum speed was left, from the session's samples on this PC. Underneath it the principle behind
    /// the weakest of the three, with the moment in the video where a coach explains it (§10.4). A session driven on another
    /// PC has no samples here: then only the lap spread.
    /// </summary>
    private async Task LoadJackControlAsync(int sessionId, bool serverId)
    {
        try
        {
            int? local = serverId ? _localStore.LocalSessionIdForServer(sessionId) : sessionId;
            var laps = local is int lid
                ? _localStore.GetLapTimesForSession(lid).Where(l => l.Valid && l.LapTime > 0).Select(l => l.LapTime).ToList()
                : new List<float>();
            var (score, runs, map) = await Task.Run(() =>
            {
                if (local is not int id || _localStore.GetSessionTrackInfo(id) is not { Length: > 0 } info
                    || _localStore.LoadCoachTrackMap(info.Game, info.Track, info.Variation) is not { } m)
                    return (new PitCrewSharp.Core.Coaching.ControlScore(float.NaN, PitCrewSharp.Core.Coaching.SkillLadder.LapSpread(laps), float.NaN, 0),
                        (List<PitCrewSharp.Core.Coaching.CornerRun>?)null,
                        (PitCrewSharp.Core.Coaching.TrackCornerMap?)null);
                var samples = _localStore.ReadCoachSamples(id);
                if (samples.Count == 0)
                    return (new PitCrewSharp.Core.Coaching.ControlScore(float.NaN, PitCrewSharp.Core.Coaching.SkillLadder.LapSpread(laps), float.NaN, 0),
                        (List<PitCrewSharp.Core.Coaching.CornerRun>?)null,
                        (PitCrewSharp.Core.Coaching.TrackCornerMap?)m);
                var r = PitCrewSharp.Core.Coaching.CoachReplay.MeasureAll(PitCrewSharp.Core.Coaching.CoachReplay.Replay(samples, info.Length), m, $"dashboard:{id}");
                return (PitCrewSharp.Core.Coaching.SkillLadder.Score(r, m, laps), r, (PitCrewSharp.Core.Coaching.TrackCornerMap?)m);
            });
            // Older sessions get Jack's corner work on the website when they are looked at here
            if (serverId && local is int lidUp) _ = UploadCornerCoachAsync(lidUp, sessionId);
            if (_dashboardSelectedSessionId != sessionId) return;
            LogAction("DashControl", $"{sessionId} local {local?.ToString() ?? "-"}: brake {score.BrakePointSpread:F1} m over "
                + $"{score.Corners} corners, laps {score.LapSpread:F3} s, min speed {score.MinSpeedDelta:F1} km/h");

            bool known = !float.IsNaN(score.BrakePointSpread) || !float.IsNaN(score.LapSpread) || !float.IsNaN(score.MinSpeedDelta);
            DashJackBrakeSpread.Text = float.IsNaN(score.BrakePointSpread) ? "—" : $"{score.BrakePointSpread:F1} m";
            if (!float.IsNaN(score.LapSpread)) DashJackConsistency.Text = $"{score.LapSpread:F3}s";
            DashJackMinSpeed.Text = float.IsNaN(score.MinSpeedDelta) ? "—" : $"{score.MinSpeedDelta:F1} km/h";

            var goodFg = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x4E, 0xCD, 0xC4));
            var warnFg = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0xD9, 0x3D));
            var badFg = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE6, 0x39, 0x46));
            var neutralFg = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Colors.White);
            var goodBorder = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x55, 0x4E, 0xCD, 0xC4));
            var warnBorder = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x55, 0xFF, 0xD9, 0x3D));
            var badBorder = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x70, 0xE6, 0x39, 0x46));
            var neutralBorder = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF));

            if (float.IsNaN(score.BrakePointSpread))
            {
                DashJackBrakeSpread.Foreground = neutralFg;
                DashJackBrakeSpreadBorder.BorderBrush = neutralBorder;
            }
            else if (score.BrakePointSpread < 3.5f)
            {
                DashJackBrakeSpread.Foreground = goodFg;
                DashJackBrakeSpreadBorder.BorderBrush = goodBorder;
            }
            else if (score.BrakePointSpread < 5.0f)
            {
                DashJackBrakeSpread.Foreground = warnFg;
                DashJackBrakeSpreadBorder.BorderBrush = warnBorder;
            }
            else
            {
                DashJackBrakeSpread.Foreground = badFg;
                DashJackBrakeSpreadBorder.BorderBrush = badBorder;
            }

            if (float.IsNaN(score.LapSpread))
            {
                DashJackConsistency.Foreground = neutralFg;
                DashJackConsistencyBorder.BorderBrush = neutralBorder;
            }
            else if (score.LapSpread < 0.5f)
            {
                DashJackConsistency.Foreground = goodFg;
                DashJackConsistencyBorder.BorderBrush = goodBorder;
            }
            else if (score.LapSpread <= 1.0f)
            {
                DashJackConsistency.Foreground = warnFg;
                DashJackConsistencyBorder.BorderBrush = warnBorder;
            }
            else
            {
                DashJackConsistency.Foreground = badFg;
                DashJackConsistencyBorder.BorderBrush = badBorder;
            }

            if (float.IsNaN(score.MinSpeedDelta))
            {
                DashJackMinSpeed.Foreground = neutralFg;
                DashJackMinSpeedBorder.BorderBrush = neutralBorder;
            }
            else if (score.MinSpeedDelta < 1.5f)
            {
                DashJackMinSpeed.Foreground = goodFg;
                DashJackMinSpeedBorder.BorderBrush = goodBorder;
            }
            else if (score.MinSpeedDelta < 2.0f)
            {
                DashJackMinSpeed.Foreground = warnFg;
                DashJackMinSpeedBorder.BorderBrush = warnBorder;
            }
            else
            {
                DashJackMinSpeed.Foreground = badFg;
                DashJackMinSpeedBorder.BorderBrush = badBorder;
            }

            // Populate local Braking Zones & Corner Analysis when server analysis hasn't filled them (offline/local sessions)
            if (runs is { Count: > 0 } && map != null)
            {
                var validByTurn = runs.Where(r => r.Valid).GroupBy(r => r.TurnNumber).OrderBy(g => g.Key).ToList();
                if (!serverId || DashJackBrakingPanel.Visibility != Visibility.Visible)
                {
                    var localBz = new List<BrakingZoneItem>();
                    foreach (var grp in validByTurn.Where(g => g.Count(r => r.Braked) >= 2).Take(6))
                    {
                        var braked = grp.Where(r => r.Braked).ToList();
                        float entryKph = braked.Average(r => r.EntrySpeed * 3.6f);
                        float minKph = braked.Average(r => r.MinSpeedKph);
                        float bpPct = braked.Average(r => r.PeakBrake) * 100f;
                        var turnDef = map.TurnByNumber(grp.Key);
                        string label = !string.IsNullOrEmpty(turnDef?.Name)
                            ? $"T{grp.Key} {turnDef!.Name}"
                            : L.Get("ui.jack.corner", grp.Key);
                        localBz.Add(new BrakingZoneItem
                        {
                            Position = label,
                            EntrySpeed = $"{entryKph:F0} km/h",
                            MinSpeed = $"{minKph:F0} km/h",
                            BrakePressure = $"{bpPct:F0}%",
                            BrakeBarWidth = Math.Clamp(bpPct * 1.2, 6, 120)
                        });
                    }
                    if (localBz.Count > 0)
                    {
                        DashJackBrakingZones.ItemsSource = localBz;
                        DashJackBrakingPanel.Visibility = Visibility.Visible;
                    }
                }

                if (!serverId || DashJackCornerPanel.Visibility != Visibility.Visible)
                {
                    var cornerRows = new List<(int turnNum, float loss, float entryKph, float apexKph, float exitKph, float trailPct, string name)>();
                    foreach (var grp in validByTurn.Where(g => g.Count() >= 2))
                    {
                        var byTime = grp.OrderBy(r => r.TechTime).ToList();
                        var best = byTime[0];
                        var median = byTime[byTime.Count / 2];
                        float loss = MathF.Max(0f, median.TechTime - best.TechTime + median.StraightLoss(best));
                        float entryKph = grp.Average(r => r.EntrySpeed * 3.6f);
                        float apexKph = grp.Average(r => r.MinSpeedKph);
                        float exitKph = grp.Average(r => r.ExitSpeed * 3.6f);
                        var td = map.TurnByNumber(grp.Key);
                        float trailPct = grp.Count(r => r.Braked && r.BrakeRelease.HasValue && td != null && map.Delta(td.Start, r.BrakeRelease.Value) > 3f) * 100f / grp.Count();
                        string name = td?.Name ?? "";
                        cornerRows.Add((grp.Key, loss, entryKph, apexKph, exitKph, trailPct, name));
                    }
                    cornerRows.Sort((a, b) => b.loss.CompareTo(a.loss));
                    float maxLoss = cornerRows.Count > 0 ? Math.Max(0.15f, cornerRows.Max(x => x.loss)) : 0.5f;
                    var localCorners = new List<CornerAnalysisItem>();
                    foreach (var row in cornerRows.Take(5))
                    {
                        localCorners.Add(new CornerAnalysisItem
                        {
                            CornerNumber = row.turnNum,
                            Header = L.Get("ui.jack.corner", row.turnNum) + (!string.IsNullOrEmpty(row.name) ? $" ({row.name})" : ""),
                            DeltaText = $"+{row.loss:F3}s",
                            DeltaColor = row.loss > 0.05f ? badFg : goodFg,
                            LossBarWidth = Math.Clamp((row.loss / maxLoss) * 110, 8, 110),
                            EntrySpeed = $"{row.entryKph:F0} km/h",
                            ApexSpeed = $"{row.apexKph:F0} km/h",
                            ExitSpeed = $"{row.exitKph:F0} km/h",
                            TrailBrake = $"{row.trailPct:F0}%",
                            EntryBarWidth = Math.Clamp((row.entryKph / 260.0) * 90, 6, 90),
                            ApexBarWidth = Math.Clamp((row.apexKph / 260.0) * 90, 6, 90),
                            ExitBarWidth = Math.Clamp((row.exitKph / 260.0) * 90, 6, 90),
                            TrailBrakeBarWidth = Math.Clamp((row.trailPct / 100.0) * 90, 4, 90),
                            SuggestionVisibility = Visibility.Collapsed,
                            ScreenshotsVisibility = Visibility.Collapsed
                        });
                    }
                    if (localCorners.Count > 0)
                    {
                        DashJackCornerList.ItemsSource = localCorners;
                        DashJackCornerPanel.Visibility = Visibility.Visible;
                    }
                }
            }

            if (!known)
            {
                DashJackWhyPanel.Visibility = Visibility.Collapsed;
                return;
            }
            var rung = PitCrewSharp.Core.Coaching.SkillLadder.WeakestRung(score);
            var why = PitCrewSharp.Core.Coaching.SkillLadder.Principle(rung);
            DashJackWhyTitle.Text = L.Get("ui.jack.why_title", L.Get(PitCrewSharp.Core.Coaching.SkillLadder.NameKey(rung)));
            DashJackWhyText.Text = L.Get(why.TextKey);
            DashJackWhyPanel.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Dashboard] Control score: {ex.Message}");
        }
    }

    /// <summary>
    /// A session the server has nothing on (not logged in): the lap figures from the local database, and the coach's report
    /// on it from the local telemetry (OfflineCoachingService; in his own words when an AI provider is set). It said "log
    /// in for advice" until 17 October 2026.
    /// </summary>
    private async Task LoadLocalCoachDataAsync(int tabIndex, int sessionId, int? selectedId = null)
    {
        var lapTimes = _localStore.GetLapTimesForSession(sessionId);
        if (!lapTimes.Any())
        {
            Dispatcher.Invoke(() =>
            {
                if (tabIndex == 1) DashJackAdvice.Text = L.Get("ui.local.no_data");
                if (tabIndex == 2) DashCarloAdvice.Text = L.Get("ui.local.no_data");
                if (tabIndex == 3) DashFredAdvice.Text = L.Get("ui.local.no_data");
            });
            return;
        }

        var validLaps = lapTimes.Where(l => l.LapTime > 0 && l.Valid).ToList();
        if (tabIndex == 1 && validLaps.Any())
        {
            Dispatcher.Invoke(() =>
            {
                DashJackBestLap.Text = FormatLapTime(validLaps.Min(l => l.LapTime));
                DashJackAvgLap.Text = FormatLapTime((float)validLaps.Average(l => l.LapTime));
                DashJackLaps.Text = lapTimes.Count.ToString();
                var stdDev = Math.Sqrt(validLaps.Average(l => Math.Pow(l.LapTime - validLaps.Average(x => x.LapTime), 2)));
                DashJackConsistency.Text = $"{stdDev:F3}s";
            });
        }
        else if (tabIndex == 3)
        {
            var session = _localStore.GetAllSessions().FirstOrDefault(s => s.Id == sessionId);
            if (session != null)
            {
                Dispatcher.Invoke(() =>
                {
                    DashFredCircuit.Text = session.Track;
                    DashFredCar.Text = session.Car;
                    DashFredLaps.Text = lapTimes.Count.ToString();
                    if (validLaps.Any())
                        DashFredBestLap.Text = FormatLapTime(validLaps.Min(l => l.LapTime));
                });
            }
        }

        // The coach's report (Fred's tab: Fred and Ed), and Carlo's setup advice on his tab
        string? persona = tabIndex switch { 1 => "Jack", 2 => "Carlo", 3 => "Fred", _ => null };
        if (persona == null) return;
        TextBlock box = tabIndex switch { 1 => DashJackAdvice, 2 => DashCarloAdvice, _ => DashFredAdvice };
        Dispatcher.Invoke(() => box.Text = L.Get("ui.local.report_making"));
        var report = await OfflineCoaching.ReportAsync(sessionId, persona);
        if (_dashboardSelectedSessionId != (selectedId ?? sessionId)) return;          // another session was chosen meanwhile
        Dispatcher.Invoke(() => box.Text = report.Source.StartsWith("local")
            ? report.Text + "\n\n" + OfflineCoaching.AnalysisMode
            : report.Text);
        if (tabIndex == 2 && await OfflineCoaching.SetupAdviceAsync(sessionId) is { Categories.Count: > 0 } advice
            && _dashboardSelectedSessionId == (selectedId ?? sessionId))
            Dispatcher.Invoke(() => ShowLocalSetupAdvice(advice));
    }

    // Dashboard helper: format lap time as M:SS.SSS
    private static string FormatLapTime(float seconds)
    {
        if (seconds <= 0 || seconds > 600) return "—";
        var ts = TimeSpan.FromSeconds(seconds);
        return ts.Minutes > 0
            ? $"{ts.Minutes}:{ts.Seconds:D2}.{ts.Milliseconds:D3}"
            : $"{ts.Seconds}.{ts.Milliseconds:D3}";
    }

    /// <summary>
    /// Laadt voor Jacks bochtcoach wat hij van deze baan weet: de bewaarde
    /// bochtkaart, en je sessies met deze auto om je beste doorkomst per bocht
    /// te kennen. Op de achtergrond; je rijdt intussen al.
    ///
    /// Is er nog geen kaart, dan wordt hij gebouwd uit je snelste schone ronde
    /// van eerder (met elke auto: de bochten liggen overal op dezelfde plek).
    /// Heb je hier nog nooit gereden, dan bouwt de coach hem zelf na je eerste
    /// ronde.
    /// </summary>
    private async Task LoadCornerCoachDataAsync(string game, string track, string variation, string car,
        float trackLength, int sessionId, bool wet)
    {
        if (!_localStore.IsInitialized || trackLength < 500 || string.IsNullOrEmpty(track)) return;
        // The model server (Ollama on Megatron) loads its model now, so the first calm-moment line of the session is not two
        // minutes late (MODELSERVER-MEGATRON.md). Fire and forget: the server may be off, then the rules talk alone.
        if (_aiChatService.CalmLines && _aiChatService.Provider == AiModelCatalog.Ollama)
            _ = _aiChatService.WarmUpOllamaAsync();
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var (map, runs, built, historyLaps) = await Task.Run(() =>
            {
                var loaded = _localStore.LoadCoachTrackMap(game, track, variation);
                var sameCar = _localStore.GetCoachHistorySessions(game, track, variation, car, sessionId, 8, wet);
                var traces = sameCar
                    .Select(id => (Id: id, Trace: PitCrewSharp.Core.Coaching.CoachReplay.Replay(_localStore.ReadCoachSamples(id), trackLength)))
                    .ToList();

                bool builtNow = false;
                if (loaded == null)
                {
                    var sources = traces.Select(x => x.Trace).ToList();
                    if (sources.Count == 0)
                        foreach (var id in _localStore.GetCoachHistorySessions(game, track, variation, null, sessionId, 3))
                            sources.Add(PitCrewSharp.Core.Coaching.CoachReplay.Replay(_localStore.ReadCoachSamples(id), trackLength));
                    var fastest = sources
                        .Select(PitCrewSharp.Core.Coaching.CoachReplay.FastestCleanLap)
                        .Where(x => x != null)
                        .OrderBy(x => x!.Value.LapTime)
                        .FirstOrDefault();
                    if (fastest != null)
                    {
                        loaded = PitCrewSharp.Core.Coaching.TrackCornerMap.Build(fastest.Value.Window, trackLength);
                        builtNow = loaded != null;
                    }
                }

                var history = new List<PitCrewSharp.Core.Coaching.CornerRun>();
                if (loaded != null)
                    foreach (var (id, trace) in traces)
                        history.AddRange(PitCrewSharp.Core.Coaching.CoachReplay.TopPerTurn(
                            PitCrewSharp.Core.Coaching.CoachReplay.MeasureAll(trace, loaded, $"history:{id}")));
                // The same sessions lap by lap, for the driver's own best corners as one lap (CombinedLap)
                var laps = traces.SelectMany(x => PitCrewSharp.Core.Coaching.CoachReplay.GridLaps(x.Trace, $"history:{x.Id}")).ToList();
                return (loaded, history, builtNow, laps);
            });

            bool namesFinal = false;
            // Real corner names (La Source, Eau Rouge...): from the built-in list first, so they also work offline; the server
            // only fills in corners that are still without a name.
            if (map != null)
            {
                // Names are found again every time: a saved map keeps the names it was built with, also wrong ones from
                // before the length check (Speedland, 9 October).
                map.ClearNames();
                var (catalog, exact) = PitCrewSharp.Core.Coaching.CornerNameCatalog.For(game, track, variation);
                int named = map.ApplyNames(catalog, exact);
                namesFinal = exact;
                LogAction("CornerNames", $"{track}: {named} of {map.Turns.Count} corners named from the built-in list");
            }
            // The server's list is fitted by offset, the way that put Pouhon on La Source (LMU Spa): not on a hand-placed list
            if (map != null && _apiClient.IsLoggedIn && !namesFinal)
                await ApplyServerCornerNamesAsync(map, game, track, variation);

            System.Diagnostics.Debug.WriteLine(
                $"[CornerCoach] {track}: kaart {(map == null ? "nog geen" : $"{map.Turns.Count} bochten{(built ? " (nieuw)" : "")}")}, " +
                $"{runs.Count} doorkomsten uit eerdere sessies, {sw.ElapsedMilliseconds} ms");

            // Spaced review and Carlo's plateau (Docs/research/driving-coaching.md §10.5-10.6): the corner from last time, and
            // the best laps of the last practice sessions with this car here.
            var (lastFocus, practiceBests, memories, otherGames) = await Task.Run(() => (
                _localStore.GetCoachFocusTurn(game, track, variation, car, sessionId),
                _localStore.GetRecentPracticeBests(game, track, variation, car, sessionId, 3, wet),
                _localStore.GetSessionMemories(game, track, variation, sessionId),
                _localStore.GetOtherGameMemories(game, track, variation, trackLength, sessionId)));

            Dispatcher.Invoke(() =>
            {
                if (_currentSessionId != sessionId) return; // intussen een andere sessie
                if (map != null && built) _localStore.SaveCoachTrackMap(game, track, variation, map);
                _coachingEngine.ApplyCornerData(map, runs);
                _coachingEngine.AddCornerHistoryLaps(historyLaps);
                _coachingEngine.SetPracticeContext(lastFocus, practiceBests);
                // The coaches' memory of the earlier sessions here (after the focus: Jack's memory line names it)
                var recall = new PitCrewSharp.Core.Coaching.SessionRecall(memories, car, wet) { OtherGames = otherGames };
                _coachingEngine.SetSessionRecall(recall);
                LogAction("CoachContext", $"{(wet ? "wet" : "dry")}: {runs.Count} corner runs from earlier sessions, last focus {(lastFocus is int lf ? "T" + lf : "-")}, practice bests [{string.Join(", ", practiceBests.Select(b => b.ToString("F3")))}]");
                LogAction("CoachMemory", $"{memories.Count} earlier sessions here, {recall.BestsSameCar.Count} with this car (best {recall.BestSameCar:F3}), " +
                    $"last race {(recall.LastRace is { } lr ? "P" + lr.FinishRank : "-")}, " +
                    $"{otherGames.Count} on this circuit in other games ({string.Join(", ", otherGames.Select(o => o.Game).Distinct())})");
            });
            // The reference lap needs no login; the server's fastest lap does (inside)
            await LoadCornerRivalAsync(game, track, variation, car, trackLength, sessionId, wet);
            if (_apiClient.IsLoggedIn) await LoadTrackRecordsAsync(track, variation, car, sessionId);
            if (_apiClient.IsLoggedIn) await LoadCommunityInsightsAsync(game, track, variation, trackLength, sessionId);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[CornerCoach] laden mislukt: {ex.Message}");
        }
    }

    /// <summary>The server's list of every track name, game and layout driven (for the circuit's names in the other games).</summary>
    private List<(string Game, string Track, string Variation)>? _allTrackNames;

    /// <summary>
    /// What the other PitCrew drivers find hard on this circuit (CommunityInsights): asked for this track's names in every
    /// game on the same circuit, merged, and given to Jack.
    /// </summary>
    private async Task LoadCommunityInsightsAsync(string game, string track, string variation, float trackLength, int sessionId)
    {
        try
        {
            if (_allTrackNames == null && await _apiClient.GetAllTracksAsync() is { } all
                && all.TryGetProperty("tracks", out var list) && list.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                static string S(System.Text.Json.JsonElement e, string key) =>
                    e.TryGetProperty(key, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() ?? "" : "";
                _allTrackNames = list.EnumerateArray().Select(t => (S(t, "game_name"), S(t, "track_name"), S(t, "track_variation"))).ToList();
            }
            var key = PitCrewSharp.Core.Coaching.CircuitIdentity.Key(track, variation);
            var sources = new List<(string Game, string Track, string Variation)> { (game, track, variation) };
            if (key != null && _allTrackNames != null)
                sources.AddRange(_allTrackNames.Where(t => t != (game, track, variation)
                                                           && PitCrewSharp.Core.Coaching.CircuitIdentity.Key(t.Track, t.Variation) == key));
            var resp = await _apiClient.GetTrackInsightsAsync(sources);
            if (resp is not { } json || !json.TryGetProperty("sources", out var got) || got.ValueKind != System.Text.Json.JsonValueKind.Array)
                return;

            var parsed = new List<PitCrewSharp.Core.Coaching.InsightSource>();
            int drivers = 0;
            foreach (var src in got.EnumerateArray())
            {
                static string Str(System.Text.Json.JsonElement e, string k) =>
                    e.TryGetProperty(k, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() ?? "" : "";
                static float? Num(System.Text.Json.JsonElement e, string k) =>
                    e.TryGetProperty(k, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.Number ? v.GetSingle() : null;
                bool same = Str(src, "game") == game && Str(src, "track") == track && Str(src, "variation") == variation;
                // Another layout under the circuit's name (a club or junior layout): not the same corners
                if (!same && Num(src, "track_length") is float len && !PitCrewSharp.Core.Coaching.CircuitIdentity.SameLayout(len, trackLength))
                    continue;
                if (!src.TryGetProperty("corners", out var corners) || corners.ValueKind != System.Text.Json.JsonValueKind.Array) continue;
                drivers += src.TryGetProperty("drivers", out var dv) && dv.ValueKind == System.Text.Json.JsonValueKind.Number ? dv.GetInt32() : 0;
                parsed.Add(new PitCrewSharp.Core.Coaching.InsightSource(same, corners.EnumerateArray()
                    .Where(c => c.TryGetProperty("turn", out var t) && t.ValueKind == System.Text.Json.JsonValueKind.Number)
                    .Select(c => new PitCrewSharp.Core.Coaching.InsightCorner(c.GetProperty("turn").GetInt32(),
                        Str(c, "name") is { Length: > 0 } n ? n : null,
                        c.TryGetProperty("drivers", out var ds) && ds.ValueKind == System.Text.Json.JsonValueKind.Array
                            ? ds.EnumerateArray().Select(d => new PitCrewSharp.Core.Coaching.InsightDriver(
                                (int)(Num(d, "d") ?? 0), Num(d, "time_left_s"), Num(d, "brake_spread_m"))).ToList()
                            : new List<PitCrewSharp.Core.Coaching.InsightDriver>()))
                    .ToList()));
            }
            var merged = PitCrewSharp.Core.Coaching.CommunityInsights.Merge(parsed);
            Dispatcher.Invoke(() =>
            {
                if (_currentSessionId != sessionId) return;
                _coachingEngine.SetCommunityInsights(merged);
            });
            var top = merged.Where(c => !float.IsNaN(c.TimeLeft)).OrderByDescending(c => c.TimeLeft).FirstOrDefault();
            LogAction("CommunityInsights", $"{track}: {parsed.Count} of {sources.Count} sources, up to {drivers} drivers, " +
                $"{merged.Count} corners with {PitCrewSharp.Core.Coaching.CommunityInsights.MinDrivers}+ drivers" +
                (top != null ? $", most time left {top.Name ?? "T" + top.Turn} {top.TimeLeft:F2} s" : ""));
        }
        catch (Exception ex)
        {
            LogAction("CommunityInsights", $"failed: {ex.Message}");
        }
    }

    /// <summary>
    /// The PitCrew lap records on this track and layout (the server's track leaderboard): the fastest of all, in whatever car,
    /// and the fastest with this session's car. Fred and Ed tell who holds them in a quiet spell of the race (the owner,
    /// 18 October: "who has the record in which car").
    /// </summary>
    private async Task LoadTrackRecordsAsync(string track, string variation, string car, int sessionId)
    {
        try
        {
            var all = await _apiClient.GetTrackLeaderboardAsync(track, variation);
            var withCar = string.IsNullOrEmpty(car) ? null : await _apiClient.GetTrackLeaderboardAsync(track, variation, car);
            RaceCommentary.TrackRecord? First(System.Text.Json.JsonElement? json)
            {
                if (json is not { } j || !j.TryGetProperty("leaderboard", out var board)
                    || board.ValueKind != System.Text.Json.JsonValueKind.Array || board.GetArrayLength() == 0) return null;
                var row = board[0];
                string name = row.TryGetProperty("username", out var u) && u.ValueKind == System.Text.Json.JsonValueKind.String ? u.GetString() ?? "" : "";
                string carName = row.TryGetProperty("car_name", out var c) && c.ValueKind == System.Text.Json.JsonValueKind.String ? c.GetString() ?? "" : "";
                float time = GetJsonFloat(row, "best_time");
                bool own = row.TryGetProperty("user_id", out var id) && id.ValueKind == System.Text.Json.JsonValueKind.Number
                           && _apiClient.UserId is int me && id.GetInt32() == me;
                return name.Length == 0 || time <= 0 ? null : new RaceCommentary.TrackRecord(name, carName, time, own);
            }
            var anyCar = First(all);
            var thisCar = First(withCar);
            Dispatcher.Invoke(() =>
            {
                if (_currentSessionId != sessionId) return;
                _coachingEngine.Commentary.SetTrackRecords(track, anyCar, thisCar);
                LogAction("TrackRecords", $"{track}: {(anyCar == null ? "none" : $"{anyCar.Driver} {FormatLapTime(anyCar.LapTime)} ({anyCar.Car})")}, "
                    + $"this car {(thisCar == null ? "none" : $"{thisCar.Driver} {FormatLapTime(thisCar.LapTime)}")}");
            });
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[TrackRecords] {ex.Message}");
        }
    }

    /// <summary>
    /// The fastest valid lap on record on this track and layout with this car (the server's fastest-lap route, ~800
    /// points with position, speed and inputs) for Jack to compare your corners with: brake points, speed through the apex,
    /// line and throttle. The points carry no lap time on servers before 8 October 2026: the time is then built up from
    /// distance over speed and scaled to the lap time. The fastest lap on record, whoever drove it, your own included (the
    /// owner, 8 October: "compare with the fastest lap on record, no matter the driver").
    /// </summary>
    private async Task LoadCornerRivalAsync(string game, string track, string variation, string car, float trackLength, int sessionId,
        bool wet)
    {
        // What the night knows, from the server into the player's own Reference folder (12 November 2026): the reference lap
        // and the car's ideal lap for this car and track, and what every car holds. Only the owner's PC has the archive
        // itself (there the folder is a link and nothing is fetched); everyone else gets it here. A miss changes nothing.
        try
        {
            if (!wet && await _referenceLaps.SyncAsync(_apiClient, game, track, variation, car))
                LogAction("CornerRival", $"{track} / {car}: reference lap fetched from the server");
            if (await _referenceLaps.SyncCarLimitsAsync(_apiClient))
                LogAction("CarLimits", "what every car holds: fetched from the server");
            if (await _referenceLaps.SyncTrackLimitsAsync(_apiClient))
                LogAction("TrackVerdicts", "where each game takes the lap: fetched from the server");
        }
        catch (Exception ex) { LogAction("CornerRival", $"fetching the reference failed: {ex.Message}"); }

        // Where this game takes the lap on this track and layout (the night's track limits): about the game and the track,
        // whatever the car and the weather
        await LoadTrackVerdictsAsync(game, track, variation, sessionId);

        // First the reference lap from the archive (the fast laps here with this car folded into one, ReferenceLapStore): more
        // robust than one driver's one lap, and there without a login. Dry only; in the wet the server's wet record is the yardstick.
        if (!wet && await LoadReferenceLapAsync(game, track, variation, car, trackLength, sessionId)) return;
        if (!_apiClient.IsLoggedIn) return;
        try
        {
            var resp = await _apiClient.GetGlobalFastestLapAsync(track, car, game, variation, wet: wet);
            // Nothing in these conditions: no comparison (a dry record is no yardstick in the rain), and the old one goes.
            if (resp is { } none && none.TryGetProperty("no_data", out var nd) && nd.ValueKind == System.Text.Json.JsonValueKind.True)
            {
                Dispatcher.Invoke(() => { if (_currentSessionId == sessionId) _coachingEngine.SetCornerRival("", 0, Array.Empty<PitCrewSharp.Core.Coaching.CoachSample>()); });
                LogAction("CornerRival", $"{track} / {car}: no fastest lap in the {(wet ? "wet" : "dry")}");
                return;
            }
            if (resp is not { } json || !json.TryGetProperty("points", out var points) || points.ValueKind != System.Text.Json.JsonValueKind.Array)
                return;
            float lapTime = GetJsonFloat(json, "lap_time");
            string name = json.TryGetProperty("username", out var un) && un.ValueKind == System.Text.Json.JsonValueKind.String
                ? un.GetString() ?? "" : "";
            // The player's own lap from an earlier session: Jack says "your own", not the player's name
            bool own = json.TryGetProperty("user_id", out var uid) && uid.ValueKind == System.Text.Json.JsonValueKind.Number
                       && _apiClient.UserId is int me && uid.GetInt32() == me;
            var lap = RivalSamples(points, lapTime, trackLength);
            if (lap == null || lapTime <= 0 || name.Length == 0)
            {
                LogAction("CornerRival", $"{track} / {car}: no usable fastest lap ({points.GetArrayLength()} points)");
                return;
            }
            Dispatcher.Invoke(() =>
            {
                if (_currentSessionId != sessionId) return;
                _coachingEngine.SetCornerRival(name, lapTime, lap, own);
                LogAction("CornerRival", $"{track} / {car} ({(wet ? "wet" : "dry")}): {(own ? "own lap" : name)} {FormatLapTime(lapTime)}, {lap.Count} points");
            });
        }
        catch (Exception ex)
        {
            LogAction("CornerRival", $"failed: {ex.Message}");
        }
    }

    /// <summary>
    /// The reference lap for this combination from %LOCALAPPDATA%\PitCrew\Reference (the archive's night), as Jack's rival:
    /// true when he got one. Nothing there: false, and the server's fastest lap is tried.
    /// </summary>
    private async Task<bool> LoadReferenceLapAsync(string game, string track, string variation, string car, float trackLength, int sessionId)
    {
        try
        {
            if (!_referenceLaps.Available) return false;
            var loaded = await Task.Run(() =>
                _referenceLaps.Find(game, track, variation, car) is { } info ? _referenceLaps.Load(info) : null);
            if (loaded == null)
            {
                LogAction("CornerRival", $"{track} / {car}: no reference lap in {_referenceLaps.Folder}");
                return false;
            }
            using var reference = loaded;
            var info = reference.Info;
            var lap = RivalLap.Samples(reference.Points, info.LapTime, trackLength);
            if (lap == null)
            {
                LogAction("CornerRival", $"{track} / {car}: reference lap unusable ({info.Points} points, {info.LapTime:F3})");
                return false;
            }
            // What the car itself can do on that line (the night's ideal lap, beside the reference lap), when there is one
            var carLap = await Task.Run(() => _referenceLaps.LoadIdeal(info));
            // And the lap made of every driver's fastest corners (the night's combined lap), when there is one
            var fieldLap = await Task.Run(() => _referenceLaps.LoadCombined(info));
            Dispatcher.Invoke(() =>
            {
                if (_currentSessionId != sessionId) return;
                _coachingEngine.SetCornerRival("reference", info.LapTime, lap, own: false, group: true);
                _coachingEngine.SetCornerCarLap(carLap);
                _coachingEngine.SetCornerFieldLap(fieldLap);
                LogAction("CornerRival", $"{track} / {car}: reference lap {FormatLapTime(info.LapTime)} from the fastest " +
                    $"{info.FastLaps} of {info.Laps} laps by {info.Drivers} drivers ({lap.Count} points, {info.File})" +
                    (carLap == null ? "; no ideal lap of the car"
                        : $"; the car's own lap {FormatLapTime(carLap.LapTime)} ({carLap.Trust}{(carLap.Good ? "" : ", not used")})") +
                    (fieldLap == null ? "; no lap of the fastest corners"
                        : $"; the fastest corners together {FormatLapTime(fieldLap.LapTime)} from {fieldLap.Laps} laps of {fieldLap.Drivers} drivers ({fieldLap.Trust}{(fieldLap.Good ? "" : ", not used")})"));
            });
            return true;
        }
        catch (Exception ex)
        {
            LogAction("CornerRival", $"reference lap failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Where this game takes the lap on this track and layout, from %LOCALAPPDATA%\PitCrew\Reference\track-limits (the
    /// archive's night, TrackVerdicts), for Jack. Nothing there: he says nothing about it.
    /// </summary>
    private async Task LoadTrackVerdictsAsync(string game, string track, string variation, int sessionId)
    {
        try
        {
            var verdicts = await Task.Run(() => _referenceLaps.LoadTrackVerdicts(game, track, variation));
            Dispatcher.Invoke(() =>
            {
                if (_currentSessionId != sessionId) return;
                _coachingEngine.SetCornerTrackVerdicts(verdicts);
                LogAction("TrackVerdicts", verdicts == null ? $"{game} / {track} ({variation}): nothing known about where the game takes the lap"
                    : $"{game} / {track} ({variation}): the game took {verdicts.Lost} of {verdicts.Laps} laps, {verdicts.Drivers} drivers" +
                      (verdicts.FourOffLostShare is float four ? $"; four wheels off costs the lap in {four * 100f:F0}%" : ""));
            });
        }
        catch (Exception ex)
        {
            LogAction("TrackVerdicts", $"failed: {ex.Message}");
        }
    }

    /// <summary>
    /// The server's points as samples for the corner coach, in the order driven. Null when they do not cover the lap (90% of
    /// the track length). See RivalLap.Samples.
    /// </summary>
    internal static List<PitCrewSharp.Core.Coaching.CoachSample>? RivalSamples(System.Text.Json.JsonElement points, float lapTime, float trackLength) =>
        RivalLap.Samples(points, lapTime, trackLength);

    /// <summary>
    /// Echte bochtnamen van de server (La Source, Eau Rouge...) bij de bochten
    /// zetten. De kaart neemt ze alleen over als de afstanden kloppen.
    /// </summary>
    private async Task ApplyServerCornerNamesAsync(PitCrewSharp.Core.Coaching.TrackCornerMap map,
        string game, string track, string variation)
    {
        try
        {
            string[] gameKeys = game.Contains("Automobilista", StringComparison.OrdinalIgnoreCase)
                ? new[] { game, "ams2" } : new[] { game };
            foreach (var key in gameKeys)
            {
                var data = await _apiClient.GetTrackShapeAsync(track, variation, key);
                if (data is not { } d || !d.TryGetProperty("shape", out var shape)
                    || shape.ValueKind != System.Text.Json.JsonValueKind.Object
                    || !shape.TryGetProperty("corners", out var corners)
                    || corners.ValueKind != System.Text.Json.JsonValueKind.Array) continue;

                var names = new List<(string, float, float)>();
                foreach (var c in corners.EnumerateArray())
                {
                    var name = c.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                    float start = c.TryGetProperty("start_m", out var a) ? (float)a.GetDouble() : 0;
                    float end = c.TryGetProperty("end_m", out var b) ? (float)b.GetDouble() : 0;
                    names.Add((name, start, end));
                }
                int matched = map.ApplyNames(names);
                System.Diagnostics.Debug.WriteLine($"[CornerCoach] bochtnamen van de server: {matched} van {names.Count} passen");
                if (names.Count > 0) return;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[CornerCoach] bochtnamen ophalen mislukt: {ex.Message}");
        }
    }

    // JSON helpers for dashboard
    /// <summary>
    /// Remaps corner numbers in a TrackLayout to match ShapeCorner numbering.
    /// Uses each corner's TypicalBrakePoint to find the nearest ShapeCorner.
    /// </summary>
    private void RemapCornerNumbers(PitCrewSharp.Services.TrackLayout track)
    {
        if (_trackShapeCorners == null || _trackShapeCorners.Count == 0) return;

        var usedShapeIndices = new HashSet<int>();

        foreach (var corner in track.Corners)
        {
            int bestIdx = -1;
            double bestDist = double.MaxValue;

            for (int i = 0; i < _trackShapeCorners.Count; i++)
            {
                if (usedShapeIndices.Contains(i)) continue;

                var sc = _trackShapeCorners[i];
                double distToStart = Math.Abs(corner.TypicalBrakePoint - sc.StartM);
                double distToMid = Math.Abs(corner.TypicalBrakePoint - (sc.StartM + sc.EndM) / 2.0);
                double dist = Math.Min(distToStart, distToMid);

                if (dist < bestDist)
                {
                    bestDist = dist;
                    bestIdx = i;
                }
            }

            if (bestIdx >= 0 && bestDist < 150)
            {
                int newNum = bestIdx + 1;
                System.Diagnostics.Debug.WriteLine(
                    $"[Corners] Remap corner {corner.CornerNumber} → {newNum} (dist={bestDist:F0}m, shape={_trackShapeCorners[bestIdx].Name})");
                corner.CornerNumber = newNum;
                usedShapeIndices.Add(bestIdx);
            }
        }
    }

    /// <summary>
    /// Maps a detected corner (by brake point distance) to the nearest ShapeCorner index.
    /// If no shape corners are available or no match within 150m, returns the original number.
    /// </summary>
    /// <summary>The circuit's number of the map corner a brake point leads into: the first apex after it, within 400 m.</summary>
    private static int? MapCornerAfter(List<CircuitTopViewRenderer.ShapeCorner> corners, float brakePointDist)
    {
        var next = corners.Where(c => c.Apex >= brakePointDist - 30 && c.Apex - brakePointDist < 400)
            .OrderBy(c => c.Apex).FirstOrDefault();
        return next?.Number > 0 ? next.Number : null;
    }

    /// <summary>
    /// The corners of the app's own map for a track, for the drawer: at their apex on the lap, numbered as the circuit
    /// numbers them (TrackTurn.Label) and named as the coach names them. The map saved for the layout; else one of the same
    /// circuit and length under another layout name (Monza_2020 = Monza_2005); else one built from the session's own laps,
    /// as Jack builds it live (Silverstone, driven once, had none saved). Null when none can be had.
    /// </summary>
    private List<CircuitTopViewRenderer.ShapeCorner>? LocalMapCorners(string track, string variation, string game,
        int serverSessionId = 0)
    {
        if (track.Length == 0) return null;
        var map = _localStore.LoadCoachTrackMap(game, track, variation);
        int? local = serverSessionId > 0 ? _localStore.LocalSessionIdForServer(serverSessionId) : null;
        var info = local is int lid ? _localStore.GetSessionTrackInfo(lid) : null;
        if (info is { } i && (i.Track != track || i.Variation != variation)) info = null;
        if (map == null && info is { } same)
            map = _localStore.LoadCoachTrackMapSameLength(game, track, variation, same.Length);
        if (map == null && info is { } own && local is int sid)
        {
            var fastest = PitCrewSharp.Core.Coaching.CoachReplay.FastestCleanLap(
                PitCrewSharp.Core.Coaching.CoachReplay.Replay(_localStore.ReadCoachSamples(sid), own.Length));
            if (fastest != null) map = PitCrewSharp.Core.Coaching.TrackCornerMap.Build(fastest.Value.Window, own.Length);
            map?.ApplyOfficialNumbers(track, variation);
        }
        if (map == null || map.Turns.Count == 0) return null;
        map.ClearNames();
        var (catalog, exact) = PitCrewSharp.Core.Coaching.CornerNameCatalog.For(game, track, variation);
        map.ApplyNames(catalog, exact);
        return map.DrawnCorners()
            .Select(c => new CircuitTopViewRenderer.ShapeCorner(c.Name, c.Start, c.End, false, c.Label, c.Apex))
            .ToList();
    }

    private int _circuitRequest;

    private int MapToShapeCorner(float brakePointDist, int originalCornerNum)
    {
        if (_trackShapeCorners == null || _trackShapeCorners.Count == 0)
            return originalCornerNum;
        if (_trackShapeCorners.Any(c => c.Number > 0))
            return MapCornerAfter(_trackShapeCorners, brakePointDist) ?? originalCornerNum;

        int bestIdx = -1;
        double bestDist = double.MaxValue;

        for (int i = 0; i < _trackShapeCorners.Count; i++)
        {
            var sc = _trackShapeCorners[i];
            // Brake point is typically 50-200m before corner start
            // so check distance to corner start (brake point should be before StartM)
            double distToStart = Math.Abs(brakePointDist - sc.StartM);
            double distToMid = Math.Abs(brakePointDist - (sc.StartM + sc.EndM) / 2.0);
            double dist = Math.Min(distToStart, distToMid);

            if (dist < bestDist)
            {
                bestDist = dist;
                bestIdx = i;
            }
        }

        // Only accept match if within 150m (brake point can be well before corner)
        if (bestIdx >= 0 && bestDist < 150)
            return _trackShapeCorners[bestIdx].Number > 0 ? _trackShapeCorners[bestIdx].Number : bestIdx + 1; // as DrawShapeCornerNumbers

        return originalCornerNum;
    }

    private static int GetJsonInt(System.Text.Json.JsonElement el, string prop)
    {
        // Through SafeGetInt: a decimal from MySQL ("85.0") made GetInt32 throw.
        return el.TryGetProperty(prop, out var val) ? SafeGetInt(val) : 0;
    }

    private static float GetJsonFloat(System.Text.Json.JsonElement el, string prop)
    {
        if (el.TryGetProperty(prop, out var val))
        {
            if (val.ValueKind == System.Text.Json.JsonValueKind.Number) return val.GetSingle();
            // The server writes "85.0": with the PC's or the app's Dutch culture that read as 850.
            if (val.ValueKind == System.Text.Json.JsonValueKind.String
                && float.TryParse(val.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var f)) return f;
        }
        return 0;
    }

    private static string GetJsonString(System.Text.Json.JsonElement el, string prop)
    {
        if (el.TryGetProperty(prop, out var val) && val.ValueKind == System.Text.Json.JsonValueKind.String)
            return val.GetString() ?? "—";
        return "—";
    }

    private static string FormatNumber(int num)
    {
        if (num >= 1_000_000) return $"{num / 1_000_000.0:F1}M";
        if (num >= 1_000) return $"{num / 1_000.0:F1}K";
        return num.ToString();
    }

    private static System.Windows.Media.SolidColorBrush SeverityToBrush(string severity)
    {
        return severity switch
        {
            "red" => new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE6, 0x39, 0x46)),
            "yellow" => new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0xD9, 0x3D)),
            _ => new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x4E, 0xCD, 0xC4))
        };
    }

    #endregion

    /// <summary>
    /// Carlo as the spotter (Max until 23 October 2026, then Jack; the setting keeps Max's key): on is every call spoken. The
    /// eight switches before 30 October (spoken, glow, which calls) were too much (the owner); what they saved is no longer
    /// read. Since 13 December 2026 the glow at the window edges has a switch of its own (the owner: the glow without asking
    /// Carlo to spot): the spotter watches the cars when either is on, and speaks only when the calls are.
    /// </summary>
    private void SpotterToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_coachingEngine == null) return; // during InitializeComponent
        ApplySpotterSettings();
        SaveUiSetting("max_spotter", (SpotterCheck.IsChecked ?? true).ToString());
    }

    private void SpotterGlowToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_coachingEngine == null) return; // during InitializeComponent
        ApplySpotterSettings();
        SaveUiSetting("spotter_glow", (SpotterGlowCheck.IsChecked ?? true).ToString());
    }

    private void ApplySpotterSettings()
    {
        bool calls = SpotterCheck.IsChecked ?? true;
        bool glow = SpotterGlowCheck.IsChecked ?? true;
        _coachingEngine.SpotterEnabled = calls || glow;
        _coachingEngine.SpotterSpoken = calls;
        _coachingEngine.SpotterCalls = RaceSpotter.Calls.All;
        _spotterGlowOn = glow;
        if (!glow) HideSpotterGlow();
    }

    private void PersonaToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_coachingEngine == null) return; // Called during InitializeComponent before constructor finishes
        _coachingEngine.JackEnabled = JackEnabledCheck.IsChecked ?? true;
        _coachingEngine.CarloEnabled = CarloEnabledCheck.IsChecked ?? true;
        _coachingEngine.FredEnabled = FredEnabledCheck.IsChecked ?? true;
        _coachingEngine.CornerBriefEnabled = JackBriefCheck.IsChecked ?? false;

        // Only the one that changed: at startup the saved choices come in one by one, and saving all four at the first wrote
        // the others' defaults over what the player had chosen (Jack off and Fred off: Fred was back on after a restart).
        string? key = sender == JackEnabledCheck ? "jack_enabled" : sender == JackBriefCheck ? "jack_brief"
            : sender == CarloEnabledCheck ? "carlo_enabled" : sender == FredEnabledCheck ? "fred_enabled" : null;
        if (key != null) SaveUiSetting(key, (((CheckBox)sender).IsChecked == true).ToString());
    }

    /// <summary>
    /// Jack's count-down earlier (right) or later, in steps of 50 ms: for a headset that delays the sound. Saves itself.
    /// </summary>
    private void JackCueShift_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_coachingEngine == null) return; // during InitializeComponent
        int ms = (int)JackCueShift.Value;
        _coachingEngine.CornerCueShiftMs = ms;
        JackCueShiftLabel.Text = CueShiftText(ms);
        if (!_isRestoringSettings) SaveUiSetting("jack_cue_shift", ms.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    private static string CueShiftText(int ms) => (ms > 0 ? "+" : "") + ms.ToString(System.Globalization.CultureInfo.InvariantCulture) + " ms";

    private void SessionFreqSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_coachingEngine == null) return;
        var slider = (System.Windows.Controls.Slider)sender;
        var tag = slider.Tag?.ToString() ?? "";  // e.g. "Jack_Practice"
        var parts = tag.Split('_', 2);
        if (parts.Length != 2) return;

        var coach = parts[0];
        var sessionKey = parts[1];
        var val = (int)slider.Value;

        _coachingEngine.SetSessionFrequency(coach, sessionKey, val);

        // Update the matching label
        var labelName = $"{coach}Freq{SessionKeyToSuffix(sessionKey)}Label";
        if (FindName(labelName) is TextBlock label)
            label.Text = $"{val}%";

        SaveUiSetting($"{coach.ToLower()}_{sessionKey.ToLower()}_freq", val.ToString());
    }

    private static string SessionKeyToSuffix(string sessionKey) => sessionKey switch
    {
        "Practice" => "P",
        "Qualify" => "Q",
        "Race" => "R",
        "TimeAttack" => "TT",
        _ => sessionKey
    };

    private void RestoreSessionFreqSliders(string coach)
    {
        string[] sessions = { "Practice", "Qualify", "Race", "TimeAttack" };
        foreach (var sess in sessions)
        {
            var saved = _localStore.GetCoachSetting($"ui_{coach.ToLower()}_{sess.ToLower()}_freq");
            if (saved != null && int.TryParse(saved, out int val))
            {
                var suffix = SessionKeyToSuffix(sess);
                if (FindName($"{coach}Freq{suffix}") is System.Windows.Controls.Slider slider)
                    slider.Value = val;
                if (FindName($"{coach}Freq{suffix}Label") is TextBlock label)
                    label.Text = $"{val}%";
                _coachingEngine?.SetSessionFrequency(coach, sess, val);
            }
        }
    }

    #region UI Settings Persistence

    private void AutoSyncCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (AutoSyncCheck == null) return; // XAML-load guard
        SaveUiSetting("auto_sync", (AutoSyncCheck.IsChecked ?? false).ToString());
    }

    /// <summary>
    /// Save a UI setting to local SQLite coach_settings table.
    /// Uses "ui_" prefix to distinguish from coach prompt/response settings.
    /// </summary>
    private void SaveUiSetting(string key, string value)
    {
        try
        {
            _localStore.SaveCoachSetting($"ui_{key}", value);
        }
        catch
        {
            // Silently ignore — DB may not be initialized yet during XAML load
        }
    }

    /// <summary>
    /// Load all persisted UI settings from local SQLite and apply to controls.
    /// Called after DB initialization in OnLoaded().
    /// </summary>
    private void LoadUiSettings()
    {
        try
        {
            var topmost = _localStore.GetCoachSetting("ui_always_on_top");
            if (topmost != null)
            {
                var val = topmost.Equals("True", StringComparison.OrdinalIgnoreCase);
                TopmostCheck.IsChecked = val;
                Topmost = val;
            }

            var ttsEnabled = _localStore.GetCoachSetting("ui_tts_enabled");
            if (ttsEnabled != null)
            {
                var val = ttsEnabled.Equals("True", StringComparison.OrdinalIgnoreCase);
                if (TtsEnabledCheck != null)
                    TtsEnabledCheck.IsChecked = val;
                if (_coachingEngine != null)
                    _coachingEngine.TtsEnabled = val;
            }

            var ttsVol = _localStore.GetCoachSetting("ui_tts_volume");
            if (ttsVol != null && int.TryParse(ttsVol, out int vol))
            {
                TtsVolumeSlider.Value = vol;
                if (TtsVolumeText != null)
                    TtsVolumeText.Text = $"{vol}%";
                _ttsService.Volume = vol / 100f;
            }
            PopulateTtsOutputDevices();

            var autoSync = _localStore.GetCoachSetting("ui_auto_sync");
            if (autoSync != null)
                AutoSyncCheck.IsChecked = autoSync.Equals("True", StringComparison.OrdinalIgnoreCase);

            var jackEnabled = _localStore.GetCoachSetting("ui_jack_enabled");
            if (jackEnabled != null)
                JackEnabledCheck.IsChecked = jackEnabled.Equals("True", StringComparison.OrdinalIgnoreCase);

            // Jack's short explanations (off unless the player chose them)
            if (_localStore.GetCoachSetting("ui_jack_brief") is { } jackBrief)
                JackBriefCheck.IsChecked = jackBrief.Equals("True", StringComparison.OrdinalIgnoreCase);

            // What counts down to the corner, and the brake meter on top of the HUD (off unless the player chose it)
            RestoreBrakeTrainer();

            var carloEnabled = _localStore.GetCoachSetting("ui_carlo_enabled");
            if (carloEnabled != null)
                CarloEnabledCheck.IsChecked = carloEnabled.Equals("True", StringComparison.OrdinalIgnoreCase);

            var fredEnabled = _localStore.GetCoachSetting("ui_fred_enabled");
            if (fredEnabled != null)
                FredEnabledCheck.IsChecked = fredEnabled.Equals("True", StringComparison.OrdinalIgnoreCase);

            // The Paddock: everyone or only who you follow (set without reloading the timeline now)
            if (_localStore.GetCoachSetting("ui_paddock_following") is { } paddockFollowing
                && paddockFollowing.Equals("True", StringComparison.OrdinalIgnoreCase))
            {
                _isRestoringSettings = true;
                try { PaddockShowFollowing.IsChecked = true; }
                finally { _isRestoringSettings = false; }
            }

            var spotter = _localStore.GetCoachSetting("ui_max_spotter");
            if (spotter != null)
                SpotterCheck.IsChecked = spotter.Equals("True", StringComparison.OrdinalIgnoreCase);
            // The glow's own switch (13 December 2026): until it is saved it follows the spotter switch, as it did before
            var spotterGlow = _localStore.GetCoachSetting("ui_spotter_glow") ?? spotter;
            if (spotterGlow != null)
                SpotterGlowCheck.IsChecked = spotterGlow.Equals("True", StringComparison.OrdinalIgnoreCase);

            // Apply persona enabled states to coaching engine
            if (_coachingEngine != null)
            {
                _coachingEngine.JackEnabled = JackEnabledCheck.IsChecked ?? true;
                _coachingEngine.CarloEnabled = CarloEnabledCheck.IsChecked ?? true;
                _coachingEngine.FredEnabled = FredEnabledCheck.IsChecked ?? true;
                _coachingEngine.CornerBriefEnabled = JackBriefCheck.IsChecked ?? false;
                ApplySpotterSettings();
            }

            // Jack's count-down earlier or later (0 unless the player moved it)
            if (int.TryParse(_localStore.GetCoachSetting("ui_jack_cue_shift"), System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out int cueShift))
            {
                cueShift = Math.Clamp(cueShift, -300, 300);
                JackCueShift.Value = cueShift;
                JackCueShiftLabel.Text = CueShiftText(cueShift);
                if (_coachingEngine != null) _coachingEngine.CornerCueShiftMs = cueShift;
            }

            // Restore per-session frequency sliders
            RestoreSessionFreqSliders("Jack");
            RestoreSessionFreqSliders("Carlo");
            RestoreSessionFreqSliders("Fred");

            // --- Delta Mode --- (0 session best, 1 rival, 2 personal best, 3 previous lap, 4 optimal)
            var deltaMode = _localStore.GetCoachSetting("ui_delta_mode");
            if (deltaMode != null && int.TryParse(deltaMode, out int dmIdx) && dmIdx >= 0 && dmIdx <= 4)
            {
                DeltaModeCombo.SelectedIndex = dmIdx;
                _deltaMode = (DeltaMode)dmIdx;
            }

            // The chosen rival. Its lap is fetched at the next session on that track (the login comes after this).
            var dpName = _localStore.GetCoachSetting("ui_delta_player_name");
            var dpUserId = _localStore.GetCoachSetting("ui_delta_player_user_id");
            var dpBestLap = _localStore.GetCoachSetting("ui_delta_player_best_lap");
            var dpSessionId = _localStore.GetCoachSetting("ui_delta_player_session_id");
            if (!string.IsNullOrEmpty(dpName) && int.TryParse(dpUserId, out int uid) && int.TryParse(dpSessionId, out int sid)
                && float.TryParse(dpBestLap, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float blap))
            {
                _deltaPlayerName = dpName;
                _deltaPlayerUserId = uid;
                _deltaPlayerSessionId = sid;
                _deltaPlayerBestLap = blap;
                _deltaPlayerTrack = _localStore.GetCoachSetting("ui_delta_player_track");
                ApplyDeltaPlayer();
            }

            // Audio mode, volumes, PTT keys — herstellen ongeacht login status.
            // Device selecties worden later hersteld in RestoreAudioSettings()
            // nadat PopulateAudioDevices() de combo's heeft gevuld.
            _isRestoringSettings = true;
            try
            {
                var audioMode = _localStore.GetCoachSetting("ui_audio_mode");
                if (audioMode != null && AudioModeCombo != null)
                {
                    AudioModeCombo.SelectedIndex = audioMode switch
                    {
                        "mute" => 0,
                        "open" or "openmic" => 2,
                        _ => 1
                    };
                }

                var pttKey = _localStore.GetCoachSetting("ui_ptt_keyboard_key");
                if (!string.IsNullOrEmpty(pttKey) && PttKeyText != null)
                {
                    PttKeyText.Text = pttKey;
                    _voiceChatManager?.Ptt?.SetKeyboardKeyByName(pttKey);
                }

                RestorePttJoystick();
                RestoreVoiceNoteSettings();

                var inputVol = _localStore.GetCoachSetting("ui_input_volume");
                if (inputVol != null && double.TryParse(inputVol, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out double inV) && InputVolumeSlider != null)
                    InputVolumeSlider.Value = inV * 100;

                var outputVol = _localStore.GetCoachSetting("ui_output_volume");
                if (outputVol != null && double.TryParse(outputVol, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out double outV) && OutputVolumeSlider != null)
                    OutputVolumeSlider.Value = outV * 100;

                RestoreStreamSettings();   // the game's sound while a coach speaks, commentary mode (MainWindow.Broadcast)
            }
            finally
            {
                _isRestoringSettings = false;
            }

            RestoreDriftModeSetting();
            StartGameDucker();
            LogAction("LoadUiSettings", "OK");
        }
        catch (Exception ex)
        {
            LogAction("LoadUiSettings", $"Error: {ex.Message}");
        }
    }

    #endregion

    #region AI Settings

    private CancellationTokenSource? _aiModelsCts;

    private string GetSelectedAiProvider() =>
        (AiProviderCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "none";

    private void SelectAiProvider(string provider)
    {
        foreach (ComboBoxItem item in AiProviderCombo.Items)
        {
            if ((item.Tag as string) == provider)
            {
                AiProviderCombo.SelectedItem = item;
                return;
            }
        }
        AiProviderCombo.SelectedIndex = 0;
    }

    /// <summary>The AI tab into the AI service and ai_settings.json (MainWindow.AutoSave: after a pause in the changes). The
    /// chat says so when the provider or the model changed, not for every switch.</summary>
    private async Task SaveAiSettingsAsync()
    {
        _aiTabSaved = AiTabNow();
        var provider = GetSelectedAiProvider();
        var typedKey = AiApiKeyBox.Password;
        var model = AiModelCombo.Text.Trim();
        var (providerBefore, modelBefore) = (_aiChatService.Provider, _aiChatService.Model);

        if (provider == "ollama")
        {
            _aiChatService.Configure(provider, "", OllamaUrlBox.Text, model);
        }
        else
        {
            // Saving the default as "no choice" lets a later app update move people along with the default.
            var chosen = string.Equals(model, AiModelCatalog.DefaultModel(provider), StringComparison.OrdinalIgnoreCase)
                ? "" : model;

            // The saved key is never shown again, so an empty box means "keep the key I already saved".
            _aiChatService.Configure(provider, string.IsNullOrEmpty(typedKey) ? null : typedKey, model: chosen);
        }

        _aiChatService.CalmLines = AiCalmLinesCheck.IsChecked == true;
        _aiChatService.TalkBackAi = AiTalkBackCheck.IsChecked == true;

        // Collect current coach voices for saving
        var coachVoices = GetCurrentCoachVoices();
        await _aiChatService.SaveSettingsAsync(_aiSettingsPath, coachVoices);
        ApplyCalmMoments();   // MainWindow.AiCoach

        string providerName = provider switch
        {
            "openai" => "OpenAI",
            "anthropic" => "Anthropic (Claude)",
            "gemini" => "Google (Gemini)",
            "openrouter" => "OpenRouter",
            "ollama" => L.Get("ui.ai.provider_local"),
            "codex" => L.Get("ui.ai.provider_codex"),
            AiModelCatalog.Antigravity => L.Get("ui.ai.provider_antigravity"),
            _ => L.Get("ui.ai.provider_none")
        };
        if (provider != "none" && _aiChatService.Model.Length > 0)   // Codex without a chosen model: its own default
            providerName += " · " + _aiChatService.Model;

        UpdateAiProviderHints();
        if (_aiChatService.Provider != providerBefore || _aiChatService.Model != modelBefore)
            ShowChat(L.Get("ui.ai.settings_saved", providerName));
        LogAction("AiSettings", $"saved: {provider}{(_aiChatService.Model.Length > 0 ? " " + _aiChatService.Model : "")}"
                                + $", calm lines {_aiChatService.CalmLines}, talk-back AI {_aiChatService.TalkBackAi}");
    }

    private void AiProviderCombo_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (AiModelWarningText == null) return; // Not yet initialized

        UpdateAiFieldVisibility();

        // Start from what is saved for this provider (or its default) and the built-in suggestions,
        // then replace the suggestions with the provider's real list as soon as it arrives.
        var provider = GetSelectedAiProvider();
        var current = provider == _aiChatService.Provider ? _aiChatService.Model : AiModelCatalog.DefaultModel(provider);
        SetAiModelChoices(AiModelCatalog.SuggestedModels(provider), current);

        UpdateAiProviderHints();
        _ = RefreshAiModelsAsync();
        AiTabChanged();   // kept by itself (MainWindow.AutoSave)
    }

    /// <summary>Shows only the fields the selected provider needs.</summary>
    private void UpdateAiFieldVisibility()
    {
        var provider = GetSelectedAiProvider();
        var isOllama = provider == "ollama";
        var ollamaVis = isOllama ? Visibility.Visible : Visibility.Collapsed;
        OllamaUrlLabel.Visibility = ollamaVis;
        OllamaUrlBox.Visibility = ollamaVis;

        var modelVis = provider == "none" ? Visibility.Collapsed : Visibility.Visible;
        AiModelLabel.Visibility = modelVis;
        AiModelRow.Visibility = modelVis;
        AiModelStatusText.Visibility = modelVis;

        // No key for Ollama, nor for Codex and Antigravity (the user's own ChatGPT or Google login in the CLI)
        AiApiKeyBox.IsEnabled = !isOllama && !AiModelCatalog.IsCli(provider);
    }

    /// <summary>The small explanatory lines under the provider and key fields.</summary>
    private void UpdateAiProviderHints()
    {
        if (AiProviderHint == null || AiKeyStoredHint == null) return;   // Not yet initialized

        var provider = GetSelectedAiProvider();
        AiProviderHint.Text = provider == "openrouter" ? L.Get("ui.ai.openrouter_hint") : "";
        AiProviderHint.Visibility = provider == "openrouter" ? Visibility.Visible : Visibility.Collapsed;
        if (AiModelCatalog.IsCli(provider)) ShowCodexStatus();   // installed, logged in (MainWindow.AiCoach)

        var keySaved = provider is not ("none" or "ollama") && !AiModelCatalog.IsCli(provider)
                       && provider == _aiChatService.Provider && _aiChatService.HasApiKey
                       && AiApiKeyBox.Password.Length == 0;
        AiKeyStoredHint.Text = keySaved ? L.Get("ui.ai.key_stored") : "";
        AiKeyStoredHint.Visibility = keySaved ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>The texts of the AI settings panel that come from the language files.</summary>
    private void LocalizeAiSettingsPanel()
    {
        AiModelLabel.Text = L.Get("ui.ai.model");
        AiModelCombo.ToolTip = L.Get("ui.ai.model_tip");
        AiModelRefreshBtn.ToolTip = L.Get("ui.ai.model_refresh_tip");
        UpdateAiFieldVisibility();
        UpdateAiProviderHints();
    }

    private void SetAiModelChoices(IEnumerable<string> models, string current)
    {
        // Replacing the items clears an editable ComboBox, so put the text back.
        AiModelCombo.ItemsSource = models.ToList();
        AiModelCombo.Text = current;
    }

    /// <summary>The grey info line under the model box, and (only when something is wrong) the amber warning under it.</summary>
    private void SetAiModelStatus(string info, string? warning = null)
    {
        AiModelStatusText.Text = info;
        AiModelWarningText.Text = warning ?? "";
        AiModelWarningText.Visibility = string.IsNullOrEmpty(warning) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void AiModelRefresh_Click(object sender, RoutedEventArgs e) => _ = RefreshAiModelsAsync();

    private void AiApiKeyBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        UpdateAiProviderHints();
        AiTabChanged();
    }

    private void AiApiKeyBox_LostFocus(object sender, RoutedEventArgs e)
    {
        // A freshly typed key unlocks the provider's own model list.
        if (AiApiKeyBox.Password.Length > 0 && AiModelCatalog.ListNeedsApiKey(GetSelectedAiProvider()))
            _ = RefreshAiModelsAsync();
    }

    /// <summary>
    /// Asks the selected provider which models it offers right now, so the list is never out of date.
    /// If that is not possible the suggestions stay, and the box remains editable.
    /// </summary>
    private async Task RefreshAiModelsAsync()
    {
        var provider = GetSelectedAiProvider();
        _aiModelsCts?.Cancel();
        if (provider == "none")
        {
            SetAiModelStatus("");
            return;
        }

        var typedKey = AiApiKeyBox.Password;
        var keyAvailable = typedKey.Length > 0 || (provider == _aiChatService.Provider && _aiChatService.HasApiKey);
        if (AiModelCatalog.ListNeedsApiKey(provider) && !keyAvailable)
        {
            SetAiModelStatus(L.Get("ui.ai.models_need_key"));
            return;
        }

        var cts = _aiModelsCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        SetAiModelStatus(L.Get("ui.ai.models_loading"));
        try
        {
            var models = await _aiChatService.FetchModelsAsync(provider, typedKey, OllamaUrlBox.Text, cts.Token);
            if (cts != _aiModelsCts) return;   // the user moved on to another provider or pressed refresh again

            if (models.Count == 0)
            {
                SetAiModelStatus("");
                return;
            }

            var current = AiModelCombo.Text.Trim();
            SetAiModelChoices(models, current);
            var unknown = current.Length > 0 && !models.Contains(current, StringComparer.OrdinalIgnoreCase);
            SetAiModelStatus(L.Get("ui.ai.models_loaded", models.Count),
                unknown ? L.Get("ui.ai.model_unknown", current) : null);
        }
        catch (OperationCanceledException) when (cts != _aiModelsCts)
        {
            // superseded by a newer request — nothing to report
        }
        catch (Exception ex)
        {
            if (cts == _aiModelsCts)
                SetAiModelStatus("", L.Get("ui.ai.models_failed", ex.Message));
        }
    }

    private async void TrainChatbot_Click(object sender, RoutedEventArgs e)
    {
        LogAction("TrainChatbot");
        var totalRecords = _localStore.TotalRecords;
        
        if (totalRecords == 0)
        {
            ShowChat(L.Get("ui.ai.no_data_train"));
            return;
        }

        if (!_aiChatService.IsConfigured)
        {
            ShowChat(L.Get("ui.ai.select_provider"));
            return;
        }

        TrainChatbotBtn.IsEnabled = false;
        AiStatusText.Text = L.Get("ui.ai.building_profile", totalRecords);
        ShowChat(L.Get("ui.ai.training_started"));

        await Task.Run(() =>
        {
            // Generate persona-specific context with corner analysis on background thread
            var jackContext = _dataSummarizer.GetPersonaContext("Jack");
            var carloContext = _dataSummarizer.GetPersonaContext("Carlo");
            var fredContext = _dataSummarizer.GetPersonaContext("Fred");

            Dispatcher.Invoke(() =>
            {
                _trainedContext["Jack"] = jackContext;
                _trainedContext["Carlo"] = carloContext;
                _trainedContext["Fred"] = fredContext;

                var totalLines = jackContext.Split('\n').Length + carloContext.Split('\n').Length + fredContext.Split('\n').Length;
                AiStatusText.Text = L.Get("ui.ai.profile_ready", totalLines);
                TrainChatbotBtn.IsEnabled = true;
                ShowChat(L.Get("ui.ai.profile_loaded"));
            });
        });
    }

    private void PopulateAnalysisTrackSelector()
    {
        AnalysisTrackSelector.Items.Clear();
        AnalysisTrackSelector.Items.Add(L.Get("ui.ai.all_tracks"));

        if (_localStore.IsInitialized)
        {
            var tracks = _localStore.GetDistinctTracks();
            foreach (var track in tracks)
                AnalysisTrackSelector.Items.Add(track);
        }

        AnalysisTrackSelector.SelectedIndex = 0;
    }

    private async void DirectAnalysis_Click(object sender, RoutedEventArgs e)
    {
        LogAction("DirectAnalysis");
        if (!_aiChatService.IsConfigured)
        {
            ShowChat(L.Get("ui.ai.select_provider"));
            return;
        }

        var totalRecords = _localStore.TotalRecords;
        if (totalRecords == 0)
        {
            ShowChat(L.Get("ui.ai.no_data_analyze"));
            return;
        }

        DirectAnalysisBtn.IsEnabled = false;
        var selectedTrack = AnalysisTrackSelector.SelectedItem?.ToString();
        var isAllTracks = AnalysisTrackSelector.SelectedIndex == 0 || string.IsNullOrEmpty(selectedTrack);

        AiStatusText.Text = isAllTracks
            ? L.Get("ui.ai.analyzing_all")
            : L.Get("ui.ai.analyzing_track", selectedTrack);
        ShowChat(AiStatusText.Text);

        try
        {
            var dataSummary = isAllTracks
                ? _dataSummarizer.GetDriverSummary()
                : _dataSummarizer.GetDriverSummaryForTrack(selectedTrack!);

            // Jack looks things up himself with the AI coach tools: the session, the corners, the track guide (MainWindow.AiCoach)
            var response = await AnalyzeWithJackAsync(isAllTracks ? null : selectedTrack, dataSummary);

            AiStatusText.Text = L.Get("ui.ai.analysis_complete");
            ShowChat($"🧠 {response}");
        }
        catch (Exception ex)
        {
            AiStatusText.Text = L.Get("ui.ai.analysis_failed");
            ShowChat(L.Get("ui.ai.analysis_error", ex.Message));
        }
        finally
        {
            DirectAnalysisBtn.IsEnabled = true;
        }
    }

    #endregion

    #region Voice Management

    /// <summary>
    /// Laadt opgeslagen stem-voorkeuren uit ai_settings.json en past ze toe op de TTS service.
    /// Geen combo's meer om te vullen — stemkeuze zit nu in Coach Beheer → TTS Stem sub-tab.
    /// </summary>
    private void LoadVoiceSettings()
    {
        if (_aiChatService.LoadedCoachVoices != null)
        {
            // The saved voices as they are. (Until 8 October Piper voices the app had set itself were turned into
            // Supertonic here at every start, so a Piper voice picked again was gone after a restart.)
            foreach (var kvp in _aiChatService.LoadedCoachVoices)
            {
                var config = kvp.Value;
                _ttsService.SetCoachVoice(kvp.Key, config.ModelFile, config.Speed);
                // Apply pitch
                if (_ttsService.Voices.TryGetValue(kvp.Key, out var settings))
                    settings.Pitch = config.Pitch;
            }
        }
    }

    /// <summary>"Male voice 1" for supertonic:M1, the curated name for a Piper voice, else the id.</summary>
    private static string VoiceDisplayName(VoiceInfo info)
    {
        int speaker = SpeechEngine.SupertonicSpeaker(info.Id);
        if (speaker >= 0)
        {
            var name = SpeechEngine.SupertonicVoiceNames[speaker];
            return L.Get(name[0] == 'F' ? "ui.voice.supertonic_female" : "ui.voice.supertonic_male", name[1..]);
        }
        return info.Name;
    }

    /// <summary>The value a voice has in a combo and in the settings: "supertonic:M1", or "nl_BE-nathalie-medium.onnx".</summary>
    private static string VoiceTag(string voiceId) =>
        SpeechEngine.IsSupertonic(voiceId) ? voiceId : voiceId + ".onnx";

    /// <summary>
    /// Populate the voice combo with ALL available voices for the current coaching language.
    /// Installed voices shown normally, uninstalled voices with ⬇ download indicator.
    /// </summary>
    private void PopulateVoiceComboAllLanguageVoices(System.Windows.Controls.ComboBox combo, string langFamily, string currentModel)
    {
        _isRestoringSettings = true;
        combo.Items.Clear();

        var voiceList = _voiceManager.GetVoicesForLanguage(langFamily);

        // Track if we've added a separator between lang voices and other installed voices
        bool addedLangVoices = false;
        bool addedSeparator = false;
        bool addedPiperHeader = false;

        void AddHeader(string text) => combo.Items.Add(new ComboBoxItem
        {
            Content = text,
            IsEnabled = false,
            Foreground = new SolidColorBrush(Color.FromArgb(0x60, 0xFF, 0xFF, 0xFF)),
            FontStyle = FontStyles.Italic
        });

        foreach (var vli in voiceList)
        {
            bool builtIn = SpeechEngine.IsSupertonic(vli.Info.Id);
            var isCurrentLang = vli.Info.Family == langFamily || builtIn;

            // The Piper voices of this language come after Supertonic's, under a header of their own
            if (!builtIn && vli.Info.Family == langFamily && addedLangVoices && !addedPiperHeader)
            {
                AddHeader(L.Get("ui.voice.piper_header"));
                addedPiperHeader = true;
            }
            if (isCurrentLang) addedLangVoices = true;

            // Add separator before "other" voices
            if (!isCurrentLang && addedLangVoices && !addedSeparator)
            {
                AddHeader(L.Get("ui.lang.other_installed"));
                addedSeparator = true;
            }

            var qualityLabel = vli.Info.Quality switch
            {
                "high" => " [HQ]",
                "low" => " [LQ]",
                "x_low" => " [XLQ]",
                _ => ""
            };

            var statusPrefix = vli.IsInstalled ? "" : "⬇ ";
            var displayName = $"{statusPrefix}{VoiceDisplayName(vli.Info)}{qualityLabel}";
            if (!isCurrentLang && vli.Info.Language != "Custom")
                displayName += $" ({vli.Info.Language})";

            combo.Items.Add(new ComboBoxItem
            {
                Content = displayName,
                Tag = VoiceTag(vli.Info.Id),
                Foreground = new SolidColorBrush(vli.IsInstalled
                    ? Color.FromRgb(0xFF, 0xFF, 0xFF)
                    : Color.FromArgb(0xA0, 0xFF, 0xFF, 0xFF)),
                FontStyle = vli.IsInstalled ? FontStyles.Normal : FontStyles.Italic
            });
        }

        SelectVoiceInCombo(combo, currentModel);
        _isRestoringSettings = false;
    }

    private void SelectVoiceInCombo(System.Windows.Controls.ComboBox combo, string modelFile)
    {
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is System.Windows.Controls.ComboBoxItem item && (string)item.Tag == modelFile)
            {
                combo.SelectedIndex = i;
                return;
            }
        }
        if (combo.Items.Count > 0) combo.SelectedIndex = 0;
    }

    /// <summary>
    /// Haalt de huidige stem per coach op uit de TTS service (niet meer uit combo's).
    /// </summary>
    private Dictionary<string, CoachVoiceConfig> GetCurrentCoachVoices()
    {
        var voices = new Dictionary<string, CoachVoiceConfig>();
        foreach (var key in new[] { "Jack", "Carlo", "Fred" })
        {
            if (_ttsService.Voices.TryGetValue(key, out var s))
                voices[key] = new CoachVoiceConfig { ModelFile = s.ModelFile, Speed = s.Speed, Pitch = s.Pitch };
        }
        return voices;
    }

    #endregion

    #region Language & Voice Management

    /// <summary>The languages the server has a language pack for (translations it can update between releases).</summary>
    private static readonly HashSet<string> ServerPackLanguages = new() { "nl", "de", "fr", "es", "it" };

    /// <summary>
    /// Initialize the language pack manager and populate the language selector.
    /// Called during startup after LoadVoiceSettings().
    /// </summary>
    private void InitializeLanguagePacks()
    {
        _langPackManager = new LanguagePackManager();
        _langPackManager.OnDiagnostic += msg => LogAction("LangPack", msg);

        // Determine user data path
        string userDataPath;
        if (_apiClient.IsLoggedIn && !string.IsNullOrEmpty(_apiClient.Username))
            userDataPath = IOPath.Combine(_pitcrewFolder, "Users",
                UserFolders.FolderName(_apiClient.Username, IOPath.Combine(_pitcrewFolder, "Users")), "Data");
        else
            userDataPath = IOPath.Combine(_pitcrewFolder, "Data");

        _langPackManager.Initialize(userDataPath);
        _coachingEngine.SetLanguagePackManager(_langPackManager);

        // Populate language ComboBox
        _isRestoringSettings = true;
        CoachingLangCombo.Items.Clear();
        var langs = new[] { ("en", L.Get("ui.lang.english")), ("nl", L.Get("ui.lang.dutch")), ("de", L.Get("ui.lang.german")), ("fr", L.Get("ui.lang.french")), ("es", L.Get("ui.lang.spanish")), ("it", L.Get("ui.lang.italian")), ("pl", L.Get("ui.lang.polish")), ("ko", L.Get("ui.lang.korean")), ("ru", L.Get("ui.lang.russian")), ("pt", L.Get("ui.lang.portuguese")), ("ja", L.Get("ui.lang.japanese")) };
        foreach (var (code, name) in langs)
        {
            var item = new ComboBoxItem { Content = name, Tag = code };
            CoachingLangCombo.Items.Add(item);
        }

        // Restore saved coaching language (or detect from voice)
        string savedLang = _localStore.GetCoachSetting("coaching_lang") ?? "en";
        // es-ar (Argentine Spanish) was a 0.8.4 pre-release language, replaced by Brazilian Portuguese: back to Spanish
        if (savedLang == "es-ar") { savedLang = "es"; _localStore.SaveCoachSetting("coaching_lang", "es"); }
        _langPackManager.SetLanguage(savedLang);
        LocalizationService.Instance.SetLanguage(savedLang);
        // The coach's text is built into the app, so it follows the saved language with or without a pack.
        _responseManager.SetLanguage(savedLang);
        _ttsService.Language = savedLang;
        MoveToPiperDefaultsOnce(savedLang);
        LoadCustomPromptsForLanguage(savedLang);
        // The coach lines: the user's own and PitCrew's server updates on top of the built-in ones
        LoadCoachTexts();
        _ = RefreshCoachTextsFromServerAsync(savedLang);
        LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;
        LocalizationService.Instance.LanguageChanged += OnLanguageChanged;
        LogAction("LangPack", $"Restored coaching language: {savedLang}");

        // Select the right item
        for (int i = 0; i < CoachingLangCombo.Items.Count; i++)
        {
            if (CoachingLangCombo.Items[i] is ComboBoxItem ci && (string)ci.Tag == savedLang)
            {
                CoachingLangCombo.SelectedIndex = i;
                break;
            }
        }
        _isRestoringSettings = false;

        // Load cached language pack if non-English
        if (savedLang != "en")
        {
            if (_langPackManager.LoadCachedPack(savedLang, _localStore))
            {
                _responseManager.SetLanguage(savedLang);
                var localTranslations = _localStore.GetTranslations(savedLang);
                _responseManager.LoadTranslations(savedLang, localTranslations);
                LogAction("LangPack", $"Loaded cached {savedLang} pack ({localTranslations.Count} translations)");

                // Always refresh from server at startup to pick up new coaches/updates
                if (_apiClient.IsLoggedIn)
                {
                    _ = RedownloadTranslationsAsync(savedLang);
                }
            }
            else
            {
                LogAction("LangPack", $"No cached pack for {savedLang}, using English fallback");
            }
        }

        // Update status display
        UpdateLangUI();
    }

    /// <summary>
    /// Handle coaching language selection change.
    /// </summary>
    private void CoachingLang_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_isRestoringSettings) return;
        if (CoachingLangCombo.SelectedItem is not ComboBoxItem selected) return;

        var lang = (string)selected.Tag;
        LogAction("LangPack", $"User selected language: {lang}");

        // Save selection immediately
        _localStore.SaveCoachSetting("coaching_lang", lang);

        // The interface, the coach's text and the voices (Supertonic speaks every language) are built into the app, so
        // choosing a language switches them at once. The language pack (server translations) is a download on top of
        // that, not a condition for it. (This used to switch nothing until a voice and the pack were installed.)
        _langPackManager?.SetLanguage(lang);
        LocalizationService.Instance.SetLanguage(lang);
        _responseManager.SetLanguage(lang);
        LoadCustomPromptsForLanguage(lang);
        ApplyVoiceForLanguage(lang);
        _ = RefreshCoachTextsFromServerAsync(lang);

        if (lang == "en")
        {
            UpdateLangUI();
            return;
        }

        var packInstalled = _langPackManager?.HasPack(lang, _localStore) == true;

        if (packInstalled)
        {
            // The pack is laid over the built-in text; refresh it from the server in the background.
            var localTranslations = _localStore.GetTranslations(lang);
            _responseManager.LoadTranslations(lang, localTranslations);
            LogAction("LangPack", $"Switched to {lang} ({localTranslations.Count} cached translations)");

            if (_apiClient.IsLoggedIn)
            {
                _ = RedownloadTranslationsAsync(lang);
            }
        }
        else
        {
            LogAction("LangPack", $"Switched to {lang}: built-in text (no pack installed)");
        }

        UpdateLangUI();
    }

    /// <summary>
    /// Re-download translations from the server when local cache is empty/stale.
    /// </summary>
    private async Task RedownloadTranslationsAsync(string lang)
    {
        try
        {
            Dispatcher.Invoke(() => LangStatusText.Text = L.Get("ui.lang.fetching_translations", lang));
            var packOk = await _langPackManager!.DownloadPackAsync(
                lang, _apiClient, _localStore, null, CancellationToken.None);
            if (packOk)
            {
                var translations = _localStore.GetTranslations(lang);
                _responseManager.LoadTranslations(lang, translations);
                Dispatcher.Invoke(() => LangStatusText.Text = L.Get("ui.lang.translations_loaded", translations.Count));
                LogAction("LangPack", $"Re-downloaded {translations.Count} translations for {lang}");
            }
            else
            {
                Dispatcher.Invoke(() => LangStatusText.Text = L.Get("ui.lang.translations_failed"));
            }
        }
        catch (Exception ex)
        {
            Dispatcher.Invoke(() => LangStatusText.Text = L.Get("ui.lang.error", ex.Message));
        }
    }

    /// <summary>
    /// The coaches speak the language now: Supertonic voices go along (they speak every language), a Piper voice of
    /// another language gives way to the coach's own Supertonic voice (a Dutch voice reading French is no help).
    /// </summary>
    // async void: alles opvangen. Een schrijffout op ai_settings.json - schijf
    // vol, bestand in gebruik - zou anders de hele app neerhalen.
    private async void ApplyVoiceForLanguage(string lang)
    {
        try
        {
            _ttsService.Language = lang;

            bool changed = false;
            foreach (var coach in new[] { "Jack", "Carlo", "Fred" })
            {
                if (!_ttsService.Voices.TryGetValue(coach, out var settings)) continue;
                string preferred = TtsService.PreferredVoiceFor(coach, lang);
                if (SpeechEngine.IsSupertonic(settings.ModelFile))
                {
                    // A Supertonic voice speaks every language; only PitCrew's own one moves to the language's Piper voice.
                    if (!TtsService.IsAppDefaultVoice(coach, settings.ModelFile) || SpeechEngine.IsSupertonic(preferred)) continue;
                }
                else if (settings.ModelFile.StartsWith(TtsService.LanguageFamily(lang) + "_", StringComparison.OrdinalIgnoreCase)) continue;
                _ttsService.SetCoachVoice(coach, preferred, settings.Speed);
                _ttsService.Voices[coach].Pitch = settings.Pitch;
                changed = true;
            }
            _ = DownloadMissingCoachVoicesAsync();
            if (!changed) return;

            // Save to ai_settings.json (GetCurrentCoachVoices picks up the just-set voices)
            var coachVoices = GetCurrentCoachVoices();
            await _aiChatService.SaveSettingsAsync(_aiSettingsPath, coachVoices);

            // Refresh per-coach combo if visible
            if (_currentCoachSubTab == 2) LoadCoachTtsVoice();
        }
        catch (Exception ex)
        {
            LogAction("ApplyVoiceForLanguageError", ex.Message);
        }
    }

    /// <summary>
    /// Install the language pack for the selected language (the voices are built in).
    /// </summary>
    private async void LangInstall_Click(object sender, RoutedEventArgs e)
    {
        if (CoachingLangCombo.SelectedItem is not ComboBoxItem selected) return;
        var lang = (string)selected.Tag;

        if (lang == "en") return; // English is built-in

        if (_langPackManager == null)
        {
            LangStatusText.Text = L.Get("ui.lang.manager_not_started");
            return;
        }

        LangInstallBtn.IsEnabled = false;
        LangDeleteBtn.Visibility = Visibility.Collapsed;
        LangProgress.Visibility = Visibility.Visible;
        LangProgress.Value = 0;

        _langPackDownloadCts = new CancellationTokenSource();

        try
        {
            // Always download/update language pack when user clicks install
            if (!_apiClient.IsLoggedIn)
            {
                LangStatusText.Text = L.Get("ui.lang.login_for_pack");
                ApplyVoiceForLanguage(lang);
                return;
            }

            {
                LangStatusText.Text = L.Get("ui.lang.downloading_pack");
                var packProgress = new Progress<(int percent, string status)>(p =>
                {
                    Dispatcher.Invoke(() =>
                    {
                        LangProgress.Value = p.percent;
                        LangStatusText.Text = p.status;
                    });
                });

                var packOk = await _langPackManager.DownloadPackAsync(
                    lang, _apiClient, _localStore, packProgress, _langPackDownloadCts.Token);

                if (!packOk)
                {
                    LangStatusText.Text = L.Get("ui.lang.pack_download_failed");
                    // The voices are built in: the coaches speak the language anyway
                    ApplyVoiceForLanguage(lang);
                    return;
                }
                LogAction("LangPack", $"Language pack {lang} downloaded/updated");
            }

            // Activate everything
            ApplyVoiceForLanguage(lang);
            _langPackManager.SetLanguage(lang);
            LocalizationService.Instance.SetLanguage(lang);
            _responseManager.SetLanguage(lang);
            _responseManager.LoadTranslations(lang, _localStore.GetTranslations(lang));

            LangStatusText.Text = L.Get("ui.lang.activated", GetLanguageDisplayName(lang));
            ShowChat(L.Get("ui.lang.switched", GetLanguageDisplayName(lang)));
            LogAction("LangPack", $"Installed and activated {lang}");
        }
        catch (OperationCanceledException)
        {
            LangStatusText.Text = L.Get("ui.lang.install_cancelled");
        }
        catch (Exception ex)
        {
            LangStatusText.Text = L.Get("ui.lang.error", ex.Message);
            LogAction("LangPack", $"Install error: {ex.Message}");
        }
        finally
        {
            LangProgress.Visibility = Visibility.Collapsed;
            _langPackDownloadCts = null;
            UpdateLangUI();
        }
    }

    /// <summary>
    /// Delete the language pack for the selected language.
    /// </summary>
    private void LangDelete_Click(object sender, RoutedEventArgs e)
    {
        if (CoachingLangCombo.SelectedItem is not ComboBoxItem selected) return;
        var lang = (string)selected.Tag;
        if (lang == "en") return;

        var result = MessageBox.Show(
            L.Get("ui.lang.delete_confirm", GetLanguageDisplayName(lang)),
            L.Get("ui.lang.delete_title"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (result != MessageBoxResult.Yes) return;

        // Delete language pack
        _langPackManager?.DeletePack(lang, _localStore);

        // The language itself stays: the interface, the coach's text and the voices are built into the app. Only what
        // was downloaded goes: the pack's translations leave memory (the built-in text shows again). A Piper voice the
        // user downloaded for a coach stays; it goes in the coach's voice list.
        _responseManager.LoadTranslations(lang, new());
        _langPackManager?.SetLanguage(lang);

        LangStatusText.Text = L.Get("ui.lang.deleted_kept", GetLanguageDisplayName(lang));
        LogAction("LangPack", $"Deleted {lang} pack, language stays");
        UpdateLangUI();
    }

    /// <summary>
    /// Import a custom Piper ONNX voice model.
    /// </summary>
    private void CustomVoice_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = L.Get("ui.lang.select_voice_file"),
            Filter = "Piper ONNX Models (*.onnx)|*.onnx",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
        };

        if (dialog.ShowDialog() != true) return;

        var sourcePath = dialog.FileName;
        var fileName = IOPath.GetFileName(sourcePath);

        // Copied into the user's voices folder and converted for the engine; it needs its .onnx.json next to it
        if (_voiceManager.ImportVoice(sourcePath, out var voiceId))
        {
            CustomVoiceStatus.Text = L.Get("ui.lang.voice_imported", voiceId);
            LogAction("CustomVoice", $"Imported {fileName}");

            // Refresh per-coach voice combo
            if (_currentCoachSubTab == 2) LoadCoachTtsVoice();
        }
        else
        {
            CustomVoiceStatus.Text = L.Get("ui.voice.import_unusable", _voiceManager.LastError);
            LogAction("CustomVoice", $"Import of {fileName} refused: {_voiceManager.LastError}");
        }
    }

    /// <summary>
    /// Update the language UI elements (voice info, pack status, install/delete buttons).
    /// </summary>
    private void UpdateLangUI()
    {
        Dispatcher.Invoke(() =>
        {
            if (CoachingLangCombo.SelectedItem is not ComboBoxItem selected) return;
            var lang = (string)selected.Tag;

            // The voices are built in and speak every language (Supertonic)
            LangVoiceInfo.Text = L.Get("ui.lang.voice_default");

            if (lang == "en")
            {
                LangPackStatusInfo.Text = L.Get("ui.lang.english_default");
                LangInstallBtn.Visibility = Visibility.Collapsed;
                LangDeleteBtn.Visibility = Visibility.Collapsed;
                LangStatusText.Text = "";
                return;
            }

            // The server has packs for these; the languages added later (Polish, Korean) are complete in the app
            if (!ServerPackLanguages.Contains(lang))
            {
                LangPackStatusInfo.Text = L.Get("ui.lang.pack_builtin");
                LangInstallBtn.Visibility = Visibility.Collapsed;
                LangDeleteBtn.Visibility = _langPackManager?.HasPack(lang, _localStore) == true ? Visibility.Visible : Visibility.Collapsed;
                return;
            }

            var packInstalled = _langPackManager?.HasPack(lang, _localStore) == true;

            // Pack status
            if (packInstalled)
            {
                var cached = _langPackManager!.GetCachedPacks(_localStore);
                var pack = cached.FirstOrDefault(p => p.Lang == lang);
                LangPackStatusInfo.Text = pack.Lang != null
                    ? L.Get("ui.lang.pack_installed_detail", pack.Version, pack.AudioCount)
                    : L.Get("ui.lang.pack_installed");
            }
            else
            {
                LangPackStatusInfo.Text = L.Get("ui.lang.pack_not_installed");
            }

            // Buttons
            if (packInstalled)
            {
                LangInstallBtn.Visibility = Visibility.Collapsed;
                LangDeleteBtn.Visibility = Visibility.Visible;
            }
            else
            {
                LangInstallBtn.Visibility = Visibility.Visible;
                LangInstallBtn.IsEnabled = true;
                LangInstallBtn.Content = L.Get("ui.lang.download_pack");
                LangDeleteBtn.Visibility = Visibility.Collapsed;
            }
        });
    }

    /// <summary>
    /// Called when the language changes. Updates key UI elements.
    /// </summary>
    private void OnLanguageChanged(string newLang)
    {
        Dispatcher.Invoke(() =>
        {
            // Update language-dependent UI elements
            // This is a minimal set; ideally all UI text should go through L.Get()
            LocalizeAiSettingsPanel();
            LocalizeBugReportUi();
            UpdateLangUI();
            RefreshLocalizedLabels();
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(FitFullWidth));   // the HUD's words have another width
            LogAction("LanguageChange", $"UI updated for {newLang}");
        });
    }

    /// <summary>
    /// The XAML texts follow a language change by themselves (see Loc.cs). These labels are put on a control from
    /// code, at a moment of their own, so a language change has to set them again.
    /// </summary>
    private void RefreshLocalizedLabels()
    {
        try
        {
            if (_apiClient.IsLoggedIn && !string.IsNullOrEmpty(_apiClient.Username))
            {
                LoggedInText.Text = L.Get("ui.account.logged_in_as", _apiClient.Username);
                ExportMyDataButton.Content = L.Get("ui.account.export_button");
                DeleteAccountButton.Content = L.Get("ui.account.delete_button");
                DashWelcomeText.Text = L.Get("ui.dashboard.welcome", _apiClient.Username);
            }
            else if (DashWelcomeText.Text != null && DashWelcomeText.Text.Length > 0)
            {
                DashWelcomeText.Text = L.Get("ui.dashboard.offline_title");
                DashSubText.Text = L.Get("ui.dashboard.offline_sub");
            }
            UpdateSettingsInfo();
            RelabelHudModes();
            ShowTalkBackStatus();
            ApplyWakeWord();   // talking back may not understand the new language (MainWindow.WakeWord)
        }
        catch (Exception ex)
        {
            LogAction("RefreshLocalizedLabelsError", ex.Message);
        }
    }

    /// <summary>
    /// The name of a language in that language itself ("Nederlands", "Deutsch", ...), so it can be found from any language.
    /// </summary>
    private string GetLanguageDisplayName(string lang)
    {
        return lang switch
        {
            "nl" => L.Get("ui.lang.dutch"),
            "de" => L.Get("ui.lang.german"),
            "fr" => L.Get("ui.lang.french"),
            "es" => L.Get("ui.lang.spanish"),
            "it" => L.Get("ui.lang.italian"),
            "pl" => L.Get("ui.lang.polish"),
            "ko" => L.Get("ui.lang.korean"),
            "ru" => L.Get("ui.lang.russian"),
            "pt" => L.Get("ui.lang.portuguese"),
            "ja" => L.Get("ui.lang.japanese"),
            "en" => L.Get("ui.lang.english"),
            _ => lang
        };
    }

    #endregion

    /// <summary>The link next to the version number: the website in the default browser.</summary>
    private void WebsiteLink_RequestNavigate(object sender, System.Windows.Navigation.RequestNavigateEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
            LogAction("WebsiteLink", e.Uri.AbsoluteUri);
        }
        catch (Exception ex)
        {
            LogAction("WebsiteLinkError", ex.Message);
        }
        e.Handled = true;
    }

    #region Ratings

    // The ratings keep themselves up to date; there is no button for it any more. The server changes them only when it
    // analyses a session, and every sync asks it to analyse whatever is waiting (PerformSyncCoreAsync), then loads them.
    // On top of that they are fetched when the Account tab opens and every five minutes while logged in, so a change from
    // another PC or the website shows as well. Only fetched there, never analysed: two analysis runs at the same time could
    // count a session's XP twice.
    private readonly DispatcherTimer _ratingsTimer = new() { Interval = TimeSpan.FromMinutes(5) };
    private DateTime _lastRatingsFetch = DateTime.MinValue;
    private bool _ratingsFetching;

    private async Task RefreshRatingsAsync(bool evenIfRecent = false)
    {
        if (!_apiClient.IsLoggedIn || _ratingsFetching || _syncInProgress) return;
        if (!evenIfRecent && (DateTime.Now - _lastRatingsFetch).TotalSeconds < 30) return;
        _ratingsFetching = true;
        try
        {
            await LoadRatingsAsync();
        }
        catch (Exception ex)
        {
            LogAction("RatingsRefreshError", ex.Message);
        }
        finally
        {
            _ratingsFetching = false;
        }
    }

    private async Task LoadRatingsAsync()
    {
        _lastRatingsFetch = DateTime.Now;
        // Try server first
        if (_apiClient.IsLoggedIn)
        {
            var ratings = await _apiClient.GetRatingsAsync();
            if (ratings != null)
            {
                UpdateRatingsUI(ratings);
                return;
            }
        }

        // Fallback: local ratings
        try
        {
            var localCalc = new LocalRatingCalculator(_localStore);
            var local = localCalc.GetCurrentRatings();
            if (local != null && local.SessionsCompleted > 0)
            {
                var fallback = new DriverRatings
                {
                    SafetyRating = (decimal)local.SafetyRating,
                    SafetyClass = local.SafetyClass,
                    TotalXp = local.TotalXp,
                    XpLevel = local.XpLevel,
                    SessionsCompleted = local.SessionsCompleted,
                    TotalLaps = local.TotalLaps,
                    TotalDriveTimeHours = (decimal)local.TotalDriveTimeHours,
                    TracksDriven = local.TracksDriven,
                    CarsDriven = local.CarsDriven
                };
                UpdateRatingsUI(fallback);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Ratings] Local fallback error: {ex.Message}");
        }
    }

    private void UpdateRatingsUI(DriverRatings r)
    {
        // Account tab - detailed
        RatingsPanel.Visibility = Visibility.Visible;
        SafetyRatingText.Text = $"{r.SafetyRating:F2}";
        SafetyClassText.Text = $"[{r.SafetyClass}]";
        XpText.Text = $"{r.TotalXp:N0}";
        XpLevelText.Text = r.XpLevel;
        StatsText.Text = L.Get("ui.ratings.stats", r.SessionsCompleted, r.TotalLaps, r.TracksDriven, r.CarsDriven);

        // HUD badge - compact
        HudRatingBadge.Visibility = Visibility.Visible;
        HudSafetyBadge.Text = $"🛡{r.SafetyClass}";
        HudXpBadge.Text = $"⭐{FormatXpShort(r.TotalXp)}";

        // Color safety class
        var safetyColor = r.SafetyClass switch
        {
            "S" => "#FFD700",  // Gold
            "A" => "#4ECDC4",  // Teal
            "B" => "#FFFFFF",  // White
            "C" => "#FFD93D",  // Yellow
            "D" => "#FF6B6B",  // Red
            _ => "#FFFFFF"
        };
        SafetyClassText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(safetyColor));
        HudSafetyBadge.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(safetyColor));
    }

    private static string FormatXpShort(int xp)
    {
        if (xp >= 10000) return $"{xp / 1000}K";
        if (xp >= 1000) return $"{xp / 1000.0:F1}K";
        return xp.ToString();
    }

    #endregion

    #region Auto-Update

    private async Task CheckForUpdateAsync()
    {
        try
        {
            var updateInfo = await _apiClient.CheckForUpdateAsync();
            if (updateInfo == null || !updateInfo.UpdateAvailable) return;
            
            var message = L.Get("ui.update.new_version", updateInfo.LatestVersion, updateInfo.ClientVersion);

            if (!string.IsNullOrEmpty(updateInfo.ReleaseNotes))
                message += $"\n\n{updateInfo.ReleaseNotes}";

            if (updateInfo.Mandatory)
                message += L.Get("ui.update.mandatory");

            message += L.Get("ui.update.ask_install");
            
            var result = MessageBox.Show(message, L.Get("ui.update.title"),
                updateInfo.Mandatory ? MessageBoxButton.OK : MessageBoxButton.YesNo,
                MessageBoxImage.Information);
            
            if (result == MessageBoxResult.Yes || result == MessageBoxResult.OK)
            {
                await DownloadAndInstallUpdateAsync(updateInfo);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Update] Check failed: {ex.Message}");
        }
    }

    private async Task DownloadAndInstallUpdateAsync(UpdateInfo updateInfo)
    {
        if (string.IsNullOrEmpty(updateInfo.DownloadUrl) || string.IsNullOrEmpty(updateInfo.Filename))
            return;
        
        if (!UpdateDownloadPolicy.IsSha256(updateInfo.Sha256))
        {
            ShowChat(L.Get("ui.update.manual_download"));
            if (UpdateDownloadPolicy.IsTrustedUrl(updateInfo.DownloadUrl))
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(updateInfo.DownloadUrl) { UseShellExecute = true });
            return;
        }

        ShowChat(L.Get("ui.update.downloading", updateInfo.LatestVersion));
        
        var filePath = await _apiClient.DownloadUpdateAsync(
            updateInfo.DownloadUrl,
            updateInfo.Filename,
            progress => Dispatcher.Invoke(() => ShowChat(L.Get("ui.update.download_progress", progress))),
            expectedSha256: updateInfo.Sha256
        );
        
        if (filePath != null && File.Exists(filePath))
        {
            ShowChat(L.Get("ui.update.download_complete"));
            
            // Start MSI installer and close app
            var process = new System.Diagnostics.Process
            {
                StartInfo = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "msiexec",
                    Arguments = $"/i \"{filePath}\"",
                    UseShellExecute = true
                }
            };
            process.Start();
            
            // Close the app so the installer can replace files
            Application.Current.Shutdown();
        }
        else
        {
            ShowChat(L.Get("ui.update.download_failed"));
        }
    }

    #endregion

    #region Coach Beheer

    // Coach Beheer state
    private string _currentCoachPersona = "jack";
    private int _currentCoachSubTab = 2; // 0 = Prompt, 1 = Responses, 2 = TTS voice (shown first)
    private string _currentResponseLang = "nl";
    private bool _responseLangPicked;   // chosen in the editor this run; until then the editor shows the coaching language
    private string _currentPromptLang = "nl";
    private readonly Dictionary<string, string> _coachPrompts = new();

    // Response categories per persona (mirrors server COACH_RESPONSE_CATEGORIES)
    /// <summary>
    /// Returns all trigger types for a persona, sourced from ResponseManager.
    /// This ensures the UI always shows every category that has default responses.
    /// </summary>
    private string[] GetCoachResponseCategories(string persona)
    {
        var coachName = PersonaToCoachName(persona);
        var triggerTypes = _responseManager.GetTriggerTypes(coachName);
        // Triggers no code fires any more: editing their lines did nothing (8 October, "Corner Gear Too Low").
        return triggerTypes.Where(t => !UnusedTriggers.Contains(t)).ToArray();
    }

    /// <summary>
    /// Triggers in coaching_responses.json that no code says any more (audit of 8 October 2026: every trigger name against
    /// the C# code, with the names built from "_at", "_ed", "carlo_", "cc_diag_" etc. counted as used). Kept in the file for
    /// the server and other languages; left out of the editor. Wire one up again and take it off this list.
    /// </summary>
    private static readonly HashSet<string> UnusedTriggers = new(StringComparer.Ordinal)
    {
        // Jack: the corner coach before cc_* (CornerCoach) replaced it
        "corner_focus", "corner_improved", "corner_braking_early", "corner_trail_braking", "corner_late_throttle",
        "corner_inconsistent_speed", "session_phase_late", "corner_approaching_brake_early", "corner_approaching_trail",
        "corner_approaching_throttle", "corner_approaching_general", "corner_gear_too_high", "corner_gear_too_low",
        "corner_approaching_gear", "corner_exit_speed_improving", "corner_exit_speed_vs_best", "clean_driving", "rc_last_lap",
        // Carlo
        "oversteer_entry", "oversteer_exit", "understeer_entry", "understeer_exit", "fuel_strategy", "pit_recommendation",
        "tyre_compound_advice", "brake_temp_high", "tyre_temp_asymmetry", "tyre_management_good",
        // Fred and Ed: the commentary before RaceCommentary
        "flag_yellow_named", "flag_double_yellow_named", "session_start", "gap_closing", "pressure_behind", "overtake_battle",
        "weather_commentary", "session_end", "collision_major_ed", "collision_minor_ed", "wall_contact_major_ed",
        "wall_contact_minor_ed", "flag_yellow_ed", "flag_double_yellow_ed", "position_gained_ed", "position_lost_ed",
        "gap_closing_ed", "pressure_behind_ed", "overtake_battle_ed", "session_end_ed", "weather_change_ed", "clean_stint_ed",
        "fast_lap_ed", "improvement_ed", "incident_contact_ed", "incident_crash_ed",
    };

    /// <summary>
    /// Load coach data when Coach Beheer tab is opened
    /// </summary>
    private Task LoadCoachBeheerAsync()
    {
        LoadCoachDataFromLocal(_currentCoachPersona);
        return Task.CompletedTask;
    }

    private void CoachPersonaTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string persona)
        {
            // What the editor holds is kept first, for the coach it belongs to (MainWindow.AutoSave)
            SaveCoachPromptIfChanged();
            SaveCoachLinesIfChanged();
            _currentCoachPersona = persona;
            LogAction("CoachBeheer", $"Persona={persona}");

            // Update persona button styles
            var personaBtns = new[] { CoachPersonaJack, CoachPersonaCarlo, CoachPersonaFred };
            var activeBg = new SolidColorBrush(Color.FromArgb(0x40, 0x4E, 0xCD, 0xC4));
            var inactiveBg = new SolidColorBrush(Color.FromArgb(0x15, 0xFF, 0xFF, 0xFF));

            foreach (var b in personaBtns)
                b.Background = inactiveBg;
            btn.Background = activeBg;

            LoadCoachDataFromLocal(persona);
        }
    }

    private void CoachSubTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tagStr && int.TryParse(tagStr, out int subTab))
        {
            SaveCoachPromptIfChanged();
            SaveCoachLinesIfChanged();
            _currentCoachSubTab = subTab;
            var tabName = subTab switch { 0 => "Prompt", 1 => "Responses", 2 => "TTS", 3 => "Proposals", _ => "?" };
            LogAction("CoachBeheerSub", tabName);

            // Toggle sub-tab visibility
            CoachPromptPanel.Visibility = subTab == 0 ? Visibility.Visible : Visibility.Collapsed;
            CoachResponsesPanel.Visibility = subTab == 1 ? Visibility.Visible : Visibility.Collapsed;
            CoachTtsPanel.Visibility = subTab == 2 ? Visibility.Visible : Visibility.Collapsed;
            CoachProposalsPanel.Visibility = subTab == 3 ? Visibility.Visible : Visibility.Collapsed;
            // The templates get room: six lines at a time was not workable (15 October)
            CoachSubScroll.MaxHeight = subTab is 1 or 3 ? 600 : 400;

            // Update sub-tab button styles
            var activeBg = new SolidColorBrush(Color.FromArgb(0x40, 0x4E, 0xCD, 0xC4));
            var inactiveBg = new SolidColorBrush(Color.FromArgb(0x15, 0xFF, 0xFF, 0xFF));
            CoachSubPrompt.Background = subTab == 0 ? activeBg : inactiveBg;
            CoachSubResponses.Background = subTab == 1 ? activeBg : inactiveBg;
            CoachSubTts.Background = subTab == 2 ? activeBg : inactiveBg;
            CoachSubProposals.Background = subTab == 3 ? activeBg : inactiveBg;

            if (subTab == 1)
            {
                if (!_responseLangPicked) _currentResponseLang = LocalizationService.Instance.CurrentLanguage;
                StyleResponseLangButtons();
                RenderResponses();
            }
            if (subTab == 2)
                LoadCoachTtsVoice();
            if (subTab == 3)
                RenderNightProposals();
            FitSettingsHeight();
        }
    }

    private async void CoachRespLang_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string lang)
        {
            SaveCoachLinesIfChanged();   // the lines on screen are the language before this one
            _currentResponseLang = lang;
            _responseLangPicked = true;
            LogAction("CoachBeheerLang", lang);
            StyleResponseLangButtons();

            // PitCrew's newer lines for this language, if the server has any (once per run)
            if (_apiClient.IsLoggedIn)
            {
                CoachBeheerStatus.Text = L.Get("ui.coach.loading_translations", lang);
                await RefreshCoachTextsFromServerAsync(lang);
                CoachBeheerStatus.Text = "";
            }

            RenderResponses();
        }
    }

    /// <summary>The editor's language buttons: the language being edited lit, the others dimmed.</summary>
    private void StyleResponseLangButtons()
    {
        var activeBg = new SolidColorBrush(Color.FromArgb(0x30, 0xE6, 0x39, 0x46));
        var dimmed = new SolidColorBrush(Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF));
        foreach (var b in new[] { RespLangNL, RespLangEN, RespLangDE, RespLangFR, RespLangES, RespLangIT, RespLangPL, RespLangKO, RespLangRU, RespLangPT, RespLangJA })
        {
            bool active = b.Tag as string == _currentResponseLang;
            b.Background = active ? activeBg : Brushes.Transparent;
            b.Foreground = active ? Brushes.White : dimmed;
            b.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    private void CoachPromptLang_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string lang) return;

        // Save current prompt before switching language
        SaveCoachPromptIfChanged();
        SaveCurrentPromptToCache();

        _currentPromptLang = lang;

        // Update button styling
        var langButtons = new[] { PromptLangNL, PromptLangEN, PromptLangDE, PromptLangFR, PromptLangES, PromptLangIT, PromptLangPL, PromptLangKO, PromptLangRU, PromptLangPT, PromptLangJA };
        foreach (var b in langButtons)
        {
            if (b.Tag is string t && t == lang)
            {
                b.Background = new SolidColorBrush(Color.FromArgb(0x30, 0xE6, 0x39, 0x46));
                b.Foreground = new SolidColorBrush(Colors.White);
                b.FontWeight = FontWeights.SemiBold;
            }
            else
            {
                b.Background = new SolidColorBrush(Colors.Transparent);
                b.Foreground = new SolidColorBrush(Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF));
                b.FontWeight = FontWeights.Normal;
            }
        }

        // Load prompt for selected language
        LoadPromptForLanguage(_currentCoachPersona, lang);
    }

    private void SaveCurrentPromptToCache()
    {
        var promptText = CoachPromptBox.Text ?? "";
        var personaKey = PersonaToCoachName(_currentCoachPersona);
        var defaultPrompt = _aiChatService.GetDefaultPrompt(personaKey, _currentPromptLang);

        // Only save if different from default
        var isCustom = promptText != defaultPrompt && !string.IsNullOrEmpty(promptText);
        var storageKey = _currentPromptLang == "nl"
            ? $"{_currentCoachPersona}_system_prompt"
            : $"{_currentCoachPersona}_system_prompt_{_currentPromptLang}";

        _coachPrompts[_currentCoachPersona + "_" + _currentPromptLang] = isCustom ? promptText : "";
        _localStore.SaveCoachSetting(storageKey, isCustom ? promptText : "");
    }

    private static string PromptStorageKey(string persona, string lang) =>
        lang == "nl" ? $"{persona}_system_prompt" : $"{persona}_system_prompt_{lang}";

    private void LoadCustomPromptsForLanguage(string lang)
    {
        foreach (var persona in new[] { "jack", "carlo", "fred" })
        {
            var customPrompt = _localStore.GetCoachSetting(PromptStorageKey(persona, lang)) ?? "";
            _aiChatService.SetCustomPrompt(PersonaToCoachName(persona), customPrompt);
        }
    }

    private void LoadPromptForLanguage(string persona, string lang)
    {
        var storageKey = lang == "nl"
            ? $"{persona}_system_prompt"
            : $"{persona}_system_prompt_{lang}";

        var customPrompt = _localStore.GetCoachSetting(storageKey) ?? "";
        var personaKey = PersonaToCoachName(persona);
        var defaultPrompt = _aiChatService.GetDefaultPrompt(personaKey, lang);

        if (string.IsNullOrEmpty(customPrompt))
        {
            CoachPromptBox.Text = defaultPrompt;
            CoachPromptSource.Text = string.IsNullOrEmpty(defaultPrompt)
                ? L.Get("ui.coach.prompt_source_none", lang.ToUpper())
                : L.Get("ui.coach.prompt_source_default", lang.ToUpper());
        }
        else
        {
            CoachPromptBox.Text = customPrompt;
            CoachPromptSource.Text = L.Get("ui.coach.prompt_source_custom", lang.ToUpper());
        }
        CoachPromptCharCount.Text = L.Get("ui.coach.char_count", CoachPromptBox.Text.Length);
        _coachPromptShown = (persona, lang, CoachPromptBox.Text);
    }

    /// <summary>The prompt the box was filled with, for which coach and language: only a change from it is saved (an editor
    /// never opened has an empty box, and that is not an emptied prompt).</summary>
    private (string Persona, string Lang, string Text)? _coachPromptShown;

    private void CoachPromptBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (CoachPromptCharCount == null) return; // XAML-load guard
        CoachPromptCharCount.Text = L.Get("ui.coach.char_count", CoachPromptBox.Text.Length);
    }

    private void CoachPromptReset_Click(object sender, RoutedEventArgs e)
    {
        var storageKey = _currentPromptLang == "nl"
            ? $"{_currentCoachPersona}_system_prompt"
            : $"{_currentCoachPersona}_system_prompt_{_currentPromptLang}";

        _coachPrompts[_currentCoachPersona + "_" + _currentPromptLang] = "";
        _localStore.SaveCoachSetting(storageKey, "");

        // Reload default prompt for current language
        LoadPromptForLanguage(_currentCoachPersona, _currentPromptLang);
        CoachSaveStatus.Text = L.Get("ui.coach.reset_default");
    }

    /// <summary>
    /// The prompt in the editor, kept when it is left (MainWindow.AutoSave): the user's own when it differs from the default,
    /// and given to the AI. Nothing when it is as saved.
    /// </summary>
    private void SaveCoachPromptIfChanged()
    {
        if (CoachPromptBox == null || !_localStore.IsInitialized) return;
        if (_coachPromptShown is not { } shown || shown.Persona != _currentCoachPersona || shown.Lang != _currentPromptLang
            || shown.Text == (CoachPromptBox.Text ?? "")) return;
        try
        {
            var promptText = CoachPromptBox.Text ?? "";
            _coachPromptShown = (_currentCoachPersona, _currentPromptLang, promptText);
            var personaKey = PersonaToCoachName(_currentCoachPersona);
            var defaultPrompt = _aiChatService.GetDefaultPrompt(personaKey, _currentPromptLang);

            // Only save as custom if different from default
            var isCustom = promptText != defaultPrompt && !string.IsNullOrEmpty(promptText);
            var value = isCustom ? promptText : "";
            var storageKey = _currentPromptLang == "nl"
                ? $"{_currentCoachPersona}_system_prompt"
                : $"{_currentCoachPersona}_system_prompt_{_currentPromptLang}";
            if ((_localStore.GetCoachSetting(storageKey) ?? "") == value) return;
            _coachPrompts[_currentCoachPersona + "_" + _currentPromptLang] = value;
            _localStore.SaveCoachSetting(storageKey, value);

            // Push to LLM service (empty = revert to default)
            _aiChatService.SetCustomPrompt(personaKey, value);

            CoachPromptSource.Text = isCustom
                ? L.Get("ui.coach.prompt_source_custom", _currentPromptLang.ToUpper())
                : L.Get("ui.coach.prompt_source_default", _currentPromptLang.ToUpper());
            CoachSaveStatus.Text = L.Get("ui.coach.saved_local");
            LogAction("CoachBeheerSave", $"{_currentCoachPersona} prompt {_currentPromptLang}");
        }
        catch (Exception ex)
        {
            CoachSaveStatus.Text = L.Get("ui.coach.save_error", ex.Message);
        }
    }

    /// <summary>
    /// The lines in the editor, kept when a line is left or deleted (MainWindow.AutoSave): the triggers that differ from the
    /// default become the user's own, and the coach speaks them from now on. A new line also goes on the list the user can
    /// offer to PitCrew (Sync responses). Nothing when they are as saved; the editor is not rebuilt (the caret stays).
    /// </summary>
    private void SaveCoachLinesIfChanged()
    {
        if (_profileSwitching || _isRestoringSettings || _currentCoachSubTab != 1 || CoachResponsesContainer == null || !_localStore.IsInitialized) return;
        try
        {
            var coachName = PersonaToCoachName(_currentCoachPersona);
            var edits = CollectResponsesFromUi();
            var before = ReadUserCoachTexts(_currentCoachPersona).GetValueOrDefault(_currentResponseLang) ?? new();
            if (edits.Count == before.Count && edits.All(e => before.TryGetValue(e.Key, out var b) && b.SequenceEqual(e.Value))) return;
            var refused = SaveUserCoachTexts(_currentCoachPersona, _currentResponseLang, edits);
            foreach (var (trigger, lines) in edits.Where(e => !refused.Contains(e.Key)))
            {
                var known = (before.GetValueOrDefault(trigger) ?? new()).Concat(
                    _responseManager.DefaultTexts(_currentResponseLang, coachName, trigger) ?? Array.Empty<string>());
                foreach (var line in lines.Except(known))
                    _localStore.SaveCustomResponse(coachName, trigger, _currentResponseLang, line);
            }
            LogAction("CoachTexts", $"{_currentCoachPersona}/{_currentResponseLang}: {edits.Count} own triggers" +
                                    (refused.Count > 0 ? $", refused {string.Join(", ", refused)}" : ""));
            CoachSaveStatus.Text = refused.Count > 0
                ? L.Get("ui.coach.responses_refused", string.Join(", ", refused))
                : L.Get("ui.coach.saved_local");
        }
        catch (Exception ex)
        {
            CoachSaveStatus.Text = L.Get("ui.coach.save_error", ex.Message);
        }
    }

    /// <summary>
    /// Load prompt + responses from local SQLite database
    /// </summary>
    private void LoadCoachDataFromLocal(string persona)
    {
        // Load prompt for current language
        LoadPromptForLanguage(persona, _currentPromptLang);

        // Show responses (the coach's lines are in the ResponseManager) or TTS if sub-tab is active
        if (_currentCoachSubTab == 1)
            RenderResponses();
        if (_currentCoachSubTab == 2)
            LoadCoachTtsVoice();
        if (_currentCoachSubTab == 3)
            RenderNightProposals();
        else
            UpdateNightProposalsTabLabel();

        CoachBeheerStatus.Text = "";
    }

    /// <summary>
    /// Persona naam naar TTS key mapping (lowercase persona → capitalized coach name)
    /// </summary>
    private static string PersonaToCoachName(string persona) => persona switch
    {
        "jack" => "Jack",
        "carlo" => "Carlo",
        "fred" => "Fred",
        _ => "Jack"
    };

    /// <summary>
    /// Laadt de huidige stem voor de geselecteerde persona in het TTS sub-tab
    /// </summary>
    private void LoadCoachTtsVoice()
    {
        var coachName = PersonaToCoachName(_currentCoachPersona);
        CoachTtsPersonaLabel.Text = L.Get("ui.coach.choose_voice", coachName);

        // Get current coaching language to show relevant voices
        var langFamily = _localStore.GetCoachSetting("coaching_lang") ?? "en";

        var currentModel = _ttsService.Voices.ContainsKey(coachName)
            ? _ttsService.Voices[coachName].ModelFile
            : "";

        // Show ALL available voices for this language (installed + downloadable)
        PopulateVoiceComboAllLanguageVoices(CoachTtsVoiceCombo, langFamily, currentModel);

        // Load speed/pitch sliders for current coach
        _isRestoringSettings = true;
        if (_ttsService.Voices.TryGetValue(coachName, out var settings))
        {
            CoachTtsSpeedSlider.Value = settings.Speed * 100;
            CoachTtsSpeedText.Text = $"{(int)(settings.Speed * 100)}%";
            CoachTtsPitchSlider.Value = settings.Pitch * 100;
            CoachTtsPitchText.Text = $"{(int)(settings.Pitch * 100)}%";
        }
        else
        {
            CoachTtsSpeedSlider.Value = 100;
            CoachTtsSpeedText.Text = "100%";
            CoachTtsPitchSlider.Value = 100;
            CoachTtsPitchText.Text = "100%";
        }
        _isRestoringSettings = false;
    }

    /// <summary>
    /// Auto-save bij stemwijziging in Coach Beheer → TTS Stem sub-tab
    /// </summary>
    private async void CoachTtsVoice_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_isRestoringSettings) return;
        if (CoachTtsVoiceCombo.SelectedItem is not ComboBoxItem item) return;

        var coachName = PersonaToCoachName(_currentCoachPersona);
        var modelFile = (string)item.Tag;
        var voiceId = SpeechEngine.IsSupertonic(modelFile) ? modelFile : IOPath.GetFileNameWithoutExtension(modelFile);

        // Check if this voice is installed (Supertonic's always are)
        var isInstalled = _voiceManager.IsAvailable(voiceId);

        if (!isInstalled)
        {
            // Auto-download the voice
            CoachBeheerStatus.Text = L.Get("ui.coach.downloading_voice", voiceId);
            CoachTtsVoiceCombo.IsEnabled = false;
            CoachTtsTestBtn.IsEnabled = false;

            // Show progress via LangProgress if available
            LangProgress.Visibility = Visibility.Visible;
            LangProgress.Value = 0;

            var progress = new Progress<int>(p =>
            {
                Dispatcher.Invoke(() =>
                {
                    LangProgress.Value = p;
                    CoachBeheerStatus.Text = L.Get("ui.coach.downloading_voice_progress", p);
                });
            });

            var ok = await _voiceManager.DownloadVoiceAsync(voiceId, progress);

            LangProgress.Visibility = Visibility.Collapsed;
            CoachTtsVoiceCombo.IsEnabled = true;
            CoachTtsTestBtn.IsEnabled = true;

            if (!ok)
            {
                CoachBeheerStatus.Text = L.Get("ui.coach.download_failed");
                LogAction("VoiceDownload", $"Failed to download {voiceId}");
                // Revert to previous selection
                LoadCoachTtsVoice();
                return;
            }

            LogAction("VoiceDownload", $"Downloaded {voiceId} for {coachName}");

            // Refresh combo to update installed status
            var currentModel = modelFile;
            var langFamily = _localStore.GetCoachSetting("coaching_lang") ?? "en";
            _isRestoringSettings = true;
            PopulateVoiceComboAllLanguageVoices(CoachTtsVoiceCombo, langFamily, currentModel);
            _isRestoringSettings = false;
        }

        // Direct toepassen
        _ttsService.SetCoachVoice(coachName, modelFile);

        // Opslaan in ai_settings.json (GetCurrentCoachVoices already includes the just-set voice)
        var coachVoices = GetCurrentCoachVoices();
        await _aiChatService.SaveSettingsAsync(_aiSettingsPath, coachVoices);

        CoachBeheerStatus.Text = L.Get("ui.coach.voice_saved", coachName);
    }

    /// <summary>
    /// Test de geselecteerde stem voor de huidige persona
    /// </summary>
    private void CoachTtsTest_Click(object sender, RoutedEventArgs e)
    {
        var coachName = PersonaToCoachName(_currentCoachPersona);
        _ttsService.Speak(VoiceTestText(coachName), coachName);
    }

    /// <summary>
    /// What a coach says when a voice is tried out, in the app's language (ui.voice.test_*). This was a table with the five
    /// languages of the time in it; Polish and Korean were missing, so their voices read the English sentence.
    /// </summary>
    private static string VoiceTestText(string coachName) => coachName switch
    {
        "Carlo" => L.Get("ui.voice.test_carlo"),
        "Fred" => L.Get("ui.voice.test_fred"),
        _ => L.Get("ui.voice.test_jack"),
    };

    #region ElevenLabs & Custom API TTS

    private void TtsProvider_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string provider) return;

        _aiChatService.TtsProvider = provider;
        ApplyExternalVoice();
        ShowTtsProvider(provider);
        _ = _aiChatService.SaveSettingsAsync(_aiSettingsPath, GetCurrentCoachVoices());
    }

    /// <summary>The chosen TTS engine lit, its panel open and filled in (also at start: it showed Piper after every restart).</summary>
    private void ShowTtsProvider(string provider)
    {
        // Toggle cloud TTS panels (in AI tab)
        ElevenLabsPanel.Visibility = provider == "elevenlabs" ? Visibility.Visible : Visibility.Collapsed;
        CustomApiPanel.Visibility = provider == "customapi" ? Visibility.Visible : Visibility.Collapsed;

        // Update all 3 button styles
        var activeBg = new SolidColorBrush(Color.FromArgb(0x30, 0x4E, 0xCD, 0xC4));
        var inactiveBg = new SolidColorBrush(Colors.Transparent);
        var activeFg = new SolidColorBrush(Colors.White);
        var inactiveFg = new SolidColorBrush(Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF));

        TtsProviderPiper.Background = provider == "piper" ? activeBg : inactiveBg;
        TtsProviderPiper.Foreground = provider == "piper" ? activeFg : inactiveFg;
        TtsProviderElevenLabs.Background = provider == "elevenlabs" ? activeBg : inactiveBg;
        TtsProviderElevenLabs.Foreground = provider == "elevenlabs" ? activeFg : inactiveFg;
        TtsProviderCustomApi.Background = provider == "customapi" ? activeBg : inactiveBg;
        TtsProviderCustomApi.Foreground = provider == "customapi" ? activeFg : inactiveFg;

        // Restore provider-specific settings
        if (provider == "elevenlabs" && !string.IsNullOrEmpty(_aiChatService.ElevenLabsApiKey))
        {
            ElevenLabsApiKeyBox.Password = _aiChatService.ElevenLabsApiKey;
            _ = LoadElevenLabsVoicesAsync();
        }
        else if (provider == "customapi")
        {
            RestoreCustomApiSettings();
            _ = LoadCustomApiVoicesAsync();
        }
    }

    private void RestoreCustomApiSettings()
    {
        _isRestoringSettings = true;

        if (!string.IsNullOrEmpty(_aiChatService.CustomTtsApiUrl))
            CustomApiUrlBox.Text = _aiChatService.CustomTtsApiUrl;
        if (!string.IsNullOrEmpty(_aiChatService.CustomTtsApiKey))
            CustomApiKeyBox.Password = _aiChatService.CustomTtsApiKey;
        if (!string.IsNullOrEmpty(_aiChatService.CustomTtsModel))
            CustomApiModelBox.Text = _aiChatService.CustomTtsModel;

        // Select preset
        var preset = _aiChatService.CustomTtsPreset;
        foreach (ComboBoxItem item in CustomApiPresetCombo.Items)
        {
            if ((string)item.Tag == preset)
            {
                CustomApiPresetCombo.SelectedItem = item;
                break;
            }
        }

        foreach (var (coach, box) in CustomApiVoiceBoxes())
            box.Text = _aiChatService.CustomTtsVoices.GetValueOrDefault(coach, "");

        _isRestoringSettings = false;
    }

    private (string Coach, ComboBox Box)[] CustomApiVoiceBoxes() =>
        new[] { ("Jack", CustomApiVoiceJack), ("Carlo", CustomApiVoiceCarlo), ("Fred", CustomApiVoiceFred) };

    private int _customVoiceRequest;

    private void ClearCustomApiVoices()
    {
        _customVoiceRequest++;
        var wasRestoring = _isRestoringSettings;
        _isRestoringSettings = true;
        try
        {
            foreach (var (_, box) in CustomApiVoiceBoxes())
            {
                var current = box.Text;
                box.ItemsSource = null;
                box.Text = current;
            }
        }
        finally { _isRestoringSettings = wasRestoring; }
    }

    private async Task LoadCustomApiVoicesAsync()
    {
        var request = ++_customVoiceRequest;
        var profile = _profileSync.ProfileToken;
        var preset = _aiChatService.CustomTtsPreset;
        var url = CustomApiUrlBox.Text.Trim();
        var key = CustomApiKeyBox.Password;
        var voices = await CustomApiTtsService.GetVoicesAsync(preset, url, key, profile);
        if (request != _customVoiceRequest || profile.IsCancellationRequested || _aiChatService.TtsProvider != "customapi" ||
            preset != _aiChatService.CustomTtsPreset || url != CustomApiUrlBox.Text.Trim() || key != CustomApiKeyBox.Password) return;
        var wasRestoring = _isRestoringSettings;
        _isRestoringSettings = true;
        try
        {
            foreach (var (_, box) in CustomApiVoiceBoxes())
            {
                if (box.Items.Cast<string>().SequenceEqual(voices)) continue;
                var current = box.Text;
                var wasOpen = box.IsDropDownOpen;
                box.ItemsSource = voices;
                box.Text = current;
                if (wasOpen && voices.Count > 0) box.IsDropDownOpen = true;
            }
        }
        finally { _isRestoringSettings = wasRestoring; }
    }

    private (string Coach, ComboBox Combo)[] ElevenLabsVoiceCombos() =>
        new[] { ("Jack", ElevenLabsVoiceJack), ("Carlo", ElevenLabsVoiceCarlo), ("Fred", ElevenLabsVoiceFred) };

    /// <summary>
    /// The coaches speak through the chosen TTS server (Custom API with a URL, ElevenLabs with a key); else with their voices
    /// in the app. Until 1 November 2026 either one only made the Test button's line.
    /// </summary>
    private void ApplyExternalVoice()
    {
        _ttsService.ExternalVoice = _aiChatService.TtsProvider switch
        {
            "customapi" when _customApiTts.IsConfigured => _customApiTts,
            "elevenlabs" when _elevenLabsTts.IsConfigured => _elevenLabsTts,
            _ => null,
        };
    }

    /// <summary>The ElevenLabs key into the settings, and its voices loaded (MainWindow.AutoSave: after a pause in typing).</summary>
    private async Task SaveElevenLabsKeyAsync()
    {
        var apiKey = ElevenLabsApiKeyBox.Password;
        if (apiKey == (_aiChatService.ElevenLabsApiKey ?? "")) return;
        _aiChatService.ElevenLabsApiKey = apiKey;
        _elevenLabsTts.Configure(apiKey);
        ApplyExternalVoice();

        var coachVoices = GetCurrentCoachVoices();
        await _aiChatService.SaveSettingsAsync(_aiSettingsPath, coachVoices);

        if (!string.IsNullOrEmpty(apiKey))
        {
            ElevenLabsStatus.Text = L.Get("ui.coach.elevenlabs_loading");
            await LoadElevenLabsVoicesAsync();
        }
        else
        {
            ElevenLabsStatus.Text = "";
        }
    }

    private async Task LoadElevenLabsVoicesAsync()
    {
        _elevenLabsTts.Configure(_aiChatService.ElevenLabsApiKey);
        var voices = await _elevenLabsTts.GetVoicesAsync();

        foreach (var (_, combo) in ElevenLabsVoiceCombos()) combo.Items.Clear();

        if (voices.Count == 0)
        {
            ElevenLabsStatus.Text = L.Get("ui.coach.elevenlabs_no_voices");
            return;
        }

        bool wasRestoring = _isRestoringSettings;
        _isRestoringSettings = true;
        foreach (var (coachName, combo) in ElevenLabsVoiceCombos())
        {
            var currentVoiceId = _aiChatService.ElevenLabsVoices.GetValueOrDefault(coachName, "");
            // Empty: this coach borrows the first voice chosen
            combo.Items.Add(new ComboBoxItem { Content = "—", Tag = "", Foreground = new SolidColorBrush(Colors.White) });
            combo.SelectedIndex = 0;
            foreach (var voice in voices)
            {
                var item = new ComboBoxItem
                {
                    Content = $"{voice.Name} ({voice.Category})",
                    Tag = voice.VoiceId,
                    Foreground = new SolidColorBrush(Colors.White)
                };
                combo.Items.Add(item);

                if (voice.VoiceId == currentVoiceId)
                    combo.SelectedItem = item;
            }
        }
        _isRestoringSettings = wasRestoring;

        ElevenLabsStatus.Text = L.Get("ui.coach.elevenlabs_loaded", voices.Count);
    }

    private async void ElevenLabsVoice_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_isRestoringSettings) return;
        if (sender is not ComboBox { Tag: string coachName, SelectedItem: ComboBoxItem item }) return;

        var voiceId = (string)item.Tag;

        if (voiceId.Length > 0) _aiChatService.ElevenLabsVoices[coachName] = voiceId;
        else _aiChatService.ElevenLabsVoices.Remove(coachName);
        _elevenLabsTts.CoachVoices[coachName] = voiceId;
        ApplyExternalVoice();

        var coachVoices = GetCurrentCoachVoices();
        await _aiChatService.SaveSettingsAsync(_aiSettingsPath, coachVoices);

        ElevenLabsStatus.Text = L.Get("ui.coach.elevenlabs_voice_saved", coachName);
    }

    private async void ElevenLabsTest_Click(object sender, RoutedEventArgs e)
    {
        ElevenLabsStatus.Text = L.Get("ui.coach.elevenlabs_test");
        foreach (var coachName in ElevenLabsTtsService.Coaches)
            await _elevenLabsTts.SpeakAsync(VoiceTestText(coachName), coachName);
        ElevenLabsStatus.Text = "";
    }

    // --- Custom API TTS handlers ---

    private void CustomApiPreset_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_isRestoringSettings) return;
        if (_aiChatService == null) return; // Not yet initialized during InitializeComponent
        if (CustomApiPresetCombo.SelectedItem is not ComboBoxItem item) return;

        var preset = (string)item.Tag;
        _aiChatService.CustomTtsPreset = preset;

        // Auto-fill URL template based on preset
        switch (preset)
        {
            case "huggingface":
                CustomApiUrlBox.Text = "https://router.huggingface.co/hf-inference/models/";
                break;
            case "openai":
                if (string.IsNullOrEmpty(CustomApiUrlBox.Text) || CustomApiUrlBox.Text.Contains("huggingface"))
                    CustomApiUrlBox.Text = "http://localhost:8000";
                break;
            case "custom":
                // Leave URL as-is for manual configuration
                break;
        }
        CustomApiChanged();   // kept by itself (MainWindow.AutoSave)
    }

    /// <summary>The custom TTS API's URL, key and model into the settings (MainWindow.AutoSave: after a pause in typing).</summary>
    private async Task SaveCustomApiAsync()
    {
        var preset = _aiChatService.CustomTtsPreset;
        var apiUrl = CustomApiUrlBox.Text.Trim();
        var model = CustomApiModelBox.Text.Trim();

        // For HuggingFace: append model to base URL if not already included
        if (preset == "huggingface" && !string.IsNullOrEmpty(model))
        {
            var baseUrl = "https://router.huggingface.co/hf-inference/models/";
            apiUrl = baseUrl + model;
        }
        else if (preset == "openai")
        {
            // Ensure URL ends with /v1/audio/speech
            apiUrl = apiUrl.TrimEnd('/');
            if (!apiUrl.EndsWith("/v1/audio/speech"))
                apiUrl += "/v1/audio/speech";
        }

        _aiChatService.CustomTtsApiUrl = apiUrl;
        _aiChatService.CustomTtsApiKey = CustomApiKeyBox.Password;
        _aiChatService.CustomTtsModel = model;

        _customApiTts.Configure(apiUrl, CustomApiKeyBox.Password, model, preset);
        ApplyExternalVoice();

        var coachVoices = GetCurrentCoachVoices();
        await _aiChatService.SaveSettingsAsync(_aiSettingsPath, coachVoices);

        CustomApiStatus.Text = L.Get("ui.coach.customapi_saved");
        _ = LoadCustomApiVoicesAsync();
    }

    /// <summary>A coach's voice on the server, kept by itself after a pause in typing (no Save button).</summary>
    private void CustomApiVoice_Changed(object sender, TextChangedEventArgs e)
    {
        SaveCustomApiVoice(sender, (e.OriginalSource as TextBox)?.Text);
    }

    private void CustomApiVoice_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox { SelectedItem: string voice } box)
            SaveCustomApiVoice(box, voice);
    }

    private void CustomApiVoice_DropDownOpened(object sender, EventArgs e)
    {
        if (sender is ComboBox { Items.Count: 0 }) _ = LoadCustomApiVoicesAsync();
    }

    private void SaveCustomApiVoice(object sender, string? selected = null)
    {
        if (_isRestoringSettings || _aiChatService == null) return;
        if (sender is not ComboBox { Tag: string coachName } box) return;
        var voice = (selected ?? box.Text).Trim();

        if (!string.IsNullOrEmpty(voice))
            _aiChatService.CustomTtsVoices[coachName] = voice;
        else
            _aiChatService.CustomTtsVoices.Remove(coachName);

        _customApiTts.CoachVoices[coachName] = voice;

        SaveSoon("customapi_voices", () => _ = _aiChatService.SaveSettingsAsync(_aiSettingsPath, GetCurrentCoachVoices()), 1.0);
    }

    /// <summary>Each coach says his test line in his voice on the server, one after the other.</summary>
    private async void CustomApiTest_Click(object sender, RoutedEventArgs e)
    {
        CustomApiStatus.Text = L.Get("ui.coach.customapi_test");
        CustomApiTestBtn.IsEnabled = false;
        try
        {
            foreach (var coachName in CustomApiTtsService.Coaches)
                await _customApiTts.SpeakAsync(VoiceTestText(coachName), coachName);
            CustomApiStatus.Text = L.Get("ui.coach.customapi_test_success");
        }
        catch (Exception ex)
        {
            CustomApiStatus.Text = L.Get("ui.lang.error", ex.Message);
        }
        finally
        {
            CustomApiTestBtn.IsEnabled = true;
        }
    }

    private async void CustomApiTestConn_Click(object sender, RoutedEventArgs e)
    {
        CustomApiStatus.Text = L.Get("ui.coach.customapi_test_conn");
        CustomApiTestConnBtn.IsEnabled = false;

        // Ensure latest settings are applied
        var preset = _aiChatService.CustomTtsPreset;
        var apiUrl = CustomApiUrlBox.Text.Trim();
        var model = CustomApiModelBox.Text.Trim();

        if (preset == "huggingface" && !string.IsNullOrEmpty(model))
            apiUrl = "https://router.huggingface.co/hf-inference/models/" + model;
        else if (preset == "openai")
        {
            apiUrl = apiUrl.TrimEnd('/');
            if (!apiUrl.EndsWith("/v1/audio/speech"))
                apiUrl += "/v1/audio/speech";
        }

        _customApiTts.Configure(apiUrl, CustomApiKeyBox.Password, model, preset);

        var (success, message) = await _customApiTts.TestConnectionAsync();
        CustomApiStatus.Text = success ? $"✅ {message}" : $"⚠ {message}";
        CustomApiTestConnBtn.IsEnabled = true;
    }

    #endregion

    /// <summary>
    /// Render response templates dynamically in CoachResponsesContainer: per trigger the lines the coach speaks in the
    /// chosen language, editable. A trigger the user changed shows bright with a reset button; the others show the
    /// default (built in, or PitCrew's update from the server) dimmed.
    /// </summary>
    private int _renderResponsesGeneration;

    /// <summary>
    /// The editor's trigger list, built a few dozen triggers at a time: all ~600 at once held the window (and the telemetry
    /// tick, so the coaches) for 1.2-1.7 s every time the tab or a language was opened (UiStall in sync.log, 8 October).
    /// </summary>
    private async void RenderResponses()
    {
        int generation = ++_renderResponsesGeneration;
        CoachResponsesContainer.Children.Clear();

        var coachName = PersonaToCoachName(_currentCoachPersona);
        var categories = GetCoachResponseCategories(_currentCoachPersona);
        if (categories.Length == 0)
        {
            CoachResponsesContainer.Children.Add(new TextBlock
            {
                Text = L.Get("ui.coach.unknown_persona"),
                Foreground = new SolidColorBrush(Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF)),
                Margin = new Thickness(0, 10, 0, 0)
            });
            return;
        }

        // What {0} means, and that it is optional (8 October: "Does the user need to include these brackets?")
        CoachResponsesContainer.Children.Add(new TextBlock
        {
            Text = L.Get("ui.coach.response_help"),
            Foreground = new SolidColorBrush(Color.FromArgb(0xB0, 0xFF, 0xFF, 0xFF)),
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 6)
        });

        // The triggers in this language, filtered by the search box (on the name, the section or any of the lines)
        string search = (CoachResponseSearch?.Text ?? "").Trim();
        var shown = new List<ResponseTrigger>();
        foreach (var category in categories)
        {
            var own = _responseManager.UserTexts(_currentResponseLang, coachName, category);
            var inLanguage = _responseManager.DefaultTexts(_currentResponseLang, coachName, category);
            // A trigger without lines in this language is one the coaches no longer use (only English has them): showing
            // its English lines made the Korean list look half translated (overtake.gg, October 2026). Left out.
            if (own == null && inLanguage == null && _currentResponseLang != "en") continue;
            var defaults = inLanguage
                           ?? _responseManager.DefaultTexts("en", coachName, category)
                           ?? Array.Empty<string>();
            var trigger = new ResponseTrigger(category, CoachTriggerGroups.Of(coachName, category), own ?? defaults, own, defaults);
            if (search.Length > 0
                && !ReadableTrigger(category).Contains(search, StringComparison.OrdinalIgnoreCase)
                && !L.Get("ui.coach.group." + trigger.Group).Contains(search, StringComparison.OrdinalIgnoreCase)
                && !trigger.Items.Any(t => t.Contains(search, StringComparison.OrdinalIgnoreCase)))
                continue;
            shown.Add(trigger);
        }
        if (shown.Count == 0)
        {
            CoachResponsesContainer.Children.Add(new TextBlock
            {
                Text = L.Get("ui.coach.response_no_match", search),
                Foreground = new SolidColorBrush(Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF)),
                Margin = new Thickness(0, 10, 0, 0)
            });
            FitSettingsHeightAfterLayout();
            return;
        }

        // Per section a header that folds it open; a section's lines are built only when it is open, so opening the tab no
        // longer builds ~600 rows. One section only (Max), or a search: everything open.
        var sections = CoachTriggerGroups.Order(coachName)
            .Select(key => (Key: key, Triggers: shown.Where(t => t.Group == key).ToList()))
            .Where(s => s.Triggers.Count > 0)
            .ToList();
        bool allOpen = sections.Count == 1 || search.Length > 0;
        var toBuild = new List<(StackPanel Body, List<ResponseTrigger> Triggers)>();
        foreach (var (key, triggers) in sections)
        {
            var body = new StackPanel { Tag = ResponseSectionBody.Instance, Margin = new Thickness(12, 0, 0, 6) };
            bool open = allOpen || _openResponseSections.Contains($"{coachName}:{key}");
            if (sections.Count > 1)
            {
                int lines = triggers.Sum(t => t.Items.Count);
                int ownTriggers = triggers.Count(t => t.Own != null);
                string title = L.Get("ui.coach.group." + key);
                string Label(bool isOpen) => $"{(isOpen ? "▾" : "▸")}  {title}   " + L.Get("ui.coach.group_count", triggers.Count, lines)
                                             + (ownTriggers > 0 ? "   " + L.Get("ui.coach.group_own", ownTriggers) : "");
                // A Border, not a Button: a Button's own hover colour put the teal title on light blue, unreadable.
                var headerText = new TextBlock
                {
                    Text = Label(open),
                    Foreground = new SolidColorBrush(Color.FromRgb(78, 205, 196)),
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                };
                var idle = new SolidColorBrush(Color.FromArgb(0x15, 0xFF, 0xFF, 0xFF));
                var hover = new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF));
                var header = new Border
                {
                    Child = headerText,
                    Background = idle,
                    CornerRadius = new CornerRadius(3),
                    Padding = new Thickness(8, 5, 8, 5),
                    Margin = new Thickness(0, 3, 0, 3),
                    Cursor = Cursors.Hand,
                };
                header.MouseEnter += (_, _) => header.Background = hover;
                header.MouseLeave += (_, _) => header.Background = idle;
                header.MouseLeftButtonUp += (_, _) =>
                {
                    bool nowOpen = body.Visibility != Visibility.Visible;
                    if (nowOpen) _openResponseSections.Add($"{coachName}:{key}");
                    else _openResponseSections.Remove($"{coachName}:{key}");
                    if (nowOpen && body.Children.Count == 0)
                        foreach (var t in triggers) body.Children.Add(BuildResponseTrigger(coachName, t));
                    body.Visibility = nowOpen ? Visibility.Visible : Visibility.Collapsed;
                    headerText.Text = Label(nowOpen);
                    LogAction("CoachTextsSection", $"{coachName}/{key} {(nowOpen ? "open" : "closed")}");
                    FitSettingsHeightAfterLayout();
                };
                CoachResponsesContainer.Children.Add(header);
            }
            body.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            CoachResponsesContainer.Children.Add(body);
            if (open) toBuild.Add((body, triggers));
        }

        // The open sections, a few dozen triggers at a time: all ~600 at once held the window (and the telemetry tick, so the
        // coaches) for 1.2-1.7 s (UiStall in sync.log, 8 October).
        int built = 0;
        foreach (var (body, triggers) in toBuild)
            foreach (var t in triggers)
            {
                if (++built % 30 == 0)
                {
                    await Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
                    if (generation != _renderResponsesGeneration) return;   // another language, coach or a save started over
                }
                body.Children.Add(BuildResponseTrigger(coachName, t));
            }
        FitSettingsHeightAfterLayout();
    }

    /// <summary>
    /// The window to the editor's height once the new sections are laid out: measured straight away it still had the height of
    /// the tab shown before (445 instead of ~650), and the Save button fell off the bottom of the window.
    /// </summary>
    private void FitSettingsHeightAfterLayout() =>
        Dispatcher.BeginInvoke(new Action(FitSettingsHeight), System.Windows.Threading.DispatcherPriority.Loaded);

    /// <summary>The sections the user opened, per coach ("Carlo:fuel"); they stay open across languages and saves.</summary>
    private readonly HashSet<string> _openResponseSections = new();

    /// <summary>One trigger in the editor: its lines (the user's own, else the default) and the default.</summary>
    private sealed record ResponseTrigger(string Category, string Group, IReadOnlyList<string> Items, IReadOnlyList<string>? Own,
                                          IReadOnlyList<string> Defaults);

    /// <summary>The Tag of a trigger's block in the editor: what <see cref="CollectResponsesFromUi"/> reads.</summary>
    private sealed record ResponseBlock(string Category);

    /// <summary>The Tag of a section's body (the panel holding its trigger blocks).</summary>
    private sealed class ResponseSectionBody { public static readonly ResponseSectionBody Instance = new(); }

    /// <summary>A trigger's name to read: without the code's prefix ("cc_diag_brake_early" is "Diag brake early").</summary>
    private static string ReadableTrigger(string category)
    {
        var name = category;
        foreach (var prefix in new[] { "cc_", "ce_", "rc_", "aw_", "ch_" })
            if (name.StartsWith(prefix)) { name = name[prefix.Length..]; break; }
        foreach (var suffix in new[] { "_ed", "_jack" })
            if (name.EndsWith(suffix)) { name = name[..^suffix.Length]; break; }
        name = name.Replace('_', ' ');
        return name.Length > 0 ? char.ToUpperInvariant(name[0]) + name[1..] : category;
    }

    /// <summary>A trigger's block: its name, the values it may use, its lines (editable), and + Add.</summary>
    private StackPanel BuildResponseTrigger(string coachName, ResponseTrigger trigger)
    {
        var category = trigger.Category;
        var items = trigger.Items;
        var block = new StackPanel { Tag = new ResponseBlock(category) };
        var headerRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 3) };
        headerRow.Children.Add(new TextBlock
        {
            Text = $"{ReadableTrigger(category)} ({items.Count})",
            ToolTip = category,
            Foreground = new SolidColorBrush(Color.FromArgb(0xE0, 0xFF, 0xFF, 0xFF)),
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        });
        var allowed = _responseManager.AllowedPlaceholders(coachName, category);
        if (allowed.Count > 0)
        {
            headerRow.Children.Add(new TextBlock
            {
                Text = "  " + L.Get("ui.coach.response_values", ""),
                Foreground = new SolidColorBrush(Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF)),
                FontSize = 9,
                VerticalAlignment = VerticalAlignment.Center
            });
            // Each value with an example line that uses it: that shows what PitCrew puts there.
            foreach (int n in allowed)
            {
                string tag = "{" + n + "}";
                string? example = trigger.Defaults.FirstOrDefault(d => d.Contains(tag))
                                  ?? _responseManager.DefaultTexts("en", coachName, category)?.FirstOrDefault(d => d.Contains(tag));
                headerRow.Children.Add(new TextBlock
                {
                    Text = tag + " ",
                    Foreground = new SolidColorBrush(Color.FromRgb(255, 209, 102)),
                    FontSize = 9,
                    Cursor = Cursors.Help,
                    VerticalAlignment = VerticalAlignment.Center,
                    // The data's own note on what the values hold, where it has one ("{0} = the corner, {1} = ...")
                    ToolTip = L.Get("ui.coach.response_value_tip", tag, example ?? "-")
                              + (_responseManager.Note(coachName, category) is { Length: > 0 } note ? "\n\n" + note : ""),
                });
            }
        }
        if (trigger.Own != null)
        {
            var reset = new Button
            {
                Content = L.Get("ui.coach.reset_response"),
                Tag = category,
                Background = new SolidColorBrush(Colors.Transparent),
                Foreground = new SolidColorBrush(Color.FromRgb(255, 209, 102)),
                BorderThickness = new Thickness(0),
                FontSize = 9,
                Cursor = Cursors.Hand,
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            reset.Click += ResetResponse_Click;
            headerRow.Children.Add(reset);
        }
        block.Children.Add(headerRow);

        for (int i = 0; i < items.Count; i++)
            block.Children.Add(CreateResponseRow(category, i, items[i], trigger.Own == null));

        var addBtn = new Button
        {
            Content = L.Get("ui.coach.add_response"),
            Tag = category,
            Background = new SolidColorBrush(Colors.Transparent),
            Foreground = new SolidColorBrush(Color.FromRgb(78, 205, 196)),
            BorderThickness = new Thickness(0),
            FontSize = 10,
            Cursor = Cursors.Hand,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 2, 0, 4)
        };
        addBtn.Click += AddResponse_Click;
        block.Children.Add(addBtn);
        return block;
    }

    /// <summary>The search box: the list again after a short pause in typing, not on every key.</summary>
    private DispatcherTimer? _responseSearchTimer;

    private void CoachResponseSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        CoachResponseSearchHint.Visibility = string.IsNullOrEmpty(CoachResponseSearch.Text) ? Visibility.Visible : Visibility.Collapsed;
        if (_responseSearchTimer == null)
        {
            _responseSearchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            _responseSearchTimer.Tick += (_, _) => { _responseSearchTimer.Stop(); RenderResponses(); };
        }
        _responseSearchTimer.Stop();
        _responseSearchTimer.Start();
    }

    private Grid CreateResponseRow(string category, int index, string text, bool isDefault = false)
    {
        var grid = new Grid { Margin = new Thickness(0, 1, 0, 1) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var textBox = new TextBox
        {
            Text = text,
            Tag = $"{category}:{index}",
            Background = new SolidColorBrush(Color.FromArgb(0x15, 0xFF, 0xFF, 0xFF)),
            Foreground = new SolidColorBrush(isDefault ? Color.FromArgb(0xA0, 0xFF, 0xFF, 0xFF) : Colors.White),
            BorderBrush = new SolidColorBrush(Color.FromArgb(isDefault ? (byte)0x20 : (byte)0x30, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(6, 3, 6, 3),
            FontSize = 10,
            TextWrapping = TextWrapping.Wrap,
            AcceptsReturn = true,
            MinHeight = 24
        };
        textBox.LostFocus += (_, _) => SaveCoachLinesIfChanged();   // kept when the line is left (MainWindow.AutoSave)
        Grid.SetColumn(textBox, 0);

        var deleteBtn = new Button
        {
            Content = "🗑",
            Tag = $"{category}:{index}",
            Background = new SolidColorBrush(Colors.Transparent),
            Foreground = new SolidColorBrush(Color.FromRgb(255, 107, 107)),
            BorderThickness = new Thickness(0),
            FontSize = 10,
            Width = 24,
            Cursor = Cursors.Hand,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(4, 0, 0, 0)
        };
        deleteBtn.Click += DeleteResponse_Click;
        Grid.SetColumn(deleteBtn, 1);

        grid.Children.Add(textBox);
        grid.Children.Add(deleteBtn);

        return grid;
    }

    private void AddResponse_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string category)
        {
            // A new line goes at the end of the trigger's block, just above its + Add
            if (btn.Parent is not Panel block) return;
            var newRow = CreateResponseRow(category, 999, ""); // Index doesn't matter for new items
            block.Children.Insert(block.Children.IndexOf(btn), newRow);
        }
    }

    private void DeleteResponse_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn)
        {
            // Find the parent Grid and remove it
            if (btn.Parent is Grid row && row.Parent is Panel block)
            {
                block.Children.Remove(row);
                SaveCoachLinesIfChanged();
            }
        }
    }

    /// <summary>The user's lines of one trigger go: the coach speaks the default again.</summary>
    private void ResetResponse_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string category }) return;
        var edits = ReadUserCoachTexts(_currentCoachPersona).GetValueOrDefault(_currentResponseLang) ?? new();
        edits.Remove(category);
        SaveUserCoachTexts(_currentCoachPersona, _currentResponseLang, edits);
        LogAction("CoachTextsReset", $"{_currentCoachPersona}/{_currentResponseLang}/{category}");
        RenderResponses();
    }

    /// <summary>
    /// The lines in the editor, per trigger, for the language on screen: only the triggers whose lines differ from the
    /// default. An emptied trigger is kept (empty: the coach stays silent there).
    /// </summary>
    private Dictionary<string, List<string>> CollectResponsesFromUi()
    {
        var coachName = PersonaToCoachName(_currentCoachPersona);
        var shown = new Dictionary<string, List<string>>();
        // Every trigger block on screen, inside the open sections
        foreach (var body in CoachResponsesContainer.Children.OfType<StackPanel>().Where(p => p.Tag is ResponseSectionBody))
            foreach (var block in body.Children.OfType<StackPanel>())
                if (block.Tag is ResponseBlock { Category: var category })
                    shown[category] = block.Children.OfType<Grid>()
                        .Select(g => g.Children.OfType<TextBox>().FirstOrDefault()?.Text?.Trim() ?? "")
                        .Where(t => t.Length > 0)
                        .ToList();

        var edits = new Dictionary<string, List<string>>();
        // Triggers not on screen (a closed section, a search, the list still being built) keep the lines the user has.
        foreach (var (category, lines) in ReadUserCoachTexts(_currentCoachPersona).GetValueOrDefault(_currentResponseLang) ?? new())
            if (!shown.ContainsKey(category)) edits[category] = lines;
        foreach (var (category, lines) in shown)
        {
            var defaults = _responseManager.DefaultTexts(_currentResponseLang, coachName, category)
                           ?? _responseManager.DefaultTexts("en", coachName, category)
                           ?? Array.Empty<string>();
            if (!lines.SequenceEqual(defaults)) edits[category] = lines;
        }
        return edits;
    }

    /// <summary>
    /// The coach lines and the server: fetch PitCrew's newer lines for the coaching language, and offer the lines the
    /// user wrote (in any language) to PitCrew for review. Approved ones reach every user as a server update.
    /// </summary>
    private async void SyncResponsesButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_apiClient.IsLoggedIn)
        {
            ShowChat(L.Get("ui.coach.login_to_sync"));
            return;
        }

        ShowChat(L.Get("ui.coach.syncing_responses"));
        try
        {
            string lang = _responseManager.CurrentLanguage;

            // Pull: PitCrew's lines changed after this app was built
            var taken = await RefreshCoachTextsFromServerAsync(lang, force: true);
            ShowChat(taken.HasValue ? L.Get("ui.coach.responses_synced", taken.Value, lang) : L.Get("ui.coach.responses_failed"));

            // Push: the user's own lines, for review
            foreach (var language in new[] { "en", "nl", "de", "fr", "es", "it", "pl", "ko", "ru", "pt", "ja" })
            {
                var customResponses = _localStore.GetCustomResponses(language);
                if (customResponses.Count == 0) continue;
                if (await _apiClient.SubmitResponsesAsync(customResponses))
                {
                    _localStore.MarkCustomResponsesSynced(language);
                    ShowChat(L.Get("ui.coach.responses_submitted", customResponses.Count));
                }
            }
        }
        catch (Exception ex)
        {
            ShowChat(L.Get("ui.coach.sync_error", ex.Message));
            System.Diagnostics.Debug.WriteLine($"[SyncResponses] Error: {ex}");
        }
    }

    private async void SyncCoachButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_apiClient.IsLoggedIn)
        {
            CoachBeheerStatus.Text = L.Get("ui.coach.login_to_sync");
            ShowChat(L.Get("ui.coach.login_to_sync"));
            return;
        }

        // Push: upload locally changed coach settings to server
        var unsynced = _localStore.GetUnsyncedCoachSettings();
        LogAction("SyncCoach", $"push items={unsynced.Count}");

        int pushSucceeded = 0;
        var syncedKeys = new List<string>();

        if (unsynced.Count > 0)
        {
            CoachBeheerStatus.Text = L.Get("ui.coach.uploading", unsynced.Count);
            ShowChat(L.Get("ui.coach.upload_chat", unsynced.Count));

            foreach (var (key, value) in unsynced)
            {
                try
                {
                    bool ok = false;
                    // Only the prompts (the server takes them from an admin). The coach lines are not pushed here: they
                    // used to replace every user's lines; a user's own lines go to PitCrew for review (Sync responses).
                    if (key.EndsWith("_system_prompt"))
                    {
                        var persona = key.Replace("_system_prompt", "");
                        ok = await _apiClient.SaveCoachPromptAsync(persona, value);
                    }

                    if (ok)
                    {
                        syncedKeys.Add(key);
                        pushSucceeded++;
                    }
                }
                catch (Exception ex)
                {
                    LogAction("SyncCoachError", $"key={key}: {ex.Message}");
                }
            }

            if (syncedKeys.Count > 0)
                _localStore.MarkCoachSettingsSynced(syncedKeys);
        }

        // Pull: download coach settings from server
        CoachBeheerStatus.Text = L.Get("ui.coach.fetching_server");
        int pullCount = 0;

        try
        {
            string[] personas = { "jack", "carlo", "fred" };
            foreach (var persona in personas)
            {
                // Pull system prompt
                var promptResult = await _apiClient.GetCoachPromptAsync(persona);
                if (promptResult.HasValue)
                {
                    string serverPrompt = "";
                    if (promptResult.Value.TryGetProperty("prompt", out var pEl))
                        serverPrompt = pEl.GetString() ?? "";
                    if (!string.IsNullOrEmpty(serverPrompt))
                    {
                        var localPrompt = _localStore.GetCoachSetting($"{persona}_system_prompt");
                        if (localPrompt != serverPrompt)
                        {
                            _localStore.SaveCoachSetting($"{persona}_system_prompt", serverPrompt);
                            _localStore.MarkCoachSettingsSynced(new List<string> { $"{persona}_system_prompt" });
                            pullCount++;
                        }
                    }
                }

                // (The coach lines come from the server through RefreshCoachTextsFromServerAsync.)
            }
        }
        catch (Exception ex)
        {
            LogAction("SyncCoachPullError", ex.Message);
        }

        // Summary
        string summary;
        if (pushSucceeded > 0 && pullCount > 0)
            summary = L.Get("ui.coach.sync_uploaded_downloaded", pushSucceeded, pullCount);
        else if (pushSucceeded > 0)
            summary = L.Get("ui.coach.sync_uploaded", pushSucceeded);
        else if (pullCount > 0)
            summary = L.Get("ui.coach.sync_downloaded", pullCount);
        else
            summary = L.Get("ui.coach.sync_up_to_date");

        CoachBeheerStatus.Text = summary;
        ShowChat(summary);
        UpdateSettingsInfo();
    }

    #endregion

    #region Status Updates

    private void OnGameConnectionChanged(object? sender, bool connected)
    {
        _debugRecorder.RecordEvent("connection", $"Game={_currentGameType} connected={connected}");
        // AC EVO is early access: the layout version it reports, and a warning when it is not the one PitCrew was checked against.
        if (connected && sender is AcEvoSharedMemoryReader evo)
            LogAction("GameVersion", $"Assetto Corsa EVO: {evo.Versions}" + (evo.LayoutVerified ? "" :
                $" (not shared memory {AcEvoSharedMemoryReader.VerifiedSmVersion}: values may be wrong)"));
        Dispatcher.Invoke(() =>
        {
            Ams2Dot.Fill = connected
                ? new SolidColorBrush(Color.FromRgb(78, 205, 196))
                : new SolidColorBrush(Color.FromRgb(255, 107, 107));

            // Update game label with connection status
            if (connected)
                GameLabel.Text = GameLabelFor(_currentGameType);
            else
                GameLabel.Text = "";
        });
    }

    private void OnServerStatusChanged(object? sender, bool connected)
    {
        Dispatcher.Invoke(() =>
        {
            ServerDot.Fill = connected
                ? new SolidColorBrush(Color.FromRgb(78, 205, 196))
                : new SolidColorBrush(Color.FromRgb(255, 107, 107));

            // Tabbladen die inloggen vereisen schrijven "Log in om dit onderdeel te
            // gebruiken" in hun paneel en laten het daar staan: er tekent niets opnieuw
            // zodra er wel is ingelogd. Wie dus eerst het tabblad opende en daarna pas
            // inlogde, bleef naar die melding kijken. Herlaad daarom het tabblad dat
            // openstaat - dezelfde weg als er zelf op klikken.
            if (!connected || !IsLoaded) return;
            try
            {
                SetDashboardActiveTab(_dashboardActiveTab);
            }
            catch (Exception ex)
            {
                LogAction("LoginRefreshError", ex.Message);
            }
        });
    }

    #endregion

    #region Voice Chat

    /// <summary>Connect SocketIO for online presence (separate from voice chat join)</summary>
    private async Task ConnectPresenceAsync()
    {
        try
        {
            await _voiceIdentityStopped;
            if (!_apiClient.IsLoggedIn) return;
            if (_voiceChatManager.IsConnected) return; // Already connected
            await _voiceChatManager.ConnectSignalingAsync();
            System.Diagnostics.Debug.WriteLine("[Presence] SocketIO connected for online presence");
        }
        catch (Exception ex)
        {
            // Non-fatal: presence is nice-to-have, don't crash
            System.Diagnostics.Debug.WriteLine($"[Presence] Failed to connect: {ex.Message}");
        }
    }

    private void InitializeVoiceChat()
    {
        if (!_apiClient.IsLoggedIn) return;

        try
        {
            _voiceChatManager.Initialize(_apiClient);
            // Players this driver muted here stay muted (Community > Voice, the 🔇 next to a name)
            foreach (var id in (_localStore.GetCoachSetting("ui_voice_muted_users") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
                if (int.TryParse(id, out int userId)) _voiceChatManager.SetPeerMuted(userId, true);

            // Populate audio device dropdowns
            PopulateAudioDevices();
            if (_voiceUiWired) return;
            _voiceUiWired = true;

            // Wire up events
            _voiceChatManager.OnMicLevelChanged += (s, level) =>
            {
                Dispatcher.Invoke(() =>
                {
                    var parentGrid = MicLevelBar.Parent as Grid;
                    var maxWidth = parentGrid?.ActualWidth ?? 200;
                    MicLevelBar.Width = level * maxWidth;
                });
            };

            _voiceChatManager.OnConnectionChanged += (s, connected) =>
            {
                Dispatcher.Invoke(() => UpdateVoiceSubTabState());
            };

            _voiceChatManager.OnAudioModeChanged += (s, e) =>
            {
                Dispatcher.BeginInvoke(() => UpdateVoiceMuteButton());
            };

            _voiceChatManager.OnPttWhileMuted += (s, e) =>
            {
                Dispatcher.BeginInvoke(() =>
                {
                    // At most once every 20 s: a driver presses the wheel button many times before looking.
                    if (DateTime.UtcNow - _lastPttMutedHint < TimeSpan.FromSeconds(20)) return;
                    _lastPttMutedHint = DateTime.UtcNow;
                    ShowChat(L.Get("ui.voice.ptt_while_muted"));
                });
            };

            _voiceChatManager.OnPeerConnected += (s, peer) =>
            {
                Dispatcher.Invoke(() =>
                {
                    UpdateVoicePeersPanel();
                });
            };

            _voiceChatManager.OnPeerDisconnected += (s, userId) =>
            {
                Dispatcher.Invoke(() => UpdateVoicePeersPanel());
            };

            _voiceChatManager.OnPeerAudioStateChanged += (s, e) =>
            {
                Dispatcher.Invoke(() => UpdateVoicePeersPanel());
            };

            _voiceChatManager.OnRaceChannelDetected += async (s, channelId) =>
            {
                await Dispatcher.InvokeAsync(async () =>
                {
                    // Into the race room as the open room; a team room stays joined beside it (10 November 2026)
                    if (_voiceChatManager.RoomChannelId == channelId) return;
                    ShowChat(L.Get(_voiceChatManager.InTeamRoom ? "ui.voice.race_room_with_team" : "ui.voice.players_detected"));
                    try
                    {
                        if (!_voiceChatManager.IsConnected)
                            await _voiceChatManager.ConnectSignalingAsync();
                        await _voiceChatManager.JoinChannelAsync(channelId);
                    }
                    catch (Exception ex)
                    {
                        // Inside InvokeAsync nobody awaits this lambda's task: without a catch the error vanished.
                        LogAction("VoiceJoinError", $"race channel {channelId}: {ex.GetType().Name}: {ex.Message}");
                        ShowChat(L.Get("ui.voice.error_chat", ex.Message));
                    }
                    UpdateVoiceSubTabState();
                });
            };

            _voiceChatManager.OnJoinRefused += (s, e) =>
            {
                Dispatcher.BeginInvoke(() =>
                {
                    LogAction("VoiceJoinRefused", $"channel {e.ChannelId}: {e.Reason}");
                    ShowChat(L.Get(e.Reason == "locked" ? "ui.voice.room_locked" : "ui.voice.room_full"));
                    UpdateVoiceSubTabState();
                    _ = LoadVoiceChannelListAsync();
                });
            };

            // Audio settings are loaded from local SQLite in LoadUiSettings() — no server needed

            System.Diagnostics.Debug.WriteLine("[VoiceChat] Initialized successfully");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[VoiceChat] Init failed: {ex.Message}");
        }
    }

    private void PopulateAudioDevices()
    {
        // Filling the lists selects their first device: not the driver's choice. It was saved as one (InputDevice_Changed),
        // over the saved device, before RestoreAudioSettings read it back: the voice chat audio had to be set up again on
        // every start (24 October 2026).
        _isRestoringSettings = true;
        try
        {
            // Input devices (microphones)
            InputDeviceCombo.Items.Clear();
            var inputDevices = _voiceChatManager.Capture.GetInputDevices();
            foreach (var dev in inputDevices)
            {
                InputDeviceCombo.Items.Add(new ComboBoxItem
                {
                    Content = dev.Name,
                    Tag = dev.DeviceIndex
                });
            }
            if (InputDeviceCombo.Items.Count > 0)
                InputDeviceCombo.SelectedIndex = 0;

            // Output devices (speakers)
            OutputDeviceCombo.Items.Clear();
            var outputDevices = _voiceChatManager.Playback.GetOutputDevices();
            foreach (var dev in outputDevices)
            {
                OutputDeviceCombo.Items.Add(new ComboBoxItem
                {
                    Content = dev.Name,
                    Tag = dev.DeviceIndex
                });
            }
            if (OutputDeviceCombo.Items.Count > 0)
                OutputDeviceCombo.SelectedIndex = 0;
        }
        finally
        {
            _isRestoringSettings = false;
        }

        // Herstel opgeslagen device selecties na het vullen van de lijsten
        RestoreAudioSettings();
    }

    /// <summary>
    /// Herstelt alle audio-instellingen uit lokale SQLite.
    /// Wordt aangeroepen na PopulateAudioDevices() zodat opgeslagen devices
    /// correct worden toegepast nadat de combo's gevuld zijn.
    /// </summary>
    private void RestoreAudioSettings()
    {
        _isRestoringSettings = true;
        try
        {
            var audioMode = _localStore.GetCoachSetting("ui_audio_mode");
            if (audioMode != null && AudioModeCombo != null)
            {
                AudioModeCombo.SelectedIndex = audioMode switch
                {
                    "mute" => 0,
                    "open" or "openmic" => 2,
                    _ => 1 // ptt default
                };
            }

            var pttKey = _localStore.GetCoachSetting("ui_ptt_keyboard_key");
            if (!string.IsNullOrEmpty(pttKey) && PttKeyText != null)
            {
                PttKeyText.Text = pttKey;
                // Apply the saved key to the PTT service (not just UI)
                _voiceChatManager?.Ptt?.SetKeyboardKeyByName(pttKey);
            }

            RestorePttJoystick();
            RestoreVoiceNoteSettings();

            var inputVol = _localStore.GetCoachSetting("ui_input_volume");
            if (inputVol != null && double.TryParse(inputVol, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double inV) && InputVolumeSlider != null)
                InputVolumeSlider.Value = inV * 100;

            var outputVol = _localStore.GetCoachSetting("ui_output_volume");
            if (outputVol != null && double.TryParse(outputVol, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double outV) && OutputVolumeSlider != null)
                OutputVolumeSlider.Value = outV * 100;

            var savedInputDev = _localStore.GetCoachSetting("ui_input_device");
            if (!string.IsNullOrEmpty(savedInputDev))
                SelectComboItemByText(InputDeviceCombo, savedInputDev);

            var savedOutputDev = _localStore.GetCoachSetting("ui_output_device");
            if (!string.IsNullOrEmpty(savedOutputDev))
                SelectComboItemByText(OutputDeviceCombo, savedOutputDev);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Audio] RestoreAudioSettings failed: {ex.Message}");
        }
        finally
        {
            _isRestoringSettings = false;
        }
    }

    private void UpdateVoicePeersPanel()
    {
        VoicePeersListPanel.Children.Clear();
        var peers = _voiceChatManager.ConnectedPeers;
        bool both = _voiceChatManager.RoomChannelId.HasValue && _voiceChatManager.TeamChannelId.HasValue;

        foreach (var peer in peers.OrderBy(p => p.InTeamRoom ? 0 : 1).ThenBy(p => p.Username, StringComparer.CurrentCultureIgnoreCase))
        {
            var peerPanel = new DockPanel { Margin = new Thickness(0, 2, 0, 2), LastChildFill = true };

            // Muted here: their voice is not played. Only on this PC; they don't see it.
            var mute = new Button
            {
                Content = peer.MutedByMe ? "🔇" : "🔊",
                ToolTip = L.Get(peer.MutedByMe ? "ui.voice.unmute_player_tip" : "ui.voice.mute_player_tip", peer.Username),
                Background = peer.MutedByMe ? new SolidColorBrush(Color.FromArgb(0xC0, 0xE0, 0x40, 0x40)) : new SolidColorBrush(Color.FromArgb(0x20, 0xFF, 0xFF, 0xFF)),
                Foreground = Brushes.White, BorderThickness = new Thickness(0), Padding = new Thickness(5, 0, 5, 0),
                FontSize = 10, Cursor = System.Windows.Input.Cursors.Hand, Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            int userId = peer.UserId;
            bool muted = peer.MutedByMe;
            string username = peer.Username;
            mute.Click += (_, _) => SetPlayerMuted(userId, username, !muted);
            DockPanel.SetDock(mute, Dock.Right);
            peerPanel.Children.Add(mute);

            var dot = new System.Windows.Shapes.Ellipse
            {
                Width = 8, Height = 8,
                Fill = peer.IsTalking
                    ? new SolidColorBrush(Color.FromRgb(78, 205, 196))  // Green when talking
                    : new SolidColorBrush(Color.FromRgb(128, 128, 128)), // Gray
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            DockPanel.SetDock(dot, Dock.Left);
            peerPanel.Children.Add(dot);

            // In which of our rooms they are, when we are in two
            string where = !both ? "" : peer.InRoom && peer.InTeamRoom ? "🏁🔒 " : peer.InTeamRoom ? "🔒 " : "🏁 ";
            var name = new TextBlock
            {
                Text = where + peer.Username,
                Foreground = new SolidColorBrush(Colors.White),
                FontSize = 10,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };

            if (peer.IsMuted || peer.MutedByMe)
            {
                if (peer.IsMuted) name.Text += " (muted)";
                name.Foreground = new SolidColorBrush(Color.FromRgb(128, 128, 128));
            }

            peerPanel.Children.Add(name);
            VoicePeersListPanel.Children.Add(peerPanel);
        }

        if (peers.Count == 0 && _voiceChatManager.CurrentChannelId.HasValue)
        {
            VoicePeersListPanel.Children.Add(new TextBlock
            {
                Text = L.Get("ui.voice.waiting_players"),
                Foreground = new SolidColorBrush(Color.FromRgb(128, 128, 128)),
                FontSize = 10, FontStyle = FontStyles.Italic
            });
        }

        // Also update the Voice sub-tab connected state
        UpdateVoiceSubTabState();
    }

    /// <summary>One player muted or heard again, here only; kept for the next start.</summary>
    private void SetPlayerMuted(int userId, string username, bool muted)
    {
        _voiceChatManager.SetPeerMuted(userId, muted);
        SaveUiSetting("voice_muted_users", string.Join(",", _voiceChatManager.MutedPeers));
        LogAction("VoiceMutePlayer", $"{(muted ? "muted" : "unmuted")} {userId}");
        ShowChat(L.Get(muted ? "ui.voice.player_muted" : "ui.voice.player_unmuted", username));
        UpdateVoicePeersPanel();
    }

    // --- Voice Chat Event Handlers ---

    private void AudioMode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_voiceChatManager == null) return; // Guard: fires during XAML load
        if (AudioModeCombo.SelectedItem is not ComboBoxItem item) return;
        var tag = item.Tag as string;
        var mode = tag switch
        {
            "Mute" => AudioMode.Mute,
            "OpenMic" => AudioMode.OpenMic,
            _ => AudioMode.PushToTalk
        };
        _voiceChatManager.SetAudioMode(mode);
        if (!_isRestoringSettings) SaveUiSetting("audio_mode", tag?.ToLower() ?? "ptt");
    }

    private void TestMic_Click(object sender, RoutedEventArgs e)
    {
        // Apply selected input device
        if (InputDeviceCombo.SelectedItem is ComboBoxItem item && item.Tag is int devIdx)
        {
            _voiceChatManager.Capture.SetInputDevice(devIdx);
        }

        if (_voiceChatManager.Capture.IsCapturing)
        {
            _voiceChatManager.Capture.StopTest();
            TestMicBtn.Content = L.Get("ui.voice.test_mic");
            MicLevelBar.Width = 0;
        }
        else
        {
            // Wire up level changed for test mode
            _voiceChatManager.Capture.OnLevelChanged += OnMicTestLevel;
            _voiceChatManager.Capture.StartTest();
            TestMicBtn.Content = L.Get("ui.voice.stop_test");
        }
    }

    private void OnMicTestLevel(object? sender, float level)
    {
        Dispatcher.Invoke(() =>
        {
            var parentGrid = MicLevelBar.Parent as Grid;
            var maxWidth = parentGrid?.ActualWidth ?? 200;
            MicLevelBar.Width = level * maxWidth;
        });
    }

    private void TestSpeaker_Click(object sender, RoutedEventArgs e)
    {
        // Apply selected output device
        if (OutputDeviceCombo.SelectedItem is ComboBoxItem item && item.Tag is int devIdx)
        {
            _voiceChatManager.Playback.SetOutputDevice(devIdx);
        }
        _voiceChatManager.Playback.TestOutput();
    }

    private void BindPttKey_Click(object sender, RoutedEventArgs e)
    {
        _voiceChatManager.Ptt.Initialize();   // the keyboard hook; voice chat starts it only after logging in
        PttKeyText.Text = L.Get("ui.ptt.press_key");
        BindPttKeyBtn.IsEnabled = false;

        _voiceChatManager.Ptt.StartKeyCapture((keyName, vkCode) =>
        {
            Dispatcher.Invoke(() =>
            {
                PttKeyText.Text = keyName;
                BindPttKeyBtn.IsEnabled = true;
                _voiceChatManager.Ptt.SetKeyboardKey(keyName, vkCode);
                SaveUiSetting("ptt_keyboard_key", keyName);
                ShowChat(L.Get("ui.ptt.key_set", keyName));
            });
        });
    }

    /// <summary>
    /// Binds the next button pressed on any controller (wheel, button box, ...), and remembers which device it was on
    /// (PushToTalkService). Buttons are shown from 1, as in Windows' game controller panel; saved is DirectInput's index.
    /// </summary>
    private void BindPttJoystick_Click(object sender, RoutedEventArgs e)
    {
        _voiceChatManager.Ptt.Initialize();   // voice chat starts it only after logging in
        if (_voiceChatManager.Ptt.GetJoystickDevices().Count == 0)
        {
            ShowChat(L.Get("ui.ptt.no_joystick"));
            return;
        }

        var before = PttJoystickText.Text;
        PttJoystickText.Text = L.Get("ui.ptt.press_button");
        BindPttJoystickBtn.IsEnabled = false;

        _voiceChatManager.Ptt.StartJoystickCapture((buttonIndex, device, deviceName) =>
        {
            Dispatcher.Invoke(() =>
            {
                BindPttJoystickBtn.IsEnabled = true;
                if (buttonIndex < 0)
                {
                    PttJoystickText.Text = before;
                    ShowChat(L.Get("ui.ptt.no_button_pressed"));
                    LogAction("PttJoystick", "no button pressed");
                    return;
                }
                _voiceChatManager.Ptt.SetJoystickButton(buttonIndex, device, deviceName);
                ShowPttJoystickBinding(buttonIndex, deviceName);
                SaveUiSetting("ptt_joystick_button", buttonIndex.ToString());
                SaveUiSetting("ptt_joystick_device", device.ToString());
                SaveUiSetting("ptt_joystick_device_name", deviceName);
                ShowChat(L.Get("ui.ptt.joystick_set", buttonIndex + 1, deviceName));
                LogAction("PttJoystick", $"button {buttonIndex} on {deviceName} ({device})");
            });
        });
    }

    private void ShowPttJoystickBinding(int buttonIndex, string? deviceName)
    {
        if (PttJoystickText == null) return;
        PttJoystickText.Text = L.Get("ui.ptt.button", buttonIndex + 1);
        PttJoystickText.ToolTip = string.IsNullOrEmpty(deviceName) ? null : deviceName;
    }

    /// <summary>The saved wheel button and its device, into the push-to-talk service.</summary>
    private void RestorePttJoystick()
    {
        var pttJoy = _localStore.GetCoachSetting("ui_ptt_joystick_button");
        if (string.IsNullOrEmpty(pttJoy) || !int.TryParse(pttJoy, out int joyBtn)) return;
        Guid.TryParse(_localStore.GetCoachSetting("ui_ptt_joystick_device"), out var device);
        var deviceName = _localStore.GetCoachSetting("ui_ptt_joystick_device_name");
        ShowPttJoystickBinding(joyBtn, deviceName);
        _voiceChatManager?.Ptt?.SetJoystickButton(joyBtn, device, deviceName);
    }

    private void InputVolume_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        _voiceChatManager?.Capture?.SetVolume((float)(e.NewValue / 100.0));
        if (!_isRestoringSettings) SaveUiSetting("input_volume", (e.NewValue / 100.0).ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    private void OutputVolume_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        _voiceChatManager?.Playback?.SetVolume((float)(e.NewValue / 100.0));
        if (!_isRestoringSettings) SaveUiSetting("output_volume", (e.NewValue / 100.0).ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    private void InputDevice_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_voiceChatManager == null || _isRestoringSettings) return;
        if (InputDeviceCombo.SelectedItem is ComboBoxItem item)
            SaveUiSetting("input_device", item.Content?.ToString() ?? "");
        RestartWakeWord();   // the wake word listens on this microphone too (MainWindow.WakeWord)
    }

    private void OutputDevice_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_voiceChatManager == null || _isRestoringSettings) return;
        if (OutputDeviceCombo.SelectedItem is ComboBoxItem item)
            SaveUiSetting("output_device", item.Content?.ToString() ?? "");
    }

    /// <summary>
    /// Select a ComboBox item by matching its Content text.
    /// Used to restore saved audio device selection.
    /// </summary>
    private void SelectComboItemByText(ComboBox combo, string text)
    {
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem item &&
                string.Equals(item.Content?.ToString(), text, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = i;
                return;
            }
        }
    }

    #endregion

    #region Chat & Community Tab

    private async Task LoadChatTabAsync()
    {
        LogAction("ChatTabLoad", $"IsLoggedIn={_apiClient.IsLoggedIn}, BaseUrl={_apiClient.BaseUrl}");

        if (!_apiClient.IsLoggedIn)
        {
            ChatOnlineUsersPanel.Children.Clear();
            ChatConversationsPanel.Children.Clear();
            ChatOnlineUsersPanel.Children.Add(new TextBlock
            {
                Text = L.Get("ui.chat.not_logged_in"),
                Foreground = new SolidColorBrush(Color.FromRgb(255, 217, 61)),
                FontSize = 10, FontWeight = FontWeights.SemiBold, Margin = new Thickness(8, 4, 8, 2)
            });
            ChatOnlineUsersPanel.Children.Add(new TextBlock
            {
                Text = L.Get("ui.chat.login_prompt"),
                Foreground = new SolidColorBrush(Color.FromArgb(0x60, 0xFF, 0xFF, 0xFF)),
                FontSize = 9, Margin = new Thickness(8, 0, 8, 4), TextWrapping = TextWrapping.Wrap
            });
            ChatHeaderText.Text = L.Get("ui.chat.login_to_chat");
            ChatMessagesPanel.Children.Clear();
            return;
        }

        // Show loading state
        ChatOnlineUsersPanel.Children.Clear();
        ChatOnlineUsersPanel.Children.Add(new TextBlock
        {
            Text = L.Get("ui.chat.loading"),
            Foreground = new SolidColorBrush(Color.FromArgb(0x80, 0x4E, 0xCD, 0xC4)),
            FontSize = 10, Margin = new Thickness(8, 4, 8, 4)
        });
        ChatConversationsPanel.Children.Clear();
        ChatConversationsPanel.Children.Add(new TextBlock
        {
            Text = L.Get("ui.chat.loading"),
            Foreground = new SolidColorBrush(Color.FromArgb(0x80, 0x4E, 0xCD, 0xC4)),
            FontSize = 10, Margin = new Thickness(8, 4, 8, 4)
        });

        // Load online users + conversations in parallel
        try
        {
            var onlineTask = _apiClient.GetOnlineUsersAsync();
            var convTask = _apiClient.GetConversationsAsync();
            await Task.WhenAll(onlineTask, convTask);

            var onlineUsers = onlineTask.Result;
            var conversations = convTask.Result;

            LogAction("ChatTabData", $"online={onlineUsers?.Count ?? -1}, convs={conversations?.Count ?? -1}");

            // Render online users
            ChatOnlineUsersPanel.Children.Clear();
            if (onlineUsers == null)
            {
                ChatOnlineUsersPanel.Children.Add(new TextBlock
                {
                    Text = L.Get("ui.chat.online_load_error"),
                    Foreground = new SolidColorBrush(Color.FromRgb(255, 107, 107)),
                    FontSize = 9, Margin = new Thickness(8, 4, 8, 4), TextWrapping = TextWrapping.Wrap
                });
            }
            else if (onlineUsers.Count > 0)
            {
                foreach (var user in onlineUsers)
                {
                    var name = user.TryGetValue("username", out var n) ? n?.ToString() ?? "?" : "?";
                    var userId = user.TryGetValue("user_id", out var id) ? Convert.ToInt32(id) : 0;
                    var source = user.TryGetValue("last_active_source", out var src) ? src?.ToString() : null;
                    var sourceIcon = source == "app" ? "🎮" : "🌐";

                    var btn = new Button
                    {
                        Content = $"{sourceIcon} {name}",
                        Tag = userId,
                        Background = new SolidColorBrush(Colors.Transparent),
                        Foreground = new SolidColorBrush(Colors.White),
                        BorderThickness = new Thickness(0),
                        Padding = new Thickness(8, 3, 8, 3),
                        FontSize = 10,
                        Cursor = System.Windows.Input.Cursors.Hand,
                        HorizontalContentAlignment = HorizontalAlignment.Left
                    };
                    btn.Click += OnlineUser_Click;
                    btn.MouseRightButtonUp += (s, ev) => ShowUserContextMenu(btn, userId, name);
                    ChatOnlineUsersPanel.Children.Add(btn);
                }
            }
            else
            {
                ChatOnlineUsersPanel.Children.Add(new TextBlock
                {
                    Text = L.Get("ui.chat.no_players_online"),
                    Foreground = new SolidColorBrush(Color.FromArgb(0x60, 0xFF, 0xFF, 0xFF)),
                    FontSize = 10, Margin = new Thickness(8, 4, 8, 4)
                });
            }

            // Also update Voice sub-tab online users panel
            VoiceOnlineUsersPanel.Children.Clear();
            if (onlineUsers != null && onlineUsers.Count > 0)
            {
                foreach (var user in onlineUsers)
                {
                    var name2 = user.TryGetValue("username", out var n2) ? n2?.ToString() ?? "?" : "?";
                    var source2 = user.TryGetValue("last_active_source", out var src2) ? src2?.ToString() : null;
                    var icon2 = source2 == "app" ? "🎮" : "🌐";
                    VoiceOnlineUsersPanel.Children.Add(new TextBlock
                    {
                        Text = $"{icon2} {name2}",
                        Foreground = new SolidColorBrush(Color.FromArgb(0xAA, 0xFF, 0xFF, 0xFF)),
                        FontSize = 9, Margin = new Thickness(8, 2, 8, 2)
                    });
                }
            }
            else
            {
                VoiceOnlineUsersPanel.Children.Add(new TextBlock
                {
                    Text = L.Get("ui.chat.nobody_online"),
                    Foreground = new SolidColorBrush(Color.FromArgb(0x60, 0xFF, 0xFF, 0xFF)),
                    FontSize = 9, Margin = new Thickness(8, 2, 8, 2)
                });
            }

            // Render conversations
            ChatConversationsPanel.Children.Clear();
            if (conversations == null)
            {
                ChatConversationsPanel.Children.Add(new TextBlock
                {
                    Text = L.Get("ui.chat.conversations_load_error"),
                    Foreground = new SolidColorBrush(Color.FromRgb(255, 107, 107)),
                    FontSize = 9, Margin = new Thickness(8, 4, 8, 4), TextWrapping = TextWrapping.Wrap
                });
            }
            else if (conversations.Count > 0)
            {
                foreach (var conv in conversations)
                {
                    var convId = conv.TryGetValue("id", out var cid) ? Convert.ToInt32(cid) : 0;
                    var partner = conv.TryGetValue("partner_name", out var p) ? p?.ToString() ?? "?" : "?";
                    var lastMsg = conv.TryGetValue("last_message", out var lm) ? lm?.ToString() ?? "" : "";
                    var unread = conv.TryGetValue("unread_count", out var ur) ? Convert.ToInt32(ur) : 0;

                    var text = unread > 0 ? $"🔴 {partner}: {Truncate(lastMsg, 25)}" : $"💬 {partner}: {Truncate(lastMsg, 25)}";

                    var btn = new Button
                    {
                        Content = text,
                        Tag = new int[] { convId },
                        Background = convId == _activeChatConversationId
                            ? new SolidColorBrush(Color.FromArgb(0x20, 0xE6, 0x39, 0x46))
                            : new SolidColorBrush(Colors.Transparent),
                        Foreground = new SolidColorBrush(Colors.White),
                        BorderThickness = new Thickness(0),
                        Padding = new Thickness(8, 4, 8, 4),
                        FontSize = 10,
                        Cursor = System.Windows.Input.Cursors.Hand,
                        HorizontalContentAlignment = HorizontalAlignment.Left
                    };
                    btn.Click += (s, e) =>
                    {
                        LogAction("ChatConversationClick", $"convId={convId}, partner={partner}");
                        _activeChatConversationId = convId;
                        _activeChatPartnerName = partner;
                        _pendingDmUserId = 0;
                        _ = LoadChatMessagesAsync(convId, partner);
                    };
                    ChatConversationsPanel.Children.Add(btn);
                }
            }
            else
            {
                ChatConversationsPanel.Children.Add(new TextBlock
                {
                    Text = L.Get("ui.chat.no_conversations"),
                    Foreground = new SolidColorBrush(Color.FromArgb(0x60, 0xFF, 0xFF, 0xFF)),
                    FontSize = 9, Margin = new Thickness(8, 4, 8, 4), TextWrapping = TextWrapping.Wrap
                });
            }
        }
        catch (Exception ex)
        {
            LogAction("ChatLoadError", $"{ex.GetType().Name}: {ex.Message}");
            System.Diagnostics.Debug.WriteLine($"[Chat] LoadChatTab error: {ex}");
            ChatOnlineUsersPanel.Children.Clear();
            ChatOnlineUsersPanel.Children.Add(new TextBlock
            {
                Text = L.Get("ui.chat.community_error", ex.Message),
                Foreground = new SolidColorBrush(Color.FromRgb(255, 107, 107)),
                FontSize = 9, Margin = new Thickness(8, 4, 8, 4), TextWrapping = TextWrapping.Wrap
            });
            ChatConversationsPanel.Children.Clear();
        }
    }

    private void ChatRefresh_Click(object sender, RoutedEventArgs e)
    {
        LogAction("ChatRefresh", "manual");
        _ = LoadChatTabAsync();
    }

    private async void OnlineUser_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is int userId && userId > 0)
        {
            LogAction("OnlineUserClick", $"userId={userId}");
            try
            {
                // Strip source icons (🎮/🌐) from button content to get clean name
                var partnerName = btn.Content?.ToString()?.Replace("🎮 ", "").Replace("🌐 ", "") ?? "?";
                await OpenDmAsync(userId, partnerName);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[Chat] Create conversation error: {ex.Message}");
            }
        }
    }

    private async Task LoadChatMessagesAsync(int conversationId, string partnerName)
    {
        LogAction("ChatLoadMessages", $"convId={conversationId}, partner={partnerName}");
        ChatHeaderText.Text = $"💬 {partnerName}";
        ChatMessageInput.IsEnabled = true;
        ChatMessagesPanel.Children.Clear();

        try
        {
            var messages = await _apiClient.GetMessagesAsync(conversationId);
            LogAction("ChatMessages", $"convId={conversationId}, count={messages?.Count ?? -1}");
            if (messages != null && messages.Count > 0)
            {
                foreach (var msg in messages)
                {
                    var senderName = msg.TryGetValue("sender_name", out var sn) ? sn?.ToString() ?? "" : "";
                    var body = msg.TryGetValue("body", out var b) ? b?.ToString() ?? "" : "";
                    var createdAt = msg.TryGetValue("created_at", out var ca) ? ca?.ToString() ?? "" : "";
                    var isMe = msg.TryGetValue("is_mine", out var im) && Convert.ToBoolean(im);

                    var msgPanel = new Border
                    {
                        Background = new SolidColorBrush(isMe
                            ? Color.FromArgb(0x15, 0xE6, 0x39, 0x46)
                            : Color.FromArgb(0x10, 0xFF, 0xFF, 0xFF)),
                        CornerRadius = new CornerRadius(6),
                        Padding = new Thickness(8, 4, 8, 4),
                        Margin = new Thickness(isMe ? 40 : 0, 2, isMe ? 0 : 40, 2),
                        HorizontalAlignment = isMe ? HorizontalAlignment.Right : HorizontalAlignment.Left
                    };

                    var stack = new StackPanel();
                    stack.Children.Add(new TextBlock
                    {
                        Text = $"{senderName} · {FormatChatTime(createdAt)}",
                        FontSize = 9,
                        Foreground = new SolidColorBrush(Color.FromArgb(0x60, 0xFF, 0xFF, 0xFF))
                    });
                    stack.Children.Add(new TextBlock
                    {
                        Text = body,
                        FontSize = 11,
                        Foreground = new SolidColorBrush(Colors.White),
                        TextWrapping = TextWrapping.Wrap
                    });

                    msgPanel.Child = stack;
                    ChatMessagesPanel.Children.Add(msgPanel);
                }
            }
            else if (messages != null && messages.Count == 0)
            {
                ChatMessagesPanel.Children.Add(new TextBlock
                {
                    Text = L.Get("ui.chat.no_messages"),
                    Foreground = new SolidColorBrush(Color.FromArgb(0x60, 0xFF, 0xFF, 0xFF)),
                    FontSize = 11, Margin = new Thickness(4, 20, 4, 0),
                    HorizontalAlignment = HorizontalAlignment.Center
                });
            }
            else
            {
                ChatMessagesPanel.Children.Add(new TextBlock
                {
                    Text = L.Get("ui.chat.messages_load_error"),
                    Foreground = new SolidColorBrush(Color.FromRgb(255, 107, 107)),
                    FontSize = 10, Margin = new Thickness(4, 20, 4, 0),
                    HorizontalAlignment = HorizontalAlignment.Center
                });
            }

            // Scroll to bottom
            ChatMessagesScroll.ScrollToEnd();

            // Mark as read
            if (messages != null && messages.Count > 0)
            {
                await _apiClient.MarkConversationReadAsync(conversationId);
                _unreadSeen[conversationId] = 0;
                _ = CheckChatUnreadAsync();   // the red count on the tab goes now, not a minute later
            }
        }
        catch (Exception ex)
        {
            LogAction("ChatLoadMessagesError", $"{ex.GetType().Name}: {ex.Message}");
            System.Diagnostics.Debug.WriteLine($"[Chat] LoadMessages error: {ex.Message}");
        }
    }

    private void ChatMessage_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Enter)
        {
            _ = SendChatMessageAsync();
        }
    }

    private void ChatMessageSend_Click(object sender, RoutedEventArgs e)
    {
        _ = SendChatMessageAsync();
    }

    private async Task SendChatMessageAsync()
    {
        if ((_activeChatConversationId <= 0 && _pendingDmUserId <= 0) || string.IsNullOrWhiteSpace(ChatMessageInput.Text))
            return;

        var message = ChatMessageInput.Text.Trim();
        LogAction("ChatSendMessage", $"convId={_activeChatConversationId}, pendingDm={_pendingDmUserId}, len={message.Length}");
        ChatMessageInput.Text = "";
        _chatSending = true;

        try
        {
            // A chat opened by clicking a name exists on the server only from its first message: a click alone left empty
            // chats with the other player (four of them in October 2026, one with the owner).
            if (_activeChatConversationId <= 0)
            {
                var created = await _apiClient.CreateConversationAsync(_pendingDmUserId);
                if (created == null || !created.TryGetValue("conversation_id", out var cid))
                    throw new InvalidOperationException(L.Get("ui.chat.messages_load_error"));
                _activeChatConversationId = Convert.ToInt32(cid);
                _pendingDmUserId = 0;
            }
            // A message the server did not take used to vanish: the box was emptied and nothing said so.
            if (!await _apiClient.SendMessageAsync(_activeChatConversationId, message))
                throw new InvalidOperationException(L.Get("ui.chat.not_sent"));
            await LoadChatMessagesAsync(_activeChatConversationId, _activeChatPartnerName);
            _ = LoadChatTabAsync();
        }
        catch (Exception ex)
        {
            LogAction("ChatSendFailed", ex.Message);
            if (string.IsNullOrEmpty(ChatMessageInput.Text)) ChatMessageInput.Text = message;
            ShowChat(L.Get("ui.chat.send_failed", ex.Message));
        }
        finally
        {
            _chatSending = false;
        }
    }

    private static string Truncate(string text, int maxLen)
    {
        if (string.IsNullOrEmpty(text)) return "";
        return text.Length <= maxLen ? text : text[..maxLen] + "...";
    }

    private static string FormatChatTime(string isoTime)
    {
        // Date and time as on the website's chat (22 November 2026: the app showed only the time, so an old message looked
        // like one of today), the date in the app's language
        if (!DateTime.TryParse(isoTime, out var dt)) return "";
        var culture = LocalizationService.Instance.Culture;
        return $"{dt.ToString("d", culture)} {dt.ToString("HH:mm", culture)}";
    }

    #endregion

    #region Chat Sub-Tabs & Voice Channel UI

    private void ChatSubTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn) return;
        var tag = btn.Tag?.ToString();
        LogAction("ChatSubTab", tag ?? "unknown");

        var isPaddock = tag == "paddock";
        var isText = tag == "text";
        var isForum = tag == "forum";
        var isSocial = tag == "social";
        var isGallery = tag == "gallery";
        var isVoice = !isPaddock && !isText && !isForum && !isSocial && !isGallery;
        ChatSubContent_Paddock.Visibility = isPaddock ? Visibility.Visible : Visibility.Collapsed;
        ChatSubContent_Text.Visibility = isText ? Visibility.Visible : Visibility.Collapsed;
        ChatSubContent_Voice.Visibility = isVoice ? Visibility.Visible : Visibility.Collapsed;
        ChatSubContent_Forum.Visibility = isForum ? Visibility.Visible : Visibility.Collapsed;
        ChatSubContent_Social.Visibility = isSocial ? Visibility.Visible : Visibility.Collapsed;
        DashContentGallery.Visibility = isGallery ? Visibility.Visible : Visibility.Collapsed;

        // Style active/inactive
        var activeBg = new SolidColorBrush(Color.FromArgb(0x30, 0xE6, 0x39, 0x46));
        var inactiveBg = new SolidColorBrush(Colors.Transparent);
        var activeFg = new SolidColorBrush(Colors.White);
        var inactiveFg = new SolidColorBrush(Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF));

        ChatSubTabPaddock.Background = isPaddock ? activeBg : inactiveBg;
        ChatSubTabPaddock.Foreground = isPaddock ? activeFg : inactiveFg;
        ChatSubTabText.Background = isText ? activeBg : inactiveBg;
        ChatSubTabText.Foreground = isText ? activeFg : inactiveFg;
        ChatSubTabVoice.Background = isVoice ? activeBg : inactiveBg;
        ChatSubTabVoice.Foreground = isVoice ? activeFg : inactiveFg;
        ChatSubTabForum.Background = isForum ? activeBg : inactiveBg;
        ChatSubTabForum.Foreground = isForum ? activeFg : inactiveFg;
        ChatSubTabSocial.Background = isSocial ? activeBg : inactiveBg;
        ChatSubTabSocial.Foreground = isSocial ? activeFg : inactiveFg;
        ChatSubTabGallery.Background = isGallery ? activeBg : inactiveBg;
        ChatSubTabGallery.Foreground = isGallery ? activeFg : inactiveFg;

        // Load voice channels when switching to Voice tab
        if (isVoice)
        {
            _ = LoadVoiceChannelListAsync();
        }
        if (isForum) _ = LoadForumListAsync();
        if (isSocial) _ = LoadSocialAsync();
        if (isGallery) _ = LoadGalleryTabAsync();
        if (isPaddock) LoadPaddockSubTab();
    }

    /// <summary>The Paddock, the first sub-tab of Community: the timeline and the drivers you meet in it.</summary>
    private void LoadPaddockSubTab()
    {
        _ = LoadFredCommunityTabAsync();
        _ = LoadPaddockAsync();
    }

    private async Task LoadVoiceChannelListAsync()
    {
        if (!_apiClient.IsLoggedIn)
        {
            LogAction("VoiceChannelLoad", "skipped: not logged in");
            return;
        }

        try
        {
            LogAction("VoiceChannelLoad", "fetching...");
            var channelsJson = await _apiClient.GetVoiceChannelsAsync();
            LogAction("VoiceChannelLoad", $"result={channelsJson.HasValue}");
            VoiceChannelListPanel.Children.Clear();

            // Parse channels from JsonElement. A team room has a lock (has_password); unlocked: this driver gave its password.
            var channelList = new List<(VoiceRoomTag room, bool race, int participants)>();
            if (channelsJson.HasValue && channelsJson.Value.TryGetProperty("channels", out var chArr))
            {
                static bool Flag(JsonElement ch, string name) => ch.TryGetProperty(name, out var v)
                    && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.Number && v.GetInt32() != 0);
                foreach (var ch in chArr.EnumerateArray())
                {
                    var name = ch.TryGetProperty("name", out var n) ? n.GetString() ?? "Kanaal" : "Kanaal";
                    var id = ch.TryGetProperty("id", out var i) ? i.GetInt32() : 0;
                    var pc = ch.TryGetProperty("participant_count", out var p) ? p.GetInt32() : 0;
                    bool locked = Flag(ch, "has_password");
                    bool race = ch.TryGetProperty("channel_type", out var type) && type.GetString() == "race";
                    channelList.Add((new VoiceRoomTag(id, name, locked, !locked || Flag(ch, "unlocked")), race, pc));
                }
            }

            if (channelList.Count > 0)
            {
                foreach (var (room, race, participants) in channelList)
                {

                    var isCurrentChannel = _voiceChatManager.RoomChannelId == room.Id || _voiceChatManager.TeamChannelId == room.Id;

                    var btn = new Button
                    {
                        Content = $"{RoomIcon(room.Locked, race)} {room.Name} ({participants})",
                        Tag = room,
                        ToolTip = room.Locked ? L.Get("ui.voice.locked_tip") : null,
                        Background = isCurrentChannel
                            ? new SolidColorBrush(Color.FromArgb(0x30, 0x4E, 0xCD, 0xC4))
                            : new SolidColorBrush(Colors.Transparent),
                        Foreground = new SolidColorBrush(Colors.White),
                        BorderThickness = new Thickness(0),
                        Padding = new Thickness(10, 6, 10, 6),
                        FontSize = 11,
                        Cursor = System.Windows.Input.Cursors.Hand,
                        HorizontalContentAlignment = HorizontalAlignment.Left,
                        Margin = new Thickness(4, 2, 4, 2)
                    };
                    btn.Click += VoiceJoinChannel_Click;
                    VoiceChannelListPanel.Children.Add(btn);
                }
            }
            else
            {
                VoiceChannelListPanel.Children.Add(new TextBlock
                {
                    Text = L.Get("ui.voice.no_channels"),
                    Foreground = new SolidColorBrush(Color.FromArgb(0x60, 0xFF, 0xFF, 0xFF)),
                    FontSize = 10, Margin = new Thickness(8, 4, 8, 4)
                });
            }

            UpdateVoiceSubTabState();
        }
        catch (Exception ex)
        {
            LogAction("VoiceChannelError", $"{ex.GetType().Name}: {ex.Message}");
            System.Diagnostics.Debug.WriteLine($"[VoiceChannel] Load error: {ex.Message}");
            VoiceChannelListPanel.Children.Clear();
            VoiceChannelListPanel.Children.Add(new TextBlock
            {
                Text = $"⚠️ {ex.Message}",
                Foreground = new SolidColorBrush(Color.FromRgb(255, 107, 107)),
                FontSize = 9, Margin = new Thickness(8, 4, 8, 4), TextWrapping = TextWrapping.Wrap
            });
        }
    }

    private async void VoiceJoinChannel_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn) return;
        LogAction("VoiceJoinChannel", $"tag={btn.Tag}");
        if (!_apiClient.IsLoggedIn)
        {
            SetVoiceStatus(L.Get("ui.voice.login_first"));
            return;
        }

        // A room from the list (a team room asks its password first), or a bare id
        if (btn.Tag is VoiceRoomTag room)
        {
            if (room.Locked) await JoinLockedRoomAsync(room);
            else await JoinVoiceRoomAsync(room.Id, room.Name, teamRoom: false);
            return;
        }
        int channelId;
        if (btn.Tag is int cid)
            channelId = cid;
        else if (btn.Tag != null && int.TryParse(btn.Tag.ToString(), out var parsed))
            channelId = parsed;
        else
        {
            System.Diagnostics.Debug.WriteLine($"[VoiceJoin] Invalid Tag type: {btn.Tag?.GetType()?.Name ?? "null"} value: {btn.Tag}");
            SetVoiceStatus(L.Get("ui.voice.invalid_channel"));
            return;
        }
        await JoinVoiceRoomAsync(channelId, null, teamRoom: false);
    }

    /// <summary>Into a room: the chosen devices, the voice server, then the room. A team room's password was given before.</summary>
    private async Task JoinVoiceRoomAsync(int channelId, string? name, bool teamRoom)
    {
        System.Diagnostics.Debug.WriteLine($"[VoiceJoin] Joining channel {channelId}...");
        SetVoiceStatus(L.Get("ui.voice.connecting"));

        try
        {
            // Apply device selections before connecting
            if (InputDeviceCombo.SelectedItem is ComboBoxItem inDev && inDev.Tag is int inIdx)
                _voiceChatManager.Capture.SetInputDevice(inIdx);
            if (OutputDeviceCombo.SelectedItem is ComboBoxItem outDev && outDev.Tag is int outIdx)
                _voiceChatManager.Playback.SetOutputDevice(outIdx);

            if (!_voiceChatManager.IsConnected)
            {
                SetVoiceStatus(L.Get("ui.voice.signaling_connecting"));
                await _voiceChatManager.ConnectSignalingAsync();
            }

            SetVoiceStatus(L.Get("ui.voice.joining_channel"));
            await _voiceChatManager.JoinChannelAsync(channelId, name, teamRoom);
            UpdateVoiceSubTabState();
            _ = LoadVoiceChannelListAsync(); // Refresh channel list
            SetVoiceStatus(L.Get("ui.voice.connected"));
            ShowChat(L.Get("ui.voice.connected_chat"));
        }
        catch (Exception ex)
        {
            // In sync.log, so a bug report says why (BR-00001 had only "VoiceJoinChannel: tag=3" three times).
            LogAction("VoiceJoinError", $"channel {channelId}: {ex.GetType().Name}: {ex.Message}");
            SetVoiceStatus(L.Get("ui.voice.error", ex.Message));
            ShowChat(L.Get("ui.voice.error_chat", ex.Message));
            UpdateVoiceSubTabState();
        }
    }

    private void SetVoiceStatus(string text)
    {
        // Show status in Voice sub-tab (visible when not connected)
        if (VoiceSubStatusText != null)
            VoiceSubStatusText.Text = text;
        System.Diagnostics.Debug.WriteLine($"[VoiceStatus] {text}");
    }

    private async void VoiceLeaveChannel_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            // Run leave on background thread with timeout to prevent UI freeze
            var leaveTask = Task.Run(async () =>
            {
                await _voiceChatManager.LeaveChannelAsync();
                await _voiceChatManager.DisconnectSignalingAsync();
            });

            await Task.WhenAny(leaveTask, Task.Delay(5000));

            if (!leaveTask.IsCompleted)
            {
                System.Diagnostics.Debug.WriteLine("[VoiceChat] Leave timed out after 5s");
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[VoiceChat] Leave error: {ex.Message}");
        }

        UpdateVoiceSubTabState();
        _ = LoadVoiceChannelListAsync(); // Refresh
        ShowChat(L.Get("ui.chat.voice_disconnected"));
    }

    private async void VoiceCreateChannel_Click(object sender, RoutedEventArgs e)
    {
        if (!_apiClient.IsLoggedIn)
        {
            SetVoiceStatus(L.Get("ui.voice.login_first"));
            return;
        }
        // A channel of the player's own, joined at once: the server closes every empty channel but the PitCrew Lobby
        // (15 Oct 2026; until then this button only refreshed the list). With a password it is a team room (26 Oct 2026),
        // remembered for the quick switch.
        int? created = null;
        string? roomName = null, roomPassword = null;
        ShowRoomDialog(L.Get("ui.voice.new_channel_title"), L.Get("ui.voice.new_channel_text"),
            L.Get("ui.voice.new_channel_create"), L.Get("ui.voice.new_channel_cancel"), askName: true, presetName: null,
            passwordRequired: false, firstProblem: null, submit: async (name, password) =>
            {
                var (id, error) = await _apiClient.CreateVoiceChannelAsync(name, password.Length > 0 ? password : null);
                LogAction("VoiceCreateChannel", id is int cid ? $"channel {cid}{(password.Length > 0 ? " (team room)" : "")}"
                    : $"failed: {error}");
                created = id;
                roomName = name;
                roomPassword = password.Length > 0 ? password : null;
                return id == null ? L.Get("ui.voice.new_channel_failed") : null;
            });
        if (created is int channelId)
        {
            if (roomPassword != null) TeamRooms.Save(roomName!, roomPassword);
            await JoinVoiceRoomAsync(channelId, roomName, teamRoom: roomPassword != null);
        }
        else
            _ = LoadVoiceChannelListAsync();
    }

    private void VoiceSubAudioMode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_voiceChatManager == null || _syncingVoiceMode) return;
        if (VoiceSubAudioMode.SelectedItem is not ComboBoxItem item) return;
        var mode = (item.Tag as string) switch
        {
            "Mute" => AudioMode.Mute,
            "OpenMic" => AudioMode.OpenMic,
            _ => AudioMode.PushToTalk
        };
        _voiceChatManager.SetAudioMode(mode);

        // Sync with Geluid tab
        for (int i = 0; i < AudioModeCombo.Items.Count; i++)
        {
            if (AudioModeCombo.Items[i] is ComboBoxItem ami && (ami.Tag as string) == (item.Tag as string))
            {
                AudioModeCombo.SelectedIndex = i;
                break;
            }
        }
    }

    private DateTime _lastPttMutedHint = DateTime.MinValue;
    private bool _syncingVoiceMode;

    /// <summary>
    /// Mutes or unmutes the microphone. Unmuting goes back to the saved mode (push-to-talk unless open mic was chosen).
    /// </summary>
    private void VoiceSubMute_Click(object sender, RoutedEventArgs e)
    {
        if (_voiceChatManager == null) return;
        if (_voiceChatManager.CurrentAudioMode == AudioMode.Mute || _voiceChatManager.IsMuted)
        {
            var saved = _localStore.GetCoachSetting("ui_audio_mode");
            _voiceChatManager.SetMuted(false);
            _voiceChatManager.SetAudioMode(saved is "openmic" or "open" ? AudioMode.OpenMic : AudioMode.PushToTalk);
        }
        else
        {
            _voiceChatManager.SetAudioMode(AudioMode.Mute);
        }
        UpdateVoiceMuteButton();
    }

    /// <summary>
    /// The button shows the microphone as it is, not what a click does: it showed 🔇 while the microphone was on, so on
    /// 9 Oct 2026 a click to "unmute" muted the driver for a whole race. The mode list next to it follows too.
    /// </summary>
    private void UpdateVoiceMuteButton()
    {
        if (_voiceChatManager == null || VoiceSubMuteBtn == null) return;
        var mode = _voiceChatManager.CurrentAudioMode;
        bool muted = mode == AudioMode.Mute || _voiceChatManager.IsMuted;
        VoiceSubMuteBtn.Content = muted ? "🔇" : "🎤";
        VoiceSubMuteBtn.Background = new SolidColorBrush(muted ? Color.FromArgb(0xC0, 0xE0, 0x40, 0x40) : Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF));
        VoiceSubMuteBtn.ToolTip = L.Get(muted ? "ui.voice.mic_off_tip" : "ui.voice.mic_on_tip");

        string tag = mode switch { AudioMode.Mute => "Mute", AudioMode.OpenMic => "OpenMic", _ => "PushToTalk" };
        if (muted) tag = "Mute";
        for (int i = 0; i < VoiceSubAudioMode.Items.Count; i++)
        {
            if (VoiceSubAudioMode.Items[i] is ComboBoxItem item && (item.Tag as string) == tag && VoiceSubAudioMode.SelectedIndex != i)
            {
                _syncingVoiceMode = true;
                try { VoiceSubAudioMode.SelectedIndex = i; } finally { _syncingVoiceMode = false; }
                break;
            }
        }
    }

    private void VoiceSubVolume_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_voiceChatManager == null) return;
        var vol = (float)(VoiceSubVolumeSlider.Value / 100.0);
        _voiceChatManager.Playback.SetVolume(vol);
        if (VoiceSubVolumeText != null)
            VoiceSubVolumeText.Text = $"{(int)VoiceSubVolumeSlider.Value}%";

        // Sync with Geluid tab
        OutputVolumeSlider.Value = VoiceSubVolumeSlider.Value;
    }

    private void UpdateVoiceSubTabState()
    {
        var connected = _voiceChatManager?.IsConnected == true && _voiceChatManager.CurrentChannelId.HasValue;
        VoiceNotConnectedPanel.Visibility = connected ? Visibility.Collapsed : Visibility.Visible;
        VoiceConnectedPanel.Visibility = connected ? Visibility.Visible : Visibility.Collapsed;

        UpdateVoiceQuickSwitch();
        if (connected)
        {
            UpdateVoiceMuteButton();
            var current = _voiceChatManager!;
            // Both rooms when we are in two: "🏁 Race · 🔒 Team"
            var names = new List<string>();
            if (current.RoomChannelId is int room) names.Add("🏁 " + (current.RoomChannelName ?? L.Get("ui.voice.channel_name", room)));
            if (current.TeamChannelId is int team) names.Add("🔒 " + (current.TeamChannelName ?? L.Get("ui.voice.channel_name", team)));
            VoiceChannelName.Text = string.Join("  ·  ", names);
            var peers = _voiceChatManager.ConnectedPeers;
            var total = peers.Count + 1; // +1 for self
            VoiceChannelInfo.Text = L.Get("ui.voice.participants", total);
        }
    }

    #endregion

    #region User Context Menu (Friend/Mute/Block)

    private void ShowUserContextMenu(FrameworkElement target, int userId, string username)
    {
        var menu = new ContextMenu
        {
            Background = new SolidColorBrush(Color.FromRgb(42, 42, 62)),
            Foreground = new SolidColorBrush(Colors.White),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1)
        };

        var addFriend = new MenuItem { Header = L.Get("ui.relationship.add_friend"), Tag = new object[] { userId, "friend" } };
        addFriend.Click += UserRelationship_Click;

        var mute = new MenuItem { Header = L.Get("ui.relationship.mute"), Tag = new object[] { userId, "muted" } };
        mute.Click += UserRelationship_Click;

        var block = new MenuItem { Header = L.Get("ui.relationship.block"), Tag = new object[] { userId, "blocked" } };
        block.Click += UserRelationship_Click;

        var dmItem = new MenuItem { Header = L.Get("ui.relationship.send_message"), Tag = userId };
        dmItem.Click += async (s, e) =>
        {
            // Start or open DM conversation with this user
            try
            {
                // Switch to text sub-tab
                ChatSubTab_Click(ChatSubTabText, new RoutedEventArgs());
                await OpenDmAsync(userId, username);
            }
            catch (Exception ex)
            {
                ShowChat(L.Get("ui.relationship.dm_error", ex.Message));
            }
        };

        var profileItem = new MenuItem { Header = L.Get("ui.profile.open") };
        profileItem.Click += async (s, e) => await ShowPlayerAsync(userId);

        menu.Items.Add(profileItem);
        menu.Items.Add(dmItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(addFriend);
        menu.Items.Add(mute);
        menu.Items.Add(block);

        target.ContextMenu = menu;
        menu.IsOpen = true;
    }

    private async void UserRelationship_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem item || item.Tag is not object[] args || args.Length < 2) return;

        var userId = Convert.ToInt32(args[0]);
        var relType = args[1]?.ToString() ?? "";

        try
        {
            var success = await _apiClient.AddRelationshipAsync(userId, relType);
            if (success)
            {
                if (relType == "friend")
                {
                    ShowChat(L.Get("ui.social.request_sent"));   // a friendship takes two
                    return;
                }
                var label = relType switch
                {
                    "muted" => L.Get("ui.relationship.muted"),
                    "blocked" => L.Get("ui.relationship.blocked"),
                    _ => relType
                };
                ShowChat(L.Get("ui.relationship.user_action", label));
            }
            else
            {
                ShowChat(L.Get("ui.relationship.action_failed"));
            }
        }
        catch (Exception ex)
        {
            ShowChat(L.Get("ui.error.generic", ex.Message));
        }
    }

    #endregion

    #region Leaderboard Tab

    private int _leaderboardActiveSubTab;
    private bool _trackListLoaded;

    private async Task LoadLeaderboardTabAsync()
    {
        await LoadLeaderboardSubTabAsync(_leaderboardActiveSubTab);
    }

    private void LeaderboardSubTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn) return;
        if (!int.TryParse(btn.Tag?.ToString(), out var index)) return;
        LogAction("LeaderboardSubTab", index.ToString());
        SetLeaderboardActiveSubTab(index);
        _ = LoadLeaderboardSubTabAsync(index);
    }

    private void SetLeaderboardActiveSubTab(int index)
    {
        _leaderboardActiveSubTab = index;

        var tabs = new[] { LbSubTabXp, LbSubTabSafety, LbSubTabTrack, LbSubTabQuiz, LbSubTabDrift, LbSubTabDestruction, LbSubTabRally,
            LbSubTabServer };
        // The three drive modes and the PitCrew server share one panel (MainWindow.LeaderboardModes.cs)
        var contents = new FrameworkElement[] { LbContentXp, LbContentSafety, LbContentTrack, LbContentQuiz,
            LbContentModes, LbContentModes, LbContentModes, LbContentModes };

        var activeBg = new SolidColorBrush(Color.FromArgb(0x30, 0xE6, 0x39, 0x46));
        var inactiveBg = new SolidColorBrush(Colors.Transparent);
        var activeFg = new SolidColorBrush(Colors.White);
        var inactiveFg = new SolidColorBrush(Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF));

        for (int i = 0; i < tabs.Length; i++)
        {
            tabs[i].Background = i == index ? activeBg : inactiveBg;
            tabs[i].Foreground = i == index ? activeFg : inactiveFg;
        }
        foreach (var c in contents.Distinct()) c.Visibility = Visibility.Collapsed;
        contents[index].Visibility = Visibility.Visible;
    }

    private async Task LoadLeaderboardSubTabAsync(int index)
    {
        if (!_apiClient.IsLoggedIn)
        {
            LeaderboardXpPanel.Children.Clear();
            LeaderboardXpPanel.Children.Add(new TextBlock { Text = L.Get("ui.leaderboard.login_prompt"), Foreground = new SolidColorBrush(Color.FromArgb(0x60, 0xFF, 0xFF, 0xFF)), FontSize = 11 });
            return;
        }

        try
        {
            switch (index)
            {
                case 0: await LoadLeaderboardXpAsync(); break;
                case 1: await LoadLeaderboardSafetyAsync(); break;
                case 2: await LoadLeaderboardTrackAsync(); break;
                case 3: await LoadLeaderboardQuizAsync(); break;
                case 4: await LoadModeLeaderboardAsync("drift"); break;
                case 5: await LoadModeLeaderboardAsync("destruction"); break;
                case 6: await LoadModeLeaderboardAsync("rally"); break;
                case 7: await LoadModeLeaderboardAsync("server"); break;
            }
        }
        catch (Exception ex)
        {
            LogAction("LeaderboardLoadError", ex.Message);
            System.Diagnostics.Debug.WriteLine($"[Leaderboard] Load error: {ex.Message}");
        }
    }

    private async Task LoadLeaderboardXpAsync()
    {
        LeaderboardXpPanel.Children.Clear();
        var xpData = await _apiClient.GetLeaderboardXpAsync();
        if (xpData.HasValue && xpData.Value.TryGetProperty("leaderboard", out var xpArr))
        {
            int rank = 1;
            foreach (var entry in xpArr.EnumerateArray())
            {
                var name = entry.TryGetProperty("username", out var u) ? u.GetString() ?? "?" : "?";
                var xp = entry.TryGetProperty("total_xp", out var x) ? SafeGetInt(x)
                    : entry.TryGetProperty("xp", out var x2) ? SafeGetInt(x2) : 0;
                // The level is a name (rating_calculator.XP_LEVELS: Rookie ... Legend); read as a number it was "Lv.0" for everyone
                var level = GetJsonString(entry, "xp_level");
                var medal = rank <= 3 ? new[] { "🥇", "🥈", "🥉" }[rank - 1] : $"#{rank}";
                LeaderboardXpPanel.Children.Add(new TextBlock
                {
                    Text = $"{medal} {name} — {xp:N0} XP" + (string.IsNullOrEmpty(level) ? "" : $" ({level})"),
                    Foreground = new SolidColorBrush(rank <= 3 ? Colors.White : Color.FromArgb(0xB0, 0xFF, 0xFF, 0xFF)),
                    FontSize = rank <= 3 ? 13 : 11,
                    FontWeight = rank <= 3 ? FontWeights.Bold : FontWeights.Normal,
                    Margin = new Thickness(0, 2, 0, 2)
                });
                rank++;
            }
        }
        else
        {
            LeaderboardXpPanel.Children.Add(new TextBlock { Text = L.Get("ui.leaderboard.no_data"), Foreground = new SolidColorBrush(Color.FromArgb(0x60, 0xFF, 0xFF, 0xFF)), FontSize = 11 });
        }
    }

    private async Task LoadLeaderboardSafetyAsync()
    {
        LeaderboardSafetyPanel.Children.Clear();
        var safetyData = await _apiClient.GetLeaderboardSafetyAsync();
        if (safetyData.HasValue && safetyData.Value.TryGetProperty("leaderboard", out var safetyArr))
        {
            int rank = 1;
            foreach (var entry in safetyArr.EnumerateArray())
            {
                var name = entry.TryGetProperty("username", out var u) ? u.GetString() ?? "?" : "?";
                var rating = entry.TryGetProperty("safety_rating", out var sr) ? SafeGetDouble(sr) : 0;
                var safetyClass = entry.TryGetProperty("safety_class", out var sc) ? sc.GetString() ?? "" : "";
                var medal = rank <= 3 ? new[] { "🥇", "🥈", "🥉" }[rank - 1] : $"#{rank}";
                LeaderboardSafetyPanel.Children.Add(new TextBlock
                {
                    Text = $"{medal} {name} — {rating:F2} SR ({safetyClass})",
                    Foreground = new SolidColorBrush(rank <= 3 ? Colors.White : Color.FromArgb(0xB0, 0xFF, 0xFF, 0xFF)),
                    FontSize = rank <= 3 ? 13 : 11,
                    FontWeight = rank <= 3 ? FontWeights.Bold : FontWeights.Normal,
                    Margin = new Thickness(0, 2, 0, 2)
                });
                rank++;
            }
        }
        else
        {
            LeaderboardSafetyPanel.Children.Add(new TextBlock { Text = L.Get("ui.leaderboard.no_data"), Foreground = new SolidColorBrush(Color.FromArgb(0x60, 0xFF, 0xFF, 0xFF)), FontSize = 11 });
        }
    }

    private async Task LoadLeaderboardTrackAsync()
    {
        // Load tracks list into ComboBox (once): every layout with valid laps, as the track selector names it.
        if (!_trackListLoaded)
        {
            var tracksData = await _apiClient.GetAllTracksAsync();
            if (tracksData.HasValue && tracksData.Value.TryGetProperty("tracks", out var tracksArr))
            {
                TrackLeaderboardCombo.Items.Clear();
                var items = new List<(TrackSelectorItem Track, int Laps)>();
                foreach (var track in tracksArr.EnumerateArray())
                {
                    var item = new TrackSelectorItem(GetJsonString(track, "track_name"), GetJsonString(track, "track_variation"),
                                                     GetJsonString(track, "game_name"));
                    int laps = GetJsonInt(track, "total_laps");
                    if (item.TrackName.Length > 0 && laps > 0) items.Add((item, laps));
                }
                foreach (var (track, laps) in items.OrderBy(t => t.Track.ToString(), StringComparer.CurrentCultureIgnoreCase))
                    TrackLeaderboardCombo.Items.Add(new ComboBoxItem { Content = L.Get("ui.leaderboard.name_laps", track.ToString(), laps), Tag = track });
                _trackListLoaded = true;
                // Start on the track the dashboard shows, else the first.
                var current = TrackLeaderboardCombo.Items.OfType<ComboBoxItem>()
                    .FirstOrDefault(i => i.Tag is TrackSelectorItem t && t.TrackName == _selectedTrack && t.TrackVariation == _selectedTrackVariation);
                if (current != null) TrackLeaderboardCombo.SelectedItem = current;
                else if (TrackLeaderboardCombo.Items.Count > 0) TrackLeaderboardCombo.SelectedIndex = 0;
            }
            else
            {
                LeaderboardTrackPanel.Children.Clear();
                LeaderboardTrackPanel.Children.Add(new TextBlock { Text = L.Get("ui.leaderboard.no_circuits"), Foreground = new SolidColorBrush(Color.FromArgb(0x60, 0xFF, 0xFF, 0xFF)), FontSize = 11 });
            }
        }
    }

    private bool _trackLeaderboardCarsLoading;
    /// <summary>The class the track leaderboard shows; "" all classes.</summary>
    private string _trackLeaderboardClass = "";

    private void TrackLeaderboardCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TrackLeaderboardCombo.SelectedItem is not ComboBoxItem { Tag: TrackSelectorItem track }) return;
        _ = LoadTrackLeaderboardDataAsync(track, "", refreshCars: true, refreshClasses: true);
    }

    private void TrackLeaderboardClassCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_trackLeaderboardCarsLoading || TrackLeaderboardCombo.SelectedItem is not ComboBoxItem { Tag: TrackSelectorItem track }
            || TrackLeaderboardClassCombo.SelectedItem is not ComboBoxItem classItem) return;
        _trackLeaderboardClass = classItem.Tag as string ?? "";
        _ = LoadTrackLeaderboardDataAsync(track, "", refreshCars: true);
    }

    /// <summary>A class as the game names it ("GT3_Gen2"), as it is read.</summary>
    private static string ClassLabel(string carClass) => carClass.Replace('_', ' ');

    private void TrackLeaderboardCarCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_trackLeaderboardCarsLoading || TrackLeaderboardCombo.SelectedItem is not ComboBoxItem { Tag: TrackSelectorItem track }
            || TrackLeaderboardCarCombo.SelectedItem is not ComboBoxItem carItem) return;
        _ = LoadTrackLeaderboardDataAsync(track, carItem.Tag as string ?? "", refreshCars: false);
    }

    /// <summary>
    /// The best lap per driver and car on one layout, optionally for one car. It used to send the variation of the track chosen
    /// for Jack and Carlo, so every other track came back empty, and it showed one line per driver whatever the car.
    /// </summary>
    private async Task LoadTrackLeaderboardDataAsync(TrackSelectorItem track, string car, bool refreshCars, bool refreshClasses = false)
    {
        LeaderboardTrackPanel.Children.Clear();
        LeaderboardTrackPanel.Children.Add(new TextBlock { Text = L.Get("ui.leaderboard.loading"), Foreground = new SolidColorBrush(Color.FromArgb(0x60, 0xFF, 0xFF, 0xFF)), FontSize = 11 });

        if (refreshClasses)
        {
            // Another track: its classes, and the board opens on the one with the most drivers (the server lists that first)
            var all = await _apiClient.GetTrackLeaderboardAsync(track.TrackName, track.TrackVariation);
            _trackLeaderboardCarsLoading = true;
            try
            {
                TrackLeaderboardClassCombo.Items.Clear();
                TrackLeaderboardClassCombo.Items.Add(new ComboBoxItem { Content = L.Get("ui.leaderboard.all_classes"), Tag = "" });
                if (all.HasValue && all.Value.TryGetProperty("classes", out var classesArr) && classesArr.ValueKind == System.Text.Json.JsonValueKind.Array)
                    foreach (var c in classesArr.EnumerateArray())
                    {
                        var cls = GetJsonString(c, "car_class");
                        if (cls.Length > 0)
                            TrackLeaderboardClassCombo.Items.Add(new ComboBoxItem { Content = L.Get("ui.leaderboard.name_laps", ClassLabel(cls), GetJsonInt(c, "laps")), Tag = cls });
                    }
                TrackLeaderboardClassCombo.SelectedIndex = TrackLeaderboardClassCombo.Items.Count > 1 ? 1 : 0;
                TrackLeaderboardClassCombo.IsEnabled = TrackLeaderboardClassCombo.Items.Count > 1;
                _trackLeaderboardClass = (TrackLeaderboardClassCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
            }
            finally
            {
                _trackLeaderboardCarsLoading = false;
            }
        }

        var data = await _apiClient.GetTrackLeaderboardAsync(track.TrackName, track.TrackVariation, car, _trackLeaderboardClass);
        LeaderboardTrackPanel.Children.Clear();

        if (refreshCars)
        {
            _trackLeaderboardCarsLoading = true;
            try
            {
                TrackLeaderboardCarCombo.Items.Clear();
                TrackLeaderboardCarCombo.Items.Add(new ComboBoxItem { Content = L.Get("ui.leaderboard.all_cars"), Tag = "" });
                if (data.HasValue && data.Value.TryGetProperty("cars", out var carsArr) && carsArr.ValueKind == System.Text.Json.JsonValueKind.Array)
                    foreach (var c in carsArr.EnumerateArray())
                    {
                        var carName = GetJsonString(c, "car_name");
                        if (carName.Length > 0)
                            TrackLeaderboardCarCombo.Items.Add(new ComboBoxItem { Content = L.Get("ui.leaderboard.name_laps", carName, GetJsonInt(c, "laps")), Tag = carName });
                    }
                TrackLeaderboardCarCombo.SelectedIndex = 0;
                TrackLeaderboardCarCombo.IsEnabled = TrackLeaderboardCarCombo.Items.Count > 1;
            }
            finally
            {
                _trackLeaderboardCarsLoading = false;
            }
        }

        if (data.HasValue && data.Value.TryGetProperty("leaderboard", out var lbArr))
        {
            int rank = 1;
            foreach (var entry in lbArr.EnumerateArray())
            {
                var name = entry.TryGetProperty("username", out var u) ? u.GetString() ?? "?" : "?";
                var formatted = entry.TryGetProperty("formatted", out var f) ? f.GetString() ?? "—" : "—";
                var laps = GetJsonInt(entry, "laps");
                var carName = GetJsonString(entry, "car_name");
                // All classes: the class after the car, so a GT3 time next to a GT4 one reads as such
                var carClass = GetJsonString(entry, "car_class");
                if (_trackLeaderboardClass.Length == 0 && carClass.Length > 0) carName += $" ({ClassLabel(carClass)})";
                var medal = rank <= 3 ? new[] { "🥇", "🥈", "🥉" }[rank - 1] : $"#{rank}";
                LeaderboardTrackPanel.Children.Add(new TextBlock
                {
                    Text = L.Get("ui.leaderboard.row", medal, name, carName, formatted, laps),
                    Foreground = new SolidColorBrush(rank <= 3 ? Colors.White : Color.FromArgb(0xB0, 0xFF, 0xFF, 0xFF)),
                    FontSize = rank <= 3 ? 13 : 11,
                    FontWeight = rank <= 3 ? FontWeights.Bold : FontWeights.Normal,
                    Margin = new Thickness(0, 2, 0, 2)
                });
                rank++;
            }
            if (rank == 1)
            {
                LeaderboardTrackPanel.Children.Add(new TextBlock { Text = L.Get("ui.leaderboard.no_lap_times"), Foreground = new SolidColorBrush(Color.FromArgb(0x60, 0xFF, 0xFF, 0xFF)), FontSize = 11 });
            }
        }
        else
        {
            LeaderboardTrackPanel.Children.Add(new TextBlock { Text = L.Get("ui.leaderboard.no_data"), Foreground = new SolidColorBrush(Color.FromArgb(0x60, 0xFF, 0xFF, 0xFF)), FontSize = 11 });
        }
    }

    private async Task LoadLeaderboardQuizAsync()
    {
        LeaderboardQuizPanel.Children.Clear();
        var lb = await _apiClient.GetQuizLeaderboardAsync();
        if (lb.HasValue && lb.Value.TryGetProperty("leaderboard", out var lbArr))
        {
            int rank = 1;
            foreach (var entry in lbArr.EnumerateArray())
            {
                var name = entry.TryGetProperty("username", out var u) ? u.GetString() ?? "?" : "?";
                var bestScore = entry.TryGetProperty("best_score", out var bs) ? SafeGetInt(bs)
                    : entry.TryGetProperty("total_score", out var ts2) ? SafeGetInt(ts2) : 0;
                var avgScore = entry.TryGetProperty("average_score", out var av) ? SafeGetDouble(av) : 0;
                var countries = entry.TryGetProperty("countries_played", out var cp) ? SafeGetInt(cp) : 0;
                var medal = rank <= 3 ? new[] { "🥇", "🥈", "🥉" }[rank - 1] : $"#{rank}";
                LeaderboardQuizPanel.Children.Add(new TextBlock
                {
                    Text = $"{medal} {name} — " + L.Get("ui.leaderboard.quiz_score", bestScore, avgScore.ToString("F0"), countries),
                    Foreground = new SolidColorBrush(rank <= 3 ? Colors.White : Color.FromArgb(0xB0, 0xFF, 0xFF, 0xFF)),
                    FontSize = rank <= 3 ? 13 : 11,
                    FontWeight = rank <= 3 ? FontWeights.Bold : FontWeights.Normal,
                    Margin = new Thickness(0, 2, 0, 2)
                });
                rank++;
            }
            if (rank == 1)
            {
                LeaderboardQuizPanel.Children.Add(new TextBlock { Text = L.Get("ui.leaderboard.no_quiz_scores"), Foreground = new SolidColorBrush(Color.FromArgb(0x60, 0xFF, 0xFF, 0xFF)), FontSize = 11 });
            }
        }
        else
        {
            LeaderboardQuizPanel.Children.Add(new TextBlock { Text = L.Get("ui.leaderboard.no_data"), Foreground = new SolidColorBrush(Color.FromArgb(0x60, 0xFF, 0xFF, 0xFF)), FontSize = 11 });
        }
    }

    #endregion

    #region Quiz Tab

    private int _quizSessionId;
    private string? _quizLanguage;
    private string _quizQuestionLanguage = "en";   // the language the questions are in, what a report says
    private List<int> _quizQuestionIds = new();
    private int _quizCurrentIndex;
    private bool _quizReportFormOpen;
    private CancellationTokenSource? _quizAdvanceCts;

    private async Task LoadQuizTabAsync()
    {
        if (!_apiClient.IsLoggedIn)
        {
            QuizStartPanel.Visibility = Visibility.Collapsed;
            QuizQuestionPanel.Visibility = Visibility.Collapsed;
            QuizResultPanel.Visibility = Visibility.Visible;
            QuizResultText.Text = L.Get("ui.quiz.login_prompt");
            QuizResultDetails.Text = "";
            return;
        }

        try
        {
            // Load countries — server returns bare array OR {"countries":[...]}
            var countries = await _apiClient.GetQuizCountriesAsync();
            QuizCountryCombo.Items.Clear();
            if (countries.HasValue)
            {
                // Handle both formats: bare array or object with "countries" key
                IEnumerable<JsonElement> countryItems;
                if (countries.Value.ValueKind == JsonValueKind.Array)
                    countryItems = countries.Value.EnumerateArray();
                else if (countries.Value.TryGetProperty("countries", out var cArr))
                    countryItems = cArr.EnumerateArray();
                else
                    countryItems = Enumerable.Empty<JsonElement>();

                foreach (var c in countryItems)
                {
                    var code = c.TryGetProperty("code", out var cc) ? cc.GetString() ?? "" : "";
                    var nameEn = c.TryGetProperty("name_en", out var cn) ? cn.GetString() ?? code : "";
                    // The country in the app's language (the server only has the English and the local name). No flag emoji:
                    // WPF draws one as two letters, and the stored flags were garbled ("ðŸ‡³ðŸ‡±") until 22 October.
                    var key = "ui.quiz.country_" + code.ToLowerInvariant();
                    var localized = L.Get(key);
                    if (localized != key) nameEn = localized;
                    var displayName = string.IsNullOrEmpty(nameEn) ? code : nameEn;
                    QuizCountryCombo.Items.Add(new ComboBoxItem { Content = displayName, Tag = code });
                }
            }

            // Load stats — server returns {"country_stats":[...], "recent_sessions":[...]}
            var stats = await _apiClient.GetQuizStatsAsync();
            QuizStatsPanel.Children.Clear();
            if (stats.HasValue)
            {
                int totalSessions = 0, totalCorrect = 0, totalQuestions = 0;
                // Aggregate from country_stats array
                if (stats.Value.TryGetProperty("country_stats", out var csArr) && csArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var cs in csArr.EnumerateArray())
                    {
                        totalSessions += cs.TryGetProperty("total_sessions", out var ts) ? SafeGetInt(ts) : 0;
                        totalCorrect += cs.TryGetProperty("total_correct", out var tc) ? SafeGetInt(tc) : 0;
                        totalQuestions += cs.TryGetProperty("total_questions_answered", out var tq) ? SafeGetInt(tq) : 0;
                    }
                }
                // Fallback: try top-level properties (older server format)
                else
                {
                    totalSessions = stats.Value.TryGetProperty("total_quizzes", out var tq) ? SafeGetInt(tq) : 0;
                    totalCorrect = stats.Value.TryGetProperty("total_correct", out var tc) ? SafeGetInt(tc) : 0;
                }
                double avg = totalQuestions > 0 ? (double)totalCorrect / totalQuestions * 100.0 : 0;
                QuizStatsPanel.Children.Add(new TextBlock { Text = L.Get("ui.quiz.stats_quizzes", totalSessions), Foreground = new SolidColorBrush(Color.FromArgb(0xC0, 0xFF, 0xFF, 0xFF)), FontSize = 11, Margin = new Thickness(0, 2, 0, 2) });
                QuizStatsPanel.Children.Add(new TextBlock { Text = L.Get("ui.quiz.stats_correct", totalCorrect), Foreground = new SolidColorBrush(Color.FromArgb(0xC0, 0xFF, 0xFF, 0xFF)), FontSize = 11, Margin = new Thickness(0, 2, 0, 2) });
                QuizStatsPanel.Children.Add(new TextBlock { Text = L.Get("ui.quiz.stats_avg", avg.ToString("F1")), Foreground = new SolidColorBrush(Color.FromArgb(0xC0, 0xFF, 0xFF, 0xFF)), FontSize = 11, Margin = new Thickness(0, 2, 0, 2) });
            }

            // Load quiz leaderboard
            var lb = await _apiClient.GetQuizLeaderboardAsync();
            QuizLeaderboardPanel.Children.Clear();
            if (lb.HasValue && lb.Value.TryGetProperty("leaderboard", out var lbArr))
            {
                int rank = 1;
                foreach (var entry in lbArr.EnumerateArray())
                {
                    var name = entry.TryGetProperty("username", out var u) ? u.GetString() ?? "?" : "?";
                    var score = entry.TryGetProperty("best_score", out var s) ? SafeGetInt(s)
                        : entry.TryGetProperty("total_score", out var s2) ? SafeGetInt(s2) : 0;
                    QuizLeaderboardPanel.Children.Add(new TextBlock
                    {
                        Text = L.Get("ui.leaderboard.points_line", rank, name, score.ToString("N0")),
                        Foreground = new SolidColorBrush(Color.FromArgb(0xC0, 0xFF, 0xFF, 0xFF)),
                        FontSize = 11, Margin = new Thickness(0, 2, 0, 2)
                    });
                    rank++;
                    if (rank > 10) break;
                }
            }

            // Show start panel
            QuizStartPanel.Visibility = Visibility.Visible;
            QuizQuestionPanel.Visibility = Visibility.Collapsed;
            QuizResultPanel.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            LogAction("QuizLoadError", ex.Message);
            System.Diagnostics.Debug.WriteLine($"[Quiz] Load error: {ex.Message}");
            QuizStartPanel.Visibility = Visibility.Visible;
        }
    }

    private async void QuizStart_Click(object sender, RoutedEventArgs e)
    {
        if (QuizCountryCombo.SelectedItem is not ComboBoxItem countryItem || countryItem.Tag is not string countryCode) return;
        LogAction("QuizStart", $"country={countryCode}");

        try
        {
            // The questions in the app's language, about the rules of the chosen country (an English player choosing the Dutch
            // rules got Dutch questions: the app never said which language). Not every language has every country's questions
            // (Italian has none yet): then English, and last the country's own language.
            _quizLanguage = L.Lang;
            var result = await _apiClient.StartQuizAsync(countryCode, null, _quizLanguage);
            if (!result.HasValue && _quizLanguage != "en")
                result = await _apiClient.StartQuizAsync(countryCode, null, _quizLanguage = "en");
            if (!result.HasValue)
                result = await _apiClient.StartQuizAsync(countryCode, null, _quizLanguage = null);
            QuizLanguageNote.Visibility = _quizLanguage == L.Lang ? Visibility.Collapsed : Visibility.Visible;
            QuizLanguageNote.Text = L.Get(_quizLanguage == "en" ? "ui.quiz.language_fallback_en" : "ui.quiz.language_fallback_native");
            LogAction("QuizLanguage", _quizLanguage ?? "native");
            _quizQuestionLanguage = _quizLanguage ?? QuizCountryLanguage(countryCode);
            if (result.HasValue && (result.Value.TryGetProperty("session_id", out var qid) || result.Value.TryGetProperty("quiz_id", out qid)))
            {
                _quizSessionId = SafeGetInt(qid);
                _quizQuestionIds.Clear();
                if (result.Value.TryGetProperty("question_ids", out var qArr))
                {
                    foreach (var q in qArr.EnumerateArray())
                        _quizQuestionIds.Add(q.GetInt32());
                }
                _quizCurrentIndex = 0;
                QuizStartPanel.Visibility = Visibility.Collapsed;
                QuizResultPanel.Visibility = Visibility.Collapsed;
                await LoadQuizQuestionAsync();
            }
        }
        catch (Exception ex)
        {
            ShowChat(L.Get("ui.quiz.error", ex.Message));
        }
    }

    private async Task LoadQuizQuestionAsync()
    {
        if (_quizCurrentIndex >= _quizQuestionIds.Count)
        {
            // Quiz complete
            await CompleteQuizAsync();
            return;
        }

        try
        {
            var qData = await _apiClient.GetQuizQuestionAsync(_quizQuestionIds[_quizCurrentIndex], _quizLanguage);
            if (!qData.HasValue) return;

            // Reset report section for new question
            QuizReportSection.Visibility = Visibility.Collapsed;
            _quizReportFormOpen = false;

            QuizQuestionPanel.Visibility = Visibility.Visible;
            QuizQuestionNumber.Text = L.Get("ui.quiz.question_number", _quizCurrentIndex + 1, _quizQuestionIds.Count);
            QuizQuestionText.Text = qData.Value.TryGetProperty("question", out var qt) ? qt.GetString() ?? "" : "";

            _ = ShowQuizSignAsync(qData.Value);

            // Server returns "options" array with {key: "A", text: "..."} format
            QuizAnswersPanel.Children.Clear();
            var optionsKey = qData.Value.TryGetProperty("options", out var oArr) ? "options"
                          : qData.Value.TryGetProperty("answers", out oArr) ? "answers" : null;
            if (optionsKey != null)
            {
                foreach (var a in oArr.EnumerateArray())
                {
                    // Server sends key="A"/"B"/"C"/"D", fallback to id for legacy
                    var answerKey = a.TryGetProperty("key", out var ak) ? ak.GetString() ?? ""
                                 : a.TryGetProperty("id", out var ai2) ? ai2.ToString() : "";
                    var aText = a.TryGetProperty("text", out var at) ? at.GetString() ?? "" : "";
                    // The colours come from the style (App.xaml), so its hover works and a disabled button keeps them
                    var btn = new Button
                    {
                        Content = new TextBlock { Text = $"{answerKey}. {aText}", TextWrapping = TextWrapping.Wrap },
                        Tag = answerKey,
                        Style = (Style)FindResource("QuizAnswerButton"),
                        Margin = new Thickness(0, 3, 0, 3)
                    };
                    btn.Click += QuizAnswer_Click;
                    QuizAnswersPanel.Children.Add(btn);
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Quiz] Question load error: {ex.Message}");
        }
    }

    // The question's sign: on the website's sign library ("nl/a1.jpg") or a full address (an upload in the admin page).
    // No sign ever showed in the app: the address was the API's base glued to the path ("https://api.pitcrewdrive.nlnl/a1.jpg"),
    // and most signs are SVG, which WPF does not draw (SharpVectors turns them into a drawing).
    private const string QuizSignBase = "https://pit.pitcrewdrive.nl/images/quiz/";
    private static readonly System.Net.Http.HttpClient QuizSignHttp = new() { Timeout = TimeSpan.FromSeconds(10) };
    private int _quizSignRequest;

    internal static string? QuizSignUrl(JsonElement question)
    {
        string? Str(string name) => question.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        var full = Str("image_full_url");
        if (!string.IsNullOrWhiteSpace(full)) return full;
        var path = Str("image_url");
        if (string.IsNullOrWhiteSpace(path)) return null;
        return path.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? path : QuizSignBase + path.TrimStart('/');
    }

    // The language a quiz started without one is in: the country's own, as the server picks it (COUNTRY_LANGUAGE in
    // quiz_routes.py, English for a country it does not know).
    internal static string QuizCountryLanguage(string countryCode) => countryCode.ToUpperInvariant() switch
    {
        "NL" => "nl", "DE" => "de", "FR" => "fr", "ES" => "es", _ => "en"
    };

    private async Task ShowQuizSignAsync(JsonElement question)
    {
        var request = ++_quizSignRequest;
        QuizQuestionImage.Source = null;
        QuizQuestionImageFrame.Visibility = Visibility.Collapsed;
        var url = QuizSignUrl(question);
        if (url == null) return;
        try
        {
            var bytes = await QuizSignHttp.GetByteArrayAsync(url);
            if (request != _quizSignRequest) return;   // the next question is already up
            System.Windows.Media.ImageSource source;
            if (url.EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
            {
                using var svg = new MemoryStream(bytes);
                var reader = new SharpVectors.Converters.FileSvgReader(
                    new SharpVectors.Renderers.Wpf.WpfDrawingSettings { IncludeRuntime = false, TextAsGeometry = true });
                source = new System.Windows.Media.DrawingImage(reader.Read(svg));
            }
            else
            {
                var bitmap = new System.Windows.Media.Imaging.BitmapImage();
                bitmap.BeginInit();
                bitmap.StreamSource = new MemoryStream(bytes);
                bitmap.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                bitmap.EndInit();
                source = bitmap;
            }
            source.Freeze();
            QuizQuestionImage.Source = source;
            QuizQuestionImageFrame.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            LogAction("QuizSignError", $"{url}: {ex.Message}");
        }
    }

    private async void QuizAnswer_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn) return;
        var answerKey = btn.Tag?.ToString() ?? "";
        if (string.IsNullOrEmpty(answerKey)) return;

        try
        {
            // One answer per question: locked at once, the pick marked while the server checks it (as on the website)
            foreach (var child in QuizAnswersPanel.Children)
                if (child is Button b) b.IsEnabled = false;
            MarkQuizOption(btn, 0x6C, 0x5C, 0xE7, 0x2A, 0x2A, 0x4A);

            var questionId = _quizQuestionIds[_quizCurrentIndex];
            var result = await _apiClient.AnswerQuizAsync(_quizSessionId, questionId, answerKey);

            // The right answer teal, a wrong pick red; the other options stay as they were. No answer from the server: the
            // pick stays marked, without a verdict.
            bool correct = result.HasValue && result.Value.TryGetProperty("correct", out var c) && c.ValueKind == JsonValueKind.True;
            string correctKey = result.HasValue && result.Value.TryGetProperty("correct_answer", out var ca) ? ca.GetString() ?? "" : "";
            if (result.HasValue)
            {
                foreach (var child in QuizAnswersPanel.Children)
                {
                    if (child is not Button b) continue;
                    if (b.Tag?.ToString() == correctKey || b == btn && correct) MarkQuizOption(b, 0x4E, 0xCD, 0xC4, 0x1A, 0x3A, 0x3A);
                    else if (b == btn) MarkQuizOption(b, 0xE6, 0x39, 0x46, 0x3A, 0x1A, 0x1A);
                }
            }

            // Show explanation if available
            if (result.HasValue && result.Value.TryGetProperty("explanation", out var expl))
            {
                var explText = expl.GetString();
                if (!string.IsNullOrEmpty(explText))
                {
                    var explBlock = new TextBlock
                    {
                        Text = $"💡 {explText}",
                        Foreground = new SolidColorBrush(Color.FromArgb(0xC0, 0xFF, 0xFF, 0xFF)),
                        FontSize = 11, TextWrapping = TextWrapping.Wrap,
                        Margin = new Thickness(0, 6, 0, 0)
                    };
                    QuizAnswersPanel.Children.Add(explBlock);
                }
            }

            // Show report section and wait before auto-advancing
            _quizReportFormOpen = false;
            QuizReportSection.Visibility = Visibility.Visible;
            QuizReportForm.Visibility = Visibility.Collapsed;
            QuizReportConfirmation.Visibility = Visibility.Collapsed;
            QuizReportToggleBtn.Visibility = Visibility.Visible;

            // Cancellable delay — paused when report form is open
            _quizAdvanceCts?.Cancel();
            _quizAdvanceCts = new CancellationTokenSource();
            try
            {
                await Task.Delay(4000, _quizAdvanceCts.Token);
            }
            catch (TaskCanceledException)
            {
                // Report form was opened — wait until it's closed
                while (_quizReportFormOpen)
                    await Task.Delay(200);
                // Brief pause after report form closes
                await Task.Delay(1000);
            }

            // Hide report section and advance
            QuizReportSection.Visibility = Visibility.Collapsed;
            _quizCurrentIndex++;
            await LoadQuizQuestionAsync();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Quiz] Answer error: {ex.Message}");
        }
    }

    /// <summary>An answer option's border and background (the website's colours for picked, right and wrong).</summary>
    private static void MarkQuizOption(Button b, byte r, byte g, byte bl, byte br, byte bg, byte bb)
    {
        b.BorderBrush = new SolidColorBrush(Color.FromRgb(r, g, bl));
        b.Background = new SolidColorBrush(Color.FromRgb(br, bg, bb));
    }

    private async Task CompleteQuizAsync()
    {
        try
        {
            var result = await _apiClient.CompleteQuizAsync(_quizSessionId);
            QuizQuestionPanel.Visibility = Visibility.Collapsed;
            QuizResultPanel.Visibility = Visibility.Visible;

            if (result.HasValue)
            {
                // What /api/quiz/complete returns (it read score/total/xp_earned, which the server never sent: "Score: 0/0").
                var r = result.Value;
                int correct = GetJsonInt(r, "correct_answers"), total = GetJsonInt(r, "total_questions");
                double percent = r.TryGetProperty("score_percentage", out var sp) ? SafeGetDouble(sp) : total > 0 ? correct * 100.0 / total : 0;
                bool passed = r.TryGetProperty("passed", out var pa) ? pa.ValueKind == JsonValueKind.True : percent >= 70;
                QuizResultText.Text = L.Get("ui.quiz.score", correct, total);
                QuizResultDetails.Text = L.Get(passed ? "ui.quiz.result_passed" : "ui.quiz.result_failed", percent.ToString("F0", L.Culture));
            }
            else
            {
                QuizResultText.Text = L.Get("ui.quiz.completed");
                QuizResultDetails.Text = "";
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Quiz] Complete error: {ex.Message}");
        }
    }

    private void QuizRestart_Click(object sender, RoutedEventArgs e)
    {
        QuizResultPanel.Visibility = Visibility.Collapsed;
        QuizStartPanel.Visibility = Visibility.Visible;
    }

    private void QuizReportToggle_Click(object sender, RoutedEventArgs e)
    {
        _quizReportFormOpen = true;
        _quizAdvanceCts?.Cancel(); // Pause auto-advance
        QuizReportForm.Visibility = Visibility.Visible;
        QuizReportToggleBtn.Visibility = Visibility.Collapsed;
        QuizReportConfirmation.Visibility = Visibility.Collapsed;
        QuizReportDescription.Text = "";
        if (QuizReportTypeCombo.Items.Count > 0)
            QuizReportTypeCombo.SelectedIndex = 0;
    }

    private async void QuizReportSubmit_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var questionId = _quizQuestionIds[_quizCurrentIndex];
            var reportType = (QuizReportTypeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "other";
            var description = QuizReportDescription.Text.Trim();

            // The language the question is in (it sent the country code, "NL", which the server stores as no language).
            var result = await _apiClient.ReportQuizQuestionAsync(questionId, reportType, description, _quizQuestionLanguage);

            QuizReportForm.Visibility = Visibility.Collapsed;
            if (result.HasValue && result.Value.TryGetProperty("success", out var s) && s.GetBoolean())
            {
                QuizReportConfirmation.Text = L.Get("ui.quiz.report_thanks");
            }
            else
            {
                QuizReportConfirmation.Text = L.Get("ui.quiz.report_failed");
            }
            QuizReportConfirmation.Visibility = Visibility.Visible;

            // Resume auto-advance after brief pause
            await Task.Delay(1500);
            _quizReportFormOpen = false;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Quiz] Report error: {ex.Message}");
            QuizReportForm.Visibility = Visibility.Collapsed;
            QuizReportConfirmation.Text = L.Get("ui.quiz.report_error");
            QuizReportConfirmation.Visibility = Visibility.Visible;
            await Task.Delay(1500);
            _quizReportFormOpen = false;
        }
    }

    private void QuizReportCancel_Click(object sender, RoutedEventArgs e)
    {
        QuizReportForm.Visibility = Visibility.Collapsed;
        QuizReportToggleBtn.Visibility = Visibility.Visible;
        _quizReportFormOpen = false; // Resume auto-advance
    }

    #endregion

    #region Geluid Tab Handlers

    private void TtsEnabled_Changed(object sender, RoutedEventArgs e)
    {
        SaveUiSetting("tts_enabled", (TtsEnabledCheck?.IsChecked ?? true).ToString());
    }

    private async void CoachTtsSpeed_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (CoachTtsSpeedText == null || _isRestoringSettings || _ttsService == null) return;
        CoachTtsSpeedText.Text = $"{(int)CoachTtsSpeedSlider.Value}%";
        var coachName = PersonaToCoachName(_currentCoachPersona);
        if (_ttsService.Voices.TryGetValue(coachName, out var settings))
        {
            settings.Speed = (float)CoachTtsSpeedSlider.Value / 100f;
            var coachVoices = GetCurrentCoachVoices();
            await _aiChatService.SaveSettingsAsync(_aiSettingsPath, coachVoices);
        }
    }

    private async void CoachTtsPitch_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (CoachTtsPitchText == null || _isRestoringSettings || _ttsService == null) return;
        CoachTtsPitchText.Text = $"{(int)CoachTtsPitchSlider.Value}%";
        var coachName = PersonaToCoachName(_currentCoachPersona);
        if (_ttsService.Voices.TryGetValue(coachName, out var settings))
        {
            settings.Pitch = (float)CoachTtsPitchSlider.Value / 100f;
            var coachVoices = GetCurrentCoachVoices();
            await _aiChatService.SaveSettingsAsync(_aiSettingsPath, coachVoices);
        }
    }

    /// <summary>
    /// Fill the coach-voice output list and select the saved device. Runs at start (logged in or not: it used to be filled
    /// only with voice chat, after login, and then saved device 0 over the player's choice) and each time the list opens,
    /// so a headset plugged in later shows and the device numbers, which shift when one is plugged in, are found again.
    /// "Windows default" (-1) is first; it is saved as an empty name.
    /// </summary>
    private void PopulateTtsOutputDevices()
    {
        if (TtsOutputDeviceCombo == null) return;
        var wasRestoring = _isRestoringSettings;
        _isRestoringSettings = true;
        try
        {
            var devices = _ttsService.GetOutputDevices(L.Get("x.windows_default_device"));
            var saved = _localStore.GetCoachSetting("ui_tts_output_device");
            int found = VoiceOutput.Find(devices, saved);
            int chosen = found == -2 ? -1 : found;

            TtsOutputDeviceCombo.Items.Clear();
            foreach (var dev in devices)
            {
                var item = new ComboBoxItem { Content = dev.Name, Tag = dev.DeviceIndex };
                TtsOutputDeviceCombo.Items.Add(item);
                if (dev.DeviceIndex == chosen) TtsOutputDeviceCombo.SelectedItem = item;
            }
            _ttsService.DeviceNumber = chosen;
            if (found == -2 && !string.IsNullOrEmpty(saved))
                LogAction("Audio", $"Coach voice device '{saved}' not found, using the Windows default");
        }
        catch (Exception ex)
        {
            LogAction("Audio", $"Coach voice devices: {ex.Message}");
        }
        finally
        {
            _isRestoringSettings = wasRestoring;
        }
    }

    private void TtsOutputDevice_DropDownOpened(object? sender, EventArgs e) => PopulateTtsOutputDevices();

    private void TtsOutputDevice_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_isRestoringSettings) return;
        if (TtsOutputDeviceCombo.SelectedItem is ComboBoxItem item && item.Tag is int devIdx)
        {
            _ttsService.DeviceNumber = devIdx;
            SaveUiSetting("tts_output_device", devIdx < 0 ? "" : item.Content?.ToString() ?? "");
        }
    }

    private void TtsVolume_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (TtsVolumeText == null) return; // XAML-load guard
        TtsVolumeText.Text = $"{(int)TtsVolumeSlider.Value}%";
        SaveUiSetting("tts_volume", ((int)TtsVolumeSlider.Value).ToString());
        _ttsService.Volume = (float)TtsVolumeSlider.Value / 100f;
    }

    #endregion

    #region VR Overlay

    private void InitializeVrSettings()
    {
        // Load VR settings
        VrLog($"InitializeVrSettings: Username={_apiClient.Username ?? "NULL"}");
        _vrSettings = VrSettings.Load(_apiClient.Username);
        VrLog($"VrSettings loaded: Enabled={_vrSettings.Enabled}, MiniHud={_vrSettings.MiniHudMode}");

        // Apply settings to UI
        VrEnabledCheck.IsChecked = _vrSettings.Enabled;
        VrDashboardCheck.IsChecked = _vrSettings.DashboardEnabled;
        VrAutoAudioCheck.IsChecked = _vrSettings.AutoSwitchAudio;
        VrWidthSlider.Value = _vrSettings.OverlayWidthMeters * 100;  // 0.8 → 80
        VrDistanceSlider.Value = _vrSettings.OverlayDistance * 100;  // 2.0 → 200
        VrHeightSlider.Value = _vrSettings.OverlayHeightOffset * 100;  // -0.3 → -30
        VrAlphaSlider.Value = _vrSettings.OverlayAlpha * 100;  // 0.8 → 80
        _vrTabLoaded = true;   // from now on a change is the driver's, and kept (MainWindow.AutoSave)

        // Start VR detection if enabled
        if (_vrSettings.Enabled)
        {
            StartVrMonitoring();
        }
        else
        {
            VrLog("VR is DISABLED in settings — skipping monitoring");
        }
    }

    private void StartVrMonitoring()
    {
        if (_vrDetection != null) return;

        _vrDetection = new VrDetectionService();
        _vrDetection.VrStateChanged += OnVrStateChanged;
        _vrDetection.VrAudioDevicesDetected += OnVrAudioDetected;
        _vrDetection.StartMonitoring();
        LogAction("VR", "Monitoring gestart");
    }

    private void StopVrMonitoring()
    {
        if (_vrDetection == null) return;

        StopVrRenderTimer();
        _vrOverlay?.Dispose();
        _vrOverlay = null;

        _vrDetection.VrStateChanged -= OnVrStateChanged;
        _vrDetection.VrAudioDevicesDetected -= OnVrAudioDetected;
        _vrDetection.Dispose();
        _vrDetection = null;

        UpdateVrStatusLabel(false, null);
        LogAction("VR", "Monitoring gestopt");
    }

    private void OnVrStateChanged(object? sender, bool isActive)
    {
        VrLog($"OnVrStateChanged: isActive={isActive}, Enabled={_vrSettings.Enabled}");
        Dispatcher.Invoke(() =>
        {
            if (isActive && _vrSettings.Enabled)
            {
                try
                {
                    // Initialize VR overlays
                    VrLog("Creating VrOverlayService...");
                    _vrOverlay = new VrOverlayService();
                    VrLog("VrOverlayService created, calling InitializeOverlays...");

                    if (_vrOverlay.InitializeOverlays())
                    {
                        VrLog($"InitializeOverlays OK — IsOverlayActive={_vrOverlay.IsOverlayActive}, IsDashboardActive={_vrOverlay.IsDashboardActive}");

                        _vrOverlay.HudWidthMeters = _vrSettings.OverlayWidthMeters;
                        _vrOverlay.HudDistance = _vrSettings.OverlayDistance;
                        _vrOverlay.HudHeightOffset = _vrSettings.OverlayHeightOffset;
                        _vrOverlay.HudAlpha = _vrSettings.OverlayAlpha;
                        _vrOverlay.DashboardInput = OnVrDashboardInput;

                        _vrFrameCounter = 0;

                        // Start the VR render timer (20 Hz, its own timer next to the telemetry tick)
                        _vrRenderTimer = new System.Windows.Threading.DispatcherTimer(
                            System.Windows.Threading.DispatcherPriority.Render);
                        _vrRenderTimer.Interval = TimeSpan.FromMilliseconds(50); // 20Hz
                        _vrRenderTimer.Tick += VrRenderTick;
                        _vrRenderTimer.Start();
                        VrLog("VR render timer started at 20 Hz");

                        // Submit initial frame directly from MainHudBorder
                        try
                        {
                            int w = (int)MainHudBorder.ActualWidth;
                            int h = (int)MainHudBorder.ActualHeight;
                            if (w > 0 && h > 0)
                            {
                                var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
                                rtb.Render(MainHudBorder);
                                byte[] pixels = new byte[w * h * 4];
                                rtb.CopyPixels(pixels, w * 4, 0);
                                _vrOverlay.UpdateHudTexture(pixels, w, h);
                                VrLog($"Initial HUD frame: {w}x{h}");
                            }
                        }
                        catch (Exception ex)
                        {
                            VrLog($"Initial HUD frame error: {ex.Message}");
                        }

                        ShowChat(L.Get("ui.vr.overlay_active"));
                        LogAction("VR", $"Overlay actief — HMD: {_vrDetection?.HmdName}");
                    }
                    else
                    {
                        VrLog("InitializeOverlays FAILED");
                        ShowChat(L.Get("ui.vr.overlay_init_failed"));
                        LogAction("VR", "Overlay init mislukt");
                        _vrOverlay = null;
                    }
                }
                catch (Exception ex)
                {
                    VrLog($"OnVrStateChanged EXCEPTION: {ex.Message}\n{ex.StackTrace}");
                    ShowChat(L.Get("ui.vr.error", ex.Message));
                    LogAction("VR", $"Error: {ex.Message}");
                    _vrOverlay?.Dispose();
                    _vrOverlay = null;
                    StopVrRenderTimer();
                }
            }
            else
            {
                // VR disconnected — clean up
                _vrOverlay?.Dispose();
                _vrOverlay = null;

                if (!isActive)
                {
                    ShowChat(L.Get("ui.vr.overlay_deactivated"));
                    LogAction("VR", "VR verbinding verloren");
                }
            }

            SetVrNoActivate(_vrOverlay != null);
            UpdateVrStatusLabel(isActive, _vrDetection?.HmdName);
        });
    }

    private void OnVrAudioDetected(object? sender, VrAudioDevices devices)
    {
        Dispatcher.Invoke(() =>
        {
            VrPlaybackLabel.Text = !string.IsNullOrEmpty(devices.PlaybackDevice)
                ? L.Get("ui.vr.speaker", devices.PlaybackDevice)
                : L.Get("ui.vr.speaker_none");
            VrRecordLabel.Text = !string.IsNullOrEmpty(devices.RecordDevice)
                ? L.Get("ui.vr.microphone", devices.RecordDevice)
                : L.Get("ui.vr.microphone_none");

            LogAction("VR Audio", $"Playback={devices.PlaybackDevice}, Record={devices.RecordDevice}");
        });
    }

    private void UpdateVrStatusLabel(bool isActive, string? hmdName)
    {
        if (isActive)
        {
            VrStatusDot.Fill = new SolidColorBrush(Color.FromRgb(78, 205, 196)); // #4ECDC4
            VrStatusLabel.Text = L.Get("ui.vr.status_connected");
            VrHmdNameLabel.Text = hmdName ?? "";
        }
        else
        {
            VrStatusDot.Fill = new SolidColorBrush(Color.FromRgb(255, 107, 107)); // #FF6B6B
            VrStatusLabel.Text = L.Get("ui.vr.status_not_detected");
            VrHmdNameLabel.Text = "";
        }
    }

    /// <summary>Render VR overlays from telemetry data (called from OnTelemetryTick)</summary>
    private void UpdateVrOverlay(TelemetryData t)
    {
        if (_vrOverlay == null || !_vrOverlay.IsOverlayActive) return;

        // Note: PollEvents is called in OnTelemetryTick before null check,
        // so the VR session stays alive even without telemetry data.

        _vrFrameCounter++;

        // After ~1 second of HMD-relative display (20 frames at 20Hz),
        // lock the overlay to its current world position so it stays in place
        // (again when the HUD had to be created anew, VrOverlayService.RecreateHudOverlay)
        if (_vrFrameCounter >= 20 && _vrFrameCounter % 20 == 0 && !_vrOverlay.IsWorldLocked)
            _vrOverlay.LockToWorld();

        // HUD rendering is handled by the 20 Hz _vrRenderTimer (VrRenderTick)

        // The dashboard tab mirrors the PitCrew window: VrRenderTick -> RenderVrDashboard (MainWindow.VrDashboard.cs).
    }

    private int _vrRenderFrameCount;

    private void StopVrRenderTimer()
    {
        if (_vrRenderTimer != null)
        {
            _vrRenderTimer.Stop();
            _vrRenderTimer.Tick -= VrRenderTick;
            _vrRenderTimer = null;
        }
        _vrRenderFrameCount = 0;
    }

    /// <summary>VR render timer (20 Hz): renders MainHudBorder to the overlay</summary>
    private void VrRenderTick(object? sender, EventArgs e)
    {
        if (_vrOverlay == null || !_vrOverlay.IsSessionActive) return;

        // Poll events to keep SteamVR session alive
        _vrOverlay.PollEvents();
        if (_vrOverlay.QuitRequested)
        {
            VrLog("SteamVR quits: overlay closed");
            SetVrNoActivate(false);
            StopVrRenderTimer();
            _vrOverlay.Dispose();
            _vrOverlay = null;
            return;
        }

        try
        {
            if (CaptureVrWindow() is (int w, int h))
            {

                _vrRenderFrameCount++;
                if (_vrRenderFrameCount == 1)
                    VrLog($"First VR render frame: {w}x{h}");
                else if (_vrRenderFrameCount % 500 == 0)
                    VrLog($"VR render heartbeat #{_vrRenderFrameCount}: {w}x{h}");
            }
        }
        catch (Exception ex)
        {
            if (_vrRenderFrameCount <= 3)
                VrLog($"VrRenderTick error: {ex.Message}");
        }

        RenderVrDashboard();
    }

    // VR Settings UI Handlers

    private void VrEnabled_Changed(object sender, RoutedEventArgs e)
    {
        if (VrEnabledCheck == null) return; // Guard against XAML-load firing

        _vrSettings.Enabled = VrEnabledCheck.IsChecked == true;
        // Kept at once: switched on without pressing Save, VR was off again at the next start
        if (!_isRestoringSettings) _vrSettings.Save(_apiClient.Username);

        if (_vrSettings.Enabled)
        {
            StartVrMonitoring();
        }
        else
        {
            StopVrMonitoring();
        }
    }

    private void VrWidth_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (VrWidthText == null) return;
        float meters = (float)(VrWidthSlider.Value / 100.0);
        VrWidthText.Text = $"{meters:F1}m";
        if (_vrOverlay != null)
            _vrOverlay.HudWidthMeters = meters;
        VrTabChanged();
    }

    private void VrDistance_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (VrDistanceText == null) return;
        float meters = (float)(VrDistanceSlider.Value / 100.0);
        VrDistanceText.Text = $"{meters:F1}m";
        if (_vrOverlay != null)
            _vrOverlay.HudDistance = meters;
        VrTabChanged();
    }

    private void VrHeight_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (VrHeightText == null) return;
        float meters = (float)(VrHeightSlider.Value / 100.0);
        VrHeightText.Text = $"{meters:F1}m";
        if (_vrOverlay != null)
            _vrOverlay.HudHeightOffset = meters;
        VrTabChanged();
    }

    private void VrAlpha_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (VrAlphaText == null) return;
        float alpha = (float)(VrAlphaSlider.Value / 100.0);
        VrAlphaText.Text = $"{(int)VrAlphaSlider.Value}%";
        if (_vrOverlay != null)
            _vrOverlay.HudAlpha = alpha;
        VrTabChanged();
    }

    /// <summary>The VR tab into the VR settings file (MainWindow.AutoSave: on every change, after a short pause for a slider).</summary>
    private void SaveVrSettings()
    {
        _vrSettings.Enabled = VrEnabledCheck.IsChecked == true;
        _vrSettings.DashboardEnabled = VrDashboardCheck.IsChecked == true;
        _vrSettings.AutoSwitchAudio = VrAutoAudioCheck.IsChecked == true;
        _vrSettings.OverlayWidthMeters = (float)(VrWidthSlider.Value / 100.0);
        _vrSettings.OverlayDistance = (float)(VrDistanceSlider.Value / 100.0);
        _vrSettings.OverlayHeightOffset = (float)(VrHeightSlider.Value / 100.0);
        _vrSettings.OverlayAlpha = (float)(VrAlphaSlider.Value / 100.0);

        _vrSettings.Save(_apiClient.Username);
        LogAction("VR", "Settings saved");
    }

    private void VrReposition_Click(object sender, RoutedEventArgs e)
    {
        if (_vrOverlay == null)
        {
            ShowChat(L.Get("ui.vr.overlay_not_active"));
            return;
        }
        _vrOverlay.AnchorToHmd();
        ShowChat(L.Get("ui.vr.overlay_repositioned"));
        LogAction("VR", "Overlay repositioned to current HMD position");
    }

    #endregion

    #region Helpers

    private static string FormatTime(float seconds)
    {
        if (seconds <= 0 || seconds > 600) return "--:--.--";
        var ts = TimeSpan.FromSeconds(seconds);
        return ts.Minutes > 0
            ? $"{ts.Minutes}:{ts.Seconds:D2}.{ts.Milliseconds / 10:D2}"
            : $"{ts.Seconds}.{ts.Milliseconds / 10:D2}";
    }

    /// <summary>Safely get int from JsonElement that may be Number or String</summary>
    private static int SafeGetInt(JsonElement el)
    {
        // MySQL sums and averages come as decimals ("85.0"): GetInt32 throws a FormatException on those, which emptied the
        // quiz tab and the quiz leaderboard (28 September).
        if (el.ValueKind == JsonValueKind.Number)
            return el.TryGetInt32(out var i) ? i : (int)Math.Round(el.GetDouble());
        if (el.ValueKind == JsonValueKind.String && double.TryParse(el.GetString(), System.Globalization.NumberStyles.Any,
                System.Globalization.CultureInfo.InvariantCulture, out var v))
            return (int)Math.Round(v);
        return 0;
    }

    /// <summary>Safely get double from JsonElement that may be Number or String</summary>
    private static double SafeGetDouble(JsonElement el)
    {
        if (el.ValueKind == JsonValueKind.Number) return el.GetDouble();
        if (el.ValueKind == JsonValueKind.String && double.TryParse(el.GetString(), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var v)) return v;
        return 0;
    }

    #endregion
}

// Dashboard data models
public class DashboardSession
{
    public int Id { get; set; }
    public string Track { get; set; } = "";
    public string TrackVariation { get; set; } = "";
    public string Car { get; set; } = "";
    public string Game { get; set; } = "";
    /// <summary>Unique track key for internal matching (raw values).</summary>
    public string TrackKey => $"{Track}|{TrackVariation}|{Game}";
    /// <summary>Human-friendly display name for track selector.</summary>
    public string TrackDisplayName => TrackNameFormatter.Format(Track, TrackVariation, Game);
    public string SessionType { get; set; } = "";
    public string Date { get; set; } = "";
    public int Laps { get; set; }
    public bool IsLive { get; set; }
    public float BestLap { get; set; }
    public string? DisplayOverride { get; set; }
    public string DisplayName => $"{Track} — {Car} ({SessionType}, {Laps} ronden)";
    public string FilterDisplayName => DisplayOverride ?? FormatFilterName();
    public override string ToString() => DisplayName;

    private string FormatFilterName()
    {
        if (string.IsNullOrEmpty(Date)) return $"#{Id}";
        // Try to format the date nicely
        if (DateTime.TryParse(Date, out var dt))
            return $"{dt:dd MMM HH:mm} — {SessionType}";
        return $"{Date} — {SessionType}";
    }
}

public class BrakingZoneItem
{
    public string Position { get; set; } = "";
    public string EntrySpeed { get; set; } = "";
    public string MinSpeed { get; set; } = "";
    public string BrakePressure { get; set; } = "";
    public double BrakeBarWidth { get; set; } = 60;
}

public class SectorDeltaItem
{
    public string Sector { get; set; } = "";
    public string Best { get; set; } = "";
    public string Avg { get; set; } = "";
    public string Delta { get; set; } = "";
    public double DeltaBarWidth { get; set; } = 0;
    public System.Windows.Media.SolidColorBrush DeltaColor { get; set; } = new(System.Windows.Media.Color.FromRgb(0x88, 0x88, 0x88));
}

public class CornerAnalysisItem
{
    public int CornerNumber { get; set; }
    public string Header { get; set; } = "";
    public string DeltaText { get; set; } = "";
    public System.Windows.Media.SolidColorBrush DeltaColor { get; set; } = new(System.Windows.Media.Color.FromRgb(0x88, 0x88, 0x88));
    public double LossBarWidth { get; set; } = 0;
    public string EntrySpeed { get; set; } = "";
    public string ApexSpeed { get; set; } = "";
    public string ExitSpeed { get; set; } = "";
    public string TrailBrake { get; set; } = "";
    public double EntryBarWidth { get; set; } = 0;
    public double ApexBarWidth { get; set; } = 0;
    public double ExitBarWidth { get; set; } = 0;
    public double TrailBrakeBarWidth { get; set; } = 0;
    public string Suggestion { get; set; } = "";
    public Visibility SuggestionVisibility { get; set; } = Visibility.Collapsed;
    public Visibility ScreenshotsVisibility { get; set; } = Visibility.Collapsed;
    public System.Windows.Media.Imaging.BitmapImage? BrakeImage { get; set; }
    public System.Windows.Media.Imaging.BitmapImage? TurnInImage { get; set; }
    public System.Windows.Media.Imaging.BitmapImage? ThrottleImage { get; set; }
    public System.Windows.Media.Imaging.BitmapImage? ExitImage { get; set; }
}

public class SetupCategoryItem
{
    public string Category { get; set; } = "";
    public System.Windows.Media.SolidColorBrush StatusColor { get; set; } = new(System.Windows.Media.Color.FromRgb(0x4E, 0xCD, 0xC4));
    public string CurrentValues { get; set; } = "";
    public Visibility CurrentValuesVisibility => string.IsNullOrEmpty(CurrentValues) ? Visibility.Collapsed : Visibility.Visible;
    public List<SetupRecItem> Recommendations { get; set; } = new();
}

public class SetupRecItem
{
    public string Text { get; set; } = "";
    public string Detail { get; set; } = "";
    public System.Windows.Media.SolidColorBrush SeverityColor { get; set; } = new(System.Windows.Media.Color.FromRgb(0x4E, 0xCD, 0xC4));
}

public class SetupPriorityItem
{
    public string Index { get; set; } = "";
    public string Text { get; set; } = "";
    public System.Windows.Media.SolidColorBrush SeverityColor { get; set; } = new(System.Windows.Media.Color.FromRgb(0xFF, 0xD9, 0x3D));
}

public class FredLapTimeItem
{
    public string LapNumber { get; set; } = "";
    public string Time { get; set; } = "";
    public string ValidIcon { get; set; } = "";
    public string Delta { get; set; } = "";
    public System.Windows.Media.SolidColorBrush RowForeground { get; set; } = new(System.Windows.Media.Colors.White);
    public FontWeight RowWeight { get; set; } = FontWeights.Normal;
    public System.Windows.Media.SolidColorBrush ValidColor { get; set; } = new(System.Windows.Media.Color.FromRgb(0x4E, 0xCD, 0xC4));
    public System.Windows.Media.SolidColorBrush DeltaColor { get; set; } = new(System.Windows.Media.Color.FromRgb(0x88, 0x88, 0x88));
    public TextDecorationCollection? StrikeThrough { get; set; }
}

public class CommunityUserItem
{
    public int UserId { get; set; }
    public string Username { get; set; } = "";
    public string Level { get; set; } = "";
    public string SafetyClass { get; set; } = "";
    public float SafetyRating { get; set; }
    public int TotalXp { get; set; }
    public int SessionsCompleted { get; set; }
}

public class SetupProblemItem
{
    public string Icon { get; set; } = "";
    public string Text { get; set; } = "";
    public string Detail { get; set; } = "";
    public string Adjustments { get; set; } = "";
    public Visibility AdjustmentsVisibility => string.IsNullOrEmpty(Adjustments) ? Visibility.Collapsed : Visibility.Visible;
    public System.Windows.Media.SolidColorBrush SeverityColor { get; set; } = new(System.Windows.Media.Color.FromRgb(0xFF, 0xD9, 0x3D));
    public int SortOrder { get; set; }
}

public class ComboItem
{
    public string TrackName { get; set; } = "";
    public string TrackVariation { get; set; } = "";
    public string CarName { get; set; } = "";
    public string GameName { get; set; } = "";
    public int SessionCount { get; set; }
    public int TotalLaps { get; set; }
    public string SessionIds { get; set; } = "";
    /// <summary>Unique track key for internal matching (raw values).</summary>
    public string TrackKey => $"{TrackName}|{TrackVariation}|{GameName}";
    /// <summary>Human-friendly display name for track selector: "Nurburgring (AMS2, Nordschleife)"</summary>
    public string TrackDisplayName => TrackNameFormatter.Format(TrackName, TrackVariation, GameName);
    public string DisplayName => $"[{GameName}] {TrackName} — {CarName} ({SessionCount}s, {TotalLaps}r)";
    public override string ToString() => DisplayName;
}

/// <summary>
/// Formats raw track/variation/game names into readable display names.
/// Examples: "Nurburgring (AMS2, Nordschleife)", "Brands Hatch (AC, GP)", "Spa Francorchamps (AMS2)"
/// </summary>
/// <summary>Item for the track selector ComboBox. Stores raw values, displays formatted name.</summary>
public class TrackSelectorItem
{
    public string TrackName { get; }
    public string TrackVariation { get; }
    public string GameName { get; }
    private readonly string _display;

    public TrackSelectorItem(string trackName, string trackVariation, string gameName)
    {
        TrackName = trackName;
        TrackVariation = trackVariation ?? "";
        GameName = gameName ?? "";
        _display = TrackNameFormatter.Format(trackName, TrackVariation, GameName);
    }

    public override string ToString() => _display;
    public override bool Equals(object? obj) => obj is TrackSelectorItem other
        && TrackName == other.TrackName && TrackVariation == other.TrackVariation && GameName == other.GameName;
    public override int GetHashCode() => HashCode.Combine(TrackName, TrackVariation, GameName);
}

public static class TrackNameFormatter
{
    public static string Format(string trackName, string variation, string game)
    {
        string cleanTrack = CleanTrackName(trackName);
        string shortGame = ShortenGameName(game);
        string cleanVar = CleanVariation(variation, trackName);

        // Build: "Track (Game, Variation)" or "Track (Game)" or "Track (Variation)" or "Track"
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(shortGame)) parts.Add(shortGame);
        if (!string.IsNullOrEmpty(cleanVar)) parts.Add(cleanVar);

        return parts.Count > 0 ? $"{cleanTrack} ({string.Join(", ", parts)})" : cleanTrack;
    }

    private static string CleanTrackName(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return raw;

        // Known Assetto Corsa prefix → strip "ks_"
        string name = raw;
        if (name.StartsWith("ks_", StringComparison.OrdinalIgnoreCase))
            name = name.Substring(3);

        // Strip trailing year patterns like "_2020", "_2025"
        name = System.Text.RegularExpressions.Regex.Replace(name, @"_\d{4}$", "");
        // Strip "AMS2" suffix
        name = System.Text.RegularExpressions.Regex.Replace(name, @"AMS2$", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        // Replace underscores with spaces
        name = name.Replace("_", " ");

        // Insert spaces before capitals in PascalCase: "SpaFrancorchamps" → "Spa Francorchamps"
        name = System.Text.RegularExpressions.Regex.Replace(name, @"(?<=[a-z])(?=[A-Z])", " ");

        // Title case and trim
        name = name.Trim();
        if (name.Length > 0)
            name = char.ToUpper(name[0]) + name.Substring(1);

        return name;
    }

    private static string ShortenGameName(string game)
    {
        if (string.IsNullOrEmpty(game)) return "";
        return game.ToLower() switch
        {
            "automobilista 2" => "AMS2",
            "assetto corsa" => "AC",
            "assetto corsa competizione" => "ACC",
            "assetto corsa evo" => "ACE",
            "assetto corsa rally" => "ACR",
            "le mans ultimate" => "LMU",
            "raceroom racing experience" or "raceroom" => "RaceRoom",
            "richard burns rally" => "RBR",
            "dirt rally 2.0" or "dirt rally 2" => "DR2",
            "beamng" or "beamng.drive" => "BeamNG",
            _ => game.Length > 10 ? game.Substring(0, 10) : game
        };
    }

    private static string CleanVariation(string variation, string trackName)
    {
        if (string.IsNullOrEmpty(variation)) return "";

        string v = variation;

        // Normalize both to lowercase without underscores/spaces for comparison
        string trackNorm = trackName.Replace("_", "").Replace(" ", "").ToLower();
        // Also strip trailing year from track for matching: "Nurburgring2020" → "nurburgring"
        string trackNormNoYear = System.Text.RegularExpressions.Regex.Replace(trackNorm, @"\d{4}$", "");
        string vNorm = v.Replace("_", "").Replace(" ", "").ToLower();

        // Strip redundant track name prefix from variation
        // e.g. "BrandsHatch_GP" (track=BrandsHatch) → "GP"
        // e.g. "Spa_Francorchamps_2022" (track=SpaFrancorchamps) → "2022"
        // e.g. "Adelaide_Modern" (track=Adelaide) → "Modern"
        // e.g. "Snetterton_300" (track=Snetterton) → "300"
        if (vNorm.StartsWith(trackNorm) && vNorm.Length > trackNorm.Length)
        {
            v = v.Replace("_", " ").Trim();
            // Remove the track prefix (fuzzy: ignore case/spaces)
            int prefixLen = FindPrefixLength(v, trackName);
            if (prefixLen > 0)
                v = v.Substring(prefixLen).TrimStart(' ', '_');
        }
        else if (trackNormNoYear.Length > 2 && vNorm.StartsWith(trackNormNoYear) && vNorm.Length > trackNormNoYear.Length)
        {
            v = v.Replace("_", " ").Trim();
            int prefixLen = FindPrefixLength(v, trackName.Replace("_", " "));
            if (prefixLen > 0)
                v = v.Substring(prefixLen).TrimStart(' ', '_');
        }

        // Replace underscores with spaces, clean up
        v = v.Replace("_", " ").Trim();

        // A year-only variation stays: AMS2 has Spa 1993, 2020 and 2022, three layouts that all read
        // "Spa Francorchamps (AMS2)" in the track picker while the year was stripped (28 September).

        // Title case first letter
        if (v.Length > 0)
            v = char.ToUpper(v[0]) + v.Substring(1);

        return v;
    }

    /// <summary>Find how many characters of 'text' match the track name prefix (case-insensitive, ignoring spaces/underscores).</summary>
    private static int FindPrefixLength(string text, string trackName)
    {
        string tNorm = trackName.Replace("_", "").Replace(" ", "").ToLower();
        int ti = 0, vi = 0;
        while (vi < text.Length && ti < tNorm.Length)
        {
            if (text[vi] == ' ' || text[vi] == '_') { vi++; continue; }
            if (char.ToLower(text[vi]) == tNorm[ti]) { vi++; ti++; }
            else break;
        }
        return ti >= tNorm.Length ? vi : 0;
    }
}
