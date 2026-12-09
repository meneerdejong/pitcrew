using System.Text.Json;

namespace PitCrewSharp.Core.Championship
{
    /// <summary>
    /// Career mode (0.8.4, the user's request of 7 October 2026): start in the slowest karts against the weakest AI and work
    /// up through cars and tracks. A career is a row of ordinary championships, one season per step of the ladder
    /// (career_ladder.json). Every step has its own AI level (base_level) and the field stays at it all season
    /// (<see cref="ChampionshipEngine.FixedLevel"/>): the player moves up by being fast enough for it. Until 22 October 2026
    /// the field followed the player within a season and started at his rating the next, so he ended mid-field every season
    /// whatever his speed, and no career in tools/champ-sim was finished in 40 seasons.
    /// </summary>
    public sealed record CareerStep(string Key, int BaseLevel, int Rounds, bool Kart, IReadOnlyList<string> Classes);

    /// <summary>One finished career season.</summary>
    public sealed class CareerSeason
    {
        public int Step { get; set; }
        public string StepKey { get; set; } = "";
        public string ClassName { get; set; } = "";
        public string SeasonId { get; set; } = "";
        public int Position { get; set; }
        public int Points { get; set; }
        public int Wins { get; set; }
        public int FieldSize { get; set; }
        public bool Promoted { get; set; }
    }

    /// <summary>Where a player's career stands; saved as career.json in the profile folder.</summary>
    public sealed class CareerState
    {
        public int SchemaVersion { get; set; } = 1;
        public bool Active { get; set; }
        public int Step { get; set; }
        public int Season { get; set; }
        /// <summary>The championship season (_champSeasonId) that belongs to the career's current season; empty between seasons.</summary>
        public string CurrentSeasonId { get; set; } = "";
        public string CurrentClass { get; set; } = "";
        /// <summary>Finished: the last step was won. The career stays readable.</summary>
        public bool Completed { get; set; }
        /// <summary>The player's level (PlayerProfile.Rating) at the end of the last season: the next field starts there.</summary>
        public float PlayerRating { get; set; }
        public int RatedRaces { get; set; }
        public List<CareerSeason> History { get; set; } = new();

        public static CareerState? Load(string path)
        {
            try
            {
                return File.Exists(path) ? JsonSerializer.Deserialize<CareerState>(File.ReadAllText(path)) : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        public void Save(string path)
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temp, path, overwrite: true);
        }
    }

    public enum CareerOutcome { Promoted, Stayed, Completed }

    /// <summary>What the next season of a career will be: the class, the calendar, how many AI and at what level.</summary>
    public sealed record CareerSeasonPlan(CareerStep Step, VehicleClass Class, List<TrackVariation> Calendar, int FieldSize, int Level);

    /// <summary>Why no season could be planned.</summary>
    public enum CareerPlanProblem { None, NoClass, NoTracks }

    public static class Career
    {
        /// <summary>Tracks for karts: AMS2's kart circuits (a kart on a Grand Prix track is no race).</summary>
        private static readonly string[] KartTrackPrefixes =
            { "GranjaVianaKart", "InterlagosKart", "LondrinaKart", "Ortona", "Speedland", "Buskerud" };

        public static bool IsKartTrack(string key) =>
            KartTrackPrefixes.Any(p => key.StartsWith(p, StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// Not for a circuit season: rallycross and dirt (Tykki, Ascurra, "_RX", "_DIRT"), ovals, and the stadium-truck
        /// layouts ("_STT", grid 20). A simulated career put a Lancer Cup season on Tykki RX, a grid of 8.
        /// </summary>
        public static bool IsSpecialTrack(string key) =>
            key.EndsWith("_RX", StringComparison.OrdinalIgnoreCase) || key.EndsWith("_STT", StringComparison.OrdinalIgnoreCase)
            || key.Contains("DIRT", StringComparison.OrdinalIgnoreCase) || key.Contains("OVAL", StringComparison.OrdinalIgnoreCase)
            || key.StartsWith("Tykki", StringComparison.OrdinalIgnoreCase) || key.StartsWith("Ascurra", StringComparison.OrdinalIgnoreCase);

        private static readonly Lazy<(int Promote, List<CareerStep> Steps)> Data = new(LoadLadder);

        public static IReadOnlyList<CareerStep> Ladder => Data.Value.Steps;

        /// <summary>Championship positions that go up a step.</summary>
        public static int PromotionPlaces => Data.Value.Promote;

        private static (int, List<CareerStep>) LoadLadder()
        {
            using var stream = typeof(Career).Assembly.GetManifestResourceStream("PitCrew.Core.career_ladder.json")
                               ?? throw new InvalidOperationException("career_ladder.json is not in PitCrew.Core");
            using var doc = JsonDocument.Parse(stream);
            var root = doc.RootElement;
            var steps = root.GetProperty("steps").EnumerateArray().Select(s => new CareerStep(
                s.GetProperty("key").GetString() ?? "",
                s.GetProperty("base_level").GetInt32(),
                s.GetProperty("rounds").GetInt32(),
                s.GetProperty("kart").GetBoolean(),
                s.GetProperty("classes").EnumerateArray().Select(c => c.GetString() ?? "").ToList())).ToList();
            return (root.TryGetProperty("promote", out var p) ? p.GetInt32() : 3, steps);
        }

        /// <summary>
        /// The class for a season of a step: one AMS2 knows cars for (liveries), at random; the class driven last season of
        /// the same step is avoided when there is a choice. Null when none of the step's classes has liveries.
        /// </summary>
        public static VehicleClass? PickClass(CareerStep step, string? previous, Func<string, int> liveryCount, Random rng)
        {
            var usable = step.Classes
                .Select(VehicleClasses.FindByFileName)
                .Where(c => c != null && liveryCount(c.FileName) > 0)
                .Cast<VehicleClass>()
                .ToList();
            if (usable.Count == 0) return null;
            var fresh = usable.Where(c => c.FileName != previous).ToList();
            var pool = fresh.Count > 0 ? fresh : usable;
            return pool[rng.Next(pool.Count)];
        }

        /// <summary>The AI level of a season of this step: the step's own, whatever the player's rating.</summary>
        public static int SeasonLevel(CareerStep step) =>
            Math.Clamp(step.BaseLevel, DifficultyMapper.MinLevel, DifficultyMapper.MaxLevel);

        /// <summary>A calendar for the step: kart tracks for karts, other circuits for cars; no layout twice where possible.</summary>
        public static List<TrackVariation> PlanCalendar(CareerStep step, IEnumerable<TrackVariation> tracks, Random rng)
        {
            var pool = tracks.Where(t => IsKartTrack(t.Key) == step.Kart && !IsSpecialTrack(t.Key)).ToList();
            if (pool.Count == 0) return new List<TrackVariation>();
            // One layout per venue first ("Ortona1".."Ortona4" are one place), then the others
            var byVenue = pool.GroupBy(t => Venue(t.Key)).OrderBy(_ => rng.Next()).ToList();
            var order = new List<TrackVariation>();
            for (int layer = 0; order.Count < pool.Count; layer++)
                foreach (var venue in byVenue)
                {
                    var layouts = venue.OrderBy(_ => rng.Next()).ToList();
                    if (layer < layouts.Count) order.Add(layouts[layer]);
                }
            return Enumerable.Range(0, step.Rounds).Select(i => order[i % order.Count]).ToList();
        }

        private static string Venue(string key) => new string(key.TakeWhile(char.IsLetter).ToArray()).ToLowerInvariant();

        /// <summary>How many AI drivers fit: the class's cars, every grid of the calendar (one place is the player's), the roster.</summary>
        public static int FieldSize(int liveries, IEnumerable<TrackVariation> calendar, int roster)
        {
            int grid = calendar.Select(t => t.GridSize).DefaultIfEmpty(24).Min();
            return Math.Max(2, Math.Min(Math.Min(liveries, grid - 1), Math.Min(roster, 24)));
        }

        /// <summary>The player's place in the standings: points, then wins (as the championship orders its drivers).</summary>
        public static int PlayerPosition(ChampionshipEngine engine) =>
            1 + engine.Drivers.Count(d => d.ChampionshipPoints > engine.Player.ChampionshipPoints
                                          || (d.ChampionshipPoints == engine.Player.ChampionshipPoints && d.RaceWins > engine.Player.Wins));

        /// <summary>
        /// The next season of the career's step: a class of the step (another than last season's when there is a choice), a
        /// calendar of fitting tracks, a field that fits the cars and grids, the AI at the step's level. Null, with the reason,
        /// when the step has no usable class or no tracks.
        /// </summary>
        public static CareerSeasonPlan? PlanSeason(CareerState state, Func<string, int> liveryCount,
            IEnumerable<TrackVariation> tracks, int roster, Random rng, out CareerPlanProblem problem)
        {
            var step = Ladder[Math.Clamp(state.Step, 0, Ladder.Count - 1)];
            var previous = state.History.LastOrDefault(h => h.Step == state.Step)?.ClassName;
            var vehicleClass = PickClass(step, previous, liveryCount, rng);
            if (vehicleClass == null)
            {
                problem = CareerPlanProblem.NoClass;
                return null;
            }
            var calendar = PlanCalendar(step, tracks, rng);
            if (calendar.Count == 0)
            {
                problem = CareerPlanProblem.NoTracks;
                return null;
            }
            int field = FieldSize(liveryCount(vehicleClass.FileName), calendar, roster);
            int level = SeasonLevel(step);
            problem = CareerPlanProblem.None;
            return new CareerSeasonPlan(step, vehicleClass, calendar, field, level);
        }

        /// <summary>A generated championship becomes the career's season: its field stays at the step's level all season, the
        /// player's rating goes along from season to season (for his profile; it no longer moves the field), and the season is
        /// counted.</summary>
        public static void BeginSeason(CareerState state, ChampionshipEngine engine, string seasonId, string classFileName, int level)
        {
            engine.FixedLevel = level;
            if (state.RatedRaces > 0)
            {
                engine.Player.Rating = state.PlayerRating;
                engine.Player.RatedRaces = state.RatedRaces;
            }
            state.Season++;
            state.CurrentSeasonId = seasonId;
            state.CurrentClass = classFileName;
        }

        /// <summary>The last round is driven: the player's level is kept for the next season, then <see cref="FinishSeason"/>.</summary>
        public static CareerOutcome CloseSeason(CareerState state, ChampionshipEngine engine)
        {
            if (engine.Player.HasRating)
            {
                state.PlayerRating = engine.Player.Rating;
                state.RatedRaces = engine.Player.RatedRaces;
            }
            return FinishSeason(state, engine);
        }

        /// <summary>
        /// Close a finished season: record it and move up a step when the player finished in the promotion places. Winning
        /// the last step completes the career.
        /// </summary>
        public static CareerOutcome FinishSeason(CareerState state, ChampionshipEngine engine)
        {
            int position = PlayerPosition(engine);
            bool promoted = position <= PromotionPlaces;
            var step = Ladder[Math.Clamp(state.Step, 0, Ladder.Count - 1)];
            state.History.Add(new CareerSeason
            {
                Step = state.Step,
                StepKey = step.Key,
                ClassName = engine.VehicleClassName,
                SeasonId = state.CurrentSeasonId,
                Position = position,
                Points = engine.Player.ChampionshipPoints,
                Wins = engine.Player.Wins,
                FieldSize = engine.Drivers.Count + 1,
                Promoted = promoted,
            });
            state.CurrentSeasonId = "";

            if (state.Step >= Ladder.Count - 1 && position == 1)
            {
                state.Completed = true;
                return CareerOutcome.Completed;
            }
            if (promoted && state.Step < Ladder.Count - 1)
            {
                state.Step++;
                return CareerOutcome.Promoted;
            }
            return CareerOutcome.Stayed;
        }
    }
}
