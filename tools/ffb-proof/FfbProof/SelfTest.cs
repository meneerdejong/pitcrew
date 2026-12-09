using System.Runtime.InteropServices;

namespace FfbProof;

/// <summary>Everything that can be checked without a driver, a wheel or a game. Nothing here touches hardware.</summary>
public static class SelfTest
{
    private static int _passed, _failed;

    private static void Check(string name, bool ok)
    {
        if (ok) _passed++;
        else { _failed++; Console.WriteLine("FAIL  " + name); }
    }

    private static bool Near(double a, double b, double tolerance = 1e-6) => Math.Abs(a - b) <= tolerance;

    public static int Run()
    {
        StructSizes();
        Limiter();
        Mixer();
        Directions();
        WholeChain();
        Noise();
        Console.WriteLine($"{_passed} passed, {_failed} failed");
        return _failed == 0 ? 0 : 1;
    }

    private static void StructSizes()
    {
        // The sizes vJoy 2.2.2.0's own header gives; another size means every field after it reads wrong.
        Check("size constant", Marshal.SizeOf<VJoy.FfbConstant>() == 8);
        Check("size ramp", Marshal.SizeOf<VJoy.FfbRamp>() == 12);
        Check("size report", Marshal.SizeOf<VJoy.FfbReport>() == 28);
        Check("size op", Marshal.SizeOf<VJoy.FfbOp>() == 12);
        Check("size period", Marshal.SizeOf<VJoy.FfbPeriod>() == 20);
        Check("size condition", Marshal.SizeOf<VJoy.FfbCondition>() == 32);
        Check("polar at its place", Marshal.OffsetOf<VJoy.FfbReport>(nameof(VJoy.FfbReport.Polar)) == 20);
        Check("direction at its place", Marshal.OffsetOf<VJoy.FfbReport>(nameof(VJoy.FfbReport.Direction)) == 24);
    }

    private static double Settle(ForceLimiter l, double wanted, double seconds = 4)
    {
        double output = 0;
        for (double t = 0; t < seconds; t += 0.001) output = l.Step(wanted, 0.001, false);
        return output;
    }

    private static void Limiter()
    {
        Check("scaled to the strength", Near(Settle(new ForceLimiter(0.1), 1), 0.1));
        Check("the sign stays", Near(Settle(new ForceLimiter(0.1), -1), -0.1));
        Check("half stays half", Near(Settle(new ForceLimiter(0.1), 0.5), 0.05));
        Check("a game above full scale is clamped", Near(Settle(new ForceLimiter(0.1), 40), 0.1));
        Check("the ceiling holds against the command line", new ForceLimiter(5).Strength == ForceLimiter.Ceiling);
        Check("a broken strength means no force", new ForceLimiter(double.NaN).Strength == 0);

        var ramp = new ForceLimiter(0.4);
        Check("no jump at the start", Math.Abs(ramp.Step(1, 0.001, false)) < 0.001);

        var slow = new ForceLimiter(0.5, slewPerSecond: 8, rampSeconds: 0.001);
        double first = slow.Step(1, 0.001, false);
        Check("the change per step is limited", first <= 0.008 + 1e-9);

        var stall = new ForceLimiter(0.5, slewPerSecond: 8, rampSeconds: 0.001);
        Check("a stalled loop earns no big step", stall.Step(1, 10, false) <= 8 * 0.05 + 1e-9);

        var bad = new ForceLimiter(0.2);
        Settle(bad, 1);
        double afterBad = 0;
        for (int i = 0; i < 200; i++) afterBad = bad.Step(double.NaN, 0.001, false);
        Check("a broken value fades to nothing", Near(afterBad, 0) && bad.BadValues == 200);

        var silent = new ForceLimiter(0.2);
        Settle(silent, 1);
        double afterSilence = 0;
        for (int i = 0; i < 200; i++) afterSilence = silent.Step(1, 0.001, true);
        Check("a silent game fades to nothing", Near(afterSilence, 0));
        Check("after silence it builds up from nothing", Math.Abs(silent.Step(1, 0.001, false)) < 0.001);

        var stopped = new ForceLimiter(0.2);
        Settle(stopped, 1);
        stopped.Stop();
        Check("a stop is zero at once", stopped.Step(1, 0.001, false) == 0);
        Check("a stop stays", Settle(stopped, 1) == 0);
    }

    private static void Mixer()
    {
        var m = new EffectMixer();
        m.SetReport(1, EffectKind.Constant, 0xFFFF, 1, 1);
        m.SetConstant(1, 0.5);
        Check("an effect that is not started gives nothing", m.Force(0, 0, 0) == 0);
        m.Start(1, 0, solo: false);
        Check("constant", Near(m.Force(1, 0, 0), 0.5));
        m.SetReport(1, EffectKind.Constant, 0xFFFF, 0.5, -1);
        Check("gain and direction", Near(m.Force(1, 0, 0), -0.25));
        m.SetDeviceGain(0.5);
        Check("device gain", Near(m.Force(1, 0, 0), -0.125));
        m.Pause(true);
        Check("paused", m.Force(1, 0, 0) == 0);
        m.Pause(false);
        m.Actuators(false);
        Check("actuators off", m.Force(1, 0, 0) == 0);
        m.Reset();
        Check("reset clears everything", m.Force(1, 0, 0) == 0);

        var d = new EffectMixer();
        d.SetReport(1, EffectKind.Constant, 100, 1, 1);
        d.SetConstant(1, 1);
        d.Start(1, 0, false);
        Check("runs within its duration", Near(d.Force(0.05, 0, 0), 1));
        Check("ends after its duration", d.Force(0.2, 0, 0) == 0);
        d.SetReport(1, EffectKind.Constant, 0, 1, 1);
        d.Start(1, 0, false);
        Check("duration zero is endless", Near(d.Force(1000, 0, 0), 1));

        var w = new EffectMixer();
        w.SetReport(1, EffectKind.Sine, 0xFFFF, 1, 1);
        w.SetPeriodic(1, 0.5, 0.1, 0, 0.1);
        w.Start(1, 0, false);
        Check("sine at a quarter", Near(w.Force(0.025, 0, 0), 0.6, 1e-9));
        Check("sine at three quarters", Near(w.Force(0.075, 0, 0), -0.4, 1e-9));

        var s = new EffectMixer();
        s.SetReport(1, EffectKind.Spring, 0xFFFF, 1, 1);
        s.SetCondition(1, 0, 0.5, 0.5, 1, 1, 0);
        s.Start(1, 0, false);
        Check("a spring pushes back to the right", s.Force(0, 0.4, 0) < 0);
        Check("a spring pushes back to the left", s.Force(0, -0.4, 0) > 0);
        Check("a spring has a size", Near(s.Force(0, 0.4, 0), -0.2));
        s.SetCondition(1, 0, 10, 10, 0.3, 0.3, 0);
        Check("saturation", Near(s.Force(0, 0.9, 0), -0.3));
        s.SetCondition(1, 0, 1, 1, 1, 1, 0.1);
        Check("dead band", s.Force(0, 0.05, 0) == 0);

        var damp = new EffectMixer();
        damp.SetReport(1, EffectKind.Damper, 0xFFFF, 1, 1);
        damp.SetCondition(1, 0, 0.5, 0.5, 1, 1, 0);
        damp.Start(1, 0, false);
        Check("a damper works against the movement", damp.Force(0, 0, 1) < 0 && damp.Force(0, 0, -1) > 0);

        var solo = new EffectMixer();
        solo.SetReport(1, EffectKind.Constant, 0xFFFF, 1, 1); solo.SetConstant(1, 0.2); solo.Start(1, 0, false);
        solo.SetReport(2, EffectKind.Constant, 0xFFFF, 1, 1); solo.SetConstant(2, 0.3); solo.Start(2, 0, false);
        Check("effects add up", Near(solo.Force(0, 0, 0), 0.5));
        solo.Start(2, 0, solo: true);
        Check("solo stops the others", Near(solo.Force(0, 0, 0), 0.3));
        solo.StopEffect(2);
        Check("stopped", solo.Force(0, 0, 0) == 0);
        solo.Start(2, 0, false);
        solo.Free(2);
        Check("freed", solo.Force(0, 0, 0) == 0);

        var late = new EffectMixer();
        late.SetConstant(1, 0.5);
        Check("a force without its effect is not guessed", late.Force(0, 0, 0) == 0);
        Check("a force without its effect is reported", late.Unannounced == 1);
        late.SetReport(1, EffectKind.Constant, 0xFFFF, 1, 1);
        late.SetConstant(1, 0.5);
        Check("an announced effect is not reported", late.Unannounced == 1);

        var n = new EffectMixer();
        n.SetReport(1, EffectKind.Inertia, 0xFFFF, 1, 1);
        Check("what is not mixed is reported", n.Unsupported().Contains("Inertia"));
    }

    private static void Directions()
    {
        Check("east is plus", Near(VJoyFfbReader.DirectionX(new VJoy.FfbReport { Polar = 1, Direction = 0x2000 }), 1));
        Check("west is minus", Near(VJoyFfbReader.DirectionX(new VJoy.FfbReport { Polar = 1, Direction = 0x6000 }), -1));
        Check("north has no share on the wheel", Near(VJoyFfbReader.DirectionX(new VJoy.FfbReport { Polar = 1, Direction = 0 }), 0));
        Check("cartesian plus", VJoyFfbReader.DirectionX(new VJoy.FfbReport { Direction = 100 }) == 1);
        Check("cartesian minus", VJoyFfbReader.DirectionX(new VJoy.FfbReport { Direction = 0xFF00 }) == -1);
        Check("an empty direction on one axis stays on that axis", VJoyFfbReader.DirectionX(new VJoy.FfbReport()) == 1);
        Check("a negative force as the library hands it over", Near(VJoyFfbReader.Signed(63536), -0.2));
        Check("a negative force with its sign", Near(VJoyFfbReader.Signed(-2000), -0.2));
        Check("a positive force", Near(VJoyFfbReader.Signed(4000), 0.4));
        Check("full force both ways", Near(VJoyFfbReader.Signed(10000), 1) && Near(VJoyFfbReader.Signed(55536), -1));
    }

    private static void WholeChain()
    {
        var mixer = new EffectMixer();
        var limiter = new ForceLimiter(0.1);
        mixer.SetReport(1, EffectKind.Constant, 0xFFFF, 1, 1);
        mixer.SetConstant(1, 1);
        mixer.Start(1, 0, false);

        double output = 0, peak = 0;
        for (double t = 0; t < 5; t += 0.001)
        {
            if (t < 3) mixer.Packet(t, "constant");   // then the game freezes with the force still on
            bool silent = t - mixer.LastPacketAt > 0.5;
            output = limiter.Step(mixer.Force(t, 0, 0), 0.001, silent);
            peak = Math.Max(peak, Math.Abs(output));
        }
        Check("the chain reaches the strength and no more", Near(peak, 0.1));
        Check("a frozen game lets the wheel go", Near(output, 0));
    }

    private static void Noise()
    {
        var random = new Random(4711);
        var limiter = new ForceLimiter(0.3);
        double last = 0, worstOutput = 0, worstStep = 0;
        for (int i = 0; i < 2_000_000; i++)
        {
            double wanted = (random.Next(50)) switch
            {
                0 => double.NaN,
                1 => double.PositiveInfinity,
                2 => 1e9,
                _ => random.NextDouble() * 4 - 2
            };
            double output = limiter.Step(wanted, 0.001, random.Next(1000) == 0);
            worstOutput = Math.Max(worstOutput, Math.Abs(output));
            worstStep = Math.Max(worstStep, Math.Abs(output - last));
            last = output;
        }
        Check("garbage never exceeds the strength", worstOutput <= 0.3 + 1e-9);
        Check("garbage never jumps", worstStep <= 0.008 + 1e-9);
    }
}
