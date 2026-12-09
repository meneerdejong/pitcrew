using System;
using System.ComponentModel;

namespace PitCrewSharp.Core.Championship
{
    /// <summary>
    /// Representeert één AI-coureur: zijn AMS2-persoonlijkheidswaarden (die uiteindelijk
    /// naar het custom_ai_drivers.xml bestand worden geschreven) plus de seizoensstatistieken
    /// die de ChampionshipEngine bijhoudt (punten, podiums, vorm, moraal).
    ///
    /// race_skill, qualifying_skill, aggression, defending, consistency, avoidance_of_mistakes
    /// en avoidance_of_forced_mistakes zijn de "dynamische" velden: de ChampionshipEngine
    /// berekent er bij elke export een tijdelijke, licht gevarieerde waarde van (op basis van
    /// Volatility en CurrentMorale) — de waarden hieronder zijn de BASIS/baseline-waarden.
    /// De overige velden zijn "statisch" en worden 1-op-1 geëxporteerd.
    /// </summary>
    public class Driver : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;

        // ---------- Identiteit ----------
        private int _id;
        private string _name = "Nieuwe Coureur";
        private string _country = "NLD";
        private string _liveryName = string.Empty;
        private string _titleRole = string.Empty;
        private string _backstory = string.Empty;

        public int Id { get => _id; set => SetField(ref _id, value); }
        public string Name { get => _name; set => SetField(ref _name, value ?? string.Empty); }
        public string Country { get => _country; set => SetField(ref _country, NormalizeCountry(value)); }
        public string LiveryName { get => _liveryName; set => SetField(ref _liveryName, value ?? string.Empty); }
        public string TitleRole { get => _titleRole; set => SetField(ref _titleRole, value ?? string.Empty); }
        public string Backstory { get => _backstory; set => SetField(ref _backstory, value ?? string.Empty); }

        // ---------- Career-configuratie (sturen de ChampionshipEngine) ----------
        private float _baseSkillLevel = 0.85f;
        private float _volatility = 0.03f;

        /// <summary>Algemeen niveau-indicatie (0.00-1.00), vooral voor sortering/weergave.</summary>
        public float BaseSkillLevel { get => _baseSkillLevel; set => SetField(ref _baseSkillLevel, Math.Clamp(value, 0.00f, 1.00f)); }

        /// <summary>Hoe wisselvallig de coureur is (standaarddeviatie van de vorm-ruis per race).</summary>
        public float Volatility { get => _volatility; set => SetField(ref _volatility, Math.Clamp(value, 0.00f, 0.20f)); }

        // ---------- Basis AMS2-skills (dynamisch: race_skill, qualifying_skill, aggression,
        // defending, consistency, avoidance_of_mistakes, avoidance_of_forced_mistakes) ----------
        private float _raceSkill = 0.85f;
        private float _qualifyingSkill = 0.85f;
        private float _aggression = 0.85f;
        private float _defending = 0.85f;
        private float _consistency = 0.85f;
        private float _avoidanceOfMistakes = 0.85f;
        private float _avoidanceOfForcedMistakes = 0.85f;

        public float RaceSkill { get => _raceSkill; set => SetField(ref _raceSkill, Clamp01(value)); }
        public float QualifyingSkill { get => _qualifyingSkill; set => SetField(ref _qualifyingSkill, Clamp01(value)); }
        public float Aggression { get => _aggression; set => SetField(ref _aggression, Clamp01(value)); }
        public float Defending { get => _defending; set => SetField(ref _defending, Clamp01(value)); }
        public float Consistency { get => _consistency; set => SetField(ref _consistency, Clamp01(value)); }
        public float AvoidanceOfMistakes { get => _avoidanceOfMistakes; set => SetField(ref _avoidanceOfMistakes, Clamp01(value)); }
        public float AvoidanceOfForcedMistakes { get => _avoidanceOfForcedMistakes; set => SetField(ref _avoidanceOfForcedMistakes, Clamp01(value)); }

        // ---------- Basis AMS2-skills (statisch: 1-op-1 geëxporteerd, geen vorm-ruis) ----------
        private float _stamina = 0.85f;
        private float _startReactions = 0.85f;
        private float _wetSkill = 0.85f;
        private float _tyreManagement = 0.85f;
        private float _fuelManagement = 0.85f;
        private float _blueFlagConceding = 0.85f;
        private float _weatherTyreChanges = 0.85f;
        private float _vehicleReliability = 0.90f;

        public float Stamina { get => _stamina; set => SetField(ref _stamina, Clamp01(value)); }
        public float StartReactions { get => _startReactions; set => SetField(ref _startReactions, Clamp01(value)); }
        public float WetSkill { get => _wetSkill; set => SetField(ref _wetSkill, Clamp01(value)); }
        public float TyreManagement { get => _tyreManagement; set => SetField(ref _tyreManagement, Clamp01(value)); }
        public float FuelManagement { get => _fuelManagement; set => SetField(ref _fuelManagement, Clamp01(value)); }
        public float BlueFlagConceding { get => _blueFlagConceding; set => SetField(ref _blueFlagConceding, Clamp01(value)); }
        public float WeatherTyreChanges { get => _weatherTyreChanges; set => SetField(ref _weatherTyreChanges, Clamp01(value)); }

        /// <summary>
        /// Ratio tussen minimale en maximale betrouwbaarheid voor de klasse. Officieel mag dit
        /// buiten 0.00-1.00 vallen (zelfs negatief), dus hier bewust NIET geclamped.
        /// </summary>
        public float VehicleReliability { get => _vehicleReliability; set => SetField(ref _vehicleReliability, value); }

        // ---------- Geavanceerde, optionele AMS2-velden (sinds recentere AMS2-updates) ----------
        private float? _weightScalar;
        private float? _powerScalar;
        private float? _dragScalar;
        private float? _setupDownforce;
        private float? _setupDownforceRandomness;

        public float? WeightScalar { get => _weightScalar; set => SetField(ref _weightScalar, ClampNullable(value, 0.900f, 1.100f)); }
        public float? PowerScalar { get => _powerScalar; set => SetField(ref _powerScalar, ClampNullable(value, 0.900f, 1.100f)); }
        public float? DragScalar { get => _dragScalar; set => SetField(ref _dragScalar, ClampNullable(value, 0.900f, 1.100f)); }
        public float? SetupDownforce { get => _setupDownforce; set => SetField(ref _setupDownforce, ClampNullable(value, 0.000f, 1.000f)); }
        public float? SetupDownforceRandomness { get => _setupDownforceRandomness; set => SetField(ref _setupDownforceRandomness, ClampNullable(value, 0.000f, 1.000f)); }

        // ---------- Seizoensstatistieken (bijgehouden door ChampionshipEngine) ----------
        private int _championshipPoints;
        private int _raceWins;
        private int _podiums;
        private int _dnfCount;
        private bool _dnfLastRace;
        private float _currentMorale = 1.00f;

        public int ChampionshipPoints { get => _championshipPoints; set => SetField(ref _championshipPoints, value); }
        public int RaceWins { get => _raceWins; set => SetField(ref _raceWins, value); }
        public int Podiums { get => _podiums; set => SetField(ref _podiums, value); }
        public int DnfCount { get => _dnfCount; set => SetField(ref _dnfCount, value); }
        public bool DnfLastRace { get => _dnfLastRace; set => SetField(ref _dnfLastRace, value); }
        public float CurrentMorale { get => _currentMorale; set => SetField(ref _currentMorale, value); }

        /// <summary>Diepe kopie, gebruikt door de ChampionshipEngine om een export-snapshot
        /// te maken zonder de "echte" basiswaarden van de coureur te overschrijven.
        /// De kloon krijgt GEEN abonnees mee: MemberwiseClone kopieert anders de
        /// PropertyChanged-delegate en dan vuren snapshot-mutaties events in de
        /// BindingList die de kloon niet eens bevat.</summary>
        public Driver Clone()
        {
            var clone = (Driver)MemberwiseClone();
            clone.PropertyChanged = null;
            return clone;
        }

        private static float Clamp01(float value) => Math.Clamp(value, 0.00f, 1.00f);

        private static float? ClampNullable(float? value, float min, float max) =>
            value.HasValue ? Math.Clamp(value.Value, min, max) : null;

        private static string NormalizeCountry(string? value)
        {
            var v = (value ?? string.Empty).Trim().ToUpperInvariant();
            return v.Length > 3 ? v[..3] : v;
        }

        private void SetField<T>(ref T field, T value)
        {
            if (Equals(field, value)) return;
            field = value;
            OnPropertyChanged();
        }

        private void OnPropertyChanged([System.Runtime.CompilerServices.CallerMemberName] string? propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }

        public override string ToString() => $"{Name} ({Country})";
    }
}
