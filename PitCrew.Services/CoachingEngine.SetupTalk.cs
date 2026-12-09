using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Setup;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services;

/// <summary>
/// The driver tells Carlo what the car's setup can do, in its setup screen (the owner, 23 October 2026: "I want to be able to
/// tell Carlo what my available car setup options are when I'm in the car setup screen"): "rear camber is at the maximum", "no
/// traction control on this car", "the tyre pressure can't go lower", or just "it's already at the max" about the change he
/// asked for last (TalkBack.Setup.cs understands it).
///
/// Carlo takes it into the profile of the car he works with now, so his advice leaves it out at once, and into the player's
/// additions for this car (SetupOverrides), so it holds every session after. A limit goes again by itself when he advises the
/// other way (once that is in the car it is no longer on its limit), and "it is adjustable" takes a setting back.
/// </summary>
public partial class CoachingEngine
{
    /// <summary>Settings that are set per axle; the others (a wing, TC, the diff) are one setting whatever axle is said.</summary>
    private static bool PerAxle(SetupParam p) => p is SetupParam.TyrePressure or SetupParam.Camber or SetupParam.Toe
        or SetupParam.Caster or SetupParam.Springs or SetupParam.AntiRollBar or SetupParam.SlowBump or SetupParam.SlowRebound
        or SetupParam.FastBump or SetupParam.FastRebound or SetupParam.RideHeight or SetupParam.Packers or SetupParam.BrakeDucts;

    /// <summary>What the driver said about the setup. Returns what Carlo answered, or "" when he is off.</summary>
    public string TellSetup(SetupFact fact)
    {
        if (!CarloEnabled) return "";
        EnsureEngineer();
        var car = _engineer!.Car;
        string carName = car?.Car is { Length: > 0 } named ? named : _talkBackTick?.CarName ?? "";
        var settings = fact.Params.Count > 0
            ? fact.Params.Select(p => (P: p, A: PerAxle(p) ? fact.Axle : Axle.Both)).Distinct().ToList()
            : _engineer.LastAdvised is { } last ? new List<(SetupParam P, Axle A)> { (last.Param, last.Axle) } : new();
        if (settings.Count == 0 || carName.Length == 0)
        {
            AppLog.Sync.Append($"[{DateTime.Now:HH:mm:ss.fff}] TalkBack: setup {fact.Kind}, but {(carName.Length == 0 ? "no car" : "no setting named and none advised")}{Environment.NewLine}");
            return CarloSays("talk_setup_which", "");
        }

        SetupLimit? limit = fact.Kind switch
        {
            SetupFactKind.AtMax => SetupLimit.AtMax,
            SetupFactKind.AtMin => SetupLimit.AtMin,
            SetupFactKind.Fixed => SetupLimit.Fixed,
            _ => null,
        };
        bool adjustable = fact.Kind == SetupFactKind.Adjustable;
        if (car != null)
            foreach (var (p, a) in settings)
            {
                if (adjustable)
                {
                    car.Adjustable.Add(p);
                    SetupOverrides.ClearEvidence(car, p);
                    foreach (var key in car.Limits.Keys.Where(k => k.Item1 == p).ToList()) car.Limits.Remove(key);
                }
                else if (limit == SetupLimit.Fixed && a == Axle.Both) car.Adjustable.Remove(p);
                else if (limit is { } l) car.Limits[(p, a)] = l;
            }
        SetupOverrides.Remember(CarloOverridesPath, carName, limit, adjustable, settings);
        AppLog.Sync.Append($"[{DateTime.Now:HH:mm:ss.fff}] TalkBack: setup of {carName}: {string.Join(", ", settings.Select(s => $"{s.P} {s.A}"))} {fact.Kind}{(fact.Params.Count == 0 ? " (the change advised last)" : "")}{Environment.NewLine}");

        string trigger = fact.Kind switch
        {
            SetupFactKind.AtMax => "talk_setup_max",
            SetupFactKind.AtMin => "talk_setup_min",
            SetupFactKind.Fixed => "talk_setup_fixed",
            _ => "talk_setup_has",
        };
        return CarloSays(trigger, SettingsPhrase(settings));
    }

    /// <summary>Every engineer tick: a limit Carlo let go (he advised the other way) is let go in the saved additions too.</summary>
    private void SaveSetupLimitsIfChanged()
    {
        if (_engineer?.Car is not { LimitsChanged: true } car) return;
        car.LimitsChanged = false;
        if (car.Car.Length > 0) SetupOverrides.SaveLimits(CarloOverridesPath, car.Car, car.Limits);
    }

    private string CarloSays(string trigger, string setting)
    {
        var template = _responseManager.GetRandomResponse("Carlo", trigger);
        if (string.IsNullOrEmpty(template)) return "";
        var text = SafeFormat(template, setting) ?? "";
        return SayReply(text, "Carlo") ? text : "";
    }

    /// <summary>"the rear camber", "camber op de achteras", "the dampers": the settings as Carlo says them back.</summary>
    private static string SettingsPhrase(List<(SetupParam P, Axle A)> settings)
    {
        var ps = settings.Select(s => s.P).Distinct().ToList();
        bool Is(params SetupParam[] set) => ps.Count == set.Length && set.All(ps.Contains);
        string name = Is(SetupParam.SlowBump, SetupParam.SlowRebound, SetupParam.FastBump, SetupParam.FastRebound) ? L.Get("speech.setup_dampers")
            : Is(SetupParam.DiffPower, SetupParam.DiffCoast, SetupParam.DiffPreload) ? L.Get("speech.setup_diff")
            : Is(SetupParam.FinalDrive, SetupParam.GearRatios) ? L.Get("speech.setup_gearing")
            : JoinNames(ps.Select(SettingName).ToList());
        var axles = settings.Select(s => s.A).Distinct().ToList();
        if (axles.Count != 1 || axles[0] == Axle.Both) return name;
        return L.Get("speech.setup_on_axle", name, L.Get(axles[0] == Axle.Front ? "speech.axle_front" : "speech.axle_rear"));
    }

    private static string JoinNames(List<string> names) => names.Count switch
    {
        0 => "",
        1 => names[0],
        _ => L.Get("speech.work_and", string.Join(", ", names.Take(names.Count - 1)), names[^1]),
    };

    /// <summary>A setting's name as the Carlo tab shows it (ui.setup.param.*), TC and ABS as they are.</summary>
    private static string SettingName(SetupParam p) => p switch
    {
        SetupParam.TractionControl => "TC",
        SetupParam.Abs => "ABS",
        _ => L.Get("ui.setup.param." + string.Concat(p.ToString().Select((c, i) => i > 0 && char.IsUpper(c) ? "_" + char.ToLowerInvariant(c) : char.ToLowerInvariant(c).ToString()))),
    };
}
