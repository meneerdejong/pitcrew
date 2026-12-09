using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Ai;
using PitCrewSharp.Services.Replay;

var epoch = new DateTime(2026, 10, 25, 12, 0, 0, DateTimeKind.Utc);
DateTime now = epoch;
int passed = 0;
void Check(string label, bool ok)
{
    if (!ok) throw new InvalidOperationException(label);
    Console.WriteLine("PASS " + label); passed++;
}
var responses = new ResponseManager(); responses.SetLanguage("en");
var air = new Air();
int stops = 0;
var session = new ReplayCoachSession(responses, air, () => stops++) { WallClock = () => now };
TelemetryData Frame(double seconds, bool swapped = false, bool other = true)
{
    float distance = (float)(seconds * 40);
    return new TelemetryData
    {
        GameState = GameState.IngameReplay, SessionState = SessionState.Race, RaceState = RaceState.Racing,
        TrackName = "Spa-Francorchamps", TrackLength = 7000, CarName = "GT3", CarClass = "GT3",
        PlayerName = "Alice", Position = 1, CurrentLapTime = (float)seconds,
        LapDistance = distance % 7000, LapsCompleted = (int)(distance / 7000), NumParticipants = 2,
        ViewingOtherCar = other, Speed = 40, SessionDuration = 86400, SessionTimeRemaining = 86400 - (float)seconds,
        Participants = new[]
        {
            new ParticipantData { Name = "Alice", IsActive = true, RacePosition = swapped ? 2 : 1, CarClass = "GT3",
                CurrentLapDistance = distance % 7000, LapsCompleted = (int)(distance / 7000), Speed = 40, RaceState = RaceState.Racing },
            new ParticipantData { Name = "Bob", IsActive = true, RacePosition = swapped ? 1 : 2, CarClass = "GT3",
                CurrentLapDistance = Math.Max(0, distance - 15) % 7000, LapsCompleted = (int)(Math.Max(0, distance - 15) / 7000),
                Speed = 40, RaceState = RaceState.Racing },
        },
    };
}
void Feed(double seconds, bool swap = false, bool other = true)
{
    now = now.AddMilliseconds(50);
    session.Process(Frame(seconds, swap, other), "Automobilista 2");
}

Check("Unknown games do not enter the replay route", !session.Process(Frame(20), "Unknown Simulator"));
var original = Frame(20);
session.Process(original, "Automobilista 2");
Check("Replay observers leave the native frame and player identity unchanged", original.PlayerName == "Alice" && original.Position == 1 && original.GameState == GameState.IngameReplay);
Check("Loading a running replay is a quiet baseline", session.Watching && !session.Playing && air.Lines.Count == 0);
int overtakes = 0;
session.Tracker.OnOvertake += (_, _) => overtakes++;
for (int i = 1; i <= 180; i++) Feed(20 + i * .05, i >= 40);
Check("The replay field tracks confirmed overtakes independently of player identity", overtakes == 1 && session.Tracker.Field.All(d => !d.IsPlayer));
Check("Fred can report replay field events", air.Lines.Any(x => x.Persona == "Fred"));
Check("A replay does not fabricate a new race start", air.Lines.All(x => !x.Trigger.StartsWith("race_start")));

var oldTracker = session.Tracker;
int beforePause = stops, beforeLines = air.Lines.Count;
var paused = Frame(29, true); paused.GameState = GameState.IngamePaused;
session.Process(paused, "Automobilista 2");
Check("An explicit replay pause stops speech and keeps the replay route active", session.Watching && !session.Playing && stops > beforePause);
for (int i = 0; i < 20; i++) { now = now.AddMilliseconds(50); session.Process(paused, "Automobilista 2"); }
Check("A paused replay produces no speech or race events", air.Lines.Count == beforeLines);
Feed(29.05, true); Feed(29.1, true);
Check("Resuming a paused replay establishes a new field baseline", session.Playing && !ReferenceEquals(oldTracker, session.Tracker));

oldTracker = session.Tracker; beforeLines = air.Lines.Count;
Feed(7, false);
Check("Rewinding discards pending moments and timing history", !ReferenceEquals(oldTracker, session.Tracker) && air.Lines.Count == beforeLines && !session.Playing);
oldTracker = session.Tracker;
Feed(77, true);
Check("Seeking forward does not interpret changed ranks as overtakes", !ReferenceEquals(oldTracker, session.Tracker) && air.Lines.Count == beforeLines);
for (int i = 1; i <= 30; i++) Feed(77 + i * .05, true);
beforePause = stops;
var frozen = Frame(78.5, true);
for (int i = 0; i < 12; i++) { now = now.AddMilliseconds(50); session.Process(frozen, "Automobilista 2"); }
Check("Frozen replay pictures stop speech even when packet numbers could keep changing", !session.Playing && stops > beforePause);

Feed(78.55, true); Feed(78.6, true);
oldTracker = session.Tracker;
Feed(78.65, true, false); Feed(78.7, true, true);
Check("Changing camera preserves the coherent field without a fake overtake or player event", ReferenceEquals(oldTracker, session.Tracker));

var finished = Frame(700);
finished.Participants[0].RaceState = finished.Participants[1].RaceState = RaceState.Finished;
finished.RaceState = RaceState.Finished;
beforeLines = air.Lines.Count;
session.Process(finished, "Automobilista 2");
Check("Seeking to a finished race does not announce a fresh winner", air.Lines.Count == beforeLines);
var menu = new TelemetryData { GameState = GameState.FrontEnd };
session.Process(menu, "Automobilista 2");
Check("Leaving replay cancels its observers and releases live handling", !session.Watching && session.Commentary == null);

var startAir = new Air();
var starting = new ReplayCoachSession(responses, startAir, () => { }) { WallClock = () => now };
var grid = Frame(1);
grid.RaceState = RaceState.NotStarted;
foreach (var p in grid.Participants) { p.RaceState = RaceState.NotStarted; p.Speed = 0; }
starting.Process(grid, "Automobilista 2");
for (int i = 0; i < 15; i++) { now = now.AddMilliseconds(50); starting.Process(grid, "Automobilista 2"); }
now = now.AddMilliseconds(50); starting.Process(Frame(1.05), "Automobilista 2");
Check("A genuine observed start still gets called after stationary replay grid pictures", startAir.Lines.Any(x => x.Trigger == "race_start"));

int requested = 0;
var budget = new ReplayCoachSession(responses, new Air(), () => { }) { WallClock = () => now,
    AiColour = (_, _, _) => { requested++; return Task.FromResult<string?>("A measured race observation."); } };
var facts = new CalmMoments.RaceFacts("Spa", 2, 0, 2, "", Array.Empty<CalmMoments.RaceCar>());
for (int i = 0; i < 12; i++)
{
    budget.Process(Frame(10 + i * 10), "Automobilista 2");
    await budget.Commentary!.AiColour!("Fred", facts, CancellationToken.None);
    budget.Stop();
}
Check("A rolling real-time AI budget survives replay reopening and seeking", requested == 8);
now = now.AddHours(1);
budget.Process(Frame(200), "Automobilista 2");
await budget.Commentary!.AiColour!("Fred", facts, CancellationToken.None);
Check("The replay AI budget recovers after a real hour", requested == 9);

var clock = new ReplayFrameClock();
clock.Read(Frame(10), epoch);
for (int i = 1; i <= 100; i++) clock.Read(Frame(10 + i * .1), epoch.AddSeconds(i * .05));
Check("Replay timing follows two-times playback rather than wall time", Math.Abs(clock.ElapsedSeconds - 10) < .05);
clock = new ReplayFrameClock();
clock.Read(Frame(174.8), epoch);
for (int i = 1; i <= 20; i++) clock.Read(Frame(174.8 + i * .05), epoch.AddSeconds(i * .05));
Check("Crossing the lap line advances the replay clock continuously", Math.Abs(clock.ElapsedSeconds - 1) < .05);

TelemetryData WheelFrame(bool braking = false, bool front = true) => new()
{
    Speed = 40, Throttle = braking ? 0 : .5f, Brake = braking ? .8f : 0, Steering = 0,
    BrakeBias = 58, TyreRPS = braking ? (front ? [1, 1, 20, 20] : [20, 20, 1, 1]) : [20, 20, 20, 20],
};
var review = new ReplayDrivingReview();
for (int i = 0; i < 20; i++) review.Observe(WheelFrame(true), .05f);
Check("Wheel locking is not diagnosed from absent calibration", review.Take() == null);
for (int i = 0; i < 45; i++) review.Observe(WheelFrame(), .05f);
for (int i = 0; i < 9; i++) review.Observe(WheelFrame(true), .05f);
Check("A sustained measured front-axle lock produces retrospective Jack analysis", review.Take() is { Persona: "Jack", Trigger: "replay_lock_front" });
for (int zone = 0; zone < 2; zone++)
{
    review.Observe(WheelFrame(), .05f);
    for (int i = 0; i < 9; i++) review.Observe(WheelFrame(true), .05f);
}
Check("Only repeated distinct braking zones produce Carlo's setup hypothesis", review.Take() is { Persona: "Carlo", Trigger: "replay_bias_front" });
review.Reset();
for (int i = 0; i < 45; i++) review.Observe(WheelFrame(), .05f);
var abs = WheelFrame(true); abs.ABSActive = true;
for (int i = 0; i < 20; i++) review.Observe(abs, .05f);
Check("ABS regulation is not described as a locked axle", review.Take() == null);
var anotherCar = WheelFrame(true); anotherCar.ViewingOtherCar = true;
for (int i = 0; i < 20; i++) review.Observe(anotherCar, .05f);
Check("Jack and Carlo never analyse mixed physics from another camera", review.Take() == null);
review.Reset();
for (int i = 0; i < 45; i++) review.Observe(WheelFrame(), .05f);
for (int i = 0; i < 9; i++) review.Observe(WheelFrame(true, false), .05f);
for (int i = 0; i < 100; i++) review.Observe(WheelFrame(), .05f);
Check("A retrospective here-comment expires when the pictures have moved on", review.Take() == null);

// Exercise the real SessionHost route with deliberately absent live-only dependencies. Reaching recording, corner
// learning, live context, championship hooks or voice chat would fail immediately; replay must bypass all of them.
var hooks = new Hooks();
using var tts = new TtsService();
var engine = new CoachingEngine(responses, tts) { TtsEnabled = false };
var recorder = new SessionRecorder(null!, () => "Automobilista 2", hooks);
var host = new SessionHost(hooks, recorder, engine, new ParticipantTracker(), null!, null!, null!, null!, null!, new());
host.Tick(Frame(40));
paused = Frame(40); paused.GameState = GameState.IngamePaused;
host.Tick(paused);
Check("The real host bypasses recording, learning, live AI context and championship work for replay and replay pause", recorder.SessionId == 0 && recorder.RecordCount == 0 && hooks.LiveCalls == 0 && engine.ReplayWatching);
engine.Commentary.AiColour = (_, _, _) => throw new InvalidOperationException("Silent Fred must not request the model");
engine.TtsEnabled = true; engine.FredEnabled = false;
engine.UpdateReplayViewing(Frame(41), "Automobilista 2");
Check("Disabled Fred cannot schedule paid replay AI requests", engine.ReplayCoaches!.AiColour == null);
engine.FredEnabled = true; engine.TtsEnabled = false;
engine.UpdateReplayViewing(Frame(42), "Automobilista 2");
Check("Disabling voices prevents paid replay AI requests", engine.ReplayCoaches!.AiColour == null);
engine.TtsEnabled = true; engine.SetSessionFrequency("Fred", "Race", 0);
engine.UpdateReplayViewing(Frame(43), "Automobilista 2");
Check("Zero Fred frequency prevents paid replay AI requests", engine.ReplayCoaches!.AiColour == null);

// Commentary mode (26 October 2026: replays for YouTube and live streams with only Fred). No switch of its own since 30 October:
// Jack and Carlo off in the Coaches tab, Fred on. Fred's sliders still say how often he speaks; Carlo's spotter has its own switch.
engine.SetSessionFrequency("Fred", "Race", 0);
engine.JackEnabled = false; engine.CarloEnabled = false;
Check("Jack and Carlo off with Fred on is commentary mode: Fred's commentary is a running story, the spotter keeps its switch",
    engine.BroadcastMode && engine.SpotterSpoken && engine.GetSessionFrequency("Fred", "Race") == 0 && engine.Commentary.Continuous);
TelemetryData Spectate(double seconds)
{
    var f = Frame(seconds);
    f.GameState = GameState.IngamePlaying; f.Replay = null; f.ViewingOtherCar = true;
    return f;
}
Check("Commentary mode watches another car live as a replay: Fred commentates a race the player is not driving",
    engine.UpdateReplayViewing(Spectate(44), "Automobilista 2") && engine.ReplayCoaches!.Continuous);
engine.CarloEnabled = true;
Check("Carlo back on ends commentary mode: another car live is no replay, Fred is not a running story",
    !engine.BroadcastMode && !engine.UpdateReplayViewing(Spectate(45), "Automobilista 2") && !engine.Commentary.Continuous);
engine.FredEnabled = false; engine.CarloEnabled = false;
Check("Fred off is no commentary mode, whoever else is off", !engine.BroadcastMode);
engine.FredEnabled = true; engine.JackEnabled = true; engine.CarloEnabled = true;
passed += MultiGameChecks.Run();
passed += ReplaySoloEdgeChecks.Run();
passed += DriverSwapChecks.Run();
passed += MissingReplayRowsChecks.Run();
Console.WriteLine($"{passed} replay coaching checks passed.");

sealed class Air : RaceCommentary.IAir
{
    public readonly List<(string Persona, string Trigger, string Text)> Lines = new();
    public bool IsClear() => true;
    public bool Say(string text, string persona, string trigger) { Lines.Add((persona, trigger, text)); return true; }
}
sealed class Hooks : SessionHost.IHooks, SessionRecorder.IHooks
{
    public int LiveCalls;
    public void FrameArrived(TelemetryData t) { }
    public void Show(TelemetryData t) { }
    public bool DriftMode() => false;
    public bool DestructionMode() => false;
    public bool RallyMode() => false;
    public void BeforeSession(TelemetryData t) { }
    public bool VoicesOn() => false;
    public void OtherCarFrame(TelemetryData t) => LiveCalls++;
    public void SessionFrame(TelemetryData t) => LiveCalls++;
    public void FieldUpdated(TelemetryData t) => LiveCalls++;
    public void Analysed(TelemetryData t) => LiveCalls++;
    public void AfterSession(TelemetryData t) => LiveCalls++;
    public void ShowStatus(TelemetryData t) { }
    public void Log(string action, string detail) { }
    public void SessionStarting(TelemetryData t) => LiveCalls++;
    public void SessionStarted(TelemetryData t, int id) => LiveCalls++;
    public void LapSaved(TelemetryData t, int lap, bool valid, bool first) => LiveCalls++;
    public void LapCountChangedUnsaved(TelemetryData t) => LiveCalls++;
    public void SessionClosing() => LiveCalls++;
    public void SessionEnding(int id) => LiveCalls++;
    public void SessionEnded(int id, int records) => LiveCalls++;
    public void SessionCleared() => LiveCalls++;
    public void TelemetrySaved(int records) => LiveCalls++;
    public void SetupSaved(TelemetryData t) => LiveCalls++;
}
