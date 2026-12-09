using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services;

/// <summary>
/// The driver talking back on the voice-note button (TalkBack, 22 October 2026): Carlo answers questions about fuel, laps,
/// the next stop, the gaps and the position from what he knows right now; any coach says a line again; and a coach (or
/// everyone) keeps quiet for a lap.
///
/// An answer goes before the other lines that wait (TtsService.SpeakReply) and past the "how often" setting: the driver asked.
/// Quiet holds for one lap of distance (90 s when there are no laps, ten minutes at most): what is said then is dropped, not
/// saved for later. Carlo still calls the stop and a critical fuel level (his priority 3), and flags still come.
/// </summary>
public partial class CoachingEngine
{
    private const double QuietSecondsWithoutLaps = 90;
    private const double QuietMaxSeconds = 600;

    private readonly Dictionary<string, (float Progress, DateTime Since)> _quiet = new();
    private TelemetryData? _talkBackTick;
    private DateTime _talkBackTickAt = DateTime.MinValue;

    /// <summary>From AnalyzeTelemetry, every frame, in the menu and the garage too.</summary>
    private void NoteTalkBackTick(TelemetryData t)
    {
        _talkBackTick = t;
        _talkBackTickAt = DateTime.UtcNow;
        ChatTick(t);
    }

    private void ResetTalkBack()
    {
        lock (_quiet) _quiet.Clear();
        ResetChat();
    }

    /// <summary>Laps driven as a number (12.4), or -1 without a lap distance.</summary>
    private float TalkBackProgress()
    {
        var t = _talkBackTick;
        if (t == null || t.TrackLength <= 0 || (DateTime.UtcNow - _talkBackTickAt).TotalSeconds > 5) return -1f;
        return t.LapsCompleted + Math.Clamp(t.LapDistance / t.TrackLength, 0f, 0.999f);
    }

    /// <summary>The driver asked this coach to keep quiet, and the lap is not over yet.</summary>
    public bool IsQuiet(string voice)
    {
        lock (_quiet)
        {
            if (_quiet.Count == 0) return false;
            var key = voice;
            if (!_quiet.TryGetValue(key, out var q)) return false;
            double age = (DateTime.UtcNow - q.Since).TotalSeconds;
            float now = TalkBackProgress();
            bool over = age > QuietMaxSeconds
                        || (q.Progress >= 0 && now >= 0 ? now >= q.Progress + 1f || now < q.Progress : age > QuietSecondsWithoutLaps);
            if (!over) return true;
            _quiet.Remove(key);
            AppLog.Sync.Append($"[{DateTime.Now:HH:mm:ss.fff}] TalkBack: {key} may talk again{Environment.NewLine}");
            return false;
        }
    }

    /// <summary>The coaches that keep quiet now.</summary>
    public List<string> QuietCoaches()
    {
        lock (_quiet) return _quiet.Keys.ToList().Where(IsQuiet).ToList();
    }

    /// <summary>
    /// The coaches named go quiet for a lap (<paramref name="quiet"/>) or may talk again. The first of them says so. Returns
    /// what he said, or "" when none of them is on.
    /// </summary>
    public string SetQuiet(IReadOnlyList<string> coaches, bool quiet)
    {
        var on = coaches.Where(c => c switch
        {
            "Jack" => JackEnabled, "Carlo" => CarloEnabled, "Fred" => FredEnabled, _ => false,
        }).Distinct().ToList();
        if (on.Count == 0) return "";
        float progress = TalkBackProgress();
        lock (_quiet)
            foreach (var c in on)
                if (quiet) _quiet[c] = (progress, DateTime.UtcNow);
                else _quiet.Remove(c);
        AppLog.Sync.Append($"[{DateTime.Now:HH:mm:ss.fff}] TalkBack: {string.Join(", ", on)} {(quiet ? $"quiet for a lap (from {progress:0.00})" : "may talk again")}{Environment.NewLine}");

        string voice = on[0];
        var text = _responseManager.GetRandomResponse(voice, quiet ? "talk_quiet" : "talk_again");
        return SayReply(text, voice) ? text : "";
    }

    /// <summary>Say a line again ("repeat that"), in the voice of the coach who said it.</summary>
    public bool SayAgain(string coach, string text) => CoachOn(coach) && SayReply(text, coach);

    /// <summary>Carlo answers a question (fuel, laps, stop, gaps, position). Returns what he said, or "" when he is off.</summary>
    public string AnswerQuestion(TalkBackAsk ask)
    {
        if (!CarloEnabled) return "";
        EnsureEngineer();
        var message = TalkBack.CarloAnswer(ask, TalkBackFactsNow());
        var text = _carloPhrases!.Text(message);
        AppLog.Sync.Append($"[{DateTime.Now:HH:mm:ss.fff}] TalkBack: {ask} -> {string.Join("+", message.Phrases.Select(p => p.Key))}{Environment.NewLine}");
        return SayReply(text, "Carlo") ? text : "";
    }

    /// <summary>
    /// The driver told Carlo about the race (TalkBack.Race): the app has put it in his race plan already (SetRacePlan); he says
    /// back what he took. Returns what he said, or "" when he is off.
    /// </summary>
    public string ConfirmRaceInfo(RaceFacts facts)
    {
        if (!CarloEnabled) return "";
        EnsureEngineer();
        var message = facts.Confirmation();
        var text = _carloPhrases!.Text(message);
        AppLog.Sync.Append($"[{DateTime.Now:HH:mm:ss.fff}] TalkBack: race info -> {string.Join("+", message.Phrases.Select(p => p.Key))}; plan now {_engineer!.Plan.Describe()}{Environment.NewLine}");
        return SayReply(text, "Carlo") ? text : "";
    }

    private bool CoachOn(string coach) => coach switch
    {
        "Jack" => JackEnabled, "Carlo" => CarloEnabled, "Fred" => FredEnabled, _ => false,
    };

    /// <summary>An answer: shown and logged like any line (OnCoachMessage), spoken before the lines that wait.</summary>
    private bool SayReply(string text, string voice)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        text = L.Agree(text);
        _lastCoachMessage = SpeechNow;
        OnCoachMessage?.Invoke(this, (text, voice));
        if (TtsEnabled && _ttsService.SpeechAvailable) _ttsService.SpeakReply(text, voice);
        return true;
    }

    /// <summary>In the car with telemetry (as Carlo's answers see it): out of it his own answers can only say "ask me on track".</summary>
    public bool InCarForTalkBack => TalkBackFactsNow().InCar;

    /// <summary>What Carlo knows now, from the last frame and his race engineer.</summary>
    private TalkBackFacts TalkBackFactsNow()
    {
        var f = new TalkBackFacts();
        var t = _talkBackTick;
        if (t == null || (DateTime.UtcNow - _talkBackTickAt).TotalSeconds > 5
            || t.GameState is not (GameState.IngamePlaying or GameState.IngamePaused or GameState.IngameInMenuTimeTicking))
            return f;

        f.InCar = true;
        f.Race = t.SessionState is SessionState.Race or SessionState.FormationLap;
        f.FuelLitres = t.FuelCapacity > 0 || t.FuelLiters > 0 ? t.FuelLiters : -1f;
        f.LitresPerLap = _engineer?.LitresPerLap ?? 0f;
        f.TimeLeft = t.SessionTimeRemaining;
        f.LapInProgress = t.LapsCompleted + 1;
        float progress = t.LapsCompleted + (t.TrackLength > 0 ? Math.Clamp(t.LapDistance / t.TrackLength, 0f, 0.999f) : 0f);

        var plan = _engineer?.RacePlanNow;
        if (f.Race)
        {
            // Carlo's own count of the race (the clock, the leader, the lap after zero) when he has a plan; else the game's laps.
            float total = plan?.TotalLaps ?? (t.LapsInEvent is > 0 and < 999 ? t.LapsInEvent : 0);
            if (total > 0) f.LapsToGo = MathF.Max(0f, total - progress);
            f.PlanKnown = plan != null;
            f.NextStop = plan?.NextStop;
            if (f.NextStop != null) f.NextStopWork = _engineer!.WorkFor(f.NextStop);
        }

        f.Position = t.Position;
        var field = t.Participants?.Where(p => p.IsActive && !string.IsNullOrEmpty(p.Name)).ToList() ?? new List<ParticipantData>();
        // The field: the most of what the game says (the list can hold fewer cars than the race has).
        f.Cars = Math.Max(Math.Max(field.Count, t.NumParticipants), field.Count > 0 ? field.Max(p => p.RacePosition) : 0);
        if (t.SplitTimeAhead > 0) f.GapAhead = t.SplitTimeAhead;
        if (t.SplitTimeBehind > 0) f.GapBehind = t.SplitTimeBehind;
        if (t.Position > 0)
        {
            f.NameAhead = DriverNames.Surname(field.FirstOrDefault(p => p.RacePosition == t.Position - 1)?.Name ?? "");
            f.NameBehind = DriverNames.Surname(field.FirstOrDefault(p => p.RacePosition == t.Position + 1)?.Name ?? "");
            f.AheadLastLap = field.FirstOrDefault(p => p.RacePosition == t.Position - 1)?.LastLapTime ?? 0f;
            if (t.Position > 1) f.Leader = DriverNames.Surname(field.FirstOrDefault(p => p.RacePosition == 1)?.Name ?? "");
        }
        FillChatFacts(f, t);
        return f;
    }

    /// <summary>The car, the weather, the laps and Carlo's advice, for the questions of TalkBack.Chat.</summary>
    private void FillChatFacts(TalkBackFacts f, TelemetryData t)
    {
        static float Avg(float[]? a, int i, int j) => a is { Length: >= 4 } && a[i] > 0 && a[j] > 0 ? (a[i] + a[j]) / 2f : float.NaN;
        var tyres = t.TyreTempCenter is { Length: >= 4 } c && c.Any(x => x > 0) ? c : t.TyreTemp;
        f.TyreFront = Avg(tyres, 0, 1);
        f.TyreRear = Avg(tyres, 2, 3);
        if (t.TyreWear is { Length: >= 4 } wear) f.TyreWear = wear.Select(TyreWearScale.ToWornFraction).Max();
        f.PressureFront = Avg(t.TyrePressure, 0, 1);
        f.PressureRear = Avg(t.TyrePressure, 2, 3);
        FillCarFacts(f, t, tyres);
        if (t.BrakeTemp is { Length: >= 4 } b && b.Any(x => x > 0))
        {
            f.BrakeFront = MathF.Max(b[0], b[1]);
            f.BrakeRear = MathF.Max(b[2], b[3]);
            // Carlo's window for this car: by brake material, or the game's own (RaceRoom)
            (f.BrakeCold, f.BrakeHot) = (_brakeWindow.Cold, _brakeWindow.Hot);
        }
        f.Rain = t.RainDensity;
        f.RainTrend = RainTrendNow(t.RainDensity);
        f.RainLimits = PitCrewSharp.Core.Strategy.RaceEngineer.RainLimitsFor(_gameName);
        if (t.TrackTemp is > -30 and < 90 && t.TrackTemp != 0) f.TrackTemp = t.TrackTemp;
        if (t.AmbientTemp is > -30 and < 60 && t.AmbientTemp != 0) f.AirTemp = t.AmbientTemp;
        if (_engineer?.Plan is { Weather: PitCrewSharp.Core.Strategy.WeatherForecast.RainExpected, WeatherChangeLap: > 0 } plan) f.ForecastRainLap = plan.WeatherChangeLap;
        f.DamageAero = t.AeroDamage;
        f.DamageEngine = t.EngineDamage;
        if (t.SuspensionDamage is { Length: >= 4 } sus) f.DamageSuspension = sus.Max();
        if (t.SuspensionDamageOverall > 0) f.DamageSuspension = MathF.Max(float.IsNaN(f.DamageSuspension) ? 0 : f.DamageSuspension, t.SuspensionDamageOverall);
        if (t.BrakeDamage is { Length: >= 4 } bd) f.DamageBrakes = bd.Max();
        f.LastLap = ChatLastLap > 0 ? ChatLastLap : t.LastLapTime > 0 ? t.LastLapTime : 0f;
        f.BestLap = ChatBestLap > 0 ? ChatBestLap : t.BestLapTime > 0 ? t.BestLapTime : 0f;
        f.RecentAverage = ChatRecentAverage;
        if (_engineer?.LatestAdvice is { } advice)
        {
            f.SetupAdviceReady = advice.Enough;
            f.SetupChange = advice.Changes.FirstOrDefault();
        }
        if (t.TyreCompound is { Length: > 0 } compound) f.Compound = PitCrewSharp.Core.Strategy.TyreCompounds.Classify(compound[0]);
        // The fastest lap of the session from the game's list; the driver's own best when it is quicker (the list can miss it)
        var fastest = t.Participants?.Where(p => p.IsActive && p.FastestLapTime > 0 && !string.IsNullOrEmpty(p.Name)).MinBy(p => p.FastestLapTime);
        if (fastest != null)
        {
            f.FastestTime = fastest.FastestLapTime;
            f.FastestFullName = fastest.Name;
            f.FastestName = DriverNames.Surname(fastest.Name);
            f.FastestIsYou = !string.IsNullOrWhiteSpace(t.PlayerName) && string.Equals(fastest.Name.Trim(), t.PlayerName.Trim(), StringComparison.OrdinalIgnoreCase);
        }
        if (f.BestLap > 0 && (f.FastestTime <= 0 || f.BestLap < f.FastestTime - 0.0005f))
            (f.FastestTime, f.FastestIsYou) = (f.BestLap, true);
    }
}
