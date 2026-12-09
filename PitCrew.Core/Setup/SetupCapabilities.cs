namespace PitCrewSharp.Core.Setup;

public enum SetupCapabilityState { Unknown, Adjustable, Fixed }

public enum SetupCapabilitySource { Unknown, Class, Game, Research, Community, Disputed, Own }

public readonly record struct SetupCapabilityEvidence(SetupCapabilityState State, SetupCapabilitySource Source);

public readonly record struct SetupCapabilityCar(string Game, string Car, string CarClass)
{
    public static SetupCapabilityCar? From(string game, string car, string carClass)
    {
        game = game?.Trim() ?? "";
        car = car?.Trim() ?? "";
        carClass = carClass?.Trim() ?? "";
        if (game.Length is 0 or > 64 || car.Length is 0 or > 160 || carClass.Length > 160
            || game.Any(char.IsControl) || car.Any(char.IsControl) || carClass.Any(char.IsControl)) return null;
        game = game.ToUpperInvariant() switch
        {
            "AMS2" or "AUTOMOBILISTA 2" or "AUTOMOBILISTA2" => "AMS2",
            "RACEROOM" or "RACE ROOM" or "RACEROOM RACING EXPERIENCE" or "R3E" or "RR" => "RaceRoom",
            "LE MANS ULTIMATE" or "LMU" => "LMU",
            "ASSETTO CORSA" or "AC" => "AC",
            "ASSETTO CORSA COMPETIZIONE" or "ACC" => "ACC",
            "ASSETTO CORSA EVO" or "AC EVO" => "Assetto Corsa EVO",
            "ASSETTO CORSA RALLY" or "AC RALLY" or "ACR" => "Assetto Corsa Rally",
            _ => game,
        };
        if (game == "RaceRoom" && carClass.Length == 0) return null;
        return new(game, car, carClass);
    }

    public bool Matches(SetupCapabilityCar other) =>
        string.Equals(Game, other.Game, StringComparison.OrdinalIgnoreCase)
        && string.Equals(Car, other.Car, StringComparison.OrdinalIgnoreCase)
        && string.Equals(CarClass, other.CarClass, StringComparison.OrdinalIgnoreCase);
}

public static class SetupCapabilities
{
    public static IEnumerable<Axle> Axles(SetupParam param) => param switch
    {
        SetupParam.TyrePressure or SetupParam.Camber or SetupParam.Toe or SetupParam.Springs
            or SetupParam.AntiRollBar or SetupParam.SlowBump or SetupParam.SlowRebound or SetupParam.FastBump
            or SetupParam.FastRebound or SetupParam.RideHeight or SetupParam.Packers or SetupParam.BrakeDucts
            or SetupParam.TyreCompound or SetupParam.Abs or SetupParam.ThirdSpring or SetupParam.ThirdBumpStop
            or SetupParam.ThirdSlowBump or SetupParam.ThirdSlowRebound or SetupParam.ThirdFastBump or SetupParam.ThirdFastRebound
            => new[] { Axle.Front, Axle.Rear },
        _ => new[] { Axle.Both },
    };

    public static void Apply(CarSetupProfile profile, SetupCapabilitySource source,
        IEnumerable<KeyValuePair<(SetupParam, Axle), SetupCapabilityState>> settings)
    {
        foreach (var group in settings.GroupBy(item => item.Key.Item1))
        {
            var param = group.Key;
            var axes = Axles(param).ToArray();
            foreach (var (original, state) in group.OrderBy(item => item.Key.Item2 != Axle.Both))
            {
                if (state == SetupCapabilityState.Unknown) continue;
                var slot = (param, axes is [Axle.Both] ? Axle.Both : original.Item2);
                profile.Capabilities[slot] = new(state, source);
                if (slot.Item2 == Axle.Both)
                    foreach (var axle in axes) profile.Capabilities[(param, axle)] = new(state, source);
                if (state == SetupCapabilityState.Adjustable && source == SetupCapabilitySource.Own
                    && profile.Limits.GetValueOrDefault(slot) == SetupLimit.Fixed)
                    profile.Limits.Remove(slot);
            }
            var states = axes.Select(axle => Evidence(profile, param, axle).State).ToArray();
            if (states.Contains(SetupCapabilityState.Adjustable)) profile.Adjustable.Add(param);
            else if (states.All(state => state == SetupCapabilityState.Fixed)) profile.Adjustable.Remove(param);
        }
    }

    public static SetupCapabilityEvidence Evidence(CarSetupProfile profile, SetupParam param, Axle axle) =>
        profile.Capabilities.GetValueOrDefault((param, axle), profile.Capabilities.GetValueOrDefault((param, Axle.Both)));
}
