using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.Strategy;

namespace PitCrewSharp.Services;

/// <summary>
/// Talking with the coaches (TalkBack.Chat; the owner, 23 October 2026: "make the coaches chatbots that can react on any race
/// related input"). Carlo's answers come from TalkBack.CarloAnswer with the facts of TalkBackFactsNow; here are Jack's
/// questions about the driving, Fred's look at the race, and what any coach says back to thanks, a radio check, a feeling.
/// </summary>
public partial class CoachingEngine
{
    /// <summary>The laps of this session (time, valid), for "how was that lap?" and the pace.</summary>
    private readonly List<(int Lap, float Time, bool Valid)> _chatLaps = new();
    /// <summary>Rain samples of the last two minutes, for which way it goes.</summary>
    private readonly Queue<(DateTime At, float Rain)> _chatRain = new();

    private void ChatLapCompleted(float lapTime, int lapNumber, bool valid)
    {
        if (lapTime <= 0 || DriftMode) return;
        _chatLaps.Add((lapNumber, lapTime, valid));
        if (_chatLaps.Count > 100) _chatLaps.RemoveAt(0);
    }

    private void ChatTick(TelemetryData t)
    {
        var now = DateTime.UtcNow;
        if (_chatRain.Count == 0 || (now - _chatRain.Last().At).TotalSeconds >= 2) _chatRain.Enqueue((now, t.RainDensity));
        while (_chatRain.Count > 0 && (now - _chatRain.Peek().At).TotalSeconds > 120) _chatRain.Dequeue();
    }

    private void ResetChat()
    {
        _chatLaps.Clear();
        _chatRain.Clear();
        lock (_muted) _muted.Clear();
        lock (_lastSpoken) _lastSpoken.Clear();
    }

    // ── "Stop telling me that" ──

    /// <summary>Lines (trigger or first phrase) the driver asked not to hear again this session.</summary>
    private readonly HashSet<string> _muted = new();
    /// <summary>The last line each coach said through Speak: its trigger and time.</summary>
    private readonly Dictionary<string, (string Key, DateTime At)> _lastSpoken = new();
    /// <summary>"Stop telling me that" is about a line said this recently (seconds).</summary>
    private const double MuteWindowSeconds = 30;

    private bool IsMuted(string key) { lock (_muted) return _muted.Contains(key); }

    /// <summary>Calls that stay whatever the driver says: fuel and box calls that cannot wait, damage and punctures, flags,
    /// rejoining traffic. (The spotter and the off-track safety calls cannot be muted at all: they do not go through Speak.)</summary>
    private static readonly string[] KeepTalkingParts =
        { "critical", "box_now", "box_in", "fcy_box", "rain_box", "puncture", "damage", "flag", "fuel_low", "stay_out_impossible", "rejoin" };
    private static bool KeepsTalking(string key) => KeepTalkingParts.Any(key.Contains);

    /// <summary>
    /// "Stop telling me that", "I know": the last line (of the coach named), said in the last 30 s, is not said again this
    /// session, and that coach says so. A call that keeps talking (KeepsTalking) stays, and he says that too. Fred's commentary
    /// only when he is named: unnamed, the driver means a coach talking to him. Returns what was said, or "".
    /// </summary>
    public string MuteLast(string named)
    {
        List<(string Voice, string Key, DateTime At)> lines;
        lock (_lastSpoken) lines = _lastSpoken.Select(l => (l.Key, l.Value.Key, l.Value.At)).ToList();
        if (_cornerVoice is { LastKey: { } key } voice) lines.Add(("Jack", key, voice.LastLine));
        var last = lines.Where(l => (SpeechNow - l.At).TotalSeconds <= MuteWindowSeconds
                                    && (named.Length == 0 ? l.Voice != "Fred" : l.Voice == named))
                        .OrderByDescending(l => l.At).FirstOrDefault();
        string coach = last.Key != null ? last.Voice : named.Length > 0 ? named : AnswererFor("", "");
        string answer = last.Key == null ? "talk_mute_none" : KeepsTalking(last.Key) ? "talk_mute_cant" : "talk_mute_ok";
        if (answer == "talk_mute_ok") lock (_muted) _muted.Add(last.Key!);
        AppLog.Sync.Append($"[{DateTime.Now:HH:mm:ss.fff}] TalkBack: mute {(last.Key ?? "nothing")} ({coach}) -> {answer}{Environment.NewLine}");
        if (coach.Length == 0 || !CoachOn(coach)) return "";
        var text = _responseManager.GetRandomResponse(coach, answer);
        return !string.IsNullOrEmpty(text) && SayReply(text, coach) ? text : "";
    }

    /// <summary>A coach's talk-back line by its trigger ("talk_ai_wait"), said as an answer. Returns it, or "".</summary>
    public string SayTalkLine(string coach, string trigger)
    {
        if (!CoachOn(coach)) return "";
        var text = _responseManager.GetRandomResponse(coach, trigger);
        return !string.IsNullOrEmpty(text) && SayReply(text, coach) ? text : "";
    }

    /// <summary>Rain against a minute ago or more: +1 heavier, -1 easing, 0 the same (or not enough to tell).</summary>
    private int RainTrendNow(float rain)
    {
        var now = DateTime.UtcNow;
        var old = _chatRain.FirstOrDefault(x => (now - x.At).TotalSeconds >= 60);
        if (old.At == default) return 0;
        float d = rain - old.Rain;
        return d >= 0.03f ? 1 : d <= -0.03f ? -1 : 0;
    }

    private float ChatLastLap => _chatLaps.Count > 0 ? _chatLaps[^1].Time : 0f;
    private float ChatBestLap => _chatLaps.Where(l => l.Valid).Select(l => l.Time).DefaultIfEmpty(0f).Min();
    /// <summary>The average of the last three valid laps (fewer at the start).</summary>
    private float ChatRecentAverage => _chatLaps.Where(l => l.Valid).TakeLast(3).Select(l => l.Time).DefaultIfEmpty(0f).Average();

    /// <summary>Jack on the driving: how it goes, where the time is, where to brake, the last lap, what to work on. Returns what
    /// he said ("" when he did not answer: then it stays a note).</summary>
    public string AskJack(TalkBackRequest r)
    {
        if (!JackEnabled) return "";
        var coach = _cornerCoach;
        // How it goes needs only the laps; the corner questions need the corner coach
        if (coach == null && r.Ask != TalkBackAsk.HowAmIDoing) return "";
        CoachMessage? m = r.Ask switch
        {
            TalkBackAsk.HowAmIDoing => HowAmIDoing(coach),
            TalkBackAsk.WhereLosing => coach!.WhereLosing(),
            TalkBackAsk.BrakePoint => coach!.BrakePointFor(r.Corner is { } ask && coach.Map is { } map ? TalkBack.TurnFor(ask, map) : null),
            TalkBackAsk.HowWasLap => coach!.LapReview(ChatLastLap, ChatBestLap),
            TalkBackAsk.WhatToWorkOn => coach!.WhatToWorkOn(),
            TalkBackAsk.TrackLimits => coach!.WhereLapsAreTaken(),
            _ => null,
        };
        AppLog.Sync.Append($"[{DateTime.Now:HH:mm:ss.fff}] TalkBack: Jack {r.Ask} -> {(m == null ? "corner work started" : string.Join("+", m.Phrases.Select(p => p.Key)))}{Environment.NewLine}");
        // "What should I work on?" with no corner yet: Jack starts on one, and his intro is the answer
        if (m == null) return r.Ask == TalkBackAsk.WhatToWorkOn ? "Corner started" : "";
        var text = (_cornerVoice?.Phrases ?? new CornerCoachPhrases(_responseManager)).Text(m);
        return SayReply(text, "Jack") ? text : "";
    }

    private CoachMessage HowAmIDoing(CornerCoach? coach)
    {
        var m = new CoachMessage { Priority = 3, Topic = "talkback" };
        float last = ChatLastLap, best = ChatBestLap;
        if (last <= 0) return m.Add("talk_doing_early");
        if (RaceSessionNow && _talkBackTick is { Position: > 0 } t) m.Add("talk_doing_race", new RacePosition(t.Position), new LapTimeValue(last));
        else if (best <= 0 || last <= best + 0.005f) m.Add("talk_doing_last_best", new LapTimeValue(last));
        else m.Add("talk_doing_best", new LapTimeValue(best), new Seconds(last - best));
        if (!RaceSessionNow && coach?.FocusLine() is { } focus) m.Phrases.AddRange(focus.Phrases);
        return m;
    }

    /// <summary>
    /// What a coach says back to thanks, a radio check, a feeling or "my bad": the coach named, else the one who spoke last,
    /// else Jack. Returns what was said, or "".
    /// </summary>
    public string React(TalkBackRequest r, string lastCoach)
    {
        string key = r.Ask switch
        {
            TalkBackAsk.Thanks => "talk_thanks",
            TalkBackAsk.RadioCheck => "talk_radio_check",
            TalkBackAsk.Frustrated => "talk_frustrated",
            TalkBackAsk.Tired => RaceSessionNow ? "talk_tired_race" : "talk_tired",
            TalkBackAsk.Happy => "talk_happy",
            TalkBackAsk.Sorry => "talk_sorry",
            _ => "",
        };
        if (key.Length == 0) return "";
        var order = new[] { r.Coach, lastCoach, "Jack", "Carlo", "Fred" }.Where(c => c is "Jack" or "Carlo" or "Fred").Distinct();
        foreach (var coach in order)
        {
            if (!CoachOn(coach)) continue;
            var text = _responseManager.GetRandomResponse(coach, key);
            if (string.IsNullOrEmpty(text)) continue;
            AppLog.Sync.Append($"[{DateTime.Now:HH:mm:ss.fff}] TalkBack: {r.Ask} -> {coach} {key}{Environment.NewLine}");
            return SayReply(text, coach) ? text : "";
        }
        return "";
    }

    /// <summary>An answer from elsewhere (the AI, MainWindow.TalkBack) in a coach's voice, when that coach is on. False when not said.</summary>
    public bool SayAnswer(string text, string coach) => CoachOn(coach) && SayReply(text, coach);

    /// <summary>Who answers a question the rules don't know: the coach named, else the one heard last, else Jack in practice and
    /// Carlo in a race; the first of them that is on.</summary>
    public string AnswererFor(string named, string lastCoach)
    {
        foreach (var coach in new[] { named, lastCoach, RaceSessionNow ? "Carlo" : "Jack", "Jack", "Carlo", "Fred" })
            if (coach is "Jack" or "Carlo" or "Fred" && CoachOn(coach)) return coach;
        return "";
    }

    /// <summary>"Fred, how's the race?": the leader and the driver's place, in Fred's words (third person, as he commentates).
    /// Outside a race he says there is none; with Fred off, Carlo names the leader. Returns what was said, or "".</summary>
    public string AskFred(TalkBackRequest r)
    {
        if (!FredEnabled) return r.Ask is TalkBackAsk.Leader or TalkBackAsk.FastestLap ? AnswerQuestion(r.Ask) : "";
        string text;
        if (!RaceSessionNow) text = _responseManager.GetRandomResponse("Fred", "talk_fred_no_race") ?? "";
        else
        {
            var f = TalkBackFactsNow();
            text = r.Ask == TalkBackAsk.FastestLap ? _commentary.FastestLine(f.FastestFullName, f.FastestTime, f.FastestIsYou)
                                                   : _commentary.StatusLine(f.Leader, f.Position);
        }
        AppLog.Sync.Append($"[{DateTime.Now:HH:mm:ss.fff}] TalkBack: Fred {r.Ask} -> {(text.Length > 0 ? "answered" : "nothing")}{Environment.NewLine}");
        return SayReply(text, "Fred") ? text : "";
    }
}
