using System.Collections.Generic;
using System.Text.Json;

namespace PitCrewSharp.Core.Championship
{
    /// <summary>
    /// Startgrid van 30 fictieve Nederlandse coureurs, overgenomen uit de eerdere
    /// C++-prototype (drivers_data.h) en omgezet naar Driver-objecten. Gebruikt door
    /// "Nieuw Kampioenschap Starten" als standaard seizoensgrid.
    /// LiveryName staat op een placeholder ("Custom Livery #NN") — pas deze aan naar een
    /// livery die daadwerkelijk bestaat voor de gekozen voertuigklasse in AMS2.
    /// </summary>
    public static class SeedData
    {
        /// <summary>
        /// The 30 drivers in the player's language: the same archetypes (skills) as the Dutch grid below, with names, roles
        /// and stories from ai_rosters.json. "es-AR" is its own grid; a language without one ("es-MX") falls back to its base
        /// language, anything else to English. October 2026: "we have 30 Dutch AI players, we need 30 for every language".
        /// </summary>
        public static List<Driver> GetInitialDrivers(string? language)
        {
            var drivers = GetInitialDutchDrivers();
            var roster = FindRoster(language);
            if (roster == null) return drivers;
            var (country, entries) = roster.Value;
            for (int i = 0; i < drivers.Count && i < entries.Count; i++)
            {
                drivers[i].Name = entries[i].Name;
                drivers[i].TitleRole = entries[i].Role;
                drivers[i].Backstory = entries[i].Story;
                drivers[i].Country = country;
            }
            return drivers;
        }

        /// <summary>The language a grid was made in, from its drivers' country ("NLD" -> "nl"); null when unknown.</summary>
        public static string? LanguageOfCountry(string? country)
        {
            if (string.IsNullOrEmpty(country)) return null;
            foreach (var (lang, roster) in Rosters.Value)
                if (string.Equals(roster.Country, country, StringComparison.OrdinalIgnoreCase)) return lang;
            return null;
        }

        private static (string Country, List<RosterEntry> Entries)? FindRoster(string? language)
        {
            var all = Rosters.Value;
            var lang = string.IsNullOrWhiteSpace(language) ? "en" : language.Trim();
            if (all.TryGetValue(lang, out var exact)) return exact;
            var dash = lang.IndexOf('-');
            if (dash > 0 && all.TryGetValue(lang[..dash], out var basis)) return basis;
            return all.TryGetValue("en", out var en) ? en : null;
        }

        private sealed record RosterEntry(string Name, string Role, string Story);

        private static readonly Lazy<Dictionary<string, (string Country, List<RosterEntry> Entries)>> Rosters = new(LoadRosters);

        private static Dictionary<string, (string Country, List<RosterEntry> Entries)> LoadRosters()
        {
            var result = new Dictionary<string, (string, List<RosterEntry>)>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using var stream = typeof(SeedData).Assembly.GetManifestResourceStream("PitCrew.Core.ai_rosters.json");
                if (stream == null) return result;
                using var doc = JsonDocument.Parse(stream);
                foreach (var lang in doc.RootElement.EnumerateObject())
                {
                    if (lang.Value.ValueKind != JsonValueKind.Object) continue;   // "_notes"
                    var country = lang.Value.GetProperty("country").GetString() ?? "";
                    var entries = lang.Value.GetProperty("drivers").EnumerateArray()
                        .Select(d => new RosterEntry(d.GetProperty("name").GetString() ?? "",
                            d.GetProperty("role").GetString() ?? "", d.GetProperty("story").GetString() ?? ""))
                        .ToList();
                    result[lang.Name] = (country, entries);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[SeedData] ai_rosters.json: {ex.Message}");
            }
            return result;
        }

        public static List<Driver> GetInitialDutchDrivers()
        {
            var drivers = new List<Driver>();

            void Add(int id, string name, string titleRole, string backstory,
                float baseSkillLevel, float volatility,
                float raceSkill, float qualifyingSkill, float aggression, float defending,
                float stamina, float consistency, float startReactions, float wetSkill,
                float tyreManagement, float fuelManagement, float blueFlagConceding,
                float weatherTyreChanges, float avoidanceOfMistakes, float avoidanceOfForcedMistakes,
                float vehicleReliability)
            {
                drivers.Add(new Driver
                {
                    Id = id,
                    Name = name,
                    Country = "NLD",
                    LiveryName = $"Custom Livery #{id:00}",
                    TitleRole = titleRole,
                    Backstory = backstory,
                    BaseSkillLevel = baseSkillLevel,
                    Volatility = volatility,
                    RaceSkill = raceSkill,
                    QualifyingSkill = qualifyingSkill,
                    Aggression = aggression,
                    Defending = defending,
                    Stamina = stamina,
                    Consistency = consistency,
                    StartReactions = startReactions,
                    WetSkill = wetSkill,
                    TyreManagement = tyreManagement,
                    FuelManagement = fuelManagement,
                    BlueFlagConceding = blueFlagConceding,
                    WeatherTyreChanges = weatherTyreChanges,
                    AvoidanceOfMistakes = avoidanceOfMistakes,
                    AvoidanceOfForcedMistakes = avoidanceOfForcedMistakes,
                    VehicleReliability = vehicleReliability
                });
            }

            // --- Topklasse / titelkandidaten ---
            Add(1, "Lars van der Berg", "De Veteraan",
                "38 jaar. Buitengewoon ervaren, extreem constant onder alle omstandigheden en een rots in de branding.",
                0.93f, 0.015f, 0.93f, 0.92f, 0.82f, 0.90f, 0.94f, 0.96f, 0.88f, 0.94f, 0.92f, 0.91f, 0.85f, 0.95f, 0.95f, 0.93f, 0.98f);

            Add(2, "Milan de Jong", "Het Ruwe Talent",
                "20 jaar. Razendsnel in de kwalificatie en agressief bij het inhalen, maar maakt onder druk af en toe een fout.",
                0.94f, 0.065f, 0.94f, 0.97f, 0.95f, 0.84f, 0.88f, 0.82f, 0.92f, 0.86f, 0.83f, 0.82f, 0.80f, 0.85f, 0.80f, 0.78f, 0.92f);

            Add(3, "Sven Bakker", "Het Kanon",
                "Beroemd om zijn compromisloze inhaalacties. Maximale agressie, laat zich niet zomaar voorbijrijden.",
                0.90f, 0.040f, 0.90f, 0.89f, 0.98f, 0.96f, 0.89f, 0.85f, 0.91f, 0.87f, 0.84f, 0.83f, 0.78f, 0.88f, 0.82f, 0.81f, 0.90f);

            Add(4, "Jasper Hoogendoorn", "Kwalificatie-Koning",
                "Perst er op verse banden altijd een bizarre ronde uit, maar worstelt in de race soms met zware brandstof.",
                0.91f, 0.045f, 0.88f, 0.96f, 0.86f, 0.85f, 0.81f, 0.86f, 0.89f, 0.85f, 0.82f, 0.81f, 0.85f, 0.87f, 0.88f, 0.86f, 0.93f);

            Add(5, "Niek Lindeman", "De Tacticus",
                "Rijdt puur op verstand. Spaart banden en brandstof als geen ander en slaat genadeloos toe tijdens pitstops.",
                0.89f, 0.020f, 0.89f, 0.87f, 0.78f, 0.88f, 0.93f, 0.94f, 0.85f, 0.89f, 0.98f, 0.97f, 0.90f, 0.96f, 0.93f, 0.92f, 0.96f);

            // --- Subtop / uitdagers & specialisten ---
            Add(6, "Bram van Leeuwen", "Regenspecialist",
                "Gemiddeld op een droge baan, maar verandert in een onverslaanbare meester zodra het begint te regenen.",
                0.86f, 0.035f, 0.85f, 0.84f, 0.83f, 0.85f, 0.87f, 0.86f, 0.84f, 0.99f, 0.85f, 0.86f, 0.85f, 0.98f, 0.87f, 0.86f, 0.91f);

            Add(7, "Ruben 's-Gravenmade", "De Simracer",
                "Overgestapt uit de e-sports. Rijdt chirurgisch strakke en constante lijnen, maar zoekt nog naar vertrouwen in fysieke duels.",
                0.88f, 0.035f, 0.88f, 0.90f, 0.76f, 0.78f, 0.90f, 0.96f, 0.88f, 0.85f, 0.89f, 0.88f, 0.88f, 0.89f, 0.92f, 0.88f, 0.94f);

            Add(8, "Luuk Zonneveld", "Rookie van het Jaar",
                "Wild en onvoorspelbaar. Kan op een goede dag zomaar naar het podium rijden, maar kent ook diepe dalen.",
                0.84f, 0.075f, 0.85f, 0.87f, 0.91f, 0.80f, 0.82f, 0.76f, 0.80f, 0.81f, 0.79f, 0.80f, 0.82f, 0.81f, 0.75f, 0.74f, 0.89f);

            Add(9, "Stijn Meijer", "Mr. Consistency",
                "Valt zelden op in de samenvattingen, maar finisht dankzij nul fouten vrijwel elke race solide in de punten.",
                0.86f, 0.010f, 0.86f, 0.85f, 0.79f, 0.87f, 0.91f, 0.97f, 0.86f, 0.86f, 0.88f, 0.88f, 0.90f, 0.90f, 0.97f, 0.95f, 0.96f);

            Add(10, "Floris van Dieren", "Pechvogel",
                "Snel genoeg voor de top 5, maar wordt met regelmaat achtervolgd door mechanische pech en vreemde incidenten.",
                0.87f, 0.050f, 0.87f, 0.88f, 0.85f, 0.84f, 0.86f, 0.83f, 0.87f, 0.85f, 0.83f, 0.84f, 0.82f, 0.84f, 0.81f, 0.80f, 0.72f);

            Add(11, "Thijs Visser", "Middenveld Strijder",
                "Geeft geen millimeter ruimte op de baan. IJzersterk in verdedigen; hard tegen hard maar eerlijk.",
                0.85f, 0.035f, 0.85f, 0.84f, 0.88f, 0.95f, 0.86f, 0.85f, 0.86f, 0.84f, 0.83f, 0.83f, 0.80f, 0.85f, 0.86f, 0.85f, 0.91f);

            Add(12, "Niels Kuipers", "Endurance Specialist",
                "Hoe langer de race duurt, hoe sneller hij wordt. Buitengewoon fysieke conditie en bliksemsnelle startreacties.",
                0.86f, 0.020f, 0.86f, 0.84f, 0.82f, 0.86f, 0.98f, 0.91f, 0.96f, 0.86f, 0.90f, 0.89f, 0.87f, 0.88f, 0.91f, 0.90f, 0.95f);

            Add(13, "Joost de Ruiter", "Koude Kikker",
                "Laat zich door niets of niemand gek maken. Ongevoelig voor druk van achteren en behoudt altijd de rust.",
                0.85f, 0.015f, 0.85f, 0.84f, 0.80f, 0.92f, 0.89f, 0.93f, 0.85f, 0.86f, 0.87f, 0.87f, 0.88f, 0.89f, 0.93f, 0.91f, 0.94f);

            Add(14, "Koen Wessels", "Bandenfluisteraar",
                "Rijdt extreem vloeiend. Zorgt steevast dat zijn banden 5 ronden langer meegaan dan bij de directe concurrentie.",
                0.85f, 0.030f, 0.85f, 0.83f, 0.79f, 0.84f, 0.87f, 0.90f, 0.83f, 0.85f, 0.99f, 0.92f, 0.86f, 0.91f, 0.90f, 0.89f, 0.93f);

            Add(15, "Martijn Evers", "Street Circuit Specialist",
                "Excelleert op krappe banen waar muren dichtbij staan. Nul angst voor de opvangrail en uiterst precies.",
                0.84f, 0.055f, 0.84f, 0.87f, 0.89f, 0.86f, 0.84f, 0.82f, 0.85f, 0.83f, 0.82f, 0.81f, 0.83f, 0.84f, 0.88f, 0.86f, 0.90f);

            // --- Middenmoot / wegnachters ---
            Add(16, "Gijs van Amstel", "Korte Banen Specialist",
                "IJzersterk op technische, korte circuits. Hanteert een hele directe stuurstijl.",
                0.83f, 0.030f, 0.83f, 0.84f, 0.82f, 0.83f, 0.84f, 0.85f, 0.83f, 0.82f, 0.83f, 0.84f, 0.85f, 0.84f, 0.85f, 0.84f, 0.90f);

            Add(17, "Bas Hendriks", "Clean Air Specialist",
                "Vliegt zodra hij vrije baan voor zich heeft, maar verliest veel ritme wanneer hij vastzit in het verkeer.",
                0.83f, 0.040f, 0.83f, 0.86f, 0.78f, 0.77f, 0.83f, 0.86f, 0.84f, 0.82f, 0.83f, 0.83f, 0.86f, 0.84f, 0.86f, 0.83f, 0.91f);

            Add(18, "Wouter Bos", "Kartkampioen",
                "Oud-kartkampioen. Pakt bij de start steevast 2 of 3 posities dankzij razendsnelle reacties, maar zakt later wat weg.",
                0.82f, 0.035f, 0.82f, 0.83f, 0.86f, 0.82f, 0.78f, 0.81f, 0.97f, 0.82f, 0.80f, 0.80f, 0.82f, 0.83f, 0.83f, 0.81f, 0.89f);

            Add(19, "Timon Klaassen", "De Analist",
                "Extreem bezig met afstellingen en data. Kent een wisselvallig seizoen omdat hij soms te veel blijft zoeken.",
                0.82f, 0.050f, 0.82f, 0.84f, 0.80f, 0.81f, 0.83f, 0.80f, 0.81f, 0.83f, 0.85f, 0.86f, 0.85f, 0.86f, 0.82f, 0.81f, 0.90f);

            Add(20, "Rens Mulder", "Stugge Verdediger",
                "Moeilijk voorbij te steken. Neemt soms te veel risico met verdedigen en krijgt af en toe een straf.",
                0.81f, 0.035f, 0.81f, 0.80f, 0.89f, 0.94f, 0.82f, 0.81f, 0.82f, 0.80f, 0.81f, 0.80f, 0.75f, 0.81f, 0.80f, 0.79f, 0.88f);

            Add(21, "Daan Schipper", "Omzichtige Overlever",
                "Houdt zijn auto altijd heel. Blijft bewust uit het gedrang in bocht 1 en profiteert van de uitvallers voor hem.",
                0.81f, 0.020f, 0.81f, 0.80f, 0.75f, 0.82f, 0.84f, 0.89f, 0.81f, 0.82f, 0.84f, 0.84f, 0.91f, 0.86f, 0.93f, 0.91f, 0.95f);

            Add(22, "Kester de Wit", "Mentaal Gevoelig",
                "Enorm snel als het meezit, maar een enkele crash of tegenslag kost hem drie races aan zelfvertrouwen.",
                0.83f, 0.080f, 0.83f, 0.85f, 0.82f, 0.78f, 0.76f, 0.74f, 0.83f, 0.80f, 0.81f, 0.80f, 0.83f, 0.81f, 0.74f, 0.72f, 0.87f);

            Add(23, "Olav Hermans", "Oude Stempel",
                "Rijdt puur op gevoel zonder al te veel data. Neiging tot verremmen bij het ingaan van de bocht.",
                0.80f, 0.040f, 0.80f, 0.79f, 0.85f, 0.83f, 0.80f, 0.79f, 0.80f, 0.81f, 0.79f, 0.78f, 0.81f, 0.80f, 0.78f, 0.76f, 0.86f);

            Add(24, "Joris Veenstra", "Sprint Specialist",
                "Kwalificeert verrassend goed en vecht fel in de openingsronden, maar verliest gaandeweg de race tempo.",
                0.81f, 0.040f, 0.80f, 0.85f, 0.84f, 0.83f, 0.75f, 0.78f, 0.84f, 0.80f, 0.78f, 0.77f, 0.82f, 0.81f, 0.81f, 0.80f, 0.88f);

            Add(25, "Pim van Schaik", "Behoedzame Stoïcijn",
                "Neemt geen enkel onnodig risico. Vrijwel altijd schadevrij over de finish, al mist hij daardoor soms de aansluiting.",
                0.80f, 0.015f, 0.80f, 0.79f, 0.72f, 0.82f, 0.83f, 0.90f, 0.80f, 0.81f, 0.83f, 0.83f, 0.92f, 0.85f, 0.94f, 0.92f, 0.96f);

            // --- Achterhoede & pay-drivers ---
            Add(26, "Robin Groen", "De Pay-Driver",
                "Binnengekomen dankzij royale sponsorgelden. Wisselt verrassend snelle sectoren af met knullige spinpartijen.",
                0.79f, 0.085f, 0.79f, 0.81f, 0.83f, 0.75f, 0.74f, 0.70f, 0.78f, 0.76f, 0.75f, 0.74f, 0.80f, 0.78f, 0.71f, 0.69f, 0.85f);

            Add(27, "Quint van Dijk", "De Benjamin",
                "18 jaar en de jongste van het veld. Buitengewoon leergierig en wordt met elke race een fractie sneller.",
                0.78f, 0.060f, 0.78f, 0.80f, 0.81f, 0.76f, 0.77f, 0.76f, 0.80f, 0.77f, 0.76f, 0.75f, 0.84f, 0.79f, 0.76f, 0.75f, 0.88f);

            Add(28, "Stef Blok", "Dienstbare Veteraan",
                "Ervaren achterhoedrijder. Zeer hoffelijk bij blauwe vlaggen; verstoort het gevecht aan de kop van het veld nooit.",
                0.79f, 0.020f, 0.79f, 0.78f, 0.72f, 0.80f, 0.81f, 0.85f, 0.79f, 0.80f, 0.80f, 0.81f, 0.98f, 0.83f, 0.87f, 0.86f, 0.92f);

            Add(29, "Maarten Kool", "Stille Kracht",
                "Zelden op de radar van de tv-camera's, maar pakt door crashes voor hem af en toe verrassend een puntje mee.",
                0.78f, 0.030f, 0.78f, 0.77f, 0.74f, 0.79f, 0.80f, 0.82f, 0.78f, 0.79f, 0.80f, 0.80f, 0.88f, 0.81f, 0.84f, 0.83f, 0.90f);

            Add(30, "Arjan Timmermans", "Wildcard Hekkensluiter",
                "Hekkensluiter op een droge baan, maar toont af en toe geniale ingevingen op een kletsnatte baan.",
                0.77f, 0.065f, 0.77f, 0.76f, 0.82f, 0.76f, 0.76f, 0.72f, 0.77f, 0.92f, 0.76f, 0.75f, 0.82f, 0.90f, 0.73f, 0.71f, 0.86f);

            return drivers;
        }
    }
}
