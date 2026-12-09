using PitCrewSharp.Core.Models;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services;

/// <summary>
/// The thread through a race (the owner, 26 October 2026: Fred has nice things to say, "but it is far from one connected story,
/// interrupted by remarks about the weather, what Fred expects - which he adjusts during the race - and the important race
/// events"). Three beats that come back through the race, between the moments:
///  - Fred's call: who wins it, from the pace and the gaps at the front carried to the finish, and what he expects of the
///    player (catching the car ahead, the car behind coming, or holding the place). He comes back to it every few minutes:
///    the call holds, or he changes it and says why.
///  - the weather as it is: dry and how warm, a hot or a cool track, rain. Only from what the game measures.
///  - the shape of the race: half distance, ten and five laps to go, ten and five minutes left.
/// All from observed timing; the pace is the tracker's (the last two real laps), so nothing is called before lap 3.
/// </summary>
public sealed partial class RaceCommentary
{
    private sealed record Call(string Driver, string Kind, DateTime At);
    private Call? _call;
    private string _playerCall = "";
    private DateTime _nextWeatherTalk, _weatherSaidAt;
    private (float Air, float Track, int Rain)? _weatherSaid;
    private int _callHolds;   // the call confirmed this many times in a row: then it is said less often
    private bool _halfwaySaid;
    private int _lapsToGoSaid = int.MaxValue;
    private double _minutesToGoSaid = double.MaxValue;

    /// <summary>How often Fred comes back to his call (s): every few minutes, more often in commentary mode.</summary>
    private double CallInterval => Continuous ? 240 : 420;
    /// <summary>How often the weather is looked at (s); it is said when it changed, or again after <see cref="WeatherAgain"/>.</summary>
    private double WeatherInterval => Continuous ? 300 : 600;
    /// <summary>The same weather said again after this long (s): "dry, 21 and 28" every five minutes was no news.</summary>
    private double WeatherAgain => Continuous ? 1200 : 1800;

    private void ResetStory()
    {
        _call = null;
        _playerCall = "";
        _nextWeatherTalk = Now.AddSeconds(180);
        _weatherSaidAt = DateTime.MinValue;
        _weatherSaid = null;
        _callHolds = 0;
        _halfwaySaid = false;
        _lapsToGoSaid = int.MaxValue;
        _minutesToGoSaid = double.MaxValue;
    }

    /// <summary>Every frame of a race, after the narrative.</summary>
    private void WatchStory(TelemetryData t, DateTime now)
    {
        if (!_raceRunning || _raceOver || _finalLapSaid) return;
        WatchPhase(t);
        WatchCall(now);
        WatchWeatherTalk(t, now);
    }

    // ── The shape of the race ─────────────────────────────────────────────

    private void WatchPhase(TelemetryData t)
    {
        if (!HasField || !HasRaceLeader || _moments.Any(m => m.Key == "phase")) return;
        if (_lapsInEvent >= 8)
        {
            int left = _lapsInEvent - _leaderLaps;
            // Marked as said when it was said: a gap not measured yet gives the line a moment later, not never
            if (!_halfwaySaid && _leaderLaps >= _lapsInEvent / 2 && left > 1)
            {
                AddPhase(() => _halfwaySaid = FrontLine("race_halfway"));
                return;
            }
            foreach (int mark in new[] { 10, 5 })
            {
                if (left > mark || _lapsToGoSaid <= mark || left < 2 || (mark == 10 && _lapsInEvent < 25) || (mark == 5 && _lapsInEvent < 12))
                    continue;
                AddPhase(() => { bool said = FrontLine("laps_to_go", mark); if (said) _lapsToGoSaid = mark; return said; });
                break;
            }
            return;
        }
        // A timed race (an endurance race has its hours: RaceCommentary.Narrative)
        if (!float.IsFinite(t.SessionDuration) || t.SessionDuration is < 600 or >= 7200 || t.SessionTimeRemaining <= 0) return;
        double remaining = t.SessionTimeRemaining;
        if (!_halfwaySaid && remaining <= t.SessionDuration / 2 && remaining > 120)
        {
            AddPhase(() => _halfwaySaid = FrontLine("race_halfway"));
            return;
        }
        foreach (int minutes in new[] { 10, 5 })
        {
            if (remaining > minutes * 60 || _minutesToGoSaid <= minutes || remaining < 60 || t.SessionDuration < minutes * 60 * 2) continue;
            AddPhase(() => { bool said = FrontLine("minutes_to_go", minutes); if (said) _minutesToGoSaid = minutes; return said; });
            break;
        }
    }

    private void AddPhase(Func<bool> deliver) => Add("phase", 4, false, 30, deliver);

    /// <summary>A phase line with the front of the race: {0} the laps or minutes when given, then the leader, second, the gap.</summary>
    private bool FrontLine(string trigger, int? count = null)
    {
        var f = Multiclass ? ClassField(TopClass).Where(d => !d.Finished).ToList() : Field.Where(d => !d.Finished).ToList();
        if (f.Count < 2 || _tracker?.GapBetween(f[0].Name, f[1].Name) is not float gap) return false;
        var text = count is int n
            ? Line("Fred", trigger, n, new Who(f[0].Name), new Who(f[1].Name), Secs(gap))
            : Line("Fred", trigger, new Who(f[0].Name), new Who(f[1].Name), Secs(gap));
        return text.Length > 0 && Fred(trigger, text, null);
    }

    // ── Fred's call ───────────────────────────────────────────────────────

    private void WatchCall(DateTime now)
    {
        if (!HasField || !HasRaceLeader || _leaderLaps < 3 || _moments.Any(m => m.Key is "call" or "call-player")) return;
        if (_call != null && (now - _call.At).TotalSeconds < CallInterval * (_callHolds >= 2 ? 2 : 1)) return;
        // Still too close to call: no news, nothing said (it was "too close to call" every four minutes in the simulated race)
        if (_call is { Kind: "open" } && Project() is { Kind: "open" }) { _call = _call with { At = now }; return; }
        Add("call", 3, false, 30, SayCall);
    }

    /// <summary>The laps the leader still has to drive: the race's laps, or the time left at the leader's pace; null unknown.</summary>
    private int? LapsLeft()
    {
        if (_lapsInEvent > 0) return Math.Max(0, _lapsInEvent - _leaderLaps);
        if (_raceRemaining is double remaining && Field.FirstOrDefault()?.Pace is float pace && pace > 10)
            return (int)Math.Ceiling(remaining / pace);
        return null;
    }

    /// <summary>
    /// Who wins it on what the timing shows: each of the next three cars behind the leader of the top class, its gap carried
    /// to the finish at the difference in pace (ten laps when the distance is not known). Kind: "leader" (nobody gets there),
    /// "chaser" (one would be through), "open" (the first two within a second on the same pace).
    /// </summary>
    /// <remarks>
    /// A call is not changed lightly (a simulated close race had Fred switch winner every four minutes): a chaser already
    /// called stays the call while it would still get within a second; the leader already called gives way only to a chaser
    /// that would be through by 1.5 s.
    /// </remarks>
    private (ParticipantTracker.Driver Pick, string Kind, ParticipantTracker.Driver Other, float Pace, float Gap)? Project()
    {
        var f = (Multiclass ? ClassField(TopClass) : Field.ToList()).Where(d => !d.Finished && !d.InPit).ToList();
        if (f.Count < 2 || f[0].Pace is not float leaderPace) return null;
        int laps = LapsLeft() ?? 10;
        var chasers = new List<(ParticipantTracker.Driver Driver, float Projected, float Pace, float Gap)>();
        foreach (var c in f.Skip(1).Take(3))
        {
            if (c.Pace is not float pace || _tracker?.GapBetween(f[0].Name, c.Name) is not float gap) continue;
            float quicker = leaderPace - pace;   // a lap, positive: the chaser is quicker
            chasers.Add((c, gap - quicker * laps, quicker, gap));
        }
        if (chasers.Count == 0) return null;
        string current = _call?.Driver ?? "";
        if (chasers.FirstOrDefault(c => c.Driver.Name == current) is { Driver: not null } kept && kept.Projected < 1f && kept.Pace > 0)
            return (kept.Driver, "chaser", f[0], kept.Pace, kept.Gap);
        var best = chasers.MinBy(c => c.Projected);
        float needed = current == f[0].Name ? -1.5f : -0.5f;
        if (best.Projected < needed && best.Pace > 0.1f) return (best.Driver, "chaser", f[0], best.Pace, best.Gap);
        var second = f[1];
        if (_tracker?.GapBetween(f[0].Name, second.Name) is float g && g < 1f && second.Pace is float p2 && Math.Abs(leaderPace - p2) < 0.15f)
            return (f[0], "open", second, leaderPace - p2, g);
        float lead = _tracker?.GapBetween(f[0].Name, second.Name) ?? 0;
        return (f[0], "leader", second, 0, lead);
    }

    private bool SayCall()
    {
        if (Project() is not { } p) return false;
        string text;
        string trigger;
        // "Too close to call" was no pick: the first real call is said as a first call, not as a change of mind
        if (_call == null || _call.Kind == "open" && p.Kind != "open")
        {
            (trigger, text) = p.Kind switch
            {
                "chaser" => ("call_chaser", Line("Fred", "call_chaser", new Who(p.Pick.Name), new Who(p.Other.Name), Secs(p.Pace))),
                "open" => ("call_open", Line("Fred", "call_open", new Who(p.Pick.Name), new Who(p.Other.Name))),
                _ => ("call_leader", Line("Fred", "call_leader", new Who(p.Pick.Name), new Who(p.Other.Name))),
            };
        }
        else if (p.Kind == "open")
        {
            // It has closed up: too close to call now
            (trigger, text) = ("call_open", Line("Fred", "call_open", new Who(p.Pick.Name), new Who(p.Other.Name)));
        }
        else if (p.Pick.Name == _call.Driver)
        {
            // The call stands: the leader holding on, or the chaser still coming
            (trigger, text) = p.Kind == "chaser"
                ? ("call_holds_chasing", Line("Fred", "call_holds_chasing", new Who(p.Pick.Name), Secs(p.Gap), new Who(p.Other.Name), Secs(p.Pace)))
                : ("call_holds", Line("Fred", "call_holds", new Who(p.Pick.Name), Secs(p.Gap)));
        }
        else
        {
            (trigger, text) = ("call_revised", Line("Fred", "call_revised", new Who(_call.Driver), new Who(p.Pick.Name)));
        }
        if (text.Length == 0 || !Fred(trigger, text, null)) return false;
        _callHolds = trigger is "call_holds" or "call_holds_chasing" ? _callHolds + 1 : 0;
        RaceEvent($"Commentator's call: {BoothName(p.Pick.Name)} to win ({p.Kind}).");
        _call = new Call(p.Pick.Name, p.Kind, Now);
        // What he expects of the player, right after: only while the player is part of the story at the front (the first
        // five). From the midfield it made a second prediction about one driver after every call on the race.
        if (_playerRank is >= 1 and <= 5) Add("call-player", 2, false, 25, SayPlayerCall, delaySeconds: 1);
        return true;
    }

    /// <summary>
    /// The player as one of the drivers, in the third person: catching the car ahead in the class within the laps left, the
    /// car behind catching up, or holding the place. Said when it differs from the last time.
    /// </summary>
    private bool SayPlayerCall()
    {
        var me = Field.FirstOrDefault(d => d.IsPlayer);
        if (me == null || me.Finished || me.InPit || me.Pace is not float myPace || _player.Length == 0) return false;
        int laps = LapsLeft() ?? 10;
        var ahead = Field.FirstOrDefault(d => d.Class == me.Class && Rank(d) == Rank(me) - 1);
        var behind = Field.FirstOrDefault(d => d.Class == me.Class && Rank(d) == Rank(me) + 1);
        string key, trigger, text;
        if (ahead?.Pace is float aheadPace && aheadPace - myPace > 0.1f && _tracker?.GapBetween(ahead.Name, me.Name) is float gapAhead
            && gapAhead / (aheadPace - myPace) is float toCatch && toCatch <= laps)
        {
            int n = Math.Max(1, (int)Math.Ceiling(toCatch));
            key = "catch:" + ahead.Name;
            trigger = "call_player_catch";
            text = Line("Fred", trigger, Me(), new Who(ahead.Name), Secs(aheadPace - myPace), n);
        }
        else if (behind?.Pace is float behindPace && myPace - behindPace > 0.1f && _tracker?.GapBetween(me.Name, behind.Name) is float gapBehind
                 && gapBehind / (myPace - behindPace) is float caught && caught <= laps)
        {
            int n = Math.Max(1, (int)Math.Ceiling(caught));
            key = "pressure:" + behind.Name;
            trigger = "call_player_pressure";
            text = Line("Fred", trigger, Me(), new Who(behind.Name), Secs(myPace - behindPace), n);
        }
        else
        {
            key = "steady:" + Rank(me);
            trigger = "call_player_steady";
            text = Line("Fred", trigger, Me(), PosOf(me));
        }
        if (key == _playerCall || text.Length == 0) return false;
        if (!Fred(trigger, text, null)) return false;
        _playerCall = key;
        return true;
    }

    // ── The weather ───────────────────────────────────────────────────────

    private void WatchWeatherTalk(TelemetryData t, DateTime now)
    {
        if (now < _nextWeatherTalk || _moments.Any(m => m.Key == "weather-talk")) return;
        float air = t.AmbientTemp, track = t.TrackTemp, rain = t.RainDensity;
        bool measured = air is > -30 and < 60 && air != 0 || track is > -30 and < 90 && track != 0 || rain > 0.05f;
        if (!measured) return;
        int rainState = rain > 0.5f ? 2 : rain > 0.05f ? 1 : 0;
        bool changed = _weatherSaid is not { } said || said.Rain != rainState
                       || Math.Abs(said.Track - track) >= 3 || Math.Abs(said.Air - air) >= 3;
        if (!changed && (now - _weatherSaidAt).TotalSeconds < WeatherAgain) { _nextWeatherTalk = now.AddSeconds(30); return; }
        _nextWeatherTalk = now.AddSeconds(60);   // not said (a busier moment came first): tried again in a minute
        Add("weather-talk", 1, true, 40, () =>
        {
            string I(float v) => v.ToString("0", L.Culture);
            var (trigger, text) =
                rain > 0.5f ? ("weather_rain_heavy", Line("Fred", "weather_rain_heavy")) :
                rain > 0.05f ? ("weather_rain", Line("Fred", "weather_rain")) :
                track >= 40 ? ("weather_hot", Line("Fred", "weather_hot", I(track))) :
                track is > 0 and < 22 ? ("weather_cool", Line("Fred", "weather_cool", I(track))) :
                air != 0 && track != 0 ? ("weather_now", Line("Fred", "weather_now", I(air), I(track))) :
                ("", "");
            if (text.Length == 0 || !Fred(trigger, text, null)) return false;
            _weatherSaid = (air, track, rainState);
            _weatherSaidAt = Now;
            _nextWeatherTalk = Now.AddSeconds(WeatherInterval);
            return true;
        });
    }
}
