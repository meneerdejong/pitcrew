using PitCrewSharp.Core.Championship;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Desktop;

internal static class DesktopChampionshipStartTests
{
    public static void Run(string fixture, Action<string, bool, string?> check)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("These tests require Linux.");
        try
        {
            var root = Path.Combine(fixture, "champ-start");
            using var store = new LocalTelemetryStore();
            if (!store.Initialize(Path.Combine(root, "store"))) throw new InvalidOperationException(store.LastInitError);
            var vehicle = VehicleClasses.All.First(c => LiveryDatabase.GetLiveries(c.FileName).Count >= 4);
            var track = TrackDatabase.All.First();
            DesktopChampionshipController New(string name)
            {
                var c = new DesktopChampionshipController(store, Path.Combine(root, name));
                c.Generate(vehicle.FileName, 4, 3, [new SeasonRound { RoundNumber = 1, TrackKey = track.Key }], "en", "Driver");
                c.Start(); c.StartSession(42, "AMS2"); return c;
            }
            TelemetryData Frame(DesktopChampionshipController c, RaceState state, bool unknown = false)
            {
                var participants = c.Snapshot.Season!.Drivers.Select((d, i) => new ParticipantData
                    { Name = d.Name, IsActive = true, RacePosition = i + 2, RaceState = state })
                    .Prepend(new ParticipantData { Name = "Driver", IsActive = true, RacePosition = 1, RaceState = state }).ToList();
                if (unknown) participants.Add(new ParticipantData { Name = "Unknown", IsActive = true,
                    RacePosition = participants.Count + 1, RaceState = state });
                return new TelemetryData { GameState = GameState.IngamePlaying, SessionState = SessionState.Race,
                    RaceState = state, TrackName = track.Key, CarClass = vehicle.FileName, PlayerName = "Driver", Position = 1,
                    NumParticipants = participants.Count, Participants = participants.ToArray() };
            }
            var path = Path.Combine(root, "normal");
            var original = New("normal");
            original.Frame(Frame(original, RaceState.NotStarted), "AMS2");
            original.Frame(Frame(original, RaceState.Racing), "AMS2");
            check("Start samples are durably saved before finishing", File.Exists(Path.Combine(path, "championship-start-observation.json")), null);
            original.Frame(Frame(original, RaceState.Finished), "AMS2");
            var saved = new DesktopChampionshipController(store, path).Snapshot.Season!;
            var round = saved.PendingRounds.Single();
            check("A completed round retains both raw start samples and exact before/after snapshots",
                !string.IsNullOrEmpty(round.EventId) && round.StartObservation is { Source: "ams2_shared_memory", BeforeFrameComplete: true,
                    RacingFrameComplete: true, SameMappedField: true, MatchesChampionshipField: true }
                && round.StartObservation.Before.Count == 5 && round.StartObservation.Racing.Count == 5
                && round.BeforeResult?.Player.Races == 0 && round.AfterResult?.Player.Races == 1
                && round.BeforeResult.Player.ChampionshipPoints == 0 && round.AfterResult.Player.ChampionshipPoints == 25, null);
            var eventId = round.EventId;
            original.Generate(vehicle.FileName, 4, 3, [new SeasonRound { RoundNumber = 1, TrackKey = track.Key }], "en", "Driver");
            var retained = new DesktopChampionshipController(store, path).Snapshot.Season!.PendingRounds.Single();
            check("A replacement season preserves the original immutable round and event identity",
                retained.EventId == eventId && retained.AfterResult?.Player.ChampionshipPoints == 25
                && retained.StartObservation?.SeasonId == retained.SeasonId, null);

            var preRestart = New("resume");
            preRestart.Frame(Frame(preRestart, RaceState.NotStarted), "AMS2");
            preRestart.Frame(Frame(preRestart, RaceState.Racing), "AMS2");
            var resumePath = Path.Combine(root, "resume");
            var resumed = new DesktopChampionshipController(store, resumePath);
            resumed.StartSession(42, "AMS2"); resumed.Frame(Frame(resumed, RaceState.Finished), "AMS2");
            check("After process restart even the same session ID cannot reattach unverified start evidence",
                File.Exists(Path.Combine(resumePath, "championship-start-observation.json"))
                && resumed.Snapshot.Season!.PendingRounds.Single().StartObservation == null, null);

            var late = New("late");
            late.Frame(Frame(late, RaceState.Racing), "AMS2"); late.Frame(Frame(late, RaceState.Finished), "AMS2");
            check("Joining after the observed start does not manufacture start evidence",
                late.Snapshot.Season!.PendingRounds.Single().StartObservation == null, null);

            var otherGame = New("other-game");
            otherGame.StartSession(99, "AC");
            otherGame.Frame(Frame(otherGame, RaceState.NotStarted), "AC");
            otherGame.Frame(Frame(otherGame, RaceState.Racing), "AC");
            otherGame.Frame(Frame(otherGame, RaceState.NotStarted), "AMS2");
            otherGame.Frame(Frame(otherGame, RaceState.Racing), "AMS2");
            check("Other games and frames inconsistent with the active game never produce AMS2 evidence",
                !File.Exists(Path.Combine(root, "other-game", "championship-start-observation.json")), null);

            var missing = New("unknown");
            missing.Frame(Frame(missing, RaceState.NotStarted, true), "AMS2");
            missing.Frame(Frame(missing, RaceState.Racing, true), "AMS2");
            missing.Frame(Frame(missing, RaceState.Finished, true), "AMS2");
            var unknown = missing.Snapshot.Season!.PendingRounds.Single();
            check("Unknown starters are retained and never described as a matched field",
                unknown.StartObservation is { BeforeFrameComplete: true, RacingFrameComplete: true, SameMappedField: false,
                    MatchesChampionshipField: false } && unknown.StartObservation.Racing.Single(p => p.Name == "Unknown").DriverRef == null
                && !unknown.ClassificationComplete, null);

            var mismatch = New("changed-session");
            mismatch.Frame(Frame(mismatch, RaceState.NotStarted), "AMS2"); mismatch.Frame(Frame(mismatch, RaceState.Racing), "AMS2");
            var another = new DesktopChampionshipController(store, Path.Combine(root, "changed-session"));
            another.StartSession(43, "AMS2"); another.Frame(Frame(another, RaceState.Finished), "AMS2");
            check("A different recording session never inherits an older start observation",
                another.Snapshot.Season!.PendingRounds.Single().StartObservation == null, null);

            var fault = New("fault");
            var tmp = Path.Combine(root, "fault", "championship-start-observation.json.tmp");
            Directory.CreateDirectory(tmp);
            fault.Frame(Frame(fault, RaceState.NotStarted), "AMS2"); fault.Frame(Frame(fault, RaceState.Racing), "AMS2");
            Directory.Delete(tmp);
            fault.Frame(Frame(fault, RaceState.Finished), "AMS2");
            check("A failed observation write keeps the local result without inventing evidence",
                fault.Snapshot.Season!.PendingRounds.Single().StartObservation == null, null);

            var restart = New("race-restart");
            restart.Frame(Frame(restart, RaceState.NotStarted), "AMS2"); restart.Frame(Frame(restart, RaceState.Racing), "AMS2");
            var oldPath = Path.Combine(root, "race-restart", "championship-start-observation.json");
            restart.Frame(Frame(restart, RaceState.NotStarted), "AMS2");
            Directory.CreateDirectory(oldPath + ".tmp");
            restart.Frame(Frame(restart, RaceState.Racing), "AMS2");
            Directory.Delete(oldPath + ".tmp");
            restart.Frame(Frame(restart, RaceState.Finished), "AMS2");
            var restored = new DesktopChampionshipController(store, Path.Combine(root, "race-restart"));
            check("A failed replacement after a race restart cannot revive the earlier observation",
                !File.Exists(oldPath) && restored.Snapshot.Season!.PendingRounds.Single().StartObservation == null, null);

            var denied = New("denied-delete");
            denied.Frame(Frame(denied, RaceState.NotStarted), "AMS2"); denied.Frame(Frame(denied, RaceState.Racing), "AMS2");
            var deniedFolder = Path.Combine(root, "denied-delete");
            var deniedFile = Path.Combine(deniedFolder, "championship-start-observation.json");
            var mode = File.GetUnixFileMode(deniedFolder);
            bool deletionFailed;
            try
            {
                File.SetUnixFileMode(deniedFolder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
                denied.Frame(Frame(denied, RaceState.NotStarted), "AMS2");
                deletionFailed = File.Exists(deniedFile);
            }
            finally { File.SetUnixFileMode(deniedFolder, mode); }
            Directory.CreateDirectory(deniedFile + ".tmp");
            denied.Frame(Frame(denied, RaceState.Racing), "AMS2");
            Directory.Delete(deniedFile + ".tmp");
            var afterCrash = new DesktopChampionshipController(store, deniedFolder);
            afterCrash.StartSession(42, "AMS2"); afterCrash.Frame(Frame(afterCrash, RaceState.Finished), "AMS2");
            check("Failed deletion and replacement cannot revive old evidence after a same-ID restart",
                deletionFailed && File.Exists(deniedFile) && afterCrash.Snapshot.Season!.PendingRounds.Single().StartObservation == null, null);

            var changed = New("field-changed");
            changed.Frame(Frame(changed, RaceState.NotStarted), "AMS2");
            changed.Frame(Frame(changed, RaceState.Racing, true), "AMS2");
            changed.Frame(Frame(changed, RaceState.Finished, true), "AMS2");
            check("A changed field across the transition remains visible and is not marked as matching",
                changed.Snapshot.Season!.PendingRounds.Single().StartObservation is { SameMappedField: false,
                    MatchesChampionshipField: false, BeforeReportedCount: 5, RacingReportedCount: 6 }, null);
        }
        catch (Exception ex) { check("Championship start observations", false, ex.ToString()); }
    }
}
