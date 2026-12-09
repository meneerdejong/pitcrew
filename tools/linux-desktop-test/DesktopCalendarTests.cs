using PitCrewSharp.Core.Championship;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Desktop;
using PitCrewSharp.Services.Localization;

/// <summary>What the calendar keeps, and the field going to the game by itself after a round.</summary>
internal static class DesktopCalendarTests
{
    public static async Task Run(string fixture, Action<string, bool, string?> check)
    {
        var root = Path.Combine(fixture, "calendar");
        using var store = new LocalTelemetryStore();
        if (!store.Initialize(Path.Combine(root, "store"))) throw new InvalidOperationException(store.LastInitError);
        var vehicle = VehicleClasses.All.First(c => LiveryDatabase.GetLiveries(c.FileName).Count >= 4);
        var track = TrackDatabase.All.First();
        var other = TrackDatabase.All.First(t => t.Key != track.Key);
        LocalizationService.Instance.SetLanguage("en");

        DesktopChampionshipController New(string name, string? gameFolder)
        {
            var c = new DesktopChampionshipController(store, Path.Combine(root, name)) { GameFolder = () => gameFolder };
            c.Generate(vehicle.FileName, 4, 3, [new SeasonRound { RoundNumber = 1, TrackKey = track.Key }, new SeasonRound { RoundNumber = 2, TrackKey = other.Key }], "en", "Driver");
            c.Start(); c.StartSession(42, "AMS2"); return c;
        }
        static void Finish(DesktopChampionshipController c, VehicleClass vehicle, string trackKey, string? carClass = null)
        {
            var participants = c.Snapshot.Season!.Drivers.Select((d, i) => new ParticipantData { Name = d.Name, IsActive = true, RacePosition = i + 2, RaceState = RaceState.Finished })
                .Prepend(new ParticipantData { Name = "Driver", IsActive = true, RacePosition = 1, RaceState = RaceState.Finished }).ToArray();
            c.Frame(new TelemetryData { GameState = GameState.IngamePlaying, SessionState = SessionState.Race, RaceState = RaceState.Finished, TrackName = trackKey,
                CarClass = carClass ?? vehicle.FileName, PlayerName = "Driver", Position = 1, NumParticipants = participants.Length, Participants = participants }, "AMS2");
        }

        var edited = New("edit", null);
        var calendar = edited.Snapshot.Season!.Calendar.ToList();
        var plan = calendar[1];
        plan.Laps = 0; plan.RaceMinutes = 45; plan.FuelMultiplier = 1.5f; plan.TyreWearMultiplier = 2.5f; plan.MandatoryStops = 2; plan.Weather = "Regen verwacht"; plan.WeatherChangeLap = 12;
        plan.HasPractice = true; plan.HasQualifying = false; plan.HasRace = true; plan.TrackSource = RoundTrackSource.Chosen;
        edited.UpdateCalendar(calendar);
        var saved = new DesktopChampionshipController(store, Path.Combine(root, "edit")).Snapshot.Season!.Calendar[1];
        check("Every calendar field survives a restart", saved.Laps == 0 && saved.RaceMinutes == 45 && saved.FuelMultiplier == 1.5f && saved.TyreWearMultiplier == 2.5f && saved.MandatoryStops == 2
            && saved.Weather == "Regen verwacht" && saved.WeatherChangeLap == 12 && saved.HasPractice && !saved.HasQualifying && saved.HasRace && saved.TrackSource == RoundTrackSource.Chosen, null);
        var raceplan = saved.ToRacePlan();
        check("Carlo gets the plan from those fields", raceplan is { LengthKind: PitCrewSharp.Core.Strategy.RaceLength.Minutes, Minutes: 45, MandatoryStops: 2, WeatherChangeLap: 12 }
            && raceplan.Weather == PitCrewSharp.Core.Strategy.WeatherForecast.RainExpected && raceplan.FuelMultiplier == 1.5f, null);
        plan.HasRace = false;
        check("Without a race there is no plan", plan.ToRacePlan() == null, null);
        plan.HasRace = true;

        var folder = Path.Combine(root, "game");
        Directory.CreateDirectory(folder);
        var xml = Path.Combine(folder, vehicle.FileName + ".xml");
        File.WriteAllText(xml, "<original/>");
        var auto = New("auto", folder);
        check("Nothing is written before a round is done", File.ReadAllText(xml) == "<original/>", null);
        Finish(auto, vehicle, track.Key);
        var status = auto.Status;
        var first = File.ReadAllText(xml);
        check("A driven round goes to the game by itself", first.Contains(auto.Snapshot.Season!.Drivers[0].Name.Split(' ')[^1], StringComparison.Ordinal), first[..Math.Min(80, first.Length)]);
        check("The first export keeps the player's own file", File.ReadAllText(xml + ".pitcrew.bak") == "<original/>", null);
        check("The status says the round and that the field was updated", status.Contains(L.Get("ui.champ.field_updated").Trim(), StringComparison.Ordinal) && status.Contains("Round 1", StringComparison.Ordinal), status);
        check("It no longer asks to export by hand", !status.Contains(L.Get("ui.linux.export_update"), StringComparison.Ordinal), status);
        check("The round counts", auto.Snapshot.Season!.Calendar[0].Completed, null);
        var edit = auto.Snapshot.Season!.Calendar.ToList();
        edit[0].TrackKey = other.Key; edit[0].Weather = "Nat"; edit[1].Weather = "Nat";
        auto.UpdateCalendar(edit);
        var kept = auto.Snapshot.Season!.Calendar;
        check("A driven round cannot be rewritten; the next one can", kept[0].TrackKey == track.Key && kept[0].Weather == "Droog" && kept[1].Weather == "Nat", null);

        var noInstall = New("none", null);
        Finish(noInstall, vehicle, track.Key);
        check("Without a game the round still counts and the status says why", noInstall.Snapshot.Season!.Calendar[0].Completed
            && noInstall.Status.Contains(L.Get("ui.champ.export_no_install"), StringComparison.Ordinal), noInstall.Status);

        var blocked = Path.Combine(root, "a-file");
        File.WriteAllText(blocked, "");
        var failing = New("failing", blocked);
        var failed = failing.Snapshot.Season!.SeasonId;
        Finish(failing, vehicle, track.Key);
        var reread = new DesktopChampionshipController(store, Path.Combine(root, "failing")).Snapshot.Season!;
        check("A refused folder costs the update, not the round", reread.SeasonId == failed && reread.Calendar[0].Completed && reread.PendingRounds.Count == 1
            && failing.Status.Contains(L.Get("ui.champ.field_not_updated", "").Trim().Split('(')[0].Trim(), StringComparison.Ordinal), failing.Status);

        var waitFolder = Path.Combine(root, "pending-game");
        var pending = New("pending", waitFolder);
        Finish(pending, vehicle, track.Key, "Some other class");
        check("A result that waits for you writes nothing to the game", pending.HasPendingResult && !File.Exists(Path.Combine(waitFolder, vehicle.FileName + ".xml")), pending.Status);
        pending.ConfirmPendingResult(true);
        check("Confirming it does", !pending.HasPendingResult && File.Exists(Path.Combine(waitFolder, vehicle.FileName + ".xml")), pending.Status);

        await using (var host = new LinuxDesktopHost(Path.Combine(root, "host"), offline: true, retentionDelay: TimeSpan.FromHours(1)))
            check("A test host never reaches the real game folder", host.Championship.GameFolder() == null, null);
    }
}
