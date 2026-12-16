using PitCrewSharp.Core.Coaching;

namespace PitCrewSharp.Services.Desktop;

/// <summary>What the HUD's effects read: the spotter's mirror and the drift and stunt events since the last look.</summary>
public sealed partial class LinuxDesktopHost
{
    /// <summary>The cars around you for the glow; none when the glow is off.</summary>
    public IReadOnlyList<RaceSpotter.MirrorCar> SpotterCars
    {
        get { lock (_state) return Settings.SpotterGlow ? Engine.SpotterMirror.ToArray() : Array.Empty<RaceSpotter.MirrorCar>(); }
    }

    /// <summary>What the brake meter shows now; null outside a braking zone, or with the meter off.</summary>
    public BrakeMeterState? BrakeMeterNow => Settings.BrakeMeter ? Engine.BrakeMeterNow : null;

    public (float X, float Y) SpotterPoint(float lon, float lat) { lock (_state) return Engine.SpotterMirrorPoint(lon, lat); }

    public IReadOnlyList<object> TakeHudEvents() { lock (_state) return _modes.TakeHudEvents(); }
}
