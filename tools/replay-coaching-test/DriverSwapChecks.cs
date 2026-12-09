using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services;

/// <summary>A driver's name may change during an endurance stint while the native vehicle/entry stays the same.</summary>
public static class DriverSwapChecks
{
    public static int Run()
    {
        int passed = 0;
        void Check(bool ok, string label)
        {
            if (!ok) throw new InvalidOperationException(label);
            Console.WriteLine("PASS " + label); passed++;
        }
        var f = new Fixture();
        for (int s = 0; s <= 220; s++) f.Feed(s);
        var before = f.Tracker.Get("Alice")!;
        f.Feed(221, pit: true);
        f.Feed(222, firstName: "Beth", pit: true);
        f.Feed(223, firstName: "Beth", pit: true);
        for (int s = 224; s <= 235; s++) f.Feed(s, firstName: "Beth");
        var after = f.Tracker.Get("Beth")!;
        Check(f.Retired == 0 && f.Overtakes.Count == 0 && f.Tracker.Field.Count == 2,
            "an endurance driver swap retains one vehicle without a false retirement or overtake");
        Check(after.VehicleId == "ACC:1" && after.BestLap == before.BestLap && after.Pace == before.Pace
            && after.LapsLed == before.LapsLed && after.PitStops == 1,
            "a new driver retains the car's lap pace, laps led, best lap and observed pit-stop count");
        Check(f.Tracker.SameVehicle("Alice", "Beth") && f.Tracker.Get("Alice")?.Name == "Beth",
            "old driver names resolve to the same current entry for pending commentary");
        Check(!f.Tracker.SameVehicle("Beth", "Bob"), "two different native entries are never the same vehicle");

        // A real pass that was being confirmed remains the same car action when its driver name changes.
        var pass = new Fixture();
        for (int s = 0; s <= 20; s++) pass.Feed(s);
        pass.Feed(21, swapped: true);
        pass.Feed(22, secondName: "Carol", swapped: true);
        pass.Feed(23, secondName: "Carol", swapped: true);
        pass.Feed(24, secondName: "Carol", swapped: true);
        Check(pass.Overtakes is [{ OvertakerName: "Carol", PassedName: "Alice" }],
            "pending genuine overtakes follow the stable entry and use its current driver name");
        Check(pass.Retired == 0 && pass.Tracker.SameVehicle("Bob", "Carol"),
            "updating pending pass references does not retire the relieved driver");

        var duel = new Fixture();
        for (int s = 0; s <= 20; s++) duel.Feed(s);
        for (int s = 21; s <= 131; s++) duel.Feed(s, firstName: "Beth");
        Check(duel.Battles.Any(b => b.Driver1Name == "Beth" && b.Driver2Name == "Bob")
            && duel.Retired == 0, "ongoing battle references survive a name change on the same entry");

        // Reuse of a former driver's name by another entry must not make that car inherit the previous car's state.
        var reuse = new Fixture(); reuse.Feed(0); reuse.Feed(1, firstName: "Beth");
        reuse.Feed(2, firstName: "Beth", secondName: "Alice");
        Check(!reuse.Tracker.SameVehicle("Alice", "Beth") && reuse.Tracker.Get("Alice")?.VehicleId == "ACC:2",
            "a currently reused driver name takes precedence over an old entry alias");
        reuse.Feed(3, firstName: "Alice", secondName: "Alice");
        Check(reuse.Tracker.Field.Count == 2 && reuse.Tracker.Field.Select(d => d.VehicleId).Distinct().Count() == 2
            && reuse.Tracker.Field.Select(d => d.Name).Distinct().Count() == 2,
            "duplicate display names with distinct native IDs stay separate entries");

        var longRun = new Fixture(); longRun.Feed(0);
        for (int i = 1; i <= 600; i++) longRun.Feed(i, firstName: "Relief " + i);
        Check(longRun.Tracker.Field.Count == 2 && longRun.Retired == 0 && longRun.Tracker.Get("Alice") == null
            && longRun.Tracker.SameVehicle("Relief 599", "Relief 600"),
            "many driver changes keep alias memory bounded while preserving recent continuity");
        longRun.Tracker.Reset();
        Check(!longRun.Tracker.SameVehicle("Relief 599", "Relief 600"), "a new replay segment discards old vehicle aliases");
        return passed;
    }

    private sealed class Fixture
    {
        private double _seconds;
        private readonly DateTime _epoch = new(2000, 1, 1);
        public readonly ParticipantTracker Tracker;
        public int Retired;
        public readonly List<ParticipantTracker.OvertakeEvent> Overtakes = new();
        public readonly List<ParticipantTracker.BattleEvent> Battles = new();
        public Fixture()
        {
            Tracker = new ParticipantTracker { Clock = () => _epoch.AddSeconds(_seconds) };
            Tracker.StartSession(5000, true);
            Tracker.OnDriverRetired += (_, _) => Retired++;
            Tracker.OnOvertake += (_, e) => Overtakes.Add(e);
            Tracker.OnBattle += (_, e) => Battles.Add(e);
        }
        public void Feed(double seconds, string firstName = "Alice", string secondName = "Bob", bool pit = false, bool swapped = false)
        {
            _seconds = seconds;
            ParticipantData Car(int index, string name)
            {
                double distance = 5000 + seconds * 50 - index * 25;
                return new ParticipantData
                {
                    VehicleId = "ACC:" + (index + 1), Name = name, IsActive = true, CarClass = "GT3",
                    RacePosition = swapped ? 2 - index : index + 1,
                    CurrentLapDistance = (float)(distance % 5000), LapsCompleted = (int)(distance / 5000),
                    Speed = 50, RaceState = RaceState.Racing, PitMode = index == 0 && pit ? PitMode.InPit : PitMode.None,
                    LastLapTime = 100, FastestLapTime = 99,
                };
            }
            Tracker.Update(new TelemetryData
            {
                GameState = GameState.IngameReplay, SessionState = SessionState.Race, RaceState = RaceState.Racing,
                TrackLength = 5000, Participants = [Car(0, firstName), Car(1, secondName)],
            });
        }
    }
}
