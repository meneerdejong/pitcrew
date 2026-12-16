namespace PitCrewSharp.Core.Coaching;

/// <summary>
/// Afstellingen van de coach. De standaardwaarden komen uit het testen met
/// opnames; de tijden rond het aftellen hangen af van de geluidskaart en de
/// coureur en kunnen in de app bijgesteld worden.
/// </summary>
public sealed class CornerCoachOptions
{
    /// <summary>Van "speel af" tot geluid in de koptelefoon.</summary>
    public float AudioLatency { get; set; } = 0.15f;
    /// <summary>
    /// The player's own correction on the count-down (seconds, positive is earlier): a Bluetooth headset adds 0.1 to 0.3 s
    /// to every word, and some drivers want the word a touch before or after where the default puts it. It moves the
    /// instruction, the counts and the action word together, so the rhythm between them stays the same.
    /// </summary>
    public float CueShift { get; set; }
    public const float CueShiftMost = 0.3f;
    /// <summary>Reactietijd op één los woord (bij aftellen weet je wanneer het komt).</summary>
    public float ReactionLead { get; set; } = 0.25f;
    /// <summary>Tussen de tellen naar het rempunt.</summary>
    public float BrakeCountSpacing { get; set; } = 1.0f;
    /// <summary>Tussen de tellen naar insturen en gas: korter, want daar is minder tijd.</summary>
    public float QuickCountSpacing { get; set; } = 0.65f;
    /// <summary>Twee woorden niet dichter op elkaar dan dit.</summary>
    public float MinCueGap { get; set; } = 0.6f;
    /// <summary>Minder tijd verlies in een bocht dan dit is geen werk waard.</summary>
    public float MinFocusLoss { get; set; } = 0.08f;
    /// <summary>Zo vaak proberen voor we een bocht laten rusten.</summary>
    public int MaxAttempts { get; set; } = 5;
    /// <summary>Een bocht die af is of rust, komt zoveel ronden niet terug.</summary>
    public int CooldownLaps { get; set; } = 8;
    /// <summary>Meer verlies dan dit in één bocht is een incident, geen techniek.</summary>
    public float IncidentLoss { get; set; } = 1.5f;
    /// <summary>Aftellen aan of uit (in de techniekmodus).</summary>
    public bool CountdownEnabled { get; set; } = true;
    /// <summary>
    /// Short explanations (the player's choice, 10 November 2026): when Jack starts on a corner he names it, the one thing
    /// to change and (the first time) how the count-down goes, and leaves out the background: the rung of the skill ladder,
    /// what the difference is worth, what the tyres say about it, the corner's place on the lap, the track guide's note and
    /// what the fastest lap does there. The overview of a new track is left out too. His lines took 11 seconds on average in
    /// the owner's replayed practices, with the explanation of a new corner at 20 to 25: more than any straight is long.
    /// </summary>
    public bool Brief { get; set; }
}

/// <summary>
/// Jack als bochtcoach.
///
/// Hoe het werkt:
///  1. Alle bochten worden elke ronde gemeten (<see cref="CornerMeasure"/>), en
///     per bocht onthouden we de snelste doorkomst ooit in deze auto - uit deze
///     sessie of uit eerdere (die laadt de app uit de lokale database).
///  2. Na een paar ronden weten we per bocht hoeveel tijd je laat liggen: de
///     mediaan van je laatste drie doorkomsten tegen je beste. Jack pakt de
///     bocht waar het meeste ligt en zegt wat er anders gaat (<see cref="CornerDiagnosis"/>).
///  3. Voor die bocht zegt hij de rempedaaldruk, telt hij af naar het rempunt,
///     roept hij het insturen en het gas. Dat zijn de punten uit je beste
///     doorkomst: waar je zelf al eens de snelste was.
///  4. Direct na de bocht hoor je hoe het ging: wat raak was en wat niet.
///  5. Twee keer achter elkaar binnen bereik van je beste: de bocht is af. Jack
///     zegt wat je nu goed doet, en gaat door naar de volgende bocht met het
///     meeste verlies. Lukt het na vijf pogingen niet, dan laat hij de bocht
///     even rusten en komt er later op terug.
///
/// In de race doet hij hetzelfde bochtwerk, kort verteld en zonder rondje langs
/// de baan, naast de race zelf (<see cref="RaceTactics"/>).
///
/// Wat hij zegt komt nooit door elkaar met het aftellen: berichten wachten tot
/// er ruimte is voor het volgende aftellen begint.
/// </summary>
public sealed partial class CornerCoach
{
    private readonly ICornerCoachOutput _out;
    public CornerCoachOptions Options { get; }

    private SessionTrace? _trace;
    private TrackCornerMap? _map;
    private CoachMode _mode = CoachMode.Off;

    /// <summary>
    /// Corner work: the count-down, the feedback, the next corner. In a race too since 16 December 2026 (the owner, after an
    /// AMS2 race in which Jack hardly said a word: "Jack should coach as much as possible on the sliders highest setting");
    /// before, only in practice, qualifying and time trial. Who wants less in a race has the slider (<see cref="LeaveOut"/>).
    /// </summary>
    public bool Teaching => !_raceOver && _mode is (CoachMode.Technique or CoachMode.Race);

    /// <summary>The player has taken the flag: the corner work is done (<see cref="FinishRace"/>).</summary>
    private bool _raceOver;

    /// <summary>
    /// The race is over for the player: no count-down, no remarks and no lines left over from the race any more, and
    /// Jack's word about it: <paramref name="result"/> (the place, what became of it), then what was worked out in the race
    /// and where the next gain is.
    /// </summary>
    public void FinishRace(CoachMessage result)
    {
        if (_raceOver || _mode != CoachMode.Race) return;
        _raceOver = true;
        _focus = null;
        _plan = null;
        SetCueWindow(false);
        _pending.Clear();
        _pendingSince.Clear();
        if (_map is { Provisional: false } map)
        {
            var won = _fixedTurns.OrderByDescending(f => f.Gained).FirstOrDefault();
            if (won.Turn != null) result.Add("cc_wrap_fixed", new TurnRef(won.Turn, map, Short: true), new Seconds(Math.Max(0.05f, won.Gained)));
            // Not the corner just praised, also not another part of the same chicane: they carry the same name
            var next = GroupedRanking().FirstOrDefault(x => x.Loss >= Options.MinFocusLoss && x.Turn.Number != won.Turn?.Number
                                                           && (string.IsNullOrEmpty(x.Turn.Name) || x.Turn.Name != won.Turn?.Name));
            if (next.Turn != null) result.Add("rc_finish_next", new TurnRef(next.Turn, map, Short: true));
        }
        _out.Log($"race over: {string.Join(" ", result.Phrases.Select(p => p.Key))}");
        _speechBusyUntil = _clock + _out.Estimate(result) + 0.4f;
        _out.Say(result);
    }

    /// <summary>The player has taken the flag in this race.</summary>
    public bool RaceOver => _raceOver;

    /// <summary>Explanations without the background: the player's choice, and always in a race, where there is no time for it.</summary>
    private bool Short => Options.Brief || _mode == CoachMode.Race;

    /// <summary>
    /// Asked for each thing Jack could do (a count-down with its feedback, a remark, a race tip): true leaves it out. The
    /// player's "how often" slider (CoachingEngine); null or 100% leaves out nothing. Answers to the driver, the corner he
    /// starts on and the end of the session are always said.
    /// </summary>
    public Func<bool>? LeaveOut { get; set; }
    private float _trackLength;

    // Metingen per bocht: alle geldige doorkomsten in deze sessie, de snelste
    // ooit (kandidaten) en daaruit de beste die we vertrouwen.
    private readonly Dictionary<int, List<CornerRun>> _sessionRuns = new();
    private readonly Dictionary<int, List<CornerRun>> _candidates = new();
    private readonly Dictionary<int, CornerRun> _best = new();
    private readonly HashSet<int> _historyTurns = new();
    private int _focusIntros;

    // The skill ladder (SkillLadder, Docs/research/driving-coaching.md): the rung Jack is coaching now, the clean lap times
    // for the control score, and the corner from last time (spaced review: that one is checked first).
    private SkillRung? _rung;
    /// <summary>The rungs Jack has introduced this session: each one only once, also when the ladder comes back to it.</summary>
    private readonly HashSet<SkillRung> _rungsIntroduced = new();
    private readonly List<float> _cleanLaps = new();
    private bool _preferredUsed;

    /// <summary>
    /// The corner Jack worked on last time at this track with this car: chosen first when it still has something on the
    /// current rung. Set after <see cref="StartSession"/>; null for none.
    /// </summary>
    public int? PreferredTurn { get; set; }

    /// <summary>A new corner to work on: (turn, the point, the rung). The app saves it for the next session.</summary>
    public event Action<int, FindingKind, SkillRung>? FocusChosen;

    /// <summary>
    /// What a new focus rests on (9 December 2026, the evidence beside Jack's advice): the corner, the time at stake, the
    /// reference (the driver's own best pass, from this session or an earlier one, or the fastest driver's), and how many
    /// passes of this session there were to go on.
    /// </summary>
    public event Action<FocusEvidence>? FocusEvidenceReady;

    /// <summary>
    /// Every pass measured live, after Jack decided whether it counts (valid, no traffic that cost time, no incident): the
    /// proef of the week follows its corner with this (CoachingEngine.Experiment). Passes measured again for a new map do not
    /// come here.
    /// </summary>
    public event Action<CornerRun, bool>? RunMeasured;

    /// <summary>
    /// While true no new corner is started, and the one being worked on has no countdown and no feedback: the player has been
    /// asked for calm laps. In the Kansai practice replay (17 Oct) "give me three calm laps", "let's work on Hairpin now" and
    /// "S Curves Exit caught you out twice" came within 47 seconds; on 21 October, in the same replay, "brake a bit earlier"
    /// for the calm laps was followed by "25 metres early on the brakes, wait for my call".
    /// </summary>
    public Func<bool>? HoldNewWork { get; set; }

    // Welke bocht we als volgende meten.
    private int _measureTurn = -1;
    private int _measureLap;

    private int _lastLapIndex = int.MinValue;
    private int _completedLaps;
    private readonly List<int> _mapCandidateLaps = new();

    private Focus? _focus;
    private readonly Dictionary<int, int> _cooldownUntil = new();
    private int _allGoodSaidLap = -100;
    /// <summary>The lap of the last line that named a gear (count-down or feedback), for <see cref="GearLineLaps"/>.</summary>
    private int _gearLineLap = -100;
    /// <summary>The last pass counted, of any corner (CornerCoach.Talk: "what about the gear?" after a corner not worked on).</summary>
    private CornerRun? _lastRun;
    /// <summary>The corner of the last feedback after a pass, and when (trace time): what "what about the gear?" is about.</summary>
    private (TrackTurn Turn, float At)? _lastJudged;
    private bool _learningSaid;

    private CuePlan? _plan;
    private bool _cueWindow;
    /// <summary>In welke ronde het aftellen voor de focusbocht echt klonk.</summary>
    private int _countdownLap = int.MinValue;

    private readonly List<CoachMessage> _pending = new();
    private readonly Dictionary<int, float> _pendingSince = new();
    private float _speechBusyUntil;

    private bool _yellow;
    private bool _wasInPit;
    /// <summary>De ronde waarin je uit de pits kwam: die telt niet mee.</summary>
    private int _outLap = int.MinValue;
    /// <summary>Tot en met deze ronde is alles gemeten en beoordeeld.</summary>
    private int _evaluatedLap = int.MinValue;

    /// <summary>Een doorkomst met een incident (spin, van de baan) - in de race wil Jack daar iets over zeggen.</summary>
    public event Action<CornerRun>? Incident;

    /// <summary>
    /// In deze ronde ging het mis (van de baan, een spin): de rondetijd zegt niets over hoe constant je rijdt. In elke
    /// modus; de app laat die ronde buiten "te veel verschil tussen je ronden" (Spa, 1 oktober: na 250 meter gras bij de
    /// Bus Stop zei Jack "Too much variation. Over a second between your laps"). Met de ronde van het spoor waarin het
    /// gebeurde (zie <see cref="SessionTrace.LapIndex"/>).
    /// </summary>
    public event Action<int>? LapSpoiled;

    // Wat er onderweg gebeurde: van de baan, vier wielen over de lijn, het einde van de sessie.
    private readonly HashSet<int> _spoiledLaps = new();
    private int _offSaidLap = int.MinValue;
    private readonly Dictionary<int, List<int>> _wideLaps = new();
    private readonly Dictionary<int, int> _wideSaidLap = new();
    private int _invalidSaidLap = int.MinValue;
    /// <summary>When Jack last said a pass did not count because of traffic or a yellow (the clock).</summary>
    private readonly List<float> _badLuckSaidAt = new();
    /// <summary>Traffic or a yellow in the focus corner is named twice in this long at most; after that the pass is left out
    /// quietly. On a busy server it was every lap: "Traffic in Corkscrew, so that one doesn't count" five times in twelve
    /// minutes (Laguna Seca practice, 21 October).</summary>
    private const float BadLuckWindow = 300f;
    private const int BadLuckPerWindow = 2;

    // De klok van de sessie (training, kwalificatie): seconden over, NaN als het spel er geen geeft.
    private float _timeLeft = float.NaN;
    private bool _clockSeen;
    private bool _lastLapSaid;
    private bool _sessionOver;
    /// <summary>Wat er deze sessie opgelost is, voor de afsluiting.</summary>
    private readonly List<(TrackTurn Turn, float Gained)> _fixedTurns = new();

    public CornerCoach(ICornerCoachOutput output, CornerCoachOptions? options = null)
    {
        _out = output;
        Options = options ?? new CornerCoachOptions();
    }

    public TrackCornerMap? Map => _map;
    public CoachMode Mode => _mode;

    /// <summary>
    /// A qualifying session (set with the session): the same corner work as in practice, without the practice talk. The owner, 28
    /// October 2026: Jack "does not seem to know what the driver is doing, practice, qualify or race"; in qualifying at Imola he
    /// opened with the skill ladder ("consistency first: brake at the same point every lap"), "last time we worked on this
    /// one", and "a car near you in turn 2, that one does not count, again next lap". In qualifying the corner and what it is
    /// worth are enough, a pass spoiled by traffic is just gone, and the memory line is the time to beat.
    /// </summary>
    public bool Qualifying { get; set; }
    public SessionTrace? Trace => _trace;
    public TrackTurn? FocusTurn => _focus?.Turn;
    public bool CueWindowActive => _cueWindow;
    public int CompletedLaps => _completedLaps;

    public IReadOnlyList<CornerRun> SessionRuns(int turn) =>
        _sessionRuns.TryGetValue(turn, out var list) ? list : Array.Empty<CornerRun>();

    public CornerRun? BestRun(int turn) => _best.GetValueOrDefault(turn);

    /// <summary>
    /// Nieuwe sessie. Een bewaarde kaart kan meekomen; anders bouwt de coach er
    /// zelf een na de eerste schone ronde.
    ///
    /// Een voorlopige kaart van de sessie ervoor op dezelfde baan (<paramref name="trackKey"/>, dezelfde lengte) gaat mee,
    /// met de schone ronden die hij al telde: een raceweekend van korte sessies (AC EVO, 22 oktober: training, kwalificatie
    /// en warm-up van elk twee of drie vliegende ronden) haalde de drie schone ronden anders nooit, en Jack kwam het hele
    /// weekend niet aan zijn bochten toe.
    /// </summary>
    public void StartSession(float trackLength, TrackCornerMap? map, CoachMode mode, string? trackKey = null)
    {
        var carried = map == null && _map is { Provisional: true } && trackKey != null && trackKey == _trackKey
                      && MathF.Abs(_map.TrackLength - trackLength) < 5f
            ? (Map: _map, CleanLaps: _carriedCleanLaps + _mapCandidateLaps.Count, LapTime: _provisionalLapTime)
            : default;
        _trackKey = trackKey;
        ResetMemory();
        ResetTalk();
        ResetLimit();
        _trackLength = trackLength;
        _trace = trackLength >= 500 ? new SessionTrace(trackLength) : null;
        UseMap(map != null && MathF.Abs(map.TrackLength - trackLength) < 5f ? map : null);
        _mode = mode;
        _sessionRuns.Clear();
        _conditionRuns.Clear();
        _wet = false;
        _candidates.Clear();
        _best.Clear();
        _historyTurns.Clear();
        _focusIntros = 0;
        _measureTurn = -1;
        _lastLapIndex = int.MinValue;
        _completedLaps = 0;
        _mapCandidateLaps.Clear();
        _mapPendingLap = null;
        _mapFromInvalidLap = false;
        _focus = null;
        _cooldownUntil.Clear();
        _allGoodSaidLap = -100;
        _gearLineLap = -100;
        _lastRun = null;
        _lastJudged = null;
        _learningSaid = false;
        _plan = null;
        SetCueWindow(false);
        _pending.Clear();
        _pendingSince.Clear();
        _speechBusyUntil = 0;
        _lastPersonalBest = null;
        _pendingPersonalBest = null;
        _lapRuns.Clear();
        _incidentRuns.Clear();
        _incidentAt.Clear();
        _incidents.Clear();
        _incidentSaidLap.Clear();
        _wasInPit = false;
        _outLap = int.MinValue;
        _evaluatedLap = int.MinValue;
        _countdownLap = int.MinValue;
        _spoiledLaps.Clear();
        _offSaidLap = int.MinValue;
        _wideLaps.Clear();
        _wideSaidLap.Clear();
        _invalidSaidLap = int.MinValue;
        _badLuckSaidAt.Clear();
        _bestBefore.Clear();
        _timeLeft = float.NaN;
        _clockSeen = false;
        _lastLapSaid = false;
        _sessionOver = false;
        _recentLaps.Clear();
        _lapEstimate = 0;
        _fixedTurns.Clear();
        _rung = null;
        _rungsIntroduced.Clear();
        _cleanLaps.Clear();
        _preferredUsed = false;
        _keyTurnSaid = false;
        _rivalName = null;
        _rivalIsGroup = false;
        _rivalLap = null;
        _rivalFor = null;
        _rival.Clear();
        _carLap = null;
        ResetCombined();
        ResetVerdicts();
        ResetBrakeTalk();
        ResetCornerTalk();
        _raceOver = false;
        _carriedCleanLaps = 0;
        if (carried.Map != null)
        {
            UseMap(carried.Map);
            _carriedCleanLaps = carried.CleanLaps;
            _provisionalLapTime = carried.LapTime;
            _out.Log($"voorlopige kaart uit de vorige sessie: {carried.Map.Turns.Count} bochten, {carried.CleanLaps} schone ronden");
        }
    }

    /// <summary>The track of the session (name and layout from the caller), to know a provisional map may carry over.</summary>
    private string? _trackKey;
    /// <summary>Clean laps for the provisional map from earlier sessions on this track.</summary>
    private int _carriedCleanLaps;

    /// <summary>
    /// De klok van de sessie, elk meetmoment: hoeveel seconden er nog over zijn (0 of minder: de tijd is om). Alleen als
    /// het spel ooit een positieve tijd gaf telt het: een sessie zonder klok geeft 0 of -1.
    ///
    /// Jack wist niet wanneer een training afliep: zes seconden voor het eind begon hij aan een nieuwe bocht (Spa,
    /// 1 oktober). Nu: in de laatste ronden geen nieuw huiswerk, bij de laatste ronde zegt hij dat, en als de vlag valt
    /// vat hij de sessie samen.
    /// </summary>
    public void SetSessionClock(float secondsLeft)
    {
        if (secondsLeft > 0) _clockSeen = true;
        _timeLeft = _clockSeen ? secondsLeft : float.NaN;
    }

    /// <summary>Hoeveel ronden er nog in de klok passen (ruim), of null zonder klok of rondetijd.</summary>
    private float? LapsLeft => float.IsNaN(_timeLeft) || _lapEstimate <= 0 ? null : _timeLeft / _lapEstimate;

    /// <summary>
    /// Doorkomsten uit eerdere sessies met deze auto: die zetten de lat.
    /// </summary>
    public void AddHistory(IEnumerable<CornerRun> runs)
    {
        foreach (var r in runs)
        {
            // A run in traffic may have had a tow: not the mark to measure against.
            if (!r.Valid || r.InTraffic) continue;
            _historyTurns.Add(r.TurnNumber);
            AddCandidate(r);
        }
        _out.Log($"history: {_historyTurns.Count} bochten met eerdere doorkomsten");
    }

    public bool HasHistory => _historyTurns.Count > 0;

    /// <summary>
    /// The conditions changed (rain started or stopped): a dry pass is no yardstick in the wet. The best runs of the other
    /// conditions are put aside, this session's runs in the new conditions come back (a shower of four minutes at Spa,
    /// 18 October, made Jack forget the whole session twice), and the history for the new conditions is added after this.
    /// </summary>
    public void SwitchConditions(bool wet)
    {
        if (wet == _wet) return;
        _wet = wet;
        _candidates.Clear();
        _best.Clear();
        _historyTurns.Clear();
        ForgetHistoryLaps();
        int back = 0;
        if (_conditionRuns.TryGetValue(wet, out var runs))
            foreach (var run in runs) { AddCandidate(run); back++; }
        _out.Log($"andere omstandigheden ({(wet ? "nat" : "droog")}): {back} doorkomsten van deze sessie in deze omstandigheden terug");
    }

    /// <summary>Kept for the old callers: switch to the other conditions.</summary>
    public void ResetBests() => SwitchConditions(!_wet);

    private bool _wet;
    /// <summary>This session's runs that could be a best, per condition (wet or not).</summary>
    private readonly Dictionary<bool, List<CornerRun>> _conditionRuns = new();

    private const int MaxCandidates = 8;

    /// <summary>
    /// Een snelle doorkomst erbij, en opnieuw bepalen welke beste we vertrouwen.
    ///
    /// De allersnelste doorkomst is niet altijd een goed voorbeeld: een
    /// afgesneden chicane, een meetfout of een keer geluk. Daarom geldt een
    /// beste pas als je hem (bijna) nog eens gereden hebt: binnen een paar
    /// honderdsten van een andere doorkomst. Anders nemen we de volgende.
    /// </summary>
    private void AddCandidate(CornerRun run)
    {
        if (!_candidates.TryGetValue(run.TurnNumber, out var list))
            _candidates[run.TurnNumber] = list = new List<CornerRun>();
        int at = list.FindIndex(c => c.TechTime > run.TechTime);
        if (at < 0) list.Add(run); else list.Insert(at, run);
        if (list.Count > MaxCandidates) list.RemoveAt(list.Count - 1);
        var best = _best[run.TurnNumber] = ConfirmedBest(list);
        best.Pressure = QuickPressures(list, best);
    }

    /// <summary>
    /// The brake pressures of the passes about as quick as the best (within 0.15 s or 2.5%, a little wider than "driven
    /// again" in ConfirmedBest), when there are at least two of them that braked. On Barcelona's turn 1 (22 November) the
    /// five quickest passes, 6.96 to 7.15 s, used 82, 86, 60, 69 and 90 percent.
    /// </summary>
    internal static PressureBand? QuickPressures(IReadOnlyList<CornerRun> sorted, CornerRun best)
    {
        if (!best.Braked) return null;
        float tol = Math.Max(0.15f, best.TechTime * 0.025f);
        var quick = sorted.Where(r => r.Braked && MathF.Abs(r.TechTime - best.TechTime) <= tol).Select(r => r.PeakBrake).ToList();
        return quick.Count >= 2 ? new PressureBand(quick.Min(), quick.Max()) : null;
    }

    private static CornerRun ConfirmedBest(List<CornerRun> sorted)
    {
        if (sorted.Count < 2) return sorted[0];
        for (int i = 0; i + 1 < sorted.Count && i < 4; i++)
        {
            float tol = Math.Max(0.12f, sorted[i].TechTime * 0.02f);
            if (sorted[i + 1].TechTime - sorted[i].TechTime <= tol) return sorted[i];
        }
        return sorted[1];
    }

    private bool IsCandidateWithTrace(CornerRun run) =>
        _candidates.TryGetValue(run.TurnNumber, out var list) && list.IndexOf(run) is >= 0 and < 4;

    public void SetMode(CoachMode mode)
    {
        if (mode == _mode) return;
        _mode = mode;
        _plan = null;
        SetCueWindow(false);
        _focus = null;
        _pending.RemoveAll(m => m.Topic.StartsWith("tech"));
    }

    /// <summary>Een bericht van buitenaf (racetactiek) via dezelfde planning.</summary>
    public void Enqueue(CoachMessage message)
    {
        // The corner work is left out whole, at its count-down (RunCues) or before its feedback (AddRun), never half of it
        if (message.Topic is not ("tech-focus" or "tech-feedback" or "tech-learning" or "session-end" or "map" or "race-final")
            && LeaveOut?.Invoke() == true)
        {
            _out.Log($"left out (how often): {message.Topic}");
            return;
        }
        if (message.Topic.Length > 0) _pending.RemoveAll(m => m.Topic == message.Topic);
        _pending.Add(message);
        _pendingSince[message.Id] = _clock;
    }

    /// <summary>Elk meetmoment (20 Hz live).</summary>
    /// <param name="clock">
    /// Echte tijd in seconden, voor het plannen van spraak (die duurt echte
    /// seconden, ook als het spel stilstaat, zoals op de grid). Zonder: de
    /// speltijd - zo loopt een opgenomen sessie in de simulatie.
    /// </param>
    public void Update(in CoachSample sample, bool yellowFlag = false, float? clock = null)
    {
        if (_trace == null || _mode == CoachMode.Off) return;
        _yellow = yellowFlag;
        // De gele vlag gaat mee in het spoor: een doorkomst onder geel telt niet.
        var s = yellowFlag && !sample.Yellow ? sample with { Yellow = true } : sample;

        _trace.Add(s);
        _clock = clock ?? _trace.LatestTime;

        if (!float.IsNaN(_trace.LatestU))
        {
            if (s.InPit && !_wasInPit) OnPitEntry();
            if (!s.InPit && _wasInPit) _outLap = _trace.LapIndex;
            _wasInPit = s.InPit;

            if (_trace.LapIndex != _lastLapIndex)
            {
                if (_lastLapIndex != int.MinValue && _trace.LapIndex == _lastLapIndex + 1)
                    OnLapCrossed(_lastLapIndex);
                _lastLapIndex = _trace.LapIndex;
            }

            // The lap just finished goes to the map once the trace is a few metres past the line: at the crossing itself
            // the 2 m grid often lacks the lap's last point (the first sample after the line under 2 m in), and the lap was
            // "not whole" (RaceRoom Imola, 28 October: no map in 20 minutes of practice, so no corner coaching).
            if (_mapPendingLap is int pending && _trace.LatestU >= (pending + 1) * _trackLength + 2 * SessionTrace.Step)
            {
                _mapPendingLap = null;
                if (_map == null || _map.Provisional) TryBuildMap(pending);
            }

            if (_map != null)
            {
                _lastSpeed = s.Speed;
                TalkCorners();   // before the measuring: a pass that becomes the best is judged against the best before it
                MeasureCompletedTurns();

                if (Teaching && Options.CountdownEnabled)
                    RunCues(s);
                else if (_cueWindow)
                    SetCueWindow(false);
            }
        }

        FlushSpeech(s);
    }

    private float _clock;

    /// <summary>
    /// Het spel geeft even geen rijdende telemetrie (menu, pauze, terug naar de
    /// pits): een lopend aftellen stoppen, anders blijven de andere coaches stil.
    /// </summary>
    public void Pause()
    {
        _plan = null;
        SetCueWindow(false);

        // De tijd was om en het spel gaat naar het menu: AMS2 beëindigt een training op de lijn na de vlag en springt
        // meteen naar het menu, er komt geen meetmoment over de lijn meer. Dan nu de afsluiting.
        if (_mode == CoachMode.Technique && _clockSeen && _timeLeft <= 0 && !_sessionOver && _map != null)
            EndOfSession();
    }

    /// <summary>
    /// De bewaarde kaart en de doorkomsten uit eerdere sessies, als die binnen
    /// zijn (de app laadt ze op de achtergrond terwijl je al rijdt). Een kaart
    /// die de coach zelf voorlopig gebouwd had, maakt plaats.
    /// </summary>
    public void SetMapAndHistory(TrackCornerMap? map, IReadOnlyList<CornerRun> history)
    {
        if (map != null && MathF.Abs(map.TrackLength - _trackLength) < 5f && (_map == null || _map.Provisional))
        {
            UseMap(map);
            if (_trace != null) RemeasureSession();
            _out.Log($"kaart geladen: {map.Turns.Count} bochten");
        }
        if (_map != null && history.Count > 0) AddHistory(history);
        BriefMemory();
        BriefCommunity();
    }

    // ═══════════════════════════════════════════════════════════════
    // Ronde voorbij de lijn
    // ═══════════════════════════════════════════════════════════════

    private void OnLapCrossed(int finishedLap)
    {
        _completedLaps++;

        if (_map == null || _map.Provisional)
            _mapPendingLap = finishedLap;

        // The lap on the ten-metre grid, for the best corners together (CornerCoach.Combined): before the trace lets go of it
        NoteGridLaps(finishedLap);

        // Oude stukken spoor weg; wat bewaard moet worden zit in de runs.
        _trace!.TrimBefore((finishedLap - 3) * _trackLength);

        // The memory line, without the corners if the map is not there by now
        if (_mode == CoachMode.Technique && !SessionClockAtLineDone) BriefMemory(atLapLine: true);
        if (_mode == CoachMode.Technique) BriefCommunity();

        if (_map == null || !Teaching) return;

        if (SessionClockAtLine()) return;

        // The round of the track and what the car can do are for a practice; in a race straight to the corners
        bool overview = _mode == CoachMode.Technique && BriefTrack();
        BriefLimit();
        if (!overview) BriefVerdicts();   // where the game takes the lap here: not in the same breath as the overview
        if (_focus == null)
            ChooseFocus(announce: true);
    }

    /// <summary>The session is over or on its last lap: no memory line any more.</summary>
    private bool SessionClockAtLineDone => _sessionOver || _lastLapSaid;

    /// <summary>Genoeg tijd om aan een nieuwe bocht te beginnen (die vraagt een paar pogingen)?</summary>
    private bool TimeForNewWork => !_sessionOver && !_lastLapSaid && !(LapsLeft is float left && left < 2.2f)
                                   && HoldNewWork?.Invoke() != true;

    /// <summary>
    /// Bij de lijn: hoe staat de klok? True als er geen nieuw werk meer bij komt (laatste ronden, of voorbij).
    /// </summary>
    private bool SessionClockAtLine()
    {
        if (_sessionOver) return true;
        if (float.IsNaN(_timeLeft)) return false;

        if (_timeLeft <= 0)
        {
            // Spellen die na de vlag doorrijden (een uitloopronde): de ronde met de vlag is klaar.
            EndOfSession();
            return true;
        }
        if (LapsLeft is float left && left < 1f && !_lastLapSaid)
        {
            // De klok loopt in deze ronde af: dit is de laatste. Geen nieuw huiswerk meer, wel nog het aftellen
            // voor de bocht waar we aan werken.
            _lastLapSaid = true;
            _pending.RemoveAll(m => m.Topic is "tech-focus" or "tech-learning");
            Enqueue(new CoachMessage { Priority = 7, Topic = "session-end" }.Add("cc_last_lap"));
            _out.Log($"laatste ronde: {_timeLeft:F0} s over, ronde {_lapEstimate:F1} s");
        }
        return !TimeForNewWork;
    }

    /// <summary>
    /// De sessie is voorbij: wat is er opgelost, en waar begint de volgende keer. Meteen uitgesproken, niet via de
    /// wachtrij: na de vlag komt er in AMS2 geen meetmoment meer dat hem zou kunnen versturen.
    /// </summary>
    private void EndOfSession()
    {
        if (_sessionOver) return;
        _sessionOver = true;
        _focus = null;
        _plan = null;
        SetCueWindow(false);
        _pending.RemoveAll(m => m.Topic.StartsWith("tech") || m.Topic == "session-end");

        var msg = new CoachMessage { Priority = 8, Topic = "session-end", MaxDelay = 60 };
        msg.Add("cc_wrap_intro");
        AddMemoryWrap(msg);
        AddCombinedWrap(msg);
        // Control first, lap time underneath (research §10.3): how the same the brake points were, and the minimum speed
        // still on the table.
        var control = Control();
        if (control is { Corners: >= 3 } c && !float.IsNaN(c.BrakePointSpread))
            msg.Add(c.MinSpeedDelta >= 1f ? "cc_wrap_control" : "cc_wrap_control_clean",
                new Meters(c.BrakePointSpread), new Kph(c.MinSpeedDelta));
        if (control != null)
            _out.Log($"control: rempunt-spreiding {control.BrakePointSpread:F1} m over {control.Corners} bochten, " +
                     $"ronden {control.LapSpread:F2} s, minimumsnelheid -{control.MinSpeedDelta:F1} km/h");
        foreach (var (turn, gained) in _fixedTurns.OrderByDescending(f => f.Gained).Take(2))
            msg.Add("cc_wrap_fixed", new TurnRef(turn, _map!, Short: true), new Seconds(Math.Max(0.05f, gained)));
        AddLimitWrap(msg);
        var next = _map != null && !_map.Provisional
            ? GroupedRanking().FirstOrDefault(x => x.Loss >= Options.MinFocusLoss)
            : default;
        if (next.Turn != null) msg.Add("cc_wrap_next", new TurnRef(next.Turn, _map!));
        else msg.Add("cc_wrap_plain");
        _out.Log($"sessie voorbij: {_fixedTurns.Count} bochten opgelost, volgende keer {(next.Turn != null ? "T" + next.Turn.Number : "-")}");
        _speechBusyUntil = _clock + _out.Estimate(msg) + 0.4f;
        _out.Say(msg);
    }

    // Recente rondetijden, om te weten hoeveel ronden er nog in de klok passen.
    private readonly List<float> _recentLaps = new();
    private float _lapEstimate;

    /// <summary>
    /// Zonder bewaarde kaart bouwt de coach er zelf een: eerst voorlopig uit de
    /// eerste schone ronde, en elke snellere schone ronde vervangt hem (ook als
    /// er dan een bocht bij komt of af gaat - de eerste ronde is vaak rommelig).
    /// Na drie schone ronden ligt hij vast: dan pas noemt Jack het aantal
    /// bochten, en wordt hij bewaard.
    /// </summary>
    private void TryBuildMap(int lap)
    {
        float u0 = lap * _trackLength;
        if (!_trace!.TryGetWindow(u0, u0 + _trackLength, out var w))
        {
            _out.Log($"ronde {lap} niet voor de kaart: niet heel in het spoor");
            return;
        }
        int n = (int)MathF.Floor(_trackLength / SessionTrace.Step);
        // A lap invalid for track limits still shows where the corners are: RaceRoom calls most practice laps invalid (Imola,
        // 28 October: 3 valid laps of 11, the map came in the ninth lap). Such a lap makes the map only until a valid one can.
        bool invalid = false;
        if (TrackCornerMap.WhyNotClean(w, n) is { } why)
        {
            if (TrackCornerMap.WhyNotClean(w, n, allowInvalid: true) is { } worse)
            {
                _out.Log($"ronde {lap} niet voor de kaart: {worse}");
                return;
            }
            invalid = true;
            _out.Log($"ronde {lap} voor de kaart, al is hij ongeldig ({why})");
        }

        _mapCandidateLaps.Add(lap);
        float lapTime = w.Time[^1] - w.Time[0];

        if (_map == null || (_mapFromInvalidLap && !invalid)
            || (invalid == _mapFromInvalidLap && lapTime < _provisionalLapTime - 0.1f))
        {
            var map = TrackCornerMap.Build(w, _trackLength);
            if (map == null) return;
            map.Provisional = true;
            bool first = _map == null;
            UseMap(map);
            _provisionalLapTime = lapTime;
            _mapFromInvalidLap = invalid;
            _out.Log($"kaart {(first ? "gebouwd" : "herbouwd")} uit ronde {lap} ({lapTime:F2}s): {map.Turns.Count} bochten (voorlopig)");
            if (first) _measureTurn = -1;
            else RemeasureSession();
        }

        if (_carriedCleanLaps + _mapCandidateLaps.Count >= 3 && _map.Provisional)
        {
            _map.Provisional = false;
            _out.MapReady(_map);
            if (_mode == CoachMode.Technique)
                // Voor de eerste bocht die hij noemt: zo weet je hoe hij telt.
                Enqueue(new CoachMessage { Priority = 4, Topic = "map" }.Add("cc_map_built", SpokenTurnCount(_map)));
            BriefCommunity();
        }
    }

    private float _provisionalLapTime;
    /// <summary>The lap waiting to be tried for the map, until the trace is past its end.</summary>
    private int? _mapPendingLap;
    /// <summary>The provisional map is from a lap the game called invalid: the first valid lap replaces it.</summary>
    private bool _mapFromInvalidLap;

    /// <summary>Na een nieuwe kaart kloppen de oude metingen niet meer: opnieuw meten.</summary>
    private void RemeasureSession()
    {
        _sessionRuns.Clear();
        foreach (var list in _candidates.Values) list.RemoveAll(r => r.Source == "session");
        foreach (var turn in _candidates.Keys.ToList())
        {
            if (_candidates[turn].Count == 0) { _candidates.Remove(turn); _best.Remove(turn); }
            else _best[turn] = ConfirmedBest(_candidates[turn]);
        }
        _lapRuns.Clear();
        _incidentRuns.Clear();
        _focus = null;
        _plan = null;
        int last = _trace!.LapIndex;
        for (int lap = last - 3; lap <= last; lap++)
            foreach (var turn in _map!.Turns)
                if (CornerMeasure.Measure(_trace, _map, turn, lap) is { } run)
                    AddRun(run, feedback: false);
        _measureTurn = -1;
    }

    // ═══════════════════════════════════════════════════════════════
    // Meten
    // ═══════════════════════════════════════════════════════════════

    private void MeasureCompletedTurns()
    {
        var map = _map!;
        float u = _trace!.LatestU;

        if (_measureTurn < 0 || _measureTurn >= map.Turns.Count)
            SyncMeasurePointer(u);

        // Hooguit een paar per keer; normaal is het er nul of één.
        for (int guard = 0; guard < 4; guard++)
        {
            var turn = map.Turns[_measureTurn];
            var p = CornerMeasure.Place(map, turn, _measureLap);
            float ready = Math.Max(p.SegEnd, p.End + 40f) + 4f;
            if (u < ready) break;

            if (u - ready < _trackLength)
            {
                var run = CornerMeasure.Measure(_trace, map, turn, _measureLap);
                if (run != null) AddRun(run, feedback: true);
            }

            _measureTurn++;
            if (_measureTurn >= map.Turns.Count)
            {
                _measureTurn = 0;
                _measureLap++;
                EvaluateLap(_measureLap - 1);
            }
        }
    }

    /// <summary>
    /// Alle bochten van een ronde zijn gemeten. Was het een langzame ronde
    /// (afkoelen, verkeer, uitloop), dan tellen de doorkomsten niet mee voor
    /// "waar laat je tijd liggen" - anders kiest de coach een bocht op grond
    /// van een ronde waarin je niet eens probeerde.
    /// </summary>
    private void EvaluateLap(int lap)
    {
        if (lap <= _evaluatedLap) return;
        _evaluatedLap = lap;

        var runs = _sessionRuns.Values.SelectMany(l => l).Where(r => r.Lap == lap).ToList();
        if (runs.Count > 0 && _map != null && runs.Count * 2 >= _map.Turns.Count)
        {
            float mine = runs.Sum(r => r.SegmentTime);
            float best = runs.Sum(r => _best.TryGetValue(r.TurnNumber, out var b) ? b.SegmentTime : r.SegmentTime);
            if (best > 0 && mine / best > 1.04f)
            {
                foreach (var list in _sessionRuns.Values) list.RemoveAll(r => r.Lap == lap);
                _out.Log($"ronde {lap}: {mine / best * 100 - 100:F1}% langzamer dan de beste bochten, telt niet mee");
            }
        }

        if (_pendingPersonalBest is { } pb && pb.Lap <= lap)
        {
            _pendingPersonalBest = null;
            ExplainPersonalBest(pb.Lap, pb.Time);
        }
    }

    /// <summary>De pits in: de ronde ernaartoe telt niet mee.</summary>
    private void OnPitEntry()
    {
        int lap = _trace!.LapIndex;
        foreach (var list in _sessionRuns.Values) list.RemoveAll(r => r.Lap >= lap);
        _plan = null;
        SetCueWindow(false);
    }

    /// <summary>Zoek de eerste bocht waarvan het vak nog voor ons ligt.</summary>
    private void SyncMeasurePointer(float u) => (_measureTurn, _measureLap) = NextTurnFrom(u);

    private (int Turn, int Lap) NextTurnFrom(float u)
    {
        var map = _map!;
        int lap = (int)MathF.Floor(u / _trackLength);
        for (int l = lap - 1; l <= lap + 1; l++)
        {
            for (int t = 0; t < map.Turns.Count; t++)
            {
                var p = CornerMeasure.Place(map, map.Turns[t], l);
                if (p.ApproachStart >= u - 1f) return (t, l);
            }
        }
        return (0, lap + 1);
    }

    // Per ronde de runs, voor de "persoonlijk record"-uitleg.
    private readonly Dictionary<int, Dictionary<int, CornerRun>> _lapRuns = new();
    /// <summary>The runs that were an incident (lap, turn), so the corner after one knows its lost time came from there.</summary>
    private readonly HashSet<(int Lap, int Turn)> _incidentRuns = new();

    /// <summary>Where the player's own offs and spins began (the trace's distance), from the engine (<see cref="NoteIncident"/>).</summary>
    private readonly List<float> _incidentAt = new();

    /// <summary>
    /// An off or a spin of the player began here (the engine's own check, which also counts two wheels on the grass): the
    /// corner after it does not carry the time it cost. At Daytona a two-wheel off at the exit of turn 4, 56 m before West
    /// Horseshoe, made West Horseshoe "caught you out three times" right after "wheels in the grass at Turn 4".
    /// </summary>
    public void NoteIncident()
    {
        if (_trace == null) return;
        _incidentAt.Add(_trace.LatestU);
        if (_incidentAt.Count > 50) _incidentAt.RemoveAt(0);
    }

    /// <summary>The corner before this one, on its own lap, went off or was an incident.</summary>
    private bool AfterTroubleBefore(CornerRun run)
    {
        if (_map?.TurnByNumber(run.TurnNumber) is not { } turn || _map.Turns.Count < 2) return false;
        // An off that began between the corner before and the start of this one
        var place = CornerMeasure.Place(_map, turn, run.Lap);
        if (_incidentAt.Any(u => u >= place.ApproachStart - 150f && u <= place.Start)) return true;
        var prev = _map.Previous(turn);
        int prevLap = _map.IndexOf(turn) == 0 ? run.Lap - 1 : run.Lap;
        if (_incidentRuns.Contains((prevLap, prev.Number))) return true;
        return _lapRuns.TryGetValue(prevLap, out var runs) && runs.TryGetValue(prev.Number, out var before) && before.InvalidReason == "off";
    }

    private void AddRun(CornerRun run, bool feedback)
    {
        if (!_lapRuns.TryGetValue(run.Lap, out var perTurn))
            _lapRuns[run.Lap] = perTurn = new Dictionary<int, CornerRun>();
        perTurn[run.TurnNumber] = run;
        foreach (var old in _lapRuns.Keys.Where(k => k < run.Lap - 40).ToList()) _lapRuns.Remove(old);

        var bestBefore = _best.GetValueOrDefault(run.TurnNumber);
        _bestBefore[(run.Lap, run.TurnNumber)] = bestBefore;
        foreach (var old in _bestBefore.Keys.Where(k => k.Lap < run.Lap - 3).ToList()) _bestBefore.Remove(old);

        bool incident = bestBefore != null && (run.TechTime - bestBefore.TechTime > Options.IncidentLoss
                                               || run.SegmentTime - bestBefore.SegmentTime > Options.IncidentLoss + 0.5f);
        // Time lost here because of the corner before: an off or a big moment at its exit slows the run into this one (the
        // approach is part of this corner's stretch). At Laguna Seca (21 October) an off at the exit of turn 10 made turn 11
        // "caught you out twice now", while the off call said "Turn 10 again" for the same moments.
        if (incident && run.InvalidReason != "off" && AfterTroubleBefore(run))
        {
            incident = false;
            run.Valid = false;
            run.InvalidReason ??= "after_off";
        }
        if (incident) _incidentRuns.Add((run.Lap, run.TurnNumber));
        // Van de baan of een flinke schuiver: die ronde zegt niets meer over hoe constant je rijdt. Alleen live: opnieuw
        // meten na een nieuwe kaart gaat over ronden die al voorbij zijn.
        if (feedback && (run.InvalidReason == "off" || incident)) MarkSpoiled(run.Lap);

        // The driver said a car was in the way here (TalkBack, CornerCoach.Talk): not counted, and not explained either, as
        // Jack answered already
        if (run.Valid && InTrafficSaid(run))
        {
            run.Valid = false;
            run.InvalidReason = "traffic_said";
        }

        // Traffic: it only spoils the run when it cost time. A car nearby whose line and pace you kept counts as your own run.
        if (run.Valid && run.InTraffic && !incident && TrafficCostTime(run, bestBefore) is { } lost)
        {
            run.Valid = false;
            run.InvalidReason = "traffic";
            _out.Log($"T{run.TurnNumber} lap {run.Lap}: traffic, +{lost:F2}s against the best");
        }
        else if (run.Valid && run.InTraffic && !incident)
            _out.Log($"T{run.TurnNumber} lap {run.Lap}: traffic, not in the way, counted");

        if (!run.Valid || run.Lap == _outLap || run.Lap == 0)
        {
            if (feedback) RunMeasured?.Invoke(run, false);
            if (run.InvalidReason is { } why && why != "pit") _out.Log($"T{run.TurnNumber} lap {run.Lap}: {why}, niet meegeteld");
            // Van de baan met tijdverlies: in de race is dat een incident (RaceTactics), in de training zegt Jack het zelf.
            if (incident && run.InvalidReason == "off" && RepeatedIncident(run, bestBefore!)) return;
            if (incident && run.InvalidReason == "off" && _mode == CoachMode.Race)
            {
                if (feedback && IsFocusPart(run.TurnNumber)) CountSpoiledPass();
                Incident?.Invoke(run);
            }
            else if (feedback) ExplainNotCounted(run);
            return;
        }

        // Een incident is geen doorkomst om van te leren.
        if (incident)
        {
            if (feedback) RunMeasured?.Invoke(run, false);
            _out.Log($"T{run.TurnNumber} lap {run.Lap}: incident (+{run.SegmentTime - bestBefore!.SegmentTime:F2}s), niet meegeteld");
            bool said = RepeatedIncident(run, bestBefore);
            if (!said && _mode == CoachMode.Race) Incident?.Invoke(run);
            else if (!said && feedback && _mode == CoachMode.Technique) SayOff(run, "cc_moment");
            return;
        }

        if (!_sessionRuns.TryGetValue(run.TurnNumber, out var list))
            _sessionRuns[run.TurnNumber] = list = new List<CornerRun>();
        list.Add(run);
        _lastRun = run;
        if (feedback) RunMeasured?.Invoke(run, true);
        // A run in traffic counts for the feedback and the consistency. It becomes the mark to measure against too, unless a car
        // was close in front: its tow may have helped. Excluding every run with a car anywhere near left Jack without a single
        // best on a busy server (Spa practice, 18 October: traffic in 30 of 36 corners, no corner work all session).
        if (!run.Towed)
        {
            AddCandidate(run);
            if (!_conditionRuns.TryGetValue(_wet, out var kept)) _conditionRuns[_wet] = kept = new List<CornerRun>();
            kept.Add(run);
        }

        // Van oudere doorkomsten is alleen het spoor van de snelste nog nodig.
        if (list.Count > 4 && !IsCandidateWithTrace(list[^5])) list[^5].Window = null;

        // De bocht waar we aan werken: terugkoppeling als hij helemaal gemeten is (bij een chicane: na het laatste deel).
        if (feedback && _focus != null && Teaching && run.TurnNumber == _focus.Parts[^1].Number
            && (Options.CountdownEnabled ? _countdownLap == run.Lap : LeaveOut?.Invoke() != true) && HoldNewWork?.Invoke() != true)
            FocusFeedback(run.Lap);
    }

    /// <summary>
    /// The time a run in traffic lost against the best run before it, when that is more than a run varies by itself (the same
    /// margin as two runs that confirm a best); null when it lost nothing worth naming, or when there is no best yet to
    /// compare with: then nothing says the car was in the way.
    /// </summary>
    private static float? TrafficCostTime(CornerRun run, CornerRun? best)
    {
        if (best == null) return null;
        float lost = run.TechTime - best.TechTime;
        return lost > Math.Max(TrafficTolerance, best.TechTime * 0.02f) ? lost : null;
    }

    /// <summary>How much slower than the best (s, at least) a run in traffic must be before the traffic counts as in the way.</summary>
    private const float TrafficTolerance = 0.15f;

    /// <summary>De beste doorkomst per bocht zoals die was vóór de doorkomst van die ronde (voor de terugkoppeling).</summary>
    private readonly Dictionary<(int Lap, int Turn), CornerRun?> _bestBefore = new();

    private void MarkSpoiled(int lap)
    {
        if (_spoiledLaps.Add(lap)) LapSpoiled?.Invoke(lap);
    }

    /// <summary>Hoort deze bocht bij waar we aan werken (de bocht zelf, of een deel van de chicane)?</summary>
    private bool IsFocusPart(int turnNumber) => _focus != null && _focus.Parts.Any(p => p.Number == turnNumber);

    /// <summary>
    /// Een doorkomst die niet meetelt, en waarom. Jack zei daar niets over (Spa, 1 oktober): na 250 meter gras bij de
    /// Bus Stop praatte hij door alsof er niets gebeurd was, en verkeer of een gele vlag in de bocht waar we aan werkten
    /// bleef onbenoemd.
    /// </summary>
    private void ExplainNotCounted(CornerRun run)
    {
        if (!Teaching || _map?.TurnByNumber(run.TurnNumber) is not { } turn) return;
        if (run.InvalidReason == "off") { SayOff(run, "cc_off"); return; }
        // The game took the lap here, in a corner where it takes laps from more drivers than this one (CornerCoach.Verdicts):
        // that is worth knowing whichever corner is being worked on
        if (run.InvalidReason == "limits" && SayVerdictSpot(run, turn)) return;

        bool focus = IsFocusPart(run.TurnNumber);
        if (run.InvalidReason == "wide")
        {
            if (focus) SayNotCounted(run, "cc_fb_wide");
            else WideHabit(run, turn);
            return;
        }
        if (!focus) return;
        string? key = run.InvalidReason switch
        {
            "limits" => "cc_fb_track_limits",
            "traffic" => "cc_fb_traffic",
            "yellow" => "cc_fb_yellow",
            _ => null,
        };
        if (key != null) SayNotCounted(run, key);
    }

    /// <summary>De doorkomst van de bocht waar we aan werken telt niet: kort zeggen waarom, één keer per doorkomst.</summary>
    private void SayNotCounted(CornerRun run, string key)
    {
        if (_invalidSaidLap == run.Lap || _focus == null) return;
        if (key is "cc_fb_traffic" or "cc_fb_yellow")
        {
            if (Qualifying) { _invalidSaidLap = run.Lap; return; }
            _badLuckSaidAt.RemoveAll(at => _clock - at > BadLuckWindow);
            if (_badLuckSaidAt.Count >= BadLuckPerWindow) return;
            _badLuckSaidAt.Add(_clock);
        }
        _invalidSaidLap = run.Lap;
        var turnRef = new TurnRef(_focus.Turn, _map!, Short: true);
        Enqueue(new CoachMessage { Priority = 6, Topic = "tech-feedback", About = turnRef }.Add(key, turnRef));
        // Verkeer en geel zijn pech; van de baan of over de lijn is een poging die niet lukte.
        if (key is "cc_fb_wide" or "cc_fb_track_limits") CountSpoiledPass();
    }

    /// <summary>
    /// Een poging in de bocht waar we aan werken die niet meetelt (van de baan, over de lijn). Gaat dat drie keer zo,
    /// dan laat Jack de bocht even rusten: anders bleef hij er eindeloos op hangen zonder ooit iets terug te kunnen zeggen.
    /// </summary>
    private void CountSpoiledPass()
    {
        if (_focus == null) return;
        _focus.Attempts++;
        if (++_focus.Spoiled < 3 && _focus.Attempts < Options.MaxAttempts) return;
        var focus = _focus;
        var moveOn = new CoachMessage { Priority = 6, Topic = "tech-feedback" };
        moveOn.Add("cc_move_on", new TurnRef(focus.Turn, _map!));
        Rest(focus);
        if (TimeForNewWork) ChooseFocus(announce: true, leadIn: moveOn);
        else Enqueue(moveOn);
    }

    /// <summary>Van de baan of een flinke schuiver: één keer per ronde, met de bocht erbij.</summary>
    private void SayOff(CornerRun run, string key)
    {
        if (_offSaidLap == run.Lap || _map?.TurnByNumber(run.TurnNumber) is not { } turn) return;
        _offSaidLap = run.Lap;
        _invalidSaidLap = run.Lap;
        if (IsFocusPart(run.TurnNumber)) CountSpoiledPass();

        // The driver knows he went off; "You went off at Turn 8" tells him nothing (voice notes, 9 Oct 2026: "I don't need to
        // hear that, I just drove off"). What he wants to hear is how the lap was going until then, if it was going well
        // ("I'd have liked to hear that it was going a lot better just before"): the corners of this lap against his best.
        float gained = 0;
        int counted = 0;
        foreach (var list in _sessionRuns.Values)
            foreach (var r in list)
                if (r.Lap == run.Lap && r.Valid && _best.TryGetValue(r.TurnNumber, out var best) && !ReferenceEquals(best, r))
                {
                    gained += best.TechTime - r.TechTime;
                    counted++;
                }
        _out.Log($"T{run.TurnNumber} lap {run.Lap}: off, {counted} corners before it {(gained >= 0 ? "-" : "+")}{MathF.Abs(gained):F2}s against the best");
        if (counted < 2 || gained < 0.1f) return;
        // De bocht waar het gebeurde, niet het eerste deel van de chicane: "Off at Turn 5" voor een uitstapje bij de
        // uitgang van Les Combes (bocht 7) klopte niet.
        Enqueue(new CoachMessage { Priority = 7, Topic = "incident" }
            .Add("cc_off_good_lap", new Seconds(gained), new TurnRef(turn, _map, Short: true)));
    }

    /// <summary>
    /// Vier wielen over de lijn in een bocht waar we niet aan werken: één keer is niets, maar als het de meeste ronden
    /// gebeurt is het een gewoonte (de run-off in het midden van Les Combes, bijna elke ronde). Dan zegt Jack het: in
    /// een race kost dat een straf, en die doorkomsten tellen niet als je beste.
    /// </summary>
    private void WideHabit(CornerRun run, TrackTurn turn)
    {
        var named = FirstPart(turn);
        if (!_wideLaps.TryGetValue(named.Number, out var laps)) _wideLaps[named.Number] = laps = new List<int>();
        if (!laps.Contains(run.Lap)) laps.Add(run.Lap);
        laps.RemoveAll(l => run.Lap - l >= 3);
        if (laps.Count < 2) return;
        if (_wideSaidLap.TryGetValue(named.Number, out var said) && run.Lap - said < 8) return;
        _wideSaidLap[named.Number] = run.Lap;
        Enqueue(new CoachMessage { Priority = 4, Topic = "tech-wide" }.Add("cc_wide_habit", new TurnRef(named, _map!)));
    }

    /// <summary>Het eerste deel van de chicane waar deze bocht bij hoort (of de bocht zelf).</summary>
    private TrackTurn FirstPart(TrackTurn turn)
    {
        if (turn.GroupPart <= 1 || _map == null) return turn;
        return _map.Turns[_map.IndexOf(turn) - (turn.GroupPart - 1)];
    }

    /// <summary>Alle delen van de chicane die bij dit eerste deel begint (of alleen de bocht zelf).</summary>
    private List<TrackTurn> PartsOf(TrackTurn first)
    {
        if (first.GroupSize < 2 || _map == null) return new List<TrackTurn> { first };
        int i = _map.IndexOf(FirstPart(first));
        return _map.Turns.Skip(i).Take(first.GroupSize).ToList();
    }

    // Per bocht de ronden met een incident. Alleen de laatste IncidentWindow ronden tellen: drie
    // momenten verspreid over een race van een uur is geen patroon.
    private readonly Dictionary<int, List<int>> _incidents = new();
    private readonly Dictionary<int, int> _incidentSaidLap = new();
    private const int IncidentWindow = 10;

    /// <summary>
    /// Gaat het in dezelfde bocht voor de tweede keer mis, dan is dat geen
    /// pech meer. Jack noemt de bocht, en uit de telemetrie wat er anders ging
    /// dan in je beste doorkomst: te diep op de rem, te vroeg (te veel) gas,
    /// te vroeg ingestuurd. True als hij daar iets over zegt.
    /// </summary>
    /// <summary>
    /// The three corners before this one that lost big time too (an incident, an off, or slowed by the one before). Two or
    /// more is a slow spell, not this corner: a damaged car limping to the pits, a cool-down lap, a slow zone. In another
    /// player's Sebring race (replayed 23 Oct 2026) a crash was followed by a lap and a half at reduced pace into the pits,
    /// and Jack said "Turn N has caught you out twice now" at nine corners in a row.
    /// </summary>
    private List<(int Lap, int Turn)> TroubleBefore(CornerRun run)
    {
        var found = new List<(int Lap, int Turn)>();
        if (_map?.TurnByNumber(run.TurnNumber) is not { } turn || _map.Turns.Count < 4) return found;
        int lap = run.Lap;
        for (int i = 0; i < 3; i++)
        {
            if (_map.IndexOf(turn) == 0) lap--;
            turn = _map.Previous(turn);
            bool trouble = _incidentRuns.Contains((lap, turn.Number))
                           || _lapRuns.TryGetValue(lap, out var runs) && runs.TryGetValue(turn.Number, out var r) && r.InvalidReason is "off" or "after_off";
            if (trouble) found.Add((lap, turn.Number));
        }
        return found;
    }

    private bool RepeatedIncident(CornerRun run, CornerRun best)
    {
        if (!_incidents.TryGetValue(run.TurnNumber, out var laps)) _incidents[run.TurnNumber] = laps = new List<int>();
        // Slow everywhere, not in this corner: nothing to say about the corner, and the spell does not count towards a
        // "caught you out" later either
        var spell = TroubleBefore(run);
        if (spell.Count >= 2)
        {
            foreach (var (lap, turnNumber) in spell) _incidents.GetValueOrDefault(turnNumber)?.Remove(lap);
            return true;
        }
        laps.Add(run.Lap);
        laps.RemoveAll(l => run.Lap - l >= IncidentWindow);
        int count = laps.Count;
        if (count < 2 || _map?.TurnByNumber(run.TurnNumber) is not { } turn) return false;
        if (_incidentSaidLap.TryGetValue(run.TurnNumber, out var said) && run.Lap - said < 3) return false;
        _incidentSaidLap[run.TurnNumber] = run.Lap;

        var msg = new CoachMessage { Priority = 6, Topic = "incident" };
        msg.Add("cc_repeat_incident", new TurnRef(turn, _map, Short: true), new Times(count));
        var cause = CornerDiagnosis.Diagnose(new[] { run }, best, turn, _map)
            .FirstOrDefault(f => f.Kind is FindingKind.BrakeLate or FindingKind.ApexFast or FindingKind.ThrottleEarly
                                        or FindingKind.TurnInEarly or FindingKind.BrakeTooHard);
        if (cause != null) msg.Add("cc_cause_" + cause.Kind switch
        {
            FindingKind.BrakeLate or FindingKind.ApexFast => "too_deep",
            FindingKind.ThrottleEarly => "throttle",
            FindingKind.TurnInEarly => "turn_in",
            _ => "brake_hard",
        });
        msg.Add("cc_margin");
        Enqueue(msg);
        return true;
    }

    /// <summary>
    /// Tijd die je nu in een bocht laat liggen: mediaan van de laatste drie
    /// doorkomsten tegen de beste. Null als er te weinig is om iets te zeggen.
    /// </summary>
    public float? RecentLoss(int turn, int maxRuns = 3)
    {
        if (!_best.TryGetValue(turn, out var best)) return null;
        if (!_sessionRuns.TryGetValue(turn, out var runs) || runs.Count == 0) return null;
        bool history = _historyTurns.Contains(turn);
        if (runs.Count < 2 && !history) return null;

        var losses = runs.TakeLast(maxRuns).Select(r => r.TechTime - best.TechTime).OrderBy(x => x).ToList();
        return losses.Count % 2 == 1
            ? losses[losses.Count / 2]
            : (losses[losses.Count / 2 - 1] + losses[losses.Count / 2]) / 2f;
    }

    /// <summary>
    /// How much of a corner's recent loss is lost on the straight after the exit (first 250 m, when the straight is at least
    /// 100 m long), median of the last <paramref name="maxRuns"/> passes. Null without a straight or enough passes.
    /// </summary>
    public float? RecentStraightLoss(int turn, int maxRuns = 3)
    {
        if (!_best.TryGetValue(turn, out var best) || best.StraightLength < 100f) return null;
        if (!_sessionRuns.TryGetValue(turn, out var runs) || runs.Count == 0) return null;
        bool history = _historyTurns.Contains(turn);
        if (runs.Count < 2 && !history) return null;

        var losses = runs.TakeLast(maxRuns).Select(r => r.StraightLoss(best)).OrderBy(x => x).ToList();
        return losses.Count % 2 == 1
            ? losses[losses.Count / 2]
            : (losses[losses.Count / 2 - 1] + losses[losses.Count / 2]) / 2f;
    }

    /// <summary>
    /// The control score of the session so far (research §10.3): the median brake-point spread over the braked corners,
    /// the spread of the clean laps (within 107% of the best: a lap with a spin says nothing about consistency), and how
    /// much minimum speed the last passes left against the best pass. Null without a corner map.
    /// </summary>
    public ControlScore? Control()
    {
        if (_map == null) return null;
        var spreads = new List<float>();
        var deltas = new List<float>();
        foreach (var turn in _map.Turns)
        {
            var runs = SessionRuns(turn.Number);
            if (SkillLadder.BrakePointSpread(runs, _map) is float s) spreads.Add(s);
            if (_best.GetValueOrDefault(turn.Number) is { } best && runs.Count >= 2
                && (best.Braked || best.LiftPoint != null || best.ThrottleOn != null))
            {
                var last = runs.TakeLast(3).Select(r => r.MinSpeedKph).OrderBy(v => v).ToList();
                deltas.Add(MathF.Max(0, best.MinSpeedKph - last[last.Count / 2]));
            }
        }
        float lapSpread = SkillLadder.LapSpread(_cleanLaps);
        spreads.Sort();
        return new ControlScore(
            spreads.Count > 0 ? spreads[spreads.Count / 2] : float.NaN,
            lapSpread,
            deltas.Count > 0 ? deltas.Average() : 0f,
            spreads.Count);
    }

    /// <summary>Bochten gesorteerd op verlies, groot eerst.</summary>
    public List<(TrackTurn Turn, float Loss)> LossRanking()
    {
        var list = new List<(TrackTurn, float)>();
        if (_map == null) return list;
        foreach (var turn in _map.Turns)
            if (RecentLoss(turn.Number) is float loss) list.Add((turn, loss));
        return list.OrderByDescending(x => x.Item2).ToList();
    }

    /// <summary>Wat er in een bocht anders gaat dan in je beste doorkomst.</summary>
    public List<CornerFinding> DiagnoseTurn(TrackTurn turn)
    {
        if (!_best.TryGetValue(turn.Number, out var best)) return new();
        var recent = SessionRuns(turn.Number).TakeLast(3).Where(r => r != best).ToList();
        if (recent.Count == 0) return new();
        return CornerDiagnosis.Diagnose(recent, best, turn, _map!);
    }

    // ═══════════════════════════════════════════════════════════════
    // Focus: de bocht waar we aan werken
    // ═══════════════════════════════════════════════════════════════

    private sealed class Focus
    {
        /// <summary>De bocht, of bij een chicane het eerste deel: daar zit het rempunt en daar wordt afgeteld.</summary>
        public required TrackTurn Turn { get; init; }
        /// <summary>Alle delen: de bocht zelf, of de delen van de chicane in volgorde.</summary>
        public required List<TrackTurn> Parts { get; init; }
        public bool IsGroup => Parts.Count > 1;
        public required CornerTargets Targets { get; set; }
        public required float InitialLoss { get; init; }
        public required float BestAtStart { get; init; }
        public required List<CornerRun> ProblemRuns { get; init; }
        public required CoachMessage Instruction { get; set; }
        public int Attempts { get; set; }
        public int Successes { get; set; }
        /// <summary>Het bericht dat deze bocht aankondigt; tot dat uitgesproken is geen aftellen.</summary>
        public int IntroId { get; set; }
        public bool Announced { get; set; }
        /// <summary>Waar de vorige terugkoppeling over ging, om niet elke ronde hetzelfde te zeggen.</summary>
        public string LastFeedbackKey { get; set; } = "";
        /// <summary>How often the count-down named the gear for this corner (<see cref="MaxGearCues"/>).</summary>
        public int GearCues { get; set; }
        /// <summary>The feedback after a pass named the gear for this corner already (once is enough).</summary>
        public bool GearNoted { get; set; }
        /// <summary>Tijd van de vorige poging (alle delen samen).</summary>
        public float? PreviousTime { get; set; }
        /// <summary>Pogingen die niet meetelden (van de baan, over de lijn).</summary>
        public int Spoiled { get; set; }
        /// <summary>The lap of the last pass judged, and the counts from before it (a traffic report takes it back).</summary>
        public int JudgedLap { get; set; } = int.MinValue;
        public int SuccessesBefore { get; set; }
        public float? PreviousTimeBefore { get; set; }
        public string LastFeedbackKeyBefore { get; set; } = "";
        /// <summary>The rung this corner is worked on for, and the finding that put it there.</summary>
        public SkillRung Rung { get; init; } = SkillRung.Line;
        public FindingKind MainKind { get; init; }
        /// <summary>Worked on against the fastest driver's pass, not your own best: your own corners were all close to it.</summary>
        public bool Rival { get; init; }
    }

    /// <summary>
    /// What is wrong in a corner (or chicane), with a brake point that moves from lap to lap in front: on the skill ladder
    /// that comes before anything measured against the best pass.
    /// </summary>
    private List<(TrackTurn Part, CornerFinding Finding)> LadderFindings(TrackTurn first)
    {
        var list = DiagnoseParts(first);
        if (_best.GetValueOrDefault(first.Number) is { Braked: true } best
            && SkillLadder.BrakePointSpread(SessionRuns(first.Number), _map!) is float spread)
        {
            float threshold = SkillLadder.SpreadThreshold(best.EntrySpeed);
            if (spread >= threshold)
                list.Insert(0, (first, new CornerFinding(FindingKind.BrakePointVaries, spread, threshold, spread / threshold)));
        }
        return list;
    }

    /// <summary>
    /// Verlies per bocht, met de delen van een chicane samen als één stuk werk, op naam van het eerste deel.
    ///
    /// Een chicane is één bocht om te rijden: de lijn door het eerste deel bepaalt het tweede, en het gas komt pas na het
    /// laatste. Jack nam het midden van Les Combes als losse bocht ("Turn 6. Just a lift.") en telde af naar een gas los
    /// midden in de chicane, terwijl je daar nog van de rem af kwam (Spa, 1 oktober).
    /// </summary>
    private List<(TrackTurn Turn, float Loss)> GroupedRanking()
    {
        var list = new List<(TrackTurn, float)>();
        if (_map == null) return list;
        foreach (var turn in _map.Turns)
        {
            if (turn.GroupPart > 1) continue;   // telt mee bij het eerste deel
            float sum = 0;
            bool any = false;
            foreach (var part in PartsOf(turn))
                if (RecentLoss(part.Number) is float l) { sum += l; any = true; }
            if (any) list.Add((turn, sum));
        }
        return list.OrderByDescending(x => x.Item2 * WeightOf(x.Item1)).ToList();
    }

    /// <summary>
    /// Wat er anders gaat dan in je beste doorkomst, voor een bocht of een hele chicane. Van de latere delen van een
    /// chicane alleen wat daar echt gebeurt (snelheid, lijn, uitgang, gas): remmen en insturen horen bij het eerste deel.
    /// </summary>
    private List<(TrackTurn Part, CornerFinding Finding)> DiagnoseParts(TrackTurn first)
    {
        var result = new List<(TrackTurn, CornerFinding)>();
        var parts = PartsOf(first);
        foreach (var f in DiagnoseTurn(parts[0])) result.Add((parts[0], f));
        for (int i = 1; i < parts.Count; i++)
            foreach (var f in DiagnoseTurn(parts[i]))
                if (f.Kind is FindingKind.ApexSlow or FindingKind.LineApexWide or FindingKind.ExitSlow
                    || (f.Kind == FindingKind.ThrottleLate && i == parts.Count - 1))
                    result.Add((parts[i], f));
        return result.OrderByDescending(x => x.Item2.Score).ToList();
    }

    /// <summary>
    /// What the tyres say about the fault named first: a slower apex with grip to spare is commitment, with the same grip a
    /// tighter line; braking that ends before the turn shows as the car coasting; a slow exit as grip left unused. Owner, 26 Oct:
    /// the driver has to know whether it is the line, the brake point or the technique. Null when the tyres add nothing.
    /// </summary>
    public static CornerFinding? GripWhy(CornerFinding main, IEnumerable<CornerFinding> all) =>
        all.FirstOrDefault(f => CornerDiagnosis.GripPartners(f.Kind).Contains(main.Kind));

    /// <summary>Een bevinding in een later deel van de chicane, met dat deel erbij genoemd.</summary>
    private CoachPhrase PartPhrase(TrackTurn part, CornerFinding f)
    {
        var at = new TurnRef(part, _map!, Short: true);
        return f.Kind switch
        {
            FindingKind.ApexSlow => new CoachPhrase("cc_diag_part_slow", at, new Kph(f.Value)),
            FindingKind.LineApexWide => new CoachPhrase("cc_diag_part_wide", at, new Meters(f.Value)),
            FindingKind.ExitSlow => new CoachPhrase("cc_diag_part_exit_slow", at, new Kph(f.Value)),
            _ => new CoachPhrase("cc_diag_part_power_late", at, new Meters(f.Value)),
        };
    }

    /// <param name="wanted">The corner the driver asked for (TalkBack, CornerCoach.Talk): no ranking, whatever it loses.</param>
    private void ChooseFocus(bool announce, CoachMessage? leadIn = null, TrackTurn? wanted = null)
    {
        var map = _map!;
        int lap = _trace!.LapIndex;

        // Op een voorlopige kaart kan de nummering nog veranderen: nog geen bocht noemen.
        // Vlak voor het eind van de sessie geen nieuw huiswerk meer.
        var ranking = map.Provisional || !TimeForNewWork
            ? new List<(TrackTurn Turn, float Loss)>()
            : GroupedRanking()
                .Where(x => !_cooldownUntil.TryGetValue(x.Turn.Number, out var until) || lap >= until)
                .ToList();
        if (!TimeForNewWork)
        {
            if (leadIn != null) Enqueue(leadIn);
            return;
        }

        // The corner the driver asked for, as soon as it has a clean pass to measure against; until then nothing else starts
        if (wanted == null && _wantedTurn is int w && !map.Provisional)
        {
            if (map.TurnByNumber(w) is { } wt && _best.ContainsKey(wt.Number)) { wanted = wt; _wantedTurn = null; }
            else if (lap - _wantedSinceLap <= WantedWaitLaps) { if (leadIn != null) Enqueue(leadIn); return; }
            else _wantedTurn = null;
        }
        if (wanted != null && !map.Provisional && _best.ContainsKey(wanted.Number))
        {
            var wantedFindings = LadderFindings(wanted);
            float wantedLoss = PartsOf(wanted).Sum(p => RecentLoss(p.Number) ?? 0f);
            SkillRung? wantedRung = wantedFindings.Count > 0 ? wantedFindings.Min(f => SkillLadder.RungOf(f.Finding.Kind)) : null;
            StartFocus(wanted, Math.Max(0f, wantedLoss), wantedFindings, wantedRung, review: false, announce, leadIn, chosenByDriver: true);
            return;
        }

        if (ranking.Count == 0)
        {
            if (!_learningSaid && _completedLaps >= 1 && announce)
            {
                _learningSaid = true;
                Enqueue(new CoachMessage { Priority = 1, Topic = "tech-learning" }.Add("cc_learning"));
            }
            if (leadIn != null) Enqueue(leadIn);
            return;
        }

        // The skill ladder (Docs/research/driving-coaching.md §10): of the corners where time goes, the lowest rung that does
        // not hold yet. A brake point that moves from lap to lap before minimum speed, minimum speed before the line, the
        // line before trail braking, and moving the brake point last ("late braking should be the last skill you work on").
        // Loss without a cause to point at (traffic, a gust) is no lesson.
        var candidates = ranking
            .Take(6)
            .Where(x => x.Loss >= Options.MinFocusLoss && _best.ContainsKey(x.Turn.Number))
            .Select(x => (x.Turn, x.Loss, Findings: LadderFindings(x.Turn)))
            .Where(c => c.Findings.Count > 0)
            .ToList();
        SkillRung? rung = candidates.Count > 0
            ? candidates.SelectMany(c => c.Findings).Min(f => SkillLadder.RungOf(f.Finding.Kind))
            : null;
        bool OnRung((TrackTurn Turn, float Loss, List<(TrackTurn Part, CornerFinding Finding)> Findings) c) =>
            rung is { } r && c.Findings.Any(f => SkillLadder.RungOf(f.Finding.Kind) == r);
        // Spaced review: the corner from last time first, if it still has something on this rung.
        var chosen = !_preferredUsed && PreferredTurn is int pref
            ? candidates.FirstOrDefault(c => c.Turn.Number == pref && OnRung(c))
            : default;
        bool review = chosen.Turn != null;
        if (review) _preferredUsed = true;
        else chosen = candidates.FirstOrDefault(OnRung);
        var (turn, loss) = chosen.Turn != null ? (chosen.Turn, chosen.Loss) : ranking[0];
        if (loss < Options.MinFocusLoss || !_best.ContainsKey(turn.Number))
        {
            // Close to your own best everywhere: the next step is what the fastest driver here does better.
            if (loss < Options.MinFocusLoss && ChooseRivalFocus(announce, leadIn, lap)) return;
            // Not after a lap or two without earlier sessions: then "within a tenth of your best" is just the lap you drove
            // (Laguna Seca practice, replayed 8 October: said at the end of the second lap).
            if (lap - _allGoodSaidLap >= 10 && loss < Options.MinFocusLoss && (_completedLaps >= 4 || HasHistory))
            {
                _allGoodSaidLap = lap;
                var msg = leadIn ?? new CoachMessage { Priority = 2, Topic = "tech-focus" };
                msg.Add("cc_all_good");
                Enqueue(msg);
            }
            else if (leadIn != null) Enqueue(leadIn);
            return;
        }

        StartFocus(turn, loss, chosen.Turn != null ? chosen.Findings : LadderFindings(turn), rung, review, announce, leadIn);
    }

    /// <summary>Work on this corner now: the targets from its best pass, and (with <paramref name="announce"/>) the intro.</summary>
    /// <param name="chosenByDriver">Asked for by the driver: "Turn 5 it is", also when it is close to the best already.</param>
    private void StartFocus(TrackTurn turn, float loss, List<(TrackTurn Part, CornerFinding Finding)> ladderFindings, SkillRung? rung,
        bool review, bool announce, CoachMessage? leadIn, bool chosenByDriver = false)
    {
        var map = _map!;
        var best = _best[turn.Number];
        var parts = PartsOf(turn);
        var problems = SessionRuns(turn.Number).TakeLast(3).Where(r => r != best).ToList();
        // What belongs to the rung first; the rest (a later rung) only says something after the corner, if it still plays.
        var findings = ladderFindings
            .OrderBy(x => rung is { } r && SkillLadder.RungOf(x.Finding.Kind) == r ? 0 : 1)
            .ThenByDescending(x => x.Finding.Score)
            .ToList();
        CornerDiagnosis.GripAfterPartner(findings, x => x.Finding);
        var focusRung = findings.Count > 0 ? SkillLadder.RungOf(findings[0].Finding.Kind) : SkillRung.Line;
        var targets = new CornerTargets { Turn = turn, Best = best };
        // The intro below names the gear when that is the finding: then the count-down leaves it out for this corner. The
        // count-down was built before the intro counted as the gear line, so both said it sixteen seconds apart
        // (Cascavel qualifying, night of 28 Nov 2026: "Take it in fourth gear" and then "Brake 70 percent. Fourth gear.").
        int gearCues = announce && findings.Count > 0 && findings[0].Finding.Kind == FindingKind.Gear ? MaxGearCues : 0;

        _focus = new Focus
        {
            Turn = turn,
            Parts = parts,
            Targets = targets,
            InitialLoss = loss,
            BestAtStart = best.TechTime,
            ProblemRuns = problems,
            Instruction = BuildInstruction(targets, gearCues),
            GearCues = gearCues,
            PreviousTime = LastPassTime(parts),
            Rung = focusRung,
            MainKind = findings.Count > 0 ? findings[0].Finding.Kind : FindingKind.ExitSlow,
        };
        FocusChosen?.Invoke(turn.Number, _focus.MainKind, focusRung);
        var seen = SessionRuns(turn.Number);
        FocusEvidenceReady?.Invoke(new FocusEvidence(turn.Number, turn.Label, _focus.MainKind, focusRung, loss, null, best.Lap,
            best.Source != "session", best.TechTime, seen.Count(r => r.Valid), seen.Count));
        _plan = null;
        // A pass of the new corner is judged after its own count-down, not after the last one of the corner before (a corner
        // asked for on the radio was judged on the pass driven just before: "you were 9 metres late" for a pass Jack never called)
        _countdownLap = int.MinValue;
        _out.Prepare(_focus.Instruction);
        // A new rung: say what it is about and why (research §10.2 one focus, §10.4 the principle). Going up is progress.
        SkillRung? previousRung = _rung;
        bool newRung = previousRung != focusRung;
        _rung = focusRung;
        _out.Log($"focus: rung {focusRung}{(newRung ? $" (was {previousRung?.ToString() ?? "-"})" : "")}, T{turn.Number}{(parts.Count > 1 ? $"-T{parts[^1].Number} (chicane)" : "")} verlies {loss:F3}s; " +
                 string.Join(", ", findings.Take(3).Select(x => $"T{x.Part.Number} {x.Finding.Kind} {x.Finding.Value:F0}/{x.Finding.Reference:F0} ({x.Finding.Score:F1})")));

        if (!announce) { _focus.Announced = true; return; }

        var intro = leadIn ?? new CoachMessage { Priority = 3, Topic = "tech-focus" };
        _focus.IntroId = intro.Id;
        // Short explanations (Options.Brief): the corner, the one thing and the plan; none of the background.
        bool brief = Short;
        // Back on a rung from earlier this session (a brake point that wanders again): straight to the corner.
        if (!brief && newRung && _rungsIntroduced.Add(focusRung) && !Qualifying)
        {
            if (previousRung is { } was && focusRung > was) intro.Add("cc_rung_up");
            intro.Add(SkillLadder.Key(focusRung));
        }
        // Spaced review: "last time we worked on this one" before the corner itself.
        if (review && !Qualifying && !brief) intro.Add("cc_review_last");
        if (chosenByDriver)
            intro.Add(loss >= Options.MinFocusLoss ? "cc_focus_chosen" : "cc_focus_chosen_close", new TurnRef(turn, map), new Seconds(loss));
        else
            intro.Add("cc_focus", new TurnRef(turn, map), new Seconds(loss));
        // Eén ding tegelijk: de rest komt na de bocht, als het dan nog speelt.
        foreach (var (part, f) in findings.Take(1))
        {
            if (part == turn) intro.Add(DiagnosisKey(f.Kind), DiagnosisArgs(f));
            else intro.Phrases.Add(PartPhrase(part, f));
            if (f.Kind == FindingKind.Gear) _gearLineLap = _trace?.LapIndex ?? _gearLineLap;
            if (brief) continue;
            AddWorth(intro, f, loss);
            if (GripWhy(f, findings.Where(x => x.Part == part).Select(x => x.Finding)) is { } why)
                intro.Add(DiagnosisKey(why.Kind), DiagnosisArgs(why));
        }
        if (!brief)
        {
            AddTrackContext(intro, parts, findings.Count > 0 ? findings[0].Finding.Kind : null, loss);
            AddGuideNote(intro, turn, findings.Count > 0 ? findings[0].Finding.Kind : null);
            AddRivalContext(intro, parts, findings.Count > 0 ? findings[0].Finding.Kind : null);
        }
        // Hoe het aftellen gaat hoeft hij maar een paar keer uit te leggen (met korte uitleg: één keer).
        if (_focusIntros++ < (brief ? 1 : 2) || !targets.Flat && targets.BrakePoint == null)
            intro.Add(PlanKey(targets), PlanArgs(targets));
        Enqueue(intro);
    }

    /// <summary>
    /// What the named difference is worth by the corner formula ("worth about a tenth"), when it is worth saying. The
    /// measured loss of the corner (<paramref name="loss"/>) is already in the intro; this is what fixing this one thing
    /// brings (CornerTimeModel). Never more than the loss, and "that's most of it" when it is close to it: "a tenth a lap"
    /// followed by "about two tenths" contradicted itself (replay of Cascavel, 23 Oct).
    /// </summary>
    private static void AddWorth(CoachMessage intro, CornerFinding f, float loss)
    {
        if (f.Seconds is not float s || s < CornerTimeModel.Worth) return;
        if (loss > 0 && s >= 0.8f * loss) intro.Add("cc_worth_most");
        else intro.Add("cc_worth", new Seconds(s));
    }

    /// <summary>De tijd van de laatste volledige, meegetelde doorkomst (alle delen samen), of null.</summary>
    private float? LastPassTime(List<TrackTurn> parts)
    {
        foreach (var lap in _lapRuns.Keys.OrderByDescending(k => k))
            if (PassRuns(lap, parts) is { } runs) return runs.Sum(r => r.TechTime);
        return null;
    }

    /// <summary>De doorkomsten van alle delen in deze ronde, als ze er allemaal zijn en meetellen; anders null.</summary>
    private List<CornerRun>? PassRuns(int lap, List<TrackTurn> parts)
    {
        if (!_lapRuns.TryGetValue(lap, out var perTurn)) return null;
        var runs = new List<CornerRun>();
        foreach (var part in parts)
        {
            if (!perTurn.TryGetValue(part.Number, out var r) || !r.Valid
                || !_sessionRuns.TryGetValue(part.Number, out var counted) || !counted.Contains(r)) return null;
            runs.Add(r);
        }
        return runs;
    }

    private CoachMessage BuildInstruction(CornerTargets t, int gearCues = 0)
    {
        var msg = new CoachMessage { Priority = 9, Topic = "instruction", Timed = true };
        var turn = new TurnRef(t.Turn, _map!, Short: true);
        if (t.BrakePoint != null && t.BrakePercent < LightBrakePercent) msg.Add("cc_instr_dab", turn);
        else if (t.BrakePoint != null) msg.Add("cc_instr_brake", turn, new Percent(t.BrakePercent));
        else if (t.LiftPoint != null) msg.Add("cc_instr_lift", turn);
        else if (t.Linked) msg.Add("cc_instr_linked", turn);
        else msg.Add("cc_instr_flat", turn);
        if (GearToSay(t) && gearCues < MaxGearCues) msg.Add("cc_instr_gear", new GearNo(t.Best.ApexGear));
        return msg;
    }

    /// <summary>
    /// How often the gear goes into the count-down for one focus corner. The gear is a cue, not the time itself: across all
    /// drivers on the server (23 Oct 2026, 1,407 corners where one driver used two neighbouring gears) the higher gear was
    /// quicker in 75 % of them, but at the same apex speed only in 45 % (median +0.03 s); its passes carried 6.7 km/h more
    /// through the apex. And repeated gear advice annoys (8 Oct): the owner's 89 replayed sessions had 18 with more than one
    /// gear line per five laps when it was twice per corner plus every slower pass.
    /// </summary>
    private const int MaxGearCues = 1;

    /// <summary>
    /// One line about the gear per this many laps, all corners together: "I almost get annoyed about getting the same advice
    /// over and over" (8 Oct), the rule tools/eval checks. Once per corner still made 16 of the owner's 89 replayed sessions
    /// break it, a new corner each time.
    /// </summary>
    private const int GearLineLaps = 5;

    private bool GearLineAllowed => _trace == null || _trace.LapIndex - _gearLineLap >= GearLineLaps;

    /// <summary>
    /// The gear of the pass to match goes into the countdown when the last pass was in another gear (and at most
    /// <see cref="MaxGearCues"/> times per corner). Monza, 23 Oct 2026: a best ever through turn 6 in third instead of the
    /// usual second, and the driver asked "What about the gear?"; the countdown only gave the brake pressure.
    /// </summary>
    private bool GearToSay(CornerTargets t) => t.Best.ApexGear > 0 && GearLineAllowed
        && SessionRuns(t.Turn.Number).LastOrDefault(r => r != t.Best && r.ApexGear > 0) is { } last
        && Math.Abs(last.ApexGear - t.Best.ApexGear) == 1;

    public static string DiagnosisKey(FindingKind kind) => "cc_diag_" + Snake(kind);
    public static string GainKey(FindingKind kind) => "cc_gain_" + Snake(kind);

    public static object[] DiagnosisArgs(CornerFinding f) => f.Kind switch
    {
        FindingKind.BrakeTooSoft or FindingKind.BrakeTooHard => new object[] { new Percent(f.Value), new Percent(f.Reference) },
        FindingKind.ApexSlow or FindingKind.ApexFast or FindingKind.ExitSlow => new object[] { new Kph(f.Value) },
        FindingKind.LiftTooMuch => new object[] { new Percent(f.Reference) },
        FindingKind.BrakeWhileTurning => Array.Empty<object>(),
        FindingKind.LiftInFlat or FindingKind.ThrottleEarly => Array.Empty<object>(),
        FindingKind.Gear => new object[] { new GearNo((int)f.Reference), new GearNo((int)f.Value) },
        FindingKind.GripLeftApex or FindingKind.GripUnusedEntry or FindingKind.GripUnusedExit => new object[] { new Percent(f.Value) },
        _ => new object[] { new Meters(f.Value) },
    };

    /// <summary>Minder rem dan dit is een tikje op het pedaal, geen percentage om te noemen.</summary>
    private const int LightBrakePercent = 35;

    /// <summary>The plan for a corner; without the count-down ("_quiet") it promises a word after the corner, not a count.</summary>
    private string PlanKey(CornerTargets t) =>
        (t.BrakePoint != null && t.BrakePercent < LightBrakePercent ? "cc_plan_dab"
        : t.BrakePoint != null ? "cc_plan_brake"
        : t.LiftPoint != null ? "cc_plan_lift"
        : t.Linked ? "cc_plan_linked"
        : "cc_plan_flat") + (Options.CountdownEnabled ? "" : "_quiet");

    private static object[] PlanArgs(CornerTargets t) =>
        t.BrakePoint != null ? new object[] { new Percent(t.BrakePercent) } : Array.Empty<object>();

    private static string Snake(FindingKind kind)
    {
        var s = kind.ToString();
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < s.Length; i++)
        {
            if (i > 0 && char.IsUpper(s[i])) sb.Append('_');
            sb.Append(char.ToLowerInvariant(s[i]));
        }
        return sb.ToString();
    }

    // ═══════════════════════════════════════════════════════════════
    // De hele baan en de snelste rijder (8 oktober 2026)
    // ═══════════════════════════════════════════════════════════════

    private TrackOverview? _overview;
    private TrackCornerMap? _overviewFor;
    // Tracks briefed while the app runs (length and corners): practice, qualifying and race of a weekend hear it once.
    private readonly HashSet<string> _overviewSaid = new();
    private bool _keyTurnSaid;

    private string? _rivalName;
    private bool _rivalIsOwn;
    /// <summary>The rival is the reference lap from the archive (the fast laps folded into one), not one driver's lap.</summary>
    private bool _rivalIsGroup;
    /// <summary>A rival line's key: its "your own" form when the fastest lap is the player's own, its "_ref" form when the
    /// comparison is the reference lap of the fast group ("the fast laps are two tenths quicker here").</summary>
    private string RivalLine(string key) => _rivalIsOwn ? key + "_own" : _rivalIsGroup ? key + "_ref" : key;
    private float _rivalLapTime;
    private List<CoachSample>? _rivalLap;
    private readonly Dictionary<int, CornerRun> _rival = new();
    private TrackCornerMap? _rivalFor;

    /// <summary>A pass of the fastest driver counts as quicker than yours from this much (seconds, all parts together).</summary>
    public const float RivalMinGap = 0.1f;

    /// <summary>The lap at a glance (sequences, the key corner, the exits that count); null until the map is final.</summary>
    public TrackOverview? Overview
    {
        get
        {
            if (_map == null || _map.Provisional) return null;
            if (_overviewFor != _map)
            {
                _overviewFor = _map;
                _overview = TrackOverview.Build(_map);
                if (_overview != null) _out.Log("overzicht: " + _overview);
            }
            return _overview;
        }
    }

    /// <summary>How much a corner (or chicane, by its exit) weighs when choosing what to work on: see TrackOverview.Weight.</summary>
    private float WeightOf(TrackTurn first)
    {
        if (Overview is not { } ov) return 1f;
        return PartsOf(first).Max(ov.Weight);
    }

    /// <summary>
    /// The fastest valid lap on record here with this car, whoever drove it (from the server): lap distance, time, inputs and position,
    /// in the order driven. Jack compares your corners with it: where he brakes, how fast he goes through, where his line is,
    /// when he is back on the power.
    /// </summary>
    /// <param name="own">The fastest lap is the player's own (an earlier session): Jack says "your own fastest lap", not
    /// "the fastest lap, by André de Jong" (Kansai practice, 15 October).</param>
    /// <param name="group">The lap is the reference lap of the fast group here (the archive's night, 1 November 2026): Jack
    /// says "the fast laps", not a name; the corner lines against it are the same.</param>
    public void SetRival(string name, float lapTime, IReadOnlyList<CoachSample> lap, bool own = false, bool group = false)
    {
        // An empty lap: no fastest lap in these conditions, so no comparison at all.
        _rivalName = lap.Count > 0 ? name : null;
        _rivalIsOwn = own;
        _rivalIsGroup = group && !own;
        _rivalLapTime = lapTime;
        _rivalLap = lap.Count > 0 ? lap.ToList() : null;
        _rivalFor = null;
        _rival.Clear();
        _out.Log($"snelste ronde: {name}{(group ? " (referentie)" : "")} {lapTime:F3} ({lap.Count} punten)");
    }

    /// <summary>Jack compares with the reference lap of the fast group (SetRival with group), not with one driver's lap.</summary>
    public bool RivalIsGroup => _rivalName != null && _rivalIsGroup;

    /// <summary>The fastest driver's pass of a corner, measured like yours; null without one or before the map is final.</summary>
    public CornerRun? RivalRun(int turn)
    {
        if (_rivalLap == null || _map == null || _map.Provisional) return null;
        if (_rivalFor != _map) MeasureRival();
        return _rival.GetValueOrDefault(turn);
    }

    /// <summary>
    /// The lap three times in a row through a trace of its own, every corner measured in the middle one: a corner whose brake
    /// point lies before the line, or whose straight runs past it, is then whole.
    /// </summary>
    private void MeasureRival()
    {
        _rivalFor = _map;
        _rival.Clear();
        var trace = new SessionTrace(_trackLength);
        for (int copy = 0; copy < 3; copy++)
            foreach (var s in _rivalLap!) trace.Add(s);
        foreach (var turn in _map!.Turns)
            if (CornerMeasure.Measure(trace, _map, turn, 1, "rival") is { Valid: true } run)
                _rival[turn.Number] = run;
        _out.Log($"snelste ronde gemeten: {_rival.Count} van {_map.Turns.Count} bochten");
    }

    /// <summary>
    /// Once per track while the app runs, in practice at a lap line: how many corners, which ones come in one go, the last
    /// corner and the one that sets it up, the longest straight after another corner, and whose lap Jack compares with.
    /// </summary>
    /// <summary>
    /// How many corners the lap has, as Jack numbers them: with the circuit's own numbers the highest one. "Here's the lap in
    /// one go: 10 corners. The most important corner is ... turn 11" (Laguna Seca, 21 October): the map has ten
    /// corners because the circuit's turn 1 is a flat kink, and the numbers go to 11.
    /// </summary>
    private static int SpokenTurnCount(TrackCornerMap map) =>
        map.Turns.Any(t => t.Official.HasValue) ? Math.Max(map.Turns.Count, map.Turns.Max(t => t.Label)) : map.Turns.Count;

    private bool BriefTrack()
    {
        if (Options.Brief) return false;   // short explanations: no overview of the lap
        if (Overview is not { } ov || !TimeForNewWork) return false;
        var map = _map!;
        if (!_overviewSaid.Add($"{map.TrackLength:F0}/{map.Turns.Count}")) return false;

        // Short: it is heard while driving, and the whole overview in one go was "too long" (voice note, 9 Oct 2026: ten
        // corners, the chain, the last corner, the one before it and the record lap took about 40 seconds). The corner count
        // and the one thing that matters most; the chain and the corner before the last come up when Jack works on them
        // (cc_ov_setup_hint, cc_ov_setup_focus), and the record lap is a message of its own.
        var msg = new CoachMessage { Priority = 3, Topic = "tech-overview" };
        msg.Add("cc_ov_intro", SpokenTurnCount(map));   // as the turns are numbered (cc_map_built says the same)
        // The corner onto the longest straight (TrackOverview.KeyTurn; the key is still called cc_ov_last, as before
        // 13 December 2026 when it was always the last corner, so edited lines keep working).
        if (ov.KeyTurn is { } key)
            msg.Add("cc_ov_last", new TurnRef(key, map), new Meters(ov.StraightAfter(key)));
        else if (ov.KeyExits.Count > 0)
            msg.Add("cc_ov_exit", new TurnRef(ov.KeyExits[0].Turn, map, Short: true), new Meters(ov.KeyExits[0].Straight));
        Enqueue(msg);
        if (_rivalName != null && _rivalLapTime > 0)
            Enqueue(new CoachMessage { Priority = 2, Topic = "tech-overview-rival" }
                .Add(RivalLine("cc_ov_rival"), _rivalName, new LapTimeValue(_rivalLapTime)));
        // And one sentence on what is possible here, the nearest first: your own best corners together or the fastest corners
        // driven here (CornerCoach.Combined), else what the car itself can do when that is clearly more (CornerCoach.CarLap)
        if ((CombinedLapLine() ?? CarLapLine()) is { } possible) Enqueue(possible);
        return true;
    }

    /// <summary>The track (and layout) the coach is on, for the track guide's notes and the circuit's own corner numbers
    /// (set by the engine).</summary>
    public string TrackName { get => _trackName; set { _trackName = value ?? ""; _map?.ApplyOfficialNumbers(_trackName, _trackVariation); } }
    public string TrackVariation { get => _trackVariation; set { _trackVariation = value ?? ""; _map?.ApplyOfficialNumbers(_trackName, _trackVariation); } }
    private string _trackName = "", _trackVariation = "";

    /// <summary>The map the coach works with, numbered as the circuit numbers its corners (TrackTurn.Official).</summary>
    private void UseMap(TrackCornerMap? map)
    {
        _map = map;
        _talkTurn = -1;
        if (map != null && _trackName.Length > 0)
            _out.Log($"officiele nummers: {map.ApplyOfficialNumbers(_trackName, _trackVariation)} van {map.Turns.Count} bochten");
    }

    private readonly HashSet<(int Turn, GuideField Field)> _guideNotesSaid = new();
    private (TrackCornerMap? Map, string Track, string Variation, Dictionary<int, int> Corners) _guideTurns;

    /// <summary>
    /// The track guide's corner number for one of the map's turns, or null: the map numbers its own turns, so they are
    /// matched to the guide's corners by order, direction and speed (TrackGuides.AlignTurns), once per map and track.
    /// </summary>
    public int? GuideTurn(int turnNumber)
    {
        var map = _map;
        if (map == null || TrackName.Length == 0) return null;
        if (!ReferenceEquals(_guideTurns.Map, map) || _guideTurns.Track != TrackName || _guideTurns.Variation != TrackVariation)
            _guideTurns = (map, TrackName, TrackVariation, TrackGuides.AlignTurns(TrackName, TrackVariation, map.Turns, map.TrackLength));
        return _guideTurns.Corners.TryGetValue(turnNumber, out int corner) ? corner : null;
    }

    /// <summary>
    /// The track guide's note that fits what is wrong in the focus corner: the brake reference for a braking problem, the
    /// apex for the line and minimum speed, the exit for the way out (owner, 14 Oct 2026: the guides are there for the
    /// coaches to use when they react to the driving). Once per corner and note in a session; when the guide has no such
    /// note, its usual mistake. In the player's language, or not at all.
    /// </summary>
    private void AddGuideNote(CoachMessage intro, TrackTurn turn, FindingKind? main)
    {
        if (main is not { } kind || TrackName.Length == 0) return;
        GuideField? field = kind switch
        {
            FindingKind.BrakeEarly or FindingKind.BrakeLate or FindingKind.BrakePointVaries or FindingKind.BrakeTooSoft
                or FindingKind.BrakeTooHard or FindingKind.ReleaseTooEarly or FindingKind.GripUnusedEntry => GuideField.Brake,
            FindingKind.ApexSlow or FindingKind.ApexFast or FindingKind.LineApexWide or FindingKind.LineEntryInside
                or FindingKind.TurnInEarly or FindingKind.TurnInLate or FindingKind.BrakeWhileTurning
                or FindingKind.GripLeftApex or FindingKind.LineTight => GuideField.Apex,
            FindingKind.ExitSlow or FindingKind.ThrottleEarly or FindingKind.ThrottleLate or FindingKind.ThrottleTimid
                or FindingKind.LineExitInside or FindingKind.LineExitWide or FindingKind.GripUnusedExit => GuideField.Exit,
            _ => null,
        };
        if (field is not { } f || GuideTurn(turn.Number) is not { } corner) return;
        if (!TrackGuides.HasNote(TrackName, TrackVariation, corner, f))
        {
            if (!TrackGuides.HasNote(TrackName, TrackVariation, corner, GuideField.Mistakes)) return;
            f = GuideField.Mistakes;
        }
        if (!_guideNotesSaid.Add((corner, f))) return;
        intro.Add("cc_guide_" + f.ToString().ToLowerInvariant(), new GuideNote(TrackName, TrackVariation, corner, f));
    }

    /// <summary>
    /// The place of the focus corner on the lap: the key corner onto the longest straight (said once a session), the corner
    /// before it that sets it up, and for an entry or line fault in the key corner, that it starts in the one before.
    /// </summary>

    private void AddTrackContext(CoachMessage intro, List<TrackTurn> parts, FindingKind? main, float loss = 0f)
    {
        int exitTurn = parts[^1].Number;
        if (loss >= 0.12f && RecentStraightLoss(exitTurn) is float straightLoss
            && straightLoss >= 0.08f && straightLoss >= 0.5f * loss && straightLoss < loss - 0.02f)
            intro.Add("cc_straight_cost", new Seconds(straightLoss));

        if (Overview is not { } ov || ov.KeyTurn is not { } key) return;   // the key corner (see BriefTrack)
        var map = _map!;
        if (parts.Contains(key))
        {
            if (!_keyTurnSaid) { _keyTurnSaid = true; intro.Add("cc_ov_last_focus"); }
            if (ov.SetupTurn is { } setup && !parts.Contains(setup) && main is FindingKind.LineEntryInside or FindingKind.TurnInEarly
                    or FindingKind.TurnInLate or FindingKind.LineApexWide or FindingKind.ApexSlow)
                intro.Add("cc_ov_setup_hint", new TurnRef(setup, map, Short: true), new TurnRef(key, map, Short: true));
        }
        else if (ov.SetupTurn is { } setup && parts.Contains(setup))
            intro.Add("cc_ov_setup_focus", new TurnRef(setup, map, Short: true), new TurnRef(key, map, Short: true));
    }

    /// <summary>
    /// When the fastest driver is quicker through the focus corner than your best: by how much, and the biggest thing he does
    /// differently, unless that is what was just said about your own best.
    /// </summary>
    private void AddRivalContext(CoachMessage intro, List<TrackTurn> parts, FindingKind? said)
    {
        if (_rivalName == null || RivalGap(parts) is not float gap || gap < RivalMinGap) return;
        intro.Add(RivalLine("cc_rv_gap"), _rivalName, new Seconds(gap));
        // Not how he brakes: the count-in that follows takes your own best as the target, and "On the fastest lap it's 100
        // percent" followed by "Brake with 50 percent pedal" in one message was two targets at once (voice note, 9 Oct 2026,
        // Hockenheim T2: "that was bad advice"). His brake point and pressure are for a focus on his pass (ChooseRivalFocus).
        if (RivalFindings(parts[0]).FirstOrDefault(f => f.Kind != said && f.Kind is not (FindingKind.BrakeTooSoft or FindingKind.BrakeEarly)) is { } f)
            intro.Add(RivalKey(f.Kind)!, DiagnosisArgs(f));
    }

    /// <summary>Your best through all parts minus the fastest driver's; null when a part has no pass of either.</summary>
    private float? RivalGap(List<TrackTurn> parts)
    {
        float gap = 0;
        foreach (var p in parts)
        {
            if (RivalRun(p.Number) is not { } rival || _best.GetValueOrDefault(p.Number) is not { } mine) return null;
            gap += mine.TechTime - rival.TechTime;
        }
        return gap;
    }

    /// <summary>What your last passes do differently from the fastest driver's, biggest first, for the faults Jack can name.</summary>
    private List<CornerFinding> RivalFindings(TrackTurn turn)
    {
        if (RivalRun(turn.Number) is not { } rival) return new();
        var recent = SessionRuns(turn.Number).TakeLast(3).ToList();
        if (recent.Count == 0) return new();
        return CornerDiagnosis.Diagnose(recent, rival, turn, _map!).Where(f => RivalKey(f.Kind) != null).ToList();
    }

    /// <summary>The line for a difference with the fastest driver ("he brakes 12 metres later"), or null for one not worth naming.</summary>
    public static string? RivalKey(FindingKind kind) => kind switch
    {
        FindingKind.BrakeEarly or FindingKind.BrakeTooSoft or FindingKind.ReleaseTooEarly or FindingKind.TurnInEarly
            or FindingKind.TurnInLate or FindingKind.ApexSlow or FindingKind.ThrottleLate or FindingKind.ThrottleTimid
            or FindingKind.LineEntryInside or FindingKind.LineApexWide or FindingKind.LineExitInside or FindingKind.LineExitWide
            or FindingKind.LiftTooMuch or FindingKind.LiftInFlat or FindingKind.Gear or FindingKind.ExitSlow => "cc_rv_" + Snake(kind),
        _ => null,
    };

    /// <summary>
    /// Every corner is within a few hundredths of your own best: work on the one where the fastest driver gains most (weighted
    /// like the own ranking), with his pass as the target, except his brake point (braking later is the last rung of the
    /// ladder; the line says how much later he brakes). False when there is no such corner.
    /// </summary>
    private bool ChooseRivalFocus(bool announce, CoachMessage? leadIn, int lap)
    {
        if (_rivalName == null || _map == null) return false;
        // "Close to your best everywhere" only means something after a few laps (or with passes from earlier sessions): after
        // one lap your best is the lap you just drove.
        if (_completedLaps < 4 && !HasHistory) return false;
        var map = _map;
        (TrackTurn Turn, float Gap, List<CornerFinding> Findings)? chosen = null;
        float chosenScore = 0;
        foreach (var turn in map.Turns)
        {
            if (turn.GroupPart > 1) continue;
            if (_cooldownUntil.TryGetValue(turn.Number, out var until) && lap < until) continue;
            if (!_best.ContainsKey(turn.Number)) continue;
            var parts = PartsOf(turn);
            if (RivalGap(parts) is not float gap || gap < RivalMinGap) continue;
            var findings = RivalFindings(turn);
            if (findings.Count == 0) continue;
            float score = gap * WeightOf(turn);
            if (score > chosenScore) { chosen = (turn, gap, findings); chosenScore = score; }
        }
        if (chosen is not { } c) return false;

        var rival = RivalRun(c.Turn.Number)!;
        var own = _best[c.Turn.Number];
        var main = c.Findings[0];
        var targets = new CornerTargets { Turn = c.Turn, Best = main.Kind == FindingKind.BrakeEarly ? own : rival };
        var parts0 = PartsOf(c.Turn);
        var rung = SkillLadder.RungOf(main.Kind);
        _focus = new Focus
        {
            Turn = c.Turn,
            Parts = parts0,
            Targets = targets,
            InitialLoss = c.Gap,
            BestAtStart = parts0.Sum(p => _best.GetValueOrDefault(p.Number)?.TechTime ?? 0f),
            ProblemRuns = SessionRuns(c.Turn.Number).TakeLast(3).ToList(),
            Instruction = BuildInstruction(targets),
            PreviousTime = LastPassTime(parts0),
            Rung = rung,
            MainKind = main.Kind,
            Rival = true,
        };
        FocusChosen?.Invoke(c.Turn.Number, main.Kind, rung);
        var seenRival = SessionRuns(c.Turn.Number);
        FocusEvidenceReady?.Invoke(new FocusEvidence(c.Turn.Number, c.Turn.Label, main.Kind, rung, c.Gap, _rivalName, rival.Lap, false,
            _focus.BestAtStart, seenRival.Count(r => r.Valid), seenRival.Count));
        _plan = null;
        _countdownLap = int.MinValue;
        _rung = rung;
        _out.Prepare(_focus.Instruction);
        _out.Log($"focus tegen {_rivalName}: T{c.Turn.Number} {c.Gap:F3}s; " +
                 string.Join(", ", c.Findings.Take(3).Select(f => $"{f.Kind} {f.Value:F0}/{f.Reference:F0} ({f.Score:F1})")));
        if (!announce) { _focus.Announced = true; return true; }

        var intro = leadIn ?? new CoachMessage { Priority = 3, Topic = "tech-focus" };
        _focus.IntroId = intro.Id;
        intro.Add(RivalLine("cc_rv_focus"), new TurnRef(c.Turn, map), _rivalName, new Seconds(c.Gap));
        intro.Add(RivalKey(main.Kind)!, DiagnosisArgs(main));
        if (_mode != CoachMode.Race)
        {
            AddWorth(intro, main, c.Gap);
            AddTrackContext(intro, parts0, main.Kind);
        }
        if (_focusIntros++ < 2 || !targets.Flat && targets.BrakePoint == null)
            intro.Add(PlanKey(targets), PlanArgs(targets));
        Enqueue(intro);
        return true;
    }

    // ═══════════════════════════════════════════════════════════════
    // Terugkoppeling direct na de bocht
    // ═══════════════════════════════════════════════════════════════

    private void FocusFeedback(int lap)
    {
        var focus = _focus!;
        var map = _map!;
        // Alle delen van deze doorkomst, meegeteld. Een deel dat niet meetelt (van de baan, over de lijn, verkeer) is al
        // uitgelegd of gelogd; dan geen terugkoppeling op de rest.
        if (PassRuns(lap, focus.Parts) is not { } runs) return;
        var run = runs[0];
        var t = focus.Targets;
        var best = t.Best;
        // As it was before this pass: undone when the driver says there was traffic (UnjudgeFocus)
        (focus.JudgedLap, focus.SuccessesBefore, focus.PreviousTimeBefore, focus.LastFeedbackKeyBefore) =
            (lap, focus.Successes, focus.PreviousTime, focus.LastFeedbackKey);
        focus.Attempts++;
        _lastJudged = (focus.Turn, _trace?.LatestTime ?? 0f);

        float mine = runs.Sum(r => r.TechTime);
        float bestTime = 0;
        bool hadBest = true;
        for (int i = 0; i < runs.Count; i++)
        {
            var before = _bestBefore.GetValueOrDefault((lap, focus.Parts[i].Number));
            if (before == null) hadBest = false;
            bestTime += before?.TechTime ?? runs[i].TechTime;
        }
        float loss = mine - bestTime;
        bool newBest = !hadBest || loss < 0;

        // Wat raak was en wat niet, in de volgorde van de bocht: eerst het eerste deel (remmen, insturen), dan de latere
        // delen van een chicane (snelheid en lijn daar), het gas aan het eind.
        var hits = new List<CoachPhrase>();
        var misses = new List<CoachPhrase>();
        bool brakeLesson = focus.Rung is SkillRung.Consistency or SkillRung.BrakePoint;
        CheckMarks(run, t, throttle: !focus.IsGroup, brakeLesson, hits, misses);
        ExitCheck(focus.IsGroup ? runs[^1] : run, focus.IsGroup ? _bestBefore.GetValueOrDefault((lap, focus.Parts[^1].Number)) : best, misses);
        for (int i = 1; i < runs.Count; i++)
            CheckPart(focus.Parts[i], runs[i], _bestBefore.GetValueOrDefault((lap, focus.Parts[i].Number)),
                last: i == runs.Count - 1, misses);
        // One gear up or down from the pass measured against: said first, as the reason for a new best or as the first miss
        // when it cost time, once per corner (see GearToSay and MaxGearCues for why not more). Two gears apart is another line
        // through the corner more than a gear choice (Cascavel replay, 23 Oct: "third, your best was in fifth" every lap).
        var bestBefore = _bestBefore.GetValueOrDefault((lap, focus.Parts[0].Number)) ?? best;
        int gearBefore = newBest ? bestBefore.ApexGear : best.ApexGear;
        bool otherGear = !focus.GearNoted && GearLineAllowed && run.ApexGear > 0 && gearBefore > 0
                         && Math.Abs(run.ApexGear - gearBefore) == 1;
        if (otherGear && !newBest && loss > 0.1f)
        {
            misses.Insert(0, new CoachPhrase("cc_fb_gear_other", new GearNo(run.ApexGear), new GearNo(gearBefore)));
            focus.GearNoted = true;
            _gearLineLap = lap;
        }

        // On the consistency rung a pass is good when the marker is hit (and the pressure, if that was the point), not
        // when it is quick: "consistency first, speed later". Three in a row before it counts as done.
        bool consistency = focus.Rung == SkillRung.Consistency;
        bool success = consistency
            ? hits.Any(h => h.Key == "cc_fb_hit_brake")
              && (focus.MainKind != FindingKind.BrakeTooSoft || hits.Any(h => h.Key == "cc_fb_hit_pressure"))
            : focus.Rival ? newBest && hadBest
            : newBest || loss <= Math.Max(0.05f, focus.InitialLoss * 0.35f);
        focus.Successes = success ? focus.Successes + 1 : 0;

        var turnRef = new TurnRef(focus.Turn, map, Short: true);
        var msg = new CoachMessage { Priority = 6, Topic = "tech-feedback", About = turnRef };
        // A single-skill drill hides the time (research §10.2): at the brake marker only the marker counts.
        if (newBest && hadBest && !consistency)
        {
            msg.Add("cc_fb_new_best", turnRef, new Seconds(-loss));
            if (otherGear)
            {
                msg.Add("cc_fb_gear_better", new GearNo(run.ApexGear), new GearNo(gearBefore));
                focus.GearNoted = true;
                _gearLineLap = lap;
            }
            foreach (var h in hits.Take(otherGear ? 1 : 2)) msg.Phrases.Add(h);
        }
        else if (misses.Count == 0)
        {
            // Alle punten raak en toch tijd kwijt: dan zit het ergens anders
            // (snelheid door de top, lijn, uitgang). Zeg dat, niet alleen "goed".
            var other = loss > 0.08f && !focus.IsGroup && !consistency
                ? CornerDiagnosis.Diagnose(new[] { run }, best, focus.Turn, map).FirstOrDefault(f => f.Kind != FindingKind.Gear || GearLineAllowed)
                : null;
            if (other != null)
            {
                msg.Add("cc_fb_marks_but", turnRef);
                msg.Add(DiagnosisKey(other.Kind), DiagnosisArgs(other));
                if (other.Kind == FindingKind.Gear) _gearLineLap = lap;
            }
            else
            {
                msg.Add("cc_fb_all_hit", turnRef);
                if (loss > 0.02f && !consistency) msg.Add("cc_fb_time_off", new Seconds(loss));
            }
        }
        else
        {
            if (hits.Count > 0) msg.Phrases.Add(hits[0]);
            msg.Phrases.Add(misses[0]);
            if (consistency) { }
            else if (focus.PreviousTime is float prev)
            {
                float vsPrev = prev - mine;
                if (vsPrev >= 0.05f) msg.Add("cc_fb_time_better", new Seconds(vsPrev));
                else if (loss > 0.02f) msg.Add("cc_fb_time_off", new Seconds(loss));
            }
            else if (loss > 0.02f) msg.Add("cc_fb_time_off", new Seconds(loss));
        }
        focus.PreviousTime = mine;

        // Dezelfde opmerking als vorige keer? Dan korter: "nog steeds" en het punt.
        string mainKey = msg.Phrases.FirstOrDefault(ph => !ph.Key.StartsWith("cc_fb_hit_") && ph.Key != "cc_fb_marks_but"
                                                           && ph.Key != "cc_fb_brake_later_ok")?.Key ?? "";
        if (mainKey.Length > 0 && mainKey == focus.LastFeedbackKey)
        {
            var main = msg.Phrases.First(ph => ph.Key == mainKey);
            msg.Phrases.Clear();
            msg.Add("cc_fb_still");
            msg.Phrases.Add(main);
        }
        focus.LastFeedbackKey = mainKey;

        _out.Log($"feedback T{focus.Turn.Number}{(focus.IsGroup ? "-T" + focus.Parts[^1].Number : "")}: verlies {loss:F3}s, "
                 + $"raak {hits.Count}, mis {misses.Count}, reeks {focus.Successes}");

        // De bocht is af: zeg wat er nu goed gaat, en door naar de volgende.
        if (focus.Successes >= (consistency ? 3 : 2))
        {
            var nowGood = SessionRuns(focus.Turn.Number).TakeLast(2).ToList();
            var better = nowGood.OrderBy(r => r.TechTime).First();
            float recent = 0;
            bool anyRecent = false;
            foreach (var part in focus.Parts)
                if (RecentLoss(part.Number, 2) is float l) { recent += l; anyRecent = true; }
            float gained = focus.InitialLoss - Math.Max(0, anyRecent ? recent : loss);
            // Against the fastest driver: what you took off your own best, not the gap to him.
            if (focus.Rival) gained = focus.BestAtStart - focus.Parts.Sum(p => _best.GetValueOrDefault(p.Number)?.TechTime ?? 0f);

            var praise = new CoachMessage { Priority = 7, Topic = "tech-feedback" };
            praise.Add("cc_fixed", new TurnRef(focus.Turn, map), new Seconds(Math.Max(0.05f, gained)));
            // The new best in another gear that finishes the corner: its feedback above is not said, so the gear goes here
            bool gearSaid = otherGear && newBest;
            if (gearSaid)
            {
                praise.Add("cc_fb_gear_better", new GearNo(run.ApexGear), new GearNo(gearBefore));
                _gearLineLap = lap;
            }
            var reasons = focus.ProblemRuns.Count > 0
                ? CornerDiagnosis.Diagnose(focus.ProblemRuns, better, focus.Turn, map)
                : new List<CornerFinding>();
            if (focus.MainKind == FindingKind.BrakePointVaries) praise.Add(GainKey(FindingKind.BrakePointVaries));
            // A gear line only within GearLineLaps, and not twice
            foreach (var g in reasons.Where(g => g.Kind != FindingKind.Gear || !gearSaid && GearLineAllowed)
                         .Take((focus.MainKind == FindingKind.BrakePointVaries ? 1 : 2) - (gearSaid ? 1 : 0)).ToList())
            {
                praise.Add(GainKey(g.Kind), DiagnosisArgs(g));
                if (g.Kind == FindingKind.Gear) _gearLineLap = lap;
            }

            _fixedTurns.Add((focus.Turn, Math.Max(0.05f, gained)));
            Rest(focus);
            if (TimeForNewWork) ChooseFocus(announce: true, leadIn: praise.Add("cc_next"));
            else Enqueue(praise);
            return;
        }

        // Te vaak geprobeerd: even laten rusten.
        if (focus.Attempts >= Options.MaxAttempts)
        {
            var moveOn = new CoachMessage { Priority = 6, Topic = "tech-feedback" };
            moveOn.Add("cc_move_on", new TurnRef(focus.Turn, map));
            Rest(focus);
            if (TimeForNewWork) ChooseFocus(announce: true, leadIn: moveOn);
            else Enqueue(moveOn);
            return;
        }

        // Nieuw (bevestigde) beste doorkomst: de doelen schuiven mee.
        // And the gear goes into the countdown, or out of it, as the last passes change.
        bool bestMoved = !focus.Rival && _best.GetValueOrDefault(focus.Turn.Number) is { } nowBest && nowBest != focus.Targets.Best;
        if (bestMoved) focus.Targets = new CornerTargets { Turn = focus.Turn, Best = _best[focus.Turn.Number] };
        if (bestMoved || (GearToSay(focus.Targets) && focus.GearCues < MaxGearCues) != focus.Instruction.Phrases.Any(ph => ph.Key == "cc_instr_gear"))
        {
            focus.Instruction = BuildInstruction(focus.Targets, focus.GearCues);
            _out.Prepare(focus.Instruction);
        }

        Enqueue(msg);
    }

    /// <summary>Klaar met deze bocht (of chicane): alle delen een tijd met rust laten.</summary>
    private void Rest(Focus focus)
    {
        foreach (var part in focus.Parts)
            _cooldownUntil[part.Number] = _trace!.LapIndex + Options.CooldownLaps;
        _focus = null;
        _plan = null;
    }

    /// <summary>
    /// Rempunt, pedaaldruk, insturen en gas tegen de doelen uit je beste doorkomst.
    ///
    /// Later remmen dan het doel is alleen een fout als het de bocht kost (minder snelheid door de top, later aan het gas,
    /// tijd kwijt), net als in de diagnose. Jack zei "You braked 20 metres late" en direct daarna "You've fixed turn 17,
    /// you're braking 25 metres later now" (Spa, 1 oktober): later remmen dat werkt is winst, geen misser.
    /// </summary>
    private void CheckMarks(CornerRun run, CornerTargets t, bool throttle, bool brakeLesson,
        List<CoachPhrase> hits, List<CoachPhrase> misses)
    {
        var map = _map!;
        var best = t.Best;
        void Check(string item, float? target, float? actual, float tolerance, bool earlyIsGood = false)
        {
            if (target is not float tg || actual is not float ac) return;
            float d = map.Delta(tg, ac);
            if (MathF.Abs(d) > 60f) return;   // ander patroon, geen misser van een paar meter
            if (MathF.Abs(d) <= tolerance || (earlyIsGood && d < 0)) hits.Add(new CoachPhrase("cc_fb_hit_" + item));
            else misses.Add(new CoachPhrase(d < 0 ? $"cc_fb_{item}_early" : $"cc_fb_{item}_late", new Meters(MathF.Abs(d))));
        }

        if (t.BrakePoint is float tb)
        {
            if (run.BrakePoint is float rb && MathF.Abs(map.Delta(tb, rb)) <= 60f)
            {
                float d = map.Delta(tb, rb);
                if (MathF.Abs(d) <= Math.Max(8f, 0.15f * best.EntrySpeed)) hits.Add(new CoachPhrase("cc_fb_hit_brake"));
                // Earlier on the brakes is only a miss when the brake point is the lesson or it cost the corner, as later is:
                // "brake later" is the last rung of the ladder, and slower drivers brake where the fastest do (pace research,
                // 23 Oct 2026). Otherwise nothing: the marker is not the point of this corner.
                else if (d < 0 && !brakeLesson && !CostsTheCorner(run, best)) { }
                // "Wait for my call" only when Jack counts down to the brake point
                else if (d < 0) misses.Add(new CoachPhrase(Options.CountdownEnabled ? "cc_fb_brake_early" : "cc_fb_brake_early_quiet", new Meters(-d)));
                else if (CostsTheCorner(run, best)) misses.Add(new CoachPhrase("cc_fb_brake_late", new Meters(d)));
                else hits.Insert(0, new CoachPhrase("cc_fb_brake_later_ok", new Meters(d)));
            }
            // Where the quick passes' pressures spread wide, the pressure is not the lesson: no praise, no correction.
            if (run.Braked && best.Pressure is not { Matters: false })
            {
                float dp = best.Pressure is { } band ? band.Distance(run.PeakBrake) : run.PeakBrake - best.PeakBrake;
                var used = new Percent(MathF.Round(run.PeakBrake * 20f) * 5f);
                if (MathF.Abs(dp) <= (best.Pressure != null ? 0f : 0.10f)) hits.Add(new CoachPhrase("cc_fb_hit_pressure"));
                else if (t.BrakePercent < LightBrakePercent && dp > 0) misses.Add(new CoachPhrase("cc_fb_pressure_dab", used));
                // Harder than the best run is only wrong when it costs the corner, as with braking later: a later stop needs
                // more pressure. Spa replay, 17 Oct: "three tenths quicker at La Source, you're braking 30 metres later now",
                // and nine seconds later "Same again. Too much brake, 100 percent. Aim for 80 percent."
                else if (dp > 0 && !CostsTheCorner(run, best)) hits.Add(new CoachPhrase("cc_fb_hit_pressure"));
                else misses.Add(new CoachPhrase(dp < 0 ? "cc_fb_pressure_soft" : "cc_fb_pressure_hard",
                    used, new Percent(t.BrakePercent)));
            }
        }
        else if (t.Flat)
        {
            if (run.Braked || run.MinThrottle < 0.8f) misses.Add(new CoachPhrase("cc_fb_lifted"));
            else hits.Add(new CoachPhrase("cc_fb_hit_flat"));
        }

        Check("turnin", t.TurnIn, run.TurnIn, Math.Max(6f, 0.12f * best.MinSpeed));
        if (!throttle) return;
        if (run.ThrottleLifted && !best.ThrottleLifted)
            misses.Add(new CoachPhrase("cc_fb_throttle_lifted"));
        else
            // Eerder aan het gas zonder terug te hoeven is juist goed.
            Check("throttle", t.ThrottleOn, run.ThrottleOn, Math.Max(8f, 0.15f * best.MinSpeed), earlyIsGood: true);
    }

    /// <summary>
    /// More speed through the slowest point than the best pass, but full throttle more than 10 m later: the speed carried in
    /// is given back on the exit. In the pace research (23 Oct 2026) only about 30 % of extra minimum speed was still there
    /// 150 m later, because drivers who carried more speed got to full throttle later. Said instead of a plain "throttle late",
    /// since it is the same lap and the reason matters: the same speed is fine when the power comes as early.
    /// </summary>
    private void ExitCheck(CornerRun run, CornerRun? best, List<CoachPhrase> misses)
    {
        if (best == null || GaveSpeedBack(run, best, _map!) is not var (more, later)) return;
        misses.RemoveAll(m => m.Key is "cc_fb_throttle_late" or "cc_diag_part_power_late");
        misses.Insert(0, new CoachPhrase("cc_fb_exit_check", new Kph(more), new Meters(later)));
    }

    /// <summary>
    /// (km/h faster through the slowest point, metres later to full throttle) when a pass carried more speed than the best
    /// one and gave it back on the exit; null otherwise. Full throttle where both passes have it, else the first throttle.
    /// </summary>
    public static (float MoreKph, float LaterMetres)? GaveSpeedBack(CornerRun run, CornerRun best, TrackCornerMap map)
    {
        float more = (run.MinSpeed - best.MinSpeed) * 3.6f;
        if (more < ExitCheckKph) return null;
        float? later = run.FullThrottle is float rf && best.FullThrottle is float bf ? map.Delta(bf, rf)
            : run.ThrottleOn is float rt && best.ThrottleOn is float bt ? map.Delta(bt, rt) : null;
        if (later is not float d || d <= ExitCheckMetres || d > 60f) return null;
        return (more, d);
    }

    /// <summary>Faster through the slowest point by at least this much (km/h) before the exit check looks at the throttle.</summary>
    public const float ExitCheckKph = 2f;
    /// <summary>Full throttle this much later (metres) gives the extra speed back.</summary>
    public const float ExitCheckMetres = 10f;

    /// <summary>
    /// Kostte het later remmen de bocht: minder snelheid door de top, of later aan het gas? Tijd alleen zegt dat niet:
    /// die kan ook ergens anders in de bocht liggen.
    /// </summary>
    private bool CostsTheCorner(CornerRun run, CornerRun best)
    {
        var map = _map!;
        if ((run.MinSpeed - best.MinSpeed) * 3.6f < -3f) return true;
        if ((run.ExitSpeed - best.ExitSpeed) * 3.6f < -3f) return true;
        if (run.StraightLoss(best) >= 0.06f) return true;
        return best.ThrottleOn is float bt && run.ThrottleOn is float rt && map.Delta(bt, rt) > 10f;
    }

    /// <summary>
    /// Een later deel van een chicane: snelheid door dat deel en de lijn daar, tegen de beste doorkomst van dat deel; bij
    /// het laatste deel ook het gas. Geen rempunt en geen insturen: daar beslist het eerste deel over.
    /// </summary>
    private void CheckPart(TrackTurn part, CornerRun run, CornerRun? best, bool last, List<CoachPhrase> misses)
    {
        if (best == null) return;
        var map = _map!;
        var at = new TurnRef(part, map, Short: true);
        float dApex = (run.MinSpeed - best.MinSpeed) * 3.6f;
        if (dApex < -Math.Max(3f, best.MinSpeed * 3.6f * 0.03f))
            misses.Add(new CoachPhrase("cc_diag_part_slow", at, new Kph(-dApex)));
        else if (CornerDiagnosis.LineOffset(run, best, best.ApexPoint, part, map) is float wide && wide > 1.5f)
            misses.Add(new CoachPhrase("cc_diag_part_wide", at, new Meters(wide)));
        if (last && best.ThrottleOn is float bt && run.ThrottleOn is float rt)
        {
            float d = map.Delta(bt, rt);
            if (d > Math.Max(8f, 0.15f * best.MinSpeed) && d <= 60f)
                misses.Add(new CoachPhrase("cc_diag_part_power_late", at, new Meters(d)));
        }
    }

    // ═══════════════════════════════════════════════════════════════
    // Persoonlijk record: waar kwam de tijd vandaan
    // ═══════════════════════════════════════════════════════════════

    private (int Lap, float Time)? _lastPersonalBest;

    /// <summary>
    /// Na elke getimede ronde. Bij een nieuw record zegt Jack in welke bocht
    /// de tijd vandaan kwam en wat je daar anders deed.
    /// </summary>
    public void OnLapTime(float lapTime, bool valid, bool personalBest)
    {
        // Hoe lang een ronde nu duurt: de mediaan van de laatste drie, zonder uitschieters (een ronde met een
        // pitstop of een uitstapje telt niet). Voor de klok aan het eind van de sessie.
        if (lapTime > 10f && valid) _cleanLaps.Add(lapTime);
        CheckMemoryBest(lapTime, valid && lapTime > 10f);
        if (lapTime > 10f)
        {
            float best = _recentLaps.Count > 0 ? _recentLaps.Min() : lapTime;
            if (lapTime < best * 1.15f)
            {
                _recentLaps.Add(lapTime);
                if (_recentLaps.Count > 3) _recentLaps.RemoveAt(0);
                var sorted = _recentLaps.OrderBy(x => x).ToList();
                _lapEstimate = sorted[sorted.Count / 2];
            }
        }

        if (_map == null || _trace == null || !valid || !personalBest) return;

        // De app meldt de ronde soms net voor wij de lijn over zijn; aan de
        // afstand zien we welke ronde het was.
        float d = _map.Normalize(_trace.LatestU);
        int lap = d > _trackLength / 2 ? _trace.LapIndex : _trace.LapIndex - 1;

        // De laatste bochten van de ronde zijn pas gemeten als het vak erna voorbij is.
        _pendingPersonalBest = (lap, lapTime);
    }

    private (int Lap, float Time)? _pendingPersonalBest;

    private void ExplainPersonalBest(int lap, float lapTime)
    {
        if (_lastPersonalBest is { } prev && Teaching
            && _lapRuns.TryGetValue(prev.Lap, out var before) && _lapRuns.TryGetValue(lap, out var now))
        {
            var gain = now.Values
                .Where(r => r.Valid && before.ContainsKey(r.TurnNumber) && before[r.TurnNumber].Valid)
                .Select(r => (Run: r, Old: before[r.TurnNumber], Gain: before[r.TurnNumber].SegmentTime - r.SegmentTime))
                .OrderByDescending(x => x.Gain)
                .FirstOrDefault();
            if (gain.Run != null && gain.Gain >= 0.05f && _map!.TurnByNumber(gain.Run.TurnNumber) is { } turn)
            {
                var msg = new CoachMessage { Priority = 5, Topic = "tech-pb" };
                msg.Add("cc_pb_where", new TurnRef(turn, _map), new Seconds(gain.Gain));
                var why = CornerDiagnosis.Diagnose(new[] { gain.Old }, gain.Run, turn, _map);
                if (why.Count > 0) msg.Add(GainKey(why[0].Kind), DiagnosisArgs(why[0]));
                Enqueue(msg);
            }
        }
        _lastPersonalBest = (lap, lapTime);
    }

    // ═══════════════════════════════════════════════════════════════
    // Aftellen
    // ═══════════════════════════════════════════════════════════════

    private enum CueStep { Instruction, Count, Action }

    private sealed class CueItem
    {
        public required CueStep Step { get; init; }
        public CueWord Word { get; init; }
        /// <summary>Plek in de ronde waar het om draait (rempunt, insturen, gas).</summary>
        public required float EventDistance { get; init; }
        /// <summary>Zoveel seconden vóór dat punt moet het klinken.</summary>
        public required float Lead { get; init; }
        /// <summary>Hoort bij remmen (1), insturen (2) of gas (3); om over te slaan als je al bezig bent.</summary>
        public int Group { get; init; }
        public bool Done { get; set; }
    }

    private sealed class CuePlan
    {
        public required int Lap { get; init; }
        public required List<CueItem> Items { get; init; }
        public required CornerMeasure.Placement Placement { get; init; }
        public float LastCueTime { get; set; } = float.MinValue;
        public bool Started { get; set; }
    }

    private void RunCues(in CoachSample s)
    {
        if (_focus == null) { EndPlanIfDone(force: true); return; }
        var map = _map!;
        float u = _trace!.LatestU;
        float now = _clock;

        // Eerst uitleggen waar we aan werken, dan pas aftellen.
        if (!_focus.Announced) return;

        // Welke doorkomst van de focusbocht komt eraan?
        if (_plan == null || u > _plan.Placement.SegEnd)
        {
            EndPlanIfDone(force: true);
            _plan = null;
            int lap = (int)MathF.Floor(u / _trackLength);
            for (int l = lap; l <= lap + 1 && _plan == null; l++)
            {
                var p = CornerMeasure.Place(map, _focus.Turn, l);
                if (p.SegEnd > u && p.ApproachStart - u < 2000f)
                    _plan = BuildPlan(l, p);
            }
            if (_plan == null) return;
        }

        var plan = _plan;
        // Pits, gele vlag, naast de baan: dan geen woorden naar een rempunt dat je nu niet kunt halen.
        bool blocked = s.InPit || _yellow || s.OffTrack || s.Wide;
        bool liftPlan = _focus.Targets.BrakePoint == null && _focus.Targets.LiftPoint != null;
        float speed = Math.Max(s.Speed, 1f);
        float d = map.Normalize(u);

        foreach (var item in plan.Items)
        {
            if (item.Done) continue;

            float timeTo = TimeTo(item.EventDistance, d, speed, u);
            float latency = Options.AudioLatency + Math.Clamp(Options.CueShift, -CornerCoachOptions.CueShiftMost, CornerCoachOptions.CueShiftMost);
            float fireAt;
            if (item.Step == CueStep.Instruction)
                fireAt = item.Lead + _out.Estimate(_focus.Instruction) + 0.4f + latency;
            else
                fireAt = item.Lead + latency
                    + (item.Step == CueStep.Action && !HasCountBefore(plan, item) ? Options.ReactionLead : 0f);

            if (timeTo > fireAt) continue;
            item.Done = true;

            // Te laat voor dit woord: overslaan in plaats van te laat roepen.
            float late = fireAt - timeTo;
            if (late > (item.Step == CueStep.Instruction ? 0.6f : 0.35f)) continue;

            // Doet de coureur het al? Dan niet meer roepen. Bij gas los: wie al van het gas is, hoeft geen "lift" meer.
            if (item.Group == 1 && s.Brake >= 0.30f) continue;
            if (item.Group == 1 && liftPlan && s.Throttle < 0.5f) continue;
            if (item.Group == 2 && s.Steering * TurnInSteerSign() >= SteerThreshold()) continue;
            if (item.Group == 3 && s.Throttle >= 0.60f && s.Brake < 0.05f) continue;

            if (blocked) continue;

            if (!plan.Started)
            {
                // Een auto vlak voor je: je remt waar hij remt, niet waar je beste doorkomst remde. Dan niet aftellen.
                if (s.TrafficAhead)
                {
                    foreach (var it in plan.Items) it.Done = true;
                    _out.Log($"T{_focus.Turn.Number}: auto vlak voor je, geen aftellen");
                    break;
                }
                // Calm laps asked for: no countdown to the best run's brake point (they are to brake a bit earlier)
                if (HoldNewWork?.Invoke() == true)
                {
                    foreach (var it in plan.Items) it.Done = true;
                    _out.Log($"T{_focus.Turn.Number}: rustige ronden, geen aftellen");
                    break;
                }
                // The player's slider: this pass without Jack, and then without his feedback on it too
                if (LeaveOut?.Invoke() == true)
                {
                    foreach (var it in plan.Items) it.Done = true;
                    _out.Log($"T{_focus.Turn.Number}: no count-down this time (how often)");
                    break;
                }
                // Langzame ronde (afkoelen, verkeer)? Dan niet aftellen.
                float refSpeed = RefSpeedAt(d);
                if (refSpeed > 0 && speed < refSpeed * 0.7f)
                {
                    foreach (var it in plan.Items) it.Done = true;
                    _out.Log($"T{_focus.Turn.Number}: te langzaam ({speed * 3.6f:F0} vs {refSpeed * 3.6f:F0} km/h), geen aftellen");
                    break;
                }
                plan.Started = true;
                _countdownLap = plan.Lap;
                SetCueWindow(true);
            }

            if (now - plan.LastCueTime < Options.MinCueGap && item.Step == CueStep.Count) continue;
            plan.LastCueTime = now;

            if (item.Step == CueStep.Instruction)
            {
                _out.Say(_focus.Instruction);
                // The gear in the count-down MaxGearCues times at most (GearToSay): after that it goes for this corner
                if (_focus.Instruction.Phrases.Any(ph => ph.Key == "cc_instr_gear"))
                {
                    _gearLineLap = _trace?.LapIndex ?? _gearLineLap;
                    if (++_focus.GearCues >= MaxGearCues)
                    {
                        _focus.Instruction = BuildInstruction(_focus.Targets, _focus.GearCues);
                        _out.Prepare(_focus.Instruction);
                    }
                }
            }
            else _out.Cue(item.Word);
        }

        EndPlanIfDone(force: false);
    }

    private void EndPlanIfDone(bool force)
    {
        if (_plan != null && (force || _plan.Items.All(i => i.Done)))
        {
            if (_cueWindow)
            {
                // Nog even stil na het laatste woord, dan mag de rest weer.
                if (force || _clock - _plan.LastCueTime > 0.8f) SetCueWindow(false);
            }
        }
        else if (_plan == null && _cueWindow) SetCueWindow(false);
    }

    private static bool HasCountBefore(CuePlan plan, CueItem action) =>
        plan.Items.Any(i => i.Step == CueStep.Count && i.Group == action.Group);

    /// <summary>
    /// Welke kant het stuur op gaat bij het insturen in de beste doorkomst. Zo
    /// telt "al aan het sturen" alleen de goede kant op: in een chicane stuur je
    /// uit de vorige bocht nog de andere kant op.
    /// </summary>
    private float TurnInSteerSign()
    {
        var best = _focus!.Targets.Best;
        var w = best.Window;
        if (w == null || best.TurnIn is not float ti) return 1f;
        float startD = _map!.Normalize(w.StartU);
        int i = w.IndexAt(w.StartU + _map.Forward(startD, ti));
        float sum = 0;
        for (int j = i; j < Math.Min(w.Count, i + 10); j++) sum += w.Steering[j];
        return sum >= 0 ? 1f : -1f;
    }

    private float SteerThreshold()
    {
        var best = _focus!.Targets.Best;
        var w = best.Window;
        if (w == null || best.TurnIn == null) return 0.1f;
        float peak = 0;
        for (int i = 0; i < w.Count; i++) peak = Math.Max(peak, MathF.Abs(w.Steering[i]));
        return Math.Max(0.05f, peak * 0.35f);
    }

    private CuePlan? BuildPlan(int lap, CornerMeasure.Placement placement)
    {
        var t = _focus!.Targets;
        var best = t.Best;
        var items = new List<CueItem>();

        // Tijd van het ene punt naar het andere in de beste doorkomst: bepaalt
        // hoeveel tellen er tussen passen.
        float? RefT(float? dist) => dist is float d0 ? RefTime(d0) : null;

        float? tBrake = RefT(t.BrakePoint);
        float? tLift = RefT(t.LiftPoint);
        float? tTurn = RefT(t.TurnIn);
        float? tPower = RefT(t.ThrottleOn);

        float firstDist;
        if (t.BrakePoint is float bp)
        {
            firstDist = bp;
            items.Add(new CueItem { Step = CueStep.Instruction, EventDistance = bp, Lead = 3 * Options.BrakeCountSpacing, Group = 0 });
            items.Add(Count(CueWord.Three, bp, 3 * Options.BrakeCountSpacing, 1));
            items.Add(Count(CueWord.Two, bp, 2 * Options.BrakeCountSpacing, 1));
            items.Add(Count(CueWord.One, bp, 1 * Options.BrakeCountSpacing, 1));
            items.Add(new CueItem { Step = CueStep.Action, Word = CueWord.Brake, EventDistance = bp, Lead = 0, Group = 1 });
            AddQuick(CueWord.TurnIn, t.TurnIn, tTurn, tBrake, 2);
            // In een chicane is het gas na het eerste deel maar een tikje op weg naar het volgende: geen "Power!" daar.
            if (!_focus.IsGroup) AddQuick(CueWord.Power, t.ThrottleOn, tPower, tTurn ?? tBrake, 3);
        }
        else if (t.LiftPoint is float lp)
        {
            firstDist = lp;
            items.Add(new CueItem { Step = CueStep.Instruction, EventDistance = lp, Lead = 2 * Options.QuickCountSpacing, Group = 0 });
            items.Add(Count(CueWord.Two, lp, 2 * Options.QuickCountSpacing, 1));
            items.Add(Count(CueWord.One, lp, 1 * Options.QuickCountSpacing, 1));
            items.Add(new CueItem { Step = CueStep.Action, Word = CueWord.Lift, EventDistance = lp, Lead = 0, Group = 1 });
            if (!_focus.IsGroup) AddQuick(CueWord.Power, t.ThrottleOn, tPower, tLift, 3);
        }
        else if (t.Linked)
        {
            // Vast aan de vorige bocht: geen rempunt, wel insturen en gas.
            float first = t.TurnIn ?? _focus.Turn.Start;
            firstDist = first;
            items.Add(new CueItem { Step = CueStep.Instruction, EventDistance = first, Lead = 1.5f, Group = 0 });
            if (t.TurnIn is float ti)
                items.Add(new CueItem { Step = CueStep.Action, Word = CueWord.TurnIn, EventDistance = ti, Lead = 0, Group = 2 });
            if (!_focus.IsGroup) AddQuick(CueWord.Power, t.ThrottleOn, tPower, tTurn, 3);
        }
        else
        {
            float start = _focus.Turn.Start;
            firstDist = start;
            items.Add(new CueItem { Step = CueStep.Instruction, EventDistance = start, Lead = 1.0f, Group = 0 });
            items.Add(new CueItem { Step = CueStep.Action, Word = CueWord.Flat, EventDistance = start, Lead = 0.5f, Group = 0 });
        }

        _ = firstDist;
        return new CuePlan { Lap = lap, Items = items, Placement = placement };

        CueItem Count(CueWord word, float dist, float lead, int group) =>
            new() { Step = CueStep.Count, Word = word, EventDistance = dist, Lead = lead, Group = group };

        // Tellen naar insturen of gas, zoveel als er tussen past na het vorige woord.
        void AddQuick(CueWord action, float? dist, float? tEvent, float? tPrevious, int group)
        {
            if (dist is not float d) return;
            float room = tEvent is float te && tPrevious is float tp ? te - tp : 0f;
            // Het vorige woord moet uitgesproken zijn voor de eerste tel.
            float usable = room - Options.MinCueGap;
            int counts = 0;
            if (usable >= 2 * Options.QuickCountSpacing) counts = 2;
            else if (usable >= Options.QuickCountSpacing) counts = 1;
            if (counts >= 2) items.Add(Count(CueWord.Two, d, 2 * Options.QuickCountSpacing, group));
            if (counts >= 1) items.Add(Count(CueWord.One, d, Options.QuickCountSpacing, group));
            if (room > 0 && room < Options.MinCueGap && group != 1)
                return; // valt samen met het vorige woord: niet ook nog roepen
            items.Add(new CueItem { Step = CueStep.Action, Word = action, EventDistance = d, Lead = 0, Group = group });
        }
    }

    /// <summary>Tijd in de beste doorkomst op plek d (s), of null als die daar niet komt.</summary>
    private float? RefTime(float d)
    {
        var w = _focus?.Targets.Best.Window;
        if (w == null) return null;
        float startD = _map!.Normalize(w.StartU);
        float ahead = _map.Forward(startD, d);
        float u = w.StartU + ahead;
        if (!w.Contains(u)) return null;
        return w.TimeAt(u);
    }

    private float RefSpeedAt(float d)
    {
        var w = _focus?.Targets.Best.Window;
        if (w == null) return 0;
        float startD = _map!.Normalize(w.StartU);
        float u = w.StartU + _map.Forward(startD, d);
        return w.Contains(u) ? w.Speed[w.IndexAt(u)] : 0;
    }

    /// <summary>
    /// Hoeveel seconden tot je bij <paramref name="eventD"/> bent. Binnen het
    /// stuk van je beste doorkomst gaat dat met de tijden van die doorkomst
    /// (die weet dat je gaat remmen), gecorrigeerd voor hoeveel harder of
    /// zachter je nu gaat. Daarbuiten: afstand gedeeld door snelheid.
    /// </summary>
    private float TimeTo(float eventD, float nowD, float speed, float u)
    {
        var map = _map!;
        float ahead = map.Forward(nowD, eventD);
        // Ahead or already past: from the pass the plan is for (unrolled), not from half a lap. The plan is made up to 2000 m
        // before the corner, more than half of Laguna Seca's 3.6 km, and every word of the count-down was taken as long past
        // and skipped: in the practice of 21 October, replayed on 23 October, Andretti Hairpin was counted down on 2 laps of
        // 20, and the last two corners never.
        if (_plan != null)
        {
            float apexU = _plan.Placement.Apex;
            float eventU = apexU + map.Forward(map.Normalize(apexU), eventD);
            if (eventU - apexU > _trackLength / 2) eventU -= _trackLength;   // before the apex (brake point, turn-in)
            if (eventU < u) return -(u - eventU) / speed;
            ahead = eventU - u;
        }
        else if (ahead > _trackLength / 2) return -(map.TrackLength - ahead) / speed;

        var w = _focus!.Targets.Best.Window;
        float? tEvent = RefTime(eventD);
        if (w == null || tEvent == null) return ahead / speed;

        float? tNow = RefTime(nowD);
        if (tNow is float tn && tn <= tEvent)
        {
            float refSpeed = Math.Max(1f, RefSpeedAt(nowD));
            float ratio = Math.Clamp(refSpeed / speed, 0.6f, 1.6f);
            return (tEvent.Value - tn) * ratio;
        }

        // Nog voor het stuk van de beste doorkomst: eerst tot het begin rijden.
        float startD = map.Normalize(w.StartU);
        float toStart = map.Forward(nowD, startD);
        if (toStart > ahead) return ahead / speed;
        return toStart / speed + (tEvent.Value - w.Time[0]);
    }

    private void SetCueWindow(bool active)
    {
        if (_cueWindow == active) return;
        _cueWindow = active;
        _out.CueWindow(active);
    }

    // ═══════════════════════════════════════════════════════════════
    // Spreken: niet door het aftellen heen
    // ═══════════════════════════════════════════════════════════════

    private void FlushSpeech(in CoachSample s)
    {
        float now = _clock;

        // Verlopen berichten weg: na een minuut is het geen nieuws meer, terugkoppeling op een bocht na een halve.
        foreach (var m in _pending.Where(m => now - _pendingSince.GetValueOrDefault(m.Id, now) > SpeechLife(m)).ToList())
        {
            _pending.Remove(m);
            _out.Log($"niet gezegd (te lang gewacht): {m.Topic} {string.Join(" ", m.Phrases.Select(p => p.Key))}");
            if (_focus != null && m.Id == _focus.IntroId) _focus.Announced = true;
        }
        if (_pending.Count == 0 || _cueWindow || now < _speechBusyUntil) return;

        // Een andere coach praat (of staat in de rij): wachten tot het stil is, dan meteen. Achteraan in de rij kwam Jack
        // 7 tot 23 seconden te laat met "Same again. You braked 20 metres late", al bij de volgende bocht (Spa, 1 oktober).
        // Hooguit acht seconden: daarna gaat hij toch in de rij (met de bocht erbij), anders zwijgt hij als de rij vastzit.
        float oldest = _pending.Min(m => _pendingSince.GetValueOrDefault(m.Id, now));
        if (_out.Busy && now - oldest < 8f) return;

        // Niet midden in een remzone of een bocht beginnen te praten; dat kan
        // wachten tot het volgende rechte stuk.
        if (s.Speed > 10f && (s.Brake >= 0.30f || MathF.Abs(s.Steering) >= 0.20f)) return;

        // Na het aftellen eerst de terugkoppeling op die bocht, niets ertussen.
        if (_plan is { Started: true } && _trace!.LatestU < _plan.Placement.SegEnd + 10f) return;

        var ready = _pending
            .Where(m => now - _pendingSince.GetValueOrDefault(m.Id, now) >= m.Delay)
            .OrderByDescending(m => m.Priority).ThenBy(m => m.Id).ToList();
        if (ready.Count == 0) return;

        // Komt het aftellen eraan? Dan moet een zin uitgesproken zijn voor het begint.
        float countdownIn = float.PositiveInfinity;
        if (Teaching && _plan != null && _focus != null && !_plan.Started)
        {
            var first = _plan.Items.FirstOrDefault(i => !i.Done);
            if (first != null)
            {
                float speed = Math.Max(s.Speed, 1f);
                float timeTo = TimeTo(first.EventDistance, _map!.Normalize(_trace!.LatestU), speed, _trace.LatestU);
                countdownIn = timeTo - first.Lead - _out.Estimate(_focus.Instruction) - 0.5f;
            }
        }
        bool BeforeCountdown(float seconds) => !(countdownIn < seconds + 1.0f && countdownIn > -2f);

        // The line to say: the one first in the queue when there is room for it (SpeechRoom). When there is not, a line further
        // back that has room goes first: a word of praise fits a short straight that the long line ahead of it is waiting to
        // outgrow, and waiting behind it, it would die in the queue.
        CoachMessage? next = null;
        float duration = 0, waited = 0;
        for (int i = 0; i < ready.Count && next == null; i++)
        {
            var candidate = ready[i];
            float candidateWaited = now - _pendingSince.GetValueOrDefault(candidate.Id, now);
            // Heeft het even geduurd, en noemt de tekst de bocht niet? Dan komt de bocht ervoor ("Turn 17: ..."): reken die mee.
            bool named = candidate.About is TurnRef && candidateWaited > 4f && !candidate.Phrases.Any(p => p.Args.Any(a => a is TurnRef));
            float seconds = _out.Estimate(candidate) + (named ? 1.2f : 0f);
            if (i == 0 && !BeforeCountdown(seconds)) return;      // the head of the queue waits for the count-down, and the rest with it
            if (!BeforeCountdown(seconds)) continue;
            if (SpeechRoom(candidate, seconds, candidateWaited, s))
                (next, duration, waited) = (candidate, seconds, candidateWaited);
        }
        if (next == null) return;

        if (next.About is TurnRef about && waited > 4f && !next.Phrases.Any(p => p.Args.Any(a => a is TurnRef)))
        {
            // Een nieuw bericht (de tekst van het oude ligt al vast), op dezelfde plek in de rij.
            var named = new CoachMessage { Priority = next.Priority, Topic = next.Topic, MaxDelay = next.MaxDelay };
            named.Add("cc_fb_about", about);
            named.Phrases.AddRange(next.Phrases);
            _pending.Remove(next);
            _pendingSince.Remove(next.Id);
            _pending.Add(named);
            _pendingSince[named.Id] = now - waited;
            next = named;
            duration = _out.Estimate(next);
        }

        _pending.Remove(next);
        _pendingSince.Remove(next.Id);
        _speechBusyUntil = now + duration + 0.4f;
        if (_focus != null && next.Id == _focus.IntroId) _focus.Announced = true;
        _out.Say(next);
    }

    // ═══════════════════════════════════════════════════════════════
    // Room to speak: a line on the straight it fits on (10 November 2026)
    // ═══════════════════════════════════════════════════════════════

    /// <summary>Lines of this priority and up are said when they come (the instruction before a count-down, a race call).</summary>
    private const int SpeechRoomExempt = 7;
    /// <summary>While it has patience, a line does not start closer than this (s) before the next braking or turn-in point.</summary>
    private const float SpeechRoomLeast = 2f;
    /// <summary>A stretch this share of the best one still to come is good enough: no need to wait for the best.</summary>
    private const float SpeechRoomBestShare = 0.85f;
    /// <summary>After this share of its life in the queue a line no longer waits for a good place.</summary>
    private const float SpeechRoomPatience = 0.6f;
    /// <summary>
    /// What Jack is going to work on has to be heard before the count-down for it starts: it waits a quarter of its life for
    /// a good place, not most of it.
    /// </summary>
    private const float SpeechRoomFocusPatience = 0.25f;

    /// <summary>
    /// May this line start now? While it has patience: when it is over before the driver next has to work (brake, lift or
    /// turn in, from his best passes on the corner map), or when no better stretch is coming while it can still be said (a
    /// line too long for any straight starts where the most of it is heard in peace), and then not within two seconds of the
    /// next braking or turn-in point. After its patience it starts as it always did: whenever the driver is not on the brakes
    /// or turning at that moment (FlushSpeech), so a lap without a straight to speak of (Zandvoort: one run of corners from
    /// turn 1 to turn 11) loses no line it used to get.
    ///
    /// Before this Jack only held his tongue while the driver was on the brakes or turning at that moment. Replayed on eight of
    /// the owner's practices (10 November 2026): his lines take 11 seconds on average, 65 to 89% of them ran into a braking
    /// zone, and 23 to 54% of his speaking time was heard while the driver braked or turned.
    /// </summary>
    private bool SpeechRoom(CoachMessage message, float duration, float waited, in CoachSample s)
    {
        if (message.Timed || message.Priority >= SpeechRoomExempt || _map == null || _map.Provisional || _trace == null) return true;
        float life = SpeechLife(message);
        float patience = (message.Topic == "tech-focus" ? SpeechRoomFocusPatience : SpeechRoomPatience) * life;
        if (waited >= patience) return true;                                 // waited long enough: as before
        float speed = Math.Max(s.Speed, 5f);
        float here = _map.Normalize(_trace.LatestU);
        // How far the line can still travel while it has patience, at the pace of the lap
        float pace = _lapEstimate > 0 ? _trackLength / _lapEstimate : speed;
        float ahead = MetresToNextWork(here, (patience - waited) * pace, out float bestToCome);
        if (float.IsPositiveInfinity(ahead)) return true;
        if (ahead < SpeechRoomLeast * speed) return false;
        if (ahead >= (duration + 0.5f) * speed) return true;                 // it fits
        return ahead >= SpeechRoomBestShare * bestToCome;                    // nothing better comes in time
    }

    /// <summary>
    /// How long a line may wait in the queue before it is no longer worth saying (s). Feedback on a corner 45 seconds (it was
    /// 30, and said at once; now it may wait for the straight after a run of corners, and when it waited Jack names the corner
    /// first); other lines a minute, or what they ask for themselves (the lap's overview, the car's limit and what other
    /// drivers find hard are as true two minutes later, and can wait for the long straight).
    /// </summary>
    private static float SpeechLife(CoachMessage message) =>
        message.Topic == "tech-feedback" ? 45f : message.Topic == CornerTalkTopic ? Math.Min(CornerTalkLife, message.MaxDelay)
        : Math.Max(60f, message.MaxDelay);

    /// <summary>
    /// Metres from <paramref name="lapDistance"/> to where the driver next has to work: the brake, lift or turn-in point of
    /// his best pass of the next corner (the corner's start without one); 0 inside a corner; infinity without corners.
    /// <paramref name="bestToCome"/>: the longest stretch without such work that begins within <paramref name="reach"/> metres
    /// from here (from a corner's end to the next point of work), 0 when none does.
    /// </summary>
    private float MetresToNextWork(float lapDistance, float reach, out float bestToCome)
    {
        bestToCome = 0f;
        var map = _map!;
        if (map.Turns.Count == 0) return float.PositiveInfinity;
        float nearest = float.PositiveInfinity;
        bool inside = false;
        var starts = new float[map.Turns.Count];
        for (int i = 0; i < map.Turns.Count; i++)
        {
            var turn = map.Turns[i];
            starts[i] = WorkStart(turn);
            if (map.Forward(starts[i], lapDistance) <= map.Forward(starts[i], turn.End)) inside = true;
            nearest = Math.Min(nearest, map.Forward(lapDistance, starts[i]));
        }
        for (int i = 0; i < map.Turns.Count; i++)
        {
            if (map.Forward(lapDistance, map.Turns[i].End) > reach) continue;   // this corner's end is not reached in time
            // from this corner's end to the nearest point of work after it
            float quiet = float.PositiveInfinity;
            for (int j = 0; j < map.Turns.Count; j++)
                if (j != i || map.Turns.Count == 1) quiet = Math.Min(quiet, map.Forward(map.Turns[i].End, starts[j]));
            if (!float.IsPositiveInfinity(quiet)) bestToCome = Math.Max(bestToCome, quiet);
        }
        return inside ? 0f : nearest;
    }

    /// <summary>Where the work for a corner begins: the earliest of the best pass's brake, lift and turn-in points, else the corner's start.</summary>
    private float WorkStart(TrackTurn turn)
    {
        var map = _map!;
        float start = turn.Start, back = map.Forward(turn.Start, turn.Apex);
        if (!_best.TryGetValue(turn.Number, out var best)) return start;
        foreach (float? point in new[] { best.BrakePoint, best.LiftPoint, best.TurnIn })
        {
            if (point is not float p) continue;
            float before = map.Forward(p, turn.Apex);
            if (before > back && before < 600f) { back = before; start = p; }   // further before the apex, within reason
        }
        return start;
    }
}
