using PitCrewSharp.Core.Championship;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Desktop;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private void SmokeChampionshipFaults(Action<string, bool> check)
    {
        var root = Path.Combine(_host.DataRoot, "championship-fault-fixtures"); Directory.CreateDirectory(root);
        using var store = new LocalTelemetryStore(); store.Initialize(root);
        var vehicle = VehicleClasses.All.First(c => LiveryDatabase.GetLiveries(c.FileName).Count >= 4);
        var other = VehicleClasses.All.First(c => c.FileName != vehicle.FileName);
        var tracks = TrackDatabase.All.Take(2).ToArray();
        DesktopChampionshipController New(string name, bool blank = false)
        {
            var controller = new DesktopChampionshipController(store, Path.Combine(root, name));
            controller.Generate(vehicle.FileName, 4, 3,
                [new SeasonRound { RoundNumber = 1, TrackKey = blank ? "" : tracks[0].Key }, new SeasonRound { RoundNumber = 2, TrackKey = tracks[1].Key }], "en", "Native driver");
            controller.Start(); return controller;
        }
        TelemetryData Result(DesktopChampionshipController controller, string carClass, string track) => new()
        {
            GameState = GameState.IngamePlaying, SessionState = SessionState.Race, RaceState = RaceState.Finished,
            CarClass = carClass, TrackName = track, PlayerName = "Native driver", Position = 2,
            Participants = controller.Snapshot.Season!.Drivers.Select((d, i) => new ParticipantData { Name = d.Name, IsActive = true, RacePosition = i == 0 ? 1 : i + 2, RaceState = RaceState.Finished })
                .Append(new ParticipantData { Name = "Native driver", IsActive = true, RacePosition = 2, RaceState = RaceState.Finished }).ToArray()
        };
        var failure = New("partial-save"); var frame = Result(failure, other.FileName, tracks[0].Key);
        failure.StartSession(1, "AMS2"); failure.Frame(frame, "AMS2");
        var active = Path.Combine(root, "partial-save", "desktop-championship-active.json");
        File.Delete(active); Directory.CreateDirectory(active); bool injected = false;
        try { failure.ConfirmPendingResult(true); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { injected = true; }
        Directory.Delete(active); File.WriteAllText(active, "true");
        var reloaded = new DesktopChampionshipController(store, Path.Combine(root, "partial-save"));
        var before = reloaded.Snapshot.Season!; reloaded.ConfirmPendingResult(true); var after = reloaded.Snapshot.Season!;
        check("pending_partial_save_cannot_double_count", injected && !reloaded.HasPendingResult && before.CurrentRound == 2
            && after.CurrentRound == 2 && after.Player.ChampionshipPoints == 18 && !after.Calendar[1].Completed);

        var cancelled = New("cancel-plan", blank: true); var mismatch = Result(cancelled, other.FileName, tracks[0].Key);
        cancelled.StartSession(2, "AMS2"); cancelled.Frame(mismatch, "AMS2");
        var pendingPlan = cancelled.Snapshot.Season!;
        cancelled.ConfirmPendingResult(false); var cancelledPlan = cancelled.Snapshot.Season!;
        check("pending_cancel_never_changes_calendar", pendingPlan.CurrentRound == 1 && pendingPlan.Calendar[0].TrackKey == ""
            && cancelledPlan.CurrentRound == 1 && cancelledPlan.Calendar[0].TrackKey == "" && cancelledPlan.Player.Races == 0);

        var unmatched = New("no-match"); var noMatch = Result(unmatched, vehicle.FileName, tracks[0].Key);
        noMatch.Participants = [new ParticipantData { Name = "Unknown stock AI", IsActive = true, RacePosition = 1, RaceState = RaceState.Finished }];
        int notices = 0; unmatched.Changed += () => notices++;
        unmatched.StartSession(3, "AMS2"); unmatched.Frame(noMatch, "AMS2");
        var diagnostic = Path.Combine(root, "no-match", "champ_nomatch.txt"); File.AppendAllText(diagnostic, "\nfixture-marker");
        for (var i = 0; i < 15; i++) unmatched.Frame(noMatch, "AMS2");
        check("no_match_diagnostic_once_and_visible", notices == 1 && File.ReadAllText(diagnostic).Contains("fixture-marker") && unmatched.Status.Length > 0);
        File.Delete(diagnostic); Directory.CreateDirectory(diagnostic); unmatched.StartSession(4, "AMS2");
        unmatched.Frame(noMatch, "AMS2"); unmatched.Frame(noMatch, "AMS2");
        check("no_match_io_failure_is_contained", notices == 2 && unmatched.Snapshot.Season!.Player.Races == 0);

        var waiting = New("pending-notice"); waiting.StartSession(5, "AMS2"); waiting.Frame(Result(waiting, other.FileName, tracks[0].Key), "AMS2");
        int reminders = 0; waiting.Changed += () => reminders++;
        waiting.StartSession(6, "AMS2");
        check("pending_new_session_emits_notice", reminders == 1 && waiting.HasPendingResult && waiting.Status.Contains(tracks[0].Key));
        var restored = new DesktopChampionshipController(store, Path.Combine(root, "pending-notice"));
        check("pending_restore_uses_complete_plan_warning", restored.Status == waiting.Status && restored.Status.Contains(other.FileName));
        SmokeChampionshipOutbox(check);
    }
}
