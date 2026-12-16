namespace PitCrewSharp.Core.Coaching;

/// <summary>Een auto in het veld, zoals de telemetrie hem geeft. Klasse leeg: onbekend (één klasse).</summary>
public readonly record struct RaceCar(string Name, int Position, float LapDistance, bool InPit, bool IsPlayer, string CarClass = "");

/// <summary>
/// Jack in de race: tactiek en aanmoediging in plaats van aftellen.
///
/// Hij meet per bocht hoe lang de auto voor je en die achter je erover doen,
/// op dezelfde vakken als de bochtcoach (van net voor het rempunt tot het
/// volgende rempunt). Zo weet hij waar jij sneller bent dan je voorganger -
/// daar zet je een inhaalactie op, in het rempunt daarna - en waar je
/// achtervolger sneller is: daar moet je verdedigen.
///
/// Verder: de start, rust na de eerste ronden, de snelste ronde van je race,
/// constant rijden, de laatste ronden, en na een fout even de kop erbij. Als je
/// vrij rijdt (niemand binnen een paar seconden) geeft hij af en toe een korte
/// techniektip over de bocht waar je nog de meeste tijd laat liggen.
///
/// Multiclass: je tegenstanders (voor, achter, posities) zijn de auto's van je
/// eigen klasse. Auto's van een andere klasse zijn verkeer: Jack zegt het als je
/// snel op langzamer verkeer inloopt, en als er sneller verkeer van achteren komt.
/// </summary>
public sealed class RaceTactics
{
    private readonly CornerCoach _coach;

    // Per auto: waar hij was, en wanneer hij welke vakgrens voor het laatst passeerde.
    private sealed class CarTimer
    {
        public float LastDistance = float.NaN;
        public float LastTime;
        public readonly Dictionary<int, float> Crossed = new();
        public readonly Dictionary<int, List<float>> SegmentTimes = new();
    }

    private readonly Dictionary<string, CarTimer> _timers = new();
    private TrackCornerMap? _timersMap;
    private float _now;

    private bool _startSaid, _settledSaid, _formationSaid, _halfwaySaid;
    private int _markSaid = int.MaxValue;
    private int _lapsDone;
    private float _raceBestLap = float.MaxValue;
    private readonly List<float> _lapTimes = new();
    private int _consistentSaidLap = -100;
    private int _cleanAirSaidLap = -100;
    private float _lastMistake = -1000;

    private string? _aheadName, _behindName;
    private readonly Dictionary<string, List<(int Lap, float Gap)>> _gapHistory = new();
    private readonly Dictionary<string, int> _saidLap = new();
    private readonly HashSet<string> _pullingAwaySaid = new();
    private readonly HashSet<string> _underPressureFrom = new();
    private int _lastPosition;
    private float _lastPositionMessage = -1000;
    private float _lastPlainPraise = -1000f;
    private const float PlainPraiseSeconds = 90f;
    private int _pendingPosition;
    private float _pendingSince;
    private float _yellowAt = -1000;
    private readonly HashSet<string> _aheadAtStable = new();

    /// <summary>
    /// Why the cars the player just passed lost their place: "pit", "contact", "incident", "slow", "battle" or null (a clean
    /// pass), from their speed and incidents (ParticipantTracker.WhyLostPlaces). Null: every place is praised as a move.
    /// </summary>
    public Func<IReadOnlyList<string>, string?>? WhyPassed { get; set; }

    /// <summary>While true no clean-air tip is offered: the player has just been asked to calm down (90% laps, a ragged
    /// lap). "You are overdriving" and "carry 20 km/h more through the apex" in one breath, Kansai replay of 17 Oct.</summary>
    public Func<bool>? HoldTips { get; set; }

    /// <summary>True while Max calls the faster cars coming from behind: Jack leaves them to him. In the Laguna Seca race of
    /// 21 October every faster LMDh and GT4 was called twice, Max ("Faster LMDh coming behind") and 14 to 60 s later Jack
    /// ("Faster LMDh traffic coming, 1.6 seconds behind and 16.5 seconds a lap quicker").</summary>
    public Func<bool>? FasterBehindBySpotter { get; set; }

    /// <summary>A new position counts once it is held this long: a place gained and given back (under yellow) is no move.</summary>
    private const float PositionHoldSeconds = 3f;
    /// <summary>A place gained within this time of a yellow flag is not praised: it may have to go back.</summary>
    private const float YellowPassSeconds = 10f;
    private float _lastTrafficCheck = -1000;

    // Verkeer van een andere klasse: pas iets zeggen bij een echt klasseverschil in tempo, en op tijd
    // om er een plan voor te maken (niet als hij al in je spiegel zit of je al achter hem hangt).
    private const float TrafficPaceDelta = 1.0f;     // s per ronde
    private const float TrafficAheadMin = 2.0f, TrafficAheadMax = 10.0f;
    private const float FasterBehindMax = 6.0f;

    public RaceTactics(CornerCoach coach)
    {
        _coach = coach;
        _coach.Incident += OnIncident;
    }

    /// <summary>The laps to go for a driver who has completed this many, and whether that is certain (RaceCountdown); null: unknown.</summary>
    public Func<int, (int Laps, bool Sure)?>? LapsToGo { get; set; }

    public void StartSession()
    {
        _timers.Clear();
        _startSaid = _settledSaid = _formationSaid = _halfwaySaid = false;
        _markSaid = int.MaxValue;
        _lapsDone = 0;
        _raceBestLap = float.MaxValue;
        _lapTimes.Clear();
        _consistentSaidLap = -100;
        _cleanAirSaidLap = -100;
        _lastMistake = -1000;
        _aheadName = _behindName = null;
        _gapHistory.Clear();
        _saidLap.Clear();
        _pullingAwaySaid.Clear();
        _underPressureFrom.Clear();
        _lastPosition = 0;
        _lastPositionMessage = -1000;
        _lastPlainPraise = -1000f;
        _pendingPosition = 0;
        _aheadAtStable.Clear();
        _yellowAt = -1000;
        _lastTrafficCheck = -1000;
        _trafficNearAt = -1000;
        _playerDistance = float.NaN;
    }

    private TrackCornerMap? Map => _coach.Map;
    private bool Active => _coach.Mode == CoachMode.Race && Map != null && !_coach.RaceOver;

    /// <summary>Opstelronde: banden en remmen op temperatuur.</summary>
    public void OnFormationLap()
    {
        if (_formationSaid || _coach.Mode != CoachMode.Race) return;
        _formationSaid = true;
        _coach.Enqueue(new CoachMessage { Priority = 4, Topic = "race-start" }.Add("rc_formation"));
    }

    /// <summary>Vlak voor of bij de start.</summary>
    public void OnRaceStart()
    {
        if (_startSaid || _coach.Mode != CoachMode.Race) return;
        _startSaid = true;
        _coach.Enqueue(new CoachMessage { Priority = 4, Topic = "race-start" }.Add("rc_start"));
    }

    /// <summary>Elk meetmoment: de posities van alle auto's.</summary>
    /// <param name="yellow">A yellow or double yellow flag is out for the player.</param>
    public void Update(float now, int playerPosition, IReadOnlyList<RaceCar> cars, bool yellow = false)
    {
        if (!Active) return;
        _now = now;
        if (yellow) _yellowAt = now;
        var map = Map!;
        // A new corner map in the session (the provisional one replaced by the saved or a rebuilt one, other corners): the
        // segment times are per corner index of the old one. Bug report #3 (10 Oct 2026): an index past the new map's end
        // crashed the app at the lap line.
        if (!ReferenceEquals(map, _timersMap))
        {
            _timers.Clear();
            _timersMap = map;
        }

        foreach (var car in cars)
        {
            if (string.IsNullOrEmpty(car.Name)) continue;
            if (!_timers.TryGetValue(car.Name, out var timer))
                _timers[car.Name] = timer = new CarTimer();
            Track(timer, car, map);
        }

        // The car marked as the player, not the game's player name: in LMU that comes from the profile
        // and need not match the name on the car.
        var me = cars.FirstOrDefault(c => c.IsPlayer);
        if (string.IsNullOrEmpty(me.Name) && playerPosition > 0) me = cars.FirstOrDefault(c => c.Position == playerPosition);
        if (!string.IsNullOrEmpty(me.Name)) _playerName = me.Name;
        string myClass = me.CarClass ?? "";

        if (playerPosition > 0)
        {
            // Your rivals are your own class. In a multiclass race the overall order mixes the classes:
            // passing a slower class is not a position gained, and a faster class lapping you is not one lost.
            var rivals = cars.Where(c => c.Name != me.Name && c.Position > 0 && SameClass(c, myClass)).ToList();
            _aheadName = rivals.Where(c => c.Position < playerPosition && !c.InPit).OrderByDescending(c => c.Position).FirstOrDefault().Name;
            _behindName = rivals.Where(c => c.Position > playerPosition && !c.InPit).OrderBy(c => c.Position).FirstOrDefault().Name;
            int classPosition = 1 + rivals.Count(c => c.Position < playerPosition);

            // A change counts once it is held (Speedland, 9 October: P5 to P3 under double yellow, given back two seconds
            // later, and Jack still said "Great move! Now build a gap").
            if (classPosition == _lastPosition || _lastPosition == 0)
            {
                _pendingPosition = 0;
                _lastPosition = classPosition;
                _aheadAtStable.Clear();
                foreach (var c in rivals) if (c.Position < playerPosition) _aheadAtStable.Add(c.Name);
            }
            else if (classPosition != _pendingPosition)
            {
                _pendingPosition = classPosition;
                _pendingSince = now;
            }
            else if (now - _pendingSince >= PositionHoldSeconds)
            {
                bool gained = classPosition < _lastPosition;
                bool underYellow = now - _yellowAt < YellowPassSeconds + PositionHoldSeconds;
                if (now - _lastPositionMessage > 20f && !(gained && underYellow))
                {
                    _lastPositionMessage = now;
                    // After Fred: he calls the move, then Jack has a word on the radio (both at once made Fred late).
                    var gainedLine = gained ? GainedLine(rivals, playerPosition) : null;
                    // The plain "Great move! Now build a gap" at most every 90 s: from the back of the grid it came for every
                    // pass, 20 s apart, from two variants (coaching.log: 134 times). Fred calls each move anyway; a place
                    // from a car that pitted or spun, or one won after a fight, is still said every time.
                    if (gainedLine is { Key: "rc_position_gained" } && now - _lastPlainPraise < PlainPraiseSeconds)
                        gainedLine = null;
                    else if (gainedLine is { Key: "rc_position_gained" })
                        _lastPlainPraise = now;
                    if (gainedLine != null)
                        _coach.Enqueue(new CoachMessage { Priority = 4, Topic = "race-position", Delay = 3f }.Add(gainedLine.Key, gainedLine.Args));
                    else if (_aheadName != null)
                        _coach.Enqueue(new CoachMessage { Priority = 4, Topic = "race-position", Delay = 3f }.Add("rc_position_lost", Spoken(_aheadName)));
                }
                _pendingPosition = 0;
                _lastPosition = classPosition;
                _aheadAtStable.Clear();
                foreach (var c in rivals) if (c.Position < playerPosition) _aheadAtStable.Add(c.Name);
            }
        }

        Traffic(cars, me, myClass);
        BeforeTheCorner(me);
    }

    private float _playerDistance = float.NaN;
    /// <summary>The cue comes this far past the apex of the corner before the one where you are quicker (m): out of that corner,
    /// before the braking for the next.</summary>
    private const float CueAfterApex = 15f;
    /// <summary>Following this close (s) the attack is worth a word before the corner; the car behind this close, the defence.</summary>
    private const float AttackGap = 1.2f, DefendGap = 1.0f;
    /// <summary>Quicker (or slower) through a corner by at least this much (s, the last passes on average) to say so.</summary>
    private const float CornerEdge = 0.08f;

    /// <summary>
    /// The attack and the defence as you come to the corner where it happens, not at the lap line. The owner after RaceRoom Imola
    /// (28 Oct 2026): "Jack's corner coaching does not make use of relative speed enough"; in that race Jack had nothing to say
    /// about the cars around: with other cars near, every corner pass was traffic and did not count, and the attack ("you are
    /// faster through turn 4, look for a move into turn 5") came only on the line, at under a second, once in three laps: never
    /// in ten laps of following and being followed. Now it comes out of the corner before the one where you are quicker than the
    /// car ahead (or the car behind is quicker than you), from what both of you did there the last laps: the next exit is the one
    /// to nail, or the inside to cover.
    /// </summary>
    private void BeforeTheCorner(RaceCar me)
    {
        float before = _playerDistance;
        _playerDistance = me.InPit ? float.NaN : me.LapDistance;
        if (float.IsNaN(before) || float.IsNaN(_playerDistance) || string.IsNullOrEmpty(_playerName)) return;
        var map = Map!;
        float moved = map.Forward(before, _playerDistance);
        if (moved <= 0.01f || moved > 200f) return;
        bool Crossed(TrackTurn turn) { float to = map.Forward(before, turn.Apex + CueAfterApex); return to > 0 && to <= moved; }

        if (_aheadName != null && GapTo(_aheadName, otherAhead: true) is float ga && ga <= AttackGap && SaidAgo("attack:" + _aheadName) >= 2)
        {
            var gain = Compare(_aheadName).Where(x => x.Gain >= CornerEdge).OrderByDescending(x => x.Gain).FirstOrDefault();
            if (gain.Turn != null && NextBrakingZone(gain.Turn) is { } pass && Crossed(map.Previous(gain.Turn)))
            {
                Say("attack:" + _aheadName, new CoachMessage { Priority = 5, Topic = "race-attack", MaxDelay = 5 }
                    .Add("rc_attack", Spoken(_aheadName), new TurnRef(gain.Turn, map, Short: true), new TurnRef(pass, map, Short: true)));
                return;
            }
        }
        if (_behindName != null && GapTo(_behindName, otherAhead: false) is float gb && gb <= DefendGap && SaidAgo("defend:" + _behindName) >= 2)
        {
            var theirs = Compare(_behindName).Where(x => x.Gain <= -CornerEdge).OrderBy(x => x.Gain).FirstOrDefault();
            if (theirs.Turn != null && NextBrakingZone(theirs.Turn) is { } defend && Crossed(map.Previous(theirs.Turn)))
            {
                _underPressureFrom.Add(_behindName);
                Say("defend:" + _behindName, new CoachMessage { Priority = 5, Topic = "race-defend", MaxDelay = 5 }
                    .Add("rc_defend", Spoken(_behindName), new Seconds(gb), new TurnRef(theirs.Turn, map, Short: true),
                        new TurnRef(defend, map, Short: true)));
            }
        }
    }

    /// <summary>
    /// The line for places gained, by how they were gained: a fight won is praised as one, a place from a car that spun,
    /// crashed, slowed or pitted in front is not "Great move!" (LMU Spa, 9 October 2026), and a pass with contact gets a
    /// word of caution.
    /// </summary>
    private CoachPhrase GainedLine(List<RaceCar> rivals, int playerPosition)
    {
        var passed = rivals.Where(c => _aheadAtStable.Contains(c.Name) && c.Position > playerPosition).Select(c => c.Name).ToList();
        string? why = passed.Count > 0 ? WhyPassed?.Invoke(passed) : null;
        string name = passed.Count > 0 ? Spoken(passed[0]) : "";
        return why switch
        {
            "pit" when name.Length > 0 => new CoachPhrase("rc_position_pit", name),
            "incident" or "slow" when name.Length > 0 => new CoachPhrase("rc_position_gift", name),
            "contact" when name.Length > 0 => new CoachPhrase("rc_position_contact", name),
            "battle" when name.Length > 0 => new CoachPhrase("rc_position_battle", name),
            _ => new CoachPhrase("rc_position_gained"),
        };
    }

    private static bool SameClass(RaceCar car, string myClass) =>
        myClass.Length == 0 || string.IsNullOrEmpty(car.CarClass) || car.CarClass == myClass;

    /// <summary>A class name as it is spoken: "GT3_Gen2" → "GT3 Gen2".</summary>
    private static string SpokenClass(string carClass) => carClass.Replace('_', ' ').Trim();

    /// <summary>
    /// Cars of another class. Closing fast on a slower class: say so while there is still time to plan
    /// where to pass (the 0.8.2 review: "not telling me that I'm catching them at 10 s per lap"). A faster
    /// class coming up behind: say so before it is in the mirrors. Once per car, at most one of each per lap.
    /// </summary>
    private void Traffic(IReadOnlyList<RaceCar> cars, RaceCar me, string myClass)
    {
        if (myClass.Length == 0 || string.IsNullOrEmpty(me.Name) || me.InPit || _now - _lastTrafficCheck < 2f) return;
        _lastTrafficCheck = _now;
        var map = Map!;

        (RaceCar Car, float Gap, float Pace)? slower = null, faster = null;
        foreach (var car in cars)
        {
            if (car.Name == me.Name || car.InPit || SameClass(car, myClass) || string.IsNullOrEmpty(car.Name)) continue;
            bool ahead = map.Delta(me.LapDistance, car.LapDistance) > 0;
            if (GapTo(car.Name, ahead) is not float gap) continue;
            if (gap <= 2.5f) _trafficNearAt = _now;
            if (PaceDelta(car.Name) is not float pace) continue;

            if (ahead && pace >= TrafficPaceDelta && gap is >= TrafficAheadMin and <= TrafficAheadMax
                && (slower == null || gap < slower.Value.Gap))
                slower = (car, gap, pace);
            else if (!ahead && pace <= -TrafficPaceDelta && gap <= FasterBehindMax
                && (faster == null || gap < faster.Value.Gap))
                faster = (car, gap, -pace);
        }

        if (slower is { } s && SaidAgo("slower:" + s.Car.Name) >= 5 && SaidAgo("slower") >= 1)
        {
            _saidLap["slower"] = _lapsDone;
            Say("slower:" + s.Car.Name, new CoachMessage { Priority = 4, Topic = "race-traffic" }
                .Add("rc_traffic_slower", SpokenClass(s.Car.CarClass), new Seconds(s.Gap), new Seconds(s.Pace)));
        }
        if (faster is { } f && FasterBehindBySpotter?.Invoke() != true && SaidAgo("faster:" + f.Car.Name) >= 5 && SaidAgo("faster") >= 1)
        {
            _saidLap["faster"] = _lapsDone;
            Say("faster:" + f.Car.Name, new CoachMessage { Priority = 4, Topic = "race-traffic-behind" }
                .Add("rc_traffic_faster", SpokenClass(f.Car.CarClass), new Seconds(f.Gap), new Seconds(f.Pace)));
        }
    }

    // The last time a car of another class was within a few seconds: no "clean air" tips in traffic.
    private float _trafficNearAt = -1000;

    /// <summary>
    /// How much quicker than the other car you are per lap (negative: slower), from the sections you both
    /// drove recently, scaled to a whole lap. Null until you both have at least half a lap of sections.
    /// </summary>
    private float? PaceDelta(string other)
    {
        var map = Map!;
        float gain = 0, covered = 0;
        foreach (var (turn, g) in Compare(other))
        {
            float length = map.Forward(turn.SegmentStart, map.SegmentEnd(turn));
            gain += g;
            covered += length > 0 ? length : map.TrackLength;
        }
        return covered >= map.TrackLength * 0.5f ? gain * map.TrackLength / covered : null;
    }

    /// <summary>The surname: the voices make a mess of foreign first names ("Sasithorn Phasuk") and a listener does not need them.</summary>
    private static string Spoken(string? full) => full == null ? "" : DriverNames.Surname(full);

    private void Track(CarTimer timer, RaceCar car, TrackCornerMap map)
    {
        float d = car.LapDistance;
        if (car.InPit || d < 0 || d > map.TrackLength)
        {
            timer.LastDistance = float.NaN;
            return;
        }

        if (!float.IsNaN(timer.LastDistance))
        {
            float moved = map.Forward(timer.LastDistance, d);
            // Stilstaan, achteruit of een sprong: niet meten.
            if (moved > 0.01f && moved < 200f)
            {
                for (int i = 0; i < map.Turns.Count; i++)
                {
                    float b = map.Turns[i].SegmentStart;
                    float toB = map.Forward(timer.LastDistance, b);
                    if (toB > moved || toB <= 0) continue;

                    float t = timer.LastTime + (_now - timer.LastTime) * (toB / moved);
                    // Het vak dat hier eindigt is dat van de vorige bocht.
                    int prev = (i - 1 + map.Turns.Count) % map.Turns.Count;
                    if (timer.Crossed.TryGetValue(prev, out var tPrev) && t - tPrev is > 0.5f and < 90f)
                    {
                        if (!timer.SegmentTimes.TryGetValue(prev, out var list))
                            timer.SegmentTimes[prev] = list = new List<float>();
                        list.Add(t - tPrev);
                        if (list.Count > 3) list.RemoveAt(0);
                    }
                    timer.Crossed[i] = t;
                }
            }
        }
        timer.LastDistance = d;
        timer.LastTime = _now;
    }

    /// <summary>
    /// Tijdsverschil met een andere auto op de laatste vakgrens die we allebei
    /// passeerden: positief als hij voor je rijdt.
    /// </summary>
    private float? GapTo(string? other, bool otherAhead)
    {
        if (other == null || !_timers.TryGetValue(other, out var them)) return null;
        var me = PlayerTimer();
        if (me == null) return null;

        float? best = null;
        float bestAge = float.MaxValue;
        foreach (var (i, tMe) in me.Crossed)
        {
            if (!them.Crossed.TryGetValue(i, out var tThem)) continue;
            float gap = otherAhead ? tMe - tThem : tThem - tMe;
            if (gap < 0 || gap > 30f) continue;
            float age = _now - Math.Max(tMe, tThem);
            if (age < bestAge) { bestAge = age; best = gap; }
        }
        return best;
    }

    private string? _playerName;
    public void SetPlayer(string name) => _playerName = name;
    private CarTimer? PlayerTimer() => _playerName != null && _timers.TryGetValue(_playerName, out var t) ? t : null;

    /// <summary>
    /// Waar ben ik sneller dan hij (positief), of hij dan ik (negatief)? Per bocht,
    /// gemiddelde van de laatste doorkomsten.
    /// </summary>
    private List<(TrackTurn Turn, float Gain)> Compare(string other)
    {
        var result = new List<(TrackTurn, float)>();
        var me = PlayerTimer();
        if (me == null || !_timers.TryGetValue(other, out var them)) return result;
        foreach (var (i, mine) in me.SegmentTimes)
        {
            if (!them.SegmentTimes.TryGetValue(i, out var theirs) || mine.Count == 0 || theirs.Count == 0) continue;
            if (i < 0 || i >= Map!.Turns.Count) continue;   // measured on an earlier map (see Update)
            result.Add((Map!.Turns[i], theirs.Average() - mine.Average()));
        }
        return result;
    }

    /// <summary>De eerstvolgende bocht waar geremd wordt: daar gebeurt het inhalen.</summary>
    private TrackTurn? NextBrakingZone(TrackTurn after)
    {
        var map = Map!;
        var t = map.Next(after);
        for (int n = 0; n < map.Turns.Count; n++, t = map.Next(t))
            if (t.Braked) return t;
        return null;
    }

    /// <summary>"Best lap of your race so far" was said for the lap just completed: the engine's general "you're getting
    /// quicker" for the same lap would only say it again.</summary>
    public bool BestLapJustSaid { get; private set; }

    /// <summary>Na elke ronde: gaten, tempo, en wat Jack daarover zegt.</summary>
    public void OnLapCompleted(float lapTime, bool valid, int lapsCompleted = -1)
    {
        BestLapJustSaid = false;
        // The race's own laps, from the game's count when the caller has it: "the first laps are done" and "three to go" go by
        // the race. Counting the calls missed the first lap (the app gives the coaches no first lap) and every lap before Jack
        // had a corner map: in the AC EVO race of 22 October "three to go" came with two to go, and "the first laps are done"
        // after the flag.
        if (_coach.Mode == CoachMode.Race) _lapsDone = lapsCompleted > 0 ? lapsCompleted : _lapsDone + 1;
        Countdown();
        if (!Active) return;
        var map = Map!;

        if (valid && lapTime > 0)
        {
            _lapTimes.Add(lapTime);
            if (_lapsDone >= 3 && lapTime < _raceBestLap - 0.05f && _raceBestLap < float.MaxValue && SaidAgo("best") >= 3)
            {
                Say("best", new CoachMessage { Priority = 3, Topic = "race-pace" }.Add("rc_best_lap", new LapTimeValue(lapTime)));
                BestLapJustSaid = true;
            }
            _raceBestLap = Math.Min(_raceBestLap, lapTime);
        }

        if (_lapsDone == 2 && !_settledSaid)
        {
            _settledSaid = true;
            _coach.Enqueue(new CoachMessage { Priority = 2, Topic = "race-settle" }.Add("rc_settled"));
        }

        float? ahead = GapTo(_aheadName, otherAhead: true);
        float? behind = GapTo(_behindName, otherAhead: false);
        Remember(_aheadName, ahead);
        Remember(_behindName, behind);

        // ── Aanvallen ──
        if (_aheadName != null && ahead is float ga)
        {
            float rate = ClosingRate(_aheadName);
            var gains = Compare(_aheadName).OrderByDescending(x => x.Gain).ToList();
            var gainTurn = gains.FirstOrDefault(x => x.Gain >= 0.05f).Turn;

            if (ga <= 1.0f && SaidAgo("attack:" + _aheadName) >= 3)
            {
                var pass = gainTurn != null ? NextBrakingZone(gainTurn) : null;
                var msg = new CoachMessage { Priority = 5, Topic = "race-attack" };
                if (gainTurn != null && pass != null)
                    msg.Add("rc_attack", Spoken(_aheadName), new TurnRef(gainTurn, map, Short: true), new TurnRef(pass, map, Short: true));
                else
                    msg.Add("rc_attack_patience", Spoken(_aheadName));
                Say("attack:" + _aheadName, msg);
            }
            else if (ga is > 1.0f and < 4.0f && rate >= 0.15f && SaidAgo("closing:" + _aheadName) >= 3)
            {
                var msg = new CoachMessage { Priority = 4, Topic = "race-attack" };
                if (gainTurn != null)
                    msg.Add("rc_closing", Spoken(_aheadName), new Seconds(ga), new Seconds(rate), new TurnRef(gainTurn, map, Short: true));
                else
                    msg.Add("rc_closing_plain", Spoken(_aheadName), new Seconds(ga), new Seconds(rate));
                Say("closing:" + _aheadName, msg);
            }
        }

        // ── Verdedigen ──
        if (_behindName != null && behind is float gb)
        {
            if (gb <= 1.0f)
            {
                _underPressureFrom.Add(_behindName);
                if (SaidAgo("defend:" + _behindName) >= 3)
                {
                    var theirs = Compare(_behindName).OrderBy(x => x.Gain).FirstOrDefault(x => x.Gain <= -0.05f).Turn;
                    var defend = theirs != null ? NextBrakingZone(theirs) : null;
                    var msg = new CoachMessage { Priority = 5, Topic = "race-defend" };
                    if (theirs != null && defend != null)
                        msg.Add("rc_defend", Spoken(_behindName), new Seconds(gb), new TurnRef(theirs, map, Short: true), new TurnRef(defend, map, Short: true));
                    else
                        msg.Add("rc_defend_plain", Spoken(_behindName), new Seconds(gb));
                    Say("defend:" + _behindName, msg);
                }
            }
            else if (gb >= 1.8f && _underPressureFrom.Contains(_behindName) && _pullingAwaySaid.Add(_behindName))
            {
                _coach.Enqueue(new CoachMessage { Priority = 3, Topic = "race-defend" }.Add("rc_pulling_away", Spoken(_behindName)));
            }
        }

        // ── Constant rijden ──
        if (_lapTimes.Count >= 4 && _lapsDone - _consistentSaidLap >= 8)
        {
            var last = _lapTimes.TakeLast(4).ToList();
            if (last.Max() - last.Min() <= 0.3f)
            {
                _consistentSaidLap = _lapsDone;
                _coach.Enqueue(new CoachMessage { Priority = 2, Topic = "race-pace" }.Add("rc_consistent"));
            }
        }

        // ── Vrij rijden: tijd voor een techniektip ──
        bool clearAhead = ahead is not float a2 || a2 > 2.5f;
        bool clearBehind = behind is not float b2 || b2 > 2.5f;
        bool noTraffic = _now - _trafficNearAt > 20f;
        // Not while Jack is already working on a corner: two corners at once is none (16 December 2026, corner work in a race)
        if (_coach.FocusTurn == null && clearAhead && clearBehind && noTraffic && _lapsDone >= 3 && _lapsDone - _cleanAirSaidLap >= 5 && HoldTips?.Invoke() != true)
        {
            var worst = _coach.LossRanking().FirstOrDefault(x => x.Loss >= 0.15f && _coach.DiagnoseTurn(x.Turn).Count > 0);
            if (worst.Turn != null)
            {
                _cleanAirSaidLap = _lapsDone;
                var f = _coach.DiagnoseTurn(worst.Turn)[0];
                _coach.Enqueue(new CoachMessage { Priority = 2, Topic = "race-tip" }
                    .Add("rc_clean_air", new TurnRef(worst.Turn, map), new Seconds(worst.Loss))
                    .Add(CornerCoach.DiagnosisKey(f.Kind), CornerCoach.DiagnosisArgs(f)));
            }
        }
    }

    /// <summary>
    /// Where the race stands, at the line: halfway, ten and five laps to go (in a race long enough for it), three, and the
    /// last lap. Also without a corner map, and always said: a driver has to know when the race ends, whatever the slider
    /// says. A clock too close to call (one lap more or less) gets no number: the next lap will tell, and then it may be two.
    /// </summary>
    private void Countdown()
    {
        if (_coach.Mode != CoachMode.Race || _coach.RaceOver || LapsToGo?.Invoke(_lapsDone) is not var (left, sure) || left <= 0) return;
        int total = _lapsDone + left;
        string? key = left switch
        {
            1 when sure => "rc_last_lap",
            2 when sure && _markSaid > 3 && total >= 4 => "rc_two_laps",
            3 when sure && total >= 5 => "rc_final_laps",
            5 when sure && total >= 12 => "rc_five_laps",
            10 when sure && total >= 25 => "rc_ten_laps",
            _ => null,
        };
        if (key != null && left < _markSaid)
        {
            _markSaid = left;
            _coach.Enqueue(new CoachMessage { Priority = 7, Topic = "race-final", MaxDelay = 40f }.Add(key, 3));
        }
        else if (!_halfwaySaid && total >= 8 && left > 5 && _lapsDone * 2 >= total)
        {
            _halfwaySaid = true;
            _coach.Enqueue(new CoachMessage { Priority = 3, Topic = "race-pace" }.Add("rc_halfway"));
        }
    }

    private void OnIncident(CornerRun run)
    {
        if (!Active || _now - _lastMistake < 150f) return;
        _lastMistake = _now;
        _coach.Enqueue(new CoachMessage { Priority = 6, Topic = "race-mistake" }.Add("rc_mistake"));
    }

    private void Remember(string? name, float? gap)
    {
        if (name == null || gap is not float g) return;
        if (!_gapHistory.TryGetValue(name, out var list)) _gapHistory[name] = list = new();
        list.Add((_lapsDone, g));
        if (list.Count > 4) list.RemoveAt(0);
    }

    /// <summary>Hoeveel seconden per ronde je op hem inloopt (positief = dichterbij).</summary>
    private float ClosingRate(string name)
    {
        if (!_gapHistory.TryGetValue(name, out var list) || list.Count < 2) return 0;
        var first = list[Math.Max(0, list.Count - 3)];
        var last = list[^1];
        int laps = last.Lap - first.Lap;
        return laps <= 0 ? 0 : (first.Gap - last.Gap) / laps;
    }

    private int SaidAgo(string key) => _saidLap.TryGetValue(key, out var lap) ? _lapsDone - lap : int.MaxValue;

    private void Say(string key, CoachMessage message)
    {
        _saidLap[key] = _lapsDone;
        _coach.Enqueue(message);
    }
}
