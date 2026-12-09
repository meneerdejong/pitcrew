using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using SharpDX.DirectInput;

namespace FfbProof;

/// <summary>
/// Proof for PitCrew's own force feedback: can a game drive a virtual wheel while PitCrew feeds the real one? Separate from the
/// app on purpose. Steps, from harmless to real:
///   selftest   no driver, no wheel, no game
///   probe      what is installed and attached; touches nothing
///   listen     a game on the virtual wheel, the real wheel only steers: what does the game send? No force on the wheel.
///   fakegame   plays known effects on the virtual wheel, as a game would, for listen to read back. Never the real wheel.
///   range      turn the wheel lock to lock: how much of its axis is really used? Reads only.
///   pulse      a short, small force, without a game: does the wheel obey, and does it let go by itself?
///   latency    small steps, direct and through the virtual wheel: what does the way through this tool cost?
///   pass       the game's force through to the wheel, limited
/// </summary>
internal static class Program
{
    private const int VkPause = 0x13;
    private const double SilenceSeconds = 0.5;
    private const double HitchMilliseconds = 15;   // the loop should take 1 to 3
    private const int HitchLinesPerReport = 20;

    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint period);
    [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint period);

    private static volatile bool _quit;
    private static StreamWriter? _log;

    [STAThread]
    private static int Main(string[] args)
    {
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        string command = args.Length > 0 ? args[0].ToLowerInvariant() : "";
        Console.CancelKeyPress += (s, e) => { e.Cancel = true; _quit = true; };
        try
        {
            switch (command)
            {
                case "selftest": return SelfTest.Run();
                case "probe": return Probe();
                case "listen": return Drive(args, withForce: false);
                case "pass": return Drive(args, withForce: true);
                case "pulse": return Pulse(args);
                case "latency": return Latency(args);
                case "axis": return Axis(args);
                case "stoptest": return StopTest(args);
                case "fakegame": return FakeGame();
                case "range": return Range(args);
                default:
                    Console.WriteLine("ffb-proof selftest | probe | listen [--seconds N] | pulse [--force 0.05] | axis [--exclusive] [--virtual] | latency [--force 0.03] [--rounds 10] | pass [--max 0.10] [--seconds N] --stop-key K | --stop-device D --stop-button N | stoptest [--stop-key K] [--seconds N]");
                    Console.WriteLine("Common: --wheel <part of the name>, --vjoy <device, default 1>, --priority high. Pause/Break stops the force, for good, at any moment. A file named stop in the log folder ends a run cleanly.");
                    return 2;
            }
        }
        catch (Exception ex)
        {
            Say("Stopped: " + ex.Message);
            return 1;
        }
        finally
        {
            _log?.Dispose();
        }
    }

    private static string? Option(string[] args, string name)
    {
        int i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    private static double Number(string[] args, string name, double fallback) =>
        double.TryParse(Option(args, name), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : fallback;

    private static void Say(string line)
    {
        Console.WriteLine(line);
        _log?.WriteLine(line);
    }

    private static string LogFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PitCrew", "ffb-proof");

    private static void OpenLog(string mode)
    {
        string folder = LogFolder;
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, $"{mode}-{DateTime.Now:yyyyMMdd-HHmmss}.log");
        _log = new StreamWriter(file) { AutoFlush = true };
        Say("Log: " + file);
    }

    private static List<DeviceInstance> ForceWheels(DirectInput input) =>
        input.GetDevices(DeviceClass.GameControl, DeviceEnumerationFlags.AttachedOnly | DeviceEnumerationFlags.ForceFeedback)
            .Where(d => !d.ProductName.Contains("vJoy", StringComparison.OrdinalIgnoreCase)).ToList();

    private static DeviceInstance FindWheel(DirectInput input, string[] args)
    {
        var wheels = ForceWheels(input);
        string? wanted = Option(args, "--wheel");
        if (wanted != null) wheels = wheels.Where(w => w.ProductName.Contains(wanted, StringComparison.OrdinalIgnoreCase)).ToList();
        if (wheels.Count == 0) throw new InvalidOperationException("No force feedback wheel found. Is it on, and is this tool allowed through HidHide?");
        if (wheels.Count > 1) throw new InvalidOperationException("More than one wheel: choose with --wheel. " + string.Join(", ", wheels.Select(w => w.ProductName)));
        return wheels[0];
    }

    private static int Probe()
    {
        using var input = new DirectInput();
        Console.WriteLine("Game controllers:");
        foreach (var d in input.GetDevices(DeviceClass.GameControl, DeviceEnumerationFlags.AttachedOnly))
            Console.WriteLine($"  {d.ProductName}  ({d.Type})");

        var wheels = ForceWheels(input);
        Console.WriteLine(wheels.Count == 0 ? "Force feedback wheel: none" : "Force feedback wheels:");
        foreach (var w in wheels)
        {
            Console.WriteLine("  " + w.ProductName);
            using var joy = new Joystick(input, w.InstanceGuid);   // looked at, not acquired
            Console.WriteLine($"    {joy.Capabilities.AxeCount} axes, {joy.Capabilities.ButtonCount} buttons");
            foreach (var o in joy.GetObjects().Where(o => (o.ObjectId.Flags & DeviceObjectTypeFlags.ForceFeedbackActuator) != 0))
                Console.WriteLine($"    force on: {o.Name}");
            Console.WriteLine("    effects: " + string.Join(", ", joy.GetEffects().Select(e => e.Name)));
        }

        Console.WriteLine(VJoy.Installed ? "vJoy: installed" : "vJoy: NOT installed");
        if (VJoy.Installed) ProbeVJoy(1);

        Console.WriteLine("Running that may hold the wheel: " + (string.Join(", ",
            Process.GetProcesses().Select(p => p.ProcessName).Where(n => n.Contains("SimHub", StringComparison.OrdinalIgnoreCase)
                || n.Contains("SimPro", StringComparison.OrdinalIgnoreCase)).Distinct()) is { Length: > 0 } busy ? busy : "nothing"));
        return 0;
    }

    private static unsafe void ProbeVJoy(uint id)
    {
        VJoy.UseInstalledLibrary();
        Console.WriteLine($"  version 0x{VJoy.GetvJoyVersion():X4} (this tool expects 0x{VJoy.ExpectedVersion:X4}), enabled: {VJoy.vJoyEnabled() != 0}");
        ushort dll = 0, driver = 0;
        Console.WriteLine($"  library and driver match: {VJoy.DriverMatch(&dll, &driver) != 0} (0x{dll:X4}, 0x{driver:X4})");
        int status = VJoy.GetVJDStatus(id);
        Console.WriteLine($"  device {id}: status {status} (0 ours, 1 free, 2 busy, 3 missing), force feedback: {VJoy.IsDeviceFfb(id) != 0}, X axis: {VJoy.GetVJDAxisExist(id, VJoy.AxisX) != 0}, buttons: {VJoy.GetVJDButtonNumber(id)}");
    }

    /// <summary>A small force, without a game: does the wheel obey, in which direction, and does it let go by itself?</summary>
    private static int Pulse(string[] args)
    {
        double force = Math.Min(Number(args, "--force", 0.05), 0.15);
        OpenLog("pulse");
        Say($"Pulse at {force:P0} of full force. Hands on the wheel, wheel free to move. Pause/Break stops. Starting in 5 seconds.");
        for (int i = 0; i < 50 && !_quit; i++) { Thread.Sleep(100); if (StopPressed()) return 1; }

        using var input = new DirectInput();
        using var window = new Form();
        var limiter = new ForceLimiter(force, slewPerSecond: 2, rampSeconds: 0.1);
        using var wheel = new WheelDevice(input, FindWheel(input, args), window.Handle, forForce: true);
        Say("Wheel: exclusive access granted");
        timeBeginPeriod(1);
        try
        {
            Hold(wheel, limiter, 1, 0.5, "plus: a pull in one direction");
            Hold(wheel, limiter, 0, 1.0, "nothing");
            Hold(wheel, limiter, -1, 0.5, "minus: a pull in the other direction");
            Hold(wheel, limiter, 0, 1.0, "nothing");
            Hold(wheel, limiter, 1, 0.5, "plus again, then this tool stops renewing the force on purpose");
            Say($"Not renewing now: the wheel must let go by itself within about {WheelDevice.EffectMilliseconds} ms. It must NOT keep pulling.");
            Watch(wheel, 2);
        }
        finally { timeEndPeriod(1); }
        Say("Done. Did it pull both ways, and did it let go in the last step?");
        return 0;
    }

    /// <summary>The wheel's position after the force was left to run out: a wheel that lets go stops being pushed. Pause/Break
    /// still works here, and is the one thing that renews the effect: with zero.</summary>
    private static void Watch(WheelDevice wheel, double seconds)
    {
        var clock = Stopwatch.StartNew();
        double nextLine = 0, start = wheel.Read().Position;
        while (clock.Elapsed.TotalSeconds < seconds && !_quit)
        {
            if (StopPressed()) { wheel.Apply(0); throw new InvalidOperationException("Stopped with Pause/Break"); }
            if (clock.Elapsed.TotalSeconds >= nextLine)
            {
                Say($"  {clock.Elapsed.TotalSeconds:F2} s  moved {wheel.Read().Position - start:+0.0000;-0.0000}");
                nextLine += nextLine < 0.5 ? 0.1 : 0.5;
            }
            Thread.Sleep(1);
        }
    }

    private static void Hold(WheelDevice wheel, ForceLimiter limiter, double wanted, double seconds, string what)
    {
        Say(what);
        double from = wheel.Read().Position;
        var clock = Stopwatch.StartNew();
        double last = 0;
        while (clock.Elapsed.TotalSeconds < seconds && !_quit)
        {
            double now = clock.Elapsed.TotalSeconds;
            wheel.Apply(StopPressed() ? 0 : limiter.Step(wanted, now - last, false));
            if (StopPressed()) { limiter.Stop(); wheel.Apply(0); throw new InvalidOperationException("Stopped with Pause/Break"); }
            last = now;
            Thread.Sleep(1);
        }
        Say($"  moved {wheel.Read().Position - from:+0.0000;-0.0000} of half the wheel's range");
    }

    /// <summary>Known effects on the virtual wheel, through DirectInput like a game: what <c>listen</c> reads must match. The wheel
    /// is chosen by the name vJoy, so this can not reach the real one.</summary>
    private static int FakeGame()
    {
        using var input = new DirectInput();
        using var window = new Form();
        var device = input.GetDevices(DeviceClass.GameControl, DeviceEnumerationFlags.AttachedOnly)
            .First(d => d.ProductName.Contains("vJoy", StringComparison.OrdinalIgnoreCase));
        using var joy = new WheelDevice(input, device, window.Handle, forForce: true);
        Console.WriteLine("Fake game on " + device.ProductName);

        void Play(double force, double seconds, string what)
        {
            Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff}  {what}");
            var clock = Stopwatch.StartNew();
            while (clock.Elapsed.TotalSeconds < seconds) { joy.Apply(force); Thread.Sleep(2); }
        }

        Play(0.4, 2, "constant +40%");
        Play(-0.2, 2, "constant -20%");
        Play(0, 1, "constant 0");
        joy.Dispose();

        var effects = new WheelDevice.ExtraEffects(input, device, window.Handle);
        Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff}  sine 30%, 5 Hz");
        effects.Sine(0.3, 5, 2);
        Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff}  spring centred at +50%, coefficient 40%");
        effects.Spring(0.5, 0.4, 2);
        Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff}  spring centred at -50%: the opposite sign");
        effects.Spring(-0.5, 0.4, 2);
        Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff}  ramp -30% to +30%");
        effects.Ramp(-0.3, 0.3, 2);
        Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff}  sine 10% around -30%");
        effects.SineOffset(0.1, -0.3, 5, 2);
        effects.Dispose();
        return 0;
    }

    /// <summary>How far the wheel really turns, from the axis every game and vJoy get. Reads only, no force.</summary>
    private static int Range(string[] args)
    {
        double seconds = Number(args, "--seconds", 60), lockDegrees = Number(args, "--lock", 900);
        OpenLog("range");
        using var input = new DirectInput();
        using var window = new Form();
        using var wheel = new WheelDevice(input, FindWheel(input, args), window.Handle, forForce: false);
        Say($"Turn the wheel fully to one side, then fully to the other. {seconds:F0} seconds, no force. Taking {lockDegrees:F0} degrees as the full axis.");
        double low = double.PositiveInfinity, high = double.NegativeInfinity, nextLine = 0;
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed.TotalSeconds < seconds && !_quit)
        {
            double position = wheel.Read().Position;
            low = Math.Min(low, position);
            high = Math.Max(high, position);
            if (clock.Elapsed.TotalSeconds >= nextLine)
            {
                nextLine += 5;
                Say($"{clock.Elapsed.TotalSeconds,5:F0} s  now {position * lockDegrees / 2,7:F1} deg   left {low * lockDegrees / 2,7:F1}   right {high * lockDegrees / 2,7:F1}   total {(high - low) * lockDegrees / 2,6:F1} deg");
            }
            Thread.Sleep(5);
        }
        Say($"Result: axis {low:F4} to {high:F4}, {(high - low) / 2:P1} of the axis used, {(high - low) * lockDegrees / 2:F1} of {lockDegrees:F0} degrees.");
        return 0;
    }

    private static bool StopPressed() => (GetAsyncKeyState(VkPause) & 0x8000) != 0;

    private static unsafe void RequireVJoy(uint id)
    {
        if (!VJoy.Installed) throw new InvalidOperationException("vJoy is not installed");
        VJoy.UseInstalledLibrary();
        if (VJoy.vJoyEnabled() == 0) throw new InvalidOperationException("vJoy is installed but not enabled");
        int version = VJoy.GetvJoyVersion();
        if (version != VJoy.ExpectedVersion)   // another layout would read as another force
            throw new InvalidOperationException($"vJoy version 0x{version:X4}, this tool is built for 0x{VJoy.ExpectedVersion:X4}");
        ushort dll = 0, driver = 0;
        if (VJoy.DriverMatch(&dll, &driver) == 0) throw new InvalidOperationException($"vJoy library 0x{dll:X4} and driver 0x{driver:X4} differ");
        if (VJoy.IsDeviceFfb(id) == 0) throw new InvalidOperationException($"vJoy device {id} has no force feedback: enable it in vJoyConf");
        if (VJoy.GetVJDAxisExist(id, VJoy.AxisX) == 0) throw new InvalidOperationException($"vJoy device {id} has no X axis");
        if (VJoy.GetVJDStatus(id) != VJoy.StatusFree) throw new InvalidOperationException($"vJoy device {id} is not free (status {VJoy.GetVJDStatus(id)})");
    }

    /// <summary>What the wheel's axis reports while nothing touches it: steady, or does it wander? Never a force: --exclusive takes
    /// the wheel the way pass does, with its effect at zero, and --virtual also opens vJoy the way latency does.</summary>
    private static int Axis(string[] args)
    {
        bool exclusive = args.Contains("--exclusive"), virtualToo = args.Contains("--virtual");
        double seconds = Number(args, "--seconds", 5);
        OpenLog("axis");
        using var input = new DirectInput();
        using var window = new Form();
        using var wheel = new WheelDevice(input, FindWheel(input, args), window.Handle, forForce: exclusive);
        WheelDevice? game = null;
        if (virtualToo)
        {
            var device = input.GetDevices(DeviceClass.GameControl, DeviceEnumerationFlags.AttachedOnly)
                .First(d => d.ProductName.Contains("vJoy", StringComparison.OrdinalIgnoreCase));
            game = new WheelDevice(input, device, window.Handle, forForce: exclusive);
        }
        Say($"Exclusive {exclusive}, vJoy open {virtualToo}. Hands off, no force.");
        var clock = Stopwatch.StartNew();
        double low = double.PositiveInfinity, high = double.NegativeInfinity, next = 0.25, first = double.NaN;
        while (clock.Elapsed.TotalSeconds < seconds && !_quit)
        {
            if (exclusive) wheel.Apply(0);
            double position = wheel.Read().Position;
            if (double.IsNaN(first)) { first = position; Say($"  first read {position:F4}"); }
            low = Math.Min(low, position);
            high = Math.Max(high, position);
            if (clock.Elapsed.TotalSeconds >= next)
            {
                Say($"  {clock.Elapsed.TotalSeconds,5:F2} s  position {position:F4}  low {low:F4}  high {high:F4}");
                next += next < 1 ? 0.25 : 1;
                low = double.PositiveInfinity;
                high = double.NegativeInfinity;
            }
            Thread.Sleep(1);
        }
        game?.Dispose();
        return 0;
    }

    /// <summary>The stop input to use, from --stop-key (a name of the Keys list, such as Pause or F12) and --stop-device with
    /// --stop-button. The wheel itself is refused: it can not be reached once it goes wild.</summary>
    private static StopInputs StopFrom(string[] args, string wheelName, Action<string> heard)
    {
        Keys key = Keys.None;
        string? keyName = Option(args, "--stop-key");
        if (keyName != null && !Enum.TryParse(keyName, ignoreCase: true, out key)) throw new InvalidOperationException("Unknown key: " + keyName);
        string? device = Option(args, "--stop-device");
        if (device != null && wheelName.Contains(device, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("The stop can not be on the wheel");
        return new StopInputs(key, device, (int)Number(args, "--stop-button", 0), heard);
    }

    /// <summary>Which inputs reach this tool, also with a game in front? Prints function keys, the stop key and every button of every other
    /// controller. Touches no force and no wheel, so it can run beside a game that uses the real wheel.</summary>
    private static int StopTest(string[] args)
    {
        double seconds = Number(args, "--seconds", 60);
        OpenLog("stoptest");
        object gate = new();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var input = new DirectInput();
        string wheelName = ForceWheels(input).FirstOrDefault()?.ProductName ?? "";
        var stops = StopFrom(args.Contains("--stop-key") ? args : args.Append("--stop-key").Append("Pause").ToArray(), wheelName,
            what => { lock (gate) Say($"{clock.Elapsed.TotalSeconds,6:F1} s  {what}"); });
        Say($"Press your stop candidates, also with the game in front. {seconds:F0} seconds, no force.");
        stops.Start(wheelName);
        while (clock.Elapsed.TotalSeconds < seconds && !_quit) Thread.Sleep(50);
        return 0;
    }

    /// <summary>--priority high: whether a hitch is this process waiting its turn. Off by default, so runs stay comparable.</summary>
    private static void UsePriority(string[] args)
    {
        if (!string.Equals(Option(args, "--priority"), "high", StringComparison.OrdinalIgnoreCase)) return;
        Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.High;
        Thread.CurrentThread.Priority = ThreadPriority.Highest;
        Say("Priority: high");
    }

    /// <summary>What the way through this tool costs: small steps sent straight to the wheel, and the same steps sent to the
    /// virtual wheel the way a game does, read back and passed on. Both get the same limiter and the wheel's answer is read the
    /// same way, so the difference is the tool. What a game's own way to the virtual wheel costs is not in this.</summary>
    private static unsafe int Latency(string[] args)
    {
        const uint id = 1;
        const double MaxTravel = 0.03, MaxStart = 0.2, StepTimeout = 0.25, HoldAfterMove = 0.01, Rest = 0.5;
        double force = Math.Min(Number(args, "--force", 0.03), 0.05);
        int rounds = Math.Clamp((int)Number(args, "--rounds", 10), 1, 50);

        RequireVJoy(id);
        OpenLog("latency");
        UsePriority(args);
        Say($"Latency at {force:P0} of full force. Hold the wheel lightly and centred: it will tick left and right. Pause/Break stops. Starting in 5 seconds.");
        for (int i = 0; i < 50 && !_quit; i++) { Thread.Sleep(100); if (StopPressed()) return 1; }

        using var input = new DirectInput();
        using var window = new Form();
        var real = FindWheel(input, args);
        var virtualWheel = input.GetDevices(DeviceClass.GameControl, DeviceEnumerationFlags.AttachedOnly)
            .First(d => d.ProductName.Contains("vJoy", StringComparison.OrdinalIgnoreCase));
        if (VJoy.AcquireVJD(id) == 0) throw new InvalidOperationException($"vJoy device {id} could not be taken");

        var clock = Stopwatch.StartNew();
        var mixer = new EffectMixer();
        var reader = new VJoyFfbReader(mixer, () => clock.Elapsed.TotalSeconds);
        var limiter = new ForceLimiter(force * 2, rampSeconds: 0.001);   // twice: the virtual wheel tops out at the ceiling of 0.5
        var direct = new List<double>();
        var through = new List<double>();
        int missed = 0, tooEarly = 0;
        timeBeginPeriod(1);
        try
        {
            using var wheel = new WheelDevice(input, real, window.Handle, forForce: true);
            reader.Start();
            using var game = new WheelDevice(input, virtualWheel, window.Handle, forForce: true);
            for (int i = 0; i < 20; i++) { wheel.Read(); Thread.Sleep(1); }   // the first reads can still be empty
            double home = wheel.Read().Position;
            Say($"Start position {home:F4}");
            if (Math.Abs(home) > MaxStart) throw new InvalidOperationException("The wheel is not near the centre: not starting");
            var recent = new Queue<string>();

            // One tick of the path. Returns the wheel's position.
            double last = clock.Elapsed.TotalSeconds;
            double Tick(bool viaGame, double wanted)
            {
                if (StopPressed()) { limiter.Stop(); wheel.Apply(0); throw new InvalidOperationException("Stopped with Pause/Break"); }
                double now = clock.Elapsed.TotalSeconds, dt = now - last;
                last = now;
                game.Apply(viaGame ? wanted : 0);
                double output = limiter.Step(viaGame ? mixer.Force(now, 0, 0) : wanted, dt, false);
                wheel.Apply(output);
                double position = wheel.Read().Position;
                recent.Enqueue($"    {now:F3} s  force {output:+0.0000;-0.0000}  position {position:F4}");
                if (recent.Count > 300) recent.Dequeue();
                if (Math.Abs(position - home) > MaxTravel)
                {
                    limiter.Stop();
                    wheel.Apply(0);
                    foreach (string line in recent) _log?.WriteLine(line);
                    throw new InvalidOperationException($"The wheel moved too far, {position:F4} from {home:F4}, at {now:F2} s: stopped");
                }
                return position;
            }

            void Settle(double seconds)
            {
                double until = clock.Elapsed.TotalSeconds + seconds;
                // A soft pull back to the start, or the steps add up: a free wheel coasts on after each one.
                double position = wheel.Read().Position;
                while (clock.Elapsed.TotalSeconds < until && !_quit)
                {
                    position = Tick(false, Math.Clamp((home - position) * 40, -0.25, 0.25));
                    Thread.Sleep(1);
                }
            }

            Settle(1);
            double low = double.PositiveInfinity, high = double.NegativeInfinity;
            double quietUntil = clock.Elapsed.TotalSeconds + 1;
            while (clock.Elapsed.TotalSeconds < quietUntil && !_quit)
            {
                double position = Tick(false, 0);
                low = Math.Min(low, position);
                high = Math.Max(high, position);
                Thread.Sleep(1);
            }
            double threshold = Math.Max(0.0003, 3 * (high - low));
            Say($"Standing still the axis moves {high - low:F5}; counting a move from {threshold:F5} ({threshold * 450:F2} degrees of 900).");

            for (int step = 0; step < rounds * 4 && !_quit; step++)
            {
                bool viaGame = step % 4 >= 2;
                double sign = step % 2 == 0 ? 1 : -1;
                Settle(Rest);
                double held = clock.Elapsed.TotalSeconds + 0.1;
                while (clock.Elapsed.TotalSeconds < held && !_quit) { Tick(false, 0); Thread.Sleep(1); }   // no pull at the start of a step
                double from = wheel.Read().Position, started = clock.Elapsed.TotalSeconds, moved = double.NaN;
                while (!_quit)
                {
                    double position = Tick(viaGame, sign * 0.5), now = clock.Elapsed.TotalSeconds;
                    if (double.IsNaN(moved) && Math.Abs(position - from) >= threshold) moved = now;
                    if (double.IsNaN(moved) ? now - started > StepTimeout : now - moved > HoldAfterMove) break;
                    Thread.Sleep(1);
                }
                double ms = (moved - started) * 1000;
                Say($"  step {step + 1}: {(viaGame ? "vJoy" : "direct")} {sign:+0;-0}  {ms:F1} ms  at {from:F4}");
                if (double.IsNaN(ms)) missed++;
                else if (ms < 2) tooEarly++;   // it was still moving from the step before
                else (viaGame ? through : direct).Add(ms);
            }
            Settle(0.3);
            wheel.Apply(0);
        }
        finally
        {
            timeEndPeriod(1);
            VJoy.ResetVJD(id);
            VJoy.RelinquishVJD(id);
        }

        direct.Sort();
        through.Sort();
        string Line(List<double> v) => v.Count == 0 ? "none"
            : $"{v.Count} steps, p10 {v[v.Count / 10]:F1}  median {v[v.Count / 2]:F1}  p90 {v[v.Count * 9 / 10]:F1} ms";
        Say("Straight to the wheel: " + Line(direct));
        Say("Through vJoy and tool: " + Line(through));
        if (direct.Count > 0 && through.Count > 0) Say($"The tool adds, median: {through[through.Count / 2] - direct[direct.Count / 2]:F1} ms");
        Say($"Not counted: {missed} without a move, {tooEarly} still moving.");
        return 0;
    }

    /// <summary>The real thing: wheel to virtual wheel, game's force to mixer, through the limiter, to the wheel if asked.</summary>
    private static unsafe int Drive(string[] args, bool withForce)
    {
        uint id = (uint)Number(args, "--vjoy", 1);
        double seconds = Number(args, "--seconds", double.PositiveInfinity), reportEvery = Number(args, "--report", 5);
        double strength = withForce ? Math.Min(Number(args, "--max", 0.10), ForceLimiter.Ceiling) : 0;

        // Pause/Break did not reach this tool during a drive in LMU (6 November): force needs a stop that was chosen and tested.
        if (withForce && !args.Contains("--stop-key") && !args.Contains("--stop-device"))
            throw new InvalidOperationException("pass needs --stop-key or --stop-device with --stop-button: test them with the stoptest mode");

        RequireVJoy(id);
        OpenLog(withForce ? "pass" : "listen");
        UsePriority(args);
        string stopFile = Path.Combine(LogFolder, "stop");
        File.Delete(stopFile);
        Say(withForce
            ? $"PASS at {strength:P0} of full force. Start with the game parked. Pause/Break stops the force for good."
            : "LISTEN: no force reaches the wheel; it only steers the virtual wheel.");

        using var input = new DirectInput();
        using var window = new Form();
        var instance = FindWheel(input, args);
        Say("Wheel: " + instance.ProductName);
        var stops = StopFrom(args, instance.ProductName, _ => { });
        stops.Start(instance.ProductName);

        int axisMax = 0;
        VJoy.GetVJDAxisMax(id, VJoy.AxisX, &axisMax);
        if (axisMax <= 0) axisMax = 32767;
        int virtualButtons = VJoy.GetVJDButtonNumber(id);
        if (VJoy.AcquireVJD(id) == 0) throw new InvalidOperationException($"vJoy device {id} could not be taken");

        var clock = Stopwatch.StartNew();
        var mixer = new EffectMixer();
        var limiter = new ForceLimiter(strength);
        var reader = new VJoyFfbReader(mixer, () => clock.Elapsed.TotalSeconds);
        var stats = new RunStats();
        var hitches = new List<string>();
        int hitchesSkipped = 0;
        bool[] sent = new bool[Math.Max(virtualButtons, 0)];
        timeBeginPeriod(1);
        try
        {
            using var wheel = new WheelDevice(input, instance, window.Handle, withForce);
            reader.Start();
            Say("Running. Bind the steering and force feedback in the game to vJoy. Ctrl+C ends.");

            double last = clock.Elapsed.TotalSeconds, position = 0, velocity = 0, nextReport = reportEvery, nextStopCheck = 1;
            double readMs = 0, feedMs = 0, mixMs = 0, applyMs = 0, reportMs = 0, sleepMs = 0;
            int[] collections = { GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2) };
            int lastAxis = -1;
            bool stopped = false, warned = false;
            while (!_quit && clock.Elapsed.TotalSeconds < seconds)
            {
                double now = clock.Elapsed.TotalSeconds, dt = now - last;
                last = now;

                // A slow turn of the loop just ended: which part took it? Kept in memory, a file write here would add its own.
                double gameGapMs = (now - mixer.LastPacketAt) * 1000;
                if (dt * 1000 >= HitchMilliseconds)
                {
                    int gen0 = GC.CollectionCount(0), gen1 = GC.CollectionCount(1), gen2 = GC.CollectionCount(2);
                    if (hitches.Count < HitchLinesPerReport)
                        hitches.Add($"  hitch at {now:F2} s: {dt * 1000:F1} ms = read {readMs:F1} feed {feedMs:F1} mix {mixMs:F1} wheel {applyMs:F1} report {reportMs:F1} sleep {sleepMs:F1}" +
                                    $"; last game packet {gameGapMs:F1} ms ago; collections {gen0 - collections[0]}/{gen1 - collections[1]}/{gen2 - collections[2]}");
                    else hitchesSkipped++;
                    collections = new[] { gen0, gen1, gen2 };
                }
                long started = Stopwatch.GetTimestamp();

                var (newPosition, buttons) = wheel.Read();
                readMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                started = Stopwatch.GetTimestamp();
                if (dt > 0) velocity += (((newPosition - position) / dt) - velocity) * Math.Min(1, dt / 0.01);   // about 10 ms smoothing
                position = newPosition;

                int axis = (int)Math.Round((position + 1) / 2 * axisMax);
                if (axis != lastAxis) { VJoy.SetAxis(axis, id, VJoy.AxisX); lastAxis = axis; }
                for (int b = 0; b < sent.Length && b < buttons.Length; b++)
                    if (buttons[b] != sent[b]) { VJoy.SetBtn(buttons[b] ? 1 : 0, id, (byte)(b + 1)); sent[b] = buttons[b]; }
                feedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;

                if (!stopped && (stops.StoppedBy != null || StopPressed()))
                {
                    limiter.Stop();
                    wheel.Apply(0);
                    stopped = true;
                    Say($"STOP at {now:F1} s by {stops.StoppedBy ?? "Pause/Break"}: force is zero and stays zero. The steering still works; Ctrl+C ends.");
                }

                started = Stopwatch.GetTimestamp();
                double wanted = mixer.Force(now, position, velocity);
                double output = limiter.Step(wanted, dt, now - mixer.LastPacketAt > SilenceSeconds);
                mixMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                started = Stopwatch.GetTimestamp();
                if (withForce) wheel.Apply(output);
                applyMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                stats.Add(dt, applyMs, wanted, output, gameGapMs);

                started = Stopwatch.GetTimestamp();
                if (now >= nextStopCheck)
                {
                    nextStopCheck = now + 1;
                    if (File.Exists(stopFile)) { File.Delete(stopFile); Say($"Stop file at {now:F1} s: ending cleanly."); _quit = true; }
                }
                if (now >= nextReport)
                {
                    nextReport = now + reportEvery;
                    Say(stats.TakeLine(now, reader.Errors));
                    foreach (string hitch in hitches) Say(hitch);
                    if (hitchesSkipped > 0) Say($"  and {hitchesSkipped} more hitches");
                    hitches.Clear();
                    hitchesSkipped = 0;
                    if (mixer.Unannounced > 0 && !warned && !mixer.Seen().ContainsKey("start"))   // a force before its report is normal at the very start
                    {
                        warned = true;
                        Say("WARNING: the game started before this tool, so its effects are unknown and NO force passes. Restart the game (not this tool).");
                    }
                }
                reportMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                started = Stopwatch.GetTimestamp();
                Thread.Sleep(1);
                sleepMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            }
            wheel.Apply(0);
            Say(stats.TakeLine(clock.Elapsed.TotalSeconds, reader.Errors));
            foreach (string hitch in hitches) Say(hitch);
        }
        finally
        {
            timeEndPeriod(1);
            VJoy.ResetVJD(id);
            VJoy.RelinquishVJD(id);
        }

        Say("What the game sent, in total:");
        foreach (var (what, count) in mixer.Seen().OrderByDescending(p => p.Value)) Say($"  {count,9}  {what}");
        var notMixed = mixer.Unsupported();
        Say(notMixed.Length == 0 ? "Everything it sent is mixed." : "Sent but NOT mixed: " + string.Join(", ", notMixed));
        if (limiter.BadValues > 0) Say($"Broken values: {limiter.BadValues}");
        if (mixer.Unannounced > 0 && !mixer.Seen().ContainsKey("start")) Say($"Force updates for an effect never announced: {mixer.Unannounced}. Start this tool before the game.");
        return 0;
    }
}

/// <summary>Numbers per five seconds: how steady the loop is, what the wheel call costs, and how hard the game drives.</summary>
internal sealed class RunStats
{
    private readonly List<double> _loop = new(6000), _apply = new(6000), _wanted = new(6000);
    private double _peakOutput, _lowest = double.PositiveInfinity, _highest = double.NegativeInfinity, _gameGap;
    private long _over;

    public void Add(double dt, double applyMs, double wanted, double output, double gameGapMs)
    {
        if (Math.Abs(wanted) > 0.01 && gameGapMs < 1000) _gameGap = Math.Max(_gameGap, gameGapMs);   // a force is held: not a pause
        _loop.Add(dt * 1000);
        _apply.Add(applyMs);
        _wanted.Add(Math.Abs(wanted));
        _lowest = Math.Min(_lowest, wanted);
        _highest = Math.Max(_highest, wanted);
        _peakOutput = Math.Max(_peakOutput, Math.Abs(output));
        if (Math.Abs(wanted) >= 0.99) _over++;
    }

    private static double Percentile(List<double> sorted, double share) =>
        sorted.Count == 0 ? 0 : sorted[Math.Min(sorted.Count - 1, (int)(sorted.Count * share))];

    public string TakeLine(double now, long errors)
    {
        _loop.Sort(); _apply.Sort(); _wanted.Sort();
        string line = $"{now,7:F1} s  loop p50 {Percentile(_loop, 0.5):F1} p99 {Percentile(_loop, 0.99):F1} max {Percentile(_loop, 1):F1} ms" +
                      $"  wheel call p99 {Percentile(_apply, 0.99):F2} ms" +
                      $"  game force p50 {Percentile(_wanted, 0.5):P0} p95 {Percentile(_wanted, 0.95):P0} peak {Percentile(_wanted, 1):P0}" +
                      $"  at full scale {(_wanted.Count == 0 ? 0 : (double)_over / _wanted.Count):P1}" +
                      $"  signed {_lowest:P0}..{_highest:P0}  to wheel peak {_peakOutput:P1}  errors {errors}  game gap max {_gameGap:F1} ms";
        _loop.Clear(); _apply.Clear(); _wanted.Clear();
        _peakOutput = 0;
        _gameGap = 0;
        _lowest = double.PositiveInfinity;
        _highest = double.NegativeInfinity;
        _over = 0;
        return line;
    }
}
