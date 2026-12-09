using System.Reflection;

namespace PitCrewSharp.Core.Championship
{
    /// <summary>Kolomgroep in het grid: altijd zichtbaar, of achter een checkbox.</summary>
    public enum FieldGroup { Basic, Advanced, Season }

    /// <summary>Bepaalt kolomtype, celformat en hoe export/import het veld behandelt.</summary>
    public enum FieldKind { Text, Int, Bool, Decimal, DecimalNullable }

    /// <summary>Binnen welke band een veld willekeurig wordt gezet én geklemd.</summary>
    public enum SkillBand { None, Difficulty, AggressionDefending }

    /// <summary>
    /// Eén rij metadata per Driver-veld. Dit is de ENIGE plek waar kolomtitel, breedte,
    /// kolomgroep, AMS2 XML-tag, importgedrag en race-dynamiek bij elkaar staan.
    /// <see cref="Form1"/> (grid), <see cref="XmlExporter"/>, <see cref="XmlImporter"/>,
    /// <see cref="DifficultyMapper"/> en <see cref="ChampionshipEngine"/> lezen allemaal uit
    /// <see cref="DriverFields.All"/> — een nieuw AMS2-veld toevoegen is daardoor exact één regel.
    /// </summary>
    public sealed record DriverField(
        string Prop,
        string Header,
        int Width,
        FieldGroup Group,
        FieldKind Kind,
        string? Xml = null,
        float ImportDefault = 0f,
        bool ImportClamp = true,
        string ImportText = "",
        SkillBand Band = SkillBand.None,
        bool FormNoise = false);

    /// <summary>De veldtabel plus gecachede, typegecontroleerde reflectie-accessors.</summary>
    public static class DriverFields
    {
        // Volgorde = kolomvolgorde in het grid. Elementvolgorde in de XML is voor AMS2 niet
        // betekenisvol (de importer leest op tagnaam), dus export volgt dezelfde volgorde.
        public static readonly IReadOnlyList<DriverField> All = new DriverField[]
        {
            new("Name",       "Naam",   140, FieldGroup.Basic, FieldKind.Text, Xml: "name"),
            new("Country",    "Land",    50, FieldGroup.Basic, FieldKind.Text, Xml: "country", ImportText: "NLD"),
            new("LiveryName", "Livery", 160, FieldGroup.Basic, FieldKind.Text),

            new("RaceSkill",       "Race Skill",   75, FieldGroup.Basic, FieldKind.Decimal, Xml: "race_skill",       ImportDefault: 0.80f, Band: SkillBand.Difficulty,          FormNoise: true),
            new("QualifyingSkill", "Kwal. Skill",  75, FieldGroup.Basic, FieldKind.Decimal, Xml: "qualifying_skill", ImportDefault: 0.80f, Band: SkillBand.Difficulty,          FormNoise: true),
            new("Aggression",      "Agressie",     70, FieldGroup.Basic, FieldKind.Decimal, Xml: "aggression",       ImportDefault: 0.50f, Band: SkillBand.AggressionDefending, FormNoise: true),
            new("Defending",       "Verdedigen",   75, FieldGroup.Basic, FieldKind.Decimal, Xml: "defending",        ImportDefault: 0.50f, Band: SkillBand.AggressionDefending, FormNoise: true),
            new("Consistency",     "Consistentie", 80, FieldGroup.Basic, FieldKind.Decimal, Xml: "consistency",      ImportDefault: 0.80f, Band: SkillBand.Difficulty,          FormNoise: true),
            new("WetSkill",        "Nat Weer",     65, FieldGroup.Basic, FieldKind.Decimal, Xml: "wet_skill",        ImportDefault: 0.80f, Band: SkillBand.Difficulty),
            new("StartReactions",  "Startreactie", 80, FieldGroup.Basic, FieldKind.Decimal, Xml: "start_reactions",  ImportDefault: 0.80f, Band: SkillBand.Difficulty),
            new("TyreManagement",  "Bandenbeheer", 90, FieldGroup.Basic, FieldKind.Decimal, Xml: "tyre_management",  ImportDefault: 0.80f, Band: SkillBand.Difficulty),

            new("Stamina",                   "Uithouding",           75, FieldGroup.Advanced, FieldKind.Decimal, Xml: "stamina",                     ImportDefault: 0.80f, Band: SkillBand.Difficulty),
            new("FuelManagement",            "Brandstofbeheer",     100, FieldGroup.Advanced, FieldKind.Decimal, Xml: "fuel_management",              ImportDefault: 0.50f, Band: SkillBand.Difficulty),
            new("BlueFlagConceding",         "Blauwe Vlag",          80, FieldGroup.Advanced, FieldKind.Decimal, Xml: "blue_flag_conceding",          ImportDefault: 0.50f, Band: SkillBand.Difficulty),
            new("WeatherTyreChanges",        "Bandenwissel (Weer)", 130, FieldGroup.Advanced, FieldKind.Decimal, Xml: "weather_tyre_changes",         ImportDefault: 0.50f, Band: SkillBand.Difficulty),
            new("AvoidanceOfMistakes",       "Foutvermijding",      100, FieldGroup.Advanced, FieldKind.Decimal, Xml: "avoidance_of_mistakes",        ImportDefault: 0.80f, Band: SkillBand.Difficulty, FormNoise: true),
            new("AvoidanceOfForcedMistakes", "Foutverm. o. Druk",   120, FieldGroup.Advanced, FieldKind.Decimal, Xml: "avoidance_of_forced_mistakes", ImportDefault: 0.80f, Band: SkillBand.Difficulty, FormNoise: true),
            new("VehicleReliability",        "Betrouwbaarheid",     100, FieldGroup.Advanced, FieldKind.Decimal, Xml: "vehicle_reliability",          ImportDefault: 0.90f, ImportClamp: false),

            new("WeightScalar",             "Gewicht x",        70, FieldGroup.Advanced, FieldKind.DecimalNullable, Xml: "weight_scalar"),
            new("PowerScalar",              "Vermogen x",       75, FieldGroup.Advanced, FieldKind.DecimalNullable, Xml: "power_scalar"),
            new("DragScalar",               "Luchtweerst. x",   90, FieldGroup.Advanced, FieldKind.DecimalNullable, Xml: "drag_scalar"),
            new("SetupDownforce",           "Downforce-voork.", 110, FieldGroup.Advanced, FieldKind.DecimalNullable, Xml: "setup_downforce"),
            new("SetupDownforceRandomness", "Downforce-var.",   100, FieldGroup.Advanced, FieldKind.DecimalNullable, Xml: "setup_downforce_randomness"),

            new("TitleRole",          "Rol",                130, FieldGroup.Season, FieldKind.Text),
            new("BaseSkillLevel",     "Niveau",              65, FieldGroup.Season, FieldKind.Decimal),
            new("Volatility",         "Wisselvalligh.",      90, FieldGroup.Season, FieldKind.Decimal),
            new("ChampionshipPoints", "Punten",              60, FieldGroup.Season, FieldKind.Int),
            new("RaceWins",           "Zeges",               55, FieldGroup.Season, FieldKind.Int),
            new("Podiums",            "Podiums",             60, FieldGroup.Season, FieldKind.Int),
            new("DnfCount",           "DNF's",               55, FieldGroup.Season, FieldKind.Int),
            new("DnfLastRace",        "DNF Vorige Race",    100, FieldGroup.Season, FieldKind.Bool),
            new("CurrentMorale",      "Moraal",              65, FieldGroup.Season, FieldKind.Decimal),
            new("Backstory",          "Achtergrondverhaal", 260, FieldGroup.Season, FieldKind.Text),
        };

        /// <summary>Velden die als kind-element in het AMS2 custom_ai_drivers.xml staan.</summary>
        public static readonly IReadOnlyList<DriverField> GameXml =
            All.Where(f => f.Xml is not null).ToArray();

        /// <summary>Velden die de ChampionshipEngine per race licht laat variëren (vorm-ruis).</summary>
        public static readonly IReadOnlyList<DriverField> FormNoiseFields =
            All.Where(f => f.FormNoise).ToArray();

        /// <summary>De "echte" skillvelden die na elke race blijvend groeien/krimpen op basis van
        /// het resultaat (zie ChampionshipEngine.ApplySkillProgression) — de FormNoise-velden
        /// minus agressie/verdedigen, want dat zijn persoonlijkheidstrekken, geen skill.</summary>
        public static readonly IReadOnlyList<DriverField> ProgressionFields =
            FormNoiseFields.Where(f => f.Band == SkillBand.Difficulty).ToArray();

        /// <summary>Velden die binnen een moeilijkheidsband willekeurig worden gegenereerd.</summary>
        public static readonly IReadOnlyList<DriverField> Randomised =
            All.Where(f => f.Band != SkillBand.None).ToArray();

        // ---- Reflectie-accessors (PropertyInfo één keer opgezocht, daarna gecached) ----

        private static readonly Dictionary<string, PropertyInfo> Props =
            typeof(Driver).GetProperties().ToDictionary(p => p.Name);

        public static float GetFloat(this DriverField f, Driver d) => (float)Props[f.Prop].GetValue(d)!;
        public static void SetFloat(this DriverField f, Driver d, float v) => Props[f.Prop].SetValue(d, v);

        public static float? GetNullableFloat(this DriverField f, Driver d) => (float?)Props[f.Prop].GetValue(d);
        public static void SetNullableFloat(this DriverField f, Driver d, float? v) => Props[f.Prop].SetValue(d, v);

        public static string GetText(this DriverField f, Driver d) => Props[f.Prop].GetValue(d) as string ?? string.Empty;
        public static void SetText(this DriverField f, Driver d, string v) => Props[f.Prop].SetValue(d, v);
    }
}
