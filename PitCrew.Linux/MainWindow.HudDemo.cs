#if DEBUG
using Avalonia.Threading;
using PitCrewSharp.Core.Destruction;
using PitCrewSharp.Core.Drift;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Services.Desktop;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private DispatcherTimer? _hudDemoTimer;
    private readonly System.Diagnostics.Stopwatch _hudDemoClock = new();
    private string? _hudDemoOnly;
    private int _hudDemoStep = -1;
    private double HudDemoLocal => _hudDemoOnly == null ? _hudDemoClock.Elapsed.TotalSeconds % 14 : _hudDemoClock.Elapsed.TotalSeconds;

    // Display only: these values never enter the telemetry reader, recorder or scoring engine.
    private void StartHudDemoIfAsked()
    {
        var index = Array.IndexOf(Program.Arguments, "--hud-demo");
        if (index < 0 || Program.Option("--smoke-test") != null) return;
        var requested = index + 1 < Program.Arguments.Length ? Program.Arguments[index + 1].ToLowerInvariant() : "";
        _hudDemoOnly = requested is "race" or "drift" or "destruction" or "rally" ? requested : null;
        // --hud-demo race --full: the whole HUD; --brake-meter: with the brake trainer's meter (nothing is saved)
        if (!_miniHudMode && !Program.Arguments.Contains("--full")) ToggleMiniHud();
        if (Program.Arguments.Contains("--brake-meter")) { _host.Settings.BrakeMeter = true; ApplyBrakeMeter(); }
        _hudDemoClock.Start();
        _hudDemoTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
        _hudDemoTimer.Tick += (_, _) => UpdateCompactHud(null);
        Closed += (_, _) => _hudDemoTimer.Stop();
        _hudDemoTimer.Start();
    }

    private TelemetryData HudDemoFrame()
    {
        var t = HudDemoLocal; var cycle = t % 12; var gear = Math.Min(6, 1 + (int)(cycle / 1.8));
        var frame = new TelemetryData { Gear = gear, RPM = (float)(6000 + 2600 * (cycle % 1.8) / 1.8), MaxRPM = 8500,
            Throttle = cycle % 1.8 > 1.62 ? 0.2f : 1, Brake = cycle > 10.8 ? 0.85f : 0,
            SplitTimeAhead = (float)(1.2 + 0.3 * Math.Sin(t)), SplitTimeBehind = (float)(0.8 + 0.2 * Math.Cos(t)) };
        for (var w = 0; w < 4; w++)
        {
            var phase = t * 0.8 + w;
            frame.TyreTempLeft[w] = (float)(82 + 12 * Math.Sin(phase));
            frame.TyreTempCenter[w] = (float)(86 + 10 * Math.Sin(phase + 0.7));
            frame.TyreTempRight[w] = (float)(80 + 14 * Math.Sin(phase + 1.4));
            frame.TyreWear[w] = (float)(0.1 + 0.05 * w);
            frame.BrakeTemp[w] = (float)(380 + 220 * Math.Max(0, Math.Sin(t * 1.3 + w)));
        }
        return frame;
    }

    /// <summary>A braking zone of two seconds in every four: the peak, the bleed-off, then how much was in the green.</summary>
    private PitCrewSharp.Core.Coaching.BrakeMeterState HudDemoBrake()
    {
        double at = HudDemoLocal % 4;
        float target = (float)Math.Clamp(0.9 - Math.Max(0, at - 0.6) * 0.5, 0.1, 0.9), pedal = (float)Math.Clamp(target + 0.1 * Math.Sin(at * 5), 0, 1);
        var phase = at < 2 ? PitCrewSharp.Core.Coaching.BrakeMeterPhase.Braking : PitCrewSharp.Core.Coaching.BrakeMeterPhase.Result;
        return new(phase, 1, PitCrewSharp.Core.Coaching.BrakeTraceSource.Own, pedal, target, target - 0.08f, target + 0.08f, target - 0.08f, (float)(at / 2), 0.82f);
    }

    private DesktopModeSnapshot HudDemoMode(DesktopModeSnapshot basis)
    {
        var t = HudDemoLocal;
        var choice = _hudDemoOnly ?? new[] { "race", "drift", "destruction", "rally" }[(int)(_hudDemoClock.Elapsed.TotalSeconds / 14) % 4];
        var mode = choice switch { "drift" => DesktopHudMode.Drift, "destruction" => DesktopHudMode.Destruction,
            "rally" => DesktopHudMode.Rally, _ => DesktopHudMode.Race };
        var step = (int)(_hudDemoClock.Elapsed.TotalSeconds * 2);
        var newStep = step != _hudDemoStep; _hudDemoStep = step;
        if (mode == DesktopHudMode.Drift)
        {
            var c = t % 6; var drifting = c < 4.5; var chain = (int)(t / 6);
            if (newStep && Math.Abs(c - 2.5) < 0.26 && chain % 3 == 1)
            {
                var e = new DriftEvent(DriftEventKind.PartLost, 0, 1, 1, L.Get("ui.drift.part")); NoteDriftBubble(e); DriftCartoon(e.Kind);
            }
            if (newStep && Math.Abs(c - 4.5) < 0.26) DriftCartoon(DriftEventKind.ChainBanked);
            return basis with { Mode = mode, DriftPhase = drifting ? DriftScorer.State.Drifting : DriftScorer.State.Idle,
                SlipAngle = drifting ? 35 * Math.Sin(c * 1.6) : 0, Multiplier = drifting ? 1 + 0.5 * (int)(c / 1.1) : 1,
                ChainPoints = drifting ? c * 420 : 0, DriftPoints = chain * 5400, DriftBest = 8250 };
        }
        if (mode == DesktopHudMode.Destruction)
        {
            var c = t % 10; var inAir = c % 5 > 1.5 && c % 5 < 3.2;
            if (newStep && Math.Abs(c % 5 - 3.2) < 0.26)
            {
                var e = new StuntEvent((int)(c / 5) % 2 == 0 ? StuntEventKind.Backflip : StuntEventKind.ComboBanked, 1200, 1);
                NoteTrickBubble(e); StuntCartoon(e.Kind);
            }
            return basis with { Mode = mode, HasDestructionData = true, InAir = inAir, AirTime = inAir ? c % 5 - 1.5 : 0,
                DestructionMeter = Math.Min(1, c / 9), DestructionPoints = Math.Floor(c / 0.7) * 320,
                StylePoints = Math.Floor(c / 2.5) * 900, ComboActive = false };
        }
        if (mode == DesktopHudMode.Rally)
            return basis with { Mode = mode, RallyTime = t % 14 + 60, RallyDistance = t % 14 * 800,
                RallyLength = 11200, RallyProgress = t % 14 / 14, RallyDelta = Math.Sin(t * 0.5) * 1.8 };
        return basis with { Mode = mode };
    }
}
#endif
