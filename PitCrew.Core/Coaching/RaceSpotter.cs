using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;

namespace PitCrewSharp.Core.Coaching;

/// <summary>
/// The spotter (Jack since 23 October 2026, Max before): "car left", "car right", "three wide", "still there" and "clear", a slow or stopped car or an accident
/// on the track ahead, and the cars around you in the race going into and coming out of the pits, by name. Asked for by a user
/// who wants to drive without CrewChief (17 October 2026).
///
/// Who is alongside comes from the world positions of the cars, in the player's frame: ahead along the player's direction of
/// travel, and to the side across it. Checked on recordings of both games that give the field (AMS2 Sebring, LMU Spa): with x
/// and z the ground plane, the 2D cross product forward × other > 0 is the left in both (the path bends that way when the
/// steering goes left and the lateral g points left). The direction is the world velocity, not the orientation angles: AMS2's
/// heading is the direction of travel plus π, LMU's (as the parser builds it) the direction itself.
///
/// A car counts as alongside when the two cars overlap lengthwise (centres less than a car length apart) and it is no further
/// than <see cref="MaxSideDistance"/> to the side; it stays alongside until the gap is clearly open (hysteresis on both), and
/// "clear" waits <see cref="ClearSettleSeconds"/> so a car hovering at your rear wheel does not make "clear, car left, clear".
/// A new overlap is called on the frame it is seen, or the frame before (<see cref="LeadSeconds"/> of closing speed): at the
/// app's 20 Hz that keeps the logic under 100 ms. (From 22 to 23 October 2026 it looked 0.35 s ahead at each car's speed in
/// your frame; in Le Mans Ultimate, whose car positions jump, the same car came out left, right and left again within
/// seconds, and the owner found it no better than this: back to the overlap.)
///
/// Every car around you, where it is and how close, is the <see cref="Mirror"/>: the HUD glows at its place on the edge,
/// yellow to red (23 October 2026, the owner; one glow per car since 28 October).
///
/// Slow and stopped cars are slow for where they are: the speed the field normally has at that point of the lap is learned as
/// the race goes, so a car at the apex of a hairpin while you are still braking for it is not "slow".
///
/// Pure logic, fed one frame at a time (live, or a simulated field: tools/spotter-sim). The caller speaks the calls, before
/// every other coach (CoachingEngine.Spotter.cs).
/// </summary>
public sealed class RaceSpotter
{
    /// <summary>Which calls the spotter makes (the setting).</summary>
    [Flags]
    public enum Calls
    {
        None = 0,
        /// <summary>"Car left", "car right", "three wide".</summary>
        Sides = 1,
        /// <summary>"Still there" and "clear" after a side call.</summary>
        StillAndClear = 2,
        /// <summary>Slow car, stopped car, accident ahead.</summary>
        Hazards = 4,
        /// <summary>The cars around you in the race going in and out of the pits.</summary>
        Pits = 8,
        /// <summary>A faster car coming up from behind: another class, a car lapping you, or one closing fast (18 October 2026).</summary>
        FasterBehind = 16,
        /// <summary>The flags (yellow, blue, green, red, full-course yellow): RaceAwareness finds them, the spotter says them (18 October
        /// 2026, before that Carlo did).</summary>
        Flags = 32,
        All = Sides | StillAndClear | Hazards | Pits | FasterBehind | Flags,
    }

    public enum Kind { Side, Hazard, Pit, Behind }

    /// <summary>
    /// A line for the spotter: the trigger, the driver's full name (pit calls; he says the surname), why (for the log), what kind, and when the moment
    /// the call is about began (the first frame of the overlap, the frame the hazard was confirmed) for the latency.
    /// </summary>
    public readonly record struct Call(string Trigger, string? Driver, string Why, Kind Kind, double Since);

    /// <summary>The state of the sides, as last called.</summary>
    public enum Sides { Clear, Left, Right, ThreeWideMiddle, ThreeWideLeft, ThreeWideRight }

    // ── the geometry ──
    /// <summary>Length of a car (m), centre to centre for an overlap. A kart: <see cref="ForCar"/>.</summary>
    public float CarLength { get; set; } = 4.7f;
    public float CarWidth { get; set; } = 1.9f;
    /// <summary>Further to the side than this (centre to centre) is not alongside: a lane and a half.</summary>
    public float MaxSideDistance => CarWidth * 2.3f;
    /// <summary>Closer to the side than this (centre to centre) the car is in line, ahead or behind, not alongside: with an
    /// overlap as well the two would be in the same place (contact, a teleport, a glitch).</summary>
    public float MinSideDistance => CarWidth * 0.7f;
    /// <summary>Further above or below than this is another level (Suzuka's crossover).</summary>
    public const float MaxHeightDifference = 4f;
    /// <summary>Lengthwise the overlap must be open this much (m) before the car has gone: little, so "clear" is quick ...</summary>
    public const float LengthHysteresis = 0.1f;
    /// <summary>... and the hysteresis is on the way back instead: a car that went less than <see cref="ReturnSeconds"/> ago
    /// is alongside again only this much (m) into the overlap.</summary>
    public const float ReturnMargin = 0.15f;
    public const double ReturnSeconds = 1.0;
    /// <summary>An overlap less deep than this (m) must show in two frames running before it is called.</summary>
    public const float EdgeDepth = 0.2f;
    public const float SideHysteresis = 0.2f;
    /// <summary>A new overlap is looked for this far ahead in time, at the closing speed: the frame before it is reached.</summary>
    public const double LeadSeconds = 0.06;
    /// <summary>
    /// How close a car is for the <see cref="Mirror"/>: by the room between the two cars' bodies, lengthwise against this many
    /// metres behind you and ahead of you, sideways against <see cref="MirrorSideReach"/>; nothing past them. (Until 28 October
    /// 2026 a car beside you glowed from 3 m before the overlap and 2.3 car widths out only: the owner, "3 metres to the sides is
    /// not enough". Now a car in the next lane shows faintly from about 15 m back, yellow from about 10 m.) Ahead reaches less
    /// far: you see that traffic through the windscreen.
    /// </summary>
    public const float MirrorBehindReach = 16f, MirrorAheadReach = 10f;
    public const float MirrorSideReach = 5f;
    /// <summary>With this little room between the bodies (m) a car is fully red: lengthwise, and the space between the sides.</summary>
    public const float MirrorRedLength = 1f, GlowRedRoom = 0.3f;
    /// <summary>How fast the glow grows as the room closes: 1 - room share to this power (a metre between the sides is orange,
    /// two metres yellow, a car following 5 m back between).</summary>
    public const float MirrorCurve = 1.8f;
    /// <summary>
    /// Fast traffic from far off (the owner, 26 October 2026: "from 15 or even 100 metres, very fast traffic coming up should
    /// glow yellow, so you can see whether it goes by on the left or the right"): a car in your lane or the next one
    /// (<see cref="GlowApproachLanes"/> car widths to either side), up to <see cref="GlowApproachMetres"/> away, glows from
    /// <see cref="GlowApproachSeconds"/> to contact at the speed it closes (at least <see cref="GlowApproachMinClosing"/>),
    /// yellow at once and red at <see cref="GlowApproachRedSeconds"/>, where it is: left or right of you.
    /// </summary>
    public const float GlowApproachMetres = 100f;
    public const float GlowApproachSeconds = 4f;
    public const float GlowApproachRedSeconds = 0.5f;
    public const float GlowApproachMinClosing = 2f;
    public const float GlowApproachLanes = 2.5f;
    /// <summary>
    /// The fast-traffic glow fades in and out over the edge of where it applies instead of switching (27 Oct 2026, RaceRoom: "the
    /// glow pulses sometimes"): a car closing at about <see cref="GlowApproachMinClosing"/> or about
    /// <see cref="GlowApproachSeconds"/> away went on and off from one frame to the next. Over this many metres to the side ...
    /// </summary>
    public const float GlowEdgeMetres = 0.5f;
    /// <summary>... this much closing speed (m/s) and this many seconds to contact.</summary>
    public const float GlowEdgeClosing = 1f, GlowEdgeSeconds = 1f;
    /// <summary>
    /// The fast-traffic glow follows the closing speed over this long (s), not the last few frames (28 Oct 2026, the owner after
    /// RaceRoom Imola: "it still overreacts to the relative speed"): a car behind that brakes a few metres later than you
    /// closes 10 m/s for a second and then drops back, and that is no fast traffic.
    /// </summary>
    public const float ClosingSlowSeconds = 0.8f;
    /// <summary>
    /// How far the glow's size reaches (<see cref="MirrorNear"/>): lengthwise and sideways (m between the bodies). The owner, 28
    /// October 2026: "the spotter glow needs to get bigger as the car gets closer"; until then the size followed the strength,
    /// so fast traffic far back was as big as a car a few metres off.
    /// </summary>
    public const float NearReach = 30f, NearSideReach = 8f;
    /// <summary>The relative speed is smoothed over a few frames: from positions 50 ms apart a few centimetres are a metre a
    /// second.</summary>
    private const float VelocitySmoothing = 0.4f;
    /// <summary>A car going by this much faster or slower (m/s) is not "alongside": a stopped car, a car in a slow zone. The
    /// hazard calls cover those.</summary>
    public const float MaxPassingSpeed = 15f;
    /// <summary>The player slower than this (a standing start, a spin): nothing is called for the sides.</summary>
    public const float MinPlayerSpeed = 8f;

    // ── the timing ──
    /// <summary>
    /// Fewer cars alongside (a clear, three wide to one side) must hold this long before it is said. At 0.1 s a car hovering at
    /// the edge of the overlap was "car left, clear, car left, clear" within a second, and three wide flickered with one side
    /// five times in a second: "the spotter audio is broken" (voice note, LMU Monza, 23 October). At 0.5 s spotter-sim with
    /// 0.3-0.4 m of position noise has a half to a quarter of the same-side flips (20 to 5, 31 to 10); car calls are not later.
    /// </summary>
    public const double ClearSettleSeconds = 0.5;
    /// <summary>"Still there" after this long with a side still taken since the last side call.</summary>
    public const double StillThereSeconds = 3.0;
    /// <summary>Side by side for long (two by two behind the safety car, a long battle): "still there" at most this often in a
    /// row, then quiet until the sides change.</summary>
    public const int MaxStillThere = 4;
    /// <summary>A car not seen for this long is forgotten (left the session, a frame without it).</summary>
    private const double ForgetSeconds = 1.0;

    // ── the hazards ──
    public const float StoppedSpeed = 5f;          // m/s, 18 km/h
    /// <summary>Slow: below this share of the speed the field has at that point, and at least <see cref="SlowMargin"/> under it.</summary>
    public const float SlowShare = 0.5f;
    public const float SlowMargin = 15f;            // m/s
    /// <summary>A slow or stopped car must stay so this long: a car that brakes hard for a moment is not one.</summary>
    public const double HazardSettleSeconds = 0.6;
    /// <summary>Called when it is this many seconds away at the closing speed, or nearer than <see cref="HazardMinRange"/>.</summary>
    public const double HazardWarnSeconds = 7.0;
    public const float HazardMinRange = 120f;
    public const float HazardMaxRange = 600f;
    /// <summary>Two or more slow or stopped cars this close together (m) are an accident.</summary>
    public const float AccidentSpread = 80f;
    /// <summary>The same car is not called again for this long.</summary>
    public const double HazardPerCarSeconds = 30;
    /// <summary>This many slow cars at once (or a third of the field) is a caution, a safety car or the start: no hazard calls.</summary>
    public const int CautionCars = 4;
    private const float BinMetres = 25f;
    private const int BinSamplesNeeded = 15;

    // ── the pits ──
    /// <summary>Pit calls for the cars this many places ahead or behind in your class.</summary>
    public const int PitPlaces = 2;
    /// <summary>A car coming out of the pits this close on the track (m) is called whatever its place.</summary>
    public const float PitExitNear = 250f;
    /// <summary>A pit state must hold this long (AMS2 flips pit modes for a frame on a teleport).</summary>
    public const double PitSettleSeconds = 1.0;
    /// <summary>The start of a race: no pit calls (pit-lane starters, the garage).</summary>
    public const double PitQuietAfterStart = 20;

    // ── faster cars behind ──
    // The gap is in time, at timing points every TimingMetres: the time since you passed the point the other car passes now.
    // In metres it shrinks in every slow corner (the car behind is still fast while you are already slow), and a car of the
    // same pace was "closing 10 m/s" once a lap at the same hairpin (spotter-sim, 18 October).
    /// <summary>Called when the car behind is this close in time ...</summary>
    public const double FasterWarnSeconds = 2.0;
    /// <summary>... and not nearer than this: then it is (nearly) alongside and the side calls take it.</summary>
    public const double FasterMinSeconds = 0.15;
    /// <summary>Gaining at least this many seconds per second (0.05: 5% quicker), measured over the last
    /// <see cref="ClosingWindow"/> ...</summary>
    public const float FasterClosing = 0.05f;
    public const double ClosingWindow = 3.0;
    /// <summary>... and at that rate it reaches you within this long: a car a second back gaining 3% is half a minute away, not
    /// news yet.</summary>
    public const double FasterCatchSeconds = 6.0;
    /// <summary>... and a car of your own class racing you for the place only when it is this much quicker than your normal
    /// pace (fresh tyres against your old ones, a far quicker driver): a battle for position is the commentary's and Jack's, not
    /// "faster car", and a car that gains because you went off is no faster car either.</summary>
    public const float FasterClosingAny = 0.2f;
    private const float TimingMetres = 10f;
    /// <summary>Further behind than this (m), or past you, and the next approach of that car is a new one.</summary>
    public const float FasterResetGap = 400f;
    /// <summary>Two faster-car calls at least this far apart (a train of prototypes is one call).</summary>
    public const double FasterGapSeconds = 8;
    // "Faster" is against the player's normal pace at the place the other car is, not against what the player did there this
    // lap: after an off, a spin or a slow car in the way every car behind gains on you, and Max called them all (22 October
    // 2026, the owner; 42 of the 174 calls of 18-21 October came while the player was below 85% of their own pace there).
    /// <summary>The player's own speed at a timing point counts as their normal pace after this many passes; before that the
    /// field's usual speed there stands in.</summary>
    public const int OwnPassesNeeded = 2;
    /// <summary>Slower than this share of the own pace at a point is no normal driving there (an off, a spin, a car in the
    /// way): not learned. Three such passes in a row and the pace there has changed (rain, damage).</summary>
    public const float OwnSlowShare = 0.8f;
    /// <summary>Another class is a faster class (the "faster LMDh" line) when its cars go at least this much quicker than the
    /// player's pace and the player's own class; a slower class that happens to catch you is a plain "faster car".</summary>
    public const float FasterClassMargin = 0.03f;
    /// <summary>No faster-car calls in the first this many seconds of a session: what the player's pace and the field's are is
    /// not known yet (the out-lap, the start).</summary>
    public const double FasterQuietSeconds = 30;
    /// <summary>While the player recovers from an off, a spin or a slow rejoin (below <see cref="OwnSlowShare"/> of their own
    /// pace where they are, for at least <see cref="RecoveringAfterSeconds"/>) and this long after (the closing window still
    /// holds the slow stretch), the spotter says nothing about cars behind: the sides call whoever comes by.</summary>
    public const double RecoverySeconds = ClosingWindow;
    public const double RecoveringAfterSeconds = 0.5;

    public Calls Enabled { get; set; } = Calls.All;

    private sealed class Car
    {
        public double LastSeen;
        public float PrevLon, PrevLat;      // where it was in your frame, last frame
        public double RelAt;
        public float VLon, VLat;            // m/s in your frame (smoothed): ahead (+) / behind, left (+) / right
        public int Tracked;                 // frames its relative speed is known for
        public float Closing;               // m/s, the lengthwise gap shrinking (positive) or growing
        public float ClosingSlow;           // the same over ClosingSlowSeconds, for the fast-traffic glow
        public bool Alongside;
        public int Side;                    // +1 left, -1 right, while alongside
        public float Lat;
        public double AlongsideSince;
        public double LeftAt = double.NegativeInfinity;
        public int EdgeFrames;
        public string Name = "";
        public float Lon;
        // hazards
        public double SlowSince = double.NaN;
        public double HazardSaidAt = double.NegativeInfinity;
        public float LastLapDistance = float.NaN;
        public double LastLapDistanceAt;
        // pits
        public bool InPit;
        public bool PitCandidate;
        public double PitCandidateSince;
        public bool PitSeen;                // the pit state was seen settled once: the first frame of a session is no "pitting"
        public float Speed;
        public double LeftPitsAt = double.NegativeInfinity;
        public bool PitInCalled;
        public float HazardSaidWhere = float.NaN;
        public int HazardSaidCount;
        // faster behind
        public float GapBehind = float.NaN;     // m along the lap, positive: behind you
        public float TimeBehind = float.NaN;    // s behind you at the timing point it passes now
        public float ClosingBehind;             // s gained per s over the last ClosingWindow, 0 until that much was seen
        public readonly Queue<(double At, float Gap)> GapHistory = new();
        public bool FasterSaid;
        // its pace against the player's normal pace
        public double NormalClock;              // its travel in the time the player normally takes for it (s)
        public readonly Queue<(double At, double Clock)> PaceHistory = new();
        public float PaceGain = float.NaN;      // quicker than the player's normal pace over the last ClosingWindow (0.1: 10%)
    }

    private readonly Dictionary<string, Car> _cars = new();
    private Sides _called = Sides.Clear;
    private Sides _raw = Sides.Clear;
    private double _rawSince;
    private double _lastSideCall = double.NegativeInfinity;
    private double _sideSince;
    private int _stillSaid;               // when the overlap of the current called state began
    private double _lastHazardCall = double.NegativeInfinity;
    private double _lastFasterCall = double.NegativeInfinity;
    private double[] _passedAt = Array.Empty<double>();   // when you passed each timing point
    private double _raceStartedAt = double.NaN;
    private double _firstFrameAt = double.NaN;
    private double _ownSlowSince = double.NaN;
    private double _recoveringUntil = double.NegativeInfinity;
    private float[] _refSpeed = Array.Empty<float>();
    private int[] _refCount = Array.Empty<int>();
    /// <summary>Where the field drives (world X and Z), per bin: the racing line, to tell a car on the track from one beside it.</summary>
    private float[] _refX = Array.Empty<float>(), _refZ = Array.Empty<float>();
    private int[] _posCount = Array.Empty<int>();
    /// <summary>
    /// A slow car further than this (m) to the side of where the field drives is not on the track: on the pit-entry road, or out
    /// in the run-off. At Monza (LMU, 23 October) "slow car ahead" was said for two cars on the pit-entry road, which LMU marks
    /// as in the pits only from the pit-lane line on: "that slow car is in the pit".
    /// </summary>
    public const float OffLineMetres = 10f;
    /// <summary>Where cars are first marked as driving into the pits (the pit-lane line), learnt from the field; NaN until seen.</summary>
    private float _pitEntry = float.NaN;
    /// <summary>For the logs and tools/spotter-sim: where the field enters the pits, NaN until seen.</summary>
    public float PitEntry => _pitEntry;
    /// <summary>A car at pit speed this far (m) before that point is on its way in, not a slow car on the track.</summary>
    public const float PitApproachMetres = 400f;
    public const float PitSpeedMin = 8f, PitSpeedMax = 32f;      // m/s: 29-115 km/h, the pit limiters and the braking towards them
    private float _trackLength;
    // the player's own normal pace per timing point
    private float[] _ownSpeed = Array.Empty<float>();
    private int[] _ownPasses = Array.Empty<int>();
    private int[] _ownSlowPasses = Array.Empty<int>();
    private int _ownPoint = -1;
    // per class: the cars' travel in the player's normal time, and the time it took (their pace = the ratio)
    private readonly Dictionary<string, (double Normal, double Time)> _classPace = new();

    /// <summary>A car is alongside now (as called): the other coaches hold their lines.</summary>
    public bool Alongside => _called != Sides.Clear;

    /// <summary>One car in the <see cref="Mirror"/>: the same key every frame (the game's own id for the car where it gives one),
    /// where it is from the middle of your car (m: <paramref name="Lon"/> ahead, <paramref name="Lat"/> to your left), and how
    /// close, 0 to 1 (a hand's breadth away); <paramref name="Near"/> is its nearness by distance only, for the glow's size
    /// (<see cref="MirrorNear"/>).</summary>
    public readonly record struct MirrorCar(string Key, float Lon, float Lat, float Strength, float Near);

    /// <summary>
    /// The spotter's mirror this frame: every car around you that is close enough to see (the window's glow,
    /// MainWindow.SpotterGlow.cs), whatever is called.
    ///
    /// The owner, 28 October 2026, after RaceRoom: the glow still flickered, "it sometimes looks like there are two glow effects
    /// going on at the same time", and "I want to be able to use the spotter glow as a mirror that shows traffic around me".
    /// Until then each of the HUD's four edges showed the one nearest car for that edge: a car behind and to the side lit the
    /// bottom and the side edge at once, a car coming alongside went out on one edge and came up on the other, and two cars
    /// on one edge took the glow from each other. Now every car is one glow of its own, at its place round the edge
    /// (<see cref="MirrorPoint"/>), as strong as it is close (<see cref="MirrorStrength"/>).
    /// </summary>
    public IReadOnlyList<MirrorCar> Mirror { get; private set; } = Array.Empty<MirrorCar>();

    /// <summary>The sides as last called.</summary>
    public Sides State => _called;

    public void Reset()
    {
        _cars.Clear();
        _called = _raw = Sides.Clear;
        Mirror = Array.Empty<MirrorCar>();
        _lastSideCall = double.NegativeInfinity;
        _lastHazardCall = double.NegativeInfinity;
        _lastFasterCall = double.NegativeInfinity;
        _passedAt = Array.Empty<double>();
        _raceStartedAt = double.NaN;
        _firstFrameAt = double.NaN;
        _ownSlowSince = double.NaN;
        _recoveringUntil = double.NegativeInfinity;
        _refSpeed = Array.Empty<float>();
        _refCount = Array.Empty<int>();
        _refX = _refZ = Array.Empty<float>();
        _posCount = Array.Empty<int>();
        _pitEntry = float.NaN;
        _trackLength = 0;
        _ownSpeed = Array.Empty<float>();
        _ownPasses = Array.Empty<int>();
        _ownSlowPasses = Array.Empty<int>();
        _ownPoint = -1;
        _classPace.Clear();
    }

    /// <summary>Car size: a kart is about 1.9 by 1.4 m, everything else about 4.7 by 1.9.</summary>
    public void ForCar(bool kart)
    {
        if (kart) { CarLength = 1.9f; CarWidth = 1.4f; }
        else { CarLength = 4.7f; CarWidth = 1.9f; }
    }

    /// <summary>
    /// One frame of the player's own live driving. <paramref name="now"/> in seconds on any clock that runs with the game.
    /// The player is found in the field by name, or else as the car at the player's position.
    ///
    /// A game that gives the other cars as positions only (<see cref="TelemetryData.OtherCars"/>, Assetto Corsa EVO): for those
    /// the sides are called and nothing else. A slow car, a faster car and the pits need where a car is on the lap, its class
    /// and its name, and none of that is given.
    /// </summary>
    public List<Call> Update(TelemetryData t, double now)
    {
        var calls = new List<Call>();
        Mirror = Array.Empty<MirrorCar>();
        var field = t.Participants;
        bool nameless = (field == null || field.Length < 2) && t.OtherCars is { Length: > 0 };
        if (nameless) field = t.OtherCars.Select(c => new ParticipantData { IsActive = true, WorldPosition = new[] { c.X, c.Y, c.Z } }).ToArray();
        if (field == null || field.Length < (nameless ? 1 : 2)) { Quiet(); return calls; }

        // Not in the field (the others only), so not looked for: by position the nearest car in contact would be "you".
        int me = nameless ? -1 : PlayerIndex(t);
        var pos = t.WorldPosition;
        if (pos == null || pos.Length < 3) { Quiet(); return calls; }

        if (double.IsNaN(_firstFrameAt)) _firstFrameAt = now;
        bool race = t.SessionState == SessionState.Race;
        bool racing = race && t.RaceState == RaceState.Racing;
        if (racing && double.IsNaN(_raceStartedAt)) _raceStartedAt = now;
        else if (!racing && t.RaceState != RaceState.Finished) _raceStartedAt = double.NaN;

        if (t.TrackLength > 100 && Math.Abs(t.TrackLength - _trackLength) > 1) NewTrack(t.TrackLength);

        bool playerInPit = t.PitMode is PitMode.DrivingIntoPits or PitMode.InPit or PitMode.InGarage;
        var (fx, fz, haveHeading) = Heading(t);
        float playerSpeed = t.Speed;

        int myPoint = TimingPoint(t.LapDistance);
        if (myPoint >= 0 && !playerInPit) _passedAt[myPoint] = now;
        LearnOwn(myPoint, playerSpeed, !playerInPit && t.SessionState != SessionState.FormationLap
                                       && t.YellowFlagState is YellowFlagState.NoFlag or YellowFlagState.Invalid);
        // Your own off, spin or slow rejoin: well below your own pace where you are (a moment of early braking is not one)
        bool ownSlow = !playerInPit && myPoint >= 0 && _ownPasses[myPoint] >= OwnPassesNeeded && playerSpeed < _ownSpeed[myPoint] * OwnSlowShare;
        if (!ownSlow) _ownSlowSince = double.NaN;
        else if (double.IsNaN(_ownSlowSince)) _ownSlowSince = now;
        else if (now - _ownSlowSince >= RecoveringAfterSeconds) _recoveringUntil = now + RecoverySeconds;

        // Left is where the cross product says, in a world that is not the mirror image of AMS2's
        float leftSign = t.WorldMirrored ? -1f : 1f;
        // The mirror fades in as the player gets going (a standing start: the grid all round is no traffic to watch)
        float mirrorShare = Fade(playerSpeed, MinPlayerSpeed - 3, MinPlayerSpeed);
        var mirror = new List<MirrorCar>();
        var seen = new HashSet<string>();
        for (int i = 0; i < field.Length; i++)
        {
            var p = field[i];
            if (i == me || !p.IsActive || !nameless && string.IsNullOrEmpty(p.Name) || p.WorldPosition is not { Length: >= 3 }) continue;
            // The game's own id for the car where it gives one: RaceRoom lists the field in race order, so by its place in the
            // list a car became another one whenever two cars anywhere swapped places, and lost its overlap, its speed in your
            // frame and its glow for that moment (28 October 2026, the glow flickered in RaceRoom)
            string key = nameless ? "#" + t.OtherCars[i].Id : !string.IsNullOrEmpty(p.VehicleId) ? p.VehicleId : p.Name + "#" + i;
            seen.Add(key);
            if (!_cars.TryGetValue(key, out var car))
                _cars[key] = car = new Car { RelAt = double.NaN, LastLapDistanceAt = double.NaN, PitCandidateSince = now };
            car.LastSeen = now;
            car.Name = nameless ? $"car {i + 1}" : p.Name;

            bool otherInPit = p.PitMode != PitMode.None;
            // How far it went along the lap since the last frame (NaN: not seen just before); its speed is the game's, or else
            // from that
            float moved = float.NaN;
            double movedFor = now - car.LastLapDistanceAt;
            if (!float.IsNaN(car.LastLapDistance) && movedFor is > 0 and < 0.5)
            {
                moved = p.CurrentLapDistance - car.LastLapDistance;
                if (_trackLength > 0 && moved < -_trackLength / 2) moved += _trackLength;
            }
            float speed = p.Speed;
            if (speed <= 0 && !float.IsNaN(moved)) speed = MathF.Max(0, moved / (float)movedFor);
            car.LastLapDistance = p.CurrentLapDistance;
            car.LastLapDistanceAt = now;
            car.Speed = speed;

            float rx = p.WorldPosition[0] - pos[0], rz = p.WorldPosition[2] - pos[2], ry = p.WorldPosition[1] - pos[1];

            // ── alongside ──
            if (haveHeading)
            {
                float lon = fx * rx + fz * rz;
                float lat = (fx * rz - fz * rx) * leftSign;       // > 0: left (see the summary)
                // How it moves in your frame: from where it was in your frame of the last frame, so a car side by side with you
                // through a corner stays where it is (your turning is not its speed). Smoothed over a few frames.
                double dt = now - car.RelAt;
                if (!double.IsNaN(car.RelAt) && dt is > 0.005 and < 0.5)
                {
                    float vLon = (lon - car.PrevLon) / (float)dt, vLat = (lat - car.PrevLat) / (float)dt;
                    if (MathF.Abs(vLon) > 80 || MathF.Abs(vLat) > 40) { car.VLon = car.VLat = 0; car.Tracked = 0; }   // a teleport
                    else
                    {
                        float k = car.Tracked == 0 ? 1f : VelocitySmoothing;
                        car.VLon += (vLon - car.VLon) * k;
                        car.VLat += (vLat - car.VLat) * k;
                        car.Tracked++;
                    }
                }
                else if (double.IsNaN(car.RelAt) || dt >= 0.5) { car.VLon = car.VLat = 0; car.Tracked = 0; }
                car.Closing = lon < 0 ? car.VLon : -car.VLon;
                if (car.Tracked == 0) car.ClosingSlow = 0;
                else if (dt is > 0 and < 0.5)
                    car.ClosingSlow += (car.Closing - car.ClosingSlow) * (1 - MathF.Exp(-(float)dt / ClosingSlowSeconds));
                bool level = MathF.Abs(ry) < MaxHeightDifference;
                // A car known by its position only has no speed of its own: how fast it goes by in your frame stands in
                float passing = nameless ? MathF.Abs(car.VLon) : MathF.Abs(speed - playerSpeed);
                bool eligible = level && !otherInPit && !playerInPit && playerSpeed >= MinPlayerSpeed && passing < MaxPassingSpeed;
                float absLon = MathF.Abs(lon), absLat = MathF.Abs(lat);
                bool sideNow = absLat >= MinSideDistance && absLat <= MaxSideDistance;
                // A car that has just gone must come back properly: one hovering at the rear wheel is no "clear, car left, clear"
                float overlap = now - car.LeftAt < ReturnSeconds ? CarLength - ReturnMargin : CarLength;
                // In the mirror at any speed (a slow car you close on is the one to see, a fast one going by is traffic too)
                if (level && !otherInPit && !playerInPit && mirrorShare > 0
                    && MirrorStrength(lon, lat, car.ClosingSlow) * mirrorShare is var strength && strength > 0.01f)
                    mirror.Add(new MirrorCar(key, lon, lat, strength, MirrorNear(lon, lat) * mirrorShare));

                if (car.Alongside)
                {
                    if (!eligible || absLon > CarLength + LengthHysteresis || absLat > MaxSideDistance + SideHysteresis
                        || absLat < MinSideDistance)
                    {
                        car.Alongside = false;
                        car.LeftAt = now;
                    }
                    else { car.Lat = lat; car.Lon = lon; }
                }
                else if (eligible && sideNow)
                {
                    float soon = car.Closing > 1f ? absLon - car.Closing * (float)LeadSeconds : absLon;
                    // Right at the edge it must be there two frames running (a few centimetres of noise are no car
                    // alongside); clearly inside, at once.
                    bool inside = soon < overlap;
                    car.EdgeFrames = inside && soon > overlap - EdgeDepth ? car.EdgeFrames + 1 : 0;
                    if (inside && (soon <= overlap - EdgeDepth || car.EdgeFrames >= 2))
                    {
                        car.Alongside = true;
                        car.Side = lat > 0 ? 1 : -1;
                        car.Lat = lat;
                        car.Lon = lon;
                        car.AlongsideSince = now;
                    }
                }
                car.PrevLon = lon; car.PrevLat = lat; car.RelAt = now;
            }
            else car.Alongside = false;

            // Known by its position only: the sides are all there is for it
            if (nameless) continue;

            // ── how far behind on the track, and how fast it comes ──
            if (_trackLength > 0)
            {
                float behind = t.LapDistance - p.CurrentLapDistance;
                if (behind > _trackLength / 2) behind -= _trackLength;
                if (behind < -_trackLength / 2) behind += _trackLength;
                // In time: since you passed the point where it is now (only for a car a little behind you on the track)
                int point = TimingPoint(p.CurrentLapDistance);
                float timeBehind = behind > 0 && behind < FasterResetGap && point >= 0 && !double.IsNaN(_passedAt[point])
                    ? (float)(now - _passedAt[point]) : float.NaN;
                var history = car.GapHistory;
                // A jump (a teleport, the pits, a frame lost for long) starts the history over
                if (otherInPit || float.IsNaN(timeBehind) || timeBehind > 30
                    || history.Count > 0 && (now - history.Last().At > 0.5 || MathF.Abs(history.Last().Gap - timeBehind) > 3))
                    history.Clear();
                if (!float.IsNaN(timeBehind) && timeBehind <= 30) history.Enqueue((now, timeBehind));
                while (history.Count > 2 && now - history.Peek().At > ClosingWindow) history.Dequeue();
                car.ClosingBehind = history.Count >= 2 && now - history.Peek().At >= ClosingWindow * 0.8
                    ? (history.Peek().Gap - timeBehind) / (float)(now - history.Peek().At) : 0;
                car.TimeBehind = timeBehind;
                car.GapBehind = behind;
                if (behind > FasterResetGap || behind < -10f || otherInPit) car.FasterSaid = false;

                // Its pace against the player's normal pace where it is: the time the player normally takes for the metres it
                // covered, per second. Not what the player did there this lap: an off of yours makes nobody faster.
                float normal = NormalSpeedAt(p.CurrentLapDistance);
                if (otherInPit || float.IsNaN(moved) || moved < -5 || moved > movedFor * 120 || float.IsNaN(normal) || normal < 5)
                    car.PaceHistory.Clear();
                else
                {
                    car.NormalClock += MathF.Max(0, moved) / normal;
                    car.PaceHistory.Enqueue((now, car.NormalClock));
                    while (car.PaceHistory.Count > 2 && now - car.PaceHistory.Peek().At > ClosingWindow) car.PaceHistory.Dequeue();
                    // The class's pace: its cars going normally (not slow, not just out of the pits)
                    if (double.IsNaN(car.SlowSince) && now - car.LeftPitsAt > 20 && speed > MinPlayerSpeed)
                    {
                        string cls = p.CarClass ?? "";
                        var sum = _classPace.GetValueOrDefault(cls);
                        _classPace[cls] = (sum.Normal + speed / normal * movedFor, sum.Time + movedFor);
                    }
                }
                var oldest = car.PaceHistory.Count >= 2 ? car.PaceHistory.Peek() : default;
                car.PaceGain = car.PaceHistory.Count >= 2 && now - oldest.At >= ClosingWindow * 0.8
                    ? (float)((car.NormalClock - oldest.Clock) / (now - oldest.At)) - 1 : float.NaN;
            }

            // ── the speed the field has here, and slow cars ──
            if (!otherInPit) Learn(p.CurrentLapDistance, speed, p.WorldPosition);
            bool pitNow = p.PitMode is PitMode.DrivingIntoPits or PitMode.InPit or PitMode.InGarage or PitMode.DrivingOutOfPits
                or PitMode.DrivingOutOfGarage;
            if (pitNow != car.PitCandidate)
            {
                if (!pitNow) car.LeftPitsAt = now;
                else if (p.PitMode is PitMode.DrivingIntoPits or PitMode.InPit) _pitEntry = p.CurrentLapDistance;
                car.PitCandidate = pitNow;
                car.PitCandidateSince = now;
            }
            // A car just out of the pits is still getting up to speed: that is the pit-out call, not a slow car
            bool slow = !otherInPit && now - car.LeftPitsAt > 20 && IsSlowHere(p.CurrentLapDistance, speed)
                        && !OffTheLine(p.CurrentLapDistance, p.WorldPosition) && !OnPitApproach(p.CurrentLapDistance, speed);
            if (slow) { if (double.IsNaN(car.SlowSince)) car.SlowSince = now; }
            else car.SlowSince = double.NaN;

            // ── the pits ──
            if (now - car.PitCandidateSince >= PitSettleSeconds)
            {
                // The first settled state of a car is where it is, not a change (the app started with cars in the pits)
                if (!car.PitSeen) { car.PitSeen = true; car.InPit = car.PitCandidate; }
                else if (car.InPit != car.PitCandidate)
                {
                    car.InPit = car.PitCandidate;
                    PitCall(t, field, i, me, car, now, calls);
                }
            }
        }
        foreach (var gone in _cars.Where(c => !seen.Contains(c.Key) && now - c.Value.LastSeen > ForgetSeconds).Select(c => c.Key).ToList())
            _cars.Remove(gone);
        Mirror = mirror.ToArray();

        SideCalls(now, calls);
        if (nameless) return calls;
        HazardCalls(t, field, now, playerInPit, calls);
        FasterCalls(t, field, me, now, playerInPit, calls);
        return calls;
    }

    /// <summary>No field this frame: a side that was taken is let go quietly (no "clear" for a car we lost).</summary>
    private void Quiet()
    {
        foreach (var c in _cars.Values) c.Alongside = false;
        _called = _raw = Sides.Clear;
        Mirror = Array.Empty<MirrorCar>();
    }

    /// <summary>
    /// How close a car is for the mirror, 0 to 1, from where it is (m from the middle of your car: <paramref name="lon"/> ahead,
    /// <paramref name="lat"/> to the left) and how fast it comes closer (<paramref name="closing"/>, m/s in your frame).
    ///  - Near: the room between the two bodies, lengthwise against <see cref="MirrorBehindReach"/> or
    ///    <see cref="MirrorAheadReach"/> and sideways against <see cref="MirrorSideReach"/>, together (a car diagonally behind
    ///    is further than one straight behind at the same length): a metre between the sides is orange, two metres yellow,
    ///    <see cref="GlowRedRoom"/> red; in your line 5 m back yellow, <see cref="MirrorRedLength"/> red.
    ///  - Coming fast from behind: yellow from <see cref="GlowApproachSeconds"/> to contact, red as it arrives (from up to
    ///    <see cref="GlowApproachMetres"/>, in your lane or the next). Not ahead (28 October 2026, the owner after RaceRoom
    ///    Imola: it overreacted "when there are cars far in front hard braking for a corner": a car 80 m ahead braking 20 m/s
    ///    harder than you is "4 s to contact", but you brake too; traffic ahead you see through the windscreen).
    /// No step anywhere: every edge of where a part applies fades.
    /// </summary>
    public float MirrorStrength(float lon, float lat, float closing)
    {
        float absLat = MathF.Abs(lat), gap = MathF.Abs(lon) - CarLength;
        float lengthReach = lon >= 0 ? MirrorAheadReach : MirrorBehindReach;
        float lengthRoom = MathF.Max(0, gap - MirrorRedLength) / (lengthReach - MirrorRedLength);
        float sideRoom = MathF.Max(0, absLat - CarWidth - GlowRedRoom) / (MirrorSideReach - GlowRedRoom);
        float far = MathF.Sqrt(lengthRoom * lengthRoom + sideRoom * sideRoom);
        float glow = far >= 1 ? 0 : MathF.Pow(1 - far, MirrorCurve);

        float band = GlowApproachLanes * CarWidth;
        if (lon < 0 && gap > 0 && closing > GlowApproachMinClosing - GlowEdgeClosing / 2 && absLat < band + GlowEdgeMetres && gap < GlowApproachMetres)
        {
            float toContact = gap / closing;
            float soon = 1 - Math.Clamp((toContact - GlowApproachRedSeconds) / (GlowApproachSeconds - GlowApproachRedSeconds), 0f, 1f);
            float fadeIn = Fade(toContact, GlowApproachSeconds, GlowApproachSeconds - GlowEdgeSeconds)
                           * Fade(closing, GlowApproachMinClosing - GlowEdgeClosing / 2, GlowApproachMinClosing + GlowEdgeClosing / 2)
                           * (1 - Fade(absLat, band - GlowEdgeMetres, band + GlowEdgeMetres));
            // yellow from the first moment (after the fade), red as it arrives
            if (fadeIn > 0) glow = MathF.Max(glow, fadeIn * (0.35f + 0.65f * soon));
        }
        return glow;
    }

    /// <summary>
    /// How near a car is by distance only, 0 (<see cref="NearReach"/> m lengthwise or <see cref="NearSideReach"/> m sideways
    /// between the bodies) to 1 (touching): the glow's size, while <see cref="MirrorStrength"/> gives its colour. Fast traffic far
    /// back is a small yellow glow that grows as it comes.
    /// </summary>
    public float MirrorNear(float lon, float lat)
    {
        float lengthRoom = MathF.Max(0, MathF.Abs(lon) - CarLength - MirrorRedLength) / (NearReach - MirrorRedLength);
        float sideRoom = MathF.Max(0, MathF.Abs(lat) - CarWidth - GlowRedRoom) / (NearSideReach - GlowRedRoom);
        float far = MathF.Sqrt(lengthRoom * lengthRoom + sideRoom * sideRoom);
        return far >= 1 ? 0 : MathF.Pow(1 - far, 1.5f);
    }

    /// <summary>
    /// Where a car shows in the mirror: a point on the HUD's edge, X from -1 (the left edge) to 1 (the right), Y from -1 (the
    /// bottom: behind you) to 1 (the top: ahead). It is the direction from the middle of your car to the other's, with a car
    /// width sideways counting as much as a car length lengthwise: a car alongside is on the side edge (its nose high when it
    /// is ahead of yours), one a few metres back round the corner on the bottom edge, and further back nearer the middle. Past
    /// 10 m the distance counts less and less, so fast traffic 60 m back still shows on the side it comes by. A car moving
    /// round you moves round the edge without a jump.
    /// </summary>
    public (float X, float Y) MirrorPoint(float lon, float lat)
    {
        float d = MathF.Abs(lon);
        float along = d <= 10 ? d : 10 + 4 * MathF.Log(1 + (d - 10) / 4);
        float x = -lat / CarWidth, y = MathF.Sign(lon) * along / CarLength;
        float m = MathF.Max(MathF.Abs(x), MathF.Abs(y));
        if (m < 1e-4f) return (lat >= 0 ? -1 : 1, 0);
        return (x / m, y / m);
    }

    /// <summary>0 at <paramref name="from"/>, 1 at <paramref name="to"/> (either way round), smooth in between.</summary>
    private static float Fade(float x, float from, float to)
    {
        float k = Math.Clamp((x - from) / (to - from), 0f, 1f);
        return k * k * (3 - 2 * k);
    }

    private static int PlayerIndex(TelemetryData t)
    {
        var field = t.Participants;
        if (!string.IsNullOrEmpty(t.PlayerName))
            for (int i = 0; i < field.Length; i++)
                if (field[i].IsActive && field[i].Name == t.PlayerName) return i;
        // No name (or a name the game spells otherwise): the car where the player is.
        int best = -1;
        float bestD = 4f;   // 2 m
        var pos = t.WorldPosition;
        if (pos is not { Length: >= 3 }) return -1;
        for (int i = 0; i < field.Length; i++)
        {
            var w = field[i].WorldPosition;
            if (!field[i].IsActive || w is not { Length: >= 3 }) continue;
            float dx = w[0] - pos[0], dy = w[1] - pos[1], dz = w[2] - pos[2];
            float d = dx * dx + dy * dy + dz * dz;
            if (d < bestD) { bestD = d; best = i; }
        }
        return best;
    }

    /// <summary>The player's direction of travel on the ground plane (unit), from the world velocity.</summary>
    private static (float X, float Z, bool Ok) Heading(TelemetryData t)
    {
        var v = t.WorldVelocity;
        if (v is not { Length: >= 3 }) return (0, 0, false);
        float len = MathF.Sqrt(v[0] * v[0] + v[2] * v[2]);
        if (len < 2f) return (0, 0, false);
        return (v[0] / len, v[2] / len, true);
    }

    // ── sides ───────────────────────────────────────────────────────────────

    private Sides RawSides()
    {
        var left = _cars.Values.Where(c => c.Alongside && c.Side > 0).ToList();
        var right = _cars.Values.Where(c => c.Alongside && c.Side < 0).ToList();
        if (left.Count > 0 && right.Count > 0) return Sides.ThreeWideMiddle;
        // Two cars on one side, a lane apart (not two cars nose to tail, each half alongside): you are on the outside.
        if (TwoLanes(left, _called == Sides.ThreeWideRight)) return Sides.ThreeWideRight;
        if (TwoLanes(right, _called == Sides.ThreeWideLeft)) return Sides.ThreeWideLeft;
        if (left.Count > 0) return Sides.Left;
        if (right.Count > 0) return Sides.Right;
        return Sides.Clear;
    }

    /// <summary>Who is alongside and where, for the log: "Visser 3.4 m left, 1.2 m ahead".</summary>
    private string Describe()
    {
        var along = _cars.Values.Where(c => c.Alongside).ToList();
        return along.Count == 0 ? "" : ": " + string.Join(", ", along.Select(c =>
            $"{c.Name} {MathF.Abs(c.Lat):F1} m {(c.Side > 0 ? "left" : "right")}, {MathF.Abs(c.Lon):F1} m {(c.Lon >= 0 ? "ahead" : "behind")}"));
    }

    /// <summary>Two cars side by side with each other are at least a car's width apart across; nearer than that they are
    /// nose to tail. Called three wide, it stays so until they are well under that (no "three wide, car left, three wide").</summary>
    private bool TwoLanes(List<Car> cars, bool already) =>
        cars.Count >= 2 && cars.Max(c => MathF.Abs(c.Lat)) - cars.Min(c => MathF.Abs(c.Lat)) > CarWidth * (already ? 0.7f : 1.0f);

    private static int Count(Sides s) => s switch
    {
        Sides.Clear => 0,
        Sides.Left or Sides.Right => 1,
        _ => 2,
    };

    private static bool HasLeft(Sides s) => s is Sides.Left or Sides.ThreeWideMiddle or Sides.ThreeWideRight;
    private static bool HasRight(Sides s) => s is Sides.Right or Sides.ThreeWideMiddle or Sides.ThreeWideLeft;

    private void SideCalls(double now, List<Call> calls)
    {
        var raw = RawSides();
        if (raw != _raw) { _raw = raw; _rawSince = now; }
        if (raw == _called)
        {
            if (raw != Sides.Clear && now - _lastSideCall >= StillThereSeconds && _stillSaid < MaxStillThere)
            {
                _lastSideCall = now;
                _stillSaid++;
                if (Enabled.HasFlag(Calls.Sides) && Enabled.HasFlag(Calls.StillAndClear))
                    calls.Add(new Call("spot_still_there", null, $"{raw} for {now - _sideSince:F1} s", Kind.Side, _sideSince));
            }
            return;
        }

        // More cars alongside (or another side): at once. Fewer: once it has held a moment.
        bool fewer = Count(raw) < Count(_called) || raw == Sides.Clear;
        if (fewer && now - _rawSince < ClearSettleSeconds) return;

        var before = _called;
        _called = raw;
        double since = raw == Sides.Clear ? _rawSince
            : _cars.Values.Where(c => c.Alongside).Select(c => c.AlongsideSince).DefaultIfEmpty(now).Max();
        _sideSince = since;
        _lastSideCall = now;
        _stillSaid = 0;
        if (!Enabled.HasFlag(Calls.Sides)) return;

        string? trigger = raw switch
        {
            Sides.Left when HasLeft(before) && before != Sides.Clear => "spot_clear_right",   // three wide → one on the left
            Sides.Right when HasRight(before) && before != Sides.Clear => "spot_clear_left",
            Sides.Left => "spot_car_left",
            Sides.Right => "spot_car_right",
            Sides.ThreeWideMiddle => "spot_three_wide_middle",
            Sides.ThreeWideLeft => "spot_three_wide_left",
            Sides.ThreeWideRight => "spot_three_wide_right",
            Sides.Clear => before switch
            {
                Sides.Left => "spot_clear_left",
                Sides.Right => "spot_clear_right",
                _ => "spot_clear",
            },
            _ => null,
        };
        // Two on your right with you on the left, one of them gone: still a car right (not "clear left", there was none).
        if (raw == Sides.Right && before == Sides.ThreeWideLeft) trigger = "spot_car_right";
        if (raw == Sides.Left && before == Sides.ThreeWideRight) trigger = "spot_car_left";
        if (trigger == null) return;
        if (trigger.StartsWith("spot_clear") && !Enabled.HasFlag(Calls.StillAndClear)) return;
        calls.Add(new Call(trigger, null, $"{before} -> {raw}{Describe()}", Kind.Side, since));
    }

    // ── slow cars, stopped cars, accidents ahead ───────────────────────────

    private void NewTrack(float length)
    {
        _trackLength = length;
        _passedAt = new double[(int)MathF.Ceiling(length / TimingMetres) + 1];
        Array.Fill(_passedAt, double.NaN);
        _ownSpeed = new float[_passedAt.Length];
        _ownPasses = new int[_passedAt.Length];
        _ownSlowPasses = new int[_passedAt.Length];
        _ownPoint = -1;
        _classPace.Clear();
        int bins = (int)MathF.Ceiling(length / BinMetres) + 1;
        _refSpeed = new float[bins];
        _refCount = new int[bins];
        _refX = new float[bins];
        _refZ = new float[bins];
        _posCount = new int[bins];
        _pitEntry = float.NaN;
    }

    private int Bin(float lapDistance) =>
        _refSpeed.Length == 0 ? -1 : Math.Clamp((int)(lapDistance / BinMetres), 0, _refSpeed.Length - 1);

    /// <summary>The field's usual speed at a point: a running mean of the cars going normally there (a slow one does not pull
    /// it down).</summary>
    private void Learn(float lapDistance, float speed, float[]? world)
    {
        int b = Bin(lapDistance);
        if (b < 0 || speed < 1) return;
        if (_refCount[b] >= BinSamplesNeeded && speed < _refSpeed[b] * 0.7f) return;
        _refCount[b]++;
        float w = MathF.Max(0.02f, 1f / _refCount[b]);
        _refSpeed[b] += (speed - _refSpeed[b]) * w;
        // The line, from cars at the field's speed here (not one crawling on the pit-entry road)
        if (world is not { Length: >= 3 } || _refCount[b] >= BinSamplesNeeded && speed < _refSpeed[b] * 0.85f) return;
        _posCount[b]++;
        float wp = MathF.Max(0.02f, 1f / _posCount[b]);
        _refX[b] += (world[0] - _refX[b]) * wp;
        _refZ[b] += (world[2] - _refZ[b]) * wp;
    }

    /// <summary>
    /// The car is well to the side of where the field drives here (<see cref="OffLineMetres"/>): the distance across the track,
    /// from the line through the bins before and after. False when the line is not known well enough yet.
    /// </summary>
    private bool OffTheLine(float lapDistance, float[]? world)
    {
        int b = Bin(lapDistance);
        if (b < 0 || world is not { Length: >= 3 } || _posCount.Length < 3) return false;
        int before = (b - 1 + _posCount.Length) % _posCount.Length, after = (b + 1) % _posCount.Length;
        if (_posCount[b] < BinSamplesNeeded || _posCount[before] < BinSamplesNeeded || _posCount[after] < BinSamplesNeeded) return false;
        float dx = _refX[after] - _refX[before], dz = _refZ[after] - _refZ[before];
        float len = MathF.Sqrt(dx * dx + dz * dz);
        if (len < 1f) return false;
        float vx = world[0] - _refX[b], vz = world[2] - _refZ[b];
        float across = MathF.Abs(vx * dz - vz * dx) / len;
        return across > OffLineMetres;
    }

    /// <summary>At pit speed in the stretch before where the field enters the pits (<see cref="PitApproachMetres"/>).</summary>
    private bool OnPitApproach(float lapDistance, float speed)
    {
        if (float.IsNaN(_pitEntry) || _trackLength <= 0 || speed < PitSpeedMin || speed > PitSpeedMax) return false;
        float toEntry = _pitEntry - lapDistance;
        if (toEntry < -_trackLength / 2) toEntry += _trackLength;
        else if (toEntry > _trackLength / 2) toEntry -= _trackLength;
        return toEntry >= -50f && toEntry <= PitApproachMetres;
    }

    /// <summary>The usual speed at a point, or NaN when too little was seen there yet.</summary>
    public float UsualSpeedAt(float lapDistance)
    {
        int b = Bin(lapDistance);
        return b >= 0 && _refCount[b] >= BinSamplesNeeded ? _refSpeed[b] : float.NaN;
    }

    private bool IsSlowHere(float lapDistance, float speed)
    {
        float usual = UsualSpeedAt(lapDistance);
        if (float.IsNaN(usual)) return false;
        if (speed < StoppedSpeed && usual > StoppedSpeed * 3) return true;
        return speed < usual * SlowShare && usual - speed > SlowMargin;
    }

    private void HazardCalls(TelemetryData t, ParticipantData[] field, double now, bool playerInPit, List<Call> calls)
    {
        if (!Enabled.HasFlag(Calls.Hazards) || _trackLength <= 0 || playerInPit || t.Speed < 12f) return;
        if (t.YellowFlagState is not (YellowFlagState.NoFlag or YellowFlagState.Invalid)) return;   // full-course yellow: all slow
        if (t.SessionState == SessionState.FormationLap) return;
        if (t.SessionState == SessionState.Race && (double.IsNaN(_raceStartedAt) || now - _raceStartedAt < 15)) return;

        var slow = new List<(Car Car, ParticipantData P, float Gap)>();
        int slowAnywhere = 0;
        float range = Math.Clamp(t.Speed * (float)HazardWarnSeconds, HazardMinRange, HazardMaxRange);
        int me = PlayerIndex(t);
        for (int i = 0; i < field.Length; i++)
        {
            if (i == me) continue;
            var p = field[i];
            if (!_cars.TryGetValue(p.Name + "#" + i, out var car) || double.IsNaN(car.SlowSince)) continue;
            slowAnywhere++;
            if (now - car.SlowSince < HazardSettleSeconds) continue;
            float gap = p.CurrentLapDistance - t.LapDistance;
            if (gap < 0) gap += _trackLength;
            if (gap <= 2 || gap > range + AccidentSpread) continue;
            slow.Add((car, p, gap));
        }
        int active = field.Count(p => p.IsActive);
        if (slowAnywhere >= CautionCars || slowAnywhere >= 3 && slowAnywhere * 3 >= active) return;
        if (slow.Count == 0 || now - _lastHazardCall < 5) return;

        // A car parked at the same place (retired at the side) is called twice, not every lap
        var fresh = slow.Where(s => s.Gap <= range && now - s.Car.HazardSaidAt >= HazardPerCarSeconds
                                    && !(s.Car.HazardSaidCount >= 2 && MathF.Abs(s.P.CurrentLapDistance - s.Car.HazardSaidWhere) < 100))
                        .OrderBy(s => s.Gap).ToList();
        if (fresh.Count == 0) return;
        var nearest = fresh[0];
        var group = slow.Where(s => MathF.Abs(s.Gap - nearest.Gap) <= AccidentSpread).ToList();
        string trigger = group.Count >= 2 ? "spot_accident_ahead"
            : nearest.Car.Speed < StoppedSpeed ? "spot_stopped_ahead" : "spot_slow_car_ahead";
        foreach (var g in group)
        {
            if (!float.IsNaN(g.Car.HazardSaidWhere) && MathF.Abs(g.P.CurrentLapDistance - g.Car.HazardSaidWhere) < 100) g.Car.HazardSaidCount++;
            else g.Car.HazardSaidCount = 1;
            g.Car.HazardSaidWhere = g.P.CurrentLapDistance;
            g.Car.HazardSaidAt = now;
        }
        _lastHazardCall = now;
        double since = group.Max(g => g.Car.SlowSince) + HazardSettleSeconds;
        calls.Add(new Call(trigger, nearest.P.Name, $"{nearest.P.Name} {nearest.Car.Speed * 3.6f:F0} km/h, {nearest.Gap:F0} m ahead"
            + (group.Count >= 2 ? $", {group.Count} cars" : ""), Kind.Hazard, since));
    }

    // ── faster cars coming from behind ─────────────────────────────────────

    /// <summary>
    /// "Faster car behind": a car of another class, a car about to lap you, or (in practice and qualifying, or when it closes
    /// very fast) any car, coming up quickly within <see cref="FasterWarnSeconds"/>. Asked for by the owner after the first
    /// laps with Max (18 October): the spotter worked, but nobody said a word about the cars coming from behind until they were
    /// alongside. Once per approach of each car.
    /// </summary>
    private void FasterCalls(TelemetryData t, ParticipantData[] field, int me, double now, bool playerInPit, List<Call> calls)
    {
        if (!Enabled.HasFlag(Calls.FasterBehind) || _trackLength <= 0 || playerInPit || t.Speed < 15f) return;
        if (t.YellowFlagState is not (YellowFlagState.NoFlag or YellowFlagState.Invalid)) return;
        if (t.SessionState == SessionState.FormationLap) return;
        bool race = t.SessionState == SessionState.Race;
        if (race && (double.IsNaN(_raceStartedAt) || now - _raceStartedAt < 30) || now - _firstFrameAt < FasterQuietSeconds) return;
        if (now < _recoveringUntil) return;     // you are getting going again after an off: not now
        if (now - _lastFasterCall < FasterGapSeconds || _called != Sides.Clear) return;

        string myClass = me >= 0 ? field[me].CarClass ?? "" : t.CarClass ?? "";
        bool multi = field.Where(x => x.IsActive).Select(x => x.CarClass ?? "").Distinct().Count() >= 2;
        float myLaps = t.LapsCompleted + t.LapDistance / _trackLength;

        (Car Car, ParticipantData P, bool OtherClass)? pick = null;
        for (int i = 0; i < field.Length; i++)
        {
            if (i == me) continue;
            var p = field[i];
            if (!p.IsActive || p.PitMode != PitMode.None || !_cars.TryGetValue(p.Name + "#" + i, out var car)) continue;
            if (car.FasterSaid || car.Alongside || float.IsNaN(car.TimeBehind) || float.IsNaN(car.PaceGain)) continue;
            // Quicker than your normal pace, coming closer now, and at your gearbox soon at your normal pace
            if (car.TimeBehind < FasterMinSeconds || car.TimeBehind > FasterWarnSeconds || car.PaceGain < FasterClosing
                || car.ClosingBehind < FasterClosing / 2 || car.TimeBehind / car.PaceGain > FasterCatchSeconds) continue;
            bool otherClass = multi && (p.CarClass ?? "") != myClass;
            // A lap or more up on you in the race (the race order counts laps, the track position alone does not)
            bool lapping = race && p.LapsCompleted + p.CurrentLapDistance / _trackLength - myLaps > 0.5f;
            if (race && !otherClass && !lapping && car.PaceGain < FasterClosingAny) continue;
            if (pick == null || car.GapBehind < pick.Value.Car.GapBehind) pick = (car, p, otherClass);
        }
        if (pick is not { } f) return;
        f.Car.FasterSaid = true;
        _lastFasterCall = now;
        string cls = f.P.CarClass ?? "";
        // "Faster LMDh" only for a class that is faster; a GT4 that catches your GT3 is "a faster car"
        bool fasterClass = f.OtherClass && cls.Length > 0 && FasterClass(cls, myClass);
        calls.Add(new Call(fasterClass ? "spot_faster_class_behind" : "spot_faster_behind", fasterClass ? cls : null,
            $"{f.P.Name} ({cls}) {f.Car.TimeBehind:F2} s ({f.Car.GapBehind:F0} m) behind, {f.Car.PaceGain * 100:F0}% quicker than your pace, "
            + $"gaining {f.Car.ClosingBehind:F2} s/s", Kind.Behind, now));
    }

    /// <summary>The player's normal speed at a point of the lap: their own once they drove there normally
    /// <see cref="OwnPassesNeeded"/> times (or once, when that was not far below the field), else the field's usual speed; NaN
    /// when neither is known yet.</summary>
    public float NormalSpeedAt(float lapDistance)
    {
        int point = TimingPoint(lapDistance);
        if (point < 0) return float.NaN;
        if (_ownPasses[point] >= OwnPassesNeeded) return _ownSpeed[point];
        // One pass so far (the first lap): the player's own speed there unless it is far below the field's (that pass went
        // wrong); the field's mixes every class and what it learned while the cars were still getting up to speed
        float field = UsualSpeedAt(lapDistance);
        if (_ownPasses[point] == 1 && (float.IsNaN(field) || _ownSpeed[point] >= field * OwnSlowShare)) return _ownSpeed[point];
        return field;
    }

    /// <summary>
    /// The player's own pace per timing point. Quicker passes count fully, slower ones a little: the normal pace is the pace
    /// the player has when nothing goes wrong. A pass below <see cref="OwnSlowShare"/> of it is not counted (an off, a spin, a
    /// car in the way), unless it happens three passes in a row there (rain, damage: the pace has changed).
    /// </summary>
    private void LearnOwn(int point, float speed, bool normal)
    {
        if (point < 0 || point >= _ownSpeed.Length) { _ownPoint = -1; return; }
        bool entered = point != _ownPoint;
        _ownPoint = point;
        if (!normal || speed < MinPlayerSpeed) return;
        float known = _ownSpeed[point];
        if (_ownPasses[point] >= OwnPassesNeeded && speed < known * OwnSlowShare)
        {
            if (entered && ++_ownSlowPasses[point] >= 3) { _ownSpeed[point] = speed; _ownSlowPasses[point] = 0; }
            return;
        }
        if (entered) { _ownPasses[point]++; _ownSlowPasses[point] = 0; }
        float w = _ownPasses[point] <= 1 ? 1f : speed > known ? 0.5f : 0.1f;
        _ownSpeed[point] = known + (speed - known) * w;
    }

    /// <summary>Is that class quicker than the player and the player's own class (over the session so far)?</summary>
    private bool FasterClass(string cls, string myClass)
    {
        if (!_classPace.TryGetValue(cls, out var other) || other.Time < 20) return false;
        double mine = _classPace.TryGetValue(myClass, out var m) && m.Time >= 20 ? m.Normal / m.Time : 1;
        return other.Normal / other.Time >= Math.Max(1, mine) * (1 + FasterClassMargin);
    }

    private int TimingPoint(float lapDistance) =>
        _passedAt.Length == 0 || lapDistance < 0 ? -1 : Math.Min((int)(lapDistance / TimingMetres), _passedAt.Length - 1);

    // ── the pits ───────────────────────────────────────────────────────────

    private void PitCall(TelemetryData t, ParticipantData[] field, int i, int me, Car car, double now, List<Call> calls)
    {
        if (!Enabled.HasFlag(Calls.Pits) || t.SessionState != SessionState.Race) return;
        if (double.IsNaN(_raceStartedAt) || now - _raceStartedAt < PitQuietAfterStart) return;
        // Not while you are in the pit lane yourself: your box is next to the exit, so every car leaving was "close" (28 Oct
        // 2026, RaceRoom Imola: nine "comes out of the pits, ahead of you" during the player's own stop). On the track again
        // the spotter shows the cars that came out with you.
        if (t.PitMode != PitMode.None) { car.PitInCalled = false; return; }
        var p = field[i];
        if (p.RaceState is RaceState.Finished or RaceState.Retired or RaceState.DNF or RaceState.Disqualified) return;

        // The places in the player's class (in a single-class race: the whole field)
        string cls = me >= 0 ? field[me].CarClass ?? "" : t.CarClass ?? "";
        bool multi = field.Where(x => x.IsActive).Select(x => x.CarClass ?? "").Distinct().Count() >= 2;
        bool sameClass = !multi || (p.CarClass ?? "") == cls;
        int myPos = t.Position > 0 ? t.Position : me >= 0 ? field[me].RacePosition : 0;
        int Rank(int racePos) => !multi ? racePos
            : 1 + field.Count(x => x.IsActive && (x.CarClass ?? "") == cls && x.RacePosition > 0 && x.RacePosition < racePos);
        int theirs = Rank(p.RacePosition), mine = Rank(myPos);
        bool near = sameClass && myPos > 0 && p.RacePosition > 0 && Math.Abs(theirs - mine) <= PitPlaces;

        if (car.InPit)
        {
            car.PitInCalled = near;
            if (!near) return;
            calls.Add(new Call("spot_pit_in", p.Name, $"{p.Name} P{theirs} in, you P{mine}", Kind.Pit, car.PitCandidateSince));
            return;
        }

        float onTrack = p.CurrentLapDistance - t.LapDistance;
        if (_trackLength > 0)
        {
            if (onTrack > _trackLength / 2) onTrack -= _trackLength;
            if (onTrack < -_trackLength / 2) onTrack += _trackLength;
        }
        bool close = MathF.Abs(onTrack) < PitExitNear;
        // Out again: the car that was called going in (it lost places in the stop), a car near you in the race, or one that
        // comes out on the track near you
        bool calledIn = car.PitInCalled;
        car.PitInCalled = false;
        if (!near && !close && !calledIn) return;
        // Ahead or behind: on the track when it is close (that is the car you will meet), else in the race order
        bool ahead = close ? onTrack > 0 : p.RacePosition < myPos;
        calls.Add(new Call(ahead ? "spot_pit_out_ahead" : "spot_pit_out_behind", p.Name,
            $"{p.Name} P{theirs} out, {onTrack:F0} m on the track, you P{mine}", Kind.Pit, car.PitCandidateSince));
    }
}
