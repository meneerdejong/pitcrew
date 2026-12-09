using PitCrewSharp.Core.Coaching;

namespace PitCrewSharp.Core.Experiments;

/// <summary>
/// Which variant of a proef a pass or a lap was: from what the driver did, not from what they were asked, so a pass that
/// was neither one nor the other clearly does not count. Corner variants compare a pass with what the driver normally does
/// in that corner (the reference: a median over their clean passes), because every corner and every car is different.
/// The ids are the ones the proef definitions use (Docs/experiments).
/// </summary>
public static class ExperimentVariants
{
    public const string Straight = "straight", Trail = "trail";
    /// <summary>Still on the brake this far past the turn-in (metres): trail braking.</summary>
    public const float TrailPastTurnIn = 10f;

    /// <summary>Braking done before the car turns in (straight) or carried past the turn-in (trail). Null otherwise.</summary>
    public static string? BrakeStyle(CornerRun run, TrackCornerMap map)
    {
        if (!run.Braked || run.BrakeRelease is not float release || run.TurnIn is not float turnIn) return null;
        float past = map.Delta(turnIn, release);
        if (past >= TrailPastTurnIn) return Trail;
        if (past <= 0f) return Straight;
        return null;
    }

    public const string Normal = "normal", Faster = "faster";
    /// <summary>This much over the usual speed at the slowest point (km/h) is the "faster" variant.</summary>
    public const float ApexFasterKph = 3f;
    /// <summary>Within this much of the usual speed (km/h) is the "normal" variant.</summary>
    public const float ApexNormalKph = 1f;

    /// <summary>The speed at the slowest point against the usual one. Null in between.</summary>
    public static string? ApexSpeed(CornerRun run, float usualKph)
    {
        float d = run.MinSpeedKph - usualKph;
        if (d >= ApexFasterKph) return Faster;
        if (MathF.Abs(d) <= ApexNormalKph) return Normal;
        return null;
    }

    public const string Early = "early", Late = "late";
    /// <summary>This much earlier or later than usual (metres) is a different throttle point.</summary>
    public const float ThrottleShiftMetres = 10f;

    /// <summary>Where the throttle comes on, from the slowest point (metres, negative before it). Null without a throttle point.</summary>
    public static float? ThrottleFromApex(CornerRun run, TrackCornerMap map) =>
        run.ThrottleOn is float on ? map.Delta(run.ApexPoint, on) : null;

    /// <summary>On the throttle earlier or later than usual (<paramref name="usualMetres"/> from the apex). Null in between.</summary>
    public static string? ThrottleTiming(CornerRun run, TrackCornerMap map, float usualMetres)
    {
        if (ThrottleFromApex(run, map) is not float at) return null;
        float d = at - usualMetres;
        if (d <= -ThrottleShiftMetres) return Early;
        if (d >= ThrottleShiftMetres) return Late;
        return null;
    }

    public const string Base = "base", Forward = "forward", Rearward = "rearward";
    /// <summary>A brake bias this much (share of the front, 0..1) off the base setting is a variant; a proef asks for 2%.</summary>
    public const float BiasStep = 0.015f;
    /// <summary>Within this much of the base the lap is on the base setting.</summary>
    public const float BiasSame = 0.004f;

    /// <summary>The brake bias of a lap (the front share the game reports) against the driver's base setting. Null in between.</summary>
    public static string? BrakeBias(float lapBias, float baseBias)
    {
        if (!(lapBias > 0) || !(baseBias > 0)) return null;
        float d = lapBias - baseBias;
        if (d >= BiasStep) return Forward;
        if (d <= -BiasStep) return Rearward;
        if (MathF.Abs(d) <= BiasSame) return Base;
        return null;
    }

    public const string Cold = "cold", Warm = "warm";
    /// <summary>Laps on new or cold tyres after leaving the pits, counting the first full lap as 1.</summary>
    public const int ColdLaps = 2;
    /// <summary>From this lap after leaving the pits the tyres count as warm.</summary>
    public const int WarmFrom = 4;

    /// <summary>A lap on cold tyres (the first after the pits) or warm ones. Null for the laps in between.</summary>
    public static string? TyreWarmth(int lapSincePits) =>
        lapSincePits >= 1 && lapSincePits <= ColdLaps ? Cold : lapSincePits >= WarmFrom ? Warm : null;
}

/// <summary>The measures a proef can compare, by the id the definitions use. NaN when the pass does not have it.</summary>
public static class ExperimentMeasures
{
    public static readonly string[] Ids =
        { "tech_time", "corner_time", "min_speed", "exit_speed", "entry_speed", "peak_decel", "transition_grip", "apex_grip", "exit_grip" };

    /// <summary>For each measure whether more is better (a higher speed) or worse (a longer time).</summary>
    public static bool HigherIsBetter(string id) => id is not ("tech_time" or "corner_time");

    public static float Value(string id, CornerRun run) => id switch
    {
        "tech_time" => run.TechTime,
        "corner_time" => run.CornerTime,
        "min_speed" => run.MinSpeedKph,
        "exit_speed" => run.ExitSpeed * 3.6f,
        "entry_speed" => run.EntrySpeed * 3.6f,
        "peak_decel" => run.PeakDecel,
        "transition_grip" => run.TransitionGrip,
        "apex_grip" => run.ApexLat,
        "exit_grip" => run.ExitGrip,
        _ => float.NaN,
    };

    /// <summary>The unit a measure is shown in.</summary>
    public static string Unit(string id) => id switch
    {
        "tech_time" or "corner_time" => "s",
        "min_speed" or "exit_speed" or "entry_speed" => "km/h",
        _ => "m/s²",
    };
}
