using PitCrewSharp.Core.Models;

namespace PitCrewSharp.Services;

/// <summary>
/// A broadcast remembers what it saw, then comes back to the outcome. Everything here is observed in this continuous
/// segment: no inferred driver intentions, tyre changes, real-world identity, darkness or unseen earlier race history.
/// Bounded state survives a long race; StartSession (including a replay seek) starts a new segment.
/// </summary>
public sealed partial class RaceCommentary
{
    private sealed class DriverStory
    {
        public int Rank, WorstRank, Stops, CheckpointLap;
        public bool InPit;
        public DateTime Seen, Checkpoint, LastRecovery;
    }

    private readonly Dictionary<string, DriverStory> _stories = new();
    private readonly Queue<string> _raceEvents = new();
    private DateTime _lastNarrativeTick, _lastStintStory, _lastRecoveryStory;
    /// <summary>
    /// At most one recovery story this often across the field. Per driver only, a 20-car sprint race made a third of Fred's lines
    /// "X has won back 3 places since the earlier check" (the owner's ACC race at Zandvoort and the simulated race, 26 October
    /// 2026), ahead of the race order and the battles.
    /// </summary>
    private const double RecoveryStoryGap = 90;
    /// <summary>
    /// The stories of a long race, recovered places and stints, from this long (s): a sprint still had six to eight recovery
    /// lines in fifteen laps, a tenth of Fred's lines, places back after the pit stops (the commentary simulator, 26 October
    /// 2026; the report of that night).
    /// </summary>
    private const double LongRaceSeconds = 45 * 60;

    /// <summary>A race of <see cref="LongRaceSeconds"/> or more: by its clock, else its laps at the field's best lap. Not
    /// known: not long.</summary>
    private bool LongRace
    {
        get
        {
            if (_raceElapsed is double elapsed && _raceRemaining is double remaining) return elapsed + remaining >= LongRaceSeconds;
            float best = Field.Where(d => d.BestLap > 0).Select(d => d.BestLap).DefaultIfEmpty(0).Min();
            return _lapsInEvent > 0 && best > 0 && _lapsInEvent * best >= LongRaceSeconds;
        }
    }
    private double? _raceElapsed, _raceRemaining;
    private float? _raceRain, _raceTrackTemperature;
    private int _raceHour = -1, _closingPhase, _narrativeTurn, _stintTurn;
    private string _storyLeader = "";
    private float? _temperatureBaseline;

    private static readonly string[] NarrativeAngles =
    {
        "Follow up an earlier observed event: what has actually changed for that driver since then?",
        "Compare the class leaders' observed pit-stop counts. Different counts do not establish a net race order.",
        "Pick a midfield driver who has not just been discussed; explain their observed progress.",
        "Explain how the current measured weather could affect the racing; mark consequences as possibilities.",
        "Connect one supplied circuit background fact to the present race, only when relevant.",
        "Describe a current close contest and what is at stake in that class, without predicting its outcome.",
        "Recap the race phase and an unresolved contest, using only the supplied clock and events.",
        "Describe the latest observed stint or recovery. A pit stop does not prove new tyres or refuelling.",
    };

    private void ResetNarrative()
    {
        _stories.Clear();
        _raceEvents.Clear();
        _lastNarrativeTick = DateTime.MinValue;
        _lastStintStory = Now;
        _lastRecoveryStory = DateTime.MinValue;
        _raceElapsed = _raceRemaining = null;
        _raceRain = _raceTrackTemperature = _temperatureBaseline = null;
        _raceHour = -1;
        _closingPhase = _narrativeTurn = _stintTurn = 0;
        _storyLeader = "";
    }

    private void RaceEvent(string fact)
    {
        _raceEvents.Enqueue(fact);
        while (_raceEvents.Count > 48) _raceEvents.Dequeue();
    }

    private void WatchNarrative(TelemetryData t, DateTime now)
    {
        if (!_raceRunning || _raceOver || (now - _lastNarrativeTick).TotalSeconds < 1) return;
        _lastNarrativeTick = now;

        // A zero clock is often an unavailable value. Never invent an hour, sunrise or a timed finish from it.
        bool timed = float.IsFinite(t.SessionDuration) && float.IsFinite(t.SessionTimeRemaining)
            && t.SessionDuration > 0 && t.SessionTimeRemaining > 0 && t.SessionTimeRemaining <= t.SessionDuration;
        _raceElapsed = timed ? t.SessionDuration - t.SessionTimeRemaining : null;
        _raceRemaining = timed ? t.SessionTimeRemaining : null;
        _raceRain = float.IsFinite(t.RainDensity) && t.RainDensity is >= 0 and <= 1 ? t.RainDensity : null;
        _raceTrackTemperature = float.IsFinite(t.TrackTemp) && t.TrackTemp is > -30 and < 90 && t.TrackTemp != 0
            ? t.TrackTemp : null;

        if (_raceElapsed is double elapsed)
        {
            int hour = (int)(elapsed / 3600);
            if (_raceHour >= 0 && hour > _raceHour)
            {
                int milestone = hour;
                Add("story-hour", 3, true, 40, () => Fred("endurance_hour",
                    Line("Fred", "endurance_hour", milestone), null));
                RaceEvent($"Race clock passed {hour} completed hours.");
            }
            _raceHour = hour;
            int phase = t.SessionDuration >= 7200 && t.SessionTimeRemaining <= 900 ? 2
                : t.SessionDuration >= 7200 && t.SessionTimeRemaining <= 3600 ? 1 : 0;
            if (phase > _closingPhase)
            {
                string trigger = phase == 2 ? "endurance_final_quarter" : "endurance_final_hour";
                Add("story-closing", 6, false, 30, () => Fred(trigger, Line("Fred", trigger), null));
                RaceEvent(phase == 2 ? "Race clock: at most 15 minutes remain, plus any finishing lap."
                    : "Race clock: at most 60 minutes remain, plus any finishing lap.");
            }
            _closingPhase = phase;
        }

        if (_raceTrackTemperature is float temperature)
        {
            _temperatureBaseline ??= temperature;
            if (Math.Abs(temperature - _temperatureBaseline.Value) >= 5)
            {
                RaceEvent(FormattableString.Invariant($"Measured track temperature changed from {_temperatureBaseline:0} to {temperature:0} C."));
                string trigger = temperature < _temperatureBaseline ? "endurance_track_cooling" : "endurance_track_warming";
                _temperatureBaseline = temperature;
                Add("story-temperature", 2, true, 30,
                    () => Fred(trigger, Line("Fred", trigger, temperature.ToString("0", System.Globalization.CultureInfo.InvariantCulture)), null));
            }
        }

        var field = Field;
        if (field.Count < 2) return;
        string leader = field[0].Name;
        if (HasRaceLeader && _storyLeader.Length > 0 && leader != _storyLeader && _tracker?.SameVehicle(_storyLeader, leader) != true)
            RaceEvent($"Observed overall lead changed from {BoothName(_storyLeader)} to {BoothName(leader)}.");
        if (HasRaceLeader) _storyLeader = leader;

        foreach (var d in field)
        {
            int rank = Rank(d);
            if (rank <= 0) continue;
            if (!_stories.TryGetValue(d.Name, out var s))
            {
                // Also bound memory if a server continuously cycles new drivers into one session.
                if (_stories.Count >= 128) _stories.Remove(_stories.MinBy(x => x.Value.Seen).Key);
                _stories[d.Name] = s = new DriverStory
                {
                    Rank = rank, WorstRank = rank, Stops = d.PitStops, InPit = d.InPit,
                    CheckpointLap = d.LapsCompleted, Checkpoint = now, LastRecovery = now,
                };
            }
            s.Seen = now;
            string place = Multiclass ? $"class P{rank} in {d.Class}" : $"P{rank}";
            if (d.InPit && !s.InPit)
                RaceEvent($"{BoothName(d.Name)} entered the pits from {place}.");
            if (!d.InPit && s.InPit)
                RaceEvent($"{BoothName(d.Name)} returned to the track in {place}; {d.PitStops} observed stops.");
            s.InPit = d.InPit;
            s.Stops = d.PitStops;
            s.WorstRank = Math.Max(s.WorstRank, rank);
            int recovered = s.WorstRank - rank;
            if (LongRace && !d.InPit && !d.Finished && recovered >= 3 && (now - s.LastRecovery).TotalMinutes >= 5
                && (now - _lastRecoveryStory).TotalSeconds >= RecoveryStoryGap && !_moments.Any(m => m.Key.StartsWith("story-recovery:")))
            {
                string name = d.Name;
                int from = s.WorstRank;
                Add("story-recovery:" + name, 2, true, 20, () =>
                {
                    var current = Field.FirstOrDefault(c => c.Name == name);
                    if (current == null || current.InPit || Rank(current) != rank) return false;
                    if (!Fred("endurance_recovery", Line("Fred", "endurance_recovery", new Who(name),
                        recovered, PosOf(current)), null)) return false;
                    RaceEvent($"{BoothName(name)} recovered from {(Multiclass ? "class " : "")}P{from} to P{rank} during this observed segment.");
                    s.WorstRank = rank;
                    s.LastRecovery = Now;
                    _lastRecoveryStory = Now;
                    return true;
                });
            }
            s.Rank = rank;
        }

        // New facts keep this alive after hour 2 and hour 23, without replaying a finite bank of anecdotes.
        if (!LongRace || (now - _lastStintStory).TotalMinutes < 10 || _moments.Any(m => m.Priority >= 4)) return;
        var eligible = field.Where(d => !d.InPit && !d.Finished && _stories.TryGetValue(d.Name, out var s)
            && (now - s.Checkpoint).TotalMinutes >= 10 && d.LapsCompleted - s.CheckpointLap >= 2).ToList();
        if (eligible.Count == 0) return;
        var driver = eligible[_stintTurn % eligible.Count];
        string picked = driver.Name;
        Add("story-stint", 2, true, 30, () =>
        {
            var current = Field.FirstOrDefault(d => d.Name == picked);
            if (current == null || current.InPit || current.Finished || !_stories.TryGetValue(picked, out var s)) return false;
            int laps = current.LapsCompleted - s.CheckpointLap;
            if (laps < 2 || !Fred("endurance_stint", Line("Fred", "endurance_stint", new Who(picked), laps, PosOf(current)), null)) return false;
            RaceEvent($"{BoothName(picked)} completed {laps} laps since the previous observed checkpoint; now {(Multiclass ? "class " : "")}P{Rank(current)}.");
            s.CheckpointLap = current.LapsCompleted;
            s.Checkpoint = Now;
            _lastStintStory = Now;
            _stintTurn++;
            return true;
        });
    }
}
