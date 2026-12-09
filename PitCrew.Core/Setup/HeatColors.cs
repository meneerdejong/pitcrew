namespace PitCrewSharp.Core.Setup;

/// <summary>
/// The colours of the tyre and brake temperatures on the HUD, the telemetry panels and Carlo's picture of the car, against
/// the window of this car: blue cold, green working, yellow to orange getting hot, red too hot. The same windows Carlo talks
/// from (<see cref="TyreWindow"/>, <see cref="BrakeWindow"/>: the game's own window when it gives one, else where the car
/// really runs, else a slick and the brake material in general).
///
/// Until 22 November 2026 every car had the same fixed colours (a tyre green only from 80 degrees, a brake orange from 400):
/// AMS2's Dallara F309 works at 55-67 degrees with brakes at 300-450, which the game shows green; PitCrew showed the tyres
/// blue and the brakes deep orange.
/// </summary>
public static class HeatColors
{
    /// <summary>The windows of the car being driven; the coaching engine sets them when it learns them.</summary>
    public static TyreWindow Tyres { get; set; } = TyreWindow.Default;
    public static BrakeWindow Brakes { get; set; } = BrakeWindow.Steel;

    private static readonly (byte R, byte G, byte B) Off = (0x33, 0x33, 0x33), Blue = (60, 120, 240), Green = (80, 200, 80),
        Yellow = (230, 200, 40), Orange = (255, 140, 26), Red = (230, 57, 70);

    /// <summary>A tyre (°C): blue well under cold, green from cold to the axle-hot limit, orange at overheating, red past it.</summary>
    public static (byte R, byte G, byte B) Tyre(double temp) => Tyre(temp, Tyres);

    public static (byte R, byte G, byte B) Tyre(double temp, TyreWindow w)
    {
        if (!(temp > 0)) return Off;
        double cold = w.Cold, hot = w.AxleHot, over = w.Overheating;
        double blend = Math.Max(4, (hot - cold) / 6);        // blue turns green over a few degrees under cold
        if (temp < cold - blend) return Blue;
        if (temp < cold) return Lerp(Blue, Green, (temp - (cold - blend)) / blend);
        if (temp < hot) return Green;
        if (temp < over) return Lerp(Yellow, Orange, (temp - hot) / Math.Max(1, over - hot));
        return Red;
    }

    /// <summary>A brake disc (°C): blue cold, green from cold to hot (where it starts to fade), orange to danger, red past it.</summary>
    public static (byte R, byte G, byte B) Brake(double temp, bool rear = false) => Brake(temp, Brakes, rear);

    public static (byte R, byte G, byte B) Brake(double temp, BrakeWindow w, bool rear = false)
    {
        if (!(temp > 0)) return Off;
        double cold = w.Cold, hot = rear ? w.RearHot : w.Hot, danger = rear ? w.Danger - 50 : w.Danger;
        const double blend = 120;                              // a brake warms by this much in one braking zone
        if (temp < cold - blend) return Blue;
        if (temp < cold) return Lerp(Blue, Green, (temp - (cold - blend)) / blend);
        if (temp < hot) return Green;
        if (temp < danger) return Lerp(Yellow, Orange, (temp - hot) / Math.Max(1, danger - hot));
        return Red;
    }

    private static (byte R, byte G, byte B) Lerp((byte R, byte G, byte B) a, (byte R, byte G, byte B) b, double t)
    {
        t = Math.Clamp(t, 0, 1);
        return ((byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));
    }
}
