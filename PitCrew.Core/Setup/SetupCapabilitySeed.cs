using System.Collections.Frozen;
using static PitCrewSharp.Core.Setup.Axle;
using static PitCrewSharp.Core.Setup.SetupCapabilityState;
using static PitCrewSharp.Core.Setup.SetupParam;

namespace PitCrewSharp.Core.Setup;

/// <summary>Garage observations from RaceRoom and AMS2 on 22 November 2026, scoped to the observed car and class.</summary>
public static class SetupCapabilitySeed
{
    private static readonly SetupParam[] MainSuspension =
        [Camber, Toe, Springs, AntiRollBar, SlowBump, SlowRebound, FastBump, FastRebound, RideHeight];

    private static readonly SetupParam[] ThirdSpringAndDampers =
        [ThirdSpring, ThirdSlowBump, ThirdSlowRebound, ThirdFastBump, ThirdFastRebound];

    // RaceRoom model 12790, class 12770. The earlier DTM model has the same display name.
    private static readonly FrozenDictionary<(SetupParam, Axle), SetupCapabilityState> BmwDtm2024 = Observe(
        (Both, Adjustable, [BrakeBias, BrakePressure, DiffPreload, EngineBraking, EngineMap, FfbMultiplier,
            RearWing, TractionControl, TractionControlCut, TractionControlSlip, TractionControlLateral]),
        (Front, Adjustable, [.. MainSuspension, TyrePressure, Abs]),
        (Rear, Adjustable, [.. MainSuspension, TyrePressure, Abs]),
        (Both, Fixed, [FrontWing, GearRatios, FinalDrive, RevLimit]),
        (Front, Fixed, [TyreCompound]),
        (Rear, Fixed, [TyreCompound]));

    // The current game's class ID still says Gen2. The observed vehicle is specifically the Hybrid Gen3.
    private static readonly FrozenDictionary<(SetupParam, Axle), SetupCapabilityState> FormulaUltimateGen3 = Observe(
        (Both, Adjustable, [BrakeBias, BoostPressure, DiffClutches, DiffPreload, DiffPower, DiffCoast,
            EngineBraking, EngineMap, FuelLevel, Radiator, SteeringLock, Caster, FrontWing, RearWing]),
        (Front, Adjustable, [.. MainSuspension, .. ThirdSpringAndDampers, ThirdBumpStop, Packers]),
        (Rear, Adjustable, [.. MainSuspension, .. ThirdSpringAndDampers, ThirdBumpStop, Packers]),
        (Both, Fixed, [Abs, TractionControl]));

    private static readonly FrozenDictionary<(SetupParam, Axle), SetupCapabilityState> GinettaG58Gen2 = Observe(
        (Both, Adjustable, [Abs, BrakeBias, DiffClutches, DiffPreload, DiffPower, DiffCoast, EngineBraking,
            EngineMap, FuelLevel, Radiator, SteeringLock, TractionControl]),
        (Front, Adjustable, [.. MainSuspension, ThirdBumpStop, Packers]),
        (Rear, Adjustable, [.. MainSuspension, ThirdBumpStop, Packers]),
        (Both, Fixed, [BoostPressure, Caster]),
        (Front, Fixed, ThirdSpringAndDampers),
        (Rear, Fixed, ThirdSpringAndDampers));

    private static readonly FrozenDictionary<(SetupParam, Axle), SetupCapabilityState> AudiR8LmsGt3 = Observe(
        (Both, Adjustable, [Abs, DiffClutches, DiffPreload, EngineBraking, EngineMap, FuelLevel, Radiator, TractionControl]),
        (Both, Fixed, [BoostPressure, DiffPower, DiffCoast]));

    public static IReadOnlyDictionary<(SetupParam, Axle), SetupCapabilityState> For(SetupCapabilityCar car)
    {
        bool Is(string? actual, string expected) => string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);
        if (Is(car.Game, "RaceRoom") && Is(car.Car, "BMW M4 GT3 DTM") && Is(car.CarClass, "DTM 2024"))
            return BmwDtm2024;

        if (Is(car.Game, "AMS2"))
        {
            if (Is(car.Car, "Formula Ultimate Hybrid Gen3") && Is(car.CarClass, "F-Ultimate_Gen2"))
                return FormulaUltimateGen3;
            if (Is(car.Car, "Ginetta G58 Gen2") && Is(car.CarClass, "P1Gen2"))
                return GinettaG58Gen2;
            if (Is(car.Car, "Audi R8 LMS GT3") && Is(car.CarClass, "GT3"))
                return AudiR8LmsGt3;
        }

        return FrozenDictionary<(SetupParam, Axle), SetupCapabilityState>.Empty;
    }

    private static FrozenDictionary<(SetupParam, Axle), SetupCapabilityState> Observe(
        params (Axle Axle, SetupCapabilityState State, SetupParam[] Parameters)[] observations)
    {
        var settings = new Dictionary<(SetupParam, Axle), SetupCapabilityState>();
        foreach (var (axle, state, parameters) in observations)
            foreach (var parameter in parameters)
                settings.Add((parameter, axle), state);
        return settings.ToFrozenDictionary();
    }
}
