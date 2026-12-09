using PitCrewSharp.Core.Strategy;

namespace PitCrewSharp.Core.Setup;

/// <summary>Wat er aan een auto af te stellen is. Per as (voor/achter) waar dat speelt.</summary>
public enum SetupParam
{
    TyrePressure, Camber, Toe, Caster,
    Springs, AntiRollBar, SlowBump, SlowRebound, FastBump, FastRebound, RideHeight, Packers,
    FrontWing, RearWing,
    BrakeBias, BrakePressure, BrakeDucts, Radiator,
    DiffPower, DiffCoast, DiffPreload, FinalDrive, GearRatios,
    TractionControl, Abs, EngineBraking, EngineMap,
    ThirdSpring, ThirdBumpStop, ThirdSlowBump, ThirdSlowRebound, ThirdFastBump, ThirdFastRebound,
    DiffClutches, SteeringRatio, SteeringLock, TyreCompound, RevLimit, FuelLevel, BoostPressure, FfbMultiplier,
    TractionControlCut, TractionControlSlip, TractionControlLateral, BrakeMigration, EnergyDeploy, EnergyRegen, WeightJacker,
}

public enum Axle { Both, Front, Rear }

/// <summary>
/// De richting van een wijziging. Up is steeds "meer": meer druk, meer
/// negatieve camber, stijver, hoger, meer vleugel, rem naar voren, open
/// koelgaten, meer sper, langere overbrenging, meer ingrijpen.
/// </summary>
public enum Adjust { Up, Down }

/// <summary>
/// What the driver told Carlo about a setting in the car's setup screen (talk-back, 23 October 2026): it is on its highest
/// step, on its lowest, or it cannot be adjusted on this axle.
/// </summary>
public enum SetupLimit { AtMax, AtMin, Fixed }

/// <summary>Wat Carlo in de data zag.</summary>
public enum Symptom
{
    PressureHigh, PressureLow, CamberTooMuch, CamberTooLittle,
    FrontLocking, RearLocking, ExitWheelspin,
    EntryOversteer, MidOversteer, ExitOversteer,
    Understeer, RearHotter,
    Bottoming, BrakesHot, BrakesCold, EngineHot, EngineCold,
    OnLimiter, TopGearUnused, TopGearLong,
    WetConditions,
}

/// <summary>Een voorgestelde wijziging, met de reden en hoe sterk het bewijs is.</summary>
public sealed record SetupChange(SetupParam Param, Axle Axle, Adjust Direction, Symptom Why, float Evidence, int Severity)
{
    /// <summary>De huidige stand, als het spel die laat zien (LMU-setupbestand).</summary>
    public string? Current { get; init; }

    /// <summary>Bestaat deze instelling zeker op deze auto (gelezen uit het spel), of is het een klasse-inschatting?</summary>
    public bool Verified { get; init; }

    /// <summary>
    /// Waar in de ronde het gebeurt (meters vanaf de lijn), de ergste eerst; leeg als het overal is. Carlo zei "the rear of
    /// the car is hitting the ground" zonder waar, en de coureur vroeg zich af of hij niet de voorkant bedoelde (Spa,
    /// 1 oktober: de achterkant, in Eau Rouge en Blanchimont).
    /// </summary>
    public IReadOnlyList<float> Spots { get; init; } = Array.Empty<float>();
}

/// <summary>Wat Carlo bekeek en in orde vond: banden, remmen, balans.</summary>
public enum CheckArea { Tyres, Brakes, Balance }

/// <summary>
/// Iets dat Carlo nakeek en goed vond, met de cijfers erbij. Hij gaf alleen advies over wat er mis was, dus de coureur
/// hoorde niets over spanning, camber of veren en dacht dat Carlo daar niet naar keek (Spa, 1 oktober).
/// Tyres: A = midden, B..C = de randen (°C). Brakes: A = voor, B = achter (°C, hoogste per ronde).
/// </summary>
public sealed record SetupCheck(CheckArea Area, float A = 0, float B = 0, float C = 0);

/// <summary>Carlo's setupadvies na een stint.</summary>
public sealed class SetupAdvice
{
    public List<SetupChange> Changes { get; } = new();

    /// <summary>Dingen die hij zag maar waar deze auto geen knop voor heeft.</summary>
    public List<Symptom> NotAdjustable { get; } = new();

    /// <summary>Wat hij nakeek en in orde vond.</summary>
    public List<SetupCheck> Checks { get; } = new();

    public bool Wet { get; init; }
    public string CarDescription { get; init; } = "";
    public int Laps { get; init; }
    public bool Enough { get; init; }
}

/// <summary>
/// Wat er op deze auto in dit spel af te stellen is.
///
/// Bij LMU en AC komt dat uit de setupbestanden die het spel zelf schrijft -
/// daar staat per instelling of hij verstelbaar is - en dan is het zeker
/// (Verified). Bij AMS2 zijn de setupbestanden binair; daar komt het uit de
/// klassentabel in <see cref="SetupCatalog"/>, aangevuld met wat de
/// telemetrie laat zien (een auto die een TC-stand doorgeeft heeft TC).
/// </summary>
public sealed class CarSetupProfile
{
    public string Game { get; init; } = "";
    public string Car { get; init; } = "";
    public string CarClass { get; init; } = "";
    public HashSet<SetupParam> Adjustable { get; init; } = new();
    public bool Verified { get; init; }

    /// <summary>Waar het vandaan komt: "LMU-setupbestand", "AMS2-klasse GT3", "algemeen".</summary>
    public string Source { get; init; } = "";

    /// <summary>The same for the screen: a text key of the app with its arguments (Source is Dutch, for the logs).</summary>
    public string SourceKey { get; init; } = "";
    public string[] SourceArgs { get; init; } = Array.Empty<string>();

    /// <summary>Huidige standen zoals het spel ze toont, per instelling en as ("P2", "46.0:54.0").</summary>
    public Dictionary<(SetupParam, Axle), string> Current { get; init; } = new();

    /// <summary>
    /// The step a setting is on, as LMU's setup file gives it before the "//" (0 is the first step of the garage's list), per
    /// setting and axle; for the wheels of an axle the highest. Empty for the other games.
    /// </summary>
    public Dictionary<(SetupParam, Axle), int> Steps { get; init; } = new();

    /// <summary>Bandsoorten die deze auto heeft, voor zover bekend.</summary>
    public HashSet<CompoundKind> Compounds { get; init; } = new();

    public bool Has(SetupParam p) => Adjustable.Contains(p);
    public Dictionary<(SetupParam, Axle), SetupCapabilityEvidence> Capabilities { get; } = new();

    public bool IsVerified(SetupParam param, Axle axle)
    {
        var source = Capabilities.GetValueOrDefault((param, axle), Capabilities.GetValueOrDefault((param, Axle.Both))).Source;
        return source == SetupCapabilitySource.Community ? false
            : Verified || source is SetupCapabilitySource.Game or SetupCapabilitySource.Research or SetupCapabilitySource.Own;
    }
    /// <summary>The temperatures this car's brakes work in: the game's own window when it gives one (RaceRoom), otherwise by
    /// material (carbon or steel).</summary>
    public BrakeWindow Brakes => GameBrakes ?? BrakeWindow.For(Game, CarClass);
    /// <summary>The brake window the game gives for this car (BrakeWindow.FromGame), set once the telemetry has shown it.</summary>
    public BrakeWindow? GameBrakes { get; set; }

    /// <summary>
    /// The setting of this axle is on the garage's first step, the lowest: "drop the pressures a step" cannot be done ("Carlo,
    /// the tyre pressure cannot go lower", LMU Ferrari 499P, 23 October 2026), nor "soften the rear anti-roll bar a click" on
    /// a bar that is detached (step 0 of LMU's list: "I have changed the anti-roll bar rear from P1 to detached"). Only for
    /// those two, whose lists run from low to high; other settings' lists may run either way.
    /// </summary>
    public bool AtLowestStep(SetupParam p, Axle a) =>
        p is SetupParam.TyrePressure or SetupParam.AntiRollBar
        && (Steps.TryGetValue((p, a), out var s) && s == 0 || a != Axle.Both && Steps.TryGetValue((p, Axle.Both), out s) && s == 0);

    public bool AtLowestPressure(Axle a) => AtLowestStep(SetupParam.TyrePressure, a);

    /// <summary>What the driver told Carlo in the setup screen, per setting and axle (SetupOverrides keeps it per car).</summary>
    public Dictionary<(SetupParam, Axle), SetupLimit> Limits { get; init; } = new();

    /// <summary>A limit was let go here (Carlo advised the other way, so it will not be on its limit any more): save it.</summary>
    public bool LimitsChanged { get; set; }

    /// <summary>
    /// This change cannot be made: the setting is on its limit that way, or not adjustable on that axle, as the driver said or
    /// as the setup file shows. A change on both axles is blocked when the setting is, or when both axles are.
    /// </summary>
    public bool Blocked(SetupParam p, Axle a, Adjust d)
    {
        if (d == Adjust.Down && AtLowestStep(p, a)) return true;
        bool Fixed(Axle axle) => Capabilities.GetValueOrDefault((p, axle), Capabilities.GetValueOrDefault((p, Axle.Both))).State
                                 == SetupCapabilityState.Fixed;
        // On both axles only when both are fixed: "pressures down all round" still holds for the axle that can change.
        if (a == Axle.Both ? Fixed(Axle.Front) && Fixed(Axle.Rear) : Fixed(a)) return true;
        bool On(Axle limitAxle, Axle optionAxle) => Limits.TryGetValue((p, limitAxle), out var l)
            && (l == SetupLimit.Fixed && SetupCapabilities.Evidence(this, p, optionAxle) !=
                new SetupCapabilityEvidence(SetupCapabilityState.Adjustable, SetupCapabilitySource.Own)
                || l == SetupLimit.AtMax && d == Adjust.Up || l == SetupLimit.AtMin && d == Adjust.Down);
        return a == Axle.Both
            ? On(Axle.Both, a) || On(Axle.Front, Axle.Front) && On(Axle.Rear, Axle.Rear)
            : On(Axle.Both, a) || On(a, a);
    }

    /// <summary>Carlo advises this change: a limit the other way is no limit any more once it is made.</summary>
    public void Advised(SetupParam p, Axle a, Adjust d)
    {
        foreach (var axle in a == Axle.Both ? new[] { Axle.Both, Axle.Front, Axle.Rear } : new[] { a, Axle.Both })
            if (Limits.TryGetValue((p, axle), out var l)
                && (l == SetupLimit.AtMax && d == Adjust.Down || l == SetupLimit.AtMin && d == Adjust.Up))
            {
                Limits.Remove((p, axle));
                LimitsChanged = true;
            }
    }

    public string? CurrentValue(SetupParam p, Axle a) =>
        Current.TryGetValue((p, a), out var v) ? v
        : Current.TryGetValue((p, Axle.Both), out v) ? v : null;
}
