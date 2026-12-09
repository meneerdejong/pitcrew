// Speelt een verzonnen race (of kwalificatie) met een heel veld door Fred en Ed
// en laat zien wat ze zeggen, op speltijd. Opgenomen sessies hebben geen
// deelnemers, dus het veld wordt hier gesimuleerd: tempoverschillen, auto's die
// achter elkaar vastzitten en inhalen, pitstops, een spin met gele vlag, een
// uitvaller, de speler van de baan en in contact, regen als je wilt, en de finish.
//
//   CommentarySim [--session race|qualify|practice] [--laps 10] [--minutes 12]
//                 [--cars 16] [--grid 12] [--seed 1] [--rain-at LAP] [--player-pit LAP]
//                 [--busy SECONDEN] [--player NAAM] [--no-field] [--triggers] [--events] [--gaps]
//                 [--summary pad]   the duo's lines as data for tools/eval (the archive's night scores them every night)
//                 [--truth pad]   every line with what the simulation knew at that moment (order, pits, retired, trouble): the answer
//                                 tools/commentary-sim/fred_eval.py checks the lines against. A simulated race, never a recorded one.
//
// --busy: om de zoveel seconden praat Jack of Carlo (de zendtijd is gedeeld).
// --records: PitCrew lap records on the track (any car and this car) for the quiet spells; --player-spin LAP: the player
// spins on that lap (RaceAwareness's call, RaceCommentary.PlayerIncident).
// --ai: Fred and Ed's AI line in the quiet spells (RaceCommentary.AiColour, Ai/CalmMoments) with a fake AI that words the facts
// it was given; the facts are checked against the simulated field (places, the player, gaps). --ai-slow S: the answer comes
// after S seconds of race time (over 12: the quiet spell gets a line of the rules instead).
using System.Globalization;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Ai;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

if (args.Contains("--check-endurance")) return EnduranceChecks.Run() | EnduranceEdgeChecks.Run();

string sessionArg = Arg("--session") ?? "race";
int laps = IntArg("--laps", 10);
int minutes = IntArg("--minutes", 12);
int carCount = Math.Clamp(IntArg("--cars", 16), 2, 24);
int playerGrid = Math.Clamp(IntArg("--grid", 12), 1, carCount);
int seed = IntArg("--seed", 1);
int rainAt = IntArg("--rain-at", 0);
int playerPit = IntArg("--player-pit", 0);
double busy = IntArg("--busy", 0);
string playerName = Arg("--player") ?? "André de Jong";
bool showTriggers = args.Contains("--triggers");
bool showEvents = args.Contains("--events");
bool showGaps = args.Contains("--gaps");
// --continuous: commentary mode (CoachingEngine.BroadcastMode): Fred as a running story, and the air as in the app with sound
// (free a second after the line has been said, about 15 characters a second); prints how long the silences were.
bool continuous = args.Contains("--continuous");
bool noField = args.Contains("--no-field");   // zoals AC: geen deelnemerslijst, alleen de speler
// --late-pit-flag: the game flags the pit mode only at the entry line (measured on the real drive: the player braked from 113 to
// 50 km/h and ran about six seconds before the flag rose), so a car on its way in looks slow but is not marked as pitting.
bool latePitFlag = args.Contains("--late-pit-flag");
// --multiclass: three classes (LMDh, GT3 about 7% slower, GT4 about 15% slower), the player in LMDh; as the race of 1 October.
bool multiclass = args.Contains("--multiclass");
// --spin-ahead: the car right in front of the player spins at the hairpin instead of a random car, so the player gains a place
// that is no overtake (9 Oct 2026: "Great move!" for a place handed over by a spin).
bool spinAhead = args.Contains("--spin-ahead");
bool spinAheadDone = false;
// --server-feed: as on a PitCrew server (Ams2ServerFeed): contact comes from the server with both names, plus a track-limits
// penalty (lap 3), a race-director kick (lap 4) and a driver who disconnects (lap 5).
bool serverFeed = args.Contains("--server-feed");
int serverStep = 0;
// --join-lap N: Fred joins as the leader starts lap N, the way a replay or another car live is watched (ReplayCoachSession):
// the tracker and Fred start then, with the opening of a race already running (RaceCommentary.WatchIntro), without the
// player's own data (the field only). Prints how long the first line took.
int joinLap = IntArg("--join-lap", 0);
bool joined = joinLap <= 0;
double joinedAt = 0;

var session = sessionArg switch
{
    "qualify" => SessionState.Qualify,
    "practice" => SessionState.Practice,
    _ => SessionState.Race,
};
bool isRace = session == SessionState.Race;

var rng = new Random(seed);
var track = new SimTrack();

// ── Het veld ──
string[] names =
{
    "Niels Kuipers", "Luuk Zonneveld", "Rens Mulder", "Floris van Dieren", "Bas Hendriks", "Thijs Visser",
    "Niek Lindeman", "Olav Hermans", "Wouter Bos", "Bram van Leeuwen", "Ruben 's-Gravenmade", "Martijn Evers",
    "Stijn Meijer", "Sven Bakker", "Joost de Ruiter", "Daan Schipper", "Timon Klaassen", "Koen Wessels",
    "Jesse van Dijk", "Lars Smit", "Tim de Vries", "Mees Jansen", "Gijs Peters",
};
var cars = new List<SimCar>();
for (int i = 0; i < carCount; i++)
{
    bool player = i == carCount - 1;
    // Tempo: tot ruim twee seconden per ronde verschil, de speler in het middenveld.
    float offset = player ? 0.9f : (float)(rng.NextDouble() * 2.2);
    int cls = multiclass && !player ? i % 3 : 0;
    offset += cls == 1 ? track.ReferenceLap * 0.07f : cls == 2 ? track.ReferenceLap * 0.15f : 0f;
    cars.Add(new SimCar
    {
        Name = player ? playerName : names[i % names.Length],
        IsPlayer = player,
        Pace = track.ReferenceLap / (track.ReferenceLap + offset),
        Class = !multiclass ? "GT1" : cls == 0 ? "LMDh" : cls == 1 ? "GT3" : "GT4",
    });
}

// Startopstelling: grotendeels op tempo (zoals een kwalificatie), met ruis; de speler op --grid.
var grid = cars.Where(c => !c.IsPlayer)
    .OrderByDescending(c => c.Pace + (float)(rng.NextDouble() - 0.5) * 0.012f).ToList();
grid.Insert(playerGrid - 1, cars.Single(c => c.IsPlayer));
for (int i = 0; i < grid.Count; i++)
{
    grid[i].Grid = i + 1;
    grid[i].Dist = -(i * 9 + 6);
}

// ── Draaiboek ──
var others = cars.Where(c => !c.IsPlayer).ToList();
var spinner = others[rng.Next(others.Count)];
int spinLap = IntArg("--spin-lap", isRace ? Math.Max(2, laps / 3) : 3);   // --spin-lap 1: a spin on the opening lap
var retiree = others.Where(c => c != spinner).ElementAt(rng.Next(others.Count - 1));
int retireLap = Math.Max(3, (int)(laps * 0.6));
var pitters = others.Where(c => c != retiree).OrderBy(_ => rng.Next()).Take(Math.Min(4, others.Count - 1)).ToList();
foreach (var c in pitters) c.PitLap = Math.Max(2, laps / 2 + rng.Next(-1, 2));
var me = cars.Single(c => c.IsPlayer);
if (playerPit > 0) me.PitLap = playerPit;

// ── Fred en Ed ──
double t = 0;
var epoch = new DateTime(2026, 9, 24, 20, 0, 0);
DateTime Now() => epoch.AddSeconds(t);

var air = new SimAir(() => t, showTriggers, continuous);
var truthLines = new List<object>();
double firstFinish = -1;
air.OnSay = (time, who, trigger, text) =>
{
    if (Arg("--truth") == null) return;
    var order = Order();
    truthLines.Add(new
    {
        t = time, who, trigger, text,
        order = order.Where(c => c.State != RaceState.Retired).Select(c => c.Name).ToArray(),
        pit = cars.Where(c => c.Pit != PitMode.None).Select(c => c.Name).ToArray(),
        pitted = cars.Where(c => c.Pitted).Select(c => c.Name).ToArray(),
        retired = cars.Where(c => c.State == RaceState.Retired).Select(c => c.Name).ToArray(),
        finished = cars.Where(c => c.State == RaceState.Finished).Select(c => c.Name).ToArray(),
        trouble = cars.Where(c => time - c.LastTrouble < 20).Select(c => c.Name).ToArray(),
    });
};
var tracker = new ParticipantTracker { Clock = Now };
var responseManager = new ResponseManager();
string lang = Arg("--lang") ?? "en";   // Fred and Ed in another language: --lang nl|de|fr|es|it
PitCrewSharp.Services.Localization.LocalizationService.Instance.SetLanguage(lang);
responseManager.SetLanguage(lang);
var commentary = new RaceCommentary(responseManager, air, seed)
{
    Clock = Now,
    CornerName = track.CornerAt,
    Continuous = continuous,
    ReplayViewing = joinLap > 0,
};
commentary.Attach(tracker);
tracker.StartSession(track.Length, isRace);
int aiAsked = 0;
var aiProblems = new List<string>();
// --ai-slow: answers that come in later, completed by the race loop on race time (not on another thread's clock)
var aiPending = new List<(double Due, TaskCompletionSource<string?> Answer, string Line)>();
if (args.Contains("--ai"))
{
    double aiSlow = IntArg("--ai-slow", 0);
    commentary.AiLog += m => Console.WriteLine($"   ~ {(int)(t / 60):00}:{(int)t % 60:00} (ai) {m}");
    commentary.AiColour = (persona, facts, _) =>
    {
        aiAsked++;
        CheckRaceFacts(facts, CalmMoments.ColourQuestion(facts, persona));
        // The closest gap in the facts, as a commentator would pick it
        var close = facts.Cars.Where(c => c.GapAheadS is float).OrderBy(c => c.GapAheadS).FirstOrDefault();
        string line = close != null ? $"{close.Name} is {close.GapAheadS:0.0} s behind the car ahead in P{close.Position}."
                                    : $"{facts.Cars[0].Name} leads on lap {facts.LeaderLap}.";
        if (aiSlow <= 0) return Task.FromResult<string?>(line);
        var answer = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        aiPending.Add((t + aiSlow, answer, line));
        return answer.Task;
    };
}

// The facts the AI gets, against the simulation: the places as the sim has them, the player once and by name, real gaps
void CheckRaceFacts(CalmMoments.RaceFacts facts, string question)
{
    var order = Order();
    string at = $"{(int)(t / 60):00}:{(int)t % 60:00}";
    void Problem(string what) { aiProblems.Add($"{at} {what}"); Console.WriteLine($"   ! {at} AI FACTS: {what}"); }
    Console.WriteLine($"   ~ {at} (ai facts) lap {facts.LeaderLap}/{facts.TotalLaps}, {facts.FieldSize} cars: "
        + string.Join("; ", facts.Cars.Select(c => $"P{c.Position} {c.Name}{(c.IsPlayer ? "*" : "")}{(c.CarClass != null ? $" [{c.CarClass} P{c.ClassPosition}]" : "")}{(c.GapAheadS is float g ? $" +{g:0.0}" : "")}{(c.InPit ? " pit" : "")}")));
    if (facts.Player != playerName) Problem($"the player is '{facts.Player}', not '{playerName}'");
    if (!question.Contains($"speak of {playerName} in the third person") || !question.Contains("never give advice")) Problem("the question doesn't keep the player third person and uncoached");
    if (me.State == RaceState.Racing && facts.Cars.Count(c => c.IsPlayer) != 1) Problem($"{facts.Cars.Count(c => c.IsPlayer)} cars marked as the player");
    if (facts.Cars.Zip(facts.Cars.Skip(1)).Any(p => p.Second.Position <= p.First.Position)) Problem("places not in order");
    if (Enumerable.Range(1, Math.Min(5, facts.FieldSize)).Any(p => facts.Cars.All(c => c.Position != p))) Problem("not the first five");
    foreach (var c in facts.Cars)
    {
        var car = cars.FirstOrDefault(x => x.Name == c.Name || (!x.IsPlayer && RaceCommentary.Surname(x.Name) == c.Name));
        if (car == null) { Problem($"'{c.Name}' is no driver in the race"); continue; }
        if (car.IsPlayer != c.IsPlayer) Problem($"{c.Name}: player mark wrong");
        if (multiclass ? c.CarClass != car.Class || c.ClassPosition < 1 : c.CarClass != null) Problem($"{c.Name}: class {c.CarClass} P{c.ClassPosition}, the car is {car.Class}");
        int simPlace = order.IndexOf(car) + 1;
        if (simPlace != c.Position) Console.WriteLine($"   . {at} (ai facts) {c.Name} P{c.Position}, the sim has P{simPlace} (the tracker a moment behind)");
        if (c.GapAheadS is float gap && c.Position >= 2 && simPlace >= 2 && simPlace == c.Position)
        {
            double real = TrueGap(order[simPlace - 2], car);
            if (!double.IsNaN(real) && Math.Abs(real - gap) > 1.0) Problem($"{c.Name}: gap {gap:0.0} s, the sim has {real:0.0} s");
        }
    }
}
if (showEvents)
{
    string T() => $"{(int)(t / 60):00}:{(int)t % 60:00}";
    tracker.OnOvertake += (_, e) => Console.WriteLine($"   . {T()} overtake {e.OvertakerName} > {e.PassedName} P{e.NewPosition} {e.Class} pace {e.PaceDelta:0.00}");
    tracker.OnBattle += (_, e) => Console.WriteLine($"   . {T()} battle P{e.Position} {e.Driver1Name} / {e.Driver2Name} gap {e.GapSeconds:0.00} laps {e.Laps}");
    tracker.OnIncident += (_, e) => Console.WriteLine($"   . {T()} incident {e.Kind} {e.DriverName} P{e.Position} (sim: {Describe(e.DriverName)})");
    tracker.OnDriverPitting += (_, e) => Console.WriteLine($"   . {T()} pit in {e.DriverName} P{e.Position}");
    tracker.OnDriverLeftPits += (_, e) => Console.WriteLine($"   . {T()} pit out {e.DriverName} P{e.Position}");
    tracker.OnDriverRetired += (_, e) => Console.WriteLine($"   . {T()} retired {e.DriverName} P{e.Position}");
    tracker.OnFastestLap += (_, e) => Console.WriteLine($"   . {T()} fastest {e.DriverName} {e.LapTime:0.000}");
    tracker.OnDriverFinished += (_, e) => Console.WriteLine($"   . {T()} finish {e.DriverName} P{e.Position} grid {e.GridPosition} led {e.LapsLed}");
}
string Describe(string name)
{
    var c = cars.First(x => x.Name == name);
    return $"{c.Speed:0} m/s, pit {c.Pit}, state {c.State}, spin {c.SpinTimer:0.0}";
}

const double dt = 0.1;
const double startAt = 8;
double end = isRace ? 60 * 60 : minutes * 60;
bool flag = false;
int finishOrder = 0;
double yellowUntil = -1;
bool contactDone = false, offDone = false;
double lastBusy = 0;
bool allDone = false;
double doneAt = double.MaxValue;

Console.WriteLine($"{(isRace ? $"Race, {laps} ronden" : $"{sessionArg}, {minutes} min")}, {carCount} auto's, " +
                  $"{playerName} start P{playerGrid}, seed {seed}. Spin: {spinner.Name} (ronde {spinLap}), " +
                  (isRace ? $"uitvaller: {retiree.Name} (ronde {retireLap}), pitstops: {string.Join(", ", pitters.Select(p => p.Name))}" : ""));
Console.WriteLine();

if (!isRace)
{
    // Kwalificatie/training: iedereen vanuit de pits, met een paar tellen ertussen.
    foreach (var (c, i) in cars.OrderBy(_ => rng.Next()).Select((c, i) => (c, i)))
    {
        c.Dist = -track.Length * 0.4 - i * 12;
        c.State = RaceState.Racing;
        c.ReleaseAt = i * 6;
    }
}

if (joined) commentary.StartSession(Build(), "Automobilista 2");
if (args.Contains("--records"))
    commentary.SetTrackRecords("Hockenheim", new RaceCommentary.TrackRecord("Bas Hendriks", "Porsche 963 GTP", 88.412f, false),
        new RaceCommentary.TrackRecord("Niels Kuipers", "Panoz Esperante GTR-1", 95.130f, false));
// --last-race P[/class]: the player's last race here finished in P (the coaches' memory, Fred and Ed in a quiet spell)
if (Arg("--last-race") is { } lastRace)
{
    var parts = lastRace.Split('/');
    commentary.SetPlayerHistory(new PitCrewSharp.Core.Coaching.SessionMemory
    {
        SessionId = 1, SessionType = "Race", FinishRank = int.Parse(parts[0]), ClassName = parts.Length > 1 ? parts[1] : null,
    });
}
int playerSpinLap = IntArg("--player-spin", 0);
bool playerSpinDone = false;

// --crashes: contact between two cars running close, a big moment that is caught, and a three-car pile-up (Laguna Seca,
// 2 October: "crashes are what make the heart pump"; the tracker only knew spins and slow cars).
bool crashes = args.Contains("--crashes");
int momentLap = Math.Max(2, laps / 4), contactLap = Math.Max(3, laps * 2 / 5), pileupLap = Math.Max(4, laps * 7 / 10);
bool momentDone = false, contactCarsDone = false, pileupDone = false;
void Scripted()
{
    if (!crashes) return;
    int leaderLaps = cars.Max(c => c.LapsCompleted);
    var racing = cars.Where(c => !c.IsPlayer && c.State == RaceState.Racing && c.Pit == PitMode.None && c.SpinTimer <= 0 && c.DropTimer <= 0).ToList();
    void Drop(SimCar c, float to, double seconds, string what)
    {
        c.DropTo = to;
        c.DropTimer = seconds;
        Console.WriteLine($"   ! {t,6:F0}s sim: {what} {c.Name} (P{Order().IndexOf(c) + 1}) at {track.LapDistance(c.Dist):F0} m");
    }
    if (!momentDone && leaderLaps >= momentLap && racing.Count > 0)
    {
        momentDone = true;
        Drop(racing[rng.Next(racing.Count)], 0.3f, 1.2, "big moment, caught:");
    }
    if (!contactCarsDone && leaderLaps >= contactLap)
    {
        var pair = racing.SelectMany(a => racing.Where(b => b != a && b.Dist > a.Dist && b.Dist - a.Dist < 10).Select(b => (a, b))).FirstOrDefault();
        if (pair.a != null)
        {
            contactCarsDone = true;
            Drop(pair.a, 0.3f, 3, "contact:");
            Drop(pair.b, 0.3f, 3, "contact:");
            if (serverFeed) commentary.PostServerEvent(new RaceCommentary.ServerEvent("contact", pair.a.Name, pair.b.Name));
        }
    }
    if (!pileupDone && leaderLaps >= pileupLap)
    {
        var trio = racing.Select(a => racing.Where(b => b.Dist >= a.Dist && b.Dist - a.Dist < 80).OrderBy(b => b.Dist).Take(3).ToList())
                         .FirstOrDefault(g => g.Count == 3);
        if (trio != null)
        {
            pileupDone = true;
            foreach (var c in trio) Drop(c, 0.05f, 5, "pile-up:");
            yellowUntil = t + 16;
        }
    }
}

int lastPlayerLaps = 0;
while (t < end && t < doneAt + 25)
{
    Scripted();
    Step();
    var tel = Build();
    if (joinLap > 0)
    {
        if (!joined && cars.Max(c => c.LapsCompleted) < joinLap - 1) { t += dt; continue; }
        // As ReplayCoachSession.FieldSnapshot: the field, nobody's own car
        tel.PlayerName = "";
        tel.Position = 0;
        tel.ViewingOtherCar = true;
        if (!joined)
        {
            joined = true;
            joinedAt = t;
            tracker.StartSession(track.Length, isRace);
            commentary.StartSession(tel, "Automobilista 2", quietIntro: true, watchIntro: RaceCommentary.WatchIntro.Replay);
            tracker.Update(tel);
            Console.WriteLine($"   ! {t,6:F0}s sim: Fred joins as the leader starts lap {joinLap}");
            t += dt;
            continue;
        }
    }

    // Zoals de app: ronde klaar -> tracker -> Fred en Ed kijken -> contact -> de voorrangsketen.
    if (joinLap <= 0 && me.LapsCompleted > lastPlayerLaps)
    {
        lastPlayerLaps = me.LapsCompleted;
        bool pb = me.LastLap > 0 && Math.Abs(me.LastLap - me.BestLap) < 0.0005f;
        commentary.OnPlayerLap(me.LastLap, pb);
    }
    tracker.Update(tel);
    if (serverFeed && isRace)
    {
        commentary.ServerFeedAlive(TimeSpan.FromSeconds(10));
        var field = Order().Where(x => !x.IsPlayer).ToList();
        int lead = cars.Max(c => c.LapsCompleted);
        if (serverStep == 0 && lead >= 3) { serverStep = 1; ServerSays("track_limits", field[3].Name); }
        if (serverStep == 1 && lead >= 4) { serverStep = 2; ServerSays("kicked", field[6].Name); }
        if (serverStep == 2 && lead >= 5) { serverStep = 3; ServerSays("left", field[9].Name); }
    }
    foreach (var due in aiPending.Where(p => t >= p.Due).ToList())
    {
        aiPending.Remove(due);
        due.Answer.SetResult(due.Line);
    }
    commentary.Observe(tel);
    if (playerSpinLap > 0 && !playerSpinDone && me.LapsCompleted == playerSpinLap - 1 && tel.LapDistance > 3000)
    {
        playerSpinDone = true;
        Console.WriteLine($"   ! {t,6:F0}s sim: the player spins at {tel.LapDistance:F0} m (PlayerIncident: {commentary.PlayerIncident("spin", tel.LapDistance)})");
    }
    if (joinLap <= 0 && tel.LastCollisionMagnitude > 0 && !contactDone)
    {
        contactDone = true;
        commentary.PlayerContact(tel, wall: false, major: false);
    }
    commentary.SpeakNext();

    if (showGaps && isRace && t > startAt && Math.Abs(t % 10) < dt / 2)
    {
        var o = Order();
        for (int i = 0; i + 1 < o.Count && i < 4; i++)
        {
            if (o[i].State != RaceState.Racing || o[i + 1].State != RaceState.Racing) continue;
            double real = TrueGap(o[i], o[i + 1]);
            Console.WriteLine($"   ~ {(int)(t / 60):00}:{(int)t % 60:00} gap P{i + 1}-P{i + 2} tracker {tracker.GapBetween(o[i].Name, o[i + 1].Name):0.00} echt {real:0.00} ({o[i].Name} / {o[i + 1].Name})");
        }
    }

    if (busy > 0 && t - lastBusy >= busy && air.IsClear())
    {
        lastBusy = t;
        air.Say("(Jack of Carlo praat)", rng.Next(2) == 0 ? "Jack" : "Carlo", "other");
    }

    if (!allDone && isRace && cars.All(c => c.State is RaceState.Finished or RaceState.Retired))
    {
        allDone = true;
        doneAt = t;
    }
    t += dt;
}

// ── Uitslag en telling ──
Console.WriteLine();
Console.WriteLine("Uitslag:");
foreach (var c in Order())
    Console.WriteLine($"  P{Order().IndexOf(c) + 1,-3} {c.Name,-22} start P{c.Grid,-3} beste {Lap(c.BestLap)}  {(c.State == RaceState.Retired ? "uitgevallen" : "")}{(c.IsPlayer ? "  <- speler" : "")}");
Console.WriteLine();
var fred = air.Log.Count(l => l.Who == "Fred");
var ed = air.Log.Count(l => l.Who == "Ed");
Console.WriteLine($"Fred {fred} zinnen, Ed {ed} ({(fred > 0 ? 100 * ed / fred : 0)}% antwoord).");
{
    // The silence between the end of one line (spoken at about 15 characters a second) and the start of the next, in the race
    var spoken = air.Log.Where(l => l.T > Math.Max(startAt, joinedAt)).OrderBy(l => l.T).ToList();
    if (joinLap > 0)
        Console.WriteLine(spoken.Count > 0
            ? FormattableString.Invariant($"Joined at {joinedAt:0} s: the first line {spoken[0].T - joinedAt:0.0} s later ({spoken[0].Trigger}), {spoken.Count} lines in {(spoken[^1].T - joinedAt) / 60:0.0} min")
            : FormattableString.Invariant($"Joined at {joinedAt:0} s: not a word"));
    var silences = spoken.Zip(spoken.Skip(1), (a, b) => b.T - (a.T + a.Text.Length / 15.0)).Where(x => x > 0).OrderBy(x => x).ToList();
    if (silences.Count > 0)
        Console.WriteLine(FormattableString.Invariant(
            $"Silences in the race: median {silences[silences.Count / 2]:0.0} s, 90% under {silences[(int)(silences.Count * 0.9)]:0.0} s, longest {silences[^1]:0.0} s; talking {100 * spoken.Sum(l => l.Text.Length / 15.0) / Math.Max(1, spoken[^1].T - spoken[0].T):0}% of the time"));
}
Console.WriteLine("Per onderwerp: " + string.Join(", ", air.Log.Where(l => l.Who is "Fred" or "Ed")
    .GroupBy(l => l.Trigger).OrderByDescending(g => g.Count()).Select(g => $"{g.Key} {g.Count()}")));
var spokenNames = cars.Where(c => air.Log.Any(l => l.Text.Contains(RaceCommentary.Surname(c.Name)))).Count();
Console.WriteLine($"Coureurs genoemd: {spokenNames} van {cars.Count}.");
if (Arg("--truth") is { } truthPath)
{
    File.WriteAllText(truthPath, System.Text.Json.JsonSerializer.Serialize(new
    {
        seed, session = sessionArg, laps, no_field = noField, joined_at = joinedAt, first_finish = firstFinish,
        field = cars.Select(c => new { name = c.Name, surname = RaceCommentary.Surname(c.Name), player = c.IsPlayer }).ToArray(),
        lines = truthLines,
    }, new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
}
if (Arg("--summary") is { } summaryPath)
{
    // Fred and Ed's lines as data for tools/eval, in the shape of the corner coach sim's summary but on the race clock:
    // the archive's night scores the duo on this simulated race, since the recorded sessions hold no field.
    var duo = air.Log.Where(l => l.Who is "Fred" or "Ed").OrderBy(l => l.T).ToList();
    int repeats = duo.Select((x, i) => duo.Take(i).Any(y => y.Text == x.Text && x.T - y.T < 300)).Count(r => r);
    var inRace = duo.Where(l => l.T > Math.Max(startAt, joinedAt)).ToList();
    double longestGap = inRace.Count > 1 ? inRace.Zip(inRace.Skip(1)).Max(p => p.Second.T - (p.First.T + p.First.Text.Length / 15.0)) : 0;
    string Clock(double s) => TimeSpan.FromSeconds(s).ToString(@"hh\:mm\:ss");
    var summary = new
    {
        session = $"commentary-{sessionArg}-seed{seed}", track = "Simulatie", car = multiclass ? "LMDh/GT3/GT4" : "GT3",
        type = sessionArg, laps = isRace ? laps : 0, cars = carCount, lines = duo.Count,
        per_persona = duo.GroupBy(l => l.Who).ToDictionary(g => g.Key, g => g.Count()), repeats_5min = repeats,
        longest_silence_s = Math.Round(Math.Max(0, longestGap)), start = Clock(0),
        talking_pct = inRace.Count > 1 ? Math.Round(100 * inRace.Sum(l => l.Text.Length / 15.0) / Math.Max(1, inRace[^1].T - inRace[0].T)) : 0,
        per_trigger = duo.GroupBy(l => l.Trigger).OrderByDescending(g => g.Count()).ToDictionary(g => g.Key, g => g.Count()),
        lines_said = duo.Select(l => new { t = Clock(l.T), who = l.Who, text = l.Text, trigger = l.Trigger }),
    };
    File.WriteAllText(summaryPath, System.Text.Json.JsonSerializer.Serialize(summary,
        new System.Text.Json.JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
}
if (args.Contains("--ai"))
{
    string[] fillers = { "history_fact", "record_track", "record_track_field", "mem_last_race", "mem_last_race_win", "mem_last_race_class" };
    int aiFred = air.Log.Count(l => l.Trigger == "ai_colour"), aiEd = air.Log.Count(l => l.Trigger == "ai_colour_ed");
    int rules = air.Log.Count(l => l.Who == "Fred" && (fillers.Contains(l.Trigger) || l.Trigger.StartsWith("banter_")));
    Console.WriteLine($"AI in quiet spells: {aiAsked} asked, {aiFred + aiEd} said (Fred {aiFred}, Ed {aiEd}), {rules} quiet spells of the rules, "
        + $"{aiProblems.Count} problems with the facts.");
    return aiProblems.Count == 0 ? 0 : 1;
}
return 0;

// ═══════════════════════════════════════════════════════════════
// De simulatie
// ═══════════════════════════════════════════════════════════════

void Step()
{
    foreach (var c in cars)
    {
        float lapDist = track.LapDistance(c.Dist);
        float target;

        if (!isRace && t < c.ReleaseAt) { c.Speed = 0; continue; }

        if (isRace && t < startAt)
        {
            c.State = RaceState.NotStarted;
            c.Speed = 0;
            continue;
        }
        if (isRace && c.State == RaceState.NotStarted) c.State = RaceState.Racing;

        if (c.State == RaceState.Retired) target = 0;
        else
        {
            target = track.Speed(lapDist) * c.Pace * c.LapNoise;
            if (!isRace && c.Dist < 0) target *= 0.85f;                      // uitloopronde vanuit de pits
            if (c.State == RaceState.Finished) target *= 0.6f;              // uitloopronde na de vlag
        }

        // Pitstop: de pitstraat in aan het eind van de ronde, stilstaan, eruit.
        if (c.PitLap > 0 && c.Pit == PitMode.None && !c.Pitted && c.LapsCompleted == c.PitLap - 1 && lapDist > track.Length - 250)
            c.Pit = PitMode.DrivingIntoPits;
        if (c.Pit == PitMode.DrivingIntoPits && lapDist is > 150 and < 1000)
        {
            c.Pit = PitMode.InPit;
            c.PitTimer = 20;
        }
        if (c.Pit == PitMode.InPit)
        {
            c.PitTimer -= dt;
            target = 0;
            if (c.PitTimer <= 0) c.Pit = PitMode.DrivingOutOfPits;
        }
        if (c.Pit == PitMode.DrivingOutOfPits && lapDist > 450)
        {
            c.Pit = PitMode.None;
            c.Pitted = true;
        }
        if (c.Pit is PitMode.DrivingIntoPits or PitMode.DrivingOutOfPits) target = Math.Min(target, 22);
        if (latePitFlag && c.PitLap > 0 && c.Pit == PitMode.None && !c.Pitted && c.LapsCompleted == c.PitLap - 1 && lapDist > track.Length - 330)
            target = Math.Min(target, 14);

        if (spinAhead && !spinAheadDone && c.IsPlayer && c.LapsCompleted >= spinLap - 1 && Math.Abs(lapDist - 2850) < 30)
        {
            var victim = cars.Where(o => !o.IsPlayer && o.Pit == PitMode.None && o.Dist > c.Dist && o.Dist - c.Dist < 200)
                .OrderBy(o => o.Dist).FirstOrDefault();
            if (victim != null)
            {
                spinAheadDone = victim.Spun = true;
                victim.SpinTimer = 8;
                yellowUntil = t + 14;
                Console.WriteLine($"   [sim] {victim.Name} spins {victim.Dist - c.Dist:0} m ahead of the player");
            }
        }
        // De spin: stilstaan bij de haarspeld, dan weer op gang.
        if (c == spinner && !spinAhead && !c.Spun && c.LapsCompleted == spinLap - 1 && Math.Abs(lapDist - 2900) < 30)
        {
            c.Spun = true;
            c.SpinTimer = 6;
            yellowUntil = t + 14;
        }
        if (c.SpinTimer > 0 || c.DropTimer > 0 || c.Pit != PitMode.None) c.LastTrouble = t;
        if (c.SpinTimer > 0)
        {
            c.SpinTimer -= dt;
            target = 1.5f;
            c.Speed = Math.Min(c.Speed, 4);
        }
        if (c.DropTimer > 0)
        {
            c.DropTimer -= dt;
            float held = track.Speed(lapDist) * c.Pace * c.DropTo;
            target = held;
            c.Speed = Math.Min(c.Speed, held);
        }

        // Uitvallen.
        if (isRace && c == retiree && c.State == RaceState.Racing && c.LapsCompleted == retireLap - 1 && lapDist > 2000)
            c.State = RaceState.Retired;

        // Vastzitten achter een langzamere auto, tot er een inhaalkans komt.
        if (isRace && c.State == RaceState.Racing && c.Pit == PitMode.None && c.SpinTimer <= 0)
        {
            var ahead = cars.Where(o => o != c && o.Pit == PitMode.None && o.State != RaceState.Retired && o.Dist > c.Dist && o.Dist - c.Dist < 22)
                .OrderBy(o => o.Dist).FirstOrDefault();
            if (ahead != null && target > ahead.Speed && t > c.PassingUntil)
            {
                bool zone = lapDist is > 100 and < 330 || lapDist is > 2600 and < 2880;
                double chance = Math.Clamp((c.Pace - ahead.Pace) * 40, 0.03, 0.5);
                if (zone && rng.NextDouble() < chance * dt * 10) c.PassingUntil = t + 4;
                else target = Math.Min(target, ahead.Speed * (ahead.Dist - c.Dist < 10 ? 0.95f : 1f));
            }
        }

        float delta = target - c.Speed;
        c.Speed += Math.Clamp(delta, (float)(-14 * dt), (float)(7 * dt));
        double before = c.Dist;
        c.Dist += c.Speed * dt;
        c.History.Add((t, c.Dist));
        if (c.History.Count > 1200) c.History.RemoveAt(0);

        // Over de streep.
        if (before < 0 && c.Dist >= 0) c.LapStart = t;
        int lapsNow = c.Dist >= 0 ? (int)(c.Dist / track.Length) : 0;
        if (lapsNow > c.LapsCompleted)
        {
            c.LapsCompleted = lapsNow;
            c.LastLap = (float)(t - c.LapStart);
            c.LapStart = t;
            if (!c.OffThisLap && (c.BestLap <= 0 || c.LastLap < c.BestLap)) c.BestLap = c.LastLap;
            c.OffThisLap = false;
            c.LapNoise = 1 + (float)((rng.NextDouble() - 0.5) * 0.006);
            if (!isRace && c.IsPlayer) c.Pace *= 1.0025f;   // de speler vindt tijd

            if (isRace && c.State == RaceState.Racing)
            {
                if (!flag && c.LapsCompleted >= laps && Order().First() == c) flag = true;
                if (flag)
                {
                    c.State = RaceState.Finished;
                    c.FinishOrder = ++finishOrder;
                    if (firstFinish < 0) firstFinish = t;
                }
            }
        }

        // De speler: een keer van de baan, een keer contact.
        if (c.IsPlayer && !offDone && c.LapsCompleted == 2 && Math.Abs(lapDist - 1500) < 40)
        {
            offDone = true;
            c.OffThisLap = true;
        }
    }
}

// Het echte gat: hoe lang geleden de voorste op de plek was waar de achterste nu is.
double TrueGap(SimCar ahead, SimCar behind)
{
    var h = ahead.History;
    for (int i = h.Count - 1; i > 0; i--)
        if (h[i - 1].Dist <= behind.Dist && h[i].Dist >= behind.Dist)
        {
            double f = (behind.Dist - h[i - 1].Dist) / Math.Max(1e-6, h[i].Dist - h[i - 1].Dist);
            return t - (h[i - 1].T + f * (h[i].T - h[i - 1].T));
        }
    return double.NaN;
}

List<SimCar> Order()
{
    if (!isRace)
        return cars.OrderBy(c => c.BestLap > 0 ? 0 : 1).ThenBy(c => c.BestLap > 0 ? c.BestLap : -c.Dist).ToList();
    // Wie gefinisht is staat stil op de streep (zijn ronden); de rest op afstand.
    return cars.Where(c => c.State != RaceState.Retired)
        .OrderByDescending(c => c.State == RaceState.Finished ? c.LapsCompleted * (double)track.Length : c.Dist)
        .ThenBy(c => c.FinishOrder)
        .Concat(cars.Where(c => c.State == RaceState.Retired))
        .ToList();
}

TelemetryData Build()
{
    var order = Order();
    var parts = cars.Select(c => new ParticipantData
    {
        IsActive = true,
        Name = c.Name,
        CarClass = c.Class,
        CurrentLapDistance = track.LapDistance(c.Dist),
        RacePosition = order.IndexOf(c) + 1,
        LapsCompleted = c.LapsCompleted,
        CurrentLap = c.LapsCompleted + 1,
        Speed = c.Speed,
        RaceState = c.State,
        PitMode = c.Pit,
        FastestLapTime = c.BestLap,
        LastLapTime = c.LastLap,
    }).ToArray();

    int collisionWith = -1;
    float collision = 0;
    if (!contactDone && me.LapsCompleted >= 4 && isRace)
    {
        var near = cars.Where(o => o != me && o.Pit == PitMode.None && Math.Abs(o.Dist - me.Dist) < 12).FirstOrDefault();
        if (near != null)
        {
            collisionWith = cars.IndexOf(near);
            collision = 20;
        }
    }

    float rain = 0;
    if (rainAt > 0)
    {
        double leader = order.First().Dist / track.Length;
        if (leader >= rainAt) rain = (float)Math.Min(0.4, 0.12 + (leader - rainAt) * 0.3);
    }

    return new TelemetryData
    {
        GameState = GameState.IngamePlaying,
        SessionState = session,
        RaceState = me.State,
        TrackName = "Hockenheim",
        TrackVariation = "GP",
        CarName = "Panoz Esperante GTR-1",
        CarClass = me.Class,
        TrackLength = track.Length,
        Position = order.IndexOf(me) + 1,
        NumParticipants = cars.Count,
        CurrentLap = me.LapsCompleted + 1,
        LapsCompleted = me.LapsCompleted,
        LapDistance = track.LapDistance(me.Dist),
        LapInvalidated = me.OffThisLap,
        LastLapTime = me.LastLap,
        BestLapTime = me.BestLap,
        Speed = me.Speed,
        CarFlags = (uint)CarFlags.EngineActive,
        PitMode = me.Pit,
        HighestFlag = t < yellowUntil ? FlagColour.Yellow : FlagColour.Green,
        RainDensity = rain,
        TrackTemp = 28, AmbientTemp = 21,
        LapsInEvent = isRace ? (uint)laps : 0,
        SessionDuration = isRace ? 0 : minutes * 60,
        LastCollisionIndex = collisionWith,
        LastCollisionMagnitude = collision,
        Participants = noField ? Array.Empty<ParticipantData>() : parts,
        PlayerName = noField ? "" : playerName,
    };
}

static string Lap(float s) => s <= 0 ? "-" : $"{(int)(s / 60)}:{s % 60:00.000}";

string? Arg(string name)
{
    int i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}

int IntArg(string name, int fallback) =>
    int.TryParse(Arg(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : fallback;

// ═══════════════════════════════════════════════════════════════

/// <summary>Een baan van 4,6 km: rechte stukken, zeven bochten, een haarspeld.</summary>
void ServerSays(string kind, string driver)
{
    Console.WriteLine($"   ! {t,6:F0}s server: {kind} {driver}");
    commentary.PostServerEvent(new RaceCommentary.ServerEvent(kind, driver));
}

sealed class SimTrack
{
    public float Length => 4600f;
    private const float VMax = 78f;
    private readonly (float At, float Depth, float Width, string Name)[] _corners =
    {
        (350, 0.62f, 60, "Turn 1"), (900, 0.35f, 70, "Turn 2"), (1500, 0.55f, 50, "Turn 3"),
        (2300, 0.25f, 90, "Turn 4"), (2900, 0.62f, 45, "the hairpin"), (3600, 0.4f, 70, "Turn 6"),
        (4200, 0.3f, 80, "Turn 7"),
    };

    public float ReferenceLap { get; }

    public SimTrack()
    {
        double s = 0;
        for (float d = 0; d < Length; d += 1) s += 1.0 / Speed(d);
        ReferenceLap = (float)s;
    }

    public float LapDistance(double dist)
    {
        double d = dist % Length;
        return (float)(d < 0 ? d + Length : d);
    }

    private float Apart(float a, float b)
    {
        float d = Math.Abs(a - b);
        return Math.Min(d, Length - d);
    }

    public float Speed(float d)
    {
        float f = 1;
        foreach (var c in _corners)
        {
            float x = Apart(d, c.At) / c.Width;
            f -= c.Depth * MathF.Exp(-x * x);
        }
        return VMax * Math.Clamp(f, 0.3f, 1f);
    }

    public string CornerAt(float d)
    {
        foreach (var c in _corners)
            if (Apart(d, c.At) < c.Width * 1.3f) return c.Name;
        return "";
    }
}

sealed class SimCar
{
    public string Name = "";
    public string Class = "GT1";
    public bool IsPlayer;
    public float Pace = 1;
    public float LapNoise = 1;
    public int Grid;
    public double Dist;
    public float Speed;
    public int LapsCompleted;
    public double LapStart;
    public float LastLap, BestLap;
    public RaceState State = RaceState.NotStarted;
    public int FinishOrder;
    public PitMode Pit = PitMode.None;
    public int PitLap;
    public bool Pitted;
    public double PitTimer;
    public bool Spun;
    public double SpinTimer;
    public double DropTimer;     // --crashes: speed held at DropTo of normal (contact, a moment, a pile-up)
    public float DropTo = 1f;
    public double PassingUntil;
    public bool OffThisLap;
    public double ReleaseAt;
    public double LastTrouble = -999;   // last time this car spun, was held up by contact or was in the pit lane (--truth)
    public readonly List<(double T, double Dist)> History = new();
}

/// <summary>De zendtijd zoals in de app: twaalf tellen tussen twee zinnen, Ed mag direct na Fred.</summary>
sealed class SimAir : RaceCommentary.IAir
{
    private readonly Func<double> _time;
    private readonly bool _triggers;
    private double _last = -999, _lastEnd = -999;
    private readonly bool _continuous;

    public SimAir(Func<double> time, bool triggers, bool continuous = false)
    {
        _time = time;
        _triggers = triggers;
        _continuous = continuous;
    }

    public readonly List<(double T, string Who, string Trigger, string Text)> Log = new();
    public Action<double, string, string, string>? OnSay;

    public bool IsClear() => _continuous ? _time() - _lastEnd >= 1.0 : _time() - _last >= 12.0;

    /// <summary>The line being said stops here (the lights went out during the welcome).</summary>
    public void Interrupt(string persona)
    {
        if (_lastEnd <= _time()) return;
        _lastEnd = _time();
        _last = _time() - 12.0;
        var ts = TimeSpan.FromSeconds(_time());
        Console.WriteLine($"[{(int)ts.TotalMinutes:00}:{ts.Seconds:00}] {persona,-5} -- cut off --");
    }

    public bool Say(string text, string persona, string trigger)
    {
        _last = _time();
        _lastEnd = _last + text.Length / 15.0;

        Log.Add((_time(), persona, trigger, text));
        OnSay?.Invoke(_time(), persona, trigger, text);
        var ts = TimeSpan.FromSeconds(_time());
        Console.WriteLine($"[{(int)ts.TotalMinutes:00}:{ts.Seconds:00}] {persona,-5} {text}{(_triggers ? $"   ({trigger})" : "")}");
        return true;
    }
}
