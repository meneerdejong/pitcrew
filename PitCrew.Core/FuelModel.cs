using System;
using System.Collections.Generic;
using System.Linq;

namespace PitCrewSharp.Core
{
    /// <summary>
    /// Houdt het brandstofverbruik bij en leidt daar de strategie uit af:
    /// liter per ronde, ronden tot leeg, en tijd tot leeg.
    ///
    /// Eén plek voor die rekensom, want twee dingen willen hem: Carlo, die de
    /// strategie doet, en de HUD, die het onder de brandstofmeter toont. Dat ze
    /// dezelfde bron delen voorkomt dat de coach iets anders zegt dan het scherm
    /// laat zien.
    ///
    /// Alles in liters. De eerdere rekenwijze in tankfracties liep uit de hand
    /// zodra het verbruik bijna nul mat - "2200 ronden op 16 liter". Liter in de
    /// tank gedeeld door liter per ronde kan dat niet.
    /// </summary>
    public sealed class FuelModel
    {
        // Een klein gemiddelde over de laatste ronden: één trage ronde in het
        // verkeer mag de schatting niet omgooien, maar hij moet wel meebewegen
        // als je zuiniger of gulziger gaat rijden.
        private const int Window = 5;

        // Onder deze drempel is het geen meting maar ruis; daarboven geen echte
        // ronde (een tankbeurt, of een sprong in de data).
        private const float MinPerLap = 0.05f;
        private const float MaxPerLap = 20f;
        private const float SpikeFactor = 1.5f;

        private readonly Queue<float> _perLap = new();
        private readonly Queue<float> _lapSeconds = new();

        private int _lastLapsCompleted = -1;
        private float _lastLapFuel = -1f;

        // Deze ronde telt niet mee: er werd door de pitstraat gereden of
        // bijgetankt. Met de begrenzer aan en stilstaan in de box verbruikt
        // een in- of uitronde veel minder, en dat trok het gemiddelde omlaag.
        private bool _lapDirty;

        /// <summary>Gemiddeld verbruik in liter per ronde, of 0 als nog onbekend.</summary>
        public float LitresPerLap => _perLap.Count > 0 ? WindowMean() : 0f;

        /// <summary>
        /// One lap far above the others in the window does not count: a tank that was changed in the garage reads as 18 litres
        /// in one lap, and made the plan call for 7 l/lap for five laps at 1.9 (9 November 2026, over the archive). Two such laps
        /// are a real change and count, so a car that starts burning more is still followed.
        /// </summary>
        private float WindowMean()
        {
            if (_perLap.Count >= 3)
            {
                float middle = _perLap.OrderBy(x => x).ElementAt(_perLap.Count / 2);
                float limit = middle * SpikeFactor;
                if (_perLap.Count(x => x > limit) == 1) return _perLap.Where(x => x <= limit).Average();
            }
            return _perLap.Average();
        }

        // Alle hele ronden van de sessie, voor de mediaan.
        private readonly List<float> _allLaps = new();

        /// <summary>
        /// Het verbruik van een gewone ronde over de hele sessie (de mediaan).
        /// Voor het plan van een volgende race: een paar ronden brandstof
        /// sparen of in het verkeer aan het eind trekken het niet omlaag,
        /// zoals ze het gemiddelde van de laatste ronden wel doen.
        /// </summary>
        public float MedianLitresPerLap
        {
            get
            {
                if (_allLaps.Count < 3) return LitresPerLap;
                var sorted = _allLaps.OrderBy(x => x).ToList();
                return sorted[sorted.Count / 2];
            }
        }

        /// <summary>Gemiddelde rondetijd in seconden, of 0 als nog onbekend.</summary>
        public float AverageLapSeconds => _lapSeconds.Count > 0 ? _lapSeconds.Average() : 0f;

        /// <summary>Pas betrouwbaar zodra er ten minste één volle ronde gemeten is.</summary>
        public bool HasEstimate => _perLap.Count >= 1 && LitresPerLap > MinPerLap;

        /// <summary>Ronden die de huidige tank nog meegaat, of -1 als onbekend.</summary>
        public float LapsTillEmpty(float currentLitres)
            => HasEstimate ? Math.Max(0f, currentLitres) / LitresPerLap : -1f;

        /// <summary>Seconden die de huidige tank nog meegaat, of -1 als onbekend.</summary>
        public float SecondsTillEmpty(float currentLitres)
        {
            var laps = LapsTillEmpty(currentLitres);
            var lap = AverageLapSeconds;
            return laps >= 0 && lap > 0 ? laps * lap : -1f;
        }

        /// <summary>
        /// Bijwerken per telemetrie-tik. Meet het verbruik zodra er een ronde
        /// bij komt: het verschil in liters sinds de vorige ronde.
        /// </summary>
        public void Update(float fuelLitres, int lapsCompleted, float lastLapSeconds)
            => Update(fuelLitres, lapsCompleted, lastLapSeconds, inPitLane: false);

        /// <summary>
        /// Als hierboven, maar weet of de auto in de pitstraat is: een ronde
        /// waarin dat zo was telt niet mee voor het gemiddelde.
        /// </summary>
        public void Update(float fuelLitres, int lapsCompleted, float lastLapSeconds, bool inPitLane)
        {
            // Eerste keer: alleen onthouden waar we staan. De eerste ronde is
            // meestal niet heel (uit de box, of halverwege ingestapt).
            if (_lastLapsCompleted < 0)
            {
                _lastLapsCompleted = lapsCompleted;
                _lastLapFuel = fuelLitres;
                _lapDirty = true;
                return;
            }

            if (inPitLane) _lapDirty = true;

            // Bijgetankt (of de tank sprong omhoog): opnieuw beginnen te meten,
            // niet als negatief verbruik boeken. Het stuk tot de streep is geen
            // hele ronde meer.
            if (fuelLitres > _lastLapFuel + 1f)
            {
                _lastLapFuel = fuelLitres;
                _lastLapsCompleted = lapsCompleted;
                _lapDirty = true;
                return;
            }

            // De rondeteller ging terug zonder tankbeurt (een herstart, of AMS2 na de garage): vanaf hier opnieuw meten. Anders
            // telde geen enkele ronde mee tot de teller weer boven de oude stand kwam.
            if (lapsCompleted < _lastLapsCompleted)
            {
                _lastLapFuel = fuelLitres;
                _lastLapsCompleted = lapsCompleted;
                _lapDirty = true;
                return;
            }

            if (lapsCompleted > _lastLapsCompleted)
            {
                var gebruikt = _lastLapFuel - fuelLitres;
                bool heleRonde = !_lapDirty && lapsCompleted == _lastLapsCompleted + 1;
                _lapDirty = inPitLane;
                if (heleRonde && gebruikt > MinPerLap && gebruikt < MaxPerLap)
                {
                    _perLap.Enqueue(gebruikt);
                    while (_perLap.Count > Window) _perLap.Dequeue();
                    _allLaps.Add(gebruikt);

                    if (lastLapSeconds > 0)
                    {
                        _lapSeconds.Enqueue(lastLapSeconds);
                        while (_lapSeconds.Count > Window) _lapSeconds.Dequeue();
                    }
                }

                _lastLapFuel = fuelLitres;
                _lastLapsCompleted = lapsCompleted;
            }
        }

        /// <summary>Schoon voor een nieuwe sessie.</summary>
        public void Reset()
        {
            _perLap.Clear();
            _allLaps.Clear();
            _lapSeconds.Clear();
            _lastLapsCompleted = -1;
            _lastLapFuel = -1f;
            _lapDirty = false;
        }
    }
}
