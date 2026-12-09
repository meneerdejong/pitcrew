using PitCrewSharp.Core.Championship;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Desktop;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private void SmokeChampionshipOutbox(Action<string, bool> check)
    {
        var root = Path.Combine(_host.DataRoot, "championship-outbox-fixtures"); Directory.CreateDirectory(root);
        using var store = new LocalTelemetryStore(); store.Initialize(root);
        var vehicle = VehicleClasses.All.First(c => LiveryDatabase.GetLiveries(c.FileName).Count >= 4);
        var other = VehicleClasses.All.First(c => c.FileName != vehicle.FileName);
        var track = TrackDatabase.All.First();
        DesktopChampionshipController New(string name)
        {
            var host = new DesktopChampionshipController(store, Path.Combine(root, name));
            host.Generate(vehicle.FileName, 4, 3, [new SeasonRound { RoundNumber = 1, TrackKey = track.Key }], "en", "Driver");
            host.Start(); return host;
        }
        TelemetryData Finish(DesktopChampionshipController host) => new()
        {
            GameState = GameState.IngamePlaying, SessionState = SessionState.Race, RaceState = RaceState.Finished,
            TrackName = track.Key, CarClass = vehicle.FileName, PlayerName = "Driver", Position = 2,
            Participants = host.Snapshot.Season!.Drivers.Select((d, i) => new ParticipantData { Name = d.Name, IsActive = true,
                RacePosition = i == 0 ? 1 : i + 2, RaceState = RaceState.Finished })
                .Append(new ParticipantData { Name = "Driver", IsActive = true, RacePosition = 2, RaceState = RaceState.Finished }).ToArray()
        };
        var host = New("failure"); var frame = Finish(host); host.StartSession(42, "AMS2");
        var previousStatus = host.Status;
        var folder = Path.Combine(root, "failure"); var temp = Path.Combine(folder, "championship.json.tmp");
        Directory.CreateDirectory(temp); bool failed = false;
        try { host.Frame(frame, "AMS2"); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { failed = true; }
        Directory.Delete(temp);
        var unchanged = host.Snapshot.Season!; var disk = new DesktopChampionshipController(store, folder).Snapshot.Season!;
        check("champ_outbox_failed_write_rolls_back_round", failed && unchanged.CurrentRound == 1 && disk.CurrentRound == 1
            && unchanged.PendingRounds.Count == 0 && disk.PendingRounds.Count == 0 && unchanged.Player.Races == 0 && host.Status == previousStatus);
        host.Frame(frame, "AMS2"); host.Frame(frame, "AMS2");
        var saved = new DesktopChampionshipController(store, folder).Snapshot.Season!;
        var entry = saved.PendingRounds.Single();
        check("champ_outbox_commits_round_once_with_player_and_points", saved.CurrentRound == 2 && entry.SeasonId == saved.SeasonId
            && entry.RoundNumber == 1 && entry.LocalSessionId == 42 && entry.Game == "AMS2" && entry.ClassificationComplete
            && entry.CapturedOrder.Count == 5 && entry.Results.Count == 5 && entry.Results.Single(r => r.DriverRef == "player").PointsAwarded == 18
            && entry.Feed.Count == 5);
        host.Generate(vehicle.FileName, 4, 3, [new SeasonRound { RoundNumber = 1, TrackKey = track.Key }], "en", "Driver");
        check("champ_outbox_survives_new_season", host.Snapshot.Season!.SeasonId != entry.SeasonId
            && new DesktopChampionshipController(store, folder).Snapshot.Season!.PendingRounds.Single().SeasonId == entry.SeasonId);
        // The shared serializer also preserves this field in a normal load/save round trip.
        var state = SeasonStore.Load(Path.Combine(folder, "championship.json"));
        var copy = Path.Combine(root, "windows-compatible-season.json"); SeasonStore.Save(copy, state);
        check("champ_outbox_shared_season_store_roundtrip", SeasonStore.Load(copy).PendingRounds.Single().Results.Count == 5);

        var pending = New("pending"); var ambiguous = Finish(pending); ambiguous.CarClass = other.FileName;
        ambiguous.Participants = ambiguous.Participants.Append(new ParticipantData { Name = "Unknown participant", IsActive = true,
            RacePosition = 6, RaceState = RaceState.Finished }).ToArray();
        pending.StartSession(77, "AMS2"); pending.Frame(ambiguous, "AMS2");
        check("champ_outbox_waits_for_mismatch_confirmation", pending.HasPendingResult && pending.Snapshot.Season!.PendingRounds.Count == 0);
        pending = new DesktopChampionshipController(store, Path.Combine(root, "pending")); pending.ConfirmPendingResult(true);
        var confirmed = new DesktopChampionshipController(store, Path.Combine(root, "pending")).Snapshot.Season!.PendingRounds.Single();
        check("champ_outbox_confirmed_mismatch_keeps_unknown_and_original_session", !confirmed.ClassificationComplete
            && confirmed.LocalSessionId == 77 && confirmed.Game == "AMS2"
            && confirmed.CapturedOrder.Single(p => p.Name == "Unknown participant").DriverRef == null);
    }
}
