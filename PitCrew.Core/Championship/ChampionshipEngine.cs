using System;
using System.Collections.Generic;
using System.Linq;

namespace PitCrewSharp.Core.Championship
{
    /// <summary>
    /// Houdt een seizoen bij voor één AMS2-voertuigklasse: verwerkt race-uitslagen (punten,
    /// vorm, moraal) en genereert bij export een "dynamische" custom_ai_drivers.xml waarin
    /// race_skill/qualifying_skill/aggression/defending/consistency/avoidance_of_mistakes/
    /// avoidance_of_forced_mistakes licht variëren op basis van de actuele vorm van elke coureur.
    ///
    /// Dit is een 1-op-1 C#-poort van de logica uit de eerdere C++-prototype
    /// (championship_engine.h/.cpp): zelfde puntensysteem, zelfde vorm/moraal-formules.
    /// </summary>
    public class ChampionshipEngine
    {
        // Standaard F1-stijl puntensysteem voor de top 10.
        private static readonly int[] PointSystem = { 25, 18, 15, 12, 10, 8, 6, 4, 2, 1 };

        /// <summary>Wat een eindklassering oplevert; 0 buiten de punten of bij uitvallen.</summary>
        public static int PointsFor(int finishingPosition) =>
            finishingPosition >= 1 && finishingPosition <= PointSystem.Length
                ? PointSystem[finishingPosition - 1]
                : 0;

        // ---- Afstemknoppen voor hoe hard het veld beweegt ------------------------------------
        // Blijvende groei/krimp per race, per resultaat. Deze bepalen hoe snel individuele
        // coureurs uit elkaar groeien; bewust fors genoeg om over een seizoen zichtbaar te zijn.
        private const float GrowthWin      =  0.0200f;
        private const float GrowthPodium   =  0.0120f;
        private const float GrowthPoints   =  0.0060f;
        private const float GrowthMidfield = -0.0030f;
        private const float GrowthBack     = -0.0080f;
        private const float GrowthDnf      = -0.0120f;

        /// <summary>Welk deel van het gat tussen het veldgemiddelde en het spelerniveau elke race
        /// wordt gedicht. 0.5 = halveer het verschil per race: binnen een paar races zit het veld
        /// om de speler heen, zonder dat één uitslag alles omgooit.</summary>
        private const float CalibrationStrength = 0.8f;   // 0.5 until 8 October: too slow in a career season

        /// <summary>Halve breedte van de band waarbinnen het veld rond het spelerniveau wordt
        /// gehouden bij export. Klein genoeg voor close racing, groot genoeg dat niet elke race
        /// dezelfde coureur wint.</summary>
        public const float FieldSpread = 0.045f;

        private readonly Random _random;

        public string VehicleClassName { get; private set; }
        public int CurrentRound { get; private set; } = 1;

        // Following a driver is done in the Paddock: every AI driver of a season pushed to the server has an account, his
        // race news is posted there under his own name, and the Paddock's follow button follows him (server relationships).
        // The local list of followed drivers from before that was never filled and is gone (17 October 2026).
        public List<Driver> Drivers { get; private set; } = new();

        /// <summary>Optionele planning per ronde (baan/ronden/weer) — puur informatief, zie
        /// <see cref="SeasonRound"/>. Leeg tenzij expliciet gevuld via <see cref="CalendarGenerator"/>
        /// of handmatige invoer.</summary>
        public List<SeasonRound> Calendar { get; set; } = new();

        /// <summary>Het verhaal achter het seizoen: één bericht per coureur (en de speler) per
        /// verwerkte race, chronologisch. Zie <see cref="DriverFeedGenerator"/>.</summary>
        public List<DriverFeedEntry> Feed { get; set; } = new();

        /// <summary>
        /// A field that stays at one level all season: set, the field no longer moves towards the player and what goes to the
        /// game stays in this level's band (<see cref="DifficultyMapper.GetBand"/>), whatever the player does. A career season
        /// (since 22 October 2026): with the field following the player he ended mid-field in every season, the top 3 that
        /// moves up was luck, and tools/champ-sim found no career finished in 40 seasons at any level. Null (a free
        /// championship): the field follows the player, as before.
        /// </summary>
        public int? FixedLevel { get; set; }

        /// <summary>De speler zelf, beoordeeld op dezelfde schaal als de AI. Stuurt de
        /// kalibratie van het veld (zie <see cref="CalibrateFieldToPlayer"/>).</summary>
        public PlayerProfile Player { get; set; } = new();

        /// <summary>Saldo, inzetten en gevolgde coureurs van de wedder. Inzetten worden
        /// automatisch afgerekend zodra de bijbehorende ronde verwerkt is.</summary>

        /// <summary>De planning voor de huidige ronde, of null als die nog niet bestaat.</summary>
        public SeasonRound? CurrentRoundPlan => Calendar.FirstOrDefault(r => r.RoundNumber == CurrentRound);

        /// <summary>
        /// Every round on the calendar is driven: the counter stands one past the last round. Nothing is open any more, no
        /// race is matched to it and no book is opened for it (after round 10 of 10 the app kept a betting book "R11" open
        /// and tried every race as round 11, October 2026).
        /// </summary>
        public bool IsFinished => Calendar.Count > 0 && CurrentRound > Calendar.Count;

        /// <summary>
        /// Zet het kampioenschap op de ronde die er werkelijk gereden wordt.
        ///
        /// De speler kiest in het spel zelf welke ronde hij rijdt, en dat hoeft
        /// niet de volgende te zijn die hier openstaat - een eerdere uitslag kan
        /// gemist zijn, of hij pakt de kalender in een andere volgorde op. Dan
        /// hoort de uitslag bij de ronde van dát circuit en niet bij de ronde
        /// waar de teller toevallig staat.
        ///
        /// Alleen naar een ronde die nog open staat: terug naar een verwerkte
        /// ronde zou die uitslag opnieuw tellen. Terug naar een overgeslagen
        /// ronde mag wel (22 October 2026, tools/champ-sim): ronde 2 na ronde 3
        /// rijden telde als ronde 4, en elke uitslag daarna schoof een ronde op
        /// tot het seizoen "af" was met ronde 2 nooit gereden.
        /// </summary>
        public bool AlignToRound(int round)
        {
            if (round == CurrentRound) return false;
            if (Calendar.Count == 0) return AlignForward(round);

            var plan = Calendar.FirstOrDefault(r => r.RoundNumber == round);
            if (plan == null || plan.Completed) return false;

            CurrentRound = round;
            return true;
        }

        private bool AlignForward(int round)
        {
            if (round <= CurrentRound) return false;
            CurrentRound = round;
            return true;
        }

        /// <summary>After a processed round: the first round of the calendar still open, one past the last when all are
        /// driven. Without a calendar simply the next.</summary>
        private int NextOpenRound()
        {
            if (Calendar.Count == 0) return CurrentRound + 1;
            var open = Calendar.Where(r => !r.Completed).Select(r => r.RoundNumber).DefaultIfEmpty(0).Min();
            return open > 0 ? open : Calendar.Max(r => r.RoundNumber) + 1;
        }

        /// <summary>The round on this track that is still open (the first), else the first one on it; null when the calendar
        /// does not have the track. A result belongs to the round of its circuit, not to the one the counter stands on.</summary>
        public static SeasonRound? RoundOnTrack(IEnumerable<SeasonRound> calendar, string trackKey)
        {
            var candidates = calendar
                .Where(r => string.Equals(r.TrackKey, trackKey, StringComparison.OrdinalIgnoreCase))
                .ToList();
            return candidates.FirstOrDefault(r => !r.Completed) ?? candidates.FirstOrDefault();
        }

        /// <summary>A new field: the first <paramref name="count"/> drivers of the roster in this language, with fresh skills in
        /// the band of the level.</summary>
        public static List<Driver> GenerateField(string? language, int count, int level, Random rng)
        {
            var drivers = SeedData.GetInitialDrivers(language).Take(count).ToList();
            foreach (var d in drivers)
                DifficultyMapper.RandomizeSkills(d, level, rng);
            return drivers;
        }

        /// <summary>A name as it is compared with the game's: letters and digits only, lower case. PitCrew wrote the names
        /// into the custom AI file itself, so AMS2 reports them back; spaces and accents are where they could differ.</summary>
        public static string NameKey(string? name) =>
            new string((name ?? string.Empty).Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();

        /// <summary>The cars of a finished race that are drivers of this field, as results. Who is not in the field (the
        /// player, a human in an online race) is left out.</summary>
        public List<RaceResult> MatchResults(IEnumerable<(string Name, int Position, bool Dnf)> cars)
        {
            var byName = new Dictionary<string, Driver>();
            foreach (var d in Drivers) byName[NameKey(d.Name)] = d;

            var results = new List<RaceResult>();
            foreach (var (name, position, dnf) in cars)
            {
                if (!byName.TryGetValue(NameKey(name), out var driver)) continue;
                results.Add(new RaceResult { DriverId = driver.Id, FinishingPosition = position, Dnf = dnf });
            }
            return results;
        }

        /// <param name="random">The dice for form and the feed; tools/champ-sim passes a seeded one to replay a season.</param>
        public ChampionshipEngine(string vehicleClassName, IEnumerable<Driver> initialDrivers, Random? random = null)
        {
            _random = random ?? new Random();
            VehicleClassName = vehicleClassName;
            StartNewChampionship(vehicleClassName, initialDrivers);
        }

        /// <summary>Reset het seizoen: nieuwe/opgegeven startgrid, ronde 1, verse statistieken,
        /// lege kalender en feed.</summary>
        public void StartNewChampionship(string vehicleClassName, IEnumerable<Driver> initialDrivers)
        {
            VehicleClassName = vehicleClassName;
            CurrentRound = 1;
            Drivers = initialDrivers.Select(d => d.Clone()).ToList();
            Calendar = new List<SeasonRound>();
            Feed = new List<DriverFeedEntry>();
            Player = new PlayerProfile();
        }

        /// <summary>Herstelt een eerder opgeslagen seizoen: neemt ronde, statistieken, kalender
        /// én feed over (geen reset naar ronde 1). De coureurs worden gekloond zodat de engine
        /// z'n eigen exemplaren bezit.</summary>
        public static ChampionshipEngine Restore(string vehicleClassName, int currentRound,
            IEnumerable<Driver> drivers, IEnumerable<SeasonRound>? calendar = null,
            IEnumerable<DriverFeedEntry>? feed = null, PlayerProfile? player = null, Random? random = null)
        {
            var engine = new ChampionshipEngine(vehicleClassName, drivers, random)
            {
                CurrentRound = currentRound,
                Calendar = calendar?.ToList() ?? new List<SeasonRound>(),
                Feed = feed?.ToList() ?? new List<DriverFeedEntry>(),
                Player = player ?? new PlayerProfile()
            };
            return engine;
        }

        /// <summary>
        /// Verwerkt de uitslag van de zojuist gereden race: kent punten toe, werkt moraal,
        /// podiums, overwinningen en DNF-telling bij, laat elke coureur blijvend groeien of
        /// krimpen op basis van z'n resultaat, post een verhaaltje per coureur in de feed,
        /// vinkt de kalenderronde af (indien gepland) en sorteert de stand op punten.
        ///
        /// <param name="playerResult"/> is optioneel: als de menselijke speler meereed (bijv.
        /// opgevangen uit AMS2), wordt daaruit eerst het spelerniveau geschat en vervolgens het
        /// hele veld daarnaartoe geschoven — zo rijdt de AI de volgende race dicht bij jouw
        /// niveau in plaats van dat je eindeloos wint of kansloos bent.
        /// </summary>
        public void ProcessRaceResults(IEnumerable<RaceResult> results, RaceResult? playerResult = null)
        {
            var resultList = results.ToList();
            var round = CurrentRound;
            var trackName = CurrentRoundPlan is { } roundPlan && !string.IsNullOrWhiteSpace(roundPlan.TrackKey)
                ? TrackDatabase.Find(roundPlan.TrackKey)?.Display
                : null;

            // Het veld zoals het aan de start stond — hiertegen wordt de speler beoordeeld,
            // vóór de groei van deze race erbij komt.
            var fieldSkillsAtStart = resultList
                .Select(r => Drivers.FirstOrDefault(d => d.Id == r.DriverId))
                .Where(d => d != null)
                .Select(d => d!.RaceSkill)
                .ToList();

            foreach (var result in resultList)
            {
                var driver = Drivers.FirstOrDefault(d => d.Id == result.DriverId);
                if (driver == null) continue;

                UpdateDriverMoraleAndStats(driver, result);
                ApplySkillProgression(driver, result);
                Feed.Add(DriverFeedGenerator.Build(driver, result, round, trackName, _random));
            }

            if (playerResult != null)
            {
                UpdatePlayerProfile(playerResult, resultList, fieldSkillsAtStart);
                CalibrateFieldToPlayer();
                Feed.Add(DriverFeedGenerator.BuildPlayerPost(playerResult, round, trackName, _random));
            }


            Drivers = Drivers.OrderByDescending(d => d.ChampionshipPoints).ToList();

            if (CurrentRoundPlan is { } plan) plan.Completed = true;

            CurrentRound = NextOpenRound();
        }



        /// <summary>Werkt de spelerstatistieken bij en herschat het spelerniveau aan de hand van
        /// waar de speler landde in de skill-verdeling van het veld. Een DNF telt wel mee voor de
        /// statistieken maar niet voor de rating — uitvallen zegt niets over je tempo.</summary>
        private void UpdatePlayerProfile(RaceResult playerResult, IReadOnlyList<RaceResult> aiResults,
            IReadOnlyList<float> fieldSkillsAtStart)
        {
            Player.Races++;
            Player.FinishHistory.Add(playerResult.Dnf ? 0 : playerResult.FinishingPosition);

            if (playerResult.Dnf)
            {
                Player.DnfCount++;
                return;
            }

            if (playerResult.FinishingPosition is >= 1 and <= 10)
                Player.ChampionshipPoints += PointSystem[playerResult.FinishingPosition - 1];

            if (playerResult.FinishingPosition == 1) Player.Wins++;
            if (playerResult.FinishingPosition <= 3) Player.Podiums++;

            if (fieldSkillsAtStart.Count == 0) return;

            var beaten = PlayerRating.CountBeaten(aiResults, playerResult);
            int streak = Player.FinishHistory.AsEnumerable().Reverse().TakeWhile(p => p == 1).Count();
            Player.LastPlaceStreak = beaten == 0 ? Player.LastPlaceStreak + 1 : 0;
            var implied = PlayerRating.ImpliedSkill(fieldSkillsAtStart, beaten, aiResults.Count, streak, Player.LastPlaceStreak);

            Player.Rating = PlayerRating.Blend(Player.Rating, implied, Player.RatedRaces);
            Player.RatedRaces++;
        }

        /// <summary>Schuift het hele AI-veld naar het spelerniveau toe: het gemiddelde beweegt
        /// per race een deel van het gat dicht, terwijl de onderlinge verschillen tussen coureurs
        /// intact blijven (de veteraan blijft sneller dan de rookie). Dat levert close racing op
        /// zonder dat iedereen even snel wordt.</summary>
        private void CalibrateFieldToPlayer()
        {
            if (FixedLevel != null || !Player.HasRating || Drivers.Count == 0) return;

            var fieldMean = Drivers.Average(d => d.RaceSkill);
            var shift = (Player.Rating - fieldMean) * CalibrationStrength;
            if (Math.Abs(shift) < 1e-5f) return;

            foreach (var driver in Drivers)
                foreach (var f in DriverFields.ProgressionFields)
                    f.SetFloat(driver, f.GetFloat(driver) + shift);
        }

        /// <summary>Blijvende skill-groei/-krimp voor de dynamische skillvelden (niet agressie/
        /// verdedigen — dat zijn persoonlijkheidstrekken). Klein per race, zodat een seizoen
        /// een geloofwaardige, geleidelijke ontwikkeling laat zien i.p.v. wilde uitschieters;
        /// Driver's eigen setters klemmen het resultaat al naar 0.00-1.00.</summary>
        private static void ApplySkillProgression(Driver driver, RaceResult result)
        {
            var delta = ProgressionDelta(result);
            foreach (var f in DriverFields.ProgressionFields)
                f.SetFloat(driver, f.GetFloat(driver) + delta);
        }

        private static float ProgressionDelta(RaceResult result)
        {
            if (result.Dnf) return GrowthDnf;
            return result.FinishingPosition switch
            {
                1 => GrowthWin,
                <= 3 => GrowthPodium,
                <= 10 => GrowthPoints,
                <= 20 => GrowthMidfield,
                _ => GrowthBack,
            };
        }

        private static void UpdateDriverMoraleAndStats(Driver driver, RaceResult result)
        {
            driver.DnfLastRace = result.Dnf;

            if (result.Dnf)
            {
                driver.DnfCount++;
                // DNF verlaagt tijdelijk het vertrouwen.
                driver.CurrentMorale = Math.Max(0.75f, driver.CurrentMorale - 0.15f);
                return;
            }

            if (result.FinishingPosition is >= 1 and <= 10)
            {
                driver.ChampionshipPoints += PointSystem[result.FinishingPosition - 1];
            }

            if (result.FinishingPosition == 1)
            {
                driver.RaceWins++;
                driver.Podiums++;
                driver.CurrentMorale = Math.Min(1.25f, driver.CurrentMorale + 0.10f);
            }
            else if (result.FinishingPosition <= 3)
            {
                driver.Podiums++;
                driver.CurrentMorale = Math.Min(1.20f, driver.CurrentMorale + 0.05f);
            }
            else if (result.FinishingPosition > 20)
            {
                driver.CurrentMorale = Math.Max(0.85f, driver.CurrentMorale - 0.03f);
            }
            else
            {
                // Geleidelijk herstel richting 1.0.
                driver.CurrentMorale += (1.00f - driver.CurrentMorale) * 0.2f;
            }
        }

        /// <summary>
        /// Bouwt een export-snapshot: kloont elke coureur en herberekent de 7 "dynamische"
        /// velden met vorm-ruis (Gaussisch, breedte = Volatility) plus moraal/DNF-modifiers.
        ///
        /// De band waarbinnen geklemd wordt volgt de speler zodra die beoordeeld is: dan ligt
        /// het veld rond <see cref="PlayerProfile.Rating"/> ± <see cref="FieldSpread"/>. Zolang
        /// er nog geen spelerniveau is (de allereerste race) geldt de band van de slider — die
        /// bepaalt dus het startniveau, niet een permanent plafond. Zonder dit zou alle groei en
        /// kalibratie onzichtbaar blijven in het spel, omdat een slider-band maar 0.1 breed is.
        /// </summary>
        public List<Driver> BuildRaceExportSnapshot(int difficultyLevel)
        {
            var (low, high) = ExportBand(difficultyLevel);
            var snapshot = new List<Driver>(Drivers.Count);

            foreach (var driver in Drivers)
            {
                var clone = driver.Clone();

                // Alleen de "dynamische" velden (DriverFields.FormNoiseFields) krijgen vorm-ruis
                // en worden geklemd binnen hun band; al het overige blijft 1-op-1 staan.
                foreach (var f in DriverFields.FormNoiseFields)
                {
                    var (lo, hi) = f.Band == SkillBand.AggressionDefending
                        ? (DifficultyMapper.AggressionDefendingLow, DifficultyMapper.AggressionDefendingHigh)
                        : (low, high);
                    f.SetFloat(clone, CalculateDynamicSkill(driver, f.GetFloat(driver), lo, hi));
                }

                snapshot.Add(clone);
            }

            return snapshot;
        }

        /// <summary>
        /// The field as it goes into the game's custom AI file: the export snapshot (form, morale), cut to the cars the class
        /// has, and every driver on a livery of his own (AMS2 puts one driver in one livery), the same one all season.
        /// </summary>
        public List<Driver> BuildGameField(int difficultyLevel, IReadOnlyList<string> liveries, out int dropped)
        {
            // In the drivers' own order, not the standings': the leader moved into the first livery after every race, and in a
            // class of several makes drivers changed cars between rounds (tools/champ-sim, 22 October 2026)
            var snapshot = BuildRaceExportSnapshot(difficultyLevel).OrderBy(d => d.Id).ToList();
            dropped = Math.Max(0, snapshot.Count - liveries.Count);
            if (dropped > 0) snapshot = snapshot.Take(liveries.Count).ToList();
            for (int i = 0; i < snapshot.Count && liveries.Count > 0; i++)
                snapshot[i].LiveryName = liveries[i % liveries.Count];
            return snapshot;
        }

        /// <summary>De band waarbinnen geëxporteerde skills vallen: rond het spelerniveau zodra
        /// dat bekend is, anders de band van de gekozen moeilijkheidsgraad.</summary>
        public (float Low, float High) ExportBand(int difficultyLevel)
        {
            if (FixedLevel is int fixedLevel) return DifficultyMapper.GetBand(fixedLevel);
            if (!Player.HasRating) return DifficultyMapper.GetBand(difficultyLevel);

            var low = Math.Clamp(Player.Rating - FieldSpread, PlayerRating.MinRating, PlayerRating.MaxRating);
            var high = Math.Clamp(Player.Rating + FieldSpread, PlayerRating.MinRating, PlayerRating.MaxRating);
            return (low, high);
        }

        /// <summary>Hoeveel moraal meetelt in de dagvorm: (moraal - 1) × deze factor.</summary>
        internal const float MoraleInfluence = 0.02f;

        /// <summary>Nasleep van een DNF in de vorige race op de dagvorm.</summary>
        internal const float DnfFormPenalty = -0.035f;

        private float CalculateDynamicSkill(Driver driver, float baseValue, float low, float high)
        {
            var formOffset = (float)NextGaussian(_random, 0.0, driver.Volatility);
            var moraleModifier = (driver.CurrentMorale - 1.0f) * MoraleInfluence;
            var dnfPenalty = driver.DnfLastRace ? DnfFormPenalty : 0.0f;

            return Math.Clamp(baseValue + formOffset + moraleModifier + dnfPenalty, low, high);
        }

        /// <summary>Box-Muller-transformatie: .NET heeft geen ingebouwde Gaussische random.
        /// De quoteringen draaien sinds de verhuizing naar de PitCrew-server op dezelfde
        /// verdeling, maar dan op de reeds geëxporteerde waarden; zie betting_odds.py.</summary>
        internal static double NextGaussian(Random random, double mean, double stdDev)
        {
            if (stdDev <= 0) return mean;

            var u1 = 1.0 - random.NextDouble();
            var u2 = 1.0 - random.NextDouble();
            var standardNormal = Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Sin(2.0 * Math.PI * u2);
            return mean + stdDev * standardNormal;
        }
    }
}
