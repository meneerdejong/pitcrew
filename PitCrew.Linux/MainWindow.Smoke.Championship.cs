using System.Xml.Linq;
using PitCrewSharp.Core.Championship;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Desktop;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private void SmokeChampionship(Action<string, bool> check)
    {
        var root = Path.Combine(_host.DataRoot, "championship-fixtures"); Directory.CreateDirectory(root);
        using var store = new LocalTelemetryStore(); store.Initialize(root);
        var controller = new DesktopChampionshipController(store, root);
        var vehicle = VehicleClasses.All.First(c => LiveryDatabase.GetLiveries(c.FileName).Count >= 4);
        var track = TrackDatabase.All.First();
        controller.Generate(vehicle.FileName, 4, 3, [new SeasonRound { RoundNumber = 1, TrackKey = track.Key, Laps = 5 }], "en", "Native driver");
        controller.Start();
        var xml = controller.ExportXml(Path.Combine(root, "export"));
        var document = XDocument.Load(xml);
        var drivers = document.Root!.Elements("driver").ToArray();
        var liveries = LiveryDatabase.GetLiveries(vehicle.FileName);
        check("championship_real_xml", document.Root.Name == "custom_ai_drivers" && drivers.Length == 4
            && drivers.All(d => liveries.Contains(d.Attribute("livery_name")?.Value ?? "") && d.Element("race_skill") != null));
        var roster = controller.Snapshot.Season!.Drivers;
        var finished = new TelemetryData
        {
            GameState = GameState.IngamePlaying, SessionState = SessionState.Race, RaceState = RaceState.Finished,
            TrackName = track.Key, CarClass = vehicle.FileName, PlayerName = "Native driver", Position = 2,
            Participants = roster.Select((d, i) => new ParticipantData { Name = d.Name, IsActive = true, RacePosition = i == 0 ? 1 : i + 2, RaceState = RaceState.Finished })
                .Append(new ParticipantData { Name = "Native driver", IsActive = true, RacePosition = 2, RaceState = RaceState.Finished }).ToArray()
        };
        controller.StartSession(1, "AMS2"); controller.Frame(finished, "AMS2");
        var once = controller.Snapshot.Season!;
        controller.Frame(finished, "AMS2"); controller.StopSession();
        var twice = controller.Snapshot.Season!;
        check("championship_round_capture", once.Calendar[0].Completed && once.CurrentRound == 2 && once.Player.ChampionshipPoints == 18);
        check("championship_no_double_result", once.Drivers.Sum(d => d.ChampionshipPoints) == twice.Drivers.Sum(d => d.ChampionshipPoints) && once.Player.Races == twice.Player.Races);
        var restored = new DesktopChampionshipController(store, root).Snapshot.Season!;
        check("championship_profile_restore", restored.SeasonId == twice.SeasonId && restored.CurrentRound == twice.CurrentRound && restored.Player.ChampionshipPoints == twice.Player.ChampionshipPoints);
        controller.Generate(vehicle.FileName, 4, 3, twice.Calendar, "en", "Native driver"); controller.Start();
        check("new_season_resets_completed_rounds", controller.Snapshot.Season!.Calendar.All(r => !r.Completed) && controller.Snapshot.Season.CurrentRound == 1);
        finished.CarClass = VehicleClasses.All.First(c => c.FileName != vehicle.FileName).FileName;
        controller.StartSession(2, "AMS2"); controller.Frame(finished, "AMS2"); controller.StopSession();
        check("championship_ambiguous_class_retained", controller.HasPendingResult && controller.Snapshot.Season?.CurrentRound == 1);
        var pending = new DesktopChampionshipController(store, root); check("championship_pending_survives_restart", pending.HasPendingResult);
        pending.ConfirmPendingResult(true);
        check("championship_pending_explicitly_confirmed", !pending.HasPendingResult && pending.Snapshot.Season?.CurrentRound == 2 && pending.Snapshot.Season.Player.ChampionshipPoints == 18);
        controller = pending;
        controller.Generate(vehicle.FileName, 4, 3, twice.Calendar, "en", "Native driver"); controller.Start();
        finished.CarClass = vehicle.FileName; finished.TrackName = "Native unlisted mod circuit";
        controller.StartSession(3, "AMS2"); controller.Frame(finished, "AMS2"); controller.StopSession();
        check("unknown_track_result_never_lost", controller.HasPendingResult || controller.Snapshot.Season?.CurrentRound == 2);
        if (controller.HasPendingResult) controller.ConfirmPendingResult(true);
        check("unknown_track_result_can_be_recorded", controller.Snapshot.Season?.Player.ChampionshipPoints == 18);
        controller.Generate(vehicle.FileName, 4, 3, twice.Calendar, "en", "Native driver"); controller.Start();
        finished.TrackName = track.Key; finished.RaceState = RaceState.Retired;
        foreach (var participant in finished.Participants) participant.RaceState = participant.Name == "Native driver" ? RaceState.Retired : RaceState.Racing;
        controller.StartSession(4, "AMS2"); controller.Frame(finished, "AMS2"); controller.StopSession();
        check("retired_player_round_saved_on_leave", controller.Snapshot.Season!.Player.DnfCount == 1 && controller.Snapshot.Season.CurrentRound == 2);
        check("retired_result_survives_restart", new DesktopChampionshipController(store, root).Snapshot.Season!.Player.DnfCount == 1);
        controller.StartCareer("en", "Native driver");
        var career = controller.Snapshot;
        check("career_real_plan", career.Career is { Active: true, Season: 1 } && career.Season?.FixedLevel.HasValue == true && career.Season.Calendar.Count > 0);
        check("career_real_xml", File.Exists(controller.ExportXml(Path.Combine(root, "career-export"))));
        foreach (var round in career.Season!.Calendar)
        {
            var field = controller.Snapshot.Season!;
            var result = new TelemetryData
            {
                GameState = GameState.IngamePlaying, SessionState = SessionState.Race, RaceState = RaceState.Finished,
                TrackName = round.TrackKey, CarClass = field.VehicleClassName, PlayerName = "Native driver", Position = 1,
                Participants = field.Drivers.Select((d, i) => new ParticipantData { Name = d.Name, IsActive = true, RacePosition = i + 2, RaceState = RaceState.Finished })
                    .Append(new ParticipantData { Name = "Native driver", IsActive = true, RacePosition = 1, RaceState = RaceState.Finished }).ToArray()
            };
            controller.StartSession(20 + round.RoundNumber, "AMS2"); controller.Frame(result, "AMS2"); controller.StopSession();
        }
        var promoted = controller.Snapshot.Career!;
        check("career_real_promotion", promoted.Step == 1 && promoted.History.Count == 1 && promoted.CurrentSeasonId == "");
        controller = new DesktopChampionshipController(store, root); controller.StartCareer("en", "Native driver");
        check("career_next_step_after_restart", controller.Snapshot.Career is { Step: 1, Season: 2 } && controller.Snapshot.Career.History.Count == 1);
        controller.StopCareer();
        check("career_stop_persisted", new DesktopChampionshipController(store, root).Snapshot.Career?.Active == false);
    }
}
