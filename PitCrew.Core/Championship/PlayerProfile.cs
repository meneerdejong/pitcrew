namespace PitCrewSharp.Core.Championship
{
    /// <summary>
    /// Het profiel van de menselijke speler, op dezelfde 0-1 schaal als de AI-skills zodat je
    /// je eigen niveau direct naast dat van de AI kunt leggen.
    ///
    /// Bewust één hoofdcijfer (<see cref="Rating"/>, te vergelijken met race_skill) plus echte,
    /// getelde statistieken. Er wordt géén "bandenbeheer" of "nat weer" voor de speler verzonnen:
    /// uit een eindklassering valt alleen tempo af te leiden, en een verzonnen getal zou net zo
    /// echt lijken als een gemeten getal.
    /// </summary>
    public sealed class PlayerProfile
    {
        public string Name { get; set; } = "Speler";

        /// <summary>Geschat niveau op de AI-schaal (0.0001-0.9999). Pas betekenisvol zodra
        /// <see cref="RatedRaces"/> &gt; 0.</summary>
        public float Rating { get; set; }

        /// <summary>Aantal races dat daadwerkelijk aan de rating heeft bijgedragen (DNF's tellen
        /// niet mee — uitvallen zegt niets over je tempo).</summary>
        public int RatedRaces { get; set; }

        public int Races { get; set; }
        public int Wins { get; set; }
        public int Podiums { get; set; }
        public int DnfCount { get; set; }
        public int ChampionshipPoints { get; set; }

        /// <summary>Races in a row in which the player beat nobody (a DNF leaves it as it is).</summary>
        public int LastPlaceStreak { get; set; }

        /// <summary>Alle eindklasseringen op volgorde (0 = DNF), voor gemiddelde en vorm.</summary>
        public List<int> FinishHistory { get; set; } = new();

        public bool HasRating => RatedRaces > 0;

        /// <summary>Leesbare samenvatting voor het profielpaneel.</summary>
        public string Describe() => HasRating
            ? $"Niveau {Rating:0.0000} — {Races} race(s), {Wins} zege(s), {Podiums} podium(s), {DnfCount} DNF(s)"
            : $"Nog geen niveau bepaald — rijd een race om beoordeeld te worden";
    }

    /// <summary>
    /// Bepaalt het niveau van de speler uit één race-uitslag: niet uit de klassering op zich,
    /// maar uit wáár de speler landde in de skill-verdeling van het veld waartegen hij reed.
    /// Versla je een veld van 0.05-en, dan ben je ~0.05; versla je iedereen, dan lig je er
    /// aantoonbaar boven en schuift de schatting elke race verder omhoog tot de AI bijtrekt.
    /// </summary>
    public static class PlayerRating
    {
        /// <summary>Hoeveel er boven/onder het veld geschat wordt als de speler iedereen
        /// verslaat of juist laatste wordt — zonder dit zou de schatting nooit buiten het
        /// bereik van het huidige veld kunnen komen.</summary>
        public const float ExtrapolationMargin = 0.05f;

        /// <summary>The win-streak and last-place-streak factor on <see cref="ExtrapolationMargin"/> stops here.</summary>
        public const int MaxStreakFactor = 3;

        public const float MinRating = 0.0001f;
        public const float MaxRating = 0.9999f;

        /// <summary>Het niveau dat één race impliceert: het <paramref name="beaten"/>/<paramref name="fieldCount"/>
        /// kwantiel van de skills van het veld waartegen gereden is.</summary>
        /// <param name="lastStreak">Races in a row with nobody beaten, this one included: the mirror of the win streak.</param>
        public static float ImpliedSkill(IReadOnlyList<float> fieldSkills, int beaten, int fieldCount, int winStreak = 0,
            int lastStreak = 0)
        {
            if (fieldSkills.Count == 0 || fieldCount <= 0) return 0.5f;

            var sorted = fieldSkills.OrderBy(s => s).ToList();
            var fraction = Math.Clamp(beaten / (float)fieldCount, 0f, 1f);

            // Each win in a row puts the estimate further above the field: winning a whole season of rental karts by a
            // mile while the AI crept up a little per race was the 8 October career test.
            if (fraction >= 1f)
                return Math.Clamp(sorted[^1] + ExtrapolationMargin * Math.Min(1 + Math.Max(0, winStreak - 1), MaxStreakFactor),
                    MinRating, MaxRating);
            // And each last place in a row puts it further below: a slider set far too high kept the player last for a whole
            // season while the estimate came down one margin per race (tools/champ-sim, 22 October 2026)
            if (fraction <= 0f)
                return Math.Clamp(sorted[0] - ExtrapolationMargin * Math.Min(1 + Math.Max(0, lastStreak - 1), MaxStreakFactor),
                    MinRating, MaxRating);

            var position = fraction * (sorted.Count - 1);
            var low = (int)Math.Floor(position);
            var high = Math.Min(low + 1, sorted.Count - 1);
            var t = position - low;

            return Math.Clamp(sorted[low] + (sorted[high] - sorted[low]) * t, MinRating, MaxRating);
        }

        /// <summary>Mengt de nieuwe schatting in de bestaande rating. De eerste beoordeelde race
        /// telt volledig (je hebt nog geen historie), daarna weegt elke race steeds minder mee —
        /// met een ondergrens zodat de rating altijd blijft reageren op vormverandering.</summary>
        public static float Blend(float currentRating, float impliedSkill, int ratedRacesSoFar)
        {
            // At least half of the new estimate every race (it was a quarter): the field must follow a player who improves
            // within a season, not over two.
            var k = ratedRacesSoFar <= 0 ? 1f : Math.Max(0.5f, 1f / (ratedRacesSoFar + 1f));
            return Math.Clamp(currentRating + k * (impliedSkill - currentRating), MinRating, MaxRating);
        }

        /// <summary>Hoeveel AI-coureurs de speler voorbleef (een uitgevallen AI telt als verslagen
        /// zolang de speler zelf finishte).</summary>
        public static int CountBeaten(IReadOnlyList<RaceResult> aiResults, RaceResult playerResult)
        {
            if (playerResult.Dnf) return 0;
            return aiResults.Count(r => r.Dnf || r.FinishingPosition > playerResult.FinishingPosition);
        }
    }
}
