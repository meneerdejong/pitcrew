using System.ComponentModel;
using System.Text.Json.Serialization;
using System.Runtime.CompilerServices;

namespace PitCrewSharp.Core.Championship
{
    /// <summary>Hoe de baan van een ronde is ingevuld.</summary>
    public enum RoundTrackSource
    {
        Unset,
        Chosen,
        Random,
        Detected,
    }

    /// <summary>Planning voor één ronde van het kampioenschap: welke baan, hoeveel ronden,
    /// weer en vrije notities. Puur informatief — wordt getoond in het rondepaneel en
    /// opgeslagen bij het seizoen, maar nergens naar het spel geëxporteerd.</summary>
    public sealed class SeasonRound : INotifyPropertyChanged
    {
        private int _roundNumber;
        private string _trackKey = string.Empty;
        private RoundTrackSource _trackSource = RoundTrackSource.Unset;
        private int _laps;

        // Een gewoon weekend is kwalificatie plus race; een vrije training zet je
        // er zelf bij. Puur planning - PitCrew stelt de sessies niet in AMS2 in.
        private bool _hasPractice;
        private bool _hasQualifying = true;
        private bool _hasRace = true;

        public int RoundNumber
        {
            get => _roundNumber;
            set => SetField(ref _roundNumber, value);
        }

        public string TrackKey
        {
            get => _trackKey;
            set
            {
                if (!SetField(ref _trackKey, value ?? string.Empty)) return;
                // De leesbare naam hangt hieraan, dus het raster moet die ook opnieuw lezen.
                OnPropertyChanged(nameof(TrackDisplay));
            }
        }

        /// <summary>Hoeveel ronden de race duurt. Nul betekent: nog niet ingevuld.</summary>
        public int Laps
        {
            get => _laps;
            set => SetField(ref _laps, value < 0 ? 0 : value);
        }

        /// <summary>Wordt er een vrije training gereden dit weekend?</summary>
        public bool HasPractice
        {
            get => _hasPractice;
            set => SetField(ref _hasPractice, value);
        }

        /// <summary>Wordt er gekwalificeerd, of start iedereen op volgorde van de stand?</summary>
        public bool HasQualifying
        {
            get => _hasQualifying;
            set => SetField(ref _hasQualifying, value);
        }

        /// <summary>De race zelf. Uit zetten kan, bijvoorbeeld voor een testweekend.</summary>
        public bool HasRace
        {
            get => _hasRace;
            set => SetField(ref _hasRace, value);
        }

        public string Weather { get; set; } = "Droog";
        public string Notes { get; set; } = string.Empty;
        public bool Completed { get; set; }

        // ── Race-instellingen voor Carlo (zie ToRacePlan) ──
        private int _raceMinutes;
        private float _fuelMultiplier = 1f;
        private float _tyreWearMultiplier = 1f;
        private int _mandatoryStops;
        private bool _mandatoryTyreChange;
        private bool _refuellingAllowed = true;
        private int _weatherChangeLap;

        /// <summary>Een race op tijd in plaats van op ronden. Nul: de race gaat op ronden.</summary>
        public int RaceMinutes
        {
            get => _raceMinutes;
            set => SetField(ref _raceMinutes, value < 0 ? 0 : value);
        }

        /// <summary>Brandstofverbruik zoals in de race-instellingen (0 = uit, 1 = normaal).</summary>
        public float FuelMultiplier
        {
            get => _fuelMultiplier;
            set => SetField(ref _fuelMultiplier, value < 0 ? 0 : value);
        }

        /// <summary>Bandenslijtage zoals in de race-instellingen (0 = uit, 1 = normaal).</summary>
        public float TyreWearMultiplier
        {
            get => _tyreWearMultiplier;
            set => SetField(ref _tyreWearMultiplier, value < 0 ? 0 : value);
        }

        public int MandatoryStops
        {
            get => _mandatoryStops;
            set => SetField(ref _mandatoryStops, Math.Clamp(value, 0, 5));
        }

        public bool MandatoryTyreChange
        {
            get => _mandatoryTyreChange;
            set => SetField(ref _mandatoryTyreChange, value);
        }

        public bool RefuellingAllowed
        {
            get => _refuellingAllowed;
            set => SetField(ref _refuellingAllowed, value);
        }

        /// <summary>Rond welke ronde het weer omslaat (bij "Regen verwacht" / "Droogt op"). Nul: onbekend.</summary>
        public int WeatherChangeLap
        {
            get => _weatherChangeLap;
            set => SetField(ref _weatherChangeLap, value < 0 ? 0 : value);
        }

        /// <summary>De weerkeuzes in de kalender, in de volgorde van de keuzelijst.</summary>
        [JsonIgnore]
        public static IReadOnlyList<string> WeatherOptions { get; } = new[] { "Droog", "Nat", "Regen verwacht", "Droogt op" };

        /// <summary>
        /// Wat Carlo over deze race moet weten. Alleen als de race ook echt
        /// ingevuld is (ronden of minuten); anders null.
        /// </summary>
        public Strategy.RacePlan? ToRacePlan()
        {
            if (!HasRace || (Laps <= 0 && RaceMinutes <= 0)) return null;
            return new Strategy.RacePlan
            {
                LengthKind = RaceMinutes > 0 ? Strategy.RaceLength.Minutes : Strategy.RaceLength.Laps,
                Laps = Laps,
                Minutes = RaceMinutes,
                FuelMultiplier = FuelMultiplier,
                TyreWearMultiplier = TyreWearMultiplier,
                RefuellingAllowed = RefuellingAllowed,
                MandatoryStops = MandatoryStops,
                MandatoryTyreChange = MandatoryTyreChange,
                Weather = (Weather ?? "").Trim().ToLowerInvariant() switch
                {
                    "nat" => Strategy.WeatherForecast.Wet,
                    "regen verwacht" or "regen" => Strategy.WeatherForecast.RainExpected,
                    "droogt op" or "opdrogend" => Strategy.WeatherForecast.DryingExpected,
                    _ => Strategy.WeatherForecast.Dry,
                },
                WeatherChangeLap = WeatherChangeLap,
                Source = $"kampioenschap ronde {RoundNumber}",
            };
        }

        /// <summary>
        /// Waar de baan van deze ronde vandaan komt: door de speler gekozen, at
        /// random gevuld, of overgenomen uit wat AMS2 zelf meldde toen de sessie
        /// begon. Puur om te tonen - zo is te zien welke rondes nog aandacht
        /// nodig hebben en welke het spel zelf al heeft ingevuld.
        /// </summary>
        public RoundTrackSource TrackSource
        {
            get => _trackSource;
            set
            {
                if (!SetField(ref _trackSource, value)) return;
                OnPropertyChanged(nameof(Source));
            }
        }

        /// <summary>
        /// De baannaam zoals een mens hem kent. Het raster toont deze in plaats
        /// van TrackKey: dat is de interne sleutel van AMS2 en leest als
        /// "Circuit_de_Catalunya_GP".
        /// </summary>
        [JsonIgnore]
        public string TrackDisplay =>
            string.IsNullOrWhiteSpace(TrackKey)
                ? string.Empty
                : TrackDatabase.Find(TrackKey)?.Display ?? TrackKey;

        /// <summary>Leesbare vorm van <see cref="TrackSource"/> voor het kalenderoverzicht.</summary>
        [JsonIgnore]
        public string Source => TrackSource switch
        {
            RoundTrackSource.Detected => "uit AMS2",
            RoundTrackSource.Chosen => "gekozen",
            RoundTrackSource.Random => "willekeurig",
            _ => string.Empty,
        };

        /// <summary>Leesbare planningstekst voor het rondepaneel, bijv. "Interlagos GP (20 ronden, Droog)".</summary>
        public string Describe()
        {
            if (string.IsNullOrWhiteSpace(TrackKey)) return "nog niet gepland";

            var track = TrackDatabase.Find(TrackKey)?.Display ?? TrackKey;
            var details = new List<string>();
            if (RaceMinutes > 0) details.Add($"{RaceMinutes} minuten");
            else if (Laps > 0) details.Add($"{Laps} ronden");
            if (!string.IsNullOrWhiteSpace(Weather)) details.Add(Weather);

            return details.Count > 0 ? $"{track} ({string.Join(", ", details)})" : track;
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        private void OnPropertyChanged([CallerMemberName] string? name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

        private bool SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
        {
            if (EqualityComparer<T>.Default.Equals(field, value)) return false;
            field = value;
            OnPropertyChanged(name);
            return true;
        }
    }

    /// <summary>Vult een kalender aan met willekeurige, unieke banen tot een gewenst aantal
    /// rondes — bestaande rondes (bijv. al voltooide) blijven ongemoeid staan.</summary>
    public static class CalendarGenerator
    {
        public static List<SeasonRound> Fill(IEnumerable<SeasonRound> existing, int roundCount, Random rng)
        {
            var rounds = existing.ToList();
            if (roundCount <= 0) return rounds;

            var have = rounds.Select(r => r.RoundNumber).ToHashSet();
            var pool = Shuffled(TrackDatabase.All.Select(t => t.Key).ToList(), rng);
            if (pool.Count == 0) return rounds;

            var index = 0;
            for (var round = 1; round <= roundCount; round++)
            {
                if (have.Contains(round)) continue;

                rounds.Add(new SeasonRound
                {
                    RoundNumber = round,
                    TrackKey = pool[index % pool.Count],
                    TrackSource = RoundTrackSource.Random,
                });
                index++;
            }

            return rounds.OrderBy(r => r.RoundNumber).ToList();
        }

        private static List<string> Shuffled(List<string> items, Random rng)
        {
            for (var i = items.Count - 1; i > 0; i--)
            {
                var j = rng.Next(i + 1);
                (items[i], items[j]) = (items[j], items[i]);
            }
            return items;
        }
    }
}
