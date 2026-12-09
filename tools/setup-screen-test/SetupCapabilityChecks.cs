using PitCrewSharp.Core.Setup;
using PitCrewSharp.Core.Setup.Screen;
using static PitCrewSharp.Core.Setup.Axle;
using static PitCrewSharp.Core.Setup.SetupCapabilityState;
using static PitCrewSharp.Core.Setup.SetupParam;

internal static class SetupCapabilityChecks
{
    public static void Run(Action<bool, string> check)
    {
        var bmw = SetupCapabilityCar.From("RaceRoom Racing Experience", "BMW M4 GT3 DTM", "DTM 2024")!.Value;
        var bmwSeed = SetupCapabilitySeed.For(bmw);
        check(bmwSeed.GetValueOrDefault((BrakeBias, Both)) == Adjustable
              && bmwSeed.GetValueOrDefault((FrontWing, Both)) == Fixed,
            "RaceRoom DTM 2024 seed records the measured brake bias and fixed front downforce");
        check(SetupCapabilitySeed.For(bmw with { CarClass = "DTM 2023" }).Count == 0
              && SetupCapabilitySeed.For(bmw with { CarClass = "" }).Count == 0,
            "RaceRoom seed does not cross into the same model name in a different or unknown class");
        check(SetupCapabilityCar.From("RR", bmw.Car, bmw.CarClass)?.Matches(bmw) == true
              && SetupCapabilityCar.From("RR", bmw.Car, "") == null,
            "RR alias has the same RaceRoom identity and also requires the class");
        var rally = SetupCapabilityCar.From("Assetto Corsa Rally", "test car", "")!.Value;
        var original = SetupCapabilityCar.From("Assetto Corsa", "test car", "")!.Value;
        check(rally.Game == "Assetto Corsa Rally" && !rally.Matches(original),
            "Assetto Corsa Rally setup evidence is isolated from Assetto Corsa");

        CheckRaceRoomScreenMemory(bmw, check);

        var formula = SetupCapabilityCar.From("Automobilista 2", "Formula Ultimate Hybrid Gen3", "F-Ultimate_Gen2")!.Value;
        var ginetta = SetupCapabilityCar.From("Automobilista 2", "Ginetta G58 Gen2", "P1Gen2")!.Value;
        var formulaSeed = SetupCapabilitySeed.For(formula);
        var ginettaSeed = SetupCapabilitySeed.For(ginetta);
        check(formulaSeed.GetValueOrDefault((ThirdSpring, Front)) == Adjustable
              && formulaSeed.GetValueOrDefault((ThirdFastRebound, Rear)) == Adjustable
              && ginettaSeed.GetValueOrDefault((ThirdSpring, Front)) == Fixed
              && ginettaSeed.GetValueOrDefault((ThirdFastRebound, Rear)) == Fixed
              && ginettaSeed.GetValueOrDefault((ThirdBumpStop, Rear)) == Adjustable,
            "AMS2 Formula and Ginetta have different third suspension controls");

        var profile = new CarSetupProfile { Game = bmw.Game, Car = bmw.Car, CarClass = bmw.CarClass, Verified = true };
        var votes = new Dictionary<(SetupParam, Axle), SetupCapabilityState>
        {
            [(FrontWing, Both)] = Adjustable,
            [(ThirdSpring, Front)] = Fixed,
            [(ThirdSpring, Rear)] = Adjustable,
        };
        SetupCapabilities.Apply(profile, SetupCapabilitySource.Community, votes);
        check(profile.Has(ThirdSpring) && profile.Blocked(ThirdSpring, Front, Adjust.Up)
              && !profile.Blocked(ThirdSpring, Rear, Adjust.Up),
            "a fixed front control does not hide or block the adjustable rear control");
        check(!profile.IsVerified(ThirdSpring, Rear),
            "a community-only control stays unverified even on a profile verified by the game");

        SetupCapabilities.Apply(profile, SetupCapabilitySource.Research, bmwSeed);
        check(!profile.Has(FrontWing) && profile.Blocked(FrontWing, Front, Adjust.Up)
              && SetupCapabilities.Evidence(profile, FrontWing, Both).Source == SetupCapabilitySource.Research,
            "the observed fixed front wing takes priority over a community report");

        SetupCapabilities.Apply(profile, SetupCapabilitySource.Own,
            new Dictionary<(SetupParam, Axle), SetupCapabilityState> { [(FrontWing, Both)] = Adjustable });
        check(profile.Has(FrontWing) && !profile.Blocked(FrontWing, Front, Adjust.Up)
              && SetupCapabilities.Evidence(profile, FrontWing, Both).Source == SetupCapabilitySource.Own,
            "the player's correction takes effect for their current profile");
    }

    private static void CheckRaceRoomScreenMemory(SetupCapabilityCar bmw, Action<bool, string> check)
    {
        var path = Path.Combine(Path.GetTempPath(), $"pitcrew-setup-capabilities-{Guid.NewGuid():N}.json");
        try
        {
            var memory = new SetupScreenMemory(path);
            var reading = new SetupScreenReading([new(BrakeBias, Both, "brake bias", "99.50/0.50 %", false)]);
            var profile = new CarSetupProfile { Game = bmw.Game, Car = bmw.Car, CarClass = bmw.CarClass };
            memory.Merge(bmw.Game, bmw.Car, reading, DateTime.UtcNow);
            check(!memory.Apply(profile, bmw.Game, bmw.Car, out _, bmw.CarClass, allowLegacy: false),
                "RaceRoom ignores old screen evidence when it cannot identify the class");

            memory.Merge(bmw.Game, bmw.Car, reading, DateTime.UtcNow, bmw.CarClass);
            var reloaded = new SetupScreenMemory(path);
            check(reloaded.Apply(profile, bmw.Game, bmw.Car, out var result, bmw.CarClass, allowLegacy: false)
                  && result.CurrentValue(BrakeBias, Both) == "99.50/0.50 %"
                  && !reloaded.Apply(profile, bmw.Game, bmw.Car, out _, "DTM 2023", allowLegacy: false),
                "RaceRoom retains and applies new screen evidence only to the exact class");
        }
        finally
        {
            File.Delete(path);
        }
    }
}
