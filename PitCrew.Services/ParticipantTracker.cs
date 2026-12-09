using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;

namespace PitCrewSharp.Services
{
    /// <summary>
    /// Houdt het hele veld bij voor Fred en Ed: posities, gaten, tempo,
    /// pitstops, incidenten, uitvallers en de finish - van iedereen.
    ///
    /// De speler is hier gewoon een van de coureurs. Wie de speler is komt uit
    /// de telemetrie (PlayerName). De oude herkenning gebruikte de plek in de
    /// deelnemerslijst als plaats in het klassement; dan was de speler voor de
    /// tracker een willekeurige andere coureur, en meldde Fred de inhaalacties
    /// van de speler als "elders op de baan".
    ///
    /// Gaten worden gemeten zoals de tijdwaarneming dat doet: elke 100 meter
    /// een meetpunt, en het gat is het verschil in doorkomsttijd op hetzelfde
    /// punt. Afstand gedeeld door snelheid gaf in remzones onzin, en bij naast
    /// elkaar rijden "0,0 s".
    ///
    /// Inhalen, gevechten en pitstops tellen alleen in de race: in training en
    /// kwalificatie is de positie de volgorde op de tijdenlijst, en wie een
    /// snellere ronde rijdt "haalt" dan niemand in.
    ///
    /// Inhaalacties van de speler zelf meldt de tracker niet: die ziet
    /// <see cref="RaceCommentary"/> aan de eigen positie van de speler, ook in
    /// spellen zonder deelnemerslijst.
    /// </summary>
    public class ParticipantTracker
    {
        // --- Gebeurtenissen ---

        public class OvertakeEvent
        {
            /// <summary>The class of both cars in a multiclass race (empty otherwise); NewPosition is then the place in that class.</summary>
            public string Class { get; set; } = "";
            public string OvertakerName { get; set; } = "";
            public string PassedName { get; set; } = "";
            public int NewPosition { get; set; }
            public float LapDistance { get; set; }
            /// <summary>Hoeveel sneller de inhaler per ronde was, als dat bekend is.</summary>
            public float? PaceDelta { get; set; }
        }

        public class BattleEvent
        {
            /// <summary>Voorop.</summary>
            public string Driver1Name { get; set; } = "";
            /// <summary>Erachter.</summary>
            public string Driver2Name { get; set; } = "";
            /// <summary>Place of the front car, in its class in a multiclass race.</summary>
            public int Position { get; set; }
            public string Class { get; set; } = "";
            public float GapSeconds { get; set; }
            public float LapDistance { get; set; }
            /// <summary>Hoeveel ronden ze al zo dicht bij elkaar rijden.</summary>
            public int Laps { get; set; }
            /// <summary>Hoeveel sneller de achterste per ronde is (negatief: de voorste).</summary>
            public float? PaceDelta { get; set; }
            public bool InvolvesPlayer { get; set; }
        }

        public class FastestLapEvent
        {
            public string DriverName { get; set; } = "";
            public float LapTime { get; set; }
            public float PreviousTime { get; set; }
            public string PreviousDriver { get; set; } = "";
            public bool IsPlayer { get; set; }
            /// <summary>The class, when this is the fastest lap of a class in a multiclass race (not of the whole field).</summary>
            public string Class { get; set; } = "";
        }

        public class DriverEvent
        {
            public string DriverName { get; set; } = "";
            /// <summary>Place, in the class in a multiclass race.</summary>
            public int Position { get; set; }
            public bool IsPlayer { get; set; }
            public string Class { get; set; } = "";
        }

        /// <summary>
        /// Iemand in de problemen, met naam. Precies wat een commentator meldt:
        /// wie draait er, wie zakt weg, wie staat stil - niet "er is een
        /// incident" maar "{naam} gaat de fout in".
        /// </summary>
        public class IncidentEvent
        {
            public string DriverName { get; set; } = "";
            public int Position { get; set; }
            /// <summary>"crash" (two or more cars at once), "contact" (with <see cref="OtherName"/>), "spin", "moment" (a big
            /// moment, caught), "slowing", "dropped".</summary>
            public string Kind { get; set; } = "";
            public bool IsPlayer { get; set; }
            public string Class { get; set; } = "";
            /// <summary>The other car in a contact or crash.</summary>
            public string OtherName { get; set; } = "";
            public bool OtherIsPlayer { get; set; }
            /// <summary>Cars caught up in a crash.</summary>
            public int Count { get; set; } = 1;
            /// <summary>Where it happened (lap distance), for the corner.</summary>
            public float LapDistance { get; set; } = -1;
        }

        public class FinishEvent
        {
            public string DriverName { get; set; } = "";
            public int Position { get; set; }
            public bool IsPlayer { get; set; }
            /// <summary>Startplek, 0 als die niet bekend is.</summary>
            public int GridPosition { get; set; }
            public int LapsLed { get; set; }
            /// <summary>Achterstand op de winnaar over de streep.</summary>
            public float? GapToWinner { get; set; }
            /// <summary>The class in a multiclass race (Position is then the place in the class).</summary>
            public string Class { get; set; } = "";
            /// <summary>First of his class over the line, in a multiclass race.</summary>
            public bool ClassWinner { get; set; }
        }

        /// <summary>Een coureur zoals Fred en Ed hem zien.</summary>
        public sealed record Driver(
            string Name, int Position, int Grid, int LapsCompleted, float BestLap, float? Pace,
            bool InPit, int PitStops, int LapsLed, bool IsPlayer, bool Finished,
            string Class = "", int ClassPosition = 0, string VehicleId = "");

        public event EventHandler<OvertakeEvent>? OnOvertake;
        public event EventHandler<BattleEvent>? OnBattle;
        public event EventHandler<FastestLapEvent>? OnFastestLap;
        public event EventHandler<DriverEvent>? OnDriverRetired;
        public event EventHandler<DriverEvent>? OnDriverPitting;
        public event EventHandler<DriverEvent>? OnDriverLeftPits;
        public event EventHandler<IncidentEvent>? OnIncident;
        public event EventHandler<FinishEvent>? OnDriverFinished;
        /// <summary>De leider is over de streep: het rondenummer dat hij net afmaakte.</summary>
        public event EventHandler<int>? OnLeaderLap;

        /// <summary>De klok. Standaard de echte tijd; een simulatie geeft hier de speltijd.</summary>
        public Func<DateTime> Clock { get; set; } = () => DateTime.Now;
        private DateTime Now => Clock();

        // --- Per coureur ---
        private sealed class TrackedDriver
        {
            public string Name = "";
            public string VehicleId = "";
            public int Position, PreviousPosition;
            /// <summary>The class, and the place that counts: in the class in a multiclass race, overall otherwise.</summary>
            public string Class = "";
            public int Rank, PreviousRank, RacingRank;
            public int Grid;
            public float LapDistance;
            public float Speed;
            public int LapsCompleted;
            public float BestLap;
            public readonly List<float> Laps = new();
            public bool PittedThisLap;
            public bool InPit, WasInPit;
            public int PitStops;
            public bool Active;
            public RaceState State;
            public DateTime LastSeen;
            public bool Retired, Finished;
            public bool ReturnBaseline;
            public int LapsLed;

            // Tijdwaarneming: doorkomsttijden per meetpunt (seconden sinds de start van de sessie).
            public float[] Cross = Array.Empty<float>();
            public float[] PrevCross = Array.Empty<float>();
            public float[] PointSpeed = Array.Empty<float>();
            public float RefSpeed;      // snelheid op dit stuk baan een ronde eerder
            public float LastDist = float.NaN;
            public float LastTime;

            // Gevecht met de auto voor hem.
            public string BattleWith = "";
            public DateTime BattleSince;
            public int BattleSinceLap;
            public DateTime BattleReported = DateTime.MinValue;

            public DateTime LastIncident = DateTime.MinValue;
            /// <summary>What the last incident was ("spin", "contact", ...) and with whom (contact, crash).</summary>
            public string LastIncidentKind = "", LastIncidentWith = "";
            /// <summary>Last time he was near the player at well under the player's speed, and how fast he was then.</summary>
            public DateTime SlowNearPlayerAt = DateTime.MinValue, SlowNearPlayerSince = DateTime.MinValue;
            public float SlowNearPlayerSpeed;
            /// <summary>Since when he has been well below his own speed over this stretch a lap ago (MinValue: not slow).</summary>
            public DateTime SlowSince = DateTime.MinValue;
            /// <summary>Speed against a lap ago at the last check: a sudden drop is from about normal to far below in one check.</summary>
            public float LastRatio = 1f;
            public float LastSpeed;
            /// <summary>When the speed suddenly fell away (MinValue: not now), and whether that has been reported.</summary>
            public DateTime SuddenAt = DateTime.MinValue;
            public bool SuddenSaid;
            public DateTime LeftPits = DateTime.MinValue;
            public int RacingPosition;   // de laatste plaats terwijl hij nog reed
            public bool ClassFinished;
        }

        private sealed class PendingSwap
        {
            public string Overtaker = "", Passed = "";
            public int Position;
            public DateTime Since;
            public float LapDistance;
        }

        private readonly Dictionary<string, TrackedDriver> _drivers = new();
        private readonly Dictionary<string, TrackedDriver> _vehicles = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _nameAliases = new(StringComparer.Ordinal);
        private readonly Queue<string> _aliasOrder = new();
        private const int MAX_NAME_ALIASES = 512;
        private readonly List<PendingSwap> _swaps = new();
        private float _sessionFastestLap;
        private string _sessionFastestDriver = "";
        private DateTime _lastEvents = DateTime.MinValue;
        private DateTime _sessionStart = DateTime.MinValue;
        private float _trackLength;
        private int _points;
        private float _spacing;

        // The opening lap has no lap before it to measure a car against: then the field is the measure, the three latest
        // speeds of any car at each point since the green flag (26 October 2026: incidents on lap one, the turn-one crash
        // included, were never seen, because a car only counted from its second lap).
        private DateTime _greenAt = DateTime.MinValue;
        private float[] _fieldSpeed = Array.Empty<float>();
        private const int FIELD_SPEEDS = 3;
        /// <summary>After the green this long (s) the field is spread enough to tell a car in trouble from a slow getaway.</summary>
        private const double START_SETTLE = 15;
        private string _playerName = "";
        private bool _isRace;
        private bool _gridSeen;
        private float _winnerLine = -1;
        private int _passes;

        /// <summary>Where the cars turn into the pit lane, as seen when one of them did (NaN: not seen yet).</summary>
        private float _pitEntryDistance = float.NaN;

        private const float POINT_SPACING = 100f;
        private const float BATTLE_GAP = 0.8f;             // seconden
        private const double BATTLE_CONFIRM = 8;            // zo lang dicht bij elkaar voor het een gevecht is
        private const double BATTLE_REPEAT = 120;           // hetzelfde gevecht niet vaker melden
        private const double SWAP_CONFIRM = 2;              // een inhaalactie moet even blijven staan
        private const double INCIDENT_PER_DRIVER = 30;
        private const double INCIDENT_STOPPED_FOR = 1.5;    // seconds (almost) standing still before it is a spin
        // Seconds well below the speed of a lap ago before it is "slowing". Measured on the player's own stops: the pit-mode flag
        // rises only at the pit entry line, after about six seconds of braking down to 50-60 km/h, and until then the car looks
        // like one in trouble. The zone before the pit entry (below) catches it once a car has been seen to enter; this covers
        // the first one, and slowdowns that really are trouble last longer.
        private const double INCIDENT_SLOWING_FOR = 7;
        // A sudden drop: from at least SUDDEN_FROM of the speed a lap ago to below SUDDEN_TO of it from one check to the next
        // (about a second). Braking for a corner does not do that: the reference is the car's own speed at this spot a lap ago.
        private const float SUDDEN_FROM = 0.7f;
        private const float SUDDEN_TO = 0.4f;
        private const float CONTACT_METERS = 12f;          // another car this close when the speed falls away: contact
        private const float CRASH_METERS = 250f;           // cars falling away this close together within CRASH_SECONDS: one crash
        private const double CRASH_SECONDS = 6;
        private const double MOMENT_AFTER = 2;             // back above MOMENT_RECOVERED of the speed this soon: a moment, caught
        private const float PIT_ENTRY_ZONE = 400f;          // metres before the pit entry: cars brake for the lane there
        private const double RETIRE_AFTER_GONE = 5;

        public string PlayerName => _playerName;
        public bool IsRace => _isRace;
        /// <summary>Live scoring may infer a retirement after disappearance; partial replay rows never prove a DNF.</summary>
        public bool InferRetirementWhenMissing { get; set; } = true;
        /// <summary>Of de startopstelling gezien is (anders is "plaatsen gewonnen" niet te zeggen).</summary>
        public bool GridKnown => _gridSeen;
        public bool HasField => _drivers.Count(d => d.Value.Active) >= 2;

        /// <summary>Wie er nog rijdt (of gefinisht is), op volgorde. Eens per seconde bijgewerkt.</summary>
        public IReadOnlyList<Driver> Field => _field ??= _drivers.Values
            .Where(d => d.Active && !d.Retired && d.Position > 0)
            .OrderBy(d => d.Position)
            .Select(Snapshot)
            .ToList();

        private List<Driver>? _field;

        public Driver? Get(string name) => Find(name) is { } d ? Snapshot(d) : null;

        /// <summary>A new driver name on the same native entry is no overtake, retirement or change of race leader.</summary>
        public bool SameVehicle(string oldName, string newName)
        {
            if (oldName.Length == 0 || newName.Length == 0) return false;
            if (oldName == newName) return true;
            var old = Find(oldName);
            var current = Find(newName);
            return old is { VehicleId.Length: > 0 } && current != null && old.VehicleId == current.VehicleId;
        }

        private TrackedDriver? Find(string name) => _drivers.TryGetValue(name, out var d) ? d
            : _nameAliases.TryGetValue(name, out var id) && _vehicles.TryGetValue(id, out d) ? d : null;

        private Driver Snapshot(TrackedDriver d) => new(
            d.Name, d.Position, d.Grid, d.LapsCompleted, d.BestLap, Pace(d),
            d.InPit, d.PitStops, d.LapsLed, d.Name == _playerName, d.Finished, d.Class, d.Rank, d.VehicleId);

        /// <summary>
        /// More than one class on the track (LMDh, GT3 and GT4 together, Spa, 1 October). Then a car of another class passing
        /// is traffic, not an overtake; places, battles and fastest laps count within the class. Fred called GT4 cars fighting
        /// for "P22" and an LMDh lapping a GT4 a position change.
        /// </summary>
        public bool Multiclass => _multiclass;
        private bool _multiclass;

        /// <summary>The classes on the track, the fastest first (by their best laps), for the intro and the class updates.</summary>
        public IReadOnlyList<string> Classes => _drivers.Values
            .Where(d => d.Active && d.Class.Length > 0)
            .GroupBy(d => d.Class)
            .OrderBy(g => g.Where(d => d.BestLap > 0).Select(d => d.BestLap).DefaultIfEmpty(float.MaxValue).Min())
            .ThenBy(g => g.Min(d => d.Position > 0 ? d.Position : int.MaxValue))
            .Select(g => g.Key)
            .ToList();

        /// <summary>
        /// Initialize tracker for a new session.
        /// </summary>
        public void StartSession(float trackLength, bool isRace)
        {
            _drivers.Clear();
            _vehicles.Clear();
            _nameAliases.Clear();
            _aliasOrder.Clear();
            _swaps.Clear();
            _sessionFastestLap = 0;
            _sessionFastestDriver = "";
            _lastEvents = DateTime.MinValue;
            _sessionStart = Now;
            _greenAt = DateTime.MinValue;
            Array.Clear(_fieldSpeed);
            _playerName = "";
            _isRace = isRace;
            _gridSeen = false;
            _winnerLine = -1;
            _passes = 0;
            _field = null;
            _multiclass = false;
            _classFastest.Clear();
            _mySpeedAt = Array.Empty<float>();
            _mySpeedLastLap = Array.Empty<float>();
            _mySpeedLap = -1;
            SetTrackLength(trackLength);
        }

        /// <summary>
        /// Reset all state.
        /// </summary>
        public void Reset() => StartSession(_trackLength, _isRace);

        private void SetTrackLength(float length)
        {
            if (length < 100 || Math.Abs(length - _trackLength) < 1 && _points > 0) return;
            _trackLength = length;
            _points = Math.Max(1, (int)(length / POINT_SPACING));
            _spacing = length / _points;
            _fieldSpeed = new float[_points * FIELD_SPEEDS];
            foreach (var d in _drivers.Values) ResetTiming(d);
        }

        private void ResetTiming(TrackedDriver d)
        {
            d.Cross = Enumerable.Repeat(-1f, _points).ToArray();
            d.PrevCross = Enumerable.Repeat(-1f, _points).ToArray();
            d.PointSpeed = new float[_points];
            d.RefSpeed = 0;
            d.LastDist = float.NaN;
        }

        private float Seconds => (float)(Now - _sessionStart).TotalSeconds;

        /// <summary>
        /// Elk meetmoment. De tijdwaarneming loopt op elk moment mee; de
        /// gebeurtenissen worden eens per seconde bekeken.
        /// </summary>
        public void Update(TelemetryData t)
        {
            if (t.Participants == null || t.Participants.Length < 2 && InferRetirementWhenMissing) return;
            if (t.TrackLength > 100) SetTrackLength(t.TrackLength);
            if (_points == 0) return;

            _isRace = t.SessionState is SessionState.Race or SessionState.FormationLap;
            IdentifyPlayer(t);

            float now = Seconds;
            foreach (var p in t.Participants)
            {
                if (!p.IsActive || string.IsNullOrEmpty(p.Name)) continue;
                var d = GetOrAdd(p);
                Time(d, p.CurrentLapDistance, p.Speed, p.PitMode != PitMode.None, now);
            }

            if ((Now - _lastEvents).TotalSeconds < 1.0) return;
            _lastEvents = Now;
            UpdateDrivers(t);
        }

        private void IdentifyPlayer(TelemetryData t)
        {
            if (!string.IsNullOrEmpty(t.PlayerName) && t.Participants.FirstOrDefault(p => p.IsActive && p.Name == t.PlayerName) is { } player)
            {
                _playerName = GetOrAdd(player).Name;
                return;
            }
            var byPosition = t.Participants.FirstOrDefault(p => p.IsActive && p.RacePosition == t.Position);
            if (byPosition != null && !string.IsNullOrEmpty(byPosition.Name)) _playerName = GetOrAdd(byPosition).Name;
        }

        private TrackedDriver GetOrAdd(ParticipantData p)
        {
            string id = p.VehicleId ?? "";
            if (id.Length > 0 && _vehicles.TryGetValue(id, out var vehicle))
            {
                Rename(vehicle, p.Name);
                PrepareReturn(vehicle, p);
                return vehicle;
            }
            if (_drivers.TryGetValue(p.Name, out var d) && (id.Length == 0 || d.VehicleId.Length == 0 || id == d.VehicleId))
            {
                if (id.Length > 0) { d.VehicleId = id; _vehicles[id] = d; }
                PrepareReturn(d, p);
                return d;
            }
            d = new TrackedDriver
            {
                Name = UniqueName(p.Name, id),
                VehicleId = id,
                Position = p.RacePosition,
                PreviousPosition = p.RacePosition,
                Class = p.CarClass ?? "",
                LapsCompleted = p.LapsCompleted,
                Active = true,
                LastSeen = Now,
                ReturnBaseline = !InferRetirementWhenMissing,
                InPit = !InferRetirementWhenMissing && p.PitMode != PitMode.None,
                WasInPit = !InferRetirementWhenMissing && p.PitMode != PitMode.None,
                PittedThisLap = !InferRetirementWhenMissing,
            };
            ResetTiming(d);
            _drivers[d.Name] = d;
            if (id.Length > 0) _vehicles[id] = d;
            return d;
        }

        private void PrepareReturn(TrackedDriver d, ParticipantData p)
        {
            if (InferRetirementWhenMissing || d.Active) return;
            // The omitted interval has no observed action. Establish current position/lap/pit state without inventing a
            // pass, a completed lap or a pit entry/exit between the last visible row and its return.
            d.Active = true;
            d.ReturnBaseline = true;
            d.Position = d.PreviousPosition = p.RacePosition;
            d.Rank = d.PreviousRank = 0;
            d.LapsCompleted = p.LapsCompleted;
            d.InPit = d.WasInPit = p.PitMode != PitMode.None;
            d.PittedThisLap = true;
            d.LastSeen = Now;
            ResetTiming(d);
            _field = null;
        }

        private string UniqueName(string name, string id, TrackedDriver? owner = null)
        {
            if (!_drivers.TryGetValue(name, out var existing) || existing == owner) return name;
            string qualified = $"{name} [{id}]";
            if (!_drivers.TryGetValue(qualified, out existing) || existing == owner) return qualified;
            // Distinct native IDs normally make this impossible; keep an ambiguous source from merging two entries.
            int suffix = 2;
            while (_drivers.ContainsKey(qualified + " " + suffix)) suffix++;
            return qualified + " " + suffix;
        }

        private void Rename(TrackedDriver d, string rawName)
        {
            string name = UniqueName(rawName, d.VehicleId, d);
            if (name == d.Name) return;
            string previous = d.Name;
            _drivers.Remove(previous);
            d.Name = name;
            _drivers[name] = d;
            if (!_nameAliases.ContainsKey(previous)) _aliasOrder.Enqueue(previous);
            _nameAliases[previous] = d.VehicleId;
            while (_aliasOrder.Count > MAX_NAME_ALIASES) _nameAliases.Remove(_aliasOrder.Dequeue());
            if (_playerName == previous) _playerName = name;
            foreach (var other in _drivers.Values)
            {
                if (other.BattleWith == previous) other.BattleWith = name;
                if (other.LastIncidentWith == previous) other.LastIncidentWith = name;
            }
            foreach (var swap in _swaps)
            {
                if (swap.Overtaker == previous) swap.Overtaker = name;
                if (swap.Passed == previous) swap.Passed = name;
            }
            _field = null;
        }

        /// <summary>Doorkomsten op de meetpunten tussen de vorige plek en nu.</summary>
        private void Time(TrackedDriver d, float dist, float speed, bool inPit, float now)
        {
            if (inPit || dist < 0 || dist > _trackLength)
            {
                d.LastDist = float.NaN;
                return;
            }
            if (!float.IsNaN(d.LastDist))
            {
                float moved = Forward(d.LastDist, dist);
                // Stilstaan, achteruit of een sprong: niet meten.
                if (moved > 0.01f && moved < 400f)
                {
                    int k = ((int)(d.LastDist / _spacing) + 1) % _points;
                    for (int n = 0; n < _points; n++)
                    {
                        float toPoint = Forward(d.LastDist, k * _spacing);
                        if (toPoint <= 0 || toPoint > moved) break;
                        float at = d.LastTime + (now - d.LastTime) * (toPoint / moved);
                        d.PrevCross[k] = d.Cross[k];
                        d.Cross[k] = at;
                        d.RefSpeed = d.PointSpeed[k];
                        d.PointSpeed[k] = speed;
                        if (_greenAt != DateTime.MinValue && _fieldSpeed.Length == _points * FIELD_SPEEDS)
                        {
                            // the oldest of the three goes
                            int at0 = k * FIELD_SPEEDS;
                            _fieldSpeed[at0 + 2] = _fieldSpeed[at0 + 1];
                            _fieldSpeed[at0 + 1] = _fieldSpeed[at0];
                            _fieldSpeed[at0] = speed;
                        }
                        k = (k + 1) % _points;
                    }
                }
            }
            // A field that arrives a few times a second and is copied into every frame in between (ACC's broadcasting: every
            // 250 ms against 20 frames a second) shows a car standing still for four frames and then jumping. Taking each
            // frame as a new measurement put the whole jump in the last 50 ms, so a crossing was timed up to 0.2 s late and
            // the gaps wandered. The measurement stands until the car has moved (or really stands still: half a second).
            if (float.IsNaN(d.LastDist) || Forward(d.LastDist, dist) > 0.01f || now - d.LastTime > 0.5f)
            {
                d.LastDist = dist;
                d.LastTime = now;
            }
        }

        private float Forward(float from, float to)
        {
            float d = (to - from) % _trackLength;
            return d < 0 ? d + _trackLength : d;
        }

        /// <summary>
        /// Het gat tussen twee coureurs zoals de tijdwaarneming het geeft, of
        /// null als het (nog) niet te meten is.
        /// </summary>
        public float? GapBetween(string ahead, string behind)
        {
            var a = Find(ahead); var b = Find(behind);
            if (a == null || b == null) return null;
            return Gap(a, b);
        }

        private float? Gap(TrackedDriver ahead, TrackedDriver behind)
        {
            if (_points == 0 || float.IsNaN(behind.LastDist)) return null;
            int k = (int)(behind.LastDist / _spacing) % _points;
            float tb = behind.Cross[k];
            if (tb < 0 || Seconds - tb > 30) return null;
            float ta = ahead.Cross[k] <= tb ? ahead.Cross[k] : ahead.PrevCross[k];
            if (ta < 0) return null;
            float gap = tb - ta;
            return gap is >= 0 and < 120 ? gap : null;
        }

        /// <summary>
        /// Het tempo: het gemiddelde van de laatste twee echte ronden. Een ronde
        /// met een spin of een moment erin is geen tempo; die tellen niet mee.
        /// </summary>
        private static float? Pace(TrackedDriver d)
        {
            if (d.Laps.Count < 2) return null;
            float best = d.Laps.Min();
            var real = d.Laps.Where(l => l <= best * 1.03f).ToList();
            return real.Count >= 2 ? (real[^1] + real[^2]) / 2f : null;
        }

        /// <summary>Hoeveel sneller a per ronde is dan b (positief: a is sneller).</summary>
        private float? PaceDelta(TrackedDriver a, TrackedDriver b) =>
            Pace(a) is float pa && Pace(b) is float pb ? pb - pa : null;

        private void UpdateDrivers(TelemetryData t)
        {
            // De eerste keer is de stand zoals we hem aantreffen: beste ronden,
            // pitstatus en uitvallers van voor we keken zijn geen nieuws.
            _quiet = _passes++ == 0;
            _field = null;

            var seen = new HashSet<string>();
            var finishedNow = new List<TrackedDriver>();
            UpdateRanks(t);
            foreach (var p in t.Participants)
            {
                if (!p.IsActive || string.IsNullOrEmpty(p.Name)) continue;
                var d = GetOrAdd(p);
                seen.Add(d.Name);

                d.PreviousPosition = d.Position;
                d.WasInPit = d.InPit;
                d.Position = p.RacePosition;
                if (!string.IsNullOrEmpty(p.CarClass)) d.Class = p.CarClass;
                d.LapDistance = p.CurrentLapDistance;
                d.Speed = p.Speed;
                d.InPit = p.PitMode != PitMode.None;
                if (d.InPit && !d.WasInPit && p.CurrentLapDistance >= 0) _pitEntryDistance = p.CurrentLapDistance;
                d.Active = true;
                d.State = p.RaceState;
                if (_isRace && p.RaceState == RaceState.Racing && _greenAt == DateTime.MinValue) _greenAt = Now;
                d.LastSeen = Now;
                if (d.InPit) d.PittedThisLap = true;
                if (!d.InPit && d.WasInPit) d.LeftPits = Now;
                if (p.RaceState == RaceState.Racing && p.RacePosition > 0) d.RacingPosition = p.RacePosition;

                // Startopstelling: de positie zolang de race nog niet begonnen is.
                if (_isRace && p.RaceState == RaceState.NotStarted && p.RacePosition > 0)
                {
                    d.Grid = p.RacePosition;
                    _gridSeen = true;
                }

                if (!d.ReturnBaseline && p.LapsCompleted > d.LapsCompleted)
                    LapCompleted(d, p);
                d.LapsCompleted = p.LapsCompleted;

                if (p.FastestLapTime > 0 && (d.BestLap <= 0 || p.FastestLapTime < d.BestLap - 0.0005f))
                {
                    d.BestLap = p.FastestLapTime;
                    // De startronde (staande start) is geen maatstaf voor de snelste ronde.
                    if (!_isRace || p.LapsCompleted >= 2)
                    {
                        bool previousQuiet = _quiet;
                        _quiet |= d.ReturnBaseline;
                        CheckFastestLap(d);
                        _quiet = previousQuiet;
                    }
                }

                if (_isRace && !d.Retired && !d.Finished &&
                    p.RaceState is RaceState.Retired or RaceState.DNF or RaceState.Disqualified)
                    Retire(d);

                if (_isRace && !d.Finished && p.RaceState == RaceState.Finished)
                {
                    if (d.ReturnBaseline) { d.Finished = true; d.ClassFinished = true; }
                    else finishedNow.Add(d);
                }
                d.ReturnBaseline = false;
            }

            // Twee auto's in dezelfde tel over de streep: in de volgorde van de
            // uitslag, niet die van de deelnemerslijst (anders "wint" de verkeerde).
            foreach (var d in finishedNow.OrderBy(d => d.Position))
                Finish(d);

            // Uit de lijst verdwenen: in de race is dat uitvallen (of de verbinding kwijt).
            foreach (var d in _drivers.Values)
            {
                if (seen.Contains(d.Name) || !d.Active) continue;
                if (!InferRetirementWhenMissing)
                {
                    d.Active = false;
                    d.BattleWith = "";
                    d.Laps.Clear();
                    ResetTiming(d);
                    _swaps.RemoveAll(s => s.Overtaker == d.Name || s.Passed == d.Name);
                    foreach (var other in _drivers.Values)
                        if (other.BattleWith == d.Name) other.BattleWith = "";
                    continue;
                }
                if ((Now - d.LastSeen).TotalSeconds < RETIRE_AFTER_GONE) continue;
                d.Active = false;
                if (_isRace && !d.Retired && !d.Finished) Retire(d);
            }

            // De stand is bijgewerkt: het overzicht opnieuw opbouwen als iemand erom vraagt.
            _field = null;

            if (!_isRace)
            {
                CheckIncidents(qualifying: t.SessionState == SessionState.Qualify);
                return;
            }

            CheckPitStops();
            CheckOvertakes();
            NoteSlowNearPlayer();
            CheckBattles();
            CheckIncidents(qualifying: false);
        }

        private bool _quiet;

        /// <summary>
        /// The place that counts for every car, from this tick's order: in a multiclass race the place within the class (a GT4
        /// in P22 overall is P4 in GT4), otherwise the overall place. Also whether there is more than one class.
        /// </summary>
        private void UpdateRanks(TelemetryData t)
        {
            var active = t.Participants.Where(p => p.IsActive && !string.IsNullOrEmpty(p.Name) && p.RacePosition > 0).ToList();
            _multiclass = active.Select(p => p.CarClass ?? "").Where(c => c.Length > 0).Distinct().Count() >= 2;
            foreach (var p in active)
            {
                var d = GetOrAdd(p);
                if (!string.IsNullOrEmpty(p.CarClass)) d.Class = p.CarClass;
                d.PreviousRank = d.Rank;
                d.Rank = _multiclass
                    ? 1 + active.Count(o => o.RacePosition < p.RacePosition && (o.CarClass ?? "") == (p.CarClass ?? ""))
                    : p.RacePosition;
                if (d.PreviousRank == 0 || d.ReturnBaseline) d.PreviousRank = d.Rank;
                if (p.RaceState == RaceState.Racing) d.RacingRank = d.Rank;
            }
        }

        private bool SameClass(TrackedDriver a, TrackedDriver b) => !_multiclass || a.Class == b.Class;

        private void Raise<T>(EventHandler<T>? handler, T e)
        {
            if (!_quiet) handler?.Invoke(this, e);
        }

        private void LapCompleted(TrackedDriver d, ParticipantData p)
        {
            // Rondetijd voor het tempo: geen startronde, geen in- of uitronde.
            if (p.LastLapTime > 0 && d.LapsCompleted >= 1 && !d.PittedThisLap)
            {
                d.Laps.Add(p.LastLapTime);
                if (d.Laps.Count > 4) d.Laps.RemoveAt(0);
            }
            d.PittedThisLap = d.InPit;

            if (_isRace && d.Position == 1 && !d.Finished)
            {
                d.LapsLed++;
                if (!_quiet) OnLeaderLap?.Invoke(this, p.LapsCompleted);
            }
        }

        /// <summary>Fastest lap per class in a multiclass race: the GT4 record never beats the LMDh one, but it is news in GT4.</summary>
        private readonly Dictionary<string, (float Time, string Driver)> _classFastest = new();

        private void CheckFastestLap(TrackedDriver d)
        {
            if (_multiclass && d.Class.Length > 0)
            {
                bool had = _classFastest.TryGetValue(d.Class, out var cls);
                if (!had || d.BestLap < cls.Time)
                {
                    _classFastest[d.Class] = (d.BestLap, d.Name);
                    // The overall record is reported below; this is for the other classes.
                    bool overall = _sessionFastestLap <= 0 || d.BestLap < _sessionFastestLap;
                    if (had && !overall)
                        Raise(OnFastestLap, new FastestLapEvent
                        {
                            DriverName = d.Name, LapTime = d.BestLap, PreviousTime = cls.Time, PreviousDriver = cls.Driver,
                            IsPlayer = d.Name == _playerName, Class = d.Class,
                        });
                }
            }
            if (_sessionFastestLap > 0 && d.BestLap >= _sessionFastestLap) return;

            // De allereerste tijd van de sessie is geen nieuws: er is nog niets om te verbeteren.
            bool wasSet = _sessionFastestLap > 0;
            var previous = _sessionFastestLap;
            var previousDriver = _sessionFastestDriver;
            _sessionFastestLap = d.BestLap;
            _sessionFastestDriver = d.Name;

            if (wasSet)
                Raise(OnFastestLap, new FastestLapEvent
                {
                    DriverName = d.Name,
                    LapTime = d.BestLap,
                    PreviousTime = previous,
                    PreviousDriver = previousDriver,
                    IsPlayer = d.Name == _playerName,
                });
        }

        private void Retire(TrackedDriver d)
        {
            d.Retired = true;
            Raise(OnDriverRetired, new DriverEvent
            {
                DriverName = d.Name,
                // Een uitvaller schuift in de lijst naar achteren: de plaats die telt is waar hij reed.
                Position = _multiclass ? (d.RacingRank > 0 ? d.RacingRank : d.Rank) : d.RacingPosition > 0 ? d.RacingPosition : d.Position,
                IsPlayer = d.Name == _playerName,
                Class = _multiclass ? d.Class : "",
            });
        }

        private void Finish(TrackedDriver d)
        {
            d.Finished = true;
            float? gap = null;
            float line = d.Cross.Length > 0 ? d.Cross[0] : -1;
            if (_winnerLine < 0) _winnerLine = line;
            else if (line >= _winnerLine) gap = line - _winnerLine;

            bool classWinner = _multiclass && d.Class.Length > 0
                               && !_drivers.Values.Any(o => o != d && o.ClassFinished && o.Class == d.Class);
            d.ClassFinished = true;
            Raise(OnDriverFinished, new FinishEvent
            {
                DriverName = d.Name,
                Position = _multiclass ? d.Rank : d.Position,
                Class = _multiclass ? d.Class : "",
                ClassWinner = classWinner,
                IsPlayer = d.Name == _playerName,
                GridPosition = d.Grid,
                LapsLed = d.LapsLed,
                GapToWinner = gap,
            });
        }

        private void CheckPitStops()
        {
            foreach (var d in _drivers.Values)
            {
                if (!d.Active || d.Retired || d.Finished || d.Name == _playerName) continue;

                if (d.InPit && !d.WasInPit)
                {
                    d.PitStops++;
                    Raise(OnDriverPitting, new DriverEvent
                    {
                        DriverName = d.Name, Position = _multiclass ? d.PreviousRank : d.PreviousPosition, Class = _multiclass ? d.Class : "",
                    });
                }
                else if (!d.InPit && d.WasInPit && d.PitStops > 0)
                {
                    Raise(OnDriverLeftPits, new DriverEvent
                    {
                        DriverName = d.Name, Position = _multiclass ? d.Rank : d.Position, Class = _multiclass ? d.Class : "",
                    });
                }
            }
        }

        /// <summary>
        /// Twee coureurs die van plaats wisselen, zonder pits ertussen. Het moet
        /// twee tellen blijven staan: naast elkaar door een bocht wisselt de
        /// volgorde soms een paar keer.
        /// </summary>
        private void CheckOvertakes()
        {
            // In a multiclass race by the place in the class: a car of another class going by is traffic, not an overtake.
            foreach (var d in _drivers.Values)
            {
                if (!Racing(d) || d.Name == _playerName) continue;
                if (d.Rank != d.PreviousRank - 1) continue;

                var passed = _drivers.Values.FirstOrDefault(o =>
                    o != d && Racing(o) && SameClass(o, d) && o.Rank == d.PreviousRank && o.PreviousRank == d.Rank);
                if (passed == null || passed.Name == _playerName) continue;

                _swaps.RemoveAll(s => s.Overtaker == passed.Name && s.Passed == d.Name);
                if (!_swaps.Any(s => s.Overtaker == d.Name && s.Passed == passed.Name))
                    _swaps.Add(new PendingSwap
                    {
                        Overtaker = d.Name, Passed = passed.Name, Position = d.Rank,
                        Since = Now, LapDistance = d.LapDistance,
                    });
            }

            foreach (var s in _swaps.ToList())
            {
                var a = _drivers.GetValueOrDefault(s.Overtaker);
                var b = _drivers.GetValueOrDefault(s.Passed);
                if (a == null || b == null || !Racing(a) || !Racing(b) || a.Rank > b.Rank)
                {
                    _swaps.Remove(s);
                    continue;
                }
                if ((Now - s.Since).TotalSeconds < SWAP_CONFIRM) continue;

                _swaps.Remove(s);
                Raise(OnOvertake, new OvertakeEvent
                {
                    OvertakerName = a.Name,
                    PassedName = b.Name,
                    NewPosition = a.Rank,
                    Class = _multiclass ? a.Class : "",
                    LapDistance = s.LapDistance,
                    PaceDelta = PaceDelta(a, b),
                });
            }
        }

        private const float NEAR_PLAYER_METERS = 150f;
        /// <summary>The player's speed per 10 m of the lap: this lap, and the lap before (the reference).</summary>
        private float[] _mySpeedAt = Array.Empty<float>(), _mySpeedLastLap = Array.Empty<float>();
        private int _mySpeedLap = -1;
        private const float SLOW_VS_PLAYER = 0.5f;         // under this share of the player's speed there: not racing him
        private const double SLOW_VS_PLAYER_FOR = 1.5;      // that long: a spin or a crippled car, not one slow corner

        /// <summary>
        /// The cars close to the player that go far slower than he does, right now: a car spinning or crawling in front is
        /// passed at twice its speed, a car fighting for the place is not. The incident check compares a car with its own speed
        /// a lap ago, which it does not trust in slow corners (no reference there), and a spin is only a spin after 1.5 s
        /// standing still: the place was taken before either (commentary-sim --spin-ahead, a spin at the hairpin).
        /// </summary>
        private void NoteSlowNearPlayer()
        {
            if (!_isRace || _trackLength < 100 || !_drivers.TryGetValue(_playerName, out var me) || me.InPit) return;
            int bins = (int)(_trackLength / 10f) + 1;
            if (_mySpeedAt.Length != bins) { _mySpeedAt = new float[bins]; _mySpeedLastLap = Array.Empty<float>(); }
            if (me.LapsCompleted != _mySpeedLap)
            {
                // A new lap: the one just driven becomes the reference (the first, from the grid, is not one).
                _mySpeedLastLap = _mySpeedLap >= 1 ? (float[])_mySpeedAt.Clone() : Array.Empty<float>();
                _mySpeedLap = me.LapsCompleted;
            }
            if (me.LapDistance >= 0 && me.LapDistance <= _trackLength) _mySpeedAt[(int)(me.LapDistance / 10f)] = me.Speed;
            if (_mySpeedLastLap.Length != bins) return;

            foreach (var d in _drivers.Values)
            {
                if (d == me || !d.Active || d.InPit || d.Retired || d.Finished || d.LapDistance < 0 || d.LapDistance > _trackLength) continue;
                float gap = MathF.Min(Forward(me.LapDistance, d.LapDistance), Forward(d.LapDistance, me.LapDistance));
                if (gap > NEAR_PLAYER_METERS) continue;
                // The player's own speed at that spot on his last full lap: a car braking for a corner the player brakes for too
                // is not slow. Comparing with the player's speed at the same moment, or on this lap, called a late-braking pass
                // "the chaos" (the player had just been through that spot faster, braking later).
                int i = (int)(d.LapDistance / 10f);
                var r = _mySpeedLastLap;
                float mine = MathF.Max(r[i], MathF.Max(r[Math.Max(0, i - 1)], r[Math.Min(bins - 1, i + 1)]));
                // And slow next to the player now: when the player crawls too (a yellow, a queue behind a crash) it says nothing.
                if (mine < 12f || d.Speed >= mine * SLOW_VS_PLAYER || d.Speed >= me.Speed * 0.6f)
                {
                    d.SlowNearPlayerSince = DateTime.MinValue;
                    continue;
                }
                if (d.SlowNearPlayerSince == DateTime.MinValue) d.SlowNearPlayerSince = Now;
                if ((Now - d.SlowNearPlayerSince).TotalSeconds < SLOW_VS_PLAYER_FOR) continue;
                d.SlowNearPlayerAt = Now;
                d.SlowNearPlayerSpeed = d.Speed;
            }
        }

        /// <summary>How long before a pass a spin, contact or sudden loss of speed still explains it (s).</summary>
        private const double GIFT_SECONDS = 15;

        /// <summary>
        /// Why <paramref name="name"/> just lost a place to the player, from his own speed and the incidents seen: "pit" (in or
        /// just out of the pit lane), "contact" (he and the player touched), "incident" (a spin, a crash, a sudden loss of speed:
        /// his speed against his own a lap ago at this spot fell away), "slow" (well below his own pace here, a problem), "battle"
        /// (no trouble, and the player had been within 0.8 s of him for at least 8 s: a fight won), or null (a clean pass).
        /// Jack and Fred praised every place the same way, also the ones handed over by a car spinning in front (9 Oct 2026).
        /// </summary>
        public string? WhyLostPlace(string name)
        {
            if (string.IsNullOrEmpty(name) || !_drivers.TryGetValue(name, out var d)) return null;
            if (d.InPit || d.WasInPit || (Now - d.LeftPits).TotalSeconds < 20) return "pit";
            if ((Now - d.LastIncident).TotalSeconds < GIFT_SECONDS)
                return d.LastIncidentKind == "contact" && d.LastIncidentWith == _playerName ? "contact" : "incident";
            if (d.SuddenAt != DateTime.MinValue && (Now - d.SuddenAt).TotalSeconds < GIFT_SECONDS) return "incident";
            if (d.SlowNearPlayerAt != DateTime.MinValue && (Now - d.SlowNearPlayerAt).TotalSeconds < GIFT_SECONDS)
                return d.SlowNearPlayerSpeed < 8f ? "incident" : "slow";
            if (d.SlowSince != DateTime.MinValue || d.LastRatio < 0.6f) return "slow";
            if (_drivers.TryGetValue(_playerName, out var me) && me.BattleWith == name
                && (Now - me.BattleSince).TotalSeconds >= BATTLE_CONFIRM) return "battle";
            return null;
        }

        /// <summary>The first of these that lost its place for a reason other than a clean pass or a fight (see
        /// <see cref="WhyLostPlace"/>), else "battle" if one was a fight, else null.</summary>
        public string? WhyLostPlaces(IEnumerable<string> names)
        {
            string? result = null;
            foreach (var n in names)
            {
                var why = WhyLostPlace(n);
                if (why is "pit" or "contact" or "incident" or "slow") return why;
                result ??= why;
            }
            return result;
        }

        private static bool Racing(TrackedDriver d) =>
            d.Active && !d.Retired && !d.Finished && !d.InPit && !d.WasInPit && d.Position > 0;

        /// <summary>Opeenvolgende plaatsen binnen 0,8 s, een tijdje lang. Met de speler erbij.</summary>
        private void CheckBattles()
        {
            // In a multiclass race two cars of the same class, one place apart in that class.
            var order = _drivers.Values.Where(Racing).OrderBy(d => _multiclass ? d.Class : "").ThenBy(d => d.Rank).ToList();
            for (int i = 0; i < order.Count - 1; i++)
            {
                var ahead = order[i];
                var behind = order[i + 1];
                if (!SameClass(ahead, behind) || behind.Rank != ahead.Rank + 1) continue;

                var gap = Gap(ahead, behind);
                if (gap is not float g || g >= BATTLE_GAP)
                {
                    if (behind.BattleWith == ahead.Name && gap is float open && open > BATTLE_GAP * 1.5f)
                        behind.BattleWith = "";
                    continue;
                }

                if (behind.BattleWith != ahead.Name)
                {
                    behind.BattleWith = ahead.Name;
                    behind.BattleSince = Now;
                    behind.BattleSinceLap = behind.LapsCompleted;
                    behind.BattleReported = DateTime.MinValue;
                    continue;
                }

                if ((Now - behind.BattleSince).TotalSeconds < BATTLE_CONFIRM) continue;
                if ((Now - behind.BattleReported).TotalSeconds < BATTLE_REPEAT) continue;

                behind.BattleReported = Now;
                Raise(OnBattle, new BattleEvent
                {
                    Driver1Name = ahead.Name,
                    Driver2Name = behind.Name,
                    Position = ahead.Rank,
                    Class = _multiclass ? ahead.Class : "",
                    GapSeconds = g,
                    LapDistance = ahead.LapDistance,
                    Laps = behind.LapsCompleted - behind.BattleSinceLap,
                    PaceDelta = PaceDelta(behind, ahead),
                    InvolvesPlayer = ahead.Name == _playerName || behind.Name == _playerName,
                });
            }
        }

        /// <summary>
        /// His speed a lap ago over the stretch ahead: the lowest of the next three measure points (0: not measured yet). The
        /// speed at the last point only made every braking zone look like trouble: a car that brakes from 260 to 90 km/h within
        /// a hundred metres is "below half" of the speed it had at the point behind it, lap after lap.
        /// </summary>
        private float ReferenceSpeed(TrackedDriver d)
        {
            if (_points == 0 || _spacing <= 0 || float.IsNaN(d.LastDist) || d.PointSpeed.Length != _points) return 0f;
            int k = (int)(d.LastDist / _spacing) % _points;
            // On the opening lap the car's own speeds ahead are from the grid or the formation lap: the field's instead
            if (_isRace && d.LapsCompleted < 1)
            {
                if (_fieldSpeed.Length != _points * FIELD_SPEEDS) return 0f;
                float field = float.MaxValue;
                for (int n = 1; n <= 3; n++)
                {
                    int at0 = (k + n) % _points * FIELD_SPEEDS;
                    float fastest = MathF.Max(_fieldSpeed[at0], MathF.Max(_fieldSpeed[at0 + 1], _fieldSpeed[at0 + 2]));
                    if (fastest > 0.5f) field = MathF.Min(field, fastest);
                }
                return field == float.MaxValue ? 0f : field;
            }
            float lowest = float.MaxValue;
            for (int n = 1; n <= 3; n++)
            {
                float v = d.PointSpeed[(k + n) % _points];
                if (v > 0.5f) lowest = MathF.Min(lowest, v);
            }
            return lowest == float.MaxValue ? 0f : lowest;
        }

        /// <summary>Within a few hundred metres before the pit entry, where every car that will stop is already slowing.</summary>
        private bool NearPitEntry(TrackedDriver d) =>
            !float.IsNaN(_pitEntryDistance) && _trackLength > 0 && Forward(d.LapDistance, _pitEntryDistance) < PIT_ENTRY_ZONE;

        /// <summary>
        /// Zoekt coureurs die net in de problemen zijn geraakt, en meldt wie.
        ///
        /// Drie signalen: stilstaan of bijna (spin, of van de baan), veel
        /// langzamer dan een ronde eerder op dezelfde plek (probleem), en in de
        /// race drie plaatsen of meer kwijt in een tel. De vergelijking met de
        /// eigen vorige ronde op dezelfde plek voorkomt dat een haarspeldbocht
        /// als drama klinkt.
        /// </summary>
        private void CheckIncidents(bool qualifying)
        {
            if (!_isRace && !qualifying) return;

            // Wie mag meedoen: in de race vanaf vijftien seconden na de groene vlag (op de grid en in de opstelronde staat of kruipt
            // iedereen, en bij de start trekt een auto wat trager op), en niet vlak na de pits (optrekken vanaf de pitstraat is
            // geen probleem). Op de eerste ronde meet het veld (ReferenceSpeed).
            bool settled = _greenAt != DateTime.MinValue && (Now - _greenAt).TotalSeconds >= START_SETTLE;
            var candidates = _drivers.Values.Where(d =>
                d.Active && !d.Retired && !d.Finished && !d.InPit &&
                (Now - d.LeftPits).TotalSeconds > 30 &&
                (!_isRace || d.State == RaceState.Racing && (d.LapsCompleted >= 1 || settled))).ToList();

            foreach (var d in candidates)
            {
                // Well below what he did over this stretch a lap ago, and not simply braking for the pit lane.
                float reference = ReferenceSpeed(d);
                bool known = reference > 20f && !NearPitEntry(d);
                float ratio = known ? d.Speed / reference : 1f;
                bool slow = known && ratio < 0.5f;
                if (!slow) d.SlowSince = DateTime.MinValue;
                else if (d.SlowSince == DateTime.MinValue) d.SlowSince = Now;

                // Suddenly: from about his normal speed here to far below it in one check (a second), or less than half the speed
                // of a second ago while well below normal. The reference is the slowest point of the next 300 m a lap ago, so just
                // before a corner it reads low: a car that fell from 76 to 23 m/s there was still "0.42" (the commentary simulator).
                // Braking for that corner does not halve the speed in a second and end up under half of the reference.
                bool halved = d.LastSpeed > 30f && d.Speed < d.LastSpeed * 0.45f && ratio < 0.5f;
                if (known && (d.LastRatio >= SUDDEN_FROM && ratio < SUDDEN_TO || halved))
                {
                    d.SuddenAt = Now;
                    d.SuddenSaid = false;
                }
                d.LastRatio = known ? ratio : 1f;
                d.LastSpeed = d.Speed;
            }

            // Crashes first: two or more cars whose speed fell away at about the same time and place. That is the action
            // (Laguna Seca, 2 October: 65 overtakes in the commentary, three spins), and it used to fall under the rule below.
            if (CheckCrash(candidates)) return;

            // Rijdt een groot deel van het veld ineens langzaam, dan is dat een
            // gele vlag of safety car, geen incident van een coureur.
            if (candidates.Count(d => d.SlowSince != DateTime.MinValue) >= 3) return;

            foreach (var d in candidates)
            {
                if ((Now - d.LastIncident).TotalSeconds < INCIDENT_PER_DRIVER) continue;

                string? kind = null;
                TrackedDriver? other = null;
                double slowFor = d.SlowSince != DateTime.MinValue ? (Now - d.SlowSince).TotalSeconds : 0;
                double sinceSudden = d.SuddenAt != DateTime.MinValue ? (Now - d.SuddenAt).TotalSeconds : double.MaxValue;
                if (!d.SuddenSaid && sinceSudden <= 1.5 && (other = Nearest(d, candidates)) != null) kind = "contact";
                else if (slowFor >= INCIDENT_STOPPED_FOR && d.Speed < 8f) kind = "spin";
                else if (!d.SuddenSaid && sinceSudden >= MOMENT_AFTER && sinceSudden < 8 && d.LastRatio > 0.6f) kind = "moment";
                else if (slowFor >= INCIDENT_SLOWING_FOR) kind = "slowing";
                else if (_isRace && !d.WasInPit && d.Rank - d.PreviousRank >= 3) kind = "dropped";
                if (kind == null) continue;

                d.LastIncident = Now;
                d.LastIncidentKind = kind;
                d.LastIncidentWith = other?.Name ?? "";
                d.SlowSince = DateTime.MinValue;
                d.SuddenSaid = true;
                if (other != null)
                {
                    other.LastIncident = Now;
                    other.LastIncidentKind = kind;
                    other.LastIncidentWith = d.Name;
                    other.SuddenSaid = true;
                }
                Raise(OnIncident, new IncidentEvent
                {
                    DriverName = d.Name,
                    Position = d.Rank > 0 ? d.Rank : d.Position,
                    Kind = kind,
                    IsPlayer = d.Name == _playerName,
                    Class = _multiclass ? d.Class : "",
                    OtherName = other?.Name ?? "",
                    OtherIsPlayer = other != null && other.Name == _playerName,
                    LapDistance = d.LapDistance,
                });
                return;   // een incident per tel
            }
        }

        /// <summary>
        /// The closest other car on the track within <see cref="CONTACT_METERS"/> that lost speed too: the one he touched. A car
        /// that drives past a spinning one at full speed was only there.
        /// </summary>
        private TrackedDriver? Nearest(TrackedDriver d, List<TrackedDriver> cars)
        {
            TrackedDriver? best = null;
            float bestGap = CONTACT_METERS;
            foreach (var o in cars)
            {
                if (o == d || o.LastRatio >= 0.85f) continue;
                float gap = MathF.Min(Forward(d.LapDistance, o.LapDistance), Forward(o.LapDistance, d.LapDistance));
                if (gap < bestGap) { bestGap = gap; best = o; }
            }
            return best;
        }

        /// <summary>
        /// Two or more cars whose speed fell away within <see cref="CRASH_SECONDS"/> and <see cref="CRASH_METERS"/> of each
        /// other, none reported yet: one crash, called once with the first two names and how many cars.
        /// </summary>
        private bool CheckCrash(List<TrackedDriver> candidates)
        {
            var fresh = candidates.Where(d => !d.SuddenSaid && d.SuddenAt != DateTime.MinValue
                                              && (Now - d.SuddenAt).TotalSeconds < CRASH_SECONDS
                                              && (Now - d.LastIncident).TotalSeconds >= INCIDENT_PER_DRIVER)
                                  .OrderBy(d => d.SuddenAt).ToList();
            foreach (var first in fresh)
            {
                var group = fresh.Where(o => MathF.Min(Forward(first.LapDistance, o.LapDistance), Forward(o.LapDistance, first.LapDistance)) < CRASH_METERS).ToList();
                if (group.Count < 2) continue;
                // Most of the field losing its speed at one place at one moment is no crash: it is a restart (every car back
                // on the grid), a full-course yellow or a pause in the game's data. "Chaos! 24 cars caught up" came twice in
                // one ACC race, each time at the second the driver restarted it (11 November 2026). Nothing is called, and
                // none of these cars gets an incident of its own from this either.
                if (group.Count > Math.Max(6, candidates.Count / 3))
                {
                    foreach (var g in group) { g.SuddenSaid = true; g.SlowSince = DateTime.MinValue; }
                    return true;
                }
                var second = group.First(g => g != first);
                // Two cars side by side or nose to tail: they touched. Three or more, or two apart: a crash.
                bool contact = group.Count == 2
                    && MathF.Min(Forward(first.LapDistance, second.LapDistance), Forward(second.LapDistance, first.LapDistance)) < 30f;
                foreach (var g in group)
                {
                    g.SuddenSaid = true;
                    g.LastIncident = Now;
                    g.LastIncidentKind = contact ? "contact" : "crash";
                    g.LastIncidentWith = g == first ? second.Name : first.Name;
                    g.SlowSince = DateTime.MinValue;
                }
                Raise(OnIncident, new IncidentEvent
                {
                    DriverName = first.Name,
                    Position = first.Rank > 0 ? first.Rank : first.Position,
                    Kind = contact ? "contact" : "crash",
                    IsPlayer = first.Name == _playerName,
                    Class = _multiclass ? first.Class : "",
                    OtherName = second.Name,
                    OtherIsPlayer = second.Name == _playerName,
                    Count = group.Count,
                    LapDistance = first.LapDistance,
                });
                return true;
            }
            return false;
        }
    }
}
