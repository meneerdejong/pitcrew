using SharpDX;
using SharpDX.DirectInput;

namespace FfbProof;

/// <summary>
/// The real wheel over DirectInput. Reading needs no special rights; a force needs exclusive access. The effect runs for
/// <see cref="EffectMilliseconds"/> and has to be renewed: if this tool hangs or dies, the wheel lets go by itself instead of
/// holding the last force.
/// </summary>
public sealed class WheelDevice : IDisposable
{
    public const int EffectMilliseconds = 100;
    private const int RestartEveryUpdates = 20;   // 20 ms at the loop's 1 ms: well inside the effect's lifetime

    private readonly Joystick _joy;
    private readonly Effect? _effect;
    private readonly EffectParameters? _parameters;
    private readonly ConstantForce? _force;
    private int _updates;
    private bool _disposed;

    public WheelDevice(DirectInput input, DeviceInstance instance, IntPtr window, bool forForce)
    {
        _joy = new Joystick(input, instance.InstanceGuid);
        _joy.SetCooperativeLevel(window, CooperativeLevel.Background | (forForce ? CooperativeLevel.Exclusive : CooperativeLevel.NonExclusive));
        _joy.Properties.Range = new InputRange(0, 65535);
        if (forForce) _joy.Properties.AutoCenter = false;
        _joy.Acquire();
        if (!forForce) return;

        var actuator = _joy.GetObjects().First(o => (o.ObjectId.Flags & DeviceObjectTypeFlags.ForceFeedbackActuator) != 0);
        _force = new ConstantForce { Magnitude = 0 };
        _parameters = new EffectParameters
        {
            Flags = EffectFlags.Cartesian | EffectFlags.ObjectIds,
            Duration = EffectMilliseconds * 1000,
            Gain = 10000,
            SamplePeriod = 0,
            StartDelay = 0,
            TriggerButton = -1,
            TriggerRepeatInterval = 0,
            Parameters = _force
        };
        _parameters.SetAxes(new[] { (int)actuator.ObjectId }, new[] { 1 });
        _effect = new Effect(_joy, EffectGuid.ConstantForce, _parameters);
        _effect.Start();
    }

    /// <summary>Steering -1..1, and the wheel's buttons.</summary>
    public (double Position, bool[] Buttons) Read()
    {
        _joy.Poll();
        var state = _joy.GetCurrentState();
        return ((state.X - 32767.5) / 32767.5, state.Buttons);
    }

    /// <summary>The highest share of the wheel's force that passes.</summary>
    public double Ceiling { get; init; } = ForceLimiter.Ceiling;

    /// <summary>A share of the wheel's full force. Comes from <see cref="ForceLimiter"/> and from nowhere else.</summary>
    public void Apply(double force)
    {
        if (_effect == null) return;
        _force!.Magnitude = (int)Math.Round(Math.Clamp(force, -Ceiling, Ceiling) * 10000);
        bool restart = ++_updates % RestartEveryUpdates == 0;
        _effect.SetParameters(_parameters!, restart
            ? EffectParameterFlags.TypeSpecificParameters | EffectParameterFlags.Start
            : EffectParameterFlags.TypeSpecificParameters);
    }

    /// <summary>Sine and spring for the fake game, which needs more than the constant force a real wheel gets from this tool.</summary>
    public sealed class ExtraEffects : IDisposable
    {
        private readonly Joystick _joy;
        private readonly int _axis;

        public ExtraEffects(DirectInput input, DeviceInstance device, IntPtr window)
        {
            if (!device.ProductName.Contains("vJoy", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Only for the virtual wheel");
            _joy = new Joystick(input, device.InstanceGuid);
            _joy.SetCooperativeLevel(window, CooperativeLevel.Background | CooperativeLevel.Exclusive);
            _joy.Acquire();
            _axis = (int)_joy.GetObjects().First(o => (o.ObjectId.Flags & DeviceObjectTypeFlags.ForceFeedbackActuator) != 0).ObjectId;
        }

        private void Run(Guid kind, TypeSpecificParameters parameters, double seconds)
        {
            var p = new EffectParameters
            {
                Flags = EffectFlags.Cartesian | EffectFlags.ObjectIds, Duration = (int)(seconds * 1_000_000), Gain = 10000,
                TriggerButton = -1, Parameters = parameters
            };
            p.SetAxes(new[] { _axis }, new[] { 1 });
            using var effect = new Effect(_joy, kind, p);
            effect.Start();
            Thread.Sleep((int)(seconds * 1000));
            effect.Stop();
        }

        public void Sine(double magnitude, double hertz, double seconds) => Run(EffectGuid.Sine,
            new PeriodicForce { Magnitude = (int)(magnitude * 10000), Period = (int)(1_000_000 / hertz) }, seconds);

        public void Ramp(double start, double end, double seconds) => Run(EffectGuid.RampForce,
            new RampForce { Start = (int)(start * 10000), End = (int)(end * 10000) }, seconds);

        public void SineOffset(double magnitude, double offset, double hertz, double seconds) => Run(EffectGuid.Sine,
            new PeriodicForce { Magnitude = (int)(magnitude * 10000), Offset = (int)(offset * 10000), Period = (int)(1_000_000 / hertz) }, seconds);

        public void Spring(double centre, double coefficient, double seconds) => Run(EffectGuid.Spring, new ConditionSet
        {
            Conditions = new[]
            {
                new Condition
                {
                    Offset = (int)(centre * 10000), PositiveCoefficient = (int)(coefficient * 10000), NegativeCoefficient = (int)(coefficient * 10000),
                    PositiveSaturation = 10000, NegativeSaturation = 10000
                }
            }
        }, seconds);

        public void Dispose()
        {
            try { _joy.Unacquire(); } catch (SharpDXException) { }
            _joy.Dispose();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _effect?.Stop(); } catch (SharpDXException) { }
        try { _effect?.Dispose(); } catch (SharpDXException) { }
        try { _joy.Unacquire(); } catch (SharpDXException) { }
        _joy.Dispose();
    }
}
