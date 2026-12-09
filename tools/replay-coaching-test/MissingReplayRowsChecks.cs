using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Replay;

/// <summary>A replay's partial timing/proximity source can temporarily omit a car without that car retiring.</summary>
public static class MissingReplayRowsChecks
{
    public static int Run()
    {
        int passed = 0;
        void Check(bool ok, string label)
        {
            if (!ok) throw new InvalidOperationException(label);
            Console.WriteLine("PASS " + label); passed++;
        }
        var live = new Fixture(); live.Tick(0);
        for (int i = 1; i <= 7; i++) live.Tick(i, missing: true);
        Check(live.Retirements.SequenceEqual(["Alice"]), "live scoring keeps its existing disappearance-retirement policy by default");

        var replay = new Fixture(inferMissing: false); replay.Tick(0); replay.Tick(1, missing: true);
        Check(replay.Tracker.Field.All(d => d.Name != "Alice") && replay.Retirements.Count == 0,
            "an omitted replay row becomes inactive immediately without a DNF claim");
        for (int i = 2; i <= 12; i++) replay.Tick(i, missing: true);
        Check(replay.Retirements.Count == 0, "a long omission in a replay still does not prove retirement");
        replay.Tick(13, missing: true, explicitDnf: true);
        Check(replay.Retirements.SequenceEqual(["Bob"]), "an explicit replay DNF remains a real retirement event");

        var empty = new Fixture(inferMissing: false); empty.Tick(0); empty.Tick(1, oneRow: true);
        Check(empty.Tracker.Field.Count == 1 && empty.Retirements.Count == 0,
            "a partial replay with only one remaining row still deactivates omitted entries without retiring them");

        var returned = new Fixture(inferMissing: false);
        for (int i = 0; i <= 10; i++) returned.Tick(i);
        for (int i = 11; i <= 20; i++) returned.Tick(i, missing: true);
        for (int i = 21; i <= 25; i++) returned.Tick(i, swapped: true);
        Check(returned.Tracker.Field.Count == 3 && returned.Overtakes == 0 && returned.Retirements.Count == 0,
            "a returning row establishes current rank without inventing an overtake across the unseen interval");

        var finished = new Fixture(inferMissing: false); finished.Tick(0); finished.Tick(1, missing: true);
        finished.Tick(2, returnedFinished: true);
        Check(finished.Finishes == 0 && finished.Tracker.Get("Alice")?.Finished == true,
            "returning already finished replay rows are baseline results rather than fresh flag crossings");
        var newcomer = new Fixture(inferMissing: false); newcomer.Tick(0);
        var newcomerFrame = Frame(1);
        newcomerFrame.Participants[0].VehicleId = "AC:new";
        newcomerFrame.Participants[0].Name = "New finisher";
        newcomerFrame.Participants[0].RaceState = RaceState.Finished;
        newcomer.TickFrame(1, newcomerFrame);
        Check(newcomer.Finishes == 0 && newcomer.Tracker.Get("New finisher")?.Finished == true,
            "a replay entry first appearing already finished also establishes a result baseline");

        var responses = new ResponseManager(); responses.SetLanguage("en");
        var air = new TestAir();
        double seconds = 0;
        var epoch = new DateTime(2000, 1, 1);
        var session = new ReplayCoachSession(responses, air, () => { }) { WallClock = () => epoch.AddSeconds(seconds) };
        for (int i = 0; i <= 15; i++) { seconds = i; session.Process(Frame(i), "Assetto Corsa"); }
        air.Triggers.Clear();
        for (int i = 16; i <= 30; i++) { seconds = i; session.Process(Frame(i, missing: true), "Assetto Corsa"); }
        Check(air.Triggers.All(t => !t.StartsWith("lead_") && !t.StartsWith("retired") && !t.StartsWith("driver_retired")),
            "an unavailable replay leader row is not described by Fred as a fresh leader or retirement");
        return passed;
    }

    private static TelemetryData Frame(double seconds, bool missing = false, bool swapped = false, bool explicitDnf = false,
        bool oneRow = false, bool returnedFinished = false)
    {
        var names = new[] { "Alice", "Bob", "Carol" };
        return new TelemetryData
        {
            GameState = GameState.IngameReplay, SessionState = SessionState.Race, RaceState = RaceState.Racing,
            TrackName = "Spa", TrackLength = 5000, NumParticipants = 3,
            Replay = new ReplayTelemetry { Active = true, PositionSeconds = seconds + 100, PlaybackSpeed = 1, FieldAvailable = true },
            Participants = Enumerable.Range(0, 3).Where(i => (!missing || i != 0) && (!oneRow || i == 2)).Select(i =>
            {
                double distance = 10000 + seconds * 50 - i * 50;
                return new ParticipantData
                {
                    VehicleId = "AC:" + i, Name = names[i], IsActive = true, CarClass = "GT3",
                    RacePosition = swapped && i < 2 ? 2 - i : i + 1,
                    CurrentLapDistance = (float)(distance % 5000), LapsCompleted = (int)(distance / 5000),
                    Speed = 50, LastLapTime = 100, FastestLapTime = 99,
                    RaceState = explicitDnf && i == 1 ? RaceState.DNF : returnedFinished && i == 0 ? RaceState.Finished : RaceState.Racing,
                };
            }).ToArray(),
        };
    }

    private sealed class Fixture
    {
        private double _seconds;
        private readonly DateTime _epoch = new(2000, 1, 1);
        public readonly ParticipantTracker Tracker;
        public readonly List<string> Retirements = new();
        public int Overtakes, Finishes;
        public Fixture(bool inferMissing = true)
        {
            Tracker = new ParticipantTracker { Clock = () => _epoch.AddSeconds(_seconds), InferRetirementWhenMissing = inferMissing };
            Tracker.StartSession(5000, true);
            Tracker.OnDriverRetired += (_, e) => Retirements.Add(e.DriverName);
            Tracker.OnOvertake += (_, _) => Overtakes++;
            Tracker.OnDriverFinished += (_, _) => Finishes++;
        }
        public void Tick(double seconds, bool missing = false, bool swapped = false, bool explicitDnf = false,
            bool oneRow = false, bool returnedFinished = false)
        { _seconds = seconds; Tracker.Update(Frame(seconds, missing, swapped, explicitDnf, oneRow, returnedFinished)); }
        public void TickFrame(double seconds, TelemetryData frame) { _seconds = seconds; Tracker.Update(frame); }
    }

    private sealed class TestAir : RaceCommentary.IAir
    {
        public readonly List<string> Triggers = new();
        public bool IsClear() => true;
        public bool Say(string text, string persona, string trigger) { Triggers.Add(trigger); return true; }
    }
}
