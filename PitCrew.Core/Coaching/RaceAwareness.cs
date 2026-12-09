using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;

namespace PitCrewSharp.Core.Coaching;

/// <summary>
/// What the coaches must not miss on track: the flags the game shows the player, race control (full-course yellow,
/// penalties, track-limit warnings) and the player's own offs and spins.
///
/// In the race at Monza on 2 October the player went off seven times (2-7 s on the grass, twice spinning), got the track
/// limits warning twice at the first chicane and drove through five double yellows; nobody said a word about any of it.
/// Jack answered the places lost with "Kop op" and once "Schud het van je af", Fred called the player "the car in P15".
/// Fred's flag lines are commentary about the field; this is the radio to the driver:
///  - Carlo, the engineer on the pit wall, calls the flags, race control and penalties (as a real engineer does).
///  - Jack, the driving coach, speaks about the player's own offs and spins, with the corner, and when it keeps happening in
///    the same corner.
///
/// Pure logic, fed one frame at a time (live or replayed from the database: tools/awareness-sim). The caller speaks the
/// calls; urgent ones go before everything else and may not wait long (a flag that sounds 10 s late is wrong).
/// </summary>
public sealed class RaceAwareness
{
    /// <summary>A line to say: who, which trigger (with "_at" when <paramref name="Corner"/> is known), urgent or not, and the
    /// numbers in it ({0}, {1}) for a line without a corner.</summary>
    public readonly record struct Call(string Coach, string Trigger, string? Corner, bool Urgent, string Why, object[]? Args = null);

    /// <summary>
    /// Who spots and calls the flags: Carlo's job until 18 October 2026, then Max's, Jack's when Max went (23 October), and
    /// Carlo's again since 30 October ("ask Carlo to be your spotter", one switch).
    /// </summary>
    public const string SpotterVoice = "Carlo";

    /// <summary>A flag call of the spotter's (aw_flag_*, aw_fcy*): the spotter switch decides whether it is said. The black flag,
    /// the meatball and the pit lane under a full-course yellow are Carlo's race-engineer calls and come without it.</summary>
    public static bool IsSpotterFlag(string trigger) =>
        (trigger.StartsWith("aw_flag_", StringComparison.Ordinal) || trigger.StartsWith("aw_fcy", StringComparison.Ordinal))
        && trigger is not ("aw_flag_black" or "aw_flag_meatball" or "aw_fcy_pits_closed" or "aw_fcy_pits_open");

    /// <summary>A flag must show this long before it is called: AMS2 flips through slow car, none and double yellow in a frame.</summary>
    public const double FlagSettleSeconds = 0.4;
    /// <summary>Off the track this long while slow (<see cref="SlowSpeed"/>): tell the driver to rejoin with care.</summary>
    public const double RejoinWarnSeconds = 1.0;
    /// <summary>Back on the track this long ends an off.</summary>
    public const double BackOnSeconds = 1.0;
    /// <summary>An off shorter than this (wheels on the grass for a moment) is not called.</summary>
    public const double MinOffSeconds = 0.5;
    public const float SlowSpeed = 22f;   // m/s, 80 km/h
    /// <summary>A yellow within this long after the player's own off or spin is for the player: not called as a flag.</summary>
    public const double OwnIncidentSeconds = 10;
    /// <summary>An off that starts this soon after the last one ended is the same incident: Jack does not speak twice.</summary>
    public const double SameIncidentSeconds = 8;

    private readonly Dictionary<string, double> _lastCall = new();

    // flags
    private FlagColour _shown = FlagColour.None;
    private FlagColour _candidate = FlagColour.None;
    private double _candidateSince;
    private double _cautionCalledAt = double.NegativeInfinity;
    private double _yellowSeenAt = double.NegativeInfinity;
    private YellowFlagState _fcy = YellowFlagState.NoFlag;
    private bool _fcyPitsOpenSaid;
    private PitSchedule _schedule = PitSchedule.None;

    // race control as RaceRoom counts it
    private int _trackLimitWarnings = -1;
    private int _yellowPlaces;
    private RacePenalty _openPenalty;
    private int _incidentStep;

    // offs
    private double? _offSince;
    private double? _backOnSince;
    private float _offDistance;
    private bool _offSpun;
    private bool _offSaid;
    /// <summary>The spin or rejoin warning was said for this incident (or the one it continues).</summary>
    private bool _urgentSaid;
    private bool _lastIncidentUrgent;
    private double _lastIncidentEnd = double.NegativeInfinity;
    private double? _stoppedSince;
    private readonly Dictionary<string, int> _offsPerCorner = new();
    private readonly Dictionary<string, int> _repeatSaidLap = new();

    /// <summary>A new session: nothing carried over.</summary>
    public void Reset()
    {
        _lastCall.Clear();
        _shown = _candidate = FlagColour.None;
        _cautionCalledAt = double.NegativeInfinity;
        _yellowSeenAt = double.NegativeInfinity;
        _fcy = YellowFlagState.NoFlag;
        _fcyPitsOpenSaid = false;
        _schedule = PitSchedule.None;
        _trackLimitWarnings = -1;
        _yellowPlaces = 0;
        _openPenalty = RacePenalty.None;
        _incidentStep = 0;
        EndOff();
        _lastIncidentEnd = double.NegativeInfinity;
        _lastIncidentUrgent = false;
        _stoppedSince = null;
        _offsPerCorner.Clear();
        _repeatSaidLap.Clear();
    }

    /// <summary>
    /// One frame of the player's own driving (not a replay, not another car on screen). <paramref name="now"/> in seconds
    /// (any clock that runs with the game); <paramref name="cornerAt"/> names the corner at a lap distance, or null.
    /// <paramref name="race"/>: offs and spins are only called in a race; in practice Jack's corner coach already does that
    /// after the corner.
    /// </summary>
    public List<Call> Update(TelemetryData t, double now, Func<float, string?> cornerAt, bool race)
    {
        var calls = new List<Call>();
        bool inPit = t.PitMode != PitMode.None;
        // Offs are followed in every session: a yellow for the player's own off is not one to warn him about (9 Oct 2026,
        // Hockenheim practice: stopped in the gravel twice, and Carlo said "Yellow, yellow. Careful, no passing"). Jack only
        // calls them in a race; in practice the corner coach speaks about them.
        // Fred hears of the player's offs and spins in every session (Coach "Fred": the commentary names him like any driver)
        if (!inPit) WatchOff(t, now, cornerAt, race ? calls : new List<Call>(), calls);
        else if (_offSince != null) EndOff();
        WatchFlags(t, now, cornerAt, calls);
        WatchRaceControl(t, calls, now, cornerAt);
        return calls;
    }

    // ── the player's offs and spins (Jack) ──────────────────────────────────

    /// <summary>Off the track: two or three wheels on grass or gravel (AMS2's surface per wheel), three tyres out (AC), or the
    /// game's own off-track state when the wheels agree. AMS2 also sets that state with all four wheels on the track: at
    /// Speedland's turn 8 (kart, 9 October) for a second every lap on its painted concrete, without a warning or penalty from
    /// the game, and Jack said "off at Turn 8" ten times in one race. So it only counts with two wheels on grass or gravel,
    /// or when the game does not report the surface.</summary>
    public static bool IsOff(TelemetryData t) =>
        TrackSurface.IsOff(t.Terrain) || t.TyresOut >= 3
        || t.CrashState == (uint)CrashDamageState.Offtrack && TrackSurface.NoGripWheels(t.Terrain) is -1 or >= 2;

    /// <summary>
    /// The game says spinning or rolling, and the car really is: at least <see cref="SpinSlipDeg"/> off its direction of
    /// travel, or going backwards. AMS2 also says "spinning" for a kart going round a hairpin at 20-25 km/h only 2-14° off
    /// (8 October, career in rental karts: seven "spins" in one race that were none).
    /// </summary>
    public static bool IsSpinning(TelemetryData t) => IsSpinning(t, slipAlone: true);

    /// <summary>
    /// <paramref name="slipAlone"/>: also a spin when the game does not say so but the car is well sideways or going backwards.
    /// AMS2 often leaves the crash state at none: Sebring, 18 October, the player spun twice on the run-off at turn 16 (sideways
    /// at 60-70°, then backwards at 20 km/h) with crash state 0 on every frame. The game showed the yellow for it, and Carlo
    /// called "Yellow, yellow. Careful, no passing" about the player's own spin while Jack and Fred said nothing. Off for a drift
    /// car, where 60° is the point.
    /// </summary>
    public static bool IsSpinning(TelemetryData t, bool slipAlone)
    {
        if (t.CrashState == (uint)CrashDamageState.Rolling) return true;
        bool gameSays = t.CrashState == (uint)CrashDamageState.Spinning;
        if (!gameSays && !slipAlone) return false;
        var v = t.LocalVelocity;
        if (v == null || v.Length < 3) return gameSays;         // no velocity from this game: trust it
        float forward = -v[2], sideways = v[0];                 // every reader: +z is backwards, +x is left
        float speed2 = forward * forward + sideways * sideways;
        if (gameSays)
        {
            if (speed2 < 1f) return true;                       // standing still: nothing to measure
            if (forward < 0) return true;                       // going backwards
            return SlipDeg(forward, sideways) >= SpinSlipDeg;
        }
        // On its own the slip must be clear: at speed, and backwards only when not reversing on purpose
        if (speed2 < SlipSpinSpeed * SlipSpinSpeed) return false;
        if (forward < 0) return t.Gear >= 0 && -forward >= SlipSpinSpeed / 2;
        return SlipDeg(forward, sideways) >= SpinSlipDeg;
    }

    private static float SlipDeg(float forward, float sideways) => MathF.Abs(MathF.Atan2(sideways, forward)) * 180f / MathF.PI;

    /// <summary>Slip angle from which "spinning" is believed.</summary>
    public const float SpinSlipDeg = 60f;
    /// <summary>A spin from the slip alone (the game silent) needs this speed (m/s, 22 km/h): slower, a few centimetres a frame
    /// are any angle.</summary>
    public const float SlipSpinSpeed = 6f;

    /// <summary>The drift HUD: sideways is the point, only the game's own "spinning" counts.</summary>
    public bool DriftCar { get; set; }

    /// <summary>The player stopped on the track (not in the pits, not on the grid, not after the flag) is an incident of his own
    /// at once: the game can show the yellow the moment he stands. Slower than this (m/s, 14 km/h; a kart in a hairpin is faster).</summary>
    public const float StoppedSpeed = 4f;

    /// <summary>A black and white flag this soon after a yellow is the warning for passing under yellow.</summary>
    private const double YellowWarningSeconds = 15;

    private void WatchOff(TelemetryData t, double now, Func<float, string?> cornerAt, List<Call> calls, List<Call> fred)
    {
        bool spin = IsSpinning(t, !DriftCar);
        WatchStopped(t, now);
        bool off = spin || IsOff(t);
        if (off)
        {
            _backOnSince = null;
            if (_offSince == null)
            {
                _offSince = now;
                _offDistance = t.LapDistance;
                _offSpun = false;
                // Back off within seconds of the last one (a spin, then sliding onto the grass): the same incident, already said.
                // The spin or rejoin warning still comes if only the small line was said: Daytona, 26 September, wheels in the
                // grass at turn 4 at 244 km/h, then 3 s later off at West Horseshoe down to 5 km/h, without a word.
                bool same = now - _lastIncidentEnd < SameIncidentSeconds;
                _offSaid = same;
                _urgentSaid = same && _lastIncidentUrgent;
            }
            if (spin) _offSpun = true;
            if (!_urgentSaid && _offSpun)
            {
                _offSaid = _urgentSaid = true;
                calls.Add(new Call("Jack", "aw_spin", cornerAt(_offDistance), true, "spin"));
                fred.Add(new Call("Fred", "spin", null, false, $"player spin at {_offDistance:F0} m"));
            }
            else if (!_urgentSaid && now - _offSince >= RejoinWarnSeconds && t.Speed < SlowSpeed)
            {
                _offSaid = _urgentSaid = true;
                calls.Add(new Call("Jack", "aw_off_rejoin", cornerAt(_offDistance), true, $"off {now - _offSince:F1} s, slow"));
                fred.Add(new Call("Fred", "off_slow", null, false, $"player off and slow at {_offDistance:F0} m"));
            }
            return;
        }
        if (_offSince == null) return;
        _backOnSince ??= now;
        if (now - _backOnSince < BackOnSeconds) return;

        double length = _backOnSince.Value - _offSince.Value;
        string? corner = cornerAt(_offDistance);
        if (length >= MinOffSeconds)
        {
            // One line per off (replay of the Donington race, 8 October: "off at McLeans", "McLeans again" and the corner
            // coach's "caught you out twice" within ten seconds). A repeat replaces the short-off line; after a rejoin or
            // spin line it is not said at all (the corner coach adds the cause once the corner is measured).
            bool repeat = false;
            if (corner != null)
            {
                int count = _offsPerCorner[corner] = _offsPerCorner.GetValueOrDefault(corner) + 1;
                int lap = t.LapsCompleted;
                if (count >= 2 && (!_repeatSaidLap.TryGetValue(corner, out int said) || lap - said >= 3))
                {
                    _repeatSaidLap[corner] = lap;
                    repeat = true;
                    if (!_offSaid)
                        calls.Add(new Call("Jack", "aw_off_repeat", corner, false, $"off number {count} at {corner}"));
                }
            }
            // A short off is no danger: once in 90 s. With 30 s another player heard five in five minutes (Cadwell Park race,
            // replayed 23 Oct), "Two wheels off. Keep it tidy." twice in 40 s among them.
            if (!repeat && !_offSaid && Cooldown("aw_off_short", now, 90))
                calls.Add(new Call("Jack", "aw_off_short", corner, false, $"off {length:F1} s at speed"));
            // Fred: the player off like any other driver (with the place it began)
            if (!_offSaid) fred.Add(new Call("Fred", "off", null, false, $"player off {length:F1} s at {_offDistance:F0} m"));
            _lastIncidentEnd = now;
            _lastIncidentUrgent = _urgentSaid;
        }
        EndOff();
    }

    private void EndOff()
    {
        _offSince = null;
        _backOnSince = null;
        _offSpun = false;
        _offSaid = false;
        _urgentSaid = false;
    }

    private bool OwnIncident(double now) => _offSince != null || _stoppedSince != null || now - _lastIncidentEnd < OwnIncidentSeconds;

    /// <summary>The player's own incident is going on or just over: a yellow now is for him (also for the corner coach: not a
    /// "yellow, not counted" corner).</summary>
    public bool OwnIncidentNow(double now) => OwnIncident(now);

    /// <summary>Stopped on the track in a running session (a spin the game did not see, stalled, stuck against a wall): his own
    /// incident, not a flag for someone else.</summary>
    private void WatchStopped(TelemetryData t, double now)
    {
        bool stopped = t.Speed < StoppedSpeed && t.RaceState == RaceState.Racing && t.IsRacing;
        if (!stopped)
        {
            if (_stoppedSince != null) _lastIncidentEnd = now;
            _stoppedSince = null;
            return;
        }
        _stoppedSince ??= now;
    }

    // ── flags (Carlo) ───────────────────────────────────────────────────────

    private void WatchFlags(TelemetryData t, double now, Func<float, string?> cornerAt, List<Call> calls)
    {
        var flag = t.HighestFlag;
        if (flag is FlagColour.Yellow or FlagColour.DoubleYellow) _yellowSeenAt = now;
        if (flag != _candidate)
        {
            _candidate = flag;
            _candidateSince = now;
        }
        if (_candidate == _shown || now - _candidateSince < FlagSettleSeconds) return;

        _shown = _candidate;
        bool fcy = _fcy is not (YellowFlagState.NoFlag or YellowFlagState.Invalid);
        switch (_shown)
        {
            // RaceRoom says when the player caused the yellow himself, and where the incident is: then the corner is named
            // ("Yellow flag at Tarzan"; 28 October 2026)
            case FlagColour.Yellow or FlagColour.DoubleYellow when !fcy && !OwnIncident(now) && !t.YellowCausedByPlayer:
            {
                string trigger = _shown == FlagColour.DoubleYellow ? "aw_flag_double_yellow" : "aw_flag_yellow";
                float at = t.YellowAtLapDistance;
                string? corner = at >= 0 && (t.TrackLength <= 0 || at <= t.TrackLength) ? cornerAt(at) : null;
                if (Cooldown("aw_flag_caution", now, 20))
                {
                    calls.Add(new Call(SpotterVoice, trigger, corner, true,
                        $"{_shown} ({t.FlagReason}){(at >= 0 ? $", incident at {at:F0} m, player at {t.LapDistance:F0} m" : "")}"));
                    _cautionCalledAt = now;
                }
                break;
            }
            // Green after a called yellow, also with a moment of no flag in between (AMS2 shows none when the zone ends)
            case FlagColour.Green when now - _cautionCalledAt < 120:
                _cautionCalledAt = double.NegativeInfinity;
                calls.Add(new Call(SpotterVoice, "aw_flag_green", null, false, "green after the yellow"));
                break;
            case FlagColour.Blue when Cooldown("aw_flag_blue", now, 60):
                calls.Add(new Call(SpotterVoice, "aw_flag_blue", null, true, "blue"));
                break;
            // Two minutes apart: in a kart race (40 s laps, a slow kart every lap) it came 14 times in an hour (8 October).
            case FlagColour.WhiteSlowCar when !OwnIncident(now) && Cooldown("aw_flag_slow_car", now, 120):
                calls.Add(new Call(SpotterVoice, "aw_flag_slow_car", null, true, "slow car"));
                break;
            // AMS2 does not say why it shows the black and white flag. Right after a yellow it is the warning for passing under
            // it (Speedland, 9 October: two "track limits" calls that each came after places gained under double yellow and
            // given back); the corner where the flag appears is then not where anything happened either.
            case FlagColour.BlackAndWhite when now - _yellowSeenAt < YellowWarningSeconds && Cooldown("aw_track_limits", now, 15):
                calls.Add(new Call("Carlo", "aw_warning_yellow", null, true, "black-white flag after a yellow: passing under yellow"));
                break;
            case FlagColour.BlackAndWhite when Cooldown("aw_track_limits", now, 15):
                calls.Add(new Call("Carlo", "aw_track_limits", cornerAt(t.LapDistance), true, "black-white flag: track limits"));
                break;
            case FlagColour.Black when Cooldown("aw_flag_black", now, 60):
                calls.Add(new Call("Carlo", "aw_flag_black", null, true, "black"));
                break;
            case FlagColour.BlackOrangeCircle when Cooldown("aw_flag_meatball", now, 60):
                calls.Add(new Call("Carlo", "aw_flag_meatball", null, true, "black with orange circle"));
                break;
            case FlagColour.Red when Cooldown("aw_flag_red", now, 60):
                calls.Add(new Call(SpotterVoice, "aw_flag_red", null, true, "red"));
                break;
        }
    }

    // ── race control: full-course yellow and penalties (Carlo) ──────────────

    private void WatchRaceControl(TelemetryData t, List<Call> calls, double now, Func<float, string?> cornerAt)
    {
        WatchRaceRoomControl(t, calls, now, cornerAt);

        var fcy = t.YellowFlagState;
        if (fcy != _fcy)
        {
            var before = _fcy;
            _fcy = fcy;
            switch (fcy)
            {
                case YellowFlagState.Pending when before is YellowFlagState.NoFlag or YellowFlagState.Invalid:
                    _fcyPitsOpenSaid = false;
                    calls.Add(new Call(SpotterVoice, "aw_fcy", null, true, "full-course yellow"));
                    break;
                case YellowFlagState.PitsClosed:
                    calls.Add(new Call("Carlo", "aw_fcy_pits_closed", null, false, "pits closed"));
                    break;
                case YellowFlagState.PitLeadLap or YellowFlagState.PitsOpen or YellowFlagState.PitsOpen2 when !_fcyPitsOpenSaid:
                    _fcyPitsOpenSaid = true;
                    calls.Add(new Call("Carlo", "aw_fcy_pits_open", null, false, $"pits open ({fcy})"));
                    break;
                case YellowFlagState.LastLap:
                    calls.Add(new Call(SpotterVoice, "aw_fcy_last_lap", null, true, "last lap under yellow"));
                    break;
                case YellowFlagState.Resume:
                    calls.Add(new Call(SpotterVoice, "aw_fcy_resume", null, true, "green, restart"));
                    break;
                case YellowFlagState.RaceHalt when Cooldown("aw_flag_red", now, 60):
                    calls.Add(new Call(SpotterVoice, "aw_flag_red", null, true, "race halted"));
                    break;
            }
        }

        var schedule = t.PitSchedule;
        if (schedule != _schedule)
        {
            _schedule = schedule;
            // With the reason where the game gives it (28 Oct 2026, RaceRoom Imola: a drive-through after the mandatory stop, and
            // nobody said what for; the pit lane entry was at 91 km/h)
            if (schedule == PitSchedule.DriveThrough)
                calls.Add(new Call("Carlo", t.PenaltyReason switch
                {
                    1 => "aw_penalty_dt_cut", 2 => "aw_penalty_dt_speeding", 3 => "aw_penalty_dt_false_start", 4 => "aw_penalty_dt_blue",
                    _ => "aw_penalty_drive_through",
                }, null, true, $"drive-through (reason {t.PenaltyReason})"));
            else if (schedule == PitSchedule.StopGo)
                calls.Add(new Call("Carlo", t.PenaltyReason switch { 1 or 2 => "aw_penalty_sg_cut", 3 => "aw_penalty_sg_yellow", _ => "aw_penalty_stop_go" },
                    null, true, $"stop-go (reason {t.PenaltyReason})"));
        }
    }

    /// <summary>
    /// Race control where the game counts it itself (RaceRoom, 28 October 2026; AMS2 only shows a black and white flag, see
    /// <see cref="WatchFlags"/>): a new track-limit warning with the corner, places gained under a yellow to give back, a
    /// slow-down or time penalty, and the incident points at half and three quarters of the server's maximum.
    /// </summary>
    private void WatchRaceRoomControl(TelemetryData t, List<Call> calls, double now, Func<float, string?> cornerAt)
    {
        if (t.TrackLimitWarnings >= 0)
        {
            if (_trackLimitWarnings >= 0 && t.TrackLimitWarnings > _trackLimitWarnings && Cooldown("aw_track_limits", now, 15))
                calls.Add(new Call("Carlo", "aw_track_limits", cornerAt(t.LapDistance), true, $"track limits warning {t.TrackLimitWarnings}"));
            _trackLimitWarnings = t.TrackLimitWarnings;
        }

        if (t.YellowPlacesGained > _yellowPlaces && Cooldown("aw_yellow_give_back", now, 20))
            calls.Add(new Call("Carlo", "aw_yellow_give_back", null, true, $"{t.YellowPlacesGained} place(s) gained under yellow"));
        _yellowPlaces = t.YellowPlacesGained;

        if (t.OpenPenalty != _openPenalty)
        {
            _openPenalty = t.OpenPenalty;
            if (t.OpenPenalty == RacePenalty.SlowDown)
                calls.Add(new Call("Carlo", "aw_penalty_slow_down", null, true, "slow-down penalty"));
            else if (t.OpenPenalty == RacePenalty.Time)
                calls.Add(new Call("Carlo", "aw_penalty_time", null, false, "time penalty"));
        }

        if (t.MaxIncidentPoints > 0 && t.IncidentPoints >= 0)
        {
            int step = t.IncidentPoints * 4 >= t.MaxIncidentPoints * 3 ? 2 : t.IncidentPoints * 2 >= t.MaxIncidentPoints ? 1 : 0;
            if (step > _incidentStep)
                calls.Add(new Call("Carlo", "aw_incident_points", null, false, $"{t.IncidentPoints} of {t.MaxIncidentPoints} incident points",
                    [t.IncidentPoints, t.MaxIncidentPoints]));
            _incidentStep = Math.Max(_incidentStep, step);
        }
    }

    private bool Cooldown(string key, double now, double seconds)
    {
        if (_lastCall.TryGetValue(key, out var last) && now - last < seconds) return false;
        _lastCall[key] = now;
        return true;
    }
}
