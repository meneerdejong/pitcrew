using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.Setup;

namespace PitCrewSharp.Services;

/// <summary>
/// The car's own temperature windows (28 October 2026). Carlo's limits for tyres (70 cold, 102 an axle hot, 125 overheating)
/// and brakes (by material) are a guess for the car; RaceRoom gives the window of the car's tyre and brakes itself (cold,
/// optimal, hot: where its HUD colours them). When it does, Carlo's warnings, his answer to "how are the brakes" and his setup
/// advice in the pits use that window, and sync.log says which numbers came from the game ("Awareness" lines).
/// </summary>
public partial class CoachingEngine
{
    private float[]? _gameTyreWindow, _gameBrakeWindow;
    private BrakeWindow? _brakeWindowFromGame;

    private void ResetGameWindows()
    {
        _tyreWindow = TyreWindow.Default;
        _gameTyreWindow = _gameBrakeWindow = null;
        _brakeWindowFromGame = null;
    }

    /// <summary>Every tick: a window the game gives replaces the general limits, and again when it changes (another tyre).</summary>
    private void AdoptGameWindows(TelemetryData t)
    {
        if (t.TyreTempWindow is { } tyres && !Same(tyres, _gameTyreWindow))
        {
            _gameTyreWindow = tyres;
            if (TyreWindow.FromGame(tyres) is { } w)
            {
                _tyreWindow = w;
                OnAwareness?.Invoke($"Carlo tyre window from the game {tyres[0]:F0}/{tyres[1]:F0}/{tyres[2]:F0}: cold under {w.Cold:F0}, "
                                    + $"axle hot from {w.AxleHot:F0}, overheating over {w.Overheating:F0}");
            }
            else OnAwareness?.Invoke($"Carlo tyre window from the game not used: {string.Join("/", tyres)}");
        }
        if (t.BrakeTempWindow is { } brakes && !Same(brakes, _gameBrakeWindow))
        {
            _gameBrakeWindow = brakes;
            if (BrakeWindow.FromGame(_brakeWindow.Carbon, brakes) is { } w)
            {
                _brakeWindow = _brakeWindowFromGame = w;
                OnAwareness?.Invoke($"Carlo brake window from the game {brakes[0]:F0}/{brakes[1]:F0}/{brakes[2]:F0}: cold under {w.Cold:F0}, "
                                    + $"hot from {w.Hot:F0}, danger over {w.Danger:F0}");
            }
            else OnAwareness?.Invoke($"Carlo brake window from the game not used: {string.Join("/", brakes)}");
        }
        // The setup advice in the pits judges the brakes by the car's profile, which can be made after the first frame
        if (_brakeWindowFromGame != null && _engineer?.Car is { } car && car.GameBrakes != _brakeWindowFromGame)
            car.GameBrakes = _brakeWindowFromGame;
        // The HUD and the panels colour the temperatures against the same windows Carlo talks from
        HeatColors.Tyres = _tyreWindow;
        HeatColors.Brakes = _brakeWindow;
    }

    private static bool Same(float[] a, float[]? b) => b != null && a.AsSpan().SequenceEqual(b);
}
