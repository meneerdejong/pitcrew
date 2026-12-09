using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.Setup;
using PitCrewSharp.Core.SharedMemory;

namespace PitCrewSharp.Services;

/// <summary>
/// How a session is practised, from the driving research (Docs/research/driving-coaching.md §7, §8 and §10.5-10.7):
///
///  - Short blocks: after 40 minutes of driving Jack suggests a break and a look at the replay ("30-45 minute blocks").
///  - Racing teaches more than solo laps: five clean laps in a row in practice is race-ready (Arnout), and Jack says so.
///  - The 90% stint: two spins or offs within three laps and Jack asks for three calm laps (same lines, earlier brakes,
///    smooth throttle), then for building back up.
///  - Ownership: after a race with an incident, Jack points at the lap to watch in the replay and asks what you could have
///    done differently ("assuming the incident was your fault gives you control").
///  - Setup as a coaching lever (Carlo): a calmer car after repeated spins in practice, a sharper one when the lap times
///    have stood still for three sessions while you drive consistently (Arnout's setup step-up).
/// </summary>
public partial class CoachingEngine
{
    private const double BlockMinutes = 40;
    private const int RaceReadyLaps = 5;
    private const int NinetyIncidents = 2;
    private const int NinetyWindowLaps = 3;
    private const int NinetyCleanLaps = 3;
    private const int CalmerSpins = 3;
    private const int SharperAfterLaps = 8;

    private double _drivenSeconds;
    private double _drivenTick = double.NaN;
    private bool _blockSaid;

    private int _cleanStreak;
    private bool _raceReadySaid;

    /// <summary>The spins and offs, by <see cref="_practiceLaps"/> at the time (the game's lap number goes back at a restart).</summary>
    private readonly List<int> _incidentLaps = new();
    private bool _incidentThisLap;
    private bool _incidentNow;
    private double _lastIncidentAt = double.NegativeInfinity;
    private int _spinsThisSession;
    private bool _ninetyActive;
    private double _ninetyAskedAt = double.NaN;
    /// <summary>Laps completed in this session, counted up only: the game's own count goes back at a restart (time attack, a
    /// return to the garage), and the 90% stint counted on it held Jack's corner work back for 45 minutes in the Curvelo
    /// replay of 17 Oct.</summary>
    private int _practiceLaps;
    /// <summary>The lap count at the off that asked for the 90% stint: the line waits for the next lap (see UpdatePractice).</summary>
    private int _ninetyAskedLap;
    /// <summary>At least this long after the off before the 90% line, so the off itself is named first (s).</summary>
    private const double NinetyAfterOffSeconds = 15;

    /// <summary>When Jack last asked to calm down (the 90% stint, a ragged lap), and when he last gave a race tip to push a
    /// corner: the two are never said in one breath (Kansai replays of 17 Oct, "give me three calm laps" and "a good moment
    /// to work on something" at the same line, twice in one race).</summary>
    private double _calmAskedAt = double.NegativeInfinity;
    private double _raceTipAt = double.NegativeInfinity;

    /// <summary>When Jack last said the lap times are coming down. Once in six minutes is enough: an AC practice of another
    /// player had it three times in six minutes between the corner tips (the same-tip guard only remembers six lines), and 11 of
    /// 904 replayed sessions had it twice within five minutes (night of 26 October 2026).</summary>
    private double _trendPraisedAt = double.NegativeInfinity;
    private const double TrendPraiseSeconds = 360;
    private const double CalmHoldSeconds = 150;
    private const double TipThenCalmSeconds = 30;

    /// <summary>The 90% stint is asked for or running (at most this many laps): no new corner work meanwhile.</summary>
    private const int CalmStintMaxLaps = 4;
    private const double CalmStintMaxSeconds = 480;
    private int _ninetyStartedLap;
    private bool CalmStint => !double.IsNaN(_ninetyAskedAt)
        || _ninetyActive && _practiceLaps - _ninetyStartedLap < CalmStintMaxLaps && PracticeNow - _calmAskedAt < CalmStintMaxSeconds;

    /// <summary>Jack's race tips wait while he has asked for calm laps.</summary>
    private bool HoldRaceTips => CalmStint || PracticeNow - _calmAskedAt < CalmHoldSeconds;
    private double _calmerAskedAt = double.NaN;
    /// <summary>How long a line that waits for a free moment stays worth saying (s).</summary>
    private const double PendingSeconds = 45;
    private int _ninetyClean;
    private int _ninetySaidLap = -100;
    private int? _ownershipLap;
    private bool _ownershipSaid;

    private bool _calmerSaid;
    private bool _sharperSaid;
    private float[] _previousBests = Array.Empty<float>();
    private float _sessionBest = float.MaxValue;
    private readonly List<float> _validLaps = new();

    /// <summary>
    /// What the app knows of earlier sessions with this car on this track: the corner Jack worked on last time (checked
    /// first), and the best laps of the last practice sessions, newest first (for Carlo's plateau).
    /// </summary>
    public void SetPracticeContext(int? lastFocusTurn, IReadOnlyList<float> previousBests)
    {
        if (_cornerCoach != null) _cornerCoach.PreferredTurn = lastFocusTurn;
        _previousBests = previousBests.Where(b => b > 0).ToArray();
    }

    /// <summary>A new corner for Jack to work on: the app saves it for the next session.</summary>
    public event Action<int, FindingKind, SkillRung>? OnCoachFocus;

    private bool PracticeSession => _sessionType is SessionState.Practice or SessionState.Test or SessionState.TimeAttack
                                                  or SessionState.Qualify;

    /// <summary>The coaches' clock in seconds (the session's own time in a replay, see CornerClock).</summary>
    private double PracticeNow => CornerClock?.Invoke() ?? _cornerClock.Elapsed.TotalSeconds;

    /// <summary>Every tick: driving time, spins and offs.</summary>
    private void UpdatePractice(TelemetryData t)
    {
        if (DriftMode || RallyMode) return;
        double now = PracticeNow;
        bool driving = t.IsRacing && t.PitMode == PitMode.None && t.Speed > 5f;
        if (driving && !double.IsNaN(_drivenTick))
            _drivenSeconds += Math.Clamp(now - _drivenTick, 0, 0.5);
        _drivenTick = driving ? now : double.NaN;

        if (!_blockSaid && PracticeSession && _drivenSeconds >= BlockMinutes * 60)
            _blockSaid = SayJack("jack_block_break");

        // A spin or an off, counted once (the car can stay off or keep turning for a while).
        bool spinning = RaceAwareness.IsSpinning(t);
        bool incident = t.IsRacing && t.PitMode == PitMode.None && (spinning || RaceAwareness.IsOff(t));
        if (incident && !_incidentNow && now - _lastIncidentAt > 8)
        {
            _lastIncidentAt = now;
            OnOwnIncident(t, spinning);
        }
        _incidentNow = incident;

        // Waiting lines: said at the first free moment, or not at all once the moment has passed.
        // The 90% stint waits for the next lap: said at the moment of the off it came before the off itself ("take it down a
        // notch", a second later "you're off at Turn 4", then "that's twice now at Turn 4": three lines for one off in every
        // race replay of 17 Oct). On the new lap, after the off has been named, it is the start of the calm stint.
        if (!double.IsNaN(_ninetyAskedAt))
        {
            // A whole lap without a moment to say it, or no lap finished in five minutes (restarts): no longer about that off
            if (_practiceLaps > _ninetyAskedLap + 1 || now - _ninetyAskedAt > 300) _ninetyAskedAt = double.NaN;
            else if (_practiceLaps > _ninetyAskedLap && now - _ninetyAskedAt >= NinetyAfterOffSeconds && !_incidentNow
                     && now - _raceTipAt >= TipThenCalmSeconds && SayJack("jack_ninety_percent"))
            {
                _calmAskedAt = now;
                _ninetyStartedLap = _practiceLaps;
                _ninetyActive = true;
                _ninetyClean = 0;
                _ninetyAskedAt = double.NaN;
            }
        }
        if (!double.IsNaN(_calmerAskedAt))
        {
            if (now - _calmerAskedAt > PendingSeconds) _calmerAskedAt = double.NaN;
            else if (SayCarloSetup(calmer: true))
            {
                _calmerSaid = true;
                _calmerAskedAt = double.NaN;
            }
        }
    }

    private void OnOwnIncident(TelemetryData t, bool spin)
    {
        _cornerCoach?.NoteIncident();
        int lap = t.LapsCompleted;
        _incidentLaps.Add(_practiceLaps);
        _incidentThisLap = true;
        _cleanStreak = 0;
        _ninetyClean = 0;
        if (spin) _spinsThisSession++;
        if (_sessionType == SessionState.Race) _ownershipLap ??= lap + 1;

        // Two within three laps: ask for a calm stint (not twice within ten laps).
        int recent = _incidentLaps.Count(l => l >= _practiceLaps - (NinetyWindowLaps - 1));
        // Only where there are laps to give away: practice, test, time trial. In a race or in qualifying nobody drives three
        // laps at ninety percent, and in the ACC race of 11 November 2026 Jack asked for it with a car behind (SessionPolicy).
        if (DrillSession && !_ninetyActive && double.IsNaN(_ninetyAskedAt) && recent >= NinetyIncidents && _practiceLaps - _ninetySaidLap >= 10)
        {
            _ninetyAskedAt = PracticeNow;
            _ninetyAskedLap = _practiceLaps;
            _ninetySaidLap = _practiceLaps;
        }

        // Spinning again and again in practice: a calmer car to learn on (Carlo, once).
        if (!_calmerSaid && double.IsNaN(_calmerAskedAt) && PracticeSession && _spinsThisSession >= CalmerSpins)
            _calmerAskedAt = PracticeNow;
    }

    /// <summary>From OnLapCompleted: streaks, the calm stint and the plateau.</summary>
    private void PracticeLapCompleted(float lapTime, int lapNumber, bool isValid)
    {
        _practiceLaps++;
        if (DriftMode || RallyMode) return;
        // LapsCompleted was lapNumber - 1 while the lap was driven
        bool clean = isValid && lapTime > 0 && !_incidentThisLap && !_offTrackLaps.Contains(lapNumber - 1);
        _incidentThisLap = false;

        if (_ninetyActive)
        {
            _ninetyClean = clean ? _ninetyClean + 1 : 0;
            if (_ninetyClean >= NinetyCleanLaps && SayJack("jack_ninety_done")) _ninetyActive = false;
        }

        // A valid lap that is the best of the session: the calm stint asked for after the offs is no longer needed (Kansai
        // replays, 17 Oct: "Best lap of your race so far" or "Outstanding!" for a personal best, then "Let's take it down a
        // notch"). Also when the lap had a small moment of its own: it was still the quickest.
        if (!double.IsNaN(_ninetyAskedAt) && isValid && lapTime > 0 && lapTime < _sessionBest) _ninetyAskedAt = double.NaN;

        _cleanStreak = clean ? _cleanStreak + 1 : 0;
        if (!_raceReadySaid && _cleanStreak >= RaceReadyLaps && _sessionType is SessionState.Practice or SessionState.Test
                or SessionState.TimeAttack)
            _raceReadySaid = SayJack("jack_race_ready");

        if (isValid && lapTime > 0)
        {
            _validLaps.Add(lapTime);
            _sessionBest = Math.Min(_sessionBest, lapTime);
        }
        if (!_sharperSaid && PracticeSession && _validLaps.Count >= SharperAfterLaps && Plateau())
            _sharperSaid = SayCarloSetup(calmer: false);
    }

    /// <summary>
    /// The lap times have stood still: the last three sessions with this car here within 0.3 s of each other, this one no
    /// quicker than them, and the laps consistent (spread under half a second, no more than one spin). Then a sharper car for
    /// one session forces the precision that the safe one lets slide (Arnout: "the safe car feels understeery = progress").
    /// </summary>
    private bool Plateau()
    {
        if (_previousBests.Length < 3 || _spinsThisSession > 1 || _sessionBest == float.MaxValue) return false;
        var last = _previousBests.Take(3).ToArray();
        if (last.Max() - last.Min() > 0.3f) return false;
        if (_sessionBest < last.Min() - 0.2f) return false;   // still improving
        float spread = SkillLadder.LapSpread(_validLaps);
        return !float.IsNaN(spread) && spread < 0.5f;
    }

    private double _finishedAt = double.NaN;

    /// <summary>Every tick, also after the flag: twenty seconds after you finish (Fred and Ed have had their say) the ownership prompt.</summary>
    private void CheckRaceFinished(TelemetryData t)
    {
        if (_sessionType != SessionState.Race || DriftMode || RallyMode || t.RaceState != RaceState.Finished)
        {
            _finishedAt = double.NaN;
            return;
        }
        if (double.IsNaN(_finishedAt)) _finishedAt = PracticeNow;
        else if (PracticeNow - _finishedAt > 20) RaceFinishedOwnership();
    }

    /// <summary>The race is over: one incident worth a look at the replay, as a question you can do something with.</summary>
    private void RaceFinishedOwnership()
    {
        if (_ownershipSaid || _ownershipLap is not int lap) return;
        _ownershipSaid = true;
        var msg = _responseManager.GetRandomResponse("Jack", "jack_ownership");
        if (string.IsNullOrEmpty(msg)) return;
        Speak(SafeFormat(msg, lap) ?? msg, "Jack", "jack_ownership");
    }

    private bool SayJack(string trigger)
    {
        if (!JackEnabled || !CanSpeak(trigger)) return false;
        var msg = _responseManager.GetRandomResponse("Jack", trigger);
        return !string.IsNullOrEmpty(msg) && Speak(msg, "Jack", trigger);
    }

    /// <summary>
    /// Carlo on the car as a training tool: one step, in the words of his setup advice, that this car can actually make.
    /// Calmer: a softer rear anti-roll bar, more rear wing or more traction control. Sharper: the other way.
    /// </summary>
    private bool SayCarloSetup(bool calmer)
    {
        if (!CarloEnabled) return false;
        string trigger = calmer ? "carlo_calmer_setup" : "carlo_sharper_setup";
        if (!CanSpeak(trigger)) return false;
        var car = _engineer?.Car;
        SetupChange? step = null;
        if (car != null && _carloPhrases != null)
        {
            // The first step this car has that Carlo has not advised already in this session: in the Laguna Seca practice of
            // 21 October the calmer car came after "soften the rear anti-roll bar" four times and "add a click of rear wing",
            // and was the anti-roll bar once more.
            var steps = new[]
            {
                new SetupChange(SetupParam.AntiRollBar, Axle.Rear, calmer ? Adjust.Down : Adjust.Up, Symptom.ExitOversteer, 0, 1),
                new SetupChange(SetupParam.RearWing, Axle.Rear, calmer ? Adjust.Up : Adjust.Down, Symptom.ExitOversteer, 0, 1),
                new SetupChange(SetupParam.TractionControl, Axle.Both, calmer ? Adjust.Up : Adjust.Down, Symptom.ExitWheelspin, 0, 1),
            };
            var has = steps.Where(s => car.Has(s.Param)).ToList();
            step = has.FirstOrDefault(s => _engineer?.HasAdvised(s.Param, s.Axle, s.Direction) != true);
            // Everything this car can do that way has been said: nothing new to add
            if (step == null && has.Count > 0) return false;
        }
        string line;
        if (step != null && _responseManager.GetRandomResponse("Carlo", trigger) is { Length: > 0 } template)
            line = SafeFormat(template, _carloPhrases!.Describe(step)) ?? template;
        else if (_responseManager.GetRandomResponse("Carlo", trigger + "_generic") is { Length: > 0 } generic)
            line = generic;
        else return false;
        return Speak(line, "Carlo", trigger);
    }

    /// <summary>A new session: the practice counters start over (the context from the app comes in afterwards).</summary>
    private void ResetPractice()
    {
        _drivenSeconds = 0;
        _drivenTick = double.NaN;
        _blockSaid = false;
        _cleanStreak = 0;
        _raceReadySaid = false;
        _incidentLaps.Clear();
        _incidentThisLap = false;
        _incidentNow = false;
        _lastIncidentAt = double.NegativeInfinity;
        _spinsThisSession = 0;
        _ninetyActive = false;
        _ninetyAskedAt = double.NaN;
        _calmerAskedAt = double.NaN;
        _calmAskedAt = double.NegativeInfinity;
        _raceTipAt = double.NegativeInfinity;
        _trendPraisedAt = double.NegativeInfinity;
        _practiceLaps = 0;
        _ninetyClean = 0;
        _ninetySaidLap = -100;
        _ownershipLap = null;
        _ownershipSaid = false;
        _calmerSaid = false;
        _sharperSaid = false;
        _previousBests = Array.Empty<float>();
        _sessionBest = float.MaxValue;
        _validLaps.Clear();
        _finishedAt = double.NaN;
    }
}
