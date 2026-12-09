using Avalonia.Controls;
using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Destruction;
using PitCrewSharp.Core.Drift;
using PitCrewSharp.LinuxApp.Views;
using PitCrewSharp.Services.Desktop;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    /// <summary>Runs in the mini HUD: the effects are for that block, as on Windows.</summary>
    private async Task SmokeCartoonAsync(Action<string, bool> check)
    {
        static async Task Settled() { for (var i = 0; i < 300 && CartoonFx.Running > 0; i++) await Task.Delay(20); }
        check("cartoon_elastic_ends_on_one", Math.Abs(CartoonFx.ElasticOut(1, 2, 5) - 1) < 1e-9 && Math.Abs(CartoonFx.ElasticOut(0, 2, 5)) < 1e-9);
        check("cartoon_back_ends_on_one", Math.Abs(CartoonFx.BackOut(1, 0.4) - 1) < 1e-9 && Math.Abs(CartoonFx.BackOut(0, 0.4)) < 1e-9 && CartoonFx.BackOut(0.8, 0.4) > 1);
        check("cartoon_colour_black_yellow_red", SpotterMirrorGlow.Colour(0) == Avalonia.Media.Colors.Black
            && SpotterMirrorGlow.Colour(0.4f) == Avalonia.Media.Color.FromRgb(0xFF, 0xD9, 0x3D) && SpotterMirrorGlow.Colour(1) == Avalonia.Media.Color.FromRgb(0xE6, 0x39, 0x46));

        var layer = FxLayer;
        var drift = _host.ModeSnapshot with { Mode = DesktopHudMode.Drift, DriftPhase = DriftScorer.State.Drifting, SlipAngle = -25, Multiplier = 2 };
        _cartoonLean = double.NaN; _cartoonMultiplier = 1; _cartoonLastPuff = default;
        UpdateHudModePanels(drift);
        await Task.Delay(50);
        var car = Hud("MiniDriftCar");
        check("cartoon_shows_in_the_mini_hud", Hud("MiniDriftPanel").IsEffectivelyVisible && Hud("MiniDriftMultiplierBadge").IsVisible);
        check("cartoon_drift_blows_smoke", layer.Children.Count >= 1);
        check("cartoon_multiplier_pops", CartoonFx.Running > 0);
        NoteDriftBubble(new DriftEvent(DriftEventKind.PartLost, 0, 2, 1, "bumper"));
        UpdateHudModePanels(drift);
        check("cartoon_lost_part_bubble", Hud("MiniDriftStatusBubble").Opacity == 1
            && ((TextBlock)Hud("MiniDriftStatusText")).Text!.Contains("bumper"));
        _driftBubbleUntil = DateTime.MinValue;
        UpdateHudModePanels(drift);
        check("cartoon_lost_part_bubble_expires", Hud("MiniDriftStatusBubble").Opacity == 0);
        await Settled();
        DriftCartoon(DriftEventKind.NewBestChain);
        check("cartoon_best_chain_sparkles", layer.Children.Count > 5);
        DriftCartoon(DriftEventKind.ChainLostCrash);
        for (var i = 0; i < 30; i++) DriftCartoon(DriftEventKind.PartLost);
        check("cartoon_particles_stay_within_the_limit", layer.Children.Count <= CartoonFx.MaxParticles && layer.Children.Count > 20);
        DriftCartoon(DriftEventKind.Full360);
        await Settled();
        check("cartoon_particles_remove_themselves", layer.Children.Count == 0);
        check("cartoon_stops_its_clock", CartoonFx.Running == 0);
        var scale = (Avalonia.Media.ScaleTransform)((Avalonia.Media.TransformGroup)car.RenderTransform!).Children[0];
        check("cartoon_car_ends_at_full_size", Math.Abs(scale.ScaleX - 1) < 1e-6 && Math.Abs(scale.ScaleY - 1) < 1e-6);
        var turn = (Avalonia.Media.RotateTransform)((Avalonia.Media.TransformGroup)car.RenderTransform!).Children[1];
        check("cartoon_car_ends_on_the_drift_angle", Math.Abs(turn.Angle - -25) < 1e-6);

        var wreck = drift with { Mode = DesktopHudMode.Destruction, HasDestructionData = true, DestructionMeter = 0, DestructionPoints = 100, StylePoints = 50 };
        NoteTrickBubble(new StuntEvent(StuntEventKind.PartLost, 1200, 1, 1, "door"));
        UpdateHudModePanels(wreck);
        check("cartoon_trick_bubble", Hud("MiniTrickBubble").Opacity == 1
            && ((TextBlock)Hud("MiniTrickText")).Text!.Contains("door"));
        _trickBubbleUntil = DateTime.MinValue;
        UpdateHudModePanels(wreck with { InAir = true, AirTime = 1.2 });
        check("cartoon_air_bubble", Hud("MiniTrickBubble").Opacity == 1 && CartoonFx.Running > 0);
        UpdateHudModePanels(wreck);
        check("cartoon_trick_bubble_expires", Hud("MiniTrickBubble").Opacity == 0);
        UpdateHudModePanels(wreck with { DestructionMeter = 0.5, DestructionPoints = 900, StylePoints = 80 });
        await Task.Delay(30);
        check("cartoon_wreck_throws_debris", layer.Children.Count >= 3);
        await Settled();
        var meter = new Border { Width = 10 };
        CartoonFx.SpringWidth(meter, 62);
        await Settled();
        check("cartoon_meter_springs_to_its_width", Math.Abs(meter.Width - 62) < 1e-6);
        check("cartoon_wreck_leaves_nothing", layer.Children.Count == 0 && CartoonFx.Running == 0);
        UpdateHudModePanels(wreck);
        _cartoonWreck = _cartoonStyle = -1;

        var off = Array.Empty<RaceSpotter.MirrorCar>();
        var cars = Enumerable.Range(0, 9).Select(i => new RaceSpotter.MirrorCar("car" + i, 0, -1, 0.2f + i * 0.08f, 0.5f)).ToArray();
        for (var i = 0; i < 20; i++) ShowSpotterGlow(cars, 0.05f);
        check("glow_shows_the_closest_six", _spotterMirror.Children.Count == MaxMirrorGlows && _mirrorGlows.ContainsKey("car8") && !_mirrorGlows.ContainsKey("car0"));
        var strong = _mirrorGlows["car8"];
        check("glow_is_painted", strong.Shape.IsVisible && strong.Shape.Width > 100 && strong.Inner.A > 200);
        check("glow_takes_no_clicks", !_spotterMirror.IsHitTestVisible);
        for (var i = 0; i < 60; i++) ShowSpotterGlow(off, 0.05f);
        check("glow_fades_away_and_goes", _spotterMirror.Children.Count == 0 && _mirrorGlows.Count == 0);
    }
}
