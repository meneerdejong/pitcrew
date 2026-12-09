using System.Globalization;
using System.Text.RegularExpressions;
using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services.Ai;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services;

/// <summary>
/// Fred en Ed, het commentaarduo. Ze verslaan de race zoals op tv: de start,
/// wie wie inhaalt, waar gevochten wordt, wie er in de problemen komt, wie er
/// pit, uitvalt en wint. Dat geldt voor alle coureurs; de speler is er een van
/// en wordt net als de rest bij naam genoemd, in de derde persoon. Ze praten
/// over de race, niet tegen de speler: coachen doen Jack en Carlo.
///
/// Fred brengt het moment en zegt er vaak de analyse achteraan: waarom het
/// gebeurde en wat het betekent, met cijfers erbij (tempo, gaten, startplek,
/// ronden aan de leiding). Dat was tot 23 oktober 2026 Ed, die Fred twee
/// seconden later antwoordde; de eigenaar liet hem gaan (het maakte het niet
/// levendiger en een stem minder scheelt geheugen en rekenwerk). Zijn regels
/// heten nog "..._ed" en zijn nu Freds tweede zin, in dezelfde uitspraak.
///
/// Alles wat er gebeurt wordt eerst een moment, met een voorrang en een
/// houdbaarheid. Als de lucht vrij is zegt Fred het belangrijkste dat nog
/// actueel is: een inhaalactie van een halve minuut geleden is geen nieuws
/// meer. Routine (een gevecht in het middenveld, een pitstop, de stand) komt
/// pas aan bod als Fred een tijdje stil is geweest.
/// </summary>
public sealed partial class RaceCommentary
{
    /// <summary>De zendtijd, die Fred en Ed delen met Jack en Carlo.</summary>
    public interface IAir
    {
        /// <summary>Is er ruimte voor een nieuwe zin?</summary>
        bool IsClear();

        /// <summary>Spreekt een zin uit. False als die persona uit staat of de frequentie hem overslaat.</summary>
        bool Say(string text, string persona, string trigger);

        /// <summary>Another coach has just said this (the spotter called the rival into the pits): Fred leaves it.</summary>
        bool Taken(string topic, string persona) => false;

        /// <summary>Fred said it: the others leave it.</summary>
        void Claim(string topic, string persona) { }

        /// <summary>News overtakes what this persona is saying (the lights go out during the welcome): it fades out, gone.</summary>
        void Interrupt(string persona) { }
    }

    private readonly ResponseManager _lines;
    private readonly IAir _air;
    private readonly Random _random;
    private ParticipantTracker? _tracker;

    /// <summary>De klok. Standaard de echte tijd; een simulatie geeft hier de speltijd.</summary>
    public Func<DateTime> Clock { get; set; } = () => DateTime.Now;
    private DateTime Now => Clock();

    /// <summary>De bocht bij een plek in de ronde ("Turn 5"), of leeg als die er niet is.</summary>
    public Func<float, string>? CornerName { get; set; }

    /// <summary>A separate spectator instance may observe game replays; live instances still reject them.</summary>
    public bool ReplayViewing { get; set; }

    /// <summary>Drop speech and in-flight answers at pause, seek or leaving the replay.</summary>
    public void Suspend()
    {
        _moments.Clear();
        _aiSession.Cancel();
        _aiSession.Dispose();
        _aiSession = new CancellationTokenSource();
        _aiAsk = null;
    }

    public RaceCommentary(ResponseManager lines, IAir air, int? seed = null)
    {
        _lines = lines;
        _air = air;
        _random = seed is int s ? new Random(s) : Replay.ReplayMode.NewRandom();
    }

    // ═══════════════════════════════════════════════════════════════
    // Momenten: wat er te zeggen is, hoe belangrijk, en hoe lang het nieuws is
    // ═══════════════════════════════════════════════════════════════

    private sealed class Moment
    {
        public string Key = "";
        public int Priority;
        public bool Routine;
        public DateTime Created, NotBefore, Expires;
        public Func<bool> Deliver = () => false;
        /// <summary>What it is about, shared with the other coaches (SpeechTopics): said by one of them, it is dropped.</summary>
        public string? Topic;
    }

    /// <summary>Fred's second sentence, the analysis after the moment (Ed's answer until 23 October 2026, hence the name).</summary>
    private sealed record EdReply(string Trigger, object[] Args);

    /// <summary>Een coureur in een tekst: wordt bij het uitspreken zijn naam (eerst voluit, daarna de achternaam).</summary>
    private readonly record struct Who(string Name);

    /// <summary>
    /// Een plaats in een tekst. In een race met meer klassen de plaats in de klasse, met de klasse erbij ("P4 in GT4");
    /// de teksten schrijven een plaats altijd als "P{n}". Anders gewoon het getal.
    /// </summary>
    private readonly record struct Pos(int Value, string Class = "");

    private readonly List<Moment> _moments = new();
    private DateTime _lastFred = DateTime.MinValue;
    private readonly Dictionary<string, DateTime> _saidAt = new();
    private readonly Queue<string> _recentLines = new();
    private readonly Dictionary<string, DateTime> _mentioned = new();

    /// <summary>
    /// Zo lang stilte van Fred voor routine aan bod komt (seconden). Was 30: in de race van 1 oktober (Spa) zei Fred elke
    /// dertig seconden precies één ding, als een metronoom, en een inhaalactie in het middenveld (routine) kwam pas aan de
    /// beurt als hij nog niet verlopen was. Met alleen inhaalacties binnen de klasse is er minder routine, dus korter.
    /// </summary>
    private const double ROUTINE_GAP = 14;
    /// <summary>De stand van de race, ongeveer zo vaak (seconden).</summary>
    private const double RACE_UPDATE_INTERVAL = 150;
    /// <summary>Na zo lang niet genoemd weer de volledige naam.</summary>
    private const double FULL_NAME_AGAIN = 240;

    /// <summary>
    /// Commentary mode (CoachingEngine.BroadcastMode; the owner, 26 October 2026: "Fred should have one running story for a
    /// race, interrupted by what happens in it, like commentary of real races", for replays on YouTube and live streams with
    /// Jack and Carlo silent). The routine comes after a breath instead of <see cref="ROUTINE_GAP"/> of quiet, the race order
    /// every 40 s instead of every <see cref="RACE_UPDATE_INTERVAL"/>, a story from the booth after 6 s of quiet (every 15 s at
    /// most) instead of <see cref="QUIET_FOR"/> and <see cref="FILLER_GAP"/>, and once the booth's stories are told the race
    /// as it stands fills the gap.
    /// </summary>
    public bool Continuous { get; set; }
    private double RoutineGap => Continuous ? 5 : ROUTINE_GAP;
    private double RaceUpdateInterval => Continuous ? 40 : RACE_UPDATE_INTERVAL;
    private double QuietFor => Continuous ? 6 : QUIET_FOR;
    private double FillerGap => Continuous ? 15 : FILLER_GAP;

    // ═══════════════════════════════════════════════════════════════
    // Sessie
    // ═══════════════════════════════════════════════════════════════

    private SessionState _session;
    private bool IsRace => _session is SessionState.Race or SessionState.FormationLap;
    private string _track = "", _trackShort = "", _car = "", _carSpoken = "";
    private int _lapsInEvent;
    private string _player = "";
    private int _position;

    // Race
    private string _leader = "";
    /// <summary>De nieuwe leider die Fred al noemt (inhaalactie of uitvaller): dan geen tweede melding.</summary>
    private string _leadExplained = "";
    private RaceState _lastRaceState;
    private bool _startSeen, _raceRunning, _raceOver;
    private bool _lapOneSaid, _finalLapSaid, _playerFinished;
    private int _leaderLaps;
    private string _winner = "", _winnerClass = "";
    private readonly List<ParticipantTracker.FinishEvent> _finishers = new();
    private DateTime _lastUpdate = DateTime.MinValue;
    private int _updateTurn;
    private (string Leader, string Second, float Gap)? _lastLeadGap;

    // De speler
    private int _stablePos, _candidatePos, _announcedPos;
    private DateTime _candidateSince;
    private DateTime _positionSaid = DateTime.MinValue;
    /// <summary>
    /// Zo lang tussen twee meldingen over de plaats van de speler. Wat er
    /// tussendoor gebeurt wordt één zin ("drie plaatsen gewonnen"): de speler
    /// is een van de coureurs, niet het enige verhaal. (Was 40 s; de derde echte
    /// race mat een mediaan van 15 s en tot 42 s tussen een inhaalactie en Fred,
    /// en "te laat" was de klacht van beide testritten.)
    /// </summary>
    private const double PLAYER_POSITION_GAP = 8;

    /// <summary>
    /// Zo lang moet een nieuwe plaats van de speler blijven staan voor Fred hem meldt. Was 2 s; met Jack die er direct
    /// op reageerde kwam Fred 6 tot 21 s na de inhaalactie (Spa, 1 oktober). Jack wacht nu op Fred.
    /// </summary>
    private const double PLAYER_POSITION_CONFIRM = 1.0;
    private string _lastOther = "";
    private PitMode _lastPitMode;
    /// <summary>The lap's valid flag on the frame before; null until the first frame of the session.</summary>
    private bool? _prevLapValid;
    private float _lastSpeed;
    /// <summary>Where the car was on the frame before (x, z), to tell a restart's jump from a stop.</summary>
    private (float X, float Z) _lastPos;
    private bool _stallSaid;
    private float _playerBest;
    private DateTime _lastPlayerEvent = DateTime.MinValue;

    // Baan
    private FlagColour _lastFlag = FlagColour.None;
    private DateTime _lastFlagSaid = DateTime.MinValue;
    private bool _cautionSaid;
    private bool _raining;
    private (string Name, int Position, DateTime At)? _lastIncident;

    /// <summary>Koppelt de tracker van het veld: zijn gebeurtenissen worden momenten.</summary>
    public void Attach(ParticipantTracker tracker)
    {
        _tracker = tracker;
        tracker.OnOvertake += (_, e) => OvertakeInField(e);
        tracker.OnBattle += (_, e) => BattleInField(e);
        tracker.OnFastestLap += (_, e) => FastestLap(e);
        tracker.OnDriverRetired += (_, e) => Retired(e);
        tracker.OnDriverPitting += (_, e) => PittingInField(e);
        tracker.OnDriverLeftPits += (_, e) => LeftPitsInField(e);
        tracker.OnIncident += (_, e) => Incident(e);
        tracker.OnDriverFinished += (_, e) => Finished(e);
        tracker.OnLeaderLap += (_, lap) => LeaderLap(lap);
        tracker.OnOvertake += (_, e) => RaceEvent($"Observed pass: {BoothName(e.OvertakerName)} passed {BoothName(e.PassedName)} for {(e.Class.Length > 0 ? e.Class + " class " : "")}P{e.NewPosition}.");
        tracker.OnIncident += (_, e) => RaceEvent($"Observed {e.Kind}: {BoothName(e.DriverName)}{(e.OtherName.Length > 0 ? " with " + BoothName(e.OtherName) : "")}.");
        tracker.OnDriverRetired += (_, e) => RaceEvent($"{BoothName(e.DriverName)} retired during this observed segment.");
    }

    private IReadOnlyList<ParticipantTracker.Driver> Field =>
        _tracker?.Field ?? Array.Empty<ParticipantTracker.Driver>();

    private bool Multiclass => _tracker?.Multiclass == true;

    /// <summary>The class of the overall leader: its leader leads the race, the leaders of the other classes lead their class.</summary>
    private string TopClass => Field.FirstOrDefault()?.Class ?? "";

    /// <summary>The cars of one class (in a single-class race: all), in order.</summary>
    private List<ParticipantTracker.Driver> ClassField(string cls) =>
        Multiclass ? Field.Where(d => d.Class == cls).OrderBy(d => d.ClassPosition).ToList() : Field.ToList();

    /// <summary>A driver's place that counts: in the class in a multiclass race.</summary>
    private static int Rank(ParticipantTracker.Driver d) => d.ClassPosition > 0 ? d.ClassPosition : d.Position;

    /// <summary>The player's class and place in it, from the telemetry (works before the tracker has seen a lap).</summary>
    private (string Class, int Rank, bool Multi) PlayerRank(TelemetryData t)
    {
        var active = t.Participants.Where(p => p.IsActive && !string.IsNullOrEmpty(p.Name) && p.RacePosition > 0).ToList();
        bool multi = active.Select(p => p.CarClass ?? "").Where(c => c.Length > 0).Distinct().Count() >= 2;
        string cls = t.CarClass ?? "";
        if (!multi || cls.Length == 0 || t.Position <= 0) return ("", t.Position, false);
        return (cls, 1 + active.Count(p => p.RacePosition < t.Position && (p.CarClass ?? "") == cls), true);
    }

    private Pos PlayerPos(int rank) => new(rank, _playerClassMulti ? _playerClass : "");
    private string _playerClass = "";
    private bool _playerClassMulti;

    private bool HasField => _tracker?.HasField == true;
    private bool HasRaceLeader => Field.FirstOrDefault()?.Position == 1;

    // ═══════════════════════════════════════════════════════════════
    // De AMS2 dedicated server (Ams2ServerFeed)
    // ═══════════════════════════════════════════════════════════════

    /// <summary>
    /// Iets wat de dedicated server zag en de telemetrie niet (zeker) weet: wie
    /// wie raakte, wie straf kreeg voor afsnijden, wie de race director eruit
    /// zette, wie de verbinding verbrak. Kind: contact, crash, track_limits, kicked, left.
    /// </summary>
    public sealed record ServerEvent(string Kind, string Driver, string? Other = null);

    private readonly System.Collections.Concurrent.ConcurrentQueue<ServerEvent> _serverEvents = new();
    private DateTime _serverFeedUntil = DateTime.MinValue;

    /// <summary>De naam van de speler zoals de game hem geeft; de feed zoekt hem op de server.</summary>
    public string PlayerName => _player;

    /// <summary>
    /// The name the player chose to be called (the PitCrew display name): Fred and Ed say it, in full and as written, where
    /// they would say the game's driver name (the Steam or profile name). Empty: the game's name, as before (15 Oct 2026).
    /// </summary>
    public string PlayerSpokenName { get; set; } = "";

    /// <summary>Vanuit de feed-thread: wordt bij de volgende telemetrie-tick verwerkt.</summary>
    public void PostServerEvent(ServerEvent e) => _serverEvents.Enqueue(e);

    /// <summary>
    /// De feed leeft: dan komt contact van de server (zeker, met beide namen) en
    /// niet uit de gok van de tracker (snelheid valt weg met een auto dichtbij),
    /// anders hoor je dezelfde tik twee keer.
    /// </summary>
    public void ServerFeedAlive(TimeSpan validFor) => _serverFeedUntil = Now + validFor;

    private bool ServerFeedActive => Now < _serverFeedUntil;

    private Who WhoNamed(string name) =>
        _player.Length > 0 && string.Equals(name, _player, StringComparison.OrdinalIgnoreCase) ? Me() : new Who(name);

    private int PositionOf(string name) =>
        Field.FirstOrDefault(d => string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase)) is { } d ? Rank(d) : 0;

    private void DrainServerEvents()
    {
        while (_serverEvents.TryDequeue(out var e))
        {
            if (!IsRace || _raceOver) continue;
            bool playerInvolved = WhoNamed(e.Driver).Equals(Me()) || (e.Other != null && WhoNamed(e.Other).Equals(Me()));
            switch (e.Kind)
            {
                case "contact" or "crash" when e.Other != null:
                {
                    // Van de speler zelf hebben we het net gehad (Jack/Fred over zijn eigen contact).
                    if (playerInvolved && (Now - _lastPlayerEvent).TotalSeconds < 20) break;
                    bool crash = e.Kind == "crash";
                    string trigger = crash ? "incident_crash" : "incident_contact";
                    var who = WhoNamed(e.Driver);
                    var other = WhoNamed(e.Other);
                    var pos = new Pos(PositionOf(e.Driver), "");
                    _lastIncident = (e.Driver, pos.Value, Now);
                    Add("incident:" + e.Driver, crash ? 9 : 8, false, 12, () =>
                        Fred(trigger, crash ? Line("Fred", trigger, who, other, 2) : Line("Fred", trigger, who, other, pos),
                             Ed(0.7, trigger + "_ed", who, other)));
                    break;
                }
                case "track_limits":
                {
                    var who = WhoNamed(e.Driver);
                    var pos = new Pos(PositionOf(e.Driver), "");
                    Add("limits:" + e.Driver, 4, true, 15, () =>
                        Fred("track_limits_other", Line("Fred", "track_limits_other", who, pos), null));
                    break;
                }
                case "kicked":
                {
                    var who = WhoNamed(e.Driver);
                    Add("kicked:" + e.Driver, 8, false, 30, () =>
                        Fred("race_director_kick", Line("Fred", "race_director_kick", who),
                             Ed(0.8, "race_director_kick_ed", who)));
                    break;
                }
                case "left":
                {
                    if (playerInvolved) break;
                    var who = WhoNamed(e.Driver);
                    var pos = new Pos(PositionOf(e.Driver), "");
                    Add("left:" + e.Driver, 5, false, 20, () =>
                        Fred("driver_disconnected", Line("Fred", "driver_disconnected", who, pos), null));
                    break;
                }
            }
        }
    }

    /// <summary>How Fred opens a race he joins while it is already on screen (ReplayCoachSession).</summary>
    public enum WatchIntro
    {
        /// <summary>No opening: the same replay again after a scrub or a pause, or a restart.</summary>
        None,
        /// <summary>A replay: where we are and how the race stands, not "live".</summary>
        Replay,
        /// <summary>Another car live, in commentary mode: "live in RaceRoom", and how the race stands.</summary>
        Live,
    }

    /// <summary>The opening of a watched race was said (ReplayCoachSession: not again after a scrub).</summary>
    public bool WatchIntroSaid { get; private set; }

    /// <summary>Nieuwe sessie: alles terug naar het begin, en Fred opent de uitzending.</summary>
    /// <param name="quietIntro">The same session again within moments (a restart): everything starts over, no new welcome.</param>
    /// <param name="watchIntro">A race joined on screen (a replay, another car live): Fred opens with how it stands instead.</param>
    public void StartSession(TelemetryData t, string gameName, bool quietIntro = false, WatchIntro watchIntro = WatchIntro.None)
    {
        _moments.Clear();
        _lastFred = DateTime.MinValue;
        _saidAt.Clear();
        _recentLines.Clear();
        _mentioned.Clear();
        _battleSaid.Clear();
        _recentTemplates.Clear();

        _session = t.SessionState;
        (_track, _trackShort) = TrackLabel(t);
        if (t.TrackName != _trackRaw) { _recordTrack = _recordCar = null; }
        _trackRaw = t.TrackName ?? "";
        _historyFacts = TrackHistory.Facts(t.TrackName, t.TrackVariation, _lines.CurrentLanguage);
        _fillerSaid.Clear();
        _lastFiller = Now;
        _fillerTurn = _random.Next(4);
        // The AI line of the last session is about that one
        _aiSession.Cancel();
        _aiSession = new CancellationTokenSource();
        _aiAsk = null;
        _quietSpells = 0;
        _aiRequests.Clear();
        ResetNarrative();
        ResetStory();
        _car = t.CarName ?? "";
        _carSpoken = SpokenNames.Car(t.CarName, t.CarDisplayName);   // _car stays the key (records, same car)
        _lapsInEvent = (int)t.LapsInEvent;
        _player = t.PlayerName ?? "";
        _position = t.Position;

        _lastRaceState = t.RaceState;
        _raceRunning = IsRace && t.RaceState == RaceState.Racing;
        _startSeen = _raceRunning;
        _raceOver = false;
        _lapOneSaid = _finalLapSaid = _playerFinished = false;
        _raceStartAt = DateTime.MinValue;
        _startMover = _startLoser = null;
        _leaderLaps = 0;
        _leader = _leadExplained = "";
        _winner = _winnerClass = "";
        _finishers.Clear();
        _lastUpdate = Now;
        _updateTurn = 0;
        _storiesTold.Clear();
        _lastLeadGap = null;

        _stablePos = _candidatePos = _announcedPos = 0; _passCause = null;
        _positionSaid = DateTime.MinValue;
        _lastOther = "";
        _lastPitMode = t.PitMode;
        _prevLapValid = null;
        _lastSpeed = 0;
        _lastPos = default;
        _stallSaid = false;
        _playerBest = 0;
        _lastPlayerEvent = DateTime.MinValue;
        _lastPlayerKind = "";

        _lastFlag = t.HighestFlag;
        _lastFlagSaid = DateTime.MinValue;
        _cautionSaid = false;
        _raining = t.RainDensity > 0.1f;
        _lastIncident = null;

        // A race already running on screen (a replay, another car live): the start was never seen, but the race is on. The
        // leader's laps so far count and the opening lap's quiet is filled at once; before, the race order and the quiet
        // spells waited for the leader to finish a lap while watched, nearly two minutes at Monza with only the passes and the
        // battles to say (27 Oct 2026, the owner after a RaceRoom replay: "far too much silence").
        WatchIntroSaid = false;
        if (ReplayViewing && _raceRunning)
        {
            _leaderLaps = t.Participants.Where(p => p.IsActive && p.RacePosition == 1).Select(p => p.LapsCompleted).FirstOrDefault();
            _raceStartAt = Now.AddSeconds(-OpeningLapQuietFrom);
        }

        if (watchIntro != WatchIntro.None) QueueWatchIntro(t, gameName, watchIntro == WatchIntro.Live);
        else if (!quietIntro) SpeakIntro(t, gameName);
    }

    // ═══════════════════════════════════════════════════════════════
    // Elk meetmoment
    // ═══════════════════════════════════════════════════════════════

    /// <summary>
    /// Elk meetmoment, ook op de opstelronde en in de pits: kijkt wat er
    /// gebeurt en maakt er momenten van.
    /// </summary>
    public void Observe(TelemetryData t)
    {
        var now = Now;
        if (t.GameState != GameState.IngamePlaying && !(ReplayViewing &&
                t.GameState is GameState.IngameReplay or GameState.FrontEndReplay)) return;

        _session = t.SessionState;
        if (!string.IsNullOrEmpty(t.PlayerName)) _player = t.PlayerName;
        _position = t.Position;
        _moments.RemoveAll(m => m.Expires <= now);
        DrainServerEvents();

        WatchWeather();
        WatchFlags(t, now);
        bool playerData = !(ReplayViewing && t.ViewingOtherCar);
        if (playerData) WatchPlayerOnTrack(t, now);
        _raining = _raining ? t.RainDensity >= 0.05f : t.RainDensity > 0.1f;

        if (!IsRace)
        {
            WatchTimesheet(now);
            return;
        }

        WatchStart(t);
        WatchLeader();
        if (playerData)
        {
            WatchPlayerPosition(t, now);
            WatchPlayerPit(t);
            WatchPlayerFinish(t);
            WatchFinalLapWithoutField(t);
        }
        WatchNarrative(t, now);
        WatchStory(t, now);
        WatchRaceUpdate(now);
        WatchQuiet(now, t.LapsCompleted);
        WatchAiColour(now);

        void WatchWeather()
        {
            if (!_raining && t.RainDensity > 0.1f)
                Add("weather", 5, false, 30, () => Fred("rain_start",
                    Line("Fred", "rain_start", _trackShort), Ed(0.8, "rain_start_ed")));
            else if (_raining && t.RainDensity < 0.05f)
                Add("weather", 5, false, 30, () => Fred("rain_stop",
                    Line("Fred", "rain_stop", _trackShort), Ed(0.7, "rain_stop_ed")));
        }
    }

    /// <summary>
    /// In de voorrangsketen van de coaches: als de lucht vrij is, zegt Fred
    /// het belangrijkste moment dat nog nieuws is. True als hij iets zei.
    /// </summary>
    public bool SpeakNext()
    {
        if (_moments.Count == 0 || !_air.IsClear()) return false;
        var now = Now;
        bool routineOk = (now - _lastFred).TotalSeconds >= RoutineGap;

        var ready = _moments
            .Where(m => m.NotBefore <= now && m.Expires > now && (routineOk || !m.Routine))
            .OrderByDescending(m => m.Priority)
            .ThenByDescending(m => m.Created)
            .ToList();

        foreach (var m in ready)
        {
            _moments.Remove(m);
            if (m.Topic != null && _air.Taken(m.Topic, "Fred")) continue;
            if (m.Deliver())
            {
                if (m.Topic != null) _air.Claim(m.Topic, "Fred");
                return true;
            }
        }
        return false;
    }

    private void Add(string key, int priority, bool routine, double lifeSeconds, Func<bool> deliver, double delaySeconds = 0,
        string? topic = null)
    {
        var now = Now;
        _moments.RemoveAll(m => m.Key == key);
        _moments.Add(new Moment
        {
            Key = key,
            Priority = priority,
            Routine = routine,
            Created = now,
            NotBefore = now.AddSeconds(delaySeconds),
            Expires = now.AddSeconds(delaySeconds + lifeSeconds),
            Deliver = deliver,
            Topic = topic,
        });
        if (_moments.Count > 16)
            _moments.Remove(_moments.OrderBy(m => m.Priority).ThenBy(m => m.Created).First());
    }

    // ═══════════════════════════════════════════════════════════════
    // De opening
    // ═══════════════════════════════════════════════════════════════

    private void SpeakIntro(TelemetryData t, string gameName)
    {
        var field = t.Participants
            .Where(p => p.IsActive && !string.IsNullOrEmpty(p.Name) && p.RacePosition > 0)
            .OrderBy(p => p.RacePosition)
            .ToList();
        int cars = field.Count;
        // Without a list of the drivers, the number of cars the game gives where it shows the cars themselves too (AC EVO, their
        // positions): "10 laps, 10 cars". Not from a count alone (AC's static page).
        int carsInSession = cars >= 2 ? cars : t.OtherCars.Length > 0 ? Math.Max(t.NumParticipants, t.OtherCars.Length + 1) : 0;
        var parts = new List<string> { Line("Fred", "intro_welcome", _track, gameName) };
        // More than one class: say which (a field of LMDh, GT3 and GT4 is not "25 cars" racing each other).
        var classes = field.Select(p => p.CarClass ?? "").Where(c => c.Length > 0).Distinct().ToList();
        var (myClass, myRank, multi) = PlayerRank(t);
        _playerClass = myClass;
        _playerClassMulti = multi;
        if (t.RaceState == RaceState.NotStarted) _playerGridRank = myRank;
        EdReply? ed;
        // Zonder naam (spellen zonder deelnemerslijst) heet de speler naar de auto: dan niet twee keer de auto.
        string IntroPlayer() => _player.Length > 0 ? Line("Fred", "intro_player", Me(), _carSpoken) : Line("Fred", "intro_car", _carSpoken);

        switch (_session)
        {
            case SessionState.Race or SessionState.FormationLap:
            {
                parts.Add(carsInSession >= 2
                    ? (_lapsInEvent > 0 ? Line("Fred", "intro_race_laps", _lapsInEvent, carsInSession) : Line("Fred", "intro_race", carsInSession))
                    : Line("Fred", "intro_race_plain"));
                if (classes.Count >= 2) parts.Add(Line("Fred", "intro_classes", classes.Count, ListOf(classes)));

                // Op de grid is de volgorde de startopstelling.
                bool onGrid = cars >= 2 && t.RaceState == RaceState.NotStarted;
                string pole = onGrid ? field[0].Name : "";
                string second = onGrid ? field[1].Name : "";
                if (onGrid && pole == _player)
                {
                    parts.Add(Line("Fred", "intro_pole_player", Me(), new Who(second), _carSpoken));
                    ed = Ed(1, "race_intro_pole_ed", Me());
                }
                else if (onGrid)
                {
                    parts.Add(Line("Fred", "intro_pole", new Who(pole), new Who(second)));
                    // A presenter opens with the front of the grid. The player's own slot belongs in the opening when he
                    // starts there (the first three); from the midfield he is one of the field (the owner, 11 November 2026:
                    // "He should be focused on the race not specifically on me"; it was "André de Jong lines up in P13...
                    // 12 cars ahead of André de Jong" before every race).
                    if (myRank is >= 1 and <= 3)
                    {
                        parts.Add(Line("Fred", "intro_player_grid", Me(), PlayerPos(myRank), _carSpoken));
                        // "4 cars ahead of de Jong": in a multiclass race the cars of his own class.
                        ed = t.Position == 2 ? Ed(1, "race_intro_front_row_ed", Me(), new Who(pole))
                           : _lapsInEvent > 0 ? Ed(1, "race_intro_ed", Me(), myRank - 1, _lapsInEvent)
                           : Ed(1, "race_intro_nolaps_ed", Me(), myRank - 1);
                    }
                    else ed = Ed(0.8, "session_intro_ed");
                }
                else
                {
                    // No grid to read (a rolling start, a game that calls the race started at once): with a field the race
                    // is the story; without one the player's car is all there is to introduce.
                    if (cars < 2) parts.Add(IntroPlayer());
                    ed = Ed(0.8, "session_intro_ed");
                }
                break;
            }
            case SessionState.Qualify:
                parts.Add(carsInSession >= 2 ? Line("Fred", "intro_qualify", carsInSession) : Line("Fred", "intro_qualify_plain"));
                parts.Add(IntroPlayer());
                ed = Ed(1, "qualify_intro_ed");
                break;
            case SessionState.TimeAttack:
                // Without a player name (Assetto Corsa Rally) "Just the Subaru Impreza S3, the Subaru Impreza S3 and the stopwatch"
                parts.Add(_player.Length > 0 ? Line("Fred", "intro_timetrial", Me(), _carSpoken) : Line("Fred", "intro_timetrial_car", _carSpoken));
                ed = Ed(0.8, "timetrial_intro_ed");
                break;
            default:
                parts.Add(carsInSession >= 2 ? Line("Fred", "intro_practice", carsInSession) : Line("Fred", "intro_practice_plain"));
                parts.Add(IntroPlayer());
                ed = Ed(0.8, "practice_intro_ed");
                break;
        }

        if (t.RainDensity > 0.1f) parts.Add(Line("Fred", "intro_rain"));
        else if (t.TrackTemp > 40) parts.Add(Line("Fred", "intro_hot", (int)MathF.Round(t.TrackTemp)));
        else if (t.TrackTemp is > 0 and < 15) parts.Add(Line("Fred", "intro_cold", (int)MathF.Round(t.TrackTemp)));

        Fred("session_intro_full", Join(parts), ed);
    }

    /// <summary>
    /// The opening of a race joined on screen (27 Oct 2026, the owner after a RaceRoom replay: "no intro about the race, the
    /// track and the drivers"): the circuit, then how the race stands now (the top three, the lap) or, on the grid, the grid;
    /// never a start or a "live" that was not. A moment, said as soon as the picture runs and the air is clear.
    /// </summary>
    private void QueueWatchIntro(TelemetryData t, string gameName, bool live)
    {
        bool onGrid = t.RaceState == RaceState.NotStarted;
        Add("watch-intro", 10, false, 40, () =>
        {
            var field = t.Participants.Where(p => p.IsActive && !string.IsNullOrEmpty(p.Name) && p.RacePosition > 0)
                .OrderBy(p => p.RacePosition).ToList();
            // Who is where as the tracker sees it now (the snapshot is seconds old by the time the air is clear)
            var order = Field.Count >= field.Count && Field.Count > 0 ? Field.Select(d => d.Name).ToList() : field.Select(p => p.Name).ToList();
            int cars = Math.Max(field.Count, Field.Count);
            var classes = field.Select(p => p.CarClass ?? "").Where(c => c.Length > 0).Distinct().ToList();
            var parts = new List<string> { live ? Line("Fred", "intro_welcome", _track, gameName) : Line("Fred", "replay_intro_welcome", _track) };
            switch (_session)
            {
                case SessionState.Race or SessionState.FormationLap when onGrid && cars >= 2:
                    parts.Add(_lapsInEvent > 0 ? Line("Fred", "intro_race_laps", _lapsInEvent, cars) : Line("Fred", "intro_race", cars));
                    parts.Add(Line("Fred", "intro_pole", new Who(order[0]), new Who(order[1])));
                    break;
                case SessionState.Race or SessionState.FormationLap when cars >= 3:
                {
                    parts.Add(Line("Fred", "replay_intro_join", cars, new Who(order[0]), new Who(order[1]), new Who(order[2])));
                    int lap = _leaderLaps + 1;
                    if (_lapsInEvent > 1 && lap <= _lapsInEvent) parts.Add(Line("Fred", "replay_intro_lap", lap, _lapsInEvent));
                    break;
                }
                case SessionState.Race or SessionState.FormationLap:
                    parts.Add(Line("Fred", "intro_race_plain"));
                    break;
                case SessionState.Qualify:
                    parts.Add(cars >= 2 ? Line("Fred", "intro_qualify", cars) : Line("Fred", "intro_qualify_plain"));
                    break;
                case SessionState.TimeAttack:
                    break;
                default:
                    parts.Add(cars >= 2 ? Line("Fred", "intro_practice", cars) : Line("Fred", "intro_practice_plain"));
                    break;
            }
            if (classes.Count >= 2) parts.Add(Line("Fred", "intro_classes", classes.Count, ListOf(classes)));
            if (!Fred("replay_intro", Join(parts), null)) return false;
            WatchIntroSaid = true;
            return true;
        });
    }

    /// <summary>"LMDh, GT3 and GT4".</summary>
    private static string ListOf(List<string> items) =>
        items.Count == 1 ? items[0] : L.Get("speech.work_and", string.Join(", ", items.Take(items.Count - 1)), items[^1]);

    // ═══════════════════════════════════════════════════════════════
    // De race: start, eerste ronde, laatste ronde, finish
    // ═══════════════════════════════════════════════════════════════

    private void WatchStart(TelemetryData t)
    {
        if (!_startSeen && _lastRaceState == RaceState.NotStarted && t.RaceState == RaceState.Racing)
        {
            _startSeen = true;
            _lastUpdate = Now;
            _raceStartAt = Now;
            // A broadcast drops whatever it was saying when the lights go out: a long welcome held the start call until it was
            // too old to say (the commentary simulator, 26 October 2026), so the race began without a word.
            _moments.RemoveAll(m => m.Priority < 9);
            _air.Interrupt("Fred");
            // Ten seconds in: who got away well and who did not (owner, 26 October: "commentary begins from the first second")
            Add("start-report", 6, false, 15, StartReport, delaySeconds: StartReportAfter);
            var pole = Field.FirstOrDefault(d => d.Grid == 1)?.Name ?? Field.FirstOrDefault()?.Name ?? "";
            int grid = _playerClassMulti && _playerGridRank > 0 ? _playerGridRank : Field.FirstOrDefault(d => d.IsPlayer)?.Grid ?? 0;
            // LMU gives no grid slots: Grid 0 made Ed say "started from P0" (9 Oct 2026). Then the place at the start, else nothing.
            if (grid <= 0) grid = t.Position;

            Add("start", 9, false, 8, () =>
            {
                if (pole.Length == 0 || (grid <= 0 && pole != _player))
                    return Fred("race_start", Line("Fred", "race_start_plain"), Ed(0.6, "race_start_plain_ed"));
                // "Keep an eye on de Jong from P13" only when he starts at the front; otherwise the start is the field's
                var ed = pole == _player ? Ed(0.8, "race_start_pole_ed", Me())
                       : grid is >= 1 and <= 3 ? Ed(0.8, "race_start_ed", Me(), PlayerPos(grid))
                       : Ed(0.6, "race_start_plain_ed");
                return Fred("race_start", Line("Fred", "race_start", new Who(pole)), ed);
            });
        }
        if (t.RaceState == RaceState.Racing) _raceRunning = true;
        _lastRaceState = t.RaceState;
    }

    /// <summary>
    /// Een andere leider zonder inhaalactie: de leider ging de pits in, of
    /// kwam stil te staan. Dat is nieuws, en Ed zegt waarom.
    /// </summary>
    private void WatchLeader()
    {
        if (!_raceRunning || _raceOver || !HasField || !HasRaceLeader) return;
        var leader = Field.FirstOrDefault()?.Name ?? "";
        if (leader.Length == 0 || leader == _leader) return;
        var previous = _leader;
        _leader = leader;
        if (previous.Length == 0) return;
        if (_tracker?.SameVehicle(previous, leader) == true)
        {
            if (_leadExplained == previous) _leadExplained = leader;
            return; // a driver swap in the leading car is not a change of the race leader
        }

        // De inhaalactie of de uitvaller wordt pas na een paar tellen gemeld: even wachten.
        Add("new-leader", 7, false, 20, () =>
        {
            if (_leadExplained == leader || Field.FirstOrDefault()?.Name != leader) return false;
            _leadExplained = leader;
            var old = _tracker?.Get(previous);
            var ed = old is { InPit: true }
                ? Ed(1, "lead_inherited_pit_ed", new Who(leader), new Who(previous))
                : Ed(0.6, "lead_inherited_ed", new Who(leader), new Who(previous));
            return Fred("lead_inherited", Line("Fred", "lead_inherited", new Who(leader), new Who(previous)), ed);
        }, delaySeconds: 3.5);
    }

    private void LeaderLap(int lap)
    {
        _leaderLaps = lap;
        if (!IsRace || !_raceRunning) return;

        if (lap == 1 && !_lapOneSaid)
        {
            _lapOneSaid = true;
            // Even wachten: het veld moet ook over de streep zijn.
            Add("lap-one", 6, false, 40, LapOneSummary, delaySeconds: 6);
        }

        if (_lapsInEvent > 1 && lap == _lapsInEvent - 1 && !_finalLapSaid)
        {
            _finalLapSaid = true;
            Add("final-lap", 7, false, 25, FinalLap);
        }
    }

    /// <summary>When Fred says how the start went: the field is through the first metres, not yet through the first corners.</summary>
    private const double StartReportAfter = 10;

    /// <summary>Who has gained or lost the most places off the line, against the grid; or, without big moves, the order at the front.</summary>
    private bool StartReport()
    {
        var f = Field;
        if (f.Count < 3) return false;
        // Places against the grid: overall, so not in a multiclass race (the faster classes come by anyway)
        if (_tracker?.GridKnown == true && !Multiclass)
        {
            var withGrid = f.Where(d => d.Grid > 0 && !d.InPit).ToList();
            var gainer = withGrid.OrderByDescending(d => d.Grid - d.Position).FirstOrDefault();
            var loser = withGrid.OrderByDescending(d => d.Position - d.Grid).FirstOrDefault();
            int gained = gainer != null ? gainer.Grid - gainer.Position : 0, lost = loser != null ? loser.Position - loser.Grid : 0;
            if (gained >= 2 && gained >= lost)
            {
                _startMover = (gainer!.Name, gained);
                return Fred("start_gain", Line("Fred", "start_gain", new Who(gainer.Name), gained, gainer.Position), null);
            }
            if (lost >= 2)
            {
                _startLoser = (loser!.Name, lost);
                return Fred("start_loss", Line("Fred", "start_loss", new Who(loser.Name), lost, loser.Position), null);
            }
        }
        var front = Multiclass ? ClassField(TopClass) : f;
        if (front.Count < 3) return false;
        return Fred("start_clean", Line("Fred", "start_clean", new Who(front[0].Name), new Who(front[1].Name), new Who(front[2].Name)), null);
    }

    private (string Name, int Places)? _startMover, _startLoser;
    private DateTime _raceStartAt = DateTime.MinValue;

    private bool LapOneSummary()
    {
        var f = Field;
        if (f.Count < 3) return false;
        var text = Line("Fred", "lap_one", new Who(f[0].Name), new Who(f[1].Name), new Who(f[2].Name));
        EdReply? ed = Ed(0.5, "lap_one_ed", new Who(f[0].Name));

        // Places gained or lost against the grid: overall, so not in a multiclass race (the faster classes come by anyway).
        if (_tracker?.GridKnown == true && !Multiclass)
        {
            var withGrid = f.Where(d => d.Grid > 0).ToList();
            var mover = withGrid.OrderByDescending(d => d.Grid - d.Position).FirstOrDefault();
            // Said at the start already, and no further since: not again
            if (mover != null && mover.Grid - mover.Position >= 2
                && !(_startMover is { } sm && sm.Name == mover.Name && mover.Grid - mover.Position <= sm.Places))
                text = Join(text, Line("Fred", "lap_one_mover", new Who(mover.Name), mover.Grid - mover.Position, mover.Position));

            var loser = withGrid.OrderByDescending(d => d.Position - d.Grid).FirstOrDefault();
            if (loser != null && loser.Position - loser.Grid >= 3
                && !(_startLoser is { } sl && sl.Name == loser.Name && loser.Position - loser.Grid <= sl.Places))
                ed = Ed(0.9, "lap_one_loser_ed", new Who(loser.Name), loser.Position - loser.Grid, loser.Position);
        }
        return Fred("lap_one", text, ed);
    }

    private bool FinalLap()
    {
        var f = Field;
        if (f.Count < 2) return Fred("final_lap", Line("Fred", "final_lap"), Ed(0.6, "final_lap_plain_ed"));

        var gap = _tracker!.GapBetween(f[0].Name, f[1].Name);
        if (gap is not float g) return Fred("final_lap", Line("Fred", "final_lap_leader", new Who(f[0].Name)), null);

        var ed = g < 1.0f ? Ed(0.9, "final_lap_close_ed", new Who(f[1].Name), new Who(f[0].Name))
               : g < 3.0f ? Ed(0.7, "final_lap_ed", new Who(f[0].Name), Secs(g), new Who(f[1].Name))
               : Ed(0.6, "final_lap_safe_ed", new Who(f[0].Name), Secs(g));
        // Dichtbij is het een gevecht om de zege; met een paar seconden is het thuisbrengen.
        var trigger = g < 2.0f ? "final_lap_lead" : "final_lap_clear";
        return Fred("final_lap", Line("Fred", trigger, new Who(f[0].Name), new Who(f[1].Name), Secs(g)), ed);
    }

    /// <summary>Spellen zonder deelnemerslijst: de laatste ronde van de speler. Also when the game says the leader has finished
    /// (AC EVO): a lapped player's race ends at the next crossing, before their count reaches the race's laps.</summary>
    private void WatchFinalLapWithoutField(TelemetryData t)
    {
        if (HasField || _finalLapSaid || _lapsInEvent <= 1 || !_raceRunning || _playerFinished) return;
        if (t.CurrentLap < _lapsInEvent && !t.LeaderFinished) return;
        _finalLapSaid = true;
        Add("final-lap", 7, false, 25, () => Fred("final_lap", Line("Fred", "final_lap"), Ed(0.6, "final_lap_plain_ed")));
    }

    private void Finished(ParticipantTracker.FinishEvent e)
    {
        // The winner of another class than the overall winner's: that is news too.
        if (e.ClassWinner && _winner.Length > 0 && e.Class != _winnerClass)
        {
            Add("class-win:" + e.Class, 7, false, 45, () =>
                Fred("class_win", Line("Fred", "class_win", new Who(e.DriverName), e.Class), Ed(0.5, "race_win_plain_ed", new Who(e.DriverName))));
            return;
        }
        if (_winner.Length == 0)
        {
            _winner = e.DriverName;
            _winnerClass = e.Class;
            _raceOver = true;
            _moments.RemoveAll(m => m.Routine);

            int laps = _tracker?.Get(e.DriverName)?.LapsCompleted ?? _lapsInEvent;
            Add("win", 9, false, 40, () =>
            {
                var second = Field.FirstOrDefault(d => d.Position == 2 && d.Name != e.DriverName);
                var gap = second != null ? _tracker!.GapBetween(e.DriverName, second.Name) : null;
                var text = second != null && gap is float g
                    ? Line("Fred", "race_win", new Who(e.DriverName), new Who(second.Name), Secs(g))
                    : Line("Fred", "race_win_plain", new Who(e.DriverName));

                var who = new Who(e.DriverName);
                EdReply? ed =
                    e.GridPosition == 1 && laps > 0 && e.LapsLed >= laps - 1 ? Ed(1, "race_win_dominant_ed", who, e.LapsLed, laps)
                    : e.GridPosition >= 4 ? Ed(1, "race_win_comeback_ed", who, e.GridPosition)
                    : e.LapsLed > 1 ? Ed(0.9, "race_win_ed", who, e.LapsLed)
                    : Ed(0.8, "race_win_plain_ed", who);
                return Fred("race_win", text, ed);
            });
            return;
        }

        // The podium of the race: in a multiclass race that of the winner's class.
        if (Multiclass && e.Class != _winnerClass) return;
        _finishers.Add(e);
        var p2 = _finishers.FirstOrDefault(f => f.Position == 2);
        var p3 = _finishers.FirstOrDefault(f => f.Position == 3);
        if (p2 != null && p3 != null && (e == p2 || e == p3))
        {
            Add("podium", 7, false, 45, () =>
            {
                var onPodium = p2.IsPlayer ? p2 : p3.IsPlayer ? p3 : null;
                EdReply? ed = onPodium is { GridPosition: > 0 } pl && pl.GridPosition > pl.Position
                    ? Ed(1, "podium_player_ed", Me(), pl.GridPosition)
                    : Ed(0.6, "podium_ed", new Who(p2.DriverName), new Who(p3.DriverName));
                return Fred("podium", Line("Fred", "podium", new Who(p2.DriverName), new Who(p3.DriverName)), ed);
            });
            // The end of the story (the owner, 11 November 2026: "He should be able to have a complete story covering the
            // whole race"): after the podium, the fastest lap of the race, the drive of the day and the last word.
            Add("wrap", 6, false, 90, RaceWrap, delaySeconds: 8);
        }
    }

    /// <summary>
    /// The race in one breath, once the podium is known: who set the fastest lap, who came furthest through the field
    /// (three places or more, single-class races: a grid place is overall), and the winner once more to close.
    /// </summary>
    private bool RaceWrap()
    {
        if (_winner.Length == 0) return false;
        var field = Field.Where(d => !Multiclass || d.Class == _winnerClass).ToList();
        var parts = new List<string>();
        var quickest = field.Where(d => d.BestLap > 0).OrderBy(d => d.BestLap).FirstOrDefault();
        if (quickest != null) parts.Add(Line("Fred", "race_wrap_fastest", new Who(quickest.Name), Lap(quickest.BestLap)));
        var mover = Multiclass ? null : field.Where(d => d.Grid > 0 && d.Position > 0 && d.Grid - d.Position >= 3 && d.Name != _winner)
            .OrderByDescending(d => d.Grid - d.Position).FirstOrDefault();
        if (mover != null) parts.Add(Line("Fred", "race_wrap_mover", new Who(mover.Name), mover.Grid, mover.Position));
        parts.Add(Line("Fred", "race_wrap_end", new Who(_winner)));
        return Fred("race_wrap", Join(parts), null);
    }

    private void WatchPlayerFinish(TelemetryData t)
    {
        if (_playerFinished || t.RaceState != RaceState.Finished || !_startSeen) return;
        _playerFinished = true;
        int grid = Field.FirstOrDefault(d => d.IsPlayer)?.Grid ?? 0;

        // Even wachten: als de speler wint, meldt de tracker dat met de winnaarstekst.
        Add("player-finish", 8, false, 60, () =>
        {
            int pos = _playerRank > 0 ? _playerRank : _position;
            if (_winner == _player && _player.Length > 0) return false;
            if (!HasField || _winner.Length == 0 && pos == 1)
                return pos == 1
                    ? Fred("player_finish", Line("Fred", "player_finish_win", Me()), Ed(0.9, "race_win_plain_ed", Me()))
                    : Fred("player_finish", Line("Fred", "player_finish", Me(), PlayerPos(pos)), null);

            // Op het podium noemt Fred de speler al bij het podium (in een race met klassen alleen in de klasse van de winnaar).
            if (pos is 2 or 3 && (!_playerClassMulti || _playerClass == _winnerClass)) return false;
            // Class winner of another class: the class-win line covers it.
            if (pos == 1 && _playerClassMulti) return false;

            if (_playerClassMulti) grid = _playerGridRank;
            EdReply? ed = grid > 0 && grid - pos >= 2 ? Ed(0.9, "player_finish_gained_ed", Me(), grid - pos, grid)
                        : grid > 0 && pos - grid >= 2 ? Ed(0.9, "player_finish_lost_ed", Me(), pos - grid, grid)
                        : Ed(0.5, "player_finish_ed", Me(), PlayerPos(pos));
            return Fred("player_finish", Line("Fred", "player_finish", Me(), PlayerPos(pos)), ed);
        }, delaySeconds: 2);
    }

    // ═══════════════════════════════════════════════════════════════
    // Het veld (uit de tracker)
    // ═══════════════════════════════════════════════════════════════

    private void OvertakeInField(ParticipantTracker.OvertakeEvent e)
    {
        if (!IsRace) return;
        // A place handed over by a spin, a crash, a car slowing or a car in the pit lane is no move on that car ("Van Dieren makes
        // it stick on Kuipers" a few seconds after Kuipers was in a pile-up, commentary-sim fred_eval, 9 November 2026). A lead
        // handed over this way is still called, as an inherited lead.
        if (_tracker?.WhyLostPlace(e.PassedName) is "pit" or "contact" or "incident" or "slow") return;

        // The lead of the race is P1 of the class in front; P1 of another class is the lead of that class (said as "P1 in GT4").
        bool lead = e.NewPosition == 1 && (e.Class.Length == 0 || e.Class == TopClass);
        int priority = lead ? 8 : e.NewPosition == 1 ? 6 : e.NewPosition <= 3 ? 5 : 4;
        bool routine = !lead && e.NewPosition > 5;
        if (lead) _leadExplained = e.OvertakerName;

        Add("overtake:" + e.OvertakerName, priority, routine, 12, () =>
        {
            // In the midfield at most one pass every 20 s: in a 48-car race at Laguna Seca Fred called 65 of them and the crashes
            // got little air.
            if (routine && !Cooldown("overtake_mid", 20)) return false;
            // Nog steeds zo? Anders is het geen nieuws meer.
            var a = _tracker?.Get(e.OvertakerName);
            var b = _tracker?.Get(e.PassedName);
            if (a != null && b != null && Rank(a) > Rank(b)) return false;

            var who = new Who(e.OvertakerName);
            var passed = new Who(e.PassedName);
            var pos = new Pos(e.NewPosition, e.Class);
            var text = lead
                ? Line("Fred", "lead_change", who, passed)
                : Line("Fred", "overtake", who, passed, pos);
            var ed = Plausible(e.PaceDelta) is float p && p >= 0.2f
                ? Ed(lead ? 0.9 : 0.6, "overtake_pace_ed", who, passed, Secs(p))
                : Ed(lead ? 0.9 : 0.4, lead ? "lead_change_ed" : "overtake_ed", who, passed, pos);
            if (!Fred(lead ? "lead_change" : "overtake", AtCorner(text, e.LapDistance), ed)) return false;
            // The 20 s above never held: the line is remembered as "overtake", and nothing wrote "overtake_mid" (found 11 November 2026)
            if (routine) _saidAt["overtake_mid"] = Now;
            return true;
        });
    }

    private void BattleInField(ParticipantTracker.BattleEvent e)
    {
        if (_raceOver) return;
        bool front = e.Position == 1;
        int priority = front ? 5 : 3;   // the player's battle weighs what any battle weighs (it had 4)
        // Gevechten in het middenveld niet een na een: er gebeurt meer in de race.
        Add("battle:" + e.Driver2Name, priority, !front, 20, () =>
            (front || Cooldown("battle", 45)) && SpeakBattle(e.Driver1Name, e.Driver2Name, e.Laps, Plausible(e.PaceDelta)));
    }

    /// <summary>Wanneer Fred een gevecht (dit tweetal, om deze plaats) het laatst noemde.</summary>
    private readonly Dictionary<string, DateTime> _battleSaid = new();
    private const double BATTLE_AGAIN = 200;

    /// <summary>Een gevecht, met het gat zoals het nu is. Ed zegt wie sneller is, of hoe lang het al duurt.</summary>
    private bool SpeakBattle(string ahead, string behind, int laps, float? paceDelta)
    {
        var a = _tracker?.Get(ahead);
        var b = _tracker?.Get(behind);
        if (a == null || b == null || Rank(b) != Rank(a) + 1 || a.Class != b.Class || a.InPit || b.InPit) return false;
        if (_tracker!.GapBetween(ahead, behind) is not float gap || gap > 1.0f) return false;

        // Hetzelfde gevecht niet steeds opnieuw: pas weer als er tijd overheen is.
        string pair = $"{ahead}|{behind}|{Rank(a)}";
        if (_battleSaid.TryGetValue(pair, out var said) && (Now - said).TotalSeconds < BATTLE_AGAIN) return false;

        var wa = new Who(ahead);
        var wb = new Who(behind);
        EdReply? ed = paceDelta is float p && p >= 0.15f ? Ed(0.6, "battle_faster_ed", wb, wa, Secs(p))
                    : paceDelta is float q && q <= -0.15f ? Ed(0.6, "battle_holding_ed", wa, wb, Secs(-q))
                    : laps >= 2 ? Ed(0.5, "battle_laps_ed", wa, wb, laps)
                    : Ed(0.3, "battle_ed", wa, wb, PosOf(a));
        if (!Fred("battle", Line("Fred", "battle", wa, wb, PosOf(a), Secs(gap)), ed)) return false;
        _battleSaid[pair] = Now;
        return true;
    }

    /// <summary>A driver's place as it is said: in the class in a multiclass race.</summary>
    private Pos PosOf(ParticipantTracker.Driver d) => Multiclass ? new Pos(Rank(d), d.Class) : new Pos(d.Position);

    private void FastestLap(ParticipantTracker.FastestLapEvent e)
    {
        if (e.IsPlayer) _moments.RemoveAll(m => m.Key == "player-pb");
        if (_raceOver) return;

        // The fastest lap of another class than the one in front (a GT4 record is never the race record).
        if (e.Class.Length > 0)
        {
            if (!IsRace) return;
            Add("fastest:" + e.Class, 3, true, 30, () =>
                Cooldown("fastest_lap_class:" + e.Class, 120)
                && Fred("fastest_lap_class:" + e.Class, Line("Fred", "fastest_lap_class", new Who(e.DriverName), Lap(e.LapTime), e.Class), null));
            return;
        }

        string trigger = IsRace ? "fastest_lap" : _session == SessionState.Qualify ? "provisional_pole" : "timesheet_top";
        int priority = IsRace ? 4 : _session == SessionState.Qualify ? 7 : 3;
        bool routine = _session != SessionState.Qualify;

        Add("fastest", priority, routine, 30, () =>
        {
            // In de race is de snelste ronde bijzaak: niet elke verbetering.
            if (IsRace && !Cooldown(trigger, 90)) return false;
            var who = new Who(e.DriverName);
            EdReply? ed = null;
            // Meer dan twee seconden sneller: de oude tijd was geen echte maatstaf (uitloopronde, eerste ronde).
            if (e.PreviousTime > 0 && e.PreviousTime > e.LapTime && e.PreviousTime - e.LapTime <= 2f)
            {
                var better = Secs(e.PreviousTime - e.LapTime);
                ed = e.PreviousDriver == e.DriverName
                    ? Ed(0.5, "fastest_lap_own_ed", who, better)
                    : Ed(routine ? 0.5 : 0.9, "fastest_lap_ed", who, better, new Who(e.PreviousDriver));
            }
            return Fred(trigger, Line("Fred", trigger, who, Lap(e.LapTime)), ed);
        });
    }

    private void Retired(ParticipantTracker.DriverEvent e)
    {
        if (!IsRace) return;
        if (e.Position == 1)
            _leadExplained = Field.FirstOrDefault(d => d.Name != e.DriverName)?.Name ?? _leadExplained;
        Add("retired:" + e.DriverName, 8, false, 40, () =>
        {
            // Viel de leider uit, dan zegt Ed wie de leiding erft.
            var leader = Field.FirstOrDefault(d => d.Position == 1 && d.Name != e.DriverName);
            var ed = e.Position == 1 && leader != null
                ? Ed(1, "retired_leader_ed", new Who(e.DriverName), new Who(leader.Name))
                : Ed(0.8, "retired_ed", new Who(e.DriverName), new Pos(e.Position, e.Class));
            return Fred("driver_retired", Line("Fred", "driver_retired", new Who(e.DriverName), new Pos(e.Position, e.Class)), ed);
        });
    }

    private void PittingInField(ParticipantTracker.DriverEvent e)
    {
        if (_raceOver) return;
        bool front = e.Position <= 3;
        var pos = new Pos(e.Position, e.Class);
        // The leader's stop first and kept a little longer: when P1 and P2 came in a second apart, the leader's moment ran
        // out while Fred called P2's (commentary-sim, 17 Oct).
        Add("pit:" + e.DriverName, e.Position == 1 ? 6 : front ? 5 : 3, !front, front ? 25 : 15, () =>
            Fred("driver_pitting_other", Line("Fred", "driver_pitting_other", new Who(e.DriverName), pos),
                 Ed(front ? 0.6 : 0.3, "pit_other_ed", new Who(e.DriverName), pos)), topic: SpeechTopics.PitIn(e.DriverName));
    }

    private void LeftPitsInField(ParticipantTracker.DriverEvent e)
    {
        if (_raceOver || e.Position > 6) return;
        Add("pit:" + e.DriverName, 2, true, 12, () =>
            Fred("pit_exit_other", Line("Fred", "pit_exit_other", new Who(e.DriverName), new Pos(e.Position, e.Class)), null),
            topic: SpeechTopics.PitOut(e.DriverName));
    }

    private void Incident(ParticipantTracker.IncidentEvent e)
    {
        // Van de speler hebben we het net al gehad (contact, van de baan). One spin of the player was told three times in a
        // minute (LMU, 11 November 2026): first from his own telemetry, then twice more from the field's (after 24 and 57 s:
        // "spin", then "slowing"). His own incident counts once in a minute, whichever of the two saw it first. The tracker
        // can have the player's car without his name: then the place tells it is him.
        bool isPlayer = e.IsPlayer || (_player.Length > 0 && e.DriverName == _player)
                        || (string.IsNullOrWhiteSpace(e.DriverName) && e.Position > 0 && e.Position == _position);
        if ((isPlayer || e.OtherIsPlayer) && (Now - _lastPlayerEvent).TotalSeconds < PLAYER_INCIDENT_ONCE) return;
        if (isPlayer || e.OtherIsPlayer) _lastPlayerEvent = Now;
        _lastIncident = (e.DriverName, e.Position, Now);

        var who = isPlayer ? Me() : new Who(e.DriverName);
        var pos = new Pos(e.Position, e.Class);

        // Crashes and contact are the action (Laguna Seca, 2 October: "takeovers are nice, but crashes make the heart pump"):
        // above every overtake but the lead, said by name, with the corner.
        if (e.Kind is "crash" or "contact")
        {
            // Op een PitCrew-server weet de server het zeker; zijn melding komt via DrainServerEvents.
            if (e.Kind == "contact" && ServerFeedActive) return;
            var other = e.OtherIsPlayer ? Me() : new Who(e.OtherName);
            bool crash = e.Kind == "crash";
            string trigger = crash ? "incident_crash" : "incident_contact";
            Add("incident:" + e.DriverName, crash ? 9 : 8, false, 12, () =>
            {
                // One collision line at a time: a pile-up comes out of the tracker as a row of contacts, one per tick, and
                // Fred had four of them in sixteen seconds (ACC, 11 November 2026). The crash, with its count, goes first.
                if (!Cooldown("incident_any", INCIDENTS_APART)) return false;
                var text = crash ? Line("Fred", trigger, who, other, e.Count) : Line("Fred", trigger, who, other, pos);
                if (!Fred(trigger, e.LapDistance >= 0 ? AtCorner(text, e.LapDistance) : text, Ed(0.7, trigger + "_ed", who, other)))
                    return false;
                _saidAt["incident_any"] = Now;
                return true;
            });
            return;
        }

        // In de kwalificatie is de positie een plek op de tijdenlijst: dan
        // gaat het om de ronde die verloren is, niet om de plaats.
        string single = !IsRace ? "quali_incident" : e.Kind switch
        {
            "spin" => "incident_spin",
            "moment" => "incident_moment",
            "slowing" => "incident_slowing",
            _ => "incident_dropped",
        };
        string edTrigger = !IsRace ? "quali_incident_ed" : e.Kind == "moment" ? "incident_moment_ed" : "incident_ed";
        int priority = e.Kind == "spin" ? 7 : 6;
        // The player by name: the tracker can lack it for the player's own car, and Fred then said "the car in P15" about the
        // player spinning (Monza, 2 October).
        Add("incident:" + e.DriverName, priority, false, 10, () =>
        {
            var text = Line("Fred", single, who, pos);
            return Fred(single, e.LapDistance >= 0 ? AtCorner(text, e.LapDistance) : text, Ed(0.6, edTrigger, who, pos));
        });
    }

    /// <summary>
    /// De stand, om de beurt: de kop van de race, het dichtste gevecht, waar
    /// de speler rijdt, en wie de meeste plaatsen won. Zo komt het hele veld
    /// aan bod, en niet steeds dezelfde drie namen.
    /// </summary>
    private void WatchRaceUpdate(DateTime now)
    {
        if (!_raceRunning || _raceOver || !HasField || !HasRaceLeader || _leaderLaps < 1) return;
        if ((now - _lastUpdate).TotalSeconds < RaceUpdateInterval) return;
        if (_moments.Any(m => m.Key == "update")) return;

        Add("update", 2, true, 20, SayRaceUpdate);
    }

    private readonly Dictionary<string, DateTime> _storiesTold = new();

    /// <summary>
    /// Not the same picture again soon: the race-order lines say what changed. In commentary mode they fill every quiet spell,
    /// and the simulated race had "de Jong holds P8, Visser two tenths up the road" four times in two minutes and the same
    /// biggest mover three times (26 October 2026). A key is the picture (who, where, the gap to the second); the same key
    /// within <paramref name="seconds"/> is skipped, and the next kind of line in turn is tried.
    /// </summary>
    private bool NewStory(string key, double seconds)
    {
        var now = Now;
        if (_storiesTold.TryGetValue(key, out var at) && (now - at).TotalSeconds < seconds) return false;
        if (_storiesTold.Count > 256)
            foreach (var old in _storiesTold.Where(kv => (now - kv.Value).TotalMinutes > 10).Select(kv => kv.Key).ToList())
                _storiesTold.Remove(old);
        _storiesTold[key] = now;
        return true;
    }

    /// <summary>The next of the race-order lines in turn (front, closest battle, the player, another class, the mover).</summary>
    private bool SayRaceUpdate()
    {
        if (!HasField || !HasRaceLeader) return false;
        for (int i = 0; i < 5; i++)
        {
            int kind = (_updateTurn + i) % 5;
            bool said = kind switch
            {
                0 => UpdateFront(),
                1 => UpdateClosestBattle(),
                // Where the player runs is a story of its own while he is in the first five. Further back he is one of the
                // field: a look at him once in five minutes at most, instead of every third race update ("Let's check on",
                // "Eyes on", "As for": six of those in one twenty-minute race from P23, 11 November 2026).
                2 => (_playerRank is >= 1 and <= 5 || Cooldown("player_checkin", PLAYER_CHECKIN_GAP)) && UpdatePlayer() && PlayerCheckedIn(),
                3 => UpdateClassLeader(),
                _ => UpdateMover(),
            };
            if (!said) continue;
            _updateTurn = kind + 1;
            _lastUpdate = Now;
            return true;
        }
        return false;
    }

    private const double PLAYER_CHECKIN_GAP = 300;

    private bool PlayerCheckedIn()
    {
        _saidAt["player_checkin"] = Now;
        return true;
    }

    private float? _frontGapSaid;

    private bool UpdateFront()
    {
        var f = Field;
        if (f.Count < 3 || !HasRaceLeader) return false;
        var leader = new Who(f[0].Name);
        var second = new Who(f[1].Name);
        var gap = _tracker!.GapBetween(f[0].Name, f[1].Name);
        // The same front three again only once the gap moved a second or more: rounded into the key, 0.52 and 0.4 s fell on either
        // side of a whole second, and the opening lap had the same picture twice in 18 s (the commentary simulator, 26 October)
        bool moved = gap is float gm && _frontGapSaid is float said && MathF.Abs(gm - said) >= 1f;
        if (!NewStory($"front:{f[0].Name}:{f[1].Name}:{f[2].Name}", moved ? 0 : 120)) return false;
        _frontGapSaid = gap;
        if (gap is not float g)
            return Fred("race_update", Line("Fred", "race_update_plain", leader, second, new Who(f[2].Name)), null);

        EdReply? ed;
        if (_lastLeadGap is { } prev && prev.Leader == f[0].Name && prev.Second == f[1].Name)
        {
            float change = g - prev.Gap;
            ed = change <= -0.5f ? Ed(0.8, "race_update_closing_ed", second, Secs(-change), leader)
               : change >= 0.5f ? Ed(0.8, "race_update_growing_ed", leader, Secs(change), second)
               : Ed(0.4, "race_update_steady_ed", leader, second);
        }
        else
        {
            ed = f[0].LapsLed > 1 ? Ed(0.5, "race_update_ed", leader, f[0].LapsLed) : null;
        }
        _lastLeadGap = (f[0].Name, f[1].Name, g);
        return Fred("race_update", Line("Fred", "race_update", leader, second, Secs(g), new Who(f[2].Name)), ed);
    }

    /// <summary>
    /// In a multiclass race, in turn: who leads one of the other classes, and by how much. Without this Fred only ever talked
    /// about the class in front, and the GT4 race did not exist.
    /// </summary>
    private bool UpdateClassLeader()
    {
        if (!Multiclass || _tracker == null) return false;
        var others = _tracker.Classes.Where(c => c != TopClass).ToList();
        if (others.Count == 0) return false;
        var cls = others[_classTurn++ % others.Count];
        var f = ClassField(cls).Where(d => !d.Finished).ToList();
        if (f.Count < 2) return false;
        var gap = _tracker.GapBetween(f[0].Name, f[1].Name);
        if (!NewStory($"class:{cls}:{f[0].Name}:{f[1].Name}:{(gap is float gg ? MathF.Round(gg) : -1)}", 120)) return false;
        var text = gap is float g && g < 60
            ? Line("Fred", "race_update_class", new Who(f[0].Name), new Who(f[1].Name), Secs(g), cls)
            : Line("Fred", "race_update_class_plain", new Who(f[0].Name), new Who(f[1].Name), cls);
        return Fred("race_update_class", text, null);
    }

    private int _classTurn;

    private bool UpdateClosestBattle()
    {
        // Same class only: a GT4 one second behind an LMDh in the overall order is traffic, not a fight.
        var f = Field.Where(d => !d.InPit && !d.Finished).OrderBy(d => d.Class).ThenBy(Rank).ToList();
        string? ahead = null, behind = null;
        float best = 1.0f;
        for (int i = 0; i < f.Count - 1; i++)
        {
            if (f[i + 1].Class != f[i].Class || Rank(f[i + 1]) != Rank(f[i]) + 1) continue;
            if (_tracker!.GapBetween(f[i].Name, f[i + 1].Name) is float g && g < best)
            {
                best = g;
                ahead = f[i].Name;
                behind = f[i + 1].Name;
            }
        }
        if (ahead == null || behind == null) return false;
        float? pace = Plausible(_tracker!.Get(ahead)?.Pace is float pa && _tracker.Get(behind)?.Pace is float pb ? pa - pb : null);
        return SpeakBattle(ahead, behind, 0, pace);
    }

    private bool UpdatePlayer()
    {
        var me = Field.FirstOrDefault(d => d.IsPlayer);
        if (me == null || Rank(me) <= 3 || me.Finished || me.InPit) return false;

        // The car ahead in his class, not a slower class he is about to lap.
        var ahead = Field.FirstOrDefault(d => d.Class == me.Class && Rank(d) == Rank(me) - 1);
        var gap = ahead != null ? _tracker!.GapBetween(ahead.Name, me.Name) : null;
        if (!NewStory($"player:{Rank(me)}:{ahead?.Name}:{(gap is float gg ? MathF.Round(gg) : -1)}", 90)) return false;
        var text = ahead != null && gap is float g && g < 15
            ? Line("Fred", "player_update", Me(), PosOf(me), new Who(ahead.Name), Secs(g))
            : Line("Fred", "player_update_plain", Me(), PosOf(me));

        EdReply? ed = Multiclass ? null
                    : me.Grid > 0 && me.Grid - me.Position >= 2 ? Ed(0.7, "player_update_gained_ed", Me(), me.Grid - me.Position, me.Grid)
                    : me.Grid > 0 && me.Position - me.Grid >= 2 ? Ed(0.7, "player_update_lost_ed", Me(), me.Position - me.Grid, me.Grid)
                    : null;
        return Fred("player_update", text, ed);
    }

    private bool UpdateMover()
    {
        if (_tracker?.GridKnown != true || Multiclass) return false;
        var mover = Field.Where(d => d.Grid > 0).OrderByDescending(d => d.Grid - d.Position).FirstOrDefault();
        if (mover == null || mover.Grid - mover.Position < 3) return false;
        if (!NewStory($"mover:{mover.Name}:{mover.Grid - mover.Position}", 300)) return false;
        return Fred("mover_update", Line("Fred", "mover_update", new Who(mover.Name), mover.Grid - mover.Position, mover.Position),
                    Ed(0.4, "mover_ed", new Who(mover.Name), mover.Grid));
    }

    /// <summary>Training en kwalificatie: de tijdenlijst, af en toe.</summary>
    private void WatchTimesheet(DateTime now)
    {
        if (!HasField || _moments.Any(m => m.Key == "update")) return;
        double interval = _session == SessionState.Qualify ? 180 : 300;
        if ((now - _lastUpdate).TotalSeconds < interval) return;

        Add("update", 2, true, 20, () =>
        {
            var timed = Field.Where(d => d.BestLap > 0).OrderBy(d => d.BestLap).ToList();
            if (timed.Count < 3) return false;
            var text = Line("Fred", "timesheet_update", new Who(timed[0].Name), Lap(timed[0].BestLap),
                            new Who(timed[1].Name), Secs(timed[1].BestLap - timed[0].BestLap));

            int mine = timed.FindIndex(d => d.IsPlayer);
            if (mine >= 2)
                text = Join(text, Line("Fred", "timesheet_player", Me(), mine + 1, Secs(timed[mine].BestLap - timed[0].BestLap)));

            if (!Fred("timesheet_update", text, null)) return false;
            _lastUpdate = Now;
            return true;
        });
    }

    // ═══════════════════════════════════════════════════════════════
    // De speler, als een van de coureurs
    // ═══════════════════════════════════════════════════════════════

    /// <summary>
    /// Plaatsen van de speler, uit zijn eigen positie (werkt ook zonder
    /// deelnemerslijst). Een positie telt pas als hij twee tellen blijft
    /// staan. Wint hij meer plaatsen voordat Fred aan de beurt is, dan wordt
    /// dat een opmars in plaats van een rij losse inhaalacties.
    /// </summary>
    private void WatchPlayerPosition(TelemetryData t, DateTime now)
    {
        if (!_raceRunning || _playerFinished || t.Position <= 0) return;
        // In a multiclass race the place in his class: lapping a GT4 is no place gained, an LMDh lapping a GT3 driver none lost.
        var (cls, rank, multi) = PlayerRank(t);
        _playerClass = cls;
        _playerClassMulti = multi;
        _playerRank = rank;
        _playerFieldSize = t.Participants.Count(p => p.IsActive && p.RacePosition > 0 && (!multi || (p.CarClass ?? "") == cls));
        if (_stablePos == 0 || t.PitMode != PitMode.None)
        {
            _stablePos = _announcedPos = rank; _passCause = null;
            _candidatePos = 0;
            if (t.PitMode != PitMode.None) _moments.RemoveAll(m => m.Key == "player-position");
            return;
        }
        if (rank == _stablePos) { _candidatePos = 0; RememberAhead(); return; }
        if (rank != _candidatePos)
        {
            _candidatePos = rank;
            _candidateSince = now;
            return;
        }
        if ((now - _candidateSince).TotalSeconds < PLAYER_POSITION_CONFIRM) return;

        int jump = rank - _stablePos;
        // Wie staat er nu op onze oude plek: die hebben we ingehaald, of die ons.
        // (Alleen gebruikt als het bij één plaats blijft tot Fred het zegt.)
        _lastOther = OtherAt(t, _stablePos);
        if (jump < 0) NotePassCause(t, rank, _stablePos);
        _stablePos = rank;
        _candidatePos = 0;

        // Een sprong van vier of meer is geen inhalen (herstart, pits, straf).
        if (Math.Abs(jump) > 3)
        {
            _announcedPos = rank; _passCause = null;
            return;
        }

        float at = t.LapDistance;
        bool lead = rank == 1 && (!multi || t.Position == 1);
        if (lead) _leadExplained = _player;
        // The player is one of the drivers (the owner, 11 November 2026: "Fred acts like he is in my team. He is a presenter. He
        // should be focused on the race not specifically on me"). His pass weighs what any driver's pass weighs
        // (OvertakeInField): 8 for the lead, 5 on the podium, otherwise 4. From sixth place down it is routine: it waits for a
        // quiet moment and comes at most once in PLAYER_MIDFIELD_GAP, as one line for the places won and lost in between.
        // It was 7, never routine and eight seconds apart (after the first drives, when his own pass came 10 to 70 s late):
        // in a race in a game without names that made 25 lines about one driver and none about the race.
        int priority = lead ? 8 : rank <= 3 ? 5 : 4;
        bool routine = !lead && rank > 5;
        double wait = Math.Max(0, (routine ? PLAYER_MIDFIELD_GAP : PLAYER_POSITION_GAP) - (now - _positionSaid).TotalSeconds);
        Add("player-position", priority, routine, 20, () => PlayerPositionLine(at), delaySeconds: lead ? 0 : wait);
    }

    /// <summary>From sixth place down the player's place changes are said this far apart (seconds), like any midfield story.</summary>
    private const double PLAYER_MIDFIELD_GAP = 45;
    /// <summary>One incident of the player is one story for this long (seconds), whoever saw it: his telemetry or the field's.</summary>
    private const double PLAYER_INCIDENT_ONCE = 60;
    /// <summary>Collision lines (crash, contact) at least this far apart (seconds).</summary>
    private const double INCIDENTS_APART = 10;

    /// <summary>Who is at this place now (in the player's class in a multiclass race).</summary>
    private string OtherAt(TelemetryData t, int rank)
    {
        if (!_playerClassMulti)
            return t.Participants.FirstOrDefault(p => p.IsActive && p.RacePosition == rank)?.Name ?? "";
        var mine = t.Participants.Where(p => p.IsActive && p.RacePosition > 0 && (p.CarClass ?? "") == _playerClass)
            .OrderBy(p => p.RacePosition).ToList();
        return rank >= 1 && rank <= mine.Count ? mine[rank - 1].Name : "";
    }

    private int _playerRank, _playerGridRank, _playerFieldSize;

    /// <summary>How the player stands in the race (in the class in a multiclass race), for the coaches' memory; null outside a
    /// race or before the first place was seen.</summary>
    public (int Rank, int Grid, int? Field, string? Class)? PlayerResult()
    {
        if (!IsRace || _playerRank <= 0) return null;
        return (_playerRank, _playerGridRank, _playerFieldSize > 1 ? _playerFieldSize : null, _playerClassMulti ? _playerClass : null);
    }

    /// <summary>
    /// Why the places gained since the last announcement were gained (<see cref="ParticipantTracker.WhyLostPlace"/>): taken
    /// when the pass is confirmed, because Fred may say it twenty seconds later, when the spin that handed it over is old.
    /// A gift wins over a fight: one place from a spin in a burst of two is not "carving through the field".
    /// </summary>
    private string? _passCause;
    private string _passCauseName = "";

    /// <summary>Who was ahead of the player (his class) while his place held: the cars a gain went past.</summary>
    private readonly HashSet<string> _aheadOfPlayer = new();

    private void RememberAhead()
    {
        _aheadOfPlayer.Clear();
        foreach (var d in Field)
            if (!d.IsPlayer && SameClassAsPlayer(d) && Rank(d) > 0 && Rank(d) < _stablePos) _aheadOfPlayer.Add(d.Name);
    }

    private void NotePassCause(TelemetryData t, int newRank, int oldRank)
    {
        if (_tracker == null) return;
        // The cars that were ahead and are behind now. Not "whoever is now right behind": when a car spins in front, the
        // car behind passes it too and ends up there (commentary-sim --spin-ahead), and that one was never passed.
        var passed = Field.Where(d => !d.IsPlayer && _aheadOfPlayer.Contains(d.Name) && Rank(d) > newRank)
            .Select(d => d.Name).ToList();
        if (passed.Count == 0)
            for (int r = newRank + 1; r <= oldRank; r++)
            {
                var name = OtherAt(t, r);
                if (name.Length > 0) passed.Add(name);
            }
        var why = _tracker.WhyLostPlaces(passed);
        if (why is "pit" or "contact" or "incident" or "slow" || _passCause == null)
        {
            _passCause = why ?? _passCause;
            if (why != null) _passCauseName = passed.FirstOrDefault(n => _tracker.WhyLostPlace(n) == why) ?? "";
        }
    }

    private bool PlayerPositionLine(float lapDistance)
    {
        int pos = _stablePos;
        int gained = _announcedPos - pos;
        if (gained == 0) return false;

        var me = Me();
        // Per saldo één plaats: de ingehaalde staat nu achter de speler, de inhaler ervoor.
        // (Na een paar wissels is dat niet per se wie er het laatst wisselde.) In zijn eigen klasse.
        string otherName = gained switch
        {
            1 => Field.FirstOrDefault(d => SameClassAsPlayer(d) && Rank(d) == pos + 1)?.Name ?? _lastOther,
            -1 => Field.FirstOrDefault(d => SameClassAsPlayer(d) && Rank(d) == pos - 1)?.Name ?? _lastOther,
            _ => _lastOther,
        };
        var place = PlayerPos(pos);
        object other = otherName.Length > 0 ? new Who(otherName) : gained > 0 ? L.Get("speech.car_ahead") : L.Get("speech.car_behind");
        string trigger;
        string text;
        EdReply? ed = null;
        var pace = PaceDeltaWith(otherName);
        var cause = gained > 0 ? _passCause : null;
        // A place handed over (a spin, a crash, a car in trouble or in the pits) is no "beautiful move up the inside".
        string? gift = cause switch { "pit" => "pit", "incident" or "slow" => "trouble", "contact" => "contact", _ => null };

        if (gift != null && gained == 1)
        {
            // The car the reason belongs to: the one that spun or pitted, not whoever is behind now.
            if (_passCauseName.Length > 0) other = new Who(_passCauseName);
            trigger = "position_gained_" + gift;
            text = Line("Fred", trigger, other, place, me);
            ed = gift == "contact" ? Ed(0.6, "position_gained_contact_ed", me, other) : null;
        }
        else if (gift != null && gained >= 2)
        {
            trigger = gift == "pit" ? "player_charge_pits" : "player_charge_gift";
            text = Line("Fred", trigger, me, place, gained);
        }
        else if (gained == 1 && pos == 1 && (!_playerClassMulti || _playerClass == TopClass))
        {
            trigger = "lead_change";
            text = AtCorner(Line("Fred", "lead_change", me, other), lapDistance);
            ed = Ed(0.9, "lead_change_ed", me, other, pos);
        }
        else if (gained == 1)
        {
            trigger = cause == "battle" ? "position_gained_battle" : "position_gained";
            text = AtCorner(Line("Fred", trigger, other, place, me), lapDistance);
            ed = pace is float p && p >= 0.2f ? Ed(0.6, "overtake_pace_ed", me, other, Secs(p))
                                              : Ed(0.4, "overtake_ed", me, other, place);
        }
        else if (gained >= 2)
        {
            trigger = "player_charge";
            text = Line("Fred", "player_charge", me, place, gained);
            var grid = _playerClassMulti ? _playerGridRank : Field.FirstOrDefault(d => d.IsPlayer)?.Grid ?? 0;
            if (grid > 0 && grid - pos >= 3) ed = Ed(0.7, "player_charge_ed", me, grid - pos, grid);
        }
        else if (gained == -1)
        {
            trigger = "position_lost";
            text = AtCorner(Line("Fred", "position_lost", other, place, me), lapDistance);
            ed = pace is float p && p <= -0.2f ? Ed(0.6, "overtake_pace_ed", other, me, Secs(-p))
                                               : Ed(0.4, "overtake_ed", other, me, PlayerPos(pos - 1));
        }
        else
        {
            trigger = "player_slide";
            text = Line("Fred", "player_slide", me, place, -gained);
        }

        if (!Fred(trigger, text, ed)) return false;
        _announcedPos = pos;
        _positionSaid = Now;
        _passCause = null;
        return true;
    }

    private bool SameClassAsPlayer(ParticipantTracker.Driver d) => !_playerClassMulti || d.Class == _playerClass;

    /// <summary>Hoeveel sneller de speler per ronde is dan een ander (positief: de speler).</summary>
    private float? PaceDeltaWith(string other)
    {
        if (_tracker == null || other.Length == 0) return null;
        var me = Field.FirstOrDefault(d => d.IsPlayer);
        var them = _tracker.Get(other);
        return me?.Pace is float mine && them?.Pace is float theirs ? Plausible(theirs - mine) : null;
    }

    /// <summary>Meer dan twee seconden per ronde is geen tempoverschil maar een probleem: dan geen tempo-analyse.</summary>
    private static float? Plausible(float? paceDelta) =>
        paceDelta is float p && Math.Abs(p) <= 2f ? p : null;

    private void WatchPlayerPit(TelemetryData t)
    {
        var mode = t.PitMode;
        if (_raceRunning && !_playerFinished)
        {
            if (_lastPitMode == PitMode.None && mode is PitMode.DrivingIntoPits or PitMode.InPit)
            {
                var pos = PlayerPos(PlayerRank(t).Rank);
                Add("player-pit", 5, false, 12, () =>
                    Fred("pit_entry", Line("Fred", "pit_entry", Me(), pos), Ed(0.5, "pit_entry_ed", Me(), pos)));
            }
            else if (_lastPitMode is PitMode.InPit or PitMode.DrivingOutOfPits && mode == PitMode.None)
            {
                Add("player-pit", 5, false, 15, () =>
                    Fred("pit_exit", Line("Fred", "pit_exit", Me(), PlayerPos(_playerRank > 0 ? _playerRank : _position)),
                         Ed(0.4, "pit_exit_ed", Me(), PlayerPos(_playerRank > 0 ? _playerRank : _position))));
            }
        }
        _lastPitMode = mode;
    }

    /// <summary>Van de baan en afslaan: de speler, net als de rest bij naam.</summary>
    private void WatchPlayerOnTrack(TelemetryData t, DateTime now)
    {
        bool inPit = t.PitMode != PitMode.None;

        // An off is the flag going from valid to invalid at speed. AMS2 has the lap invalid from the first frame of a race
        // (the run to the line from the grid), and Fred said "Player drops a wheel off!" twelve seconds into every race of the
        // replays (17 Oct): the first frame only sets the state, and a car standing on the grid after a restart is no off.
        if (t.LapInvalidated && _prevLapValid == true && !inPit && t.Speed > 10f && IsRacingSession(t)
            && (now - _lastPlayerEvent).TotalSeconds >= 20 && Cooldown("off_track", 60))
        {
            _lastPlayerEvent = now;
            _lastPlayerKind = "off";
            float at = t.LapDistance;
            Add("player-off", IsRace ? 4 : 3, !IsRace, 8, () =>
                Fred("off_track", AtCorner(Line("Fred", "off_track", Me()), at), Ed(0.3, "off_track_ed", Me())));
        }
        _prevLapValid = !t.LapInvalidated;

        // Stopped dead with the engine off. Not a restart or a jump back to the grid: the car is moved there in one frame
        // with its engine running, and Assetto Corsa gives no engine flag at all ("Player has stalled!" about once a lap in
        // replays of other players' races, 23 Oct). So the revs must be down too, and the car must not have jumped.
        var pos = (X: t.WorldPosition is { Length: >= 3 } w ? w[0] : 0f, Z: t.WorldPosition is { Length: >= 3 } w2 ? w2[2] : 0f);
        bool jumped = MathF.Abs(pos.X - _lastPos.X) + MathF.Abs(pos.Z - _lastPos.Z) > 20f;
        _lastPos = pos;
        if (t.Speed < 1 && _lastSpeed > 30 && !t.EngineActive && t.RPM < 300 && !jumped && !_stallSaid && !inPit)
        {
            _stallSaid = true;
            _lastPlayerEvent = now;
            Add("player-stall", 6, false, 10, () => Fred("stall", Line("Fred", "stall", Me()), Ed(0.5, "stall_ed", Me())));
        }
        if (t.Speed > 10) _stallSaid = false;
        _lastSpeed = t.Speed;
    }

    private string _lastPlayerKind = "";

    /// <summary>
    /// The player's own off or spin, as RaceAwareness sees it ("spin", "off_slow": off and slow, "off"): Fred calls it like
    /// anyone else's, by name and with the place. The game's lap-invalid flag misses most of them (Sebring, 18 October: an
    /// off at turn 4 with four wheels in the grass and two spins on the run-off at turn 16, the lap valid every time, and Fred
    /// said nothing while he called every other driver's moment). True when Fred has it to say.
    /// </summary>
    public bool PlayerIncident(string kind, float lapDistance)
    {
        if (_raceOver || _playerFinished || !(IsRace ? _raceRunning : _session is SessionState.Practice or SessionState.Test
                or SessionState.Qualify or SessionState.TimeAttack)) return false;
        var now = Now;
        // One line per incident: an off that turns into a spin becomes the spin; anything else within 20 s was already said
        // (contact, the off flag of the lap)
        bool upgrade = kind == "spin" && _lastPlayerKind != "spin";
        if ((now - _lastPlayerEvent).TotalSeconds < 20 && !upgrade) return false;
        _lastPlayerEvent = now;
        _lastPlayerKind = kind;
        _lastIncident = (_player, _playerRank > 0 ? _playerRank : _position, now);

        var pos = PlayerPos(_playerRank > 0 ? _playerRank : _position);
        float at = lapDistance;
        if (kind == "spin")
        {
            string trigger = IsRace ? "incident_spin" : "quali_incident";
            string ed = IsRace ? "incident_ed" : "quali_incident_ed";
            // Ed's qualifying answers ("time and tyres are running out in qualifying") not in practice or a warm-up
            double edChance = IsRace || _session == SessionState.Qualify ? 0.6 : 0;
            Add("player-off", IsRace ? 7 : _session == SessionState.Qualify ? 5 : 3, !IsRace && _session != SessionState.Qualify, 10,
                () => Fred(trigger, AtCorner(Line("Fred", trigger, Me(), pos), at), Ed(edChance, ed, Me(), pos)));
        }
        else
        {
            bool slow = kind == "off_slow";
            Add("player-off", IsRace ? (slow ? 6 : 4) : 3, !IsRace, 8,
                () => Fred("off_track", AtCorner(Line("Fred", "off_track", Me()), at), Ed(slow ? 0.5 : 0.3, "off_track_ed", Me())));
        }
        return true;
    }

    private static bool IsRacingSession(TelemetryData t) =>
        t.SessionState is SessionState.Practice or SessionState.Test or SessionState.Qualify
            or SessionState.Race or SessionState.TimeAttack;

    /// <summary>
    /// Contact van de speler, uit de voorrangsketen van CoachingEngine
    /// (die daarna ook Carlo naar de schade laat kijken). True als Fred iets zei.
    /// </summary>
    public bool PlayerContact(TelemetryData t, bool wall, bool major)
    {
        _lastPlayerEvent = Now;
        string trigger = wall
            ? (major ? "wall_contact_major" : "wall_contact_minor")
            : (major ? "collision_major" : "collision_minor");
        if (!major && !Cooldown(trigger, 90)) return false;
        if (!_air.IsClear()) return false;

        object other = L.Get("speech.car_other");
        if (!wall && t.LastCollisionIndex >= 0 && t.LastCollisionIndex < t.Participants.Length
            && !string.IsNullOrEmpty(t.Participants[t.LastCollisionIndex].Name))
            other = new Who(t.Participants[t.LastCollisionIndex].Name);

        var text = AtCorner(Line("Fred", trigger, Me(), other), t.LapDistance);
        return Fred(trigger, text, Ed(major ? 0.8 : 0.3, trigger + "_ed", Me(), other));
    }

    /// <summary>
    /// Een ronde van de speler. In de race meldt de tracker de snelste ronde
    /// (van wie dan ook); in training en kwalificatie noemt Fred een
    /// verbetering van de speler, met zijn plek op de tijdenlijst.
    /// </summary>
    public void OnPlayerLap(float lapTime, bool isPersonalBest)
    {
        if (lapTime <= 0 || !isPersonalBest) return;
        float previous = _playerBest;
        _playerBest = previous > 0 ? Math.Min(previous, lapTime) : lapTime;
        if (IsRace || previous <= 0 || lapTime >= previous) return;

        bool qualifying = _session == SessionState.Qualify;
        if (!Cooldown("personal_best", 45)) return;
        Add("player-pb", qualifying ? 5 : 3, !qualifying, 20, () =>
        {
            var text = Line("Fred", "personal_best", Me(), Lap(lapTime));
            if (HasField && _position > 0) text = Join(text, Line("Fred", "personal_best_position", Me(), _position));
            return Fred("personal_best", text, Ed(0.5, "personal_best_ed", Me(), Secs(previous - lapTime)));
        }, delaySeconds: 1.5);
    }

    // ═══════════════════════════════════════════════════════════════
    // Quiet spells: the track's history, the lap records, banter
    // ═══════════════════════════════════════════════════════════════

    /// <summary>A PitCrew lap record (the server's track leaderboard): who, in which car, the time, and whether it is the
    /// player's own.</summary>
    public sealed record TrackRecord(string Driver, string Car, float LapTime, bool Own);

    private string _trackRaw = "";
    private TrackRecord? _recordTrack, _recordCar;
    private IReadOnlyList<string> _historyFacts = Array.Empty<string>();
    private readonly HashSet<string> _fillerSaid = new();
    private DateTime _lastFiller = DateTime.MinValue;
    private int _fillerTurn;
    /// <summary>Fred silent this long in a race, nothing waiting: a quiet spell.</summary>
    private const double QUIET_FOR = 45;
    /// <summary>On the opening lap a quiet spell is filled sooner (s), with the race as it stands, from this long after the start.</summary>
    private double OpeningLapQuiet => Continuous ? 6 : 15;
    private const double OpeningLapQuietFrom = 20;
    /// <summary>At most one quiet-spell line this often.</summary>
    private const double FILLER_GAP = 100;

    /// <summary>The banter pairs (Fred's trigger, Ed answers with trigger + "_ed"): {0} the leader, {1} the track.</summary>
    private static readonly string[] Banter =
    {
        "banter_rhythm", "banter_mirrors", "banter_coffee", "banter_track", "banter_strategy", "banter_lapping", "banter_cockpit",
        "banter_crowd",
    };

    /// <summary>
    /// The PitCrew records on this track (any car) and with the car of this session, for the quiet spells. Set by the app once
    /// the server answered; for another track than the session's it is ignored.
    /// </summary>
    private SessionMemory? _lastRaceHere;

    /// <summary>The player's last race on this track (any car) with a noted result, for a quiet spell: "last time out here".
    /// Set by the app with the coaches' memory (CoachingEngine.SetSessionRecall); null for none.</summary>
    public void SetPlayerHistory(SessionMemory? lastRace) => _lastRaceHere = lastRace;

    public void SetTrackRecords(string track, TrackRecord? anyCar, TrackRecord? thisCar)
    {
        if (!string.Equals(track, _trackRaw, StringComparison.OrdinalIgnoreCase)) return;
        _recordTrack = anyCar;
        _recordCar = thisCar;
    }

    /// <summary>
    /// When nothing happens in the race, Fred and Ed fill the air the way a TV booth does: a piece of the track's history, who
    /// holds the lap record here and in which car, or a bit of banter between the two of them (the owner, 18 October: "Fred &
    /// Ed should talk about the track history, who has the record in which car and banter with each other while nothing
    /// happens during the race"). Lowest priority: any real moment goes first, and each story is told once a session.
    /// </summary>
    private void WatchQuiet(DateTime now, int playerLaps)
    {
        if (HasField && !HasRaceLeader) return;
        // Without a field (AC, AC EVO) the leader's laps are not known: the player's own count, and the player's finish ends it
        int laps = HasField ? _leaderLaps : playerLaps;
        if (!_raceRunning || _raceOver || _playerFinished || _finalLapSaid) return;
        // The opening lap: no history or banter while the field sorts itself out, but no silence either; the race as it stands
        // (who leads, the closest fight, where the player runs), from twenty seconds after the start
        if (laps < 1)
        {
            if (!HasField || _raceStartAt == DateTime.MinValue || (now - _raceStartAt).TotalSeconds < OpeningLapQuietFrom) return;
            if ((now - _lastFred).TotalSeconds < OpeningLapQuiet || (now - _lastFiller).TotalSeconds < OpeningLapQuiet) return;
            if (_moments.Any(m => m.Priority >= 2 || m.Key == "quiet")) return;
            _lastFiller = now;
            Add("quiet", 1, true, 15, SayRaceUpdate);
            return;
        }
        if ((now - _lastFred).TotalSeconds < QuietFor || (now - _lastFiller).TotalSeconds < FillerGap) return;
        if (_moments.Any(m => m.Priority >= 2 || m.Key == "quiet") || _aiAsk != null) return;
        _lastFiller = now;
        // Every other quiet spell a line of the AI about the race as it stands, when it's on and there is a field to talk about
        while (_aiRequests.TryPeek(out var at) && (now - at).TotalHours >= 1) _aiRequests.Dequeue();
        if (AiColour != null && HasField && _aiRequests.Count < AI_COLOUR_PER_HOUR && _quietSpells++ % 2 == 1 && AskAiColour(now)) return;
        AddRuleFiller();
    }

    /// <summary>A quiet-spell line of the rules: the track's history, the records, the player's last race here, banter.</summary>
    private void AddRuleFiller()
    {
        Add("quiet", 1, true, 15, () =>
        {
            for (int i = 0; i < 4; i++)
            {
                int kind = (_fillerTurn + i) % 4;
                bool said = kind switch { 0 => SayHistory(), 1 => SayRecord(), 2 => SayPlayerHistory(), _ => SayBanter() };
                if (!said) continue;
                _fillerTurn = kind + 1;
                return true;
            }
            // Commentary mode: the booth's stories are told, the race as it stands fills the quiet
            return Continuous && SayRaceUpdate();
        });
    }

    private bool SayHistory()
    {
        for (int i = 0; i < _historyFacts.Count; i++)
        {
            if (!_fillerSaid.Add("history:" + i)) continue;
            return Fred("history_fact", Line("Fred", "history_fact", _historyFacts[i]), Ed(0.7, "history_fact_ed"));
        }
        return false;
    }

    private bool SayRecord()
    {
        if (_recordTrack is not { } rec || rec.LapTime <= 0 || !_fillerSaid.Add("record")) return false;
        object holder = rec.Own && _player.Length > 0 ? Me() : rec.Driver;
        string text = rec.Own ? Line("Fred", "record_track_field", holder, Lap(rec.LapTime), SpokenCar(rec.Car))
                              : Line("Fred", "record_track", holder, Lap(rec.LapTime), SpokenCar(rec.Car));
        EdReply? ed = null;
        if (_recordCar is { } car && car.LapTime > 0 && !string.Equals(car.Car, rec.Car, StringComparison.OrdinalIgnoreCase))
            ed = Ed(1, "record_car_ed", _car.Length > 0 ? _carSpoken : SpokenCar(car.Car), Lap(car.LapTime),
                    car.Own && _player.Length > 0 ? Me() : car.Driver);
        else if (string.Equals(rec.Car, _car, StringComparison.OrdinalIgnoreCase))
            ed = Ed(0.8, "record_same_ed");
        return Fred(rec.Own ? "record_track_field" : "record_track", text, ed);
    }

    /// <summary>
    /// How the player did here last time, as a booth would bring it up: "Last time out here, X finished P4". Once a session,
    /// only with a name for the player and a noted result (in the class, when that race had classes).
    /// </summary>
    private bool SayPlayerHistory()
    {
        if (_lastRaceHere is not { FinishRank: int rank } last || rank <= 0 || _player.Length == 0 || !_fillerSaid.Add("player-history"))
            return false;
        // A place in a class is said with the class: "P2" alone would sound like the whole field
        string trigger = rank == 1 ? "mem_last_race_win" : last.ClassName != null ? "mem_last_race_class" : "mem_last_race";
        string text = trigger == "mem_last_race_class" ? Line("Fred", trigger, Me(), rank, last.ClassName!.Replace('_', ' '))
                                                       : Line("Fred", trigger, Me(), rank);
        if (text.Length == 0) return false;
        string edTrigger = rank == 1 ? "mem_last_race_win_ed" : rank <= 3 ? "mem_last_race_podium_ed" : "mem_last_race_ed";
        return Fred(trigger, text, Ed(0.8, edTrigger, Me()));
    }

    private bool SayBanter()
    {
        string leader = Field.FirstOrDefault()?.Name ?? "";
        foreach (var trigger in Banter.OrderBy(_ => _random.Next()))
        {
            if (_fillerSaid.Contains(trigger)) continue;
            // The pairs about the leader need one, and "nobody within striking distance" the gaps of a field
            if (leader.Length == 0 && trigger is "banter_rhythm" or "banter_lapping") continue;
            if (!HasField && trigger == "banter_mirrors") continue;
            var text = Line("Fred", trigger, new Who(leader), _trackShort);
            if (text.Length == 0) continue;
            _fillerSaid.Add(trigger);
            return Fred(trigger, text, Ed(1, trigger + "_ed", new Who(leader), _trackShort));
        }
        return false;
    }

    // ═══════════════════════════════════════════════════════════════
    // The AI's line in a quiet spell (Ai/CalmMoments, layer 2)
    // ═══════════════════════════════════════════════════════════════

    /// <summary>
    /// Fred's or Ed's line for a quiet spell, worded by the AI from the race as it stands: the persona and the facts in, the line
    /// out (null when it failed or the number guard left nothing). Set by the app when the driver switches the AI lines on, null
    /// when off. Every other quiet spell, so the history, the records and the banter still play.
    /// </summary>
    public Func<string, CalmMoments.RaceFacts, CancellationToken, Task<string?>>? AiColour { get; set; }

    /// <summary>What the AI line did: asked, answered after, spoken, dropped and why (sync.log, the sim).</summary>
    public event Action<string>? AiLog;

    private sealed record AiAsk(string Persona, int LeaderLap, DateTime At, Task<string?> Answer);
    private AiAsk? _aiAsk;
    private CancellationTokenSource _aiSession = new();
    private int _quietSpells;
    private readonly Queue<DateTime> _aiRequests = new();
    /// <summary>A rolling budget: long races keep their narration, without unlimited AI calls.</summary>
    private const int AI_COLOUR_PER_HOUR = 8;
    /// <summary>The answer must come within this, or the quiet spell gets a line of the rules.</summary>
    private const double AI_COLOUR_WAIT = 12;

    /// <summary>Asked when the quiet spell is due: a quiet spell can wait the second or two the AI takes, a stale line can't.</summary>
    private bool AskAiColour(DateTime now)
    {
        if (RaceFactsNow() is not { } facts) return false;
        const string persona = "Fred";
        _aiRequests.Enqueue(now);
        Task<string?> answer;
        try { answer = AiColour!(persona, facts, _aiSession.Token); }
        catch (Exception ex) { answer = Task.FromException<string?>(ex); }
        _aiAsk = new AiAsk(persona, facts.LeaderLap, now, answer);
        AiLog?.Invoke($"{persona}, leader lap {facts.LeaderLap}: asked");
        // A finished answer (a fake in the sims) is used at once, as it would be live a moment later
        WatchAiColour(now);
        return true;
    }

    /// <summary>Every frame in a race: the AI's answer, once there, becomes the quiet spell's line.</summary>
    private void WatchAiColour(DateTime now)
    {
        if (_aiAsk is not { } ask) return;
        double after = (now - ask.At).TotalSeconds;
        if (after >= AI_COLOUR_WAIT)
        {
            _aiAsk = null;
            AiLog?.Invoke($"{ask.Persona}, leader lap {ask.LeaderLap}: answer expired after {after:0.0} s, a line of the rules instead");
            AddRuleFiller();
            return;
        }
        if (!ask.Answer.IsCompleted)
        {
            return;
        }
        _aiAsk = null;
        if (ask.Answer.IsFaulted)
            AiLog?.Invoke($"{ask.Persona}, leader lap {ask.LeaderLap}: the AI failed: {ask.Answer.Exception?.GetBaseException().Message}");
        string? text = ask.Answer.IsCompletedSuccessfully ? ask.Answer.Result?.Trim() : null;
        if (string.IsNullOrEmpty(text))
        {
            AiLog?.Invoke($"{ask.Persona}, leader lap {ask.LeaderLap}: nothing to say after {after:0.0} s, a line of the rules instead");
            AddRuleFiller();
            return;
        }
        // Something happened while the AI thought: the line is about the race as it was
        if (!_raceRunning || _raceOver || _finalLapSaid || (now - _lastFred).TotalSeconds < QuietFor || _moments.Any(m => m.Priority >= 2))
        {
            AiLog?.Invoke($"{ask.Persona}, leader lap {ask.LeaderLap}: dropped after {after:0.0} s, the race moved on");
            return;
        }
        AiLog?.Invoke($"{ask.Persona}, leader lap {ask.LeaderLap}: answered after {after:0.0} s");
        Add("quiet", 1, true, 15, () => SayAiColour(ask.Persona, text, ask.At));
    }

    private bool SayAiColour(string persona, string text, DateTime askedAt)
    {
        // Delivery can wait behind speech after the answer arrives. Recheck the facts' age and the race, not just the
        // state at receipt: an actual event in between makes this a story about the wrong moment.
        if ((Now - askedAt).TotalSeconds >= AI_COLOUR_WAIT || !_raceRunning || _raceOver || _finalLapSaid
            || (Now - _lastFred).TotalSeconds < QuietFor || _moments.Any(m => m.Priority >= 2)) return false;
        if (!Fred("ai_colour", text, null)) return false;
        AiLog?.Invoke("Fred: spoken: " + text);
        return true;
    }

    /// <summary>
    /// The race as it stands, for the AI: the first five and the two cars either side of the player, with the gap to the car
    /// ahead (only when it's a real gap: not a lapped car), pit stops and classes. Names as Fred says them: the player by the
    /// chosen name, the others by their surname unless two share it.
    /// </summary>
    private CalmMoments.RaceFacts? RaceFactsNow()
    {
        var field = Field;
        if (field.Count < 2 || !HasRaceLeader) return null;
        var picked = new SortedSet<int>(Enumerable.Range(0, Math.Min(5, field.Count)));
        // Every class deserves coverage, even when its leaders are well outside the overall top five.
        foreach (var cls in field.Select(d => d.Class).Distinct().Take(4))
            foreach (int i in Enumerable.Range(0, field.Count).Where(i => field[i].Class == cls).Take(2)) picked.Add(i);
        int me = -1;
        for (int i = 0; i < field.Count; i++) if (field[i].IsPlayer) me = i;
        if (me >= 0)
            for (int i = Math.Max(0, me - 2); i <= Math.Min(field.Count - 1, me + 2); i++) picked.Add(i);
        for (int offset = 0; offset < 2 && picked.Count < 18; offset++)
            picked.Add((_narrativeTurn * 7 + offset + field.Count / 2) % field.Count);
        var cars = picked.Select(i =>
        {
            var d = field[i];
            float? gap = i > 0 ? _tracker!.GapBetween(field[i - 1].Name, d.Name) : null;
            return new CalmMoments.RaceCar(d.Position, Multiclass ? d.ClassPosition : 0, BoothName(d.Name),
                Multiclass && d.Class.Length > 0 ? d.Class.Replace('_', ' ') : null,
                gap is float g && g >= 0 && g < 60 ? MathF.Round(g, 1) : null, d.InPit, d.PitStops, d.IsPlayer)
            {
                CompletedLaps = d.LapsCompleted,
                RecentPaceSeconds = d.Pace is float pace && float.IsFinite(pace) && pace > 0 ? MathF.Round(pace, 2) : null,
            };
        }).ToList();
        string player = me >= 0 ? BoothName(field[me].Name) : PlayerSpokenName.Trim() is { Length: > 0 } chosen ? chosen : _player;
        return new CalmMoments.RaceFacts(_trackShort, Math.Max(1, _leaderLaps + 1), _lapsInEvent > 1 ? _lapsInEvent : 0,
            field.Count, player, cars)
        {
            Replay = ReplayViewing,
            ElapsedSeconds = _raceElapsed,
            RemainingSeconds = _raceRemaining,
            RainDensity = _raceRain,
            TrackTemperature = _raceTrackTemperature,
            RecentEvents = _raceEvents.ToArray(),
            RecentCommentary = _recentLines.ToArray(),
            Background = _historyFacts.Take(4).ToArray(),
            Angle = NarrativeAngles[_narrativeTurn++ % NarrativeAngles.Length],
        };
    }

    private string BoothName(string full)
    {
        full = full.Trim();
        if (_player.Length > 0 && string.Equals(full, _player.Trim(), StringComparison.OrdinalIgnoreCase))
            return PlayerSpokenName.Trim() is { Length: > 0 } chosen ? chosen : full;
        var surname = Surname(full);
        return Field.Any(d => d.Name.Trim() != full && Surname(d.Name) == surname) ? full : surname;
    }

    // ═══════════════════════════════════════════════════════════════
    // Vlaggen
    // ═══════════════════════════════════════════════════════════════

    private void WatchFlags(TelemetryData t, DateTime now)
    {
        var flag = t.HighestFlag;
        if (flag == _lastFlag) return;
        if ((now - _lastFlagSaid).TotalSeconds < 30) return;
        var previous = _lastFlag;
        _lastFlag = flag;

        switch (flag)
        {
            case FlagColour.Yellow:
            case FlagColour.DoubleYellow:
            {
                bool dbl = flag == FlagColour.DoubleYellow;
                string trigger = dbl ? "flag_double_yellow" : "flag_yellow";
                _lastFlagSaid = now;
                // Even wachten: de vlag komt vaak voor de tracker het incident ziet.
                // Met een naam erbij dekt de vlag ook het incident zelf.
                Add("flag", dbl ? 7 : 6, false, 8, () =>
                {
                    var recent = _lastIncident is { } inc && (Now - inc.At).TotalSeconds < 15 ? inc : ((string Name, int Position, DateTime At)?)null;
                    // The yellow for the player's own spin or off: Fred has just called that (or the flag line now says it instead)
                    if (recent is { } mine && mine.Name == _player && _player.Length > 0)
                    {
                        if (_moments.RemoveAll(m => m.Key == "player-off") == 0) return false;
                    }
                    var text = recent is { } r
                        ? Line("Fred", trigger + "_named", new Who(r.Name), r.Position)
                        : Line("Fred", trigger);
                    if (!Fred(trigger, text, Ed(dbl ? 0.6 : 0.4, trigger + "_ed"))) return false;
                    if (recent is { } said) _moments.RemoveAll(m => m.Key == "incident:" + said.Name);
                    _cautionSaid = true;
                    return true;
                }, delaySeconds: 2.5);
                break;
            }
            case FlagColour.Red:
                _lastFlagSaid = now;
                Add("flag", 9, false, 15, () =>
                {
                    if (!Fred("flag_red", Line("Fred", "flag_red"), Ed(0.8, "flag_red_ed"))) return false;
                    _cautionSaid = true;
                    return true;
                });
                break;
            // In a race only: in practice and qualifying it is a faster car on a lap, not "the leaders coming through to lap
            // them" (AC EVO showed it at the pit exit in qualifying). Max says the flag to the driver either way.
            case FlagColour.Blue when IsRace && !(ReplayViewing && t.ViewingOtherCar) && Cooldown("flag_blue", 180):
                _lastFlagSaid = now;
                Add("flag", 2, true, 8, () => Fred("flag_blue", Line("Fred", "flag_blue", Me()), null));
                break;
            // Groen alleen als Fred de gele (of rode) vlag ook noemde: anders is "weer racen" uit het niets.
            case FlagColour.Green when previous is FlagColour.Yellow or FlagColour.DoubleYellow or FlagColour.Red && _cautionSaid:
                _lastFlagSaid = now;
                _cautionSaid = false;
                Add("flag", 3, false, 8, () => Fred("flag_green", Line("Fred", "flag_green"), null));
                break;
        }
    }

    // ═══════════════════════════════════════════════════════════════
    // Spreken
    // ═══════════════════════════════════════════════════════════════

    private EdReply? Ed(double chance, string trigger, params object[] args) =>
        _random.NextDouble() < chance ? new EdReply(trigger, args) : null;

    /// <summary>
    /// Fred zegt het, met de analyse erachter als die er is (<paramref name="reply"/>, wat Ed antwoordde): in één uitspraak,
    /// dus niemand praat ertussen en er wordt niet op een gat gewacht.
    /// </summary>
    private bool Fred(string trigger, string text, EdReply? reply)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (reply != null && Line("Fred", reply.Trigger, reply.Args) is { Length: > 0 } more)
            text = text.TrimEnd() + " " + more;
        if (!_air.Say(text, "Fred", trigger)) return false;

        Remember(text);
        _lastFred = Now;
        _saidAt[trigger] = Now;
        return true;
    }

    /// <summary>Is het lang genoeg geleden dat Fred dit zei?</summary>
    private bool Cooldown(string trigger, double seconds) =>
        !_saidAt.TryGetValue(trigger, out var at) || (Now - at).TotalSeconds >= seconds;

    private void Remember(string text)
    {
        _recentLines.Enqueue(text);
        while (_recentLines.Count > 12) _recentLines.Dequeue();
    }

    /// <summary>Per tekst de laatst gebruikte varianten, zodat Ed niet drie keer dezelfde zin met andere namen zegt.</summary>
    private readonly Dictionary<string, Queue<string>> _recentTemplates = new();

    /// <summary>Een tekst voor deze gebeurtenis, ingevuld. Niet dezelfde variant als de vorige keren.</summary>
    private string Line(string persona, string trigger, params object[] args)
    {
        var values = args.Select(Resolve).ToArray();
        string key = persona + ":" + trigger;
        if (!_recentTemplates.TryGetValue(key, out var recent)) _recentTemplates[key] = recent = new Queue<string>();

        string text = "", chosen = "";
        for (int attempt = 0; attempt < 6; attempt++)
        {
            var template = _lines.GetRandomResponse(persona, trigger);
            if (string.IsNullOrEmpty(template)) return "";
            chosen = template;
            text = Fill(template, values);
            // A variant written for a car without a name ("A spin for the car in P{1}!") is not for a driver whose name is
            // known: Fred said it of the player a minute after naming him (LMU, 11 November 2026).
            bool nameless = attempt < 5 && args.Length > 0 && args[0] is Who { Name.Length: > 0 } && !template.Contains("{0}");
            if (nameless) continue;
            if (text.Length == 0 || !recent.Contains(template) && !_recentLines.Contains(text)) break;
        }
        recent.Enqueue(chosen);
        while (recent.Count > 2) recent.Dequeue();
        return text;
    }

    private object Resolve(object value) => value switch
    {
        Who w => Name(w.Name),
        Pos { Class.Length: > 0 } p => L.Get("speech.class_pos", p.Value, p.Class),
        Pos p => p.Value,
        Seconds { Value: >= 0.95f and < 1.05f } => L.Get("speech.a_second"),
        Seconds or LapTimeValue => CornerCoachPhrases.Value(value),
        _ => value,
    };

    private static string Fill(string template, object[] values)
    {
        try
        {
            var text = string.Format(L.Culture, template, values);
            return L.Agree(CornerCoachPhrases.CapitalizeSentences(Regex.Replace(text, @"\s{2,}", " ").Trim()));
        }
        catch (FormatException)
        {
            System.Diagnostics.Debug.WriteLine($"[Commentary] tekst past niet op {values.Length} waarden: \"{template}\"");
            return "";
        }
    }

    /// <summary>
    /// Twee teksten achter elkaar. Dan is het geen losse opgenomen zin meer:
    /// de ingesproken opname (als die er is) past er niet bij.
    /// </summary>
    private string Join(params string[] parts) => Join((IEnumerable<string>)parts);

    private string Join(IEnumerable<string> parts)
    {
        var list = parts.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        if (list.Count > 1) _lines.ForgetLastChoice();
        return string.Join(" ", list);
    }

    private Who Me() => new(_player);

    /// <summary>"Fred, how's the race?" (talk-back): the leader and the driver's place, in Fred's words; "" without a place.</summary>
    public string StatusLine(string leader, int position)
    {
        if (position == 1) return Line("Fred", "talk_race_status_lead", Me());
        if (position <= 0) return "";
        // The leader not in the game's list (it may hold fewer cars than the race): the driver's place alone
        if (leader.Length == 0) return Line("Fred", "talk_race_status_place", Me(), $"P{position}");
        return Line("Fred", "talk_race_status", new Who(leader), Me(), $"P{position}");
    }

    /// <summary>"Fred, who has the fastest lap?" (talk-back): the driver and the time, the player in the third person.</summary>
    public string FastestLine(string fullName, float time, bool player) =>
        time <= 0 ? Line("Fred", "talk_fastest_lap_none")
                  : Line("Fred", "talk_fastest_lap", player ? Me() : new Who(fullName), Lap(time));

    private static Seconds Secs(float s) => new(s);
    private static LapTimeValue Lap(float s) => new(s);

    /// <summary>A stored car (a record) as it is said: the display name when it is the car on track.</summary>
    private string SpokenCar(string car) =>
        string.Equals(car, _car, StringComparison.OrdinalIgnoreCase) ? _carSpoken : SpokenNames.Car(car);

    /// <summary>
    /// Een naam zoals een commentator hem zegt: andere coureurs met de achternaam, de speler de eerste keer voluit - behalve als
    /// twee coureurs dezelfde achternaam hebben. De stemmen maken een puinhoop van buitenlandse voornamen (Sasithorn Phasuk,
    /// Miron Goncharova) en een luisteraar heeft ze niet nodig; de tweede echte race noemde iedereen de eerste keer voluit.
    /// </summary>
    private string Name(string full)
    {
        if (string.IsNullOrWhiteSpace(full))
            return _car.Length > 0 ? L.Get("speech.the_car_named", _carSpoken) : L.Get("speech.the_car");
        full = full.Trim();
        // A name the player chose for himself that is not his own name (a nickname) is said as he chose it. His own name is
        // said like any driver's: in full the first time, by the surname after ("André de Jong" in every line set him apart
        // from a field of surnames, 11 November 2026).
        if (_player.Length > 0 && string.Equals(full, _player.Trim(), StringComparison.OrdinalIgnoreCase)
            && PlayerSpokenName.Trim() is { Length: > 0 } chosen && !string.Equals(chosen, full, StringComparison.OrdinalIgnoreCase))
            return chosen;
        var now = Now;
        bool known = _mentioned.TryGetValue(full, out var at) && (now - at).TotalSeconds < FULL_NAME_AGAIN;
        _mentioned[full] = now;
        if (!known && full == _player) return full;

        var surname = Surname(full);
        bool clash = Field.Any(d => d.Name.Trim() != full && Surname(d.Name) == surname);
        return clash ? full : surname;
    }

    /// <summary>"André de Jong" wordt "de Jong", "Max Verstappen" wordt "Verstappen".</summary>
    public static string Surname(string full) => DriverNames.Surname(full);

    /// <summary>"... at Turn 5!" als de bocht bekend is, in de eerste zin: daar staat wat er gebeurde.</summary>
    private string AtCorner(string text, float lapDistance)
    {
        var corner = CornerName?.Invoke(lapDistance) ?? "";
        if (string.IsNullOrEmpty(corner) || text.Length == 0) return text;
        int end = text.IndexOfAny(new[] { '!', '.', '?' });
        var at = " " + L.Get("speech.at_corner", corner);
        return end < 0 ? text + at : text[..end] + at + text[end..];
    }

    /// <summary>
    /// De baannaam om uit te spreken. AMS2 geeft soms interne namen
    /// ("ImolaAMS2", "Imola_GP_2018"); de vertaalde naam is dan beter.
    /// </summary>
    private static (string Full, string Short) TrackLabel(TelemetryData t)
    {
        string track = Clean(!string.IsNullOrWhiteSpace(t.TranslatedTrackName) ? t.TranslatedTrackName : t.TrackName);
        string layout = Clean(!string.IsNullOrWhiteSpace(t.TranslatedTrackVariation) ? t.TranslatedTrackVariation : t.TrackVariation);
        if (track.Length == 0) return (L.Get("speech.the_circuit"), L.Get("speech.the_circuit"));
        if (layout.StartsWith(track, StringComparison.OrdinalIgnoreCase)) layout = layout[track.Length..].Trim();
        return layout.Length == 0 ? (track, track) : (L.Get("speech.track_layout", track, layout), track);
    }

    private static string Clean(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        s = s.Replace('_', ' ');
        s = Regex.Replace(s, @"\s*AMS2\s*$", "", RegexOptions.IgnoreCase);
        return Regex.Replace(s, @"\s{2,}", " ").Trim();
    }
}
