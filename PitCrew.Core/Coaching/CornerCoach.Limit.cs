using PitCrewSharp.Core.Setup;

namespace PitCrewSharp.Core.Coaching;

/// <summary>
/// Jack against the car itself (10 November 2026). Everything else he says compares the driver with his own best pass, so a
/// driver who never trusts the car in a fast corner never hears it: his best is as careful as the rest. Here he holds the
/// session's corners against what the car can do (<see cref="CarLimit"/>, measured over every PitCrew driver who drove it;
/// <see cref="LimitUse"/> for how):
///  - once a session in a practice, after enough laps: the kind of corner where the driver uses clearly less of the car than
///    in the others, with the corner to start with, or the brakes when the corners are used and they are not;
///  - a session later, when that share went up: how much grip he found;
///  - when every kind of corner is used alike: that the time left is in the line and the exits.
/// Dry running only, and not in qualifying (no homework there).
/// </summary>
public sealed partial class CornerCoach
{
    /// <summary>The limit of the car being driven; set by the app with the session, null when the car has none.</summary>
    public CarLimit? CarLimit { get; set; }

    /// <summary>Completed laps before Jack looks at the car's limit: every corner needs a handful of passes.</summary>
    public const int LimitMinLaps = 6;

    /// <summary>The share has to move this many points before the same kind of corner is spoken of again.</summary>
    public const float LimitProgressPoints = 3f;

    private bool _limitSaid;
    private bool _limitWet;
    private string _limitLogged = "";
    /// <summary>What Jack said about a car while the app runs (game and car → the verdict, the band and the share): a string of
    /// short sessions hears it once, and again only when it changed.</summary>
    private readonly Dictionary<string, (LimitVerdictKind Kind, GripBand Band, float Percent)> _limitSaidFor = new();

    private void ResetLimit()
    {
        _limitSaid = false;
        _limitWet = false;
        _limitLogged = "";
    }

    /// <summary>How the session stands against the car right now (for the log, the tools and the wrap).</summary>
    public LimitVerdict LimitVerdictNow() =>
        _limitWet || _wet ? LimitVerdict.Nothing : LimitUse.Judge(CarLimit, _sessionRuns.Values);

    /// <summary>At a lap line in a practice: the verdict, once, when there is one and there is time for it.</summary>
    private void BriefLimit()
    {
        _limitWet |= _wet;   // a session with rain in it mixes two grips: nothing about the car's limit then
        if (_limitSaid || CarLimit == null || _mode != CoachMode.Technique || Qualifying || _limitWet) return;
        if (_completedLaps < LimitMinLaps || _map == null || _map.Provisional || !TimeForNewWork) return;
        var verdict = LimitVerdictNow();
        string log = verdict.ToString();
        if (log != _limitLogged)
        {
            _limitLogged = log;
            _out.Log($"grens van de auto ({(CarLimit.FromClass ? "klasse " + CarLimit.Class : CarLimit.Car)}, {CarLimit.Drivers} rijders): {log}");
        }
        if (LimitMessage(verdict, wrap: false) is not { } msg) return;
        _limitSaid = true;
        Enqueue(msg);
    }

    /// <summary>
    /// The line for a verdict, or null when there is nothing (new) to say. Remembers what was said for this car while the
    /// app runs: the same band at about the same share is not said again, a share that went up is progress.
    /// </summary>
    private CoachMessage? LimitMessage(LimitVerdict verdict, bool wrap)
    {
        if (CarLimit is not { } car) return null;
        string key = car.Game + "\n" + (car.FromClass ? "class " + car.Class : car.Car);
        var msg = new CoachMessage { Priority = 3, Topic = "tech-limit", MaxDelay = 240 };

        // What was weak the last time and is clearly better now is progress, whatever today's verdict is (also when that kind
        // of corner is no longer the weak one: the driver should hear that it worked).
        if (_limitSaidFor.TryGetValue(key, out var before) && before.Kind is LimitVerdictKind.CornersWeak or LimitVerdictKind.BrakingWeak
            && MathF.Round(verdict.RelativePercent(before.Band)) is var now && !float.IsNaN(now))
        {
            if (now - before.Percent >= LimitProgressPoints)
            {
                msg.Add("cc_limit_progress_" + BandWord(before.Band), new Percent(before.Percent), new Percent(MathF.Min(100f, now)));
                _limitSaidFor[key] = (before.Kind, before.Band, now);
                return msg;
            }
            // The same kind of corner, about as far off as before: said already.
            if (verdict.Kind == before.Kind && verdict.Band == before.Band) return null;
        }
        if (verdict.Kind == LimitVerdictKind.None) return null;
        if (verdict.Kind == LimitVerdictKind.AllUsed && before.Kind == LimitVerdictKind.AllUsed) return null;
        var band = verdict.Band;
        float percent = MathF.Round(verdict.Percent);

        switch (verdict.Kind)
        {
            case LimitVerdictKind.CornersWeak:
                bool wings = band == GripBand.Fast && car.HasDownforce == true;
                msg.Add(wings ? "cc_limit_fast_aero" : "cc_limit_" + BandWord(band), new Percent(percent));
                if (!wrap && _map != null && LimitUse.WeakestCorner(verdict, band) is { } weakest
                    && _map.TurnByNumber(weakest.Turn) is { } turn)
                    msg.Add("cc_limit_corner", new TurnRef(turn, _map, Short: true));
                break;
            case LimitVerdictKind.BrakingWeak:
                bool aero = car.BrakeAeroGain() is var gain && !float.IsNaN(gain) && gain >= CarLimit.AeroCarFrom;
                msg.Add(aero ? "cc_limit_braking_aero" : "cc_limit_braking", new Percent(percent));
                break;
            case LimitVerdictKind.AllUsed:
                msg.Add("cc_limit_all");
                break;
            default:
                return null;
        }
        _limitSaidFor[key] = (verdict.Kind, band, percent);
        return msg;
    }

    private static string BandWord(GripBand band) => band switch
    {
        GripBand.Slow => "slow",
        GripBand.Medium => "medium",
        GripBand.Fast => "fast",
        _ => "braking",
    };

    /// <summary>For the wrap at the end of a session in which the verdict was not said yet: the same line, without the corner.</summary>
    private void AddLimitWrap(CoachMessage msg)
    {
        _limitWet |= _wet;
        if (_limitSaid || CarLimit == null || Qualifying || _limitWet || _completedLaps < LimitMinLaps) return;
        if (LimitMessage(LimitVerdictNow(), wrap: true) is not { } line) return;
        _limitSaid = true;
        foreach (var phrase in line.Phrases) msg.Add(phrase.Key, phrase.Args);
    }
}
