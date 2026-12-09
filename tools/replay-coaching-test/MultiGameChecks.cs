using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.Recording;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Replay;

static class MultiGameChecks
{
    public static int Run()
    {
        int passed = 0;
        void Check(bool ok, string name)
        { if (!ok) throw new InvalidOperationException(name); Console.WriteLine("PASS " + name); passed++; }
        var responses = new ResponseManager(); responses.SetLanguage("en");
        var epoch = new DateTime(2026, 10, 25, 12, 0, 0, DateTimeKind.Utc);
        string[] games = ["Assetto Corsa", "Assetto Corsa Competizione", "Assetto Corsa EVO", "Assetto Corsa Rally",
            "Richard Burns Rally", "Le Mans Ultimate", "RaceRoom Racing Experience", "BeamNG.drive"];
        foreach (string game in games)
        {
            DateTime now = epoch;
            var air = new Air();
            int stops = 0;
            var session = new ReplayCoachSession(responses, air, () => stops++) { WallClock = () => now };
            Check(session.Process(Frame(0), game), game + ": generic route accepts explicit replay evidence in synthetic frames");
            for (int i = 1; i <= 2000; i++)
            { now = now.AddMilliseconds(50); session.Process(Frame(i * .05), game); }
            Check(session.Playing && !session.Tracker.HasField && air.Lines.Any(l => l.Trigger == "replay_speed"),
                game + ": a single-car feed works without track length or a manufactured field");
            var oldTracker = session.Tracker;
            int oldStops = stops;
            var paused = Frame(100); paused.Replay = paused.Replay! with { PlaybackSpeed = 0 };
            session.Process(paused, game);
            Check(!session.Playing && stops > oldStops, game + ": native pause stops current speech");
            now = now.AddMilliseconds(50); session.Process(Frame(100.05), game);
            now = now.AddMilliseconds(50); session.Process(Frame(100.10), game);
            oldTracker = session.Tracker;
            now = now.AddMilliseconds(50); session.Process(Frame(20), game);
            Check(!ReferenceEquals(oldTracker, session.Tracker) && !session.Playing,
                game + ": replay clock rewind discards the old segment");
            now = now.AddMilliseconds(50); session.Process(Frame(20.05), game);
            oldTracker = session.Tracker; oldStops = stops;
            var another = Frame(20.1); another.Replay = another.Replay! with { FocusId = "another car" };
            now = now.AddMilliseconds(50); session.Process(another, game);
            Check(ReferenceEquals(oldTracker, session.Tracker) && stops > oldStops,
                game + ": camera switch stops old car speech while preserving the field observer");
            now = now.AddSeconds(1); session.CheckFeed();
            Check(!session.Playing, game + ": a missing feed stops speech even without a final pause packet");
        }

        DateTime wall = epoch;
        var noPhysicsAir = new Air();
        var noPhysics = new ReplayCoachSession(responses, noPhysicsAir, () => { }) { WallClock = () => wall };
        for (int i = 0; i < 3000; i++)
        {
            var f = Frame(i * .05); f.Brake = .9f;
            f.Replay = f.Replay! with { VehicleTelemetryAvailable = false, InputsAvailable = false };
            wall = wall.AddMilliseconds(50); noPhysics.Process(f, "Assetto Corsa EVO");
        }
        Check(noPhysicsAir.Lines.Count == 0, "unknown focus physics never becomes a speed, braking, driver or position claim");

        var manualAir = new Air();
        var manual = new ReplayCoachSession(responses, manualAir, () => { }) { WallClock = () => wall };
        var unknown = Frame(0); unknown.GameState = GameState.IngamePlaying; unknown.Replay = unknown.Replay! with { Active = null };
        Check(!manual.Process(unknown, "Richard Burns Rally"), "a feed without replay evidence stays live until the viewer explicitly chooses replay");
        manual.ManualViewing = true;
        Check(manual.Process(unknown, "Richard Burns Rally"), "explicit viewing supports a replay source with no native mode flag");
        var menu = Frame(.05); menu.GameState = GameState.FrontEnd;
        Check(manual.Process(menu, "Richard Burns Rally") && !manual.Playing, "manual viewing remains read-only and silent in menus");
        var explicitlyLive = Frame(.1); explicitlyLive.GameState = GameState.IngamePlaying;
        explicitlyLive.Replay = explicitlyLive.Replay! with { Active = false };
        Check(manual.Process(explicitlyLive, "Richard Burns Rally") && !manual.Playing,
            "the manual safety override never promotes explicitly live physics or timing into replay evidence");

        foreach (string game in new[] { "Le Mans Ultimate", "RaceRoom Racing Experience", "Assetto Corsa Competizione" })
        {
            wall = epoch;
            var fieldSession = new ReplayCoachSession(responses, new Air(), () => { }) { WallClock = () => wall };
            int overtakes = 0;
            fieldSession.Process(Field(20, false), game);
            fieldSession.Tracker.OnOvertake += (_, _) => overtakes++;
            for (int i = 1; i <= 180; i++)
            { wall = wall.AddMilliseconds(50); fieldSession.Process(Field(20 + i * .05, i >= 40), game); }
            Check(overtakes == 1 && fieldSession.Tracker.Field.All(d => !d.IsPlayer), game + ": real field evidence enables confirmed independent overtakes");
        }

        // Fred opens a replay he joins mid-race, once: the circuit and how the race stands, never "live" (27 Oct 2026: a
        // RaceRoom replay without a word about the race, the track or the drivers); not again after a rewind, again for the
        // next replay
        {
            wall = epoch;
            var introAir = new Air();
            var watch = new ReplayCoachSession(responses, introAir, () => { }) { WallClock = () => wall };
            TelemetryData Race(double time)
            {
                var t = Field(time, false);
                t.TrackName = "Autodromo di Monza";
                t.LapsInEvent = 12;
                t.Participants = new[] { "Alice Archer", "Bob Baker", "Cleo Carter", "Dirk Dekker" }.Select((name, i) =>
                    new ParticipantData { Name = name, RacePosition = i + 1, IsActive = true, CarClass = "GT3", Speed = 40,
                        CurrentLapDistance = (float)(time * 40 - i * 20), LapsCompleted = 4, RaceState = RaceState.Racing }).ToArray();
                return t;
            }
            void Watch(double from) { for (int i = 0; i <= 60; i++) { wall = wall.AddMilliseconds(50); watch.Process(Race(from + i * .05), "RaceRoom Racing Experience"); } }
            Watch(300);
            var intro = introAir.Lines.Where(l => l.Trigger == "replay_intro").ToList();
            Check(intro.Count == 1 && intro[0].Text.Contains("Monza") && intro[0].Text.Contains("Archer") && intro[0].Text.Contains("5 of 12")
                  && !intro[0].Text.Contains(" live"), "a replay joined mid-race opens with the circuit, the leaders and the lap, not 'live': "
                  + string.Join(" | ", intro.Select(l => l.Text)));
            Watch(100);   // rewound
            Check(introAir.Lines.Count(l => l.Trigger == "replay_intro") == 1, "a rewind in the same replay does not open it again");
            watch.Stop();
            Watch(300);
            Check(introAir.Lines.Count(l => l.Trigger == "replay_intro") == 2, "the next replay opens again");
        }

        // A motion-only adapter does not invent a replay cursor, but must still detect missing/frozen pictures.
        wall = epoch;
        int motionStops = 0;
        var motion = new ReplayCoachSession(responses, new Air(), () => motionStops++) { WallClock = () => wall };
        for (int i = 0; i < 20; i++)
        {
            var f = Frame(0); f.Replay = f.Replay! with { PositionSeconds = null, FocusWorldPosition = [i * 2, 0, 0] };
            wall = wall.AddMilliseconds(50); motion.Process(f, "Assetto Corsa");
        }
        Check(motion.Playing, "native picture movement can gate no-field commentary without a native replay cursor");
        int before = motionStops;
        for (int i = 0; i < 12; i++)
        {
            var f = Frame(0); f.Replay = f.Replay! with { PositionSeconds = null, FocusWorldPosition = null };
            wall = wall.AddMilliseconds(50); motion.Process(f, "Assetto Corsa");
        }
        Check(!motion.Playing && motionStops > before, "missing picture evidence pauses motion-only playback instead of leaving stale speech alive");

        var legacy = new ReplayCoachSession(responses, new Air(), () => motionStops++) { WallClock = () => wall, ManualViewing = true };
        for (int i = 0; i < 20; i++)
        {
            var f = Frame(0); f.Replay = null; f.GameState = GameState.IngamePlaying;
            f.OtherCars = [new CarPosition("moving", i * 2, 0, 0), new CarPosition("parked1", 0, 0, 0), new CarPosition("parked2", 3, 0, 0)];
            wall = wall.AddMilliseconds(50); legacy.Process(f, "Assetto Corsa");
        }
        Check(legacy.Playing, "manual legacy viewing can follow picture movement without metadata or a named field, even with parked cars");
        int emptyStops = 0;
        var empty = new ReplayCoachSession(responses, new Air(), () => emptyStops++) { WallClock = () => wall, ManualViewing = true };
        for (int i = 0; i < 40; i++)
        {
            var f = Frame(0); f.Replay = null; f.GameState = GameState.IngamePlaying;
            wall = wall.AddMilliseconds(50); empty.Process(f, "Richard Burns Rally");
        }
        Check(!empty.Playing && emptyStops <= 4, "a manual feed with no picture evidence pauses once rather than recreating observers every tick");

        wall = epoch;
        var historyAir = new Air();
        var history = new ReplayCoachSession(responses, historyAir, () => { }) { WallClock = () => wall };
        TelemetryData Historical(double time, bool paused = false)
        {
            var f = Frame(time); f.TrackName = "Spa-Francorchamps";
            f.Replay = f.Replay! with { VehicleTelemetryAvailable = false, InputsAvailable = false, PlaybackSpeed = paused ? 0 : 1 };
            return f;
        }
        for (int i = 0; i <= 2400; i++) { wall = wall.AddMilliseconds(50); history.Process(Historical(i * .05), "Assetto Corsa EVO"); }
        history.Process(Historical(120, true), "Assetto Corsa EVO");
        for (int i = 1; i <= 2400; i++) { wall = wall.AddMilliseconds(50); history.Process(Historical(120 + i * .05), "Assetto Corsa EVO"); }
        var background = historyAir.Lines.Where(l => l.Trigger == "history_fact").ToList();
        Check(background.Count >= 2 && background[0].Text != background[1].Text,
            "pause and resume preserve already told circuit history instead of repeating the first anecdote");

        using var tts = new TtsService();
        var engine = new CoachingEngine(responses, tts);
        var hooks = new Hooks();
        var recorder = new SessionRecorder(null!, () => "Richard Burns Rally", hooks);
        var host = new SessionHost(hooks, recorder, engine, new ParticipantTracker(), null!, null!, null!, null!, null!, new());
        engine.SetReplayViewing(true);
        host.Tick(unknown);
        Check(engine.ReplayWatching && !recorder.LiveFilter.Recordable && recorder.LiveFilter.NotPlayer && recorder.RecordCount == 0 && hooks.LiveCalls == 0,
            "manual replay bypasses every live writer and also classifies the frame as non-recordable");
        var filter = new LiveFrameFilter();
        var metadataReplay = Frame(3); metadataReplay.GameState = GameState.IngamePlaying;
        filter.Classify(metadataReplay, wall);
        Check(!filter.Recordable && filter.NotPlayer, "native replay metadata excludes recording even if the general game state says playing");

        var review = new ReplayDrivingReview();
        TelemetryData Wheels(bool brake) => new() { Speed = 40, Throttle = brake ? 0 : .5f, Brake = brake ? .8f : 0,
            BrakeBias = .4f, TyreRPS = brake ? [1, 1, 20, 20] : [20, 20, 20, 20] };
        for (int i = 0; i < 45; i++) review.Observe(Wheels(false), .05f);
        for (int zone = 0; zone < 3; zone++)
        { review.Observe(Wheels(false), .05f); for (int i = 0; i < 9; i++) review.Observe(Wheels(true), .05f); }
        _ = review.Take();
        Check(review.Take() is { Persona: "Carlo", Trigger: "replay_bias_front" },
            "Carlo accepts the native fractional brake-bias representation after repeated measured locking");
        review.Reset();
        TelemetryData QualifiedWheels(bool brake, bool inputs = true)
        {
            var f = Wheels(brake); f.Replay = new ReplayTelemetry { Active = true, FocusId = "test car",
                VehicleTelemetryAvailable = true, InputsAvailable = inputs, WheelTelemetryAvailable = true };
            return f;
        }
        for (int i = 0; i < 45; i++) review.Observe(QualifiedWheels(false), .05f);
        for (int i = 0; i < 6; i++) review.Observe(QualifiedWheels(true), .05f);
        review.Observe(QualifiedWheels(true, false), .05f);
        for (int i = 0; i < 3; i++) review.Observe(QualifiedWheels(true), .05f);
        Check(review.Take() == null, "an evidence gap breaks a supposed continuous wheel lock and discards its calibration");
        return passed;
    }

    private static TelemetryData Frame(double time) => new()
    {
        GameState = GameState.IngameReplay, SessionState = SessionState.Test, RaceState = RaceState.Racing,
        TrackName = "Synthetic replay", Speed = 40, Throttle = .5f, CarName = "Test car",
        Replay = new ReplayTelemetry { Active = true, PositionSeconds = time, PlaybackSpeed = 1, FocusId = "recorded car",
            VehicleTelemetryAvailable = true, InputsAvailable = true },
    };

    private static TelemetryData Field(double time, bool swapped)
    {
        var t = Frame(time); t.TrackLength = 7000; t.SessionState = SessionState.Race;
        t.Replay = t.Replay! with { FieldAvailable = true, VehicleTelemetryAvailable = false, InputsAvailable = false };
        t.Participants = new[] { ("Alice", swapped ? 2 : 1, 0f), ("Bob", swapped ? 1 : 2, 15f) }.Select(p =>
            new ParticipantData { Name = p.Item1, RacePosition = p.Item2, IsActive = true, CarClass = "GT3", Speed = 40,
                CurrentLapDistance = (float)(time * 40 - p.Item3), LapsCompleted = 0, RaceState = RaceState.Racing }).ToArray();
        return t;
    }
}
