// The player's session as the app's host drives the engine (SessionHost.Tick): per frame the replay check, the spotter,
// the HUD modes, the session start and the laps (the recorder's hooks), the field, the analysis, and once the setup.
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;

sealed class AiCar
{
    public readonly string Name;
    public readonly Car Car;
    public int Laps;
    public float Best, Last;
    public double LapStart;
    public PitMode Pit = PitMode.None;
    public int PitOnLap = -1;
    public double PitUntil;
    public float Lateral;

    public AiCar(string name, Track track, double s, float grip, float top)
    {
        Name = name;
        Car = new Car(track, s) { LatGrip = grip, TopSpeed = top };
        Car.UsePlan(new LapPlan { Grip = Enumerable.Repeat(0.93f, Car.Corners).ToArray() });
    }
}

sealed class Drive
{
    public readonly Run Run;
    public readonly Track Track;
    public readonly Car Car;
    public readonly List<AiCar> Field = new();
    private readonly TelemetryData _built = new();
    private readonly SessionState _state;
    private readonly Func<int, LapPlan> _plan;
    public double LapStart;
    public int Laps;
    public float Best;
    public float Last;
    public bool LapInvalid;
    public bool Started;
    public bool SetupSent;
    public float Fuel = 0.6f;
    public float Wear;
    public RaceState RaceState = RaceState.Racing;
    public PitMode Pit = PitMode.None;
    public bool Drift, Rally;
    public int LapsInEvent;
    public float SessionLength = 1800f;
    public double SessionStartedAt;
    // what happens now
    public double SpinUntil = -1, SpinFrom = -1;
    public bool Stopped;
    /// <summary>Into the pits at the end of this lap (-1: never), standing six seconds, with fuel added.</summary>
    public int PitAtEndOfLap = -1;
    public double PitUntil;
    public float Refuel = 0.1f;
    /// <summary>After the analysis of every frame: the host's mode work (drift, rally).</summary>
    public Action? AfterAnalyze;
    /// <summary>The race is run after this many laps: the flag, and the player's car finished.</summary>
    public int FinishAfterLaps = -1;
    public float Collision;
    public GameState Game = GameState.IngamePlaying;
    /// <summary>The first lap the recorder hands on (the practice's out-lap is not; a race's lap 1 is).</summary>
    public int FirstCounted = 1;

    public Drive(Run run, Track track, SessionState state, double startS, Func<int, LapPlan> plan)
    {
        Run = run;
        Track = track;
        _state = state;
        _plan = plan;
        Car = new Car(track, startS) { V = 0 };
        Car.UsePlan(plan(0));
    }

    /// <summary>The game restarted the session: back before the line, no laps; the host starts the session again.</summary>
    public void Restart(double startS)
    {
        Laps = 0;
        LapStart = Run.Seconds;
        Best = 0;
        Last = 0;
        LapInvalid = false;
        Started = false;
        SpinFrom = -1;
        SpinUntil = -1;
        Car.S = startS;
        Car.V = 0;
        Car.UsePlan(_plan(0));
    }

    /// <summary>One frame: the car moves dt on, the frame goes to the engine as the host gives it.</summary>
    public void Tick(Func<TelemetryData, TelemetryData>? tweak = null)
    {
        Run.Advance(Run.FrameTicks);
        double now = Run.Seconds;
        double before = Car.S;
        var plan = Car.Plan;
        float lapDistance = Track.OnLap(Car.S);
        int corner = Car.CornerAt(lapDistance);
        bool spinning = now < SpinUntil;
        if (Stopped) { Car.V = 0; Car.A = 0; }
        else if (spinning)
        {
            Car.A = -9f;
            Car.V = MathF.Max(1f, Car.V - 9f * (float)Run.Dt);
            Car.S += Car.V * Run.Dt;
        }
        else if (Pit == PitMode.InPit) { Car.V = 0; Car.A = 0; }
        else Car.Step(Run.Dt, Pit != PitMode.None ? 0.45f : RaceState == RaceState.Finished ? 0.5f : 1f);
        if (Pit != PitMode.None && Pit != PitMode.InPit) Car.V = MathF.Min(Car.V, 22f);
        // the pit stop: in on the last 250 m, standing at the line, out over the first 300 m
        if (PitAtEndOfLap >= 0 && Laps == PitAtEndOfLap - 1 && Pit == PitMode.None && lapDistance > Track.Length - 250) Pit = PitMode.DrivingIntoPits;
        if (Pit == PitMode.InPit && now >= PitUntil) Pit = PitMode.DrivingOutOfPits;
        if (Pit == PitMode.DrivingOutOfPits && Track.OnLap(Car.S) > 300 && Track.OnLap(Car.S) < 900) { Pit = PitMode.None; PitAtEndOfLap = -1; }

        // A spin is planned in a corner: it starts at its apex
        if (!spinning && plan.SpinCorner >= 0 && SpinFrom < 0 && corner == plan.SpinCorner
            && lapDistance >= (Car.Corner(corner).Start + Car.Corner(corner).End) / 2f)
        {
            SpinFrom = now;
            SpinUntil = now + 2.5;
        }

        bool crossed = Math.Floor(Car.S / Track.Length) > Math.Floor(before / Track.Length);
        int lapsBefore = Laps;
        float lapTime = 0;
        if (crossed)
        {
            Laps++;
            lapTime = (float)(now - LapStart);
            if (lapsBefore >= FirstCounted && !LapInvalid && (Best <= 0 || lapTime < Best)) Best = lapTime;
            Last = lapTime;
            LapStart = now;
            Car.UsePlan(_plan(Laps));
            SpinFrom = -1;
            Fuel -= 0.025f;
            Wear += 0.012f;
            if (Pit == PitMode.DrivingIntoPits)
            {
                Pit = PitMode.InPit;
                PitUntil = now + 6;
                Fuel += Refuel;
                Car.V = 0;
            }
            if (FinishAfterLaps >= 0 && Laps >= FinishAfterLaps) RaceState = RaceState.Finished;
        }

        lapDistance = Track.OnLap(Car.S);
        corner = Car.CornerAt(lapDistance);
        plan = Car.Plan;
        bool coasting = plan.CoastCorner >= 0 && corner == plan.CoastCorner
                        && lapDistance < Car.Corner(corner).Start - 60 && lapDistance >= Car.Corner(corner).Start - 120;
        bool lockup = plan.LockupCorner >= 0 && corner == plan.LockupCorner && Car.A < -2f && lapDistance < Car.Corner(corner).Start;
        bool off = plan.OffCorner >= 0 && corner == plan.OffCorner && lapDistance >= Car.Corner(corner).Start
                   && lapDistance < Car.Corner(corner).Start + 60;
        if (off || spinning) LapInvalid = true;

        var t = _built;
        Frames.Car(t, Car, (float)(now - LapStart), coasting, lockup, off, spinning, Wear, Fuel);
        t.GameState = Game;
        t.LastCollisionMagnitude = Collision;
        t.SessionState = _state;
        t.RaceState = RaceState;
        t.TrackName = Track.Name;
        t.TrackVariation = "GP";
        t.CarName = "Parity GT3";
        t.CarClass = "GT3";
        t.PlayerName = "Player";
        t.LapsCompleted = Math.Max(0, Laps);
        t.CurrentLap = Laps + 1;
        t.LastLapTime = Last;
        t.BestLapTime = Best;
        t.LapInvalidated = LapInvalid;
        t.NumSectors = 3;
        t.LapsInEvent = (uint)LapsInEvent;
        t.SessionDuration = SessionLength;
        t.SessionTimeRemaining = Frames.Q((float)Math.Max(0, SessionLength - (now - SessionStartedAt)), 1);
        t.PitMode = Pit;
        t.AntiLockSetting = 3;
        t.TractionControlSetting = 2;
        t.Participants = Participants(now);
        t.NumParticipants = t.Participants.Length;
        t.Position = t.Participants.FirstOrDefault(p => p.Name == "Player")?.RacePosition ?? 1;
        var frame = Run.Push(tweak?.Invoke(t) ?? t);

        // the host's order (SessionHost.Tick)
        Run.View();
        Run.Spot();
        Run.Modes(Drift, false, Rally);
        if (!Started)
        {
            Started = true;
            Run.Start();
            Run.FieldStart();
        }
        else if (crossed && lapsBefore >= FirstCounted)
            Run.Lap(lapTime, Best, Laps, !LapInvalid);
        Run.Field();
        Run.Analyze();
        AfterAnalyze?.Invoke();
        if (!SetupSent && frame.Speed > 5)
        {
            SetupSent = true;
            Run.Setup(frame.BrakeBias, frame.TyrePressure, frame.Wings[0], frame.Wings[1], frame.AntiLockSetting, frame.TractionControlSetting);
        }
        if (crossed) LapInvalid = false;
    }

    private ParticipantData[] Participants(double now)
    {
        var all = new List<(string Name, double S, float V, int Laps, float Best, float Last, PitMode Pit, float[] Pos)>();
        var (px, pz, ph, _) = Track.At(Car.S);
        all.Add(("Player", Car.S, Car.V, Math.Max(0, Laps), Best, Last, Pit, new[] { Frames.Q(px, 16), 0f, Frames.Q(pz, 16) }));
        foreach (var ai in Field)
        {
            var c = ai.Car;
            double beforeS = c.S;
            if (RaceState == RaceState.NotStarted) c.V = 0;
            else if (ai.Pit == PitMode.InPit)
            {
                c.V = 0;
                if (now >= ai.PitUntil) ai.Pit = PitMode.DrivingOutOfPits;
            }
            else c.Step(Run.Dt, ai.Pit != PitMode.None ? 0.4f : 1f);
            float on = Track.OnLap(c.S);
            if (ai.PitOnLap == ai.Laps + 1 && ai.Pit == PitMode.None && on > Track.Length - 250) ai.Pit = PitMode.DrivingIntoPits;
            if (Math.Floor(c.S / Track.Length) > Math.Floor(beforeS / Track.Length))
            {
                if (ai.Laps >= FirstCounted)
                {
                    ai.Last = (float)(now - ai.LapStart);
                    if (ai.Best <= 0 || ai.Last < ai.Best) ai.Best = ai.Last;
                }
                ai.Laps++;
                ai.LapStart = now;
                if (ai.Pit == PitMode.DrivingIntoPits) { ai.Pit = PitMode.InPit; ai.PitUntil = now + 8; }
            }
            if (ai.Pit == PitMode.DrivingOutOfPits && on > 250 && on < 600) ai.Pit = PitMode.None;
            var (x, z, h, _) = Track.At(c.S);
            // side by side with the player: a car's width to the right
            double gap = c.S - Car.S;
            float lateral = Math.Abs(gap) < 14 ? 3.2f : 0f;
            float nx = MathF.Sin(h), nz = -MathF.Cos(h);
            all.Add((ai.Name, c.S, c.V, Math.Max(0, ai.Laps), ai.Best, ai.Last, ai.Pit,
                new[] { Frames.Q(x + nx * lateral, 16), 0f, Frames.Q(z + nz * lateral, 16) }));
        }
        var order = all.OrderByDescending(a => a.S).Select(a => a.Name).ToList();
        return all.Select(a => new ParticipantData
        {
            VehicleId = "", IsActive = true, Name = a.Name, CarClass = "GT3", RacePosition = order.IndexOf(a.Name) + 1,
            LapsCompleted = a.Laps, CurrentLapDistance = Track.OnLap(a.S), Speed = Frames.Q(a.V, 64),
            RaceState = a.Name == "Player" || RaceState == RaceState.NotStarted ? RaceState
                : FinishAfterLaps >= 0 && a.Laps >= FinishAfterLaps ? RaceState.Finished : RaceState.Racing,
            PitMode = a.Pit, FastestLapTime = a.Best, LastLapTime = a.Last, WorldPosition = a.Pos,
        }).ToArray();
    }
}
