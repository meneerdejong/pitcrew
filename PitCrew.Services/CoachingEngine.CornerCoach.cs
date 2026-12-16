using System.Diagnostics;
using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;

namespace PitCrewSharp.Services;

/// <summary>
/// Jack als bochtcoach en racecoach (zie <see cref="CornerCoach"/> en
/// <see cref="RaceTactics"/>). Hier wordt hij aan de telemetrie en de rest
/// van de coaches gehangen.
///
/// Wat Jack doet hangt af van de sessie, en die kan tijdens een weekend
/// wisselen zonder dat er een nieuwe sessie begint: training, kwalificatie
/// en tijdrit zijn techniek (aftellen, bochten), de race is tactiek en
/// aanmoediging. De modus wordt daarom elk meetmoment bijgewerkt.
/// </summary>
public partial class CoachingEngine
{
    private CornerCoach? _cornerCoach;
    private RaceTactics? _raceTactics;
    private CornerCoachVoice? _cornerVoice;
    private readonly Stopwatch _cornerClock = Stopwatch.StartNew();
    private readonly List<RaceCar> _raceCars = new();
    private bool _raceStartSeen;

    public CornerCoach? CornerCoach => _cornerCoach;

    /// <summary>
    /// Jack counts down to a corner and nobody talks through it. Not when Jack cannot talk (asked to keep quiet for a lap,
    /// TalkBack, or set to 0% this session): then the count-down is silent and holds nobody.
    /// </summary>
    private bool CueWindowHolds => _cornerCoach?.CueWindowActive == true && _cornerVoice?.CanTalk?.Invoke() != false;

    /// <summary>
    /// De klok voor het plannen van spraak (seconden). Standaard de echte tijd;
    /// een simulatie die sneller dan echt afspeelt geeft hier de speltijd.
    /// </summary>
    public Func<float>? CornerClock { get; set; }

    /// <summary>De bochtkaart is gebouwd of bijgewerkt: de app bewaart hem.</summary>
    public event EventHandler<TrackCornerMap>? OnCornerMapReady;

    /// <summary>
    /// Aftellen naar rempunt, insturen en gas (training/kwalificatie/tijdrit): the player's setting. While the brake trainer's
    /// beeps are on they count down instead and Jack does not (<see cref="ApplyJackCountdown"/>).
    /// </summary>
    public bool CornerCountdownEnabled
    {
        get => _countdownWanted;
        set { _countdownWanted = value; ApplyJackCountdown(); }
    }
    private bool _countdownWanted = true;

    /// <summary>
    /// Jack counts down when the player wants it and the brake trainer's beeps do not (13 December 2026, the owner: Jack was
    /// in the way of the beeps). Without his count-down he says after a braking zone how it went (CornerCoach.BrakeZoneDone).
    /// </summary>
    private void ApplyJackCountdown()
    {
        if (_cornerCoach != null)
            _cornerCoach.Options.CountdownEnabled = _countdownWanted && !(_brakeTrainerEnabled && _brakeTrainerSound);
    }

    /// <summary>Jack keeps his explanations short (CornerCoachOptions.Brief): the corner and the one thing, no background.</summary>
    public bool CornerBriefEnabled
    {
        get => _cornerCoach?.Options.Brief ?? false;
        set { if (_cornerCoach != null) _cornerCoach.Options.Brief = value; }
    }

    /// <summary>
    /// The count-down earlier (positive) or later, in milliseconds (CornerCoachOptions.CueShift): for a headset that delays
    /// the sound, or a driver who wants the word a touch sooner. Between -300 and 300.
    /// </summary>
    public int CornerCueShiftMs
    {
        get => (int)MathF.Round((_cornerCoach?.Options.CueShift ?? 0f) * 1000f);
        set { if (_cornerCoach != null) _cornerCoach.Options.CueShift = Math.Clamp(value, -300, 300) / 1000f; }
    }

    /// <summary>
    /// Eén keer bij het opstarten: de bochtcoach met zijn stem (TtsService, en de
    /// cue-speler voor het aftellen).
    /// </summary>
    public void InitCornerCoach(CornerCoachPhrases phrases, CuePlayer cues)
    {
        _cornerVoice = new CornerCoachVoice(_ttsService, cues, phrases)
        {
            Muted = IsMuted,
            Show = text =>
            {
                OnCoachMessage?.Invoke(this, (text, "Jack"));
            },
            CanTalk = () => TtsEnabled && JackEnabled && GetCurrentFrequency("Jack") > 0 && !IsQuiet("Jack"),
            MapReadyHandler = map => OnCornerMapReady?.Invoke(this, map),
            SpotterBusy = () => SpotterHolding,
            ClaimPit = name => ClaimTopic(SpeechTopics.PitIn(name), "Jack"),
            // A race tip ("nobody close, let's use it: turn 10 still costs you...") straight after another line of Jack or Carlo
            // made one long speech of two instructions ("tighten those braking points" and the tip in the same second, Laguna
            // race replay, 21 October). It is left out then; the next one comes in its own time. Fred and Ed don't count: they
            // talk in every quiet moment of a race.
            HoldTips = () => HoldRaceTips || (SpeechNow - _lastInstructionAt).TotalSeconds < TipAfterLineSeconds,
            TipSaid = () => _raceTipAt = PracticeNow,
            Clock = () => SpeechNow,
        };
        _spotterCues = cues;
        AttachBrakeBeeps(cues);
        _cornerCoach = new CornerCoach(_cornerVoice);
        _cornerCoach.LeaveOut = () => LeftOutBySlider("Jack");
        ApplyJackCountdown();
        // The coach measures a corner a little after it, sometimes after the line: count back from its own lap to the game's.
        _cornerCoach.LapSpoiled += traceLap =>
        {
            if (_latestTelemetry is { } lt && _cornerCoach.Trace is { } trace)
                _offTrackLaps.Add(lt.LapsCompleted - (trace.LapIndex - traceLap));
        };
        _raceTactics = new RaceTactics(_cornerCoach);
        _raceTactics.WhyPassed = names => _participantTracker?.WhyLostPlaces(names);
        _raceTactics.HoldTips = () => HoldRaceTips;
        _raceTactics.LapsToGo = _raceCountdown.LapsToGo;
        _raceTactics.FasterBehindBySpotter = () => SpotterEnabled && SpotterSpoken && TtsEnabled
            && _spotter.Enabled.HasFlag(RaceSpotter.Calls.FasterBehind);
        // Calm laps asked, or the proef of the week running in its corner (CoachingEngine.Experiment)
        _cornerCoach.HoldNewWork = () => CalmStint || ExperimentHolds;
        _cornerCoach.RunMeasured += OnExperimentRun;
        _cornerCoach.RunMeasured += OnSetupTestRun;
        HookJackEvidence(_cornerCoach);
        _cornerCoach.FocusChosen += (turn, kind, rung) => OnCoachFocus?.Invoke(turn, kind, rung);
    }

    /// <summary>
    /// Jack is working corner by corner (practice, qualifying, a map of the track): then the general tips that name no
    /// corner ("Rear is sliding on entry. Release before you steer", "Try braking a bit later and harder") stay silent.
    /// They came in between the countdown and the feedback, said the opposite of it, and pushed the feedback 7 seconds
    /// back in the queue (Spa, 1 October).
    ///
    /// Only while it gets to teach, though: in a full practice at Laguna Seca (2 October) traffic blocked nearly every corner,
    /// the corner coach had nothing to say and the general tips stayed silent too. After <see cref="CornerCoachQuietSeconds"/>
    /// without a corner line (and from the start of a session until its first one) they are allowed again.
    /// </summary>
    private bool CornerCoachTeaching => _cornerCoach is { Teaching: true, Map: { Provisional: false } }
        && _cornerVoice != null && (SpeechNow - _cornerVoice.LastLine).TotalSeconds < CornerCoachQuietSeconds;

    /// <summary>How long the corner coach may be quiet (traffic, offs) before Jack's general tips come back.</summary>
    private const double CornerCoachQuietSeconds = 120;

    private static CoachMode CornerModeFor(SessionState state) => state switch
    {
        SessionState.Practice or SessionState.Test or SessionState.Qualify or SessionState.TimeAttack => CoachMode.Technique,
        SessionState.Race or SessionState.FormationLap => CoachMode.Race,
        _ => CoachMode.Off,
    };

    /// <summary>Vanuit OnSessionStart: het spoor begint meteen, de kaart en de geschiedenis volgen.</summary>
    private void StartCornerCoach(TelemetryData t)
    {
        if (_cornerCoach == null) return;
        _raceStartSeen = false;
        _offTrackLaps.Clear();
        _cornerCoach.Qualifying = t.SessionState == SessionState.Qualify;
        // The track, so a provisional corner map carries over to the next session of the weekend (CornerCoach.StartSession)
        _cornerCoach.StartSession(t.TrackLength, null, DriftMode ? CoachMode.Off : CornerModeFor(t.SessionState),
            trackKey: $"{t.TrackName}|{t.TrackVariation}");
        _raceTactics?.StartSession();
        ResetRaceEnd();
        _raceTactics?.SetPlayer(t.PlayerName);
        _cornerVoice?.PrepareCues();
    }

    /// <summary>
    /// De bewaarde bochtkaart en je beste doorkomsten uit eerdere sessies. De
    /// app laadt die op de achtergrond; dit moet op de UI-draad gebeuren.
    /// </summary>
    public void ApplyCornerData(TrackCornerMap? map, IReadOnlyList<CornerRun> history)
    {
        if (_cornerCoach == null) return;
        _cornerCoach.SetMapAndHistory(map, history);
    }

    /// <summary>The conditions changed (wet/dry): Jack forgets his bests, the app loads those of the new conditions.</summary>
    public void ResetCornerBests() => _cornerCoach?.ResetBests();

    /// <summary>Wet or dry for Jack's best runs: this session's runs of the other conditions are put aside, not lost.</summary>
    public void SetCornerWet(bool wet) => _cornerCoach?.SwitchConditions(wet);

    /// <summary>The lap Jack compares your corners with: the fastest lap on record here (from the server, any driver), or with
    /// <paramref name="group"/> the reference lap of the fast group from the archive (ReferenceLapStore).</summary>
    public void SetCornerRival(string name, float lapTime, IReadOnlyList<CoachSample> lap, bool own = false, bool group = false)
    {
        _cornerCoach?.SetRival(name, lapTime, lap, own, group);
        // The car's own lap belongs to the reference lap it was worked out on: another lap to compare with, and it goes
        if (!group) _cornerCoach?.SetCarLap(null);
    }

    /// <summary>
    /// The lap this car's measured limits allow on this track (the archive's night, <see cref="IdealLap"/>), read beside
    /// the reference lap; null for none. Jack names it in his overview and when asked where the time is, Carlo when asked
    /// what the car can do.
    /// </summary>
    public void SetCornerCarLap(IdealLap? lap) => _cornerCoach?.SetCarLap(lap);

    /// <summary>
    /// The lap made of every driver's fastest corners with this car on this track (the archive's night,
    /// <see cref="FieldLap"/>), read beside the reference lap; null for none. Jack names it in his overview and, asked where
    /// the time is, the corner where it is furthest ahead of the driver's own best pass.
    /// </summary>
    public void SetCornerFieldLap(FieldLap? lap) => _cornerCoach?.SetFieldLap(lap);

    /// <summary>
    /// Where this game takes the lap on this track and layout (the archive's night, <see cref="TrackVerdicts"/>); null for
    /// nothing known. Jack names the corners where it takes the most laps a lap after his overview, says so when it takes
    /// the driver's lap in one of them, and answers when asked where the game takes the lap.
    /// </summary>
    public void SetCornerTrackVerdicts(TrackVerdicts? verdicts) => _cornerCoach?.SetTrackVerdicts(verdicts);

    /// <summary>
    /// The laps of the earlier sessions with this car here, on the ten-metre grid: with this session's laps they make the
    /// driver's own best corners into one lap (<see cref="CombinedLap"/>). Needs no server.
    /// </summary>
    public void AddCornerHistoryLaps(IReadOnlyList<GridLap> laps) => _cornerCoach?.AddHistoryLaps(laps);

    /// <summary>The driver's own best corners as one lap (this session and the earlier ones, or only today's), or null.</summary>
    public CombinedLap? OwnCombinedLap(bool todayOnly = false) => _cornerCoach?.OwnCombined(todayOnly);

    /// <summary>Elk meetmoment, vóór de rest van de coaches.</summary>
    private void UpdateCornerCoach(TelemetryData t)
    {
        if (_cornerCoach == null) return;

        var mode = DriftMode || !JackEnabled ? CoachMode.Off : CornerModeFor(t.SessionState);
        _cornerCoach.SetMode(mode);
        if (mode == CoachMode.Off) return;

        bool inPit = t.PitMode != PitMode.None;
        // A yellow for the player's own spin or stop is no "yellow, not counted" corner: it is his incident (Sebring, 18 Oct)
        bool yellow = t.HighestFlag is FlagColour.Yellow or FlagColour.DoubleYellow
                      && !_awareness.OwnIncidentNow(CornerClock?.Invoke() ?? _cornerClock.Elapsed.TotalSeconds);
        // Waar de wielen op staan (alleen AMS2 geeft dat). Op een rallyproef is gravel de weg.
        bool off = !RallyMode && TrackSurface.IsOff(t.Terrain);
        bool wide = !RallyMode && TrackSurface.IsWide(t.Terrain);
        if (off) _offTrackLaps.Add(t.LapsCompleted);

        var sample = new CoachSample(
            t.LapDistance, t.CurrentLapTime, t.Speed, t.Throttle, t.Brake, t.Steering, t.Gear,
            t.WorldPosition.Length > 2 ? t.WorldPosition[0] : 0f,
            t.WorldPosition.Length > 2 ? t.WorldPosition[2] : 0f,
            t.LapInvalidated, inPit, TrafficNear(t), off, wide, TrafficAhead: TrafficAhead(t),
            // the g the tyres hold (the grip measures of a corner, CornerMeasure): AMS2's local axes, z positive braking
            LatAccel: t.LocalAcceleration is { Length: >= 3 } la ? la[0] : float.NaN,
            LonAccel: t.LocalAcceleration is { Length: >= 3 } lo ? lo[2] : float.NaN,
            // up through the car, without gravity: what a compression or a banking adds to the load on the tyres (LimitUse)
            VertAccel: t.LocalAcceleration is { Length: >= 3 } up ? up[1] : float.NaN);
        if (mode == CoachMode.Technique) _cornerCoach.SetSessionClock(t.SessionTimeRemaining);
        _cornerCoach.Update(sample, yellow, CornerClock?.Invoke() ?? (float)_cornerClock.Elapsed.TotalSeconds);

        if (mode != CoachMode.Race || _raceTactics == null) return;

        if (t.SessionState == SessionState.FormationLap) _raceTactics.OnFormationLap();
        // Only in the race session itself: AC EVO goes from the warm-up straight to the grid, and in the moment before the app
        // starts the race session (MainWindow.WatchSessionChange) Jack said his start line, then once more in the race
        else if (!_raceStartSeen && t.RaceState == RaceState.NotStarted && _sessionType is SessionState.Race or SessionState.FormationLap)
        {
            _raceStartSeen = true;
            _raceTactics.OnRaceStart();
        }

        _raceCars.Clear();
        foreach (var p in t.Participants)
        {
            if (!p.IsActive || string.IsNullOrEmpty(p.Name)) continue;
            _raceCars.Add(new RaceCar(p.Name, p.RacePosition, p.CurrentLapDistance,
                p.PitMode != PitMode.None, IsPlayer(p, t), p.CarClass ?? ""));
        }
        if (_cornerCoach.Trace is { } trace)
            _raceTactics.Update(trace.LatestTime, t.Position, _raceCars,
                t.HighestFlag is FlagColour.Yellow or FlagColour.DoubleYellow);
    }

    /// <summary>
    /// The corner at this distance from the line, as Jack names it ("Turn 3", or its real name), or null without a map. For
    /// Carlo: where the car touches the ground. Within the corner or up to 150 m from it (a compression just before a corner).
    /// </summary>
    /// <summary>A race tip is left out this soon after a line of Jack or Carlo (<see cref="CornerCoachVoice.HoldTips"/>).</summary>
    private const double TipAfterLineSeconds = 6;

    internal string? CornerNameAt(float lapDistance) => TurnAt(lapDistance) is { } turn ? CornerCoachPhrases.ShortName(turn) : null;

    /// <summary>The corner the car is in or nearest to (within 150 m), or null without a settled corner map.</summary>
    internal TrackTurn? TurnAt(float lapDistance)
    {
        if (_cornerCoach?.Map is not { Provisional: false } map) return null;
        TrackTurn? best = null;
        float bestGap = float.MaxValue;
        foreach (var turn in map.Turns)
        {
            float span = map.Forward(turn.Start, turn.End);
            float into = map.Forward(turn.Start, lapDistance);
            float gap = into <= span ? 0 : Math.Min(map.Forward(turn.End, lapDistance), map.Forward(lapDistance, turn.Start));
            if (gap < bestGap) { bestGap = gap; best = turn; }
        }
        return best != null && bestGap <= 150f ? best : null;
    }

    /// <summary>How close (s) another car has to be before a corner run no longer counts as yours.</summary>
    private const float TrafficSeconds = 1.0f;

    /// <summary>A car within this many metres, ahead or behind, is alongside: side by side, the line is not yours.</summary>
    private const float AlongsideMeters = 10f;

    /// <summary>
    /// Is another car in your way? Then Jack does not judge the corner: you were lapping a slower class, being lapped, or
    /// fighting for a position (review of 0.8.2: "the 3rd time you've had a moment in T3" while passing backmarkers).
    ///
    /// In your way is a car within about a second in front of you, or alongside. A car behind counts only in a race, where
    /// you may be defending your line. It used to be any car within a second either way: in a practice at Imola with 48 AI
    /// cars (2 October) 50 of 78 corner runs were "traffic", mostly the GT cars you had just passed and left behind, and
    /// Jack had nothing to coach in the whole session.
    ///
    /// Where the game gives the others' speeds, by the speed you close on each other (the owner, 26 October 2026: "Jack
    /// throws corners away too quickly because of other traffic nearby"): a car following or followed at the same speed a
    /// second apart takes nothing from your line. In your way is a car alongside, one within <see cref="CloseSeconds"/>
    /// (its braking is yours), or one you would reach within <see cref="ReachSeconds"/> at the speed you close in (behind, in
    /// a race: one that would reach you within <see cref="ReachedSeconds"/>).
    /// </summary>
    public static bool TrafficNear(TelemetryData t)
    {
        float length = t.TrackLength;
        if (length < 500f || t.Participants.Length < 2 || GhostsOnly(t)) return false;
        float reach = Math.Max(20f, t.Speed * TrafficSeconds);
        bool race = t.SessionState == SessionState.Race;
        foreach (var p in t.Participants)
        {
            if (!p.IsActive || p.PitMode != PitMode.None || IsPlayer(p, t)) continue;
            float d = p.CurrentLapDistance - t.LapDistance;
            if (d > length / 2f) d -= length;
            else if (d < -length / 2f) d += length;
            // How fast it closes in (m/s, + = coming closer). Unknown when the game gives no speed for other cars: then
            // every car within reach counts, as before.
            bool speedKnown = p.Speed > 0.5f || t.Speed < 5f;
            // Alongside is side by side: a car you fly past (a Hypercar past a GT3 on the straight before the corner) is not in
            // your way. "Traffic in Turn 11, so that one doesn't count" - "Traffic did not hinder me" (LMU Monza, 23 October).
            if (Math.Abs(d) < AlongsideMeters && (!speedKnown || Math.Abs(t.Speed - p.Speed) < AlongsideSpeedMs)) return true;
            float closing = d >= 0 ? t.Speed - p.Speed : p.Speed - t.Speed;
            // A car that pulls away in front, or drops back behind, is not in your way (8 October: "It all depends how
            // fast the traffic is"; a kart race with the field all around made Jack go silent for whole laps).
            if (speedKnown && closing < -PullingAwayMs) continue;
            if (d < 0 && !race) continue;
            float gap = Math.Abs(d);
            if (!speedKnown) { if (gap < reach) return true; continue; }
            if (gap < Math.Max(AlongsideMeters, t.Speed * CloseSeconds)) return true;
            if (closing > 0.5f && gap / closing < (d >= 0 ? ReachSeconds : ReachedSeconds) && gap < reach * 2.5f) return true;
        }
        return false;
    }

    /// <summary>Nearer than this (s at your speed, ahead or behind) a car's braking and line are yours, whatever the speeds.</summary>
    private const float CloseSeconds = 0.35f;

    /// <summary>A car ahead you would reach within this (s, at the speed you close on it) is in your way.</summary>
    private const float ReachSeconds = 2f;

    /// <summary>In a race, a car behind that would reach you within this (s) has you defending.</summary>
    private const float ReachedSeconds = 1.5f;

    /// <summary>
    /// A time trial is driven alone: another car in the list is a ghost. The AMS2 time trial at Curvelo (13 October) had Jack
    /// praise "Good traffic management. Clean pass, no time lost" three times, and its corners could be thrown away as traffic.
    /// </summary>
    public static bool GhostsOnly(TelemetryData t) => t.SessionState == SessionState.TimeAttack;

    /// <summary>A car that gets away from you faster than this (m/s, about 7 km/h) is not traffic.</summary>
    private const float PullingAwayMs = 2f;

    /// <summary>Level with you but this much faster or slower (m/s, about 18 km/h): going by, not side by side.</summary>
    private const float AlongsideSpeedMs = 5f;

    /// <summary>
    /// A car in front, close enough that you brake where it brakes: then Jack does not count you down to the brake point
    /// of your best run (a practice with AI cars on the track). Only in front: a car behind does not move your brake point.
    /// </summary>
    public static bool TrafficAhead(TelemetryData t)
    {
        float length = t.TrackLength;
        if (length < 500f || t.Participants.Length < 2) return false;
        float reach = Math.Max(30f, t.Speed * 1.5f);
        foreach (var p in t.Participants)
        {
            if (!p.IsActive || p.PitMode != PitMode.None || IsPlayer(p, t)) continue;
            float d = p.CurrentLapDistance - t.LapDistance;
            if (d > length / 2f) d -= length;
            else if (d < -length / 2f) d += length;
            if (d > 0 && d < reach) return true;
        }
        return false;
    }

    /// <summary>Laps (LapsCompleted while driving them) with an off or a big moment: not a measure of consistency.</summary>
    private readonly HashSet<int> _offTrackLaps = new();

    /// <summary>
    /// By name or by position: LMU's player name comes from the profile and need not match the name on
    /// the car, and taking yourself for traffic would switch Jack's corner judgement off for good.
    /// </summary>
    private static bool IsPlayer(ParticipantData p, TelemetryData t) =>
        (!string.IsNullOrEmpty(t.PlayerName) && p.Name == t.PlayerName) || (t.Position > 0 && p.RacePosition == t.Position);

    /// <summary>Vanuit OnLapCompleted.</summary>
    private void CornerCoachLapCompleted(float lapTime, float bestLapTime, bool isValid, int lapNumber)
    {
        if (_cornerCoach == null) return;
        bool pb = isValid && (lapTime <= bestLapTime || bestLapTime <= 0);
        _cornerCoach.OnLapTime(lapTime, isValid, pb);
        // A fault in Jack's race tactics must not take the app down at the lap line (bug report #3, 10 Oct 2026): log it.
        try { _raceTactics?.OnLapCompleted(lapTime, isValid, lapNumber); }
        catch (Exception ex) { AppLog.Sync.Append($"[{DateTime.Now:HH:mm:ss.fff}] RaceTactics: lap {lapTime:F3} failed: {ex}{Environment.NewLine}"); }
    }
}
