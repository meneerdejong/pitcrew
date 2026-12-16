// Writes the tapes and transcripts of engine/testdata (see ../README.md): simulated sessions through the C# coaching engine
// with its clock replaced (rewrite_clock.py). Arguments: the output folder, the sandbox folder (for the logs and the folders
// the engine would read), and optionally the names of the sessions to make.
using System.Globalization;
using PitCrewSharp.Core.Models;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;

string outDir = Path.GetFullPath(args[0]);
string sandbox = Path.GetFullPath(args[1]);
var only = args.Skip(2).ToHashSet();
Directory.CreateDirectory(sandbox);
// Before anything logs: the logs go to the sandbox, never to the player's folder
Environment.SetEnvironmentVariable("PITCREW_LOG_DIR", Path.Combine(sandbox, "logs"));
VirtualClock.FolderRoot = Path.Combine(sandbox, "folders");
PitCrewSharp.Services.CoachingEngine.CarloOverridesPath = Path.Combine(sandbox, "folders", "carlo_setup_overrides.json");
PitCrewSharp.Services.CoachingEngine.CarloSetupScreensPath = Path.Combine(sandbox, "folders", "carlo_setup_screens.json");
PitCrewSharp.Services.CoachingEngine.SetupScreenPictures = Path.Combine(sandbox, "folders", "SetupScreens");
if (Directory.Exists(Path.Combine(sandbox, "logs"))) Directory.Delete(Path.Combine(sandbox, "logs"), true);
Directory.CreateDirectory(Path.Combine(sandbox, "logs"));

var track = Track.ParityRing();
Console.WriteLine($"track {track.Length} m");

bool Want(string name) => only.Count == 0 || only.Contains(name);

if (Want("practice_en")) Sessions.Practice(track, outDir, "practice_en", "en", "practice");
// the same frames in Dutch: only the transcript differs
if (Want("practice_nl")) Sessions.Practice(track, outDir, "practice_nl", "nl", null);
if (Want("race_en")) Sessions.Race(track, outDir, "race_en", "en", "race");
if (Want("race_nl")) Sessions.Race(track, outDir, "race_nl", "nl", null);
if (Want("qualify_en")) Sessions.Qualify(track, outDir);
if (Want("restart_en")) Sessions.Restart(track, outDir);
if (Want("talkback_en")) Sessions.TalkBackSession(track, outDir);
if (Want("drift_en")) Sessions.Drift(track, outDir);
if (Want("rally_en")) Sessions.Rally(track, outDir);
if (Want("incidents_en")) Sessions.Incidents(track, outDir);

static class Sessions
{
    static LapPlan Plain(int corners, float pace) => new()
    {
        Grip = Enumerable.Repeat(pace, corners).ToArray(),
        BrakeDecel = Enumerable.Repeat(13f, corners).ToArray(),
    };

    /// <summary>
    /// A race of five laps from the grid, the player fourth of six: a lockup, a spin, a car faster than the player passing
    /// alongside, a slower one passed, a rival pitting, too little fuel for the distance and a stop for it, the flag.
    /// </summary>
    public static void Race(Track track, string outDir, string name, string lang, string? tape)
    {
        var run = new Run(name, lang, "Automobilista 2", outDir);
        int corners = track.Corners().Count;
        LapPlan PlayerPlan(int lap)
        {
            var plan = Plain(corners, 0.93f);
            if (lap == 1) plan.LockupCorner = 0;
            if (lap == 2) plan.SpinCorner = 5;
            return plan;
        }
        var drive = new Drive(run, track, SessionState.Race, -40, PlayerPlan)
        {
            Laps = -1, FirstCounted = 0, LapsInEvent = 5, FinishAfterLaps = 5, Fuel = 0.115f, Refuel = 0.06f,
            PitAtEndOfLap = 3, RaceState = RaceState.NotStarted, Stopped = true, SessionLength = 600,
        };
        (string Name, double S, float Grip, float Top)[] grid =
        {
            ("Alex Rossi", -10, 15.4f, 71f), ("Ben Novak", -20, 15.2f, 70.5f), ("Carl Jansen", -30, 14.2f, 68f),
            ("Dirk Kowalski", -50, 15.9f, 72f), ("Emil Silva", -60, 13.8f, 67f),
        };
        foreach (var (driver, s, grip, top) in grid)
            drive.Field.Add(new AiCar(driver, track, s, grip, top) { Laps = -1 });
        drive.Field[1].PitOnLap = 2;
        // on the grid, then the lights
        for (int i = 0; i < 16 * 5; i++) drive.Tick();
        drive.RaceState = RaceState.Racing;
        drive.Stopped = false;
        for (int i = 0; i < 16 * 60 * 8 && drive.RaceState != RaceState.Finished; i++) drive.Tick();
        // the cool-down lap after the flag
        for (int i = 0; i < 16 * 30; i++) drive.Tick();
        run.Save(tape);
    }

    /// <summary>
    /// A short race with what goes wrong: a yellow flag, a blue flag, rain coming, a hit with damage, worn tyres and hot
    /// brakes, and the driver asking about the car, the weather and the tyres.
    /// </summary>
    public static void Incidents(Track track, string outDir)
    {
        var run = new Run("incidents_en", "en", "Automobilista 2", outDir);
        int corners = track.Corners().Count;
        var drive = new Drive(run, track, SessionState.Race, -30, lap => Plain(corners, 0.93f))
        {
            Laps = -1, FirstCounted = 0, LapsInEvent = 3, FinishAfterLaps = 3, Fuel = 0.5f, Wear = 0.5f,
            RaceState = RaceState.NotStarted, Stopped = true, SessionLength = 600,
        };
        drive.Field.Add(new AiCar("Alex Rossi", track, -10, 15.4f, 71f) { Laps = -1 });
        drive.Field.Add(new AiCar("Ben Novak", track, -20, 14.6f, 69f) { Laps = -1 });
        drive.Field.Add(new AiCar("Dirk Kowalski", track, -40, 16.5f, 73f) { Laps = -1 });
        bool hitDone = false;
        float aero = 0, rain = 0;
        TelemetryData Trouble(TelemetryData t)
        {
            float at = t.LapDistance;
            int lap = drive.Laps;
            t.HighestFlag = lap == 0 && at > 600 && at < 900 ? FlagColour.Yellow
                : lap == 1 && at > 1200 && at < 1400 ? FlagColour.Blue : FlagColour.None;
            t.FlagReason = t.HighestFlag == FlagColour.Yellow ? FlagReason.VehicleCrash : FlagReason.None;
            if (lap >= 1) rain = MathF.Min(0.6f, rain + 0.0005f);
            t.RainDensity = Frames.Q(rain, 256);
            if (!hitDone && lap == 1 && at > 1800) { hitDone = true; aero = 0.25f; t.LastCollisionMagnitude = 2500; }
            t.AeroDamage = aero;
            t.SuspensionDamage = new[] { aero * 0.4f, 0f, 0f, 0f };
            t.BrakeTemp = t.BrakeTemp.Select(b => b + 280f).ToArray();
            return t;
        }
        for (int i = 0; i < 16 * 5; i++) drive.Tick(Trouble);
        drive.RaceState = RaceState.Racing;
        drive.Stopped = false;
        int asked = -1;
        string[][] asks = { new[] { "how are my tyres" }, new[] { "is the car damaged", "what is the weather doing" }, new[] { "Carlo, how are my brakes?" } };
        for (int i = 0; i < 16 * 60 * 5 && drive.RaceState != RaceState.Finished; i++)
        {
            drive.Tick(Trouble);
            if (drive.Laps >= 0 && drive.Laps < asks.Length && asked < drive.Laps && run.Frame.LapDistance > 2000)
            {
                asked = drive.Laps;
                foreach (var heard in asks[drive.Laps])
                {
                    run.Ask(heard);
                    for (int k = 0; k < 16 * 2; k++) drive.Tick(Trouble);
                }
            }
        }
        for (int i = 0; i < 16 * 25; i++) drive.Tick(Trouble);
        run.Save("incidents");
    }

    /// <summary>Qualifying: an out-lap, three flying laps with traffic on the track, the in-lap.</summary>
    public static void Qualify(Track track, string outDir)
    {
        var run = new Run("qualify_en", "en", "Automobilista 2", outDir);
        int corners = track.Corners().Count;
        var drive = new Drive(run, track, SessionState.Qualify, -150, lap => Plain(corners, lap switch { 0 => 0.88f, 1 => 0.95f, 2 => 0.96f, _ => 0.955f }))
        {
            SessionLength = 900,
        };
        drive.Field.Add(new AiCar("Alex Rossi", track, 400, 14.8f, 69f));
        drive.Field.Add(new AiCar("Ben Novak", track, 1200, 13.5f, 66f));
        drive.Field.Add(new AiCar("Carl Jansen", track, -900, 15.3f, 71f));
        for (int i = 0; i < 16 * 60 * 6 && drive.Laps < 4; i++) drive.Tick();
        drive.Pit = PitMode.DrivingIntoPits;
        for (int i = 0; i < 16 * 8; i++) drive.Tick();
        drive.Pit = PitMode.InPit;
        drive.PitUntil = double.MaxValue;
        for (int i = 0; i < 16 * 15; i++) drive.Tick();
        run.Save("qualify");
    }

    /// <summary>A practice restarted twice: after three laps (new intros), and again half a minute later (the same session
    /// again within a minute and a half: no intros).</summary>
    public static void Restart(Track track, string outDir)
    {
        var run = new Run("restart_en", "en", "Automobilista 2", outDir);
        int corners = track.Corners().Count;
        var drive = new Drive(run, track, SessionState.Practice, -150, lap => Plain(corners, lap < 2 ? 0.9f : 0.94f));
        for (int i = 0; i < 16 * 60 * 5 && drive.Laps < 3; i++) drive.Tick();
        for (int i = 0; i < 16 * 20; i++) drive.Tick();
        for (int restart = 0; restart < 2; restart++)
        {
            drive.Game = GameState.IngameRestarting;
            drive.Stopped = true;
            for (int i = 0; i < 16; i++) drive.Tick();
            drive.Game = GameState.IngamePlaying;
            drive.Stopped = false;
            drive.Restart(-150);
            for (int i = 0; i < 16 * (restart == 0 ? 30 : 60 * 4) && drive.Laps < 3; i++) drive.Tick();
        }
        run.Save("restart");
    }

    /// <summary>A practice in which the driver talks to the coaches: questions to Jack and Carlo, a quiet lap and back,
    /// thanks, a radio check, a line muted.</summary>
    public static void TalkBackSession(Track track, string outDir)
    {
        var run = new Run("talkback_en", "en", "Automobilista 2", outDir);
        int corners = track.Corners().Count;
        var drive = new Drive(run, track, SessionState.Practice, -150, lap => PracticePlan(corners, lap));
        var asks = new Dictionary<int, string[]>
        {
            [1] = new[] { "radio check", "Carlo, how much fuel do I have?" },
            [2] = new[] { "Jack, how am I doing?", "how are my tyres" },
            [3] = new[] { "Jack, where should I brake?", "what can this car do", "everyone quiet" },
            [4] = new[] { "you can talk again", "Jack, how was that lap?" },
            [5] = new[] { "stop saying that", "where am I losing time", "thanks Jack" },
            [6] = new[] { "Carlo, how are my brakes?", "what is my best lap", "who is leading" },
        };
        int asked = 0;
        for (int i = 0; i < 16 * 60 * 9 && drive.Laps < 7; i++)
        {
            drive.Tick();
            // the questions come half a lap after the line
            if (asks.TryGetValue(drive.Laps, out var said) && asked < drive.Laps && run.Frame.LapDistance > track.Length / 2)
            {
                asked = drive.Laps;
                foreach (var heard in said)
                {
                    run.Ask(heard);
                    for (int k = 0; k < 16 * 3; k++) drive.Tick();
                }
            }
        }
        run.Save("talkback");
    }

    /// <summary>Sideways through every corner with the drift mode on: the scorer's events go to Jack.</summary>
    public static void Drift(Track track, string outDir)
    {
        var run = new Run("drift_en", "en", "Assetto Corsa", outDir);
        int corners = track.Corners().Count;
        var drive = new Drive(run, track, SessionState.Practice, -150, lap => Plain(corners, 0.8f)) { Drift = true };
        drive.AfterAnalyze = () => run.DriftUpdate((float)Run.Dt);
        int frame = 0;
        TelemetryData Sideways(TelemetryData t)
        {
            frame++;
            float k = drive.Track.At(drive.Car.S).Curv;
            // in the corners the car slides at 25-40 degrees (more on the second lap), on the straights it is straight
            float angle = k == 0 ? 0f : (drive.Laps >= 2 ? 40f : 25f) * MathF.Sign(-k) * MathF.PI / 180f;
            // the third lap: a spin out of the drift in the chicane
            if (drive.Laps == 3 && drive.Car.CornerAt(t.LapDistance) == 3) angle = 120f * MathF.PI / 180f;
            float v = t.Speed;
            t.LocalVelocity = new[] { Frames.Q(v * MathF.Sin(angle), 64), 0f, Frames.Q(v * MathF.Cos(angle), 64) };
            t.Throttle = k == 0 ? t.Throttle : 0.85f;
            return t;
        }
        for (int i = 0; i < 16 * 60 * 6 && drive.Laps < 5; i++) drive.Tick(Sideways);
        run.Save("drift");
    }

    /// <summary>A rally stage (one lap of the circuit as the stage): the start, a hit, a stop off the road and back on, the
    /// finish.</summary>
    public static void Rally(Track track, string outDir)
    {
        var run = new Run("rally_en", "en", "DiRT Rally 2.0", outDir);
        int corners = track.Corners().Count;
        var drive = new Drive(run, track, SessionState.TimeAttack, 0, lap => Plain(corners, 0.85f))
        {
            Rally = true, Laps = 0, FirstCounted = 0, Stopped = true,
        };
        drive.AfterAnalyze = () => run.RallyUpdate((float)Run.Dt);
        for (int i = 0; i < 16 * 3; i++) drive.Tick();
        drive.Stopped = false;
        bool hit = false, stopped = false;
        for (int i = 0; i < 16 * 60 * 3 && drive.Laps < 1; i++)
        {
            float at = track.OnLap(drive.Car.S);
            drive.Collision = 0;
            if (!hit && at > 700) { hit = true; drive.Collision = 3000; }
            if (!stopped && at > 1500)
            {
                stopped = true;
                drive.Stopped = true;
                for (int k = 0; k < 16 * 8; k++) drive.Tick();
                drive.Stopped = false;
            }
            drive.Tick();
        }
        drive.Stopped = true;
        for (int i = 0; i < 16 * 15; i++) drive.Tick();
        run.Save("rally");
    }

    /// <summary>Lap plans of a practice: a lockup, coasting, an off, a spin, and clean laps getting faster.</summary>
    public static LapPlan PracticePlan(int corners, int lap)
    {
        float pace = lap switch { 0 => 0.9f, 1 => 0.92f, 2 => 0.92f, 3 => 0.93f, 4 => 0.95f, 5 => 0.94f, 6 => 0.96f, 7 => 0.97f, _ => 0.97f };
        var plan = new LapPlan
        {
            Grip = Enumerable.Repeat(pace, corners).ToArray(),
            BrakeDecel = Enumerable.Repeat(12f + lap * 0.3f, corners).ToArray(),
        };
        switch (lap)
        {
            case 2: plan.LockupCorner = 0; break;
            case 3: plan.CoastCorner = 3; plan.OffCorner = 1; break;
            case 5: plan.SpinCorner = 3; break;
            case 6: plan.LockupCorner = 0; break;
            case 8: plan.CoastCorner = 5; break;
        }
        return plan;
    }

    public static void Practice(Track track, string outDir, string name, string lang, string? tape)
    {
        var run = new Run(name, lang, "Automobilista 2", outDir);
        int corners = track.Corners().Count;
        var drive = new Drive(run, track, SessionState.Practice, -150, lap => PracticePlan(corners, lap));
        // nine laps after the out-lap, bounded
        for (int i = 0; i < 16 * 60 * 12 && drive.Laps < 10; i++) drive.Tick();
        // into the pits and stop
        drive.Pit = PitMode.DrivingIntoPits;
        for (int i = 0; i < 16 * 8; i++) drive.Tick();
        drive.Pit = PitMode.InPit;
        drive.PitUntil = double.MaxValue;
        for (int i = 0; i < 16 * 20; i++) drive.Tick();
        run.Save(tape);
    }
}
