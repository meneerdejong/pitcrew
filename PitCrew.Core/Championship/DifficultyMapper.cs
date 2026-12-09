using System;

namespace PitCrewSharp.Core.Championship
{
    /// <summary>
    /// Beheert de 10 moeilijkheidsbanden en genereert daarbinnen verse, willekeurige
    /// skill-waarden voor een coureur. Er is geen aparte "ruwe" versus "effectieve" waarde
    /// meer — wat gegenereerd wordt, IS de uiteindelijke waarde, direct in het bereik
    /// 0.0001-0.9999 dat AMS2 verwacht (altijd 4 decimalen, zowel in de tabel als in export).
    ///
    /// Niveau 1: 0.0001 - 0.1000    Niveau 6:  0.5001 - 0.6000
    /// Niveau 2: 0.1001 - 0.2000    Niveau 7:  0.6001 - 0.7000
    /// Niveau 3: 0.2001 - 0.3000    Niveau 8:  0.7001 - 0.8000
    /// Niveau 4: 0.3001 - 0.4000    Niveau 9:  0.8001 - 0.9000
    /// Niveau 5: 0.4001 - 0.5000    Niveau 10: 0.9001 - 0.9999 (1.0000 wordt nooit gebruikt)
    ///
    /// Aggressie en verdedigen vallen hier bewust buiten: die worden ALTIJD willekeurig
    /// tussen 0.8000 en 0.9999 gegenereerd, ongeacht het gekozen niveau — dat zijn
    /// persoonlijkheidstrekken, geen skill.
    /// </summary>
    public static class DifficultyMapper
    {
        public const int MinLevel = 1;
        public const int MaxLevel = 10;

        private static readonly (float Low, float High)[] Levels =
        {
            (0.0001f, 0.1000f),
            (0.1001f, 0.2000f),
            (0.2001f, 0.3000f),
            (0.3001f, 0.4000f),
            (0.4001f, 0.5000f),
            (0.5001f, 0.6000f),
            (0.6001f, 0.7000f),
            (0.7001f, 0.8000f),
            (0.8001f, 0.9000f),
            (0.9001f, 0.9999f),
        };

        public const float AggressionDefendingLow = 0.8000f;
        public const float AggressionDefendingHigh = 0.9999f;

        /// <summary>Geeft de (low, high)-band voor een niveau (1-10), o.a. voor UI-weergave.</summary>
        public static (float Low, float High) GetBand(int level)
        {
            level = Math.Clamp(level, MinLevel, MaxLevel);
            return Levels[level - 1];
        }

        /// <summary>
        /// Genereert verse, willekeurige skill-waarden voor deze coureur binnen de band van het
        /// opgegeven moeilijkheidsniveau. Wordt aangeroepen bij "Nieuw Kampioenschap Starten" en
        /// "Coureur Toevoegen" — niet doorlopend herberekend, dus de waarden blijven staan totdat
        /// er opnieuw gegenereerd wordt.
        /// </summary>
        public static void RandomizeSkills(Driver driver, int level, Random rng)
        {
            var (low, high) = GetBand(level);

            foreach (var f in DriverFields.Randomised)
            {
                var (lo, hi) = f.Band == SkillBand.AggressionDefending
                    ? (AggressionDefendingLow, AggressionDefendingHigh)
                    : (low, high);
                f.SetFloat(driver, (float)(lo + rng.NextDouble() * (hi - lo)));
            }
        }
    }
}
