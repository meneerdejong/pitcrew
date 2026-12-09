namespace PitCrewSharp.Core.Championship
{
    /// <summary>Soort race-uitkomst — bepaalt zowel de toon van het bericht als de kleur/icoon
    /// in het rondepaneel.</summary>
    public enum FeedCategory { Win, Podium, Points, Midfield, Back, Dnf }

    /// <summary>Eén post in de coureur-"social feed": het verhaal achter één race-uitslag voor
    /// één coureur (of de speler). Puur informatief, wordt opgeslagen bij het seizoen.</summary>
    public sealed class DriverFeedEntry
    {
        public int RoundNumber { get; set; }
        public int DriverId { get; set; }
        public string DriverName { get; set; } = string.Empty;
        public bool IsPlayer { get; set; }
        public FeedCategory Category { get; set; }
        public string Text { get; set; } = string.Empty;
        public DateTime PostedAt { get; set; } = DateTime.Now;
    }

    /// <summary>
    /// Zet een race-uitslag om in een leesbaar berichtje voor de coureur-feed — meerdere
    /// varianten per categorie (gekozen via de meegegeven Random) zodat het niet elke race
    /// exact dezelfde zin is. Verwijst naar cumulatieve seizoensstatistieken (zeges, podiums,
    /// DNF's) die de Driver toch al bijhoudt, dus geen aparte geschiedenis nodig.
    /// </summary>
    public static class DriverFeedGenerator
    {
        public static FeedCategory Categorize(RaceResult result) => result.Dnf
            ? FeedCategory.Dnf
            : result.FinishingPosition switch
            {
                1 => FeedCategory.Win,
                <= 3 => FeedCategory.Podium,
                <= 10 => FeedCategory.Points,
                <= 20 => FeedCategory.Midfield,
                _ => FeedCategory.Back,
            };

        /// <summary>Bericht namens een AI-coureur. <paramref name="driver"/> moet al bijgewerkt
        /// zijn (ChampionshipPoints/RaceWins/Podiums/DnfCount van NA deze race).</summary>
        public static DriverFeedEntry Build(Driver driver, RaceResult result, int roundNumber, string? trackName, Random rng)
        {
            var category = Categorize(result);
            var text = Phrase(category, driver.Name, result.FinishingPosition, roundNumber, trackName,
                driver.RaceWins, driver.Podiums, driver.DnfCount, rng);

            return new DriverFeedEntry
            {
                RoundNumber = roundNumber,
                DriverId = driver.Id,
                DriverName = driver.Name,
                Category = category,
                Text = text,
            };
        }

        /// <summary>Bericht over de menselijke speler — andere toon ("jij"), en benoemt het
        /// effect op het AI-veld (zie ChampionshipEngine.ApplyPlayerInfluence).</summary>
        public static DriverFeedEntry BuildPlayerPost(RaceResult playerResult, int roundNumber, string? trackName, Random rng)
        {
            var category = Categorize(playerResult);
            var text = PlayerPhrase(category, playerResult.FinishingPosition, roundNumber, trackName, rng);

            return new DriverFeedEntry
            {
                RoundNumber = roundNumber,
                DriverId = 0,
                DriverName = "Jij",
                IsPlayer = true,
                Category = category,
                Text = text,
            };
        }

        private static string OnTrack(string? track) => string.IsNullOrWhiteSpace(track) ? string.Empty : $" op {track}";

        private static string Phrase(FeedCategory cat, string name, int position, int round, string? track,
            int wins, int podiums, int dnfs, Random rng)
        {
            var t = OnTrack(track);
            string[] options = cat switch
            {
                FeedCategory.Win => new[]
                {
                    $"{name} pakt de zege in ronde {round}{t}! Alweer overwinning nummer {wins} dit seizoen.",
                    $"Dominant optreden van {name} — wint in ronde {round}{t}.",
                    $"{name} laat er geen twijfel over bestaan: winnaar in ronde {round}{t}.",
                },
                FeedCategory.Podium => new[]
                {
                    $"{name} sprint naar het podium in ronde {round}{t} — inmiddels {podiums} podiumplaatsen dit seizoen.",
                    $"Sterke race van {name}: podium in ronde {round}{t}.",
                },
                FeedCategory.Points => new[]
                {
                    $"{name} scoort weer punten in ronde {round}{t} met een degelijke P{position}.",
                    $"Solide optreden: {name} sleept punten binnen in ronde {round}{t}.",
                },
                FeedCategory.Midfield => new[]
                {
                    $"{name} eindigt buiten de punten op P{position} in ronde {round}{t} — werk aan de winkel.",
                    $"Een wat kleurloze race voor {name}: P{position} in ronde {round}{t}.",
                },
                FeedCategory.Back => new[]
                {
                    $"Lastige race voor {name}, die achteraan finisht op P{position} in ronde {round}{t}.",
                    $"{name} kan dit weekend geen vuist maken en eindigt als P{position} in ronde {round}{t}.",
                },
                FeedCategory.Dnf => new[]
                {
                    $"Domper voor {name}: uitgevallen in ronde {round}{t}. Alweer DNF nummer {dnfs} dit seizoen.",
                    $"Race voorbij voor {name} — DNF in ronde {round}{t}.",
                },
                _ => new[] { $"{name}: P{position} in ronde {round}{t}." },
            };
            return options[rng.Next(options.Length)];
        }

        private static string PlayerPhrase(FeedCategory cat, int position, int round, string? track, Random rng)
        {
            var t = OnTrack(track);
            string[] options = cat switch
            {
                FeedCategory.Win => new[]
                {
                    $"Jij wint ronde {round}{t}! Het AI-veld gaat een tandje harder werken om je bij te houden.",
                    $"Overwinning voor jou in ronde {round}{t} — verwacht een scherper veld volgende race.",
                },
                FeedCategory.Podium => new[]
                {
                    $"Podium voor jou in ronde {round}{t} — de concurrentie scherpt de messen.",
                },
                FeedCategory.Points => new[]
                {
                    $"Punten gescoord in ronde {round}{t}. Het veld blijft alert.",
                },
                FeedCategory.Midfield => new[]
                {
                    $"Een wat rustiger weekend voor jou, P{position} in ronde {round}{t}. Het veld zakt een fractie mee.",
                },
                FeedCategory.Back => new[]
                {
                    $"Lastige race, P{position} in ronde {round}{t} — het AI-veld laat je iets meer ruimte.",
                },
                FeedCategory.Dnf => new[]
                {
                    $"Uitgevallen in ronde {round}{t} — het veld matigt het tempo een fractie.",
                },
                _ => new[] { $"P{position} in ronde {round}{t}." },
            };
            return options[rng.Next(options.Length)];
        }
    }
}
