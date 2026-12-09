namespace PitCrewSharp.Core.Setup;

/// <summary>
/// The temperatures a car's brakes work in, by brake material. Carlo's warnings on the radio and his setup advice in the pits
/// both use it.
///
/// They did not until 2 October 2026: on the radio he warned from a fixed 700 degrees (a steel brake's fade point), in the
/// pits he looked for peaks over 900 before saying "open the brake ducts". The Porsche 963 at Imola (carbon brakes) averaged
/// about 500 degrees a lap with peaks of 830-960: on the radio "dangerously hot, they are fading", in the pits "the brakes are
/// in the window, no changes". In normal driving AMS2's cars peak (median per lap) at 650-780 with steel brakes (GT3, GTE,
/// GT4) and at 770-910 with carbon ones (LMDh, a V10 formula car), so the old 700 went off in nearly every session.
///
/// Limits are for the peak of a braking zone (on the radio held for about 1.5 s): above <see cref="Hot"/> they fade and
/// wear, above <see cref="Danger"/> they can fail; a lap whose peak stays under <see cref="Cold"/> never brings them up to
/// temperature.
/// </summary>
public sealed record BrakeWindow(bool Carbon, float Cold, float Hot, float Danger)
{
    public static readonly BrakeWindow Steel = new(false, 300f, 850f, 950f);
    public static readonly BrakeWindow CarbonCarbon = new(true, 400f, 1000f, 1100f);

    /// <summary>The rear brakes do less of the work and run cooler: hot a little sooner.</summary>
    public float RearHot => Hot - 50f;

    /// <summary>Back under this after a warning: the brakes have recovered.</summary>
    public float Recovered => Hot - 200f;

    public static BrakeWindow For(string game, string carClass) =>
        SetupCatalog.HasCarbonBrakes(game, carClass) ? CarbonCarbon : Steel;

    /// <summary>
    /// The window the game gives for this car (RaceRoom: cold, optimal and hot, where its HUD turns the brake blue, green and
    /// red; TelemetryData.BrakeTempWindow), instead of the guess by material: from cold they work, past hot they fade, and as
    /// far again past hot as hot is past optimal they can fail. Null when the numbers make no window (a hot under 200 or over
    /// 1500 degrees is none a brake has).
    /// </summary>
    public static BrakeWindow? FromGame(bool carbon, float[]? window)
    {
        if (window is not { Length: 3 } w || !(w[0] > 0 && w[1] > w[0] && w[2] > w[1] + 10 && w[2] is >= 200 and <= 1500)) return null;
        return new BrakeWindow(carbon, w[0], w[2], w[2] + (w[2] - w[1]) / 2);
    }
}

/// <summary>
/// Where Carlo calls the tyres cold, an axle hot and a tyre overheating (centre of the tread, °C). His own numbers fit a
/// racing slick in general; a game that gives the window of its tyre (RaceRoom: cold, optimal and hot, TelemetryData
/// .TyreTempWindow) gets limits halfway between them, as its HUD colours it: cold below halfway from cold to optimal, hot
/// from halfway from optimal to hot, overheating as far past hot as hot is past optimal.
/// </summary>
public sealed record TyreWindow(float Cold, float AxleHot, float Overheating)
{
    public static readonly TyreWindow Default = new(70f, 102f, 125f);

    /// <summary>An axle that cooled to this after a warning has recovered.</summary>
    public float AxleCool => AxleHot - 4f;
    /// <summary>The overheating warning may come again once the hottest tyre is back under this.</summary>
    public float Recovered => AxleHot + 3f;

    /// <summary>Null when the numbers make no window (optimal outside 40..160 degrees).</summary>
    public static TyreWindow? FromGame(float[]? window)
    {
        if (window is not { Length: 3 } w || !(w[0] > 0 && w[1] > w[0] && w[2] > w[1] + 2 && w[1] is >= 40 and <= 160)) return null;
        float cold = w[1] - (w[1] - w[0]) / 2, hot = w[2] - (w[2] - w[1]) / 2;
        return new TyreWindow(cold, hot, w[2] + (w[2] - w[1]) / 2);
    }

    /// <summary>Working laps a car needs before its measured range replaces the general window.</summary>
    public const int MeasuredMinLaps = 30;
    /// <summary>Cold is never called closer than this (°C) under the temperature the car usually works at.</summary>
    public const float ColdUnderTypical = 8f;

    /// <summary>
    /// The window from where this car really runs (the archive's working range of the car, CarLimit.Working: the tyre
    /// temperature in the corners on the laps with the tyres working, both axles, a tenth of the laps below
    /// <paramref name="frontLow"/> and <paramref name="rearLow"/>, half below the typical ones, a tenth above the high ones).
    /// One "cold under 70" does not fit a road tyre that works at 45 (a Caterham, a Formula Vee, a kart: called cold for
    /// three laps while they were at temperature) or a Formula 1 tyre that works at 100 (called an axle hot in normal running).
    ///
    /// Cold: below <paramref name="coldBelow"/> when the laps show where the grip goes (NaN: not found), else 5 under the
    /// coolest axle's low end; never closer than <see cref="ColdUnderTypical"/> under the cooler axle's typical temperature.
    /// Hot is only moved up, for a car that runs hotter than the general window allows (10 over the hottest axle's high end,
    /// overheating 25 over it): the laps show where a car works, not where its tyres give up, so a cooler-running car keeps
    /// the general hot limits.
    /// Null when the numbers are no tyre temperatures in °C (outside 15..160).
    /// </summary>
    /// <summary>
    /// This car's window from its measured limit (<see cref="Coaching.CarLimits"/>), when that is solid enough: enough laps
    /// with tyre temperatures and at least medium confidence. Null: the general window.
    /// </summary>
    public static TyreWindow? FromLimit(Coaching.CarLimit? limit) =>
        limit is { Confidence: >= Coaching.LimitConfidence.Medium, Working: { HasTemps: true, Laps: >= MeasuredMinLaps } w }
            ? FromMeasured(w.TempFront!.Value.Low, w.TempFront.Value.Typical, w.TempFront.Value.High,
                           w.TempRear!.Value.Low, w.TempRear.Value.Typical, w.TempRear.Value.High, w.ColdBelow)
            : null;

    public static TyreWindow? FromMeasured(float frontLow, float frontTypical, float frontHigh,
        float rearLow, float rearTypical, float rearHigh, float coldBelow = float.NaN)
    {
        float low = MathF.Min(frontLow, rearLow), typical = MathF.Min(frontTypical, rearTypical), high = MathF.Max(frontHigh, rearHigh);
        if (!(low >= 15f && typical >= low && high >= typical && high <= 160f)) return null;
        float cold = !float.IsNaN(coldBelow) && coldBelow > 15f ? coldBelow : low - 5f;
        cold = MathF.Min(cold, typical - ColdUnderTypical);
        float axleHot = MathF.Max(Default.AxleHot, high + 10f);
        float overheating = MathF.Max(Default.Overheating, high + 25f);
        return new TyreWindow(cold, axleHot, overheating);
    }
}
