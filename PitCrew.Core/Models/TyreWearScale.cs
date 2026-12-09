namespace PitCrewSharp.Core.Models;

/// <summary>
/// Tyre wear as PitCrew works with it: the worn fraction, 0 new and 1 finished (what AMS2 and LMU give).
///
/// Assetto Corsa reports something else: the grip left on the tyre's wear curve, in percent: 100 when new, falling as the tyre
/// wears (a road car on road tyres lost about one point in five laps of Magione). That went through as it was: Carlo called an
/// AC tyre "10000% worn", and where it was divided by 100 an AC tyre never wore at all (28 September 2026). A tyre with 94 %
/// of its grip left is finished: that is about the grip loss at which drivers pit.
/// Older AC recordings hold the raw value too; <see cref="ToWornFraction"/> recognises it (a fraction never exceeds 1).
/// </summary>
public static class TyreWearScale
{
    /// <summary>AC's grip percentage at which a tyre counts as finished (worn fraction 1).</summary>
    public const float AcFinishedGrip = 94f;

    /// <summary>AC's grip left (100 new) as the worn fraction. 0 (no car loaded) and nonsense count as new.</summary>
    public static float FromAcGrip(float grip) =>
        grip <= 0f || grip > 100.5f || float.IsNaN(grip) ? 0f : Math.Clamp((100f - grip) / (100f - AcFinishedGrip), 0f, 1f);

    public static float[] FromAcGrip(float[] grip) => grip.Select(FromAcGrip).ToArray();

    /// <summary>A recorded value, either already a fraction or AC's raw grip percentage.</summary>
    public static float ToWornFraction(float value) =>
        float.IsNaN(value) ? 0f : value > 1.5f ? FromAcGrip(value) : Math.Clamp(value, 0f, 1f);
}
