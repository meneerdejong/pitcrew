using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services;

/// <summary>
/// Lines judged over laps, once a session each: Carlo on a car that bottoms out lap after lap, Jack on a driver who keeps
/// locking up or sliding off in the rain (both in the templates since March, first spoken 17 October 2026), and Carlo on a
/// Le Mans Ultimate Hypercar that keeps locking its fronts and on a hybrid braking with a full battery (both 23 October
/// 2026). The judging is in Core (BottomingWatch, WetAdaptationWatch, HypercarLockupWatch, BatteryFullWatch); here the
/// line waits its turn in the ordinary pacing (CanSpeak), up to <see cref="WatchLineSeconds"/>.
/// </summary>
public partial class CoachingEngine
{
    private readonly BottomingWatch _bottomingWatch = new();
    private readonly WetAdaptationWatch _wetWatch = new();
    private readonly HypercarLockupWatch _hypercarLockupWatch = new();
    private readonly BatteryFullWatch _batteryFullWatch = new();
    private readonly List<(string Coach, string Trigger, DateTime Since, string Why, object[] Args)> _watchLines = new();

    /// <summary>A watch's line not said within this long is let go (the moment has passed).</summary>
    private const double WatchLineSeconds = 60;

    private void ResetSessionWatches(string gameName, string carClass)
    {
        _bottomingWatch.Reset();
        _wetWatch.Reset();
        _hypercarLockupWatch.Reset(gameName, carClass);
        _batteryFullWatch.Reset(gameName);
        _watchLines.Clear();
    }

    private void UpdateSessionWatches(TelemetryData t)
    {
        if (RallyMode) return;   // a stage is all bumps and gravel
        if (_bottomingWatch.Update(t))
            _watchLines.Add(("Carlo", "suspension_bottoming", SpeechNow, $"{_bottomingWatch.LastLapShare:P1} of the last lap at speed below 5 mm ride height, two laps in a row", Array.Empty<object>()));
        if (_wetWatch.Update(t))
            _watchLines.Add(("Jack", "wet_adaptation", SpeechNow, $"rain: {_wetWatch.LastLap}", Array.Empty<object>()));
        if (_hypercarLockupWatch.Update(t))
        {
            float migration = _hypercarLockupWatch.Migration;
            _watchLines.Add(migration > 0.01f
                ? ("Carlo", "brake_bias_front_lockup_migration", SpeechNow,
                    $"Hypercar front lock-ups, {_hypercarLockupWatch.LastLap}, bias {_hypercarLockupWatch.FrontBiasPercent:F1} % front, migration {migration:F1}",
                    new object[] { _hypercarLockupWatch.FrontBiasPercent, migration })
                : ("Carlo", "brake_bias_front_lockup", SpeechNow,
                    $"Hypercar front lock-ups, {_hypercarLockupWatch.LastLap}, bias {_hypercarLockupWatch.FrontBiasPercent:F1} % front, " +
                    (migration < 0 ? "migration unknown" : "no migration"),
                    new object[] { _hypercarLockupWatch.FrontBiasPercent }));
        }
        if (_batteryFullWatch.Update(t))
        {
            int map = _batteryFullWatch.MotorMap;
            string why = $"battery at {BatteryFullWatch.FullAt:P0} or more in {_batteryFullWatch.LastLapFullZones} of " +
                $"{_batteryFullWatch.LastLapZones} braking zones, two laps in a row, " + (map < 0 ? "motor map unknown" : $"motor map {map}");
            _watchLines.Add(map >= 0
                ? ("Carlo", "hybrid_battery_full_map", SpeechNow, why,
                    new object[] { _batteryFullWatch.LastLapFullZones, _batteryFullWatch.LastLapZones, map })
                : ("Carlo", "hybrid_battery_full", SpeechNow, why,
                    new object[] { _batteryFullWatch.LastLapFullZones, _batteryFullWatch.LastLapZones }));
        }
        if (_watchLines.Count == 0) return;

        _watchLines.RemoveAll(w => (SpeechNow - w.Since).TotalSeconds > WatchLineSeconds);
        foreach (var w in _watchLines.ToList())
        {
            // Jack working corner by corner: his general tips stay silent (as the coasting tip does)
            // And none of them in a race (SessionPolicy)
            if (w.Coach == "Jack" && (CornerCoachTeaching || RacingNow)) { _watchLines.Remove(w); continue; }
            if (!CanSpeak(w.Trigger)) return;
            var text = _responseManager.GetRandomResponse(w.Coach, w.Trigger);
            _watchLines.Remove(w);
            if (string.IsNullOrEmpty(text)) continue;
            if (w.Args.Length > 0) text = string.Format(L.Culture, text, w.Args);
            bool spoken = Speak(text, w.Coach, w.Trigger);
            OnAwareness?.Invoke($"{w.Coach} {w.Trigger}{(spoken ? "" : " not spoken")}: {w.Why}");
            return;
        }
    }
}
