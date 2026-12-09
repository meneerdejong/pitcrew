// Runs the real championship and career code (PitCrew.Core.Championship) without the app and without AMS2: seasons and whole
// careers with made-up players whose true level is known, many times over. First the checks, what must always hold (PASS or
// FAIL), then what the system does with players of every level (the reports), so a change to the rubber banding, the rating
// or the ladder can be measured instead of guessed.
//
// The race is a stand-in for AMS2 (Sim.RunRace): every car's pace is its race skill (the AI's as exported, the player's true
// level on the same scale) plus a race-day spread, and the order of pace is the result. How big that spread really is, and
// what a race skill is worth in lap time, is what the app's AI lap log measures (table ai_laps); --ai-laps reads it.
//
//   ChampSim                       the checks, then the reports
//   ChampSim --checks              only the checks
//   ChampSim --runs 300            seasons per case in the reports (careers: a third of it)
//   ChampSim --sigma 0.03          race-day spread of the stand-in race, in skill units
//   ChampSim --seed 1              another set of dice
//   ChampSim --ai-laps [--db P]    what the logged AI laps say about race skill and lap time
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using PitCrewSharp.Core.Championship;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
Console.OutputEncoding = Encoding.UTF8;

string? Arg(string name)
{
    int i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}

if (args.Contains("--ai-laps")) return AiLapReport.Run(Arg("--db"));

int runs = int.Parse(Arg("--runs") ?? "300");
double sigma = double.Parse(Arg("--sigma") ?? "0.03");
int seed = int.Parse(Arg("--seed") ?? "1");
bool checksOnly = args.Contains("--checks");

int failed = 0, passed = 0;
void Check(bool ok, string what, string? detail = null)
{
    if (ok) passed++; else failed++;
    Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  {what}");
    if (!ok && detail != null) Console.WriteLine($"          {detail}");
}
void Note(string what) => Console.WriteLine($"  NOTE  {what}");

const string Gt3 = "GT3_Gen2";
var gt3Liveries = LiveryDatabase.GetLiveries(Gt3);
if (gt3Liveries.Count == 0)
{
    Console.WriteLine($"No liveries for {Gt3}: Data/ams2_liveries.psv is not next to the tool");
    return 2;
}

// ── 1. The rosters: names the game can carry and tell apart ──
Console.WriteLine("== Rosters");
foreach (var lang in new[] { "nl", "en", "de", "fr", "es", "es-AR", "it", "pl", "ko", "ru", "pt", "ja" })
{
    var drivers = SeedData.GetInitialDrivers(lang);
    var keys = drivers.Select(d => ChampionshipEngine.NameKey(d.Name)).ToList();
    var clash = keys.GroupBy(k => k).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
    var tooLong = drivers.Where(d => Encoding.UTF8.GetByteCount(d.Name) > 63).Select(d => d.Name).ToList();
    var ids = drivers.Select(d => d.Id).Distinct().Count();
    Check(clash.Count == 0 && tooLong.Count == 0 && ids == drivers.Count && keys.All(k => k.Length > 0),
        $"{lang}: {drivers.Count} drivers, names apart after matching, at most 63 bytes (AMS2's name field), own ids",
        $"same key: {string.Join(", ", clash)}; too long: {string.Join(", ", tooLong)}; ids {ids}");
}
var japaneseDrivers = SeedData.GetInitialDrivers("ja-JP");
Check(japaneseDrivers.Count == 30 && japaneseDrivers[0].Name == "Kaito Mizuno"
    && japaneseDrivers.All(d => d.Country == "JPN") && SeedData.LanguageOfCountry("JPN") == "ja",
    "Japanese roster and country are selected for ja-JP");

// ── 2. The career ladder: classes, cars, tracks ──
Console.WriteLine("== Career ladder");
{
    var rng = new Random(seed);
    int roster = SeedData.GetInitialDrivers("nl").Count;
    foreach (var (step, index) in Career.Ladder.Select((s, i) => (s, i)))
    {
        var unknown = step.Classes.Where(c => VehicleClasses.FindByFileName(c) == null).ToList();
        var usable = step.Classes.Where(c => VehicleClasses.FindByFileName(c) != null && LiveryDatabase.GetLiveries(c).Count > 0).ToList();
        Check(unknown.Count == 0 && usable.Count > 0, $"step {index + 1} {step.Key}: {usable.Count} of {step.Classes.Count} classes have cars",
            $"not in the catalogue: {string.Join(", ", unknown)}; with liveries: {string.Join(", ", usable)}");
        if (usable.Count < step.Classes.Count)
            Note($"step {index + 1}: no liveries for {string.Join(", ", step.Classes.Except(usable))}, never picked");

        var pool = TrackDatabase.All.Where(t => Career.IsKartTrack(t.Key) == step.Kart && !Career.IsSpecialTrack(t.Key)).ToList();
        int venues = pool.Select(t => new string(t.Key.TakeWhile(char.IsLetter).ToArray()).ToLowerInvariant()).Distinct().Count();
        bool calendarsOk = true;
        string? bad = null;
        int smallestField = int.MaxValue;
        string smallestClass = "";
        for (int i = 0; i < 30; i++)
        {
            var calendar = Career.PlanCalendar(step, TrackDatabase.All, rng);
            bool ok = calendar.Count == step.Rounds
                      && calendar.All(t => Career.IsKartTrack(t.Key) == step.Kart && !Career.IsSpecialTrack(t.Key))
                      && (pool.Count < step.Rounds || calendar.Select(t => t.Key).Distinct().Count() == step.Rounds);
            if (!ok && calendarsOk) bad = string.Join(", ", calendar.Select(t => t.Key));
            calendarsOk &= ok;
            foreach (var cls in usable)
            {
                int field = Career.FieldSize(LiveryDatabase.GetLiveries(cls).Count, calendar, roster);
                if (field < smallestField) { smallestField = field; smallestClass = cls; }
            }
        }
        Check(calendarsOk, $"step {index + 1}: {step.Rounds} rounds on {(step.Kart ? "kart" : "car")} tracks, no special layouts, no layout twice",
            $"for example: {bad}");
        if (venues < step.Rounds) Note($"step {index + 1}: {venues} venues for {step.Rounds} rounds, a venue comes back in a season");
        if (smallestField < 10) Note($"step {index + 1}: a {smallestClass} season can have as few as {smallestField} AI (cars of the class or a small grid)");
    }
}

// ── 3. A season: points, standings, rounds, skills, cars ──
Console.WriteLine("== Seasons (GT3 Gen2, 24 AI, the stand-in race)");
{
    int pointErrors = 0, orderErrors = 0, roundErrors = 0, skillErrors = 0, bandErrors = 0, liveryErrors = 0, matchErrors = 0;
    int carChanges = 0, endErrors = 0;
    string? firstPointError = null, firstBandError = null, firstCarChange = null;
    var rng = new Random(seed);
    for (int s = 0; s < 40; s++)
    {
        double skill = 0.1 + 0.8 * rng.NextDouble();
        int level = 1 + rng.Next(10);
        var engine = Sim.NewSeason(Gt3, 24, level, 10, rng);
        var cars = new Dictionary<int, string>();
        for (int round = 1; round <= 10; round++)
        {
            var band = engine.ExportBand(level);
            var grid = engine.BuildGameField(level, gt3Liveries, out _);
            foreach (var d in grid)
                foreach (var f in DriverFields.FormNoiseFields)
                {
                    var (lo, hi) = f.Band == SkillBand.AggressionDefending
                        ? (DifficultyMapper.AggressionDefendingLow, DifficultyMapper.AggressionDefendingHigh) : band;
                    float v = f.GetFloat(d);
                    if (float.IsNaN(v) || v < lo - 1e-5f || v > hi + 1e-5f)
                    {
                        bandErrors++;
                        firstBandError ??= $"round {round}: {d.Name} {f.Prop} {v:F4} outside {lo:F4}-{hi:F4}";
                    }
                }
            if (grid.Select(d => d.LiveryName).Distinct().Count() != grid.Count || grid.Any(d => !gt3Liveries.Contains(d.LiveryName)))
                liveryErrors++;
            foreach (var d in grid)
            {
                if (cars.TryGetValue(d.Id, out var car) && car != d.LiveryName)
                {
                    carChanges++;
                    firstCarChange ??= $"{d.Name}: \"{car}\" in one round, \"{d.LiveryName}\" in round {round}";
                }
                cars[d.Id] = d.LiveryName;
            }

            var race = Sim.RunRace(grid, skill, rng, sigma);
            var before = engine.Drivers.Sum(d => d.ChampionshipPoints) + engine.Player.ChampionshipPoints;
            var results = engine.MatchResults(race.Cars);
            if (results.Count != grid.Count) matchErrors++;
            engine.ProcessRaceResults(results, new RaceResult { DriverId = 0, FinishingPosition = race.PlayerPosition });
            var after = engine.Drivers.Sum(d => d.ChampionshipPoints) + engine.Player.ChampionshipPoints;
            int expected = race.Cars.Where(c => !c.Dnf).Sum(c => ChampionshipEngine.PointsFor(c.Position));
            if (after - before != expected)
            {
                pointErrors++;
                firstPointError ??= $"round {round}: {after - before} points given, the classification is worth {expected}";
            }
            for (int i = 1; i < engine.Drivers.Count; i++)
                if (engine.Drivers[i].ChampionshipPoints > engine.Drivers[i - 1].ChampionshipPoints) { orderErrors++; break; }
            if (engine.CurrentRound != round + 1 || engine.IsFinished != (round == 10)) roundErrors++;
            foreach (var d in engine.Drivers)
                foreach (var f in DriverFields.Randomised)
                {
                    float v = f.GetFloat(d);
                    if (float.IsNaN(v) || v < 0f || v > 1f) skillErrors++;
                }
        }
        if (!engine.Calendar.All(r => r.Completed) || engine.Player.Races != 10) endErrors++;
    }
    Check(pointErrors == 0, "every round gives the points of its classification (AI and player together)", firstPointError);
    Check(orderErrors == 0, "the standings are in order of points after every round");
    Check(roundErrors == 0 && endErrors == 0, "the round counter moves one per race, the season ends after the last, every round ticked off");
    Check(skillErrors == 0, "the skills stay between 0 and 1");
    Check(bandErrors == 0, "what goes to the game stays in the band (the player's level ± the spread, or the slider's band)", firstBandError);
    Check(matchErrors == 0, "every AI car on the grid is found back by its name");
    Check(liveryErrors == 0, "every AI driver has a car of his own, one the class has");
    Check(carChanges == 0, "a driver keeps his car all season", $"{carChanges} changes of car in 40 seasons, e.g. {firstCarChange}");
}

// ── 4. More drivers than the class has cars ──
{
    var small = VehicleClasses.All.Select(c => c.FileName).Where(f => LiveryDatabase.GetLiveries(f).Count is > 3 and < 16)
        .OrderBy(f => LiveryDatabase.GetLiveries(f).Count).FirstOrDefault();
    if (small != null)
    {
        var liveries = LiveryDatabase.GetLiveries(small);
        var rng = new Random(seed);
        var engine = Sim.NewSeason(small, 24, 5, 6, rng);
        var racing = new HashSet<int>();
        bool sizeOk = true;
        for (int round = 1; round <= 6; round++)
        {
            var grid = engine.BuildGameField(5, liveries, out int dropped);
            sizeOk &= grid.Count == liveries.Count && dropped == 24 - liveries.Count;
            foreach (var d in grid) racing.Add(d.Id);
            var race = Sim.RunRace(grid, 0.5, rng, sigma);
            engine.ProcessRaceResults(engine.MatchResults(race.Cars), new RaceResult { FinishingPosition = race.PlayerPosition });
        }
        Check(sizeOk, $"{small} has {liveries.Count} cars: the field is cut to that many");
        Check(racing.Count == liveries.Count, $"the same {liveries.Count} drivers race all season, not others every round",
            $"{racing.Count} different drivers raced in 6 rounds");
    }
}

// ── 5. Saving and loading in the middle of a season ──
{
    var rng = new Random(seed + 1);
    var engine = Sim.NewSeason(Gt3, 20, 4, 10, rng);
    for (int round = 1; round <= 5; round++)
    {
        var race = Sim.RunRace(engine.BuildGameField(4, gt3Liveries, out _), 0.45, rng, sigma);
        engine.ProcessRaceResults(engine.MatchResults(race.Cars), new RaceResult { FinishingPosition = race.PlayerPosition });
    }
    var path = Path.Combine(Path.GetTempPath(), $"champsim_{Environment.ProcessId}.json");
    var state = new SeasonState
    {
        SeasonId = "sim", VehicleClassName = engine.VehicleClassName, CurrentRound = engine.CurrentRound, DifficultyLevel = 4,
        Drivers = engine.Drivers.ToList(), Calendar = engine.Calendar.ToList(), Feed = engine.Feed.ToList(), Player = engine.Player,
        FixedLevel = 4,
    };
    SeasonStore.Save(path, state);
    var loaded = SeasonStore.Load(path);
    File.Delete(path);
    string Json(object o) => JsonSerializer.Serialize(o);
    Check(Json(loaded.Drivers) == Json(state.Drivers) && Json(loaded.Player) == Json(state.Player)
          && Json(loaded.Calendar) == Json(state.Calendar) && loaded.Feed.Count == state.Feed.Count && loaded.CurrentRound == 6
          && loaded.FixedLevel == 4,
        "a season saved after round 5 loads back the same: drivers, player, calendar, feed, round, fixed level");
    var oldFile = JsonSerializer.Serialize(new SeasonState { SeasonId = "old" }).Replace("\"FixedLevel\":null,", "");
    Check(JsonSerializer.Deserialize<SeasonState>(oldFile)!.FixedLevel == null,
        "a season file from before the fixed level loads as a field that follows the player");

    // Both go on from the same dice: a field the file forgot would make them part
    ChampionshipEngine Resume(SeasonState st)
    {
        var e = ChampionshipEngine.Restore(st.VehicleClassName, st.CurrentRound, st.Drivers, st.Calendar, st.Feed, st.Player, new Random(9));
        e.FixedLevel = st.FixedLevel;   // as the app does when it loads a season
        return e;
    }
    var a = Resume(state);
    var b = Resume(loaded);
    var raceA = new Random(10);
    var raceB = new Random(10);
    for (int round = 6; round <= 10; round++)
    {
        var ra = Sim.RunRace(a.BuildGameField(4, gt3Liveries, out _), 0.45, raceA, sigma);
        a.ProcessRaceResults(a.MatchResults(ra.Cars), new RaceResult { FinishingPosition = ra.PlayerPosition });
        var rb = Sim.RunRace(b.BuildGameField(4, gt3Liveries, out _), 0.45, raceB, sigma);
        b.ProcessRaceResults(b.MatchResults(rb.Cars), new RaceResult { FinishingPosition = rb.PlayerPosition });
    }
    Check(Json(a.Drivers) == Json(b.Drivers) && Json(a.Player) == Json(b.Player),
        "the loaded season drives on exactly like the one that was saved");
}

// ── 6. The player out of the race ──
{
    var rng = new Random(seed + 2);
    var engine = Sim.NewSeason(Gt3, 20, 5, 10, rng);
    var race = Sim.RunRace(engine.BuildGameField(5, gt3Liveries, out _), 0.5, rng, sigma);
    engine.ProcessRaceResults(engine.MatchResults(race.Cars), new RaceResult { FinishingPosition = race.PlayerPosition });
    var rating = engine.Player.Rating;
    var points = engine.Player.ChampionshipPoints;
    race = Sim.RunRace(engine.BuildGameField(5, gt3Liveries, out _), 0.5, rng, sigma);
    engine.ProcessRaceResults(engine.MatchResults(race.Cars), new RaceResult { FinishingPosition = 24, Dnf = true });
    Check(engine.Player.Races == 2 && engine.Player.DnfCount == 1 && engine.Player.Rating == rating
          && engine.Player.ChampionshipPoints == points,
        "a DNF of the player counts as a race and a DNF, gives no points and leaves his level alone");

    // The app's way in for a retirement (RetiredRaceWatch): the player out on lap 3, the others still racing
    ParticipantData[] Field(ChampionshipEngine e, Func<int, RaceState> state)
    {
        var grid = e.BuildGameField(5, gt3Liveries, out _);
        return grid.Select((d, i) => new ParticipantData { IsActive = true, Name = d.Name, RacePosition = i + 1, RaceState = state(i) })
            .Append(new ParticipantData { IsActive = true, Name = Sim.PlayerName, RacePosition = grid.Count + 1, RaceState = RaceState.Retired })
            .ToArray();
    }
    var watch = new RetiredRaceWatch();
    var stillRacing = Field(engine, _ => RaceState.Racing);
    bool waitsWhileRacing = watch.Frame(stillRacing, Sim.PlayerName, RaceState.Retired) == null && watch.Waiting;
    var home = Field(engine, i => i == 4 ? RaceState.Retired : RaceState.Finished);
    var classified = watch.Frame(home, Sim.PlayerName, RaceState.Retired);
    Check(waitsWhileRacing && classified != null && !watch.Waiting
          && classified.Single(c => c.Name == Sim.PlayerName).Dnf && classified.Count(c => c.Dnf) == 2,
        "retired: the round waits while the others race, and is taken once every other car is home (the player and an AI out)");

    int racesBefore = engine.Player.Races, round = engine.CurrentRound;
    var results = engine.MatchResults(classified!);
    engine.ProcessRaceResults(results, new RaceResult { FinishingPosition = classified!.Single(c => c.Name == Sim.PlayerName).Position, Dnf = true });
    Check(results.Count == home.Length - 1 && engine.CurrentRound == round + 1 && engine.Player.Races == racesBefore + 1
          && engine.Player.DnfCount == 2 && engine.Player.ChampionshipPoints == points,
        "that round counts: every AI's result, the player's DNF, no points for him");

    var left = new RetiredRaceWatch();
    left.Frame(stillRacing, Sim.PlayerName, RaceState.Retired);
    left.Frame(Array.Empty<ParticipantData>(), Sim.PlayerName, RaceState.Retired);   // the list already gone
    var asItWas = left.Left();
    Check(asItWas != null && asItWas.Count == stillRacing.Length && asItWas.Count(c => c.Dnf) == 1 && left.Left() == null,
        "the game leaves the race before the others are home: the order as it was last seen counts, once");

    var restart = new RetiredRaceWatch();
    restart.Frame(stillRacing, Sim.PlayerName, RaceState.Retired);
    restart.Frame(stillRacing, Sim.PlayerName, RaceState.NotStarted);
    var finished = new RetiredRaceWatch();
    finished.Frame(home, Sim.PlayerName, RaceState.Finished);
    Check(!restart.Waiting && restart.Left() == null && !finished.Waiting && finished.Left() == null,
        "a restart after retiring drops the wait; a player who finished never waits (the ordinary finish takes that round)");
}

// ── 7. Rounds driven out of order ──
{
    var rng = new Random(seed + 3);
    var engine = Sim.NewSeason(Gt3, 20, 5, 6, rng);
    var keys = engine.Calendar.Select(r => r.TrackKey).ToList();
    var driven = new List<(int Track, int CountedAs)>();
    foreach (int planned in new[] { 1, 3, 2, 4, 5, 6 })
    {
        if (engine.IsFinished) { driven.Add((planned, 0)); continue; }
        // As the app does it (AlignRoundToTrack): the round of this track, if the counter may go there
        var target = ChampionshipEngine.RoundOnTrack(engine.Calendar, keys[planned - 1]);
        if (target != null && target.RoundNumber != engine.CurrentRound) engine.AlignToRound(target.RoundNumber);
        driven.Add((planned, engine.CurrentRound));
        var race = Sim.RunRace(engine.BuildGameField(5, gt3Liveries, out _), 0.5, rng, sigma);
        engine.ProcessRaceResults(engine.MatchResults(race.Cars), new RaceResult { FinishingPosition = race.PlayerPosition });
    }
    Check(engine.Calendar.All(r => r.Completed) && driven.All(d => d.Track == d.CountedAs),
        "driving round 3 before round 2: every race counts for the round of its own track, and the season has all six",
        string.Join("; ", driven.Select(d => d.CountedAs == 0
            ? $"track of R{d.Track}: season already over" : $"track of R{d.Track} counted as R{d.CountedAs}"))
        + $"; R2 completed: {engine.Calendar[1].Completed}");

    // The track of a round already driven, again: it may not count for that round twice
    var again = Sim.NewSeason(Gt3, 20, 5, 4, rng);
    var firstTrack = again.Calendar[0].TrackKey;
    for (int i = 0; i < 2; i++)
    {
        var target = ChampionshipEngine.RoundOnTrack(again.Calendar, firstTrack);
        if (target != null && target.RoundNumber != again.CurrentRound) again.AlignToRound(target.RoundNumber);
        var race = Sim.RunRace(again.BuildGameField(5, gt3Liveries, out _), 0.5, rng, sigma);
        again.ProcessRaceResults(again.MatchResults(race.Cars), new RaceResult { FinishingPosition = race.PlayerPosition });
    }
    Check(again.Calendar[0].Completed && again.Calendar[1].Completed && again.CurrentRound == 3 && again.Player.Races == 2,
        "the track of round 1 driven twice: the second race counts for round 2, not round 1 again");
}

// ── 8. Career: promotion, the end, saving ──
Console.WriteLine("== Career");
{
    var rng = new Random(seed + 4);
    CareerOutcome Finish(int step, int playerPlace)
    {
        var state = new CareerState { Active = true, Step = step };
        var engine = Sim.NewSeason(Gt3, 12, 5, 1, rng);
        // Points that put the player exactly at playerPlace
        var order = engine.Drivers.ToList();
        for (int i = 0; i < order.Count; i++) order[i].ChampionshipPoints = 100 - i * 5 - (i >= playerPlace - 1 ? 5 : 0);
        engine.Player.ChampionshipPoints = 100 - (playerPlace - 1) * 5;
        return Career.FinishSeason(state, engine);
    }
    int last = Career.Ladder.Count - 1;
    Check(Finish(0, 1) == CareerOutcome.Promoted && Finish(0, 3) == CareerOutcome.Promoted && Finish(0, 4) == CareerOutcome.Stayed,
        $"places 1 to {Career.PromotionPlaces} go up a step, the {Career.PromotionPlaces + 1}th stays");
    Check(Finish(last, 1) == CareerOutcome.Completed && Finish(last, 2) == CareerOutcome.Stayed,
        "winning the last step completes the career, second there does not");

    var career = new CareerState { Active = true, Step = 3, Season = 5, PlayerRating = 0.42f, RatedRaces = 31 };
    career.History.Add(new CareerSeason { Step = 2, StepKey = "125cc_karts", ClassName = "Kart125cc", Position = 2, Points = 99, Promoted = true });
    var path = Path.Combine(Path.GetTempPath(), $"champsim_career_{Environment.ProcessId}.json");
    career.Save(path);
    var back = CareerState.Load(path);
    File.Delete(path);
    Check(back != null && JsonSerializer.Serialize(back) == JsonSerializer.Serialize(career), "a career saves and loads back the same");

    bool plansOk = true;
    for (int step = 0; step < Career.Ladder.Count; step++)
        foreach (var rated in new[] { new CareerState { Active = true, Step = step },
                                      new CareerState { Active = true, Step = step, PlayerRating = 0.93f, RatedRaces = 40 } })
        {
            var plan = Career.PlanSeason(rated, f => LiveryDatabase.GetLiveries(f).Count, TrackDatabase.All, 30, rng, out _);
            plansOk &= plan != null && plan.Level == Career.Ladder[step].BaseLevel && plan.FieldSize >= 2;
        }
    Check(plansOk, "every step can plan a season, at the step's own level, also for a player rated far above it");

    // A career season: the field stays at the step's level, however the player drives
    var fast = new CareerState { Active = true, Step = 4, PlayerRating = 0.9f, RatedRaces = 30 };
    var seasonPlan = Career.PlanSeason(fast, f => LiveryDatabase.GetLiveries(f).Count, TrackDatabase.All, 30, rng, out _)!;
    var seasonLiveries = LiveryDatabase.GetLiveries(seasonPlan.Class.FileName);
    var season = new ChampionshipEngine(seasonPlan.Class.FileName,
        ChampionshipEngine.GenerateField("en", seasonPlan.FieldSize, seasonPlan.Level, rng), rng) { Calendar = Sim.Calendar(seasonPlan.Calendar) };
    Career.BeginSeason(fast, season, "sim", seasonPlan.Class.FileName, seasonPlan.Level);
    var (bandLow, bandHigh) = DifficultyMapper.GetBand(seasonPlan.Level);
    bool inBand = true;
    while (!season.IsFinished)
    {
        var grid = season.BuildGameField(seasonPlan.Level, seasonLiveries, out _);
        inBand &= grid.All(d => d.RaceSkill >= bandLow - 1e-5f && d.RaceSkill <= bandHigh + 1e-5f);
        var race = Sim.RunRace(grid, 0.9, rng, sigma);
        season.ProcessRaceResults(season.MatchResults(race.Cars), new RaceResult { FinishingPosition = race.PlayerPosition });
    }
    Check(inBand && season.FixedLevel == seasonPlan.Level,
        $"a career season stays at its step's level (level {seasonPlan.Level}) all season, also when the player wins everything");
    Check(Career.PlayerPosition(season) == 1 && Career.CloseSeason(fast, season) == CareerOutcome.Promoted,
        "so a player far faster than the step wins it and moves up");
}

// ── The player's level when he is last every race ──
{
    var field = new List<float> { 0.60f, 0.65f, 0.70f };
    Check(Math.Abs(PlayerRating.ImpliedSkill(field, 0, 3, 0, 1) - (0.60f - PlayerRating.ExtrapolationMargin)) < 1e-5f
          && Math.Abs(PlayerRating.ImpliedSkill(field, 0, 3, 0, 3) - (0.60f - 3 * PlayerRating.ExtrapolationMargin)) < 1e-5f
          && Math.Abs(PlayerRating.ImpliedSkill(field, 0, 3, 0, 9) - (0.60f - PlayerRating.MaxStreakFactor * PlayerRating.ExtrapolationMargin)) < 1e-5f,
        "last place: one margin below the field, a margin more for every last place in a row, up to the same cap as wins");

    var rng = new Random(seed + 6);
    var engine = Sim.NewSeason(Gt3, 10, 10, 6, rng);
    for (int round = 0; round < 3; round++)
    {
        var grid = engine.BuildGameField(10, gt3Liveries, out _);
        var cars = grid.Select((d, i) => (d.Name, i + 1, false)).ToList();
        engine.ProcessRaceResults(engine.MatchResults(cars), new RaceResult { FinishingPosition = grid.Count + 1 });
    }
    int lastStreak = engine.Player.LastPlaceStreak;
    var gridWin = engine.BuildGameField(10, gt3Liveries, out _);
    engine.ProcessRaceResults(engine.MatchResults(gridWin.Select((d, i) => (d.Name, i + 2, false))), new RaceResult { FinishingPosition = 1 });
    Check(lastStreak == 3 && engine.Player.LastPlaceStreak == 0, "three last places count as a streak of three; a race with someone beaten ends it");
}

// ── 9. The AI lap log: a made-up race through AiLapLog, the local database and the --ai-laps report ──
Console.WriteLine("== AI lap log (a made-up race, 8 laps)");
{
    var rng = new Random(seed + 5);
    var dir = Path.Combine(Path.GetTempPath(), $"champsim_ai_{Environment.ProcessId}");
    Directory.CreateDirectory(dir);
    try
    {
        // The game folder: the championship's file, another class's file with one of the same names, and a broken one
        var engine = Sim.NewSeason(Gt3, 20, 5, 4, rng);
        var field = engine.BuildGameField(5, gt3Liveries, out _);
        XmlExporter.Export(field, Path.Combine(dir, $"{Gt3}.xml"));
        var other = new Driver { Name = field[0].Name, LiveryName = "x", RaceSkill = 0.123f };
        var gt4Only = new Driver { Name = "Only In Gt Four", LiveryName = "y", RaceSkill = 0.5f };
        XmlExporter.Export(new[] { other, gt4Only }, Path.Combine(dir, "GT4.xml"));
        File.WriteAllText(Path.Combine(dir, "broken.xml"), "<custom_ai_drivers><driver>");
        var files = AiLapLog.ReadFiles(dir);
        Check(files.Count == field.Count + 2, $"the AI files read: {files.Count} drivers (a broken file is skipped)");

        var log = new AiLapLog();
        log.StartSession(77, files);
        var race = new FakeRace(field, gt4Only.Name, VehicleClasses.FindByFileName(Gt3)!.DisplayName, rng);
        var records = new List<AiLapRecord>();
        var duels = new List<AiDuelRecord>();
        var clock = new DateTime(2026, 10, 22, 20, 0, 0, DateTimeKind.Utc);
        // The game goes on sending frames after the finish (the last lap time may show a frame late)
        var watch = new System.Diagnostics.Stopwatch();
        int ticks = 0;
        for (int after = 0; after < 30; ticks++)
        {
            if (race.Done) after++;
            var frame = race.Step();
            watch.Start();
            records.AddRange(log.Frame(frame, clock.AddSeconds(ticks * FakeRace.Dt)));
            duels.AddRange(log.TakeDuels());
            watch.Stop();
        }
        Note($"the log costs {watch.Elapsed.TotalMilliseconds * 1000 / ticks:F1} µs a frame with {field.Count + 2} cars");

        var key = (AiLapRecord r) => (r.DriverName, r.Lap);
        var got = records.ToDictionary(key);
        var missing = race.Truth.Where(t => !t.Dropped && !got.ContainsKey((t.Name, t.Lap))).ToList();
        var wrongTime = race.Truth.Where(t => got.TryGetValue((t.Name, t.Lap), out var r) && Math.Abs(r.LapTime - t.Time) > 0.001f).ToList();
        var dropped = race.Truth.Where(t => t.Dropped && got.ContainsKey((t.Name, t.Lap))).ToList();
        Check(missing.Count == 0 && records.Count == race.Truth.Count(t => !t.Dropped),
            $"every lap that ended is logged once ({records.Count} laps of {field.Count + 2} cars)",
            $"missing: {string.Join(", ", missing.Take(5).Select(t => $"{t.Name} L{t.Lap}"))}");
        Check(wrongTime.Count == 0, "with its own time, also when the game shows it a frame after the lap counter moved",
            string.Join(", ", wrongTime.Take(5).Select(t => $"{t.Name} L{t.Lap} {t.Time:F3} logged {got[(t.Name, t.Lap)].LapTime:F3}")));
        Check(dropped.Count == 0, "a lap whose time the game never shows is left out, not logged with the lap before's time");
        Check(race.Truth.Where(t => !t.Dropped).All(t => got.TryGetValue((t.Name, t.Lap), out var r) && r.Invalid == t.Invalid && r.PitLap == t.Pit)
              && race.Truth.Any(t => t.Invalid) && race.Truth.Count(t => t.Pit) == 2,
            "invalid laps and in- and out-laps are marked, the others not");
        var byName = field.ToDictionary(d => d.Name);
        Check(records.Where(r => byName.ContainsKey(r.DriverName))
                  .All(r => r.Skills != null && Math.Abs(r.Skills["race_skill"] - byName[r.DriverName].RaceSkill) < 0.0001f
                            && r.AiFile == Gt3 && !r.AiAmbiguous),
            "the skills are the ones in the file of the class being raced, not another class's file with the same name");
        Check(records.Where(r => r.DriverName == gt4Only.Name).All(r => r.Skills == null)
              && records.Where(r => r.DriverName == FakeRace.Player).All(r => r.IsPlayer && r.Skills == null)
              && records.Any(r => r.IsPlayer),
            "no skills for a name only in another class's file, nor for the player (whose laps are marked as his)");
        Check(records.All(r => r.Traffic is >= 0 and <= 1 && r.SessionId == 77) && records.Where(r => r.Lap == 1).All(r => r.SeenWhole),
            "traffic is a share of the lap, the session goes along, the first lap from the grid counts as watched whole");

        // The duels as they really were, from the exact crossings: a lap started within the duel gap behind the car that
        // crossed just before for the same lap, and who was ahead at the end of it. Over this race and three with the field
        // bunched into a third of the lap, for duels enough.
        var allDuels = new List<(FakeRace Race, AiDuelRecord Duel)>(duels.Select(d => (race, d)));
        var truth = new List<(FakeRace Race, string A, string D, int Lap, double Gap, bool Passed, double ALap, double DLap)>();
        var races = new List<FakeRace> { race };
        for (int extra = 0; extra < 3; extra++)
        {
            var bunched = new FakeRace(field, gt4Only.Name, VehicleClasses.FindByFileName(Gt3)!.DisplayName, rng, spread: 0.33);
            var bunchedLog = new AiLapLog();
            bunchedLog.StartSession(78 + extra, files);
            for (int tick = 0, after = 0; after < 30; tick++)
            {
                if (bunched.Done) after++;
                bunchedLog.Frame(bunched.Step(), clock.AddSeconds(tick * FakeRace.Dt));
                allDuels.AddRange(bunchedLog.TakeDuels().Select(d => (bunched, d)));
            }
            races.Add(bunched);
        }
        foreach (var r in races)
            foreach (var ((name, lap), at) in r.Crossings)
            {
                var ahead = r.Crossings.Where(x => x.Key.Lap == lap && x.Key.Name != name && x.Value < at)
                    .OrderByDescending(x => x.Value).FirstOrDefault();
                if (ahead.Key.Name == null || at - ahead.Value > PassCalibration.DuelGap) continue;
                if (!r.Crossings.TryGetValue((name, lap + 1), out var a2) || !r.Crossings.TryGetValue((ahead.Key.Name, lap + 1), out var d2))
                    continue;
                truth.Add((r, name, ahead.Key.Name, lap + 1, at - ahead.Value, a2 < d2, a2 - at, d2 - ahead.Value));
            }
        Check(truth.Count >= 30 && truth.Count(x => x.Passed) >= 5,
            $"the made-up races have duel laps to find ({truth.Count}, {truth.Count(x => x.Passed)} of them passes)");
        // Frames are a tenth apart: a gap within a frame of the limit (or of zero) may fall either way
        var sure = truth.Where(x => x.Gap is >= 0.15 and <= 0.85).ToList();
        var notFound = sure.Where(x => !allDuels.Any(d => d.Race == x.Race && d.Duel.Attacker == x.A && d.Duel.Defender == x.D
                                                         && d.Duel.Lap == x.Lap && d.Duel.Passed == x.Passed)).ToList();
        Check(notFound.Count == 0, $"every duel lap is logged with its outcome ({sure.Count} started 0.15-0.85 s behind)",
            string.Join("; ", notFound.Take(4).Select(x => $"{x.A} on {x.D} lap {x.Lap} gap {x.Gap:F2} passed {x.Passed}")));
        double TrueGap(FakeRace r, AiDuelRecord d) =>
            r.Crossings.TryGetValue((d.Attacker, d.Lap - 1), out var a) && r.Crossings.TryGetValue((d.Defender, d.Lap - 1), out var b)
                ? a - b : double.NaN;
        var invented = allDuels.Where(x => x.Duel.GapBefore >= 0.15 && !(TrueGap(x.Race, x.Duel) is > 0 and <= 1.15)).ToList();
        var offTimes = allDuels.Where(x => truth.FirstOrDefault(t => t.Race == x.Race && t.A == x.Duel.Attacker && t.D == x.Duel.Defender
                                                                    && t.Lap == x.Duel.Lap) is var t && t.A != null
                                           && (Math.Abs(t.ALap - x.Duel.AttackerLapTime) > 0.15 || Math.Abs(t.DLap - x.Duel.DefenderLapTime) > 0.15))
            .ToList();
        Check(invented.Count == 0 && offTimes.Count == 0 && allDuels.All(x => x.Duel.Lap >= 2),
            $"and nothing else ({allDuels.Count} logged): no duel that was not one, lap times right to a frame, none on the first lap",
            string.Join("; ", invented.Concat(offTimes).Take(4).Select(x => $"{x.Duel.Attacker} on {x.Duel.Defender} lap {x.Duel.Lap} gap {x.Duel.GapBefore:F2}")));
        var everyDuel = allDuels.Select(x => x.Duel).ToList();
        Check(everyDuel.Where(d => byName.ContainsKey(d.Attacker)).All(d => d.AttackerSkills != null
                  && Math.Abs(d.AttackerSkills["aggression"] - byName[d.Attacker].Aggression) < 0.0001f && !d.AttackerIsPlayer)
              && everyDuel.Where(d => byName.ContainsKey(d.Defender)).All(d => d.DefenderSkills != null
                  && Math.Abs(d.DefenderSkills["defending"] - byName[d.Defender].Defending) < 0.0001f && !d.DefenderIsPlayer)
              && everyDuel.Where(d => d.Attacker == FakeRace.Player).All(d => d.AttackerIsPlayer && d.AttackerSkills == null)
              && everyDuel.Where(d => d.Defender == FakeRace.Player).All(d => d.DefenderIsPlayer && d.DefenderSkills == null),
            "with the aggression and defending of both AI files, and the player marked as himself without skills");

        // Through the database and the report: does it find the lap time per race skill the race was made with?
        var store = new PitCrewSharp.Services.LocalTelemetryStore();
        var dataDir = Path.Combine(dir, "data");
        Check(store.Initialize(dataDir), "a fresh local database gets the ai_laps table");
        foreach (var r in records) store.SaveAiLap(r);
        foreach (var d in duels) store.SaveAiDuel(d);
        store.Dispose();
        var output = new StringWriter();
        var console = Console.Out;
        Console.SetOut(output);
        AiLapReport.Run(Path.Combine(dataDir, "telemetry.db"));
        Console.SetOut(console);
        var text = output.ToString();
        var slope = System.Text.RegularExpressions.Regex.Match(text, @"lap time ([+-][0-9.]+) % per \+0\.1 race skill \(R² ([0-9.]+)\)");
        var implied = System.Text.RegularExpressions.Regex.Match(text, @"a skill of ([0-9.]+)");
        bool slopeOk = slope.Success && Math.Abs(double.Parse(slope.Groups[1].Value) - FakeRace.PercentPerTenth) < 0.15
                       && double.Parse(slope.Groups[2].Value) > 0.8;
        Check(slopeOk, $"the report finds {FakeRace.PercentPerTenth:+0.00;-0.00} % lap time per +0.1 race skill back from the logged laps",
            slope.Success ? slope.Value : text);
        Check(implied.Success && Math.Abs(double.Parse(implied.Groups[1].Value) - FakeRace.PlayerSkill) < 0.03,
            $"and puts the player, who drove like a {FakeRace.PlayerSkill:F2}, at that skill", implied.Success ? implied.Value : "no player line");
        var duelLine = System.Text.RegularExpressions.Regex.Match(text, @"Duel laps: ([0-9]+) in");
        Check(duelLine.Success && int.Parse(duelLine.Groups[1].Value) == duels.Count,
            "the duel laps go through the database into the report", duelLine.Success ? duelLine.Value : text[^Math.Min(400, text.Length)..]);
    }
    finally
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(dir, true); } catch (IOException) { }
    }
}

Console.WriteLine();
Console.WriteLine($"{passed} passed, {failed} failed");
if (checksOnly) return failed > 0 ? 1 : 0;

// ── Reports ──
Console.WriteLine();
Console.WriteLine($"== Report 1: one season of 10 rounds, a player of a fixed level ({runs} seasons a case, race spread {sigma})");
Console.WriteLine("   true   slider | level err after R1  R3   R5   R10 | avg place R6-10 | wins R6-10 | title  top 3");
foreach (int level in new[] { 1, 5, 10 })
    foreach (double skill in new[] { 0.05, 0.2, 0.35, 0.5, 0.65, 0.8, 0.95 })
    {
        var rng = new Random(seed * 1000 + level * 100 + (int)(skill * 100));
        var err = new double[11];
        double place = 0, wins = 0, titles = 0, top3 = 0;
        for (int r = 0; r < runs; r++)
        {
            var engine = Sim.NewSeason(Gt3, 23, level, 10, rng);
            for (int round = 1; round <= 10; round++)
            {
                var race = Sim.RunRace(engine.BuildGameField(level, gt3Liveries, out _), skill, rng, sigma);
                engine.ProcessRaceResults(engine.MatchResults(race.Cars), new RaceResult { FinishingPosition = race.PlayerPosition });
                err[round] += Math.Abs(engine.Player.Rating - skill);
                if (round > 5) { place += race.PlayerPosition; if (race.PlayerPosition == 1) wins++; }
            }
            int pos = Career.PlayerPosition(engine);
            if (pos == 1) titles++;
            if (pos <= 3) top3++;
        }
        Console.WriteLine($"   {skill,4:F2}   {level,4}   |        {err[1] / runs,6:F3} {err[3] / runs,5:F3} {err[5] / runs,5:F3} {err[10] / runs,5:F3}"
                          + $" | {place / (runs * 5),8:F1}        | {wins / (runs * 5),6:P0}     | {titles / runs,5:P0} {top3 / runs,5:P0}");
    }

Console.WriteLine();
Console.WriteLine("== Report 2: a player who improves from 0.30 to 0.60 over the season");
{
    var rng = new Random(seed + 77);
    var rating = new double[11];
    var place = new double[11];
    for (int r = 0; r < runs; r++)
    {
        var engine = Sim.NewSeason(Gt3, 23, 3, 10, rng);
        for (int round = 1; round <= 10; round++)
        {
            double skill = 0.30 + 0.30 * (round - 1) / 9.0;
            var race = Sim.RunRace(engine.BuildGameField(3, gt3Liveries, out _), skill, rng, sigma);
            engine.ProcessRaceResults(engine.MatchResults(race.Cars), new RaceResult { FinishingPosition = race.PlayerPosition });
            rating[round] += engine.Player.Rating;
            place[round] += race.PlayerPosition;
        }
    }
    Console.WriteLine("   round  true   rating  avg place");
    for (int round = 1; round <= 10; round++)
        Console.WriteLine($"   {round,4}   {0.30 + 0.30 * (round - 1) / 9.0,5:F2}  {rating[round] / runs,6:F3}  {place[round] / runs,6:F1}");
}

Console.WriteLine();
int careers = Math.Max(20, runs / 3);
Console.WriteLine($"== Report 3: careers, {careers} a case, at most 40 seasons (the player's level stays the same; every step at its own level)");
Console.WriteLine("   true  | done  seasons to finish (median) | promoted per season, step 1..11");
foreach (double skill in new[] { 0.05, 0.2, 0.4, 0.6, 0.8, 0.95 })
{
    var rng = new Random(seed * 7 + (int)(skill * 100));
    int done = 0;
    var seasonsToFinish = new List<int>();
    var tries = new int[Career.Ladder.Count];
    var ups = new int[Career.Ladder.Count];
    for (int c = 0; c < careers; c++)
    {
        var state = new CareerState { Active = true };
        for (int season = 0; season < 40 && !state.Completed; season++)
        {
            var plan = Career.PlanSeason(state, f => LiveryDatabase.GetLiveries(f).Count, TrackDatabase.All, 30, rng, out _);
            if (plan == null) break;
            var liveries = LiveryDatabase.GetLiveries(plan.Class.FileName);
            var engine = new ChampionshipEngine(plan.Class.FileName,
                ChampionshipEngine.GenerateField("en", plan.FieldSize, plan.Level, rng), rng) { Calendar = Sim.Calendar(plan.Calendar) };
            Career.BeginSeason(state, engine, Guid.NewGuid().ToString("N"), plan.Class.FileName, plan.Level);
            int step = state.Step;
            while (!engine.IsFinished)
            {
                var race = Sim.RunRace(engine.BuildGameField(plan.Level, liveries, out _), skill, rng, sigma);
                engine.ProcessRaceResults(engine.MatchResults(race.Cars), new RaceResult { FinishingPosition = race.PlayerPosition });
            }
            var outcome = Career.CloseSeason(state, engine);
            tries[step]++;
            if (outcome != CareerOutcome.Stayed) ups[step]++;
        }
        if (state.Completed) { done++; seasonsToFinish.Add(state.Season); }
    }
    seasonsToFinish.Sort();
    string median = seasonsToFinish.Count > 0 ? seasonsToFinish[seasonsToFinish.Count / 2].ToString() : "-";
    string perStep = string.Join(" ", Enumerable.Range(0, Career.Ladder.Count)
        .Select(i => tries[i] == 0 ? "  -" : $"{100 * ups[i] / tries[i],3}"));
    Console.WriteLine($"   {skill,4:F2}  | {done * 100 / careers,3}%  {median,6}                     | {perStep}");
}

return failed > 0 ? 1 : 0;

/// <summary>The pieces the app does with its buttons and AMS2, done here without either.</summary>
static class Sim
{
    public const string PlayerName = "Sim Player";

    /// <summary>A championship as the tab generates it: the roster's first drivers at this level, a calendar of n rounds.</summary>
    public static ChampionshipEngine NewSeason(string vehicleClass, int drivers, int level, int rounds, Random rng) =>
        new(vehicleClass, ChampionshipEngine.GenerateField("en", drivers, level, rng), rng)
        {
            Calendar = CalendarGenerator.Fill(Array.Empty<SeasonRound>(), rounds, rng),
        };

    public static List<SeasonRound> Calendar(IEnumerable<TrackVariation> tracks) =>
        tracks.Select((t, i) => new SeasonRound { RoundNumber = i + 1, TrackKey = t.Key, TrackSource = RoundTrackSource.Chosen }).ToList();

    public sealed record Race(List<(string Name, int Position, bool Dnf)> Cars, int PlayerPosition);

    /// <summary>
    /// The stand-in for AMS2: pace is race skill plus a normal race-day spread; the AI falls out the more often the lower its
    /// avoidance of mistakes (1% to 6%). Retired cars are classified behind the finishers, as AMS2 does. The player finishes.
    /// </summary>
    public static Race RunRace(IReadOnlyList<Driver> grid, double playerSkill, Random rng, double sigma)
    {
        var cars = grid.Select(d => (d.Name, Pace: d.RaceSkill + Gauss(rng) * sigma,
                Dnf: rng.NextDouble() < 0.01 + 0.05 * (1 - d.AvoidanceOfMistakes)))
            .Append((Name: PlayerName, Pace: playerSkill + Gauss(rng) * sigma, Dnf: false))
            .OrderBy(c => c.Dnf).ThenByDescending(c => c.Pace)
            .Select((c, i) => (c.Name, Position: i + 1, c.Dnf))
            .ToList();
        int player = cars.First(c => c.Name == PlayerName).Position;
        return new Race(cars, player);
    }

    private static double Gauss(Random rng)
    {
        double u1 = 1.0 - rng.NextDouble(), u2 = 1.0 - rng.NextDouble();
        return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Sin(2.0 * Math.PI * u2);
    }
}

/// <summary>
/// A race as AMS2's shared memory shows it, made up: the AI of a field spread around a 4 km lap, each with a lap time that
/// follows its race skill (<see cref="PercentPerTenth"/> per 0.1, plus a tenth of noise), a car from another class's file,
/// and the player. Made to trip the logger: the odd cars show their lap time a frame after the lap counter moves, car 3
/// never shows its third lap's time, car 4 goes through the pits at the end of lap 3, car 6 cuts on lap 2.
/// </summary>
sealed class FakeRace
{
    public const double Dt = 0.1;
    public const float Length = 4000f;
    public const int Laps = 8;
    public const double PercentPerTenth = -1.0;
    public const double PlayerSkill = 0.55;
    public const string Player = "Sim Player";

    public sealed record TrueLap(string Name, int Lap, float Time, bool Invalid, bool Pit, bool Dropped);
    public List<TrueLap> Truth { get; } = new();
    /// <summary>When each car crossed the line completing each lap, to the millisecond (s since the start).</summary>
    public Dictionary<(string Name, int Lap), double> Crossings { get; } = new();
    public bool Done => _cars.All(c => c.Laps >= Laps);

    private sealed class Car
    {
        public string Name = "";
        public int Index;
        public double Skill, Dist, LapStart, LapTime;
        public int Laps;
        public float Shown;
        public float? ShowNext;
        public bool Invalid, Pit, PitNow;
    }

    private readonly List<Car> _cars = new();
    private readonly string _class;
    private readonly Random _rng;
    private double _now;
    private int _ticks;

    /// <param name="spread">The share of the lap the field starts spread over (1: all of it; less: bunched, more duels).</param>
    public FakeRace(IReadOnlyList<Driver> field, string otherClassDriver, string className, Random rng, double spread = 1.0)
    {
        _class = className;
        _rng = rng;
        var cars = field.Select(d => (Name: d.Name, Skill: (double)d.RaceSkill))
            .Append((Name: otherClassDriver, Skill: 0.5)).Append((Name: Player, Skill: PlayerSkill)).ToList();
        for (int i = 0; i < cars.Count; i++)
            _cars.Add(new Car { Name = cars[i].Name, Index = i, Skill = cars[i].Skill, Dist = i * Length * spread / cars.Count,
                                LapTime = LapTimeFor(cars[i].Skill) });
    }

    private double LapTimeFor(double skill) =>
        100.0 * (1 + PercentPerTenth / 100 * (skill - 0.5) * 10) + (_rng.NextDouble() - 0.5) * 0.2;

    public TelemetryData Step()
    {
        _ticks++;
        _now += Dt;
        foreach (var c in _cars)
        {
            if (c.ShowNext is float shown) { c.Shown = shown; c.ShowNext = null; }
            if (c.Laps >= Laps) { c.PitNow = false; continue; }   // finished: parked
            c.PitNow = c.Index == 4 && c.Laps == 2 && c.Dist > Length * 0.8;
            c.Pit |= c.PitNow;
            if (c.Index == 6 && c.Laps == 1 && c.Dist > Length / 2) c.Invalid = true;
            double speed = Length / c.LapTime;
            double before = c.Dist;
            c.Dist += speed * Dt;
            if (c.Dist < Length) continue;

            // The moment it crossed the line, between two frames: lap times in milliseconds, as the game has them
            double crossed = _now - Dt + (Length - before) / speed;
            c.Dist -= Length;
            float time = (float)Math.Round(crossed - c.LapStart, 3);
            int lap = ++c.Laps;
            // Car 3 never shows its third lap's time; and a lap as fast as the one before to the millisecond shows no change,
            // so the log cannot tell it from the old time either (about one lap in a thousand in a real race)
            bool dropped = (c.Index == 3 && lap == 3) || Math.Abs(time - (c.ShowNext ?? c.Shown)) < 0.0005f;
            Truth.Add(new TrueLap(c.Name, lap, time, c.Invalid, c.Pit, dropped));
            Crossings[(c.Name, lap)] = crossed;
            if (!dropped)
            {
                if (c.Index % 2 == 1) c.ShowNext = time;
                else c.Shown = time;
            }
            c.LapStart = crossed;
            c.Invalid = false;
            c.Pit = c.PitNow;   // crossing the line in the pit lane: the next lap is an out-lap
            c.LapTime = LapTimeFor(c.Skill);
        }

        var order = _cars.OrderByDescending(c => c.Laps).ThenByDescending(c => c.Dist).ToList();
        var participants = order.Select((c, i) => new ParticipantData
        {
            IsActive = true,
            Name = c.Name,
            CarClass = _class,
            CarName = "Sim car",
            CurrentLapDistance = (float)c.Dist,
            Speed = c.Laps >= Laps ? 0f : (float)(Length / c.LapTime),
            LapsCompleted = c.Laps,
            LastLapTime = c.Shown,
            PitMode = c.PitNow ? PitMode.InPit : PitMode.None,
            LapInvalidated = c.Invalid,
            RacePosition = i + 1,
            RaceState = _ticks == 1 ? RaceState.NotStarted : c.Laps >= Laps ? RaceState.Finished : RaceState.Racing,
        }).ToArray();
        return new TelemetryData
        {
            GameState = GameState.IngamePlaying,
            SessionState = SessionState.Race,
            TrackName = "Sim Ring",
            TrackVariation = "GP",
            TrackLength = Length,
            PlayerName = Player,
            Position = participants.First(p => p.Name == Player).RacePosition,
            Participants = participants,
        };
    }
}

/// <summary>
/// What the AI lap log (table ai_laps in the local database) says so far. Per session and class: the AI drivers' clean laps
/// (no lap 1, no pit lap, valid, watched whole, little traffic), each driver's median against the session's, and how that
/// follows the race skill AMS2 was given (qualifying skill in qualifying). Within one session the track, the car, the weather
/// and AMS2's own opponent slider are the same for everyone, so only the skills differ.
/// </summary>
static class AiLapReport
{
    public static int Run(string? dbArg)
    {
        string? db = dbArg ?? FindDb();
        if (db == null || !File.Exists(db))
        {
            Console.WriteLine("No local database found (pass --db)");
            return 2;
        }
        using var conn = new SqliteConnection($"Data Source={db};Mode=ReadOnly");
        conn.Open();
        using (var check = conn.CreateCommand())
        {
            check.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'ai_laps'";
            if (Convert.ToInt32(check.ExecuteScalar()) == 0)
            {
                Console.WriteLine($"{db}: no ai_laps table yet. Drive an AMS2 session with AI from a custom AI file using this build.");
                return 0;
            }
        }

        var laps = new List<Lap>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"SELECT IFNULL(session_id, 0), IFNULL(session_type, ''), IFNULL(track_name, ''), IFNULL(track_variation, ''),
                IFNULL(car_class, ''), driver_name, is_player, lap, lap_time, invalid, pit_lap, seen_whole, IFNULL(traffic, 0),
                race_skill, qualifying_skill, consistency, ai_ambiguous, ai_file, ai_file_written_at, recorded_at FROM ai_laps";
            using var r = cmd.ExecuteReader();
            while (r.Read())
                laps.Add(new Lap(r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5),
                    r.GetInt32(6) == 1, r.GetInt32(7), r.GetDouble(8), r.GetInt32(9) == 1, r.GetInt32(10) == 1, r.GetInt32(11) == 1,
                    r.GetDouble(12), r.IsDBNull(13) ? null : r.GetDouble(13), r.IsDBNull(14) ? null : r.GetDouble(14),
                    r.IsDBNull(15) ? null : r.GetDouble(15), r.GetInt32(16) == 1, r.IsDBNull(17) ? null : r.GetString(17),
                    r.IsDBNull(18) ? null : DateTime.Parse(r.GetString(18), null, DateTimeStyles.RoundtripKind),
                    DateTime.Parse(r.GetString(19), null, DateTimeStyles.RoundtripKind)));
        }

        Console.WriteLine($"{db}");
        Console.WriteLine($"{laps.Count} laps in {laps.Select(l => l.Session).Distinct().Count()} sessions: " +
                          $"{laps.Count(l => l.RaceSkill != null)} of AI with skills, {laps.Count(l => l.Player)} of the player, " +
                          $"{laps.Count(l => !l.Player && l.RaceSkill == null)} of AI in no AI file, {laps.Count(l => l.Ambiguous)} ambiguous");
        int rewritten = laps.GroupBy(l => l.Session)
            .Sum(g => g.Count(l => l.FileWritten > g.Min(x => x.At)));
        if (rewritten > 0)
            Console.WriteLine($"  {rewritten} laps come from an AI file written after the session's first lap: AMS2 may have raced an older file");

        foreach (var g in laps.GroupBy(l => (l.Session, l.Class)).OrderBy(g => g.Key.Session))
        {
            var first = g.First();
            bool quali = first.Type.Contains("Qual", StringComparison.OrdinalIgnoreCase);
            var clean = g.Where(l => !l.Invalid && !l.Pit && l.Whole && l.Number >= 2 && l.Traffic < 0.25 && !l.Ambiguous).ToList();
            var drivers = clean.Where(l => !l.Player && (quali ? l.QualiSkill : l.RaceSkill) != null)
                .GroupBy(l => l.Driver).Where(d => d.Count() >= 2)
                .Select(d => (Name: d.Key, Skill: (quali ? d.First().QualiSkill : d.First().RaceSkill)!.Value,
                    Consistency: d.First().Consistency, Median: PaceCalibration.Median(d.Select(l => l.Time)),
                    Spread: StdDev(d.Select(l => l.Time)), Laps: d.Count()))
                .ToList();
            Console.WriteLine();
            Console.WriteLine($"Session {g.Key.Session} {first.Type}, {first.Track} {first.Variation}, {g.Key.Class}: " +
                              $"{g.Count()} laps, {clean.Count} clean, {drivers.Count} AI with 2+ clean laps");
            if (drivers.Count < 3) continue;

            var line = PaceCalibration.Fit(drivers.Select(d => (d.Skill, d.Median)));
            if (line == null) continue;
            double reference = line.Reference;
            Console.WriteLine($"  median AI lap {reference:F3} s; skills {drivers.Min(d => d.Skill):F3}-{drivers.Max(d => d.Skill):F3}; " +
                              $"lap time {line.Slope / 10:+0.00;-0.00} % per +0.1 {(quali ? "qualifying" : "race")} skill (R² {line.R2:F2})");
            foreach (var d in drivers.OrderBy(d => d.Median))
                Console.WriteLine($"    {d.Name,-26} skill {d.Skill:F3}  median {d.Median,8:F3}  ({(d.Median / reference - 1) * 100,5:+0.00;-0.00} %)" +
                                  $"  spread {d.Spread:F3} s over {d.Laps} laps  consistency {d.Consistency:F3}");
            var me = clean.Where(l => l.Player).Select(l => l.Time).ToList();
            if (me.Count >= 2)
            {
                double myMedian = PaceCalibration.Median(me);
                double my = (myMedian / reference - 1) * 100;
                string implied = line.SkillFor(myMedian) is double skill ? $", on this line that is a skill of {skill:F3}" : "";
                Console.WriteLine($"    {"(player)",-26} median {myMedian,8:F3}  ({my,5:+0.00;-0.00} %) over {me.Count} laps{implied}");
            }
        }
        Duels(conn, laps);
        return 0;
    }

    /// <summary>
    /// The duel laps of the races (ai_duels) and, once there are enough between two AI cars, the pass model through them
    /// (PassCalibration): the advantage is the defender's lap as driven minus the attacker's race pace, his median clean lap
    /// of that race; craft is the attacker's aggression minus the defender's defending. Laps with a pit stop or an invalid
    /// lap in them are left out.
    /// </summary>
    private static void Duels(SqliteConnection conn, List<Lap> laps)
    {
        using (var check = conn.CreateCommand())
        {
            check.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'ai_duels'";
            if (Convert.ToInt32(check.ExecuteScalar()) == 0) return;
        }
        var duels = new List<(int Session, string Attacker, string Defender, bool AttackerPlayer, bool DefenderPlayer, bool Passed,
            double DefenderLap, bool Clean, double? Aggression, double? Defending)>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"SELECT IFNULL(session_id, 0), attacker, defender, attacker_is_player, defender_is_player, passed,
                IFNULL(defender_lap, 0), pit, invalid, attacker_aggression, defender_defending FROM ai_duels";
            using var r = cmd.ExecuteReader();
            while (r.Read())
                duels.Add((r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetInt32(3) == 1, r.GetInt32(4) == 1, r.GetInt32(5) == 1,
                    r.GetDouble(6), r.GetInt32(7) == 0 && r.GetInt32(8) == 0,
                    r.IsDBNull(9) ? null : r.GetDouble(9), r.IsDBNull(10) ? null : r.GetDouble(10)));
        }
        Console.WriteLine();
        Console.WriteLine($"Duel laps: {duels.Count} in {duels.Select(d => d.Session).Distinct().Count()} races, {duels.Count(d => d.Passed)} passes; " +
                          $"the player attacking {duels.Count(d => d.AttackerPlayer)} ({duels.Count(d => d.AttackerPlayer && d.Passed)} passed), " +
                          $"defending {duels.Count(d => d.DefenderPlayer)} ({duels.Count(d => d.DefenderPlayer && !d.Passed)} held)");

        // Each driver's race pace: his median clean lap of that race (the pace line's rule), else of his valid laps
        var pace = laps.GroupBy(l => (l.Session, l.Driver)).ToDictionary(g => g.Key, g =>
        {
            var clean = g.Where(l => !l.Invalid && !l.Pit && l.Number >= 2 && l.Traffic < 0.25).Select(l => l.Time).ToList();
            if (clean.Count < 2) clean = g.Where(l => !l.Invalid && !l.Pit && l.Number >= 2).Select(l => l.Time).ToList();
            return clean.Count > 0 ? PaceCalibration.Median(clean) : double.NaN;
        });
        var rows = duels
            .Where(d => d.Clean && !d.AttackerPlayer && !d.DefenderPlayer && d.Aggression != null && d.Defending != null && d.DefenderLap > 0
                        && pace.TryGetValue((d.Session, d.Attacker), out var p) && !double.IsNaN(p))
            .Select(d => (Advantage: d.DefenderLap - pace[(d.Session, d.Attacker)], Craft: d.Aggression!.Value - d.Defending!.Value, d.Passed))
            .ToList();
        if (PassCalibration.Fit(rows) is { } model)
            Console.WriteLine($"  pass model from {model.Duels} AI duel laps ({model.Passes} passes): log-odds {model.B0:+0.00;-0.00}" +
                              $" {model.B1:+0.00;-0.00} per s a lap of advantage {model.B2:+0.00;-0.00} per aggression - defending;" +
                              $" even at {-model.B0 / model.B1:+0.00;-0.00} s a lap with equal racecraft");
        else
            Console.WriteLine($"  {rows.Count} clean AI duel laps with both files known; the pass model needs {PassCalibration.MinDuels}");
    }

    private sealed record Lap(int Session, string Type, string Track, string Variation, string Class, string Driver, bool Player,
        int Number, double Time, bool Invalid, bool Pit, bool Whole, double Traffic, double? RaceSkill, double? QualiSkill,
        double? Consistency, bool Ambiguous, string? File, DateTime? FileWritten, DateTime At);

    /// <summary>The database of the profile used last: %LocalAppData%\PitCrew\Users\*\Data\telemetry.db.</summary>
    private static string? FindDb()
    {
        var users = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PitCrew", "Users");
        if (!Directory.Exists(users)) return null;
        return Directory.GetDirectories(users)
            .Select(u => Path.Combine(u, "Data", "telemetry.db"))
            .Where(File.Exists)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
    }

    private static double StdDev(IEnumerable<double> values)
    {
        var v = values.ToList();
        if (v.Count < 2) return 0;
        double m = v.Average();
        return Math.Sqrt(v.Sum(x => (x - m) * (x - m)) / (v.Count - 1));
    }
}
