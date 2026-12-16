// Compile in a net10.0 console project referencing the C# PitCrew.Services project.
// Pass the destination file as the sole argument; no game, network or speech device is needed.
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services;

var transcript = new List<string>();
var responses = new ResponseManager();
responses.SetLanguage("en");
responses.SetUserTexts("Jack", "en", new Dictionary<string, List<string>>
{
    ["startup"] = ["Ready."], ["talk_quiet"] = ["Quiet now."], ["talk_again"] = ["Back again."]
});
var engine = new CoachingEngine(responses, new TtsService());
// Only manual requests and explicit startup speech belong to this transcript.
bool recordCaptions = true;
engine.OnCoachMessage += (_, e) =>
{
    if (recordCaptions) transcript.Add($"said {e.Persona}: {e.Message}");
};
void State(string name, bool on) => transcript.Add($"{name} {on.ToString().ToLowerInvariant()}");

engine.SpeakStartup();
State("broadcast", engine.BroadcastMode);
engine.JackEnabled = false;
engine.SpeakStartup();
State("repeat disabled", engine.SayAgain("Jack", "Repeat this."));
engine.CarloEnabled = false;
engine.FredEnabled = true;
State("broadcast", engine.BroadcastMode);
engine.JackEnabled = true;
engine.CarloEnabled = true;
engine.FredEnabled = false;
State("broadcast", engine.BroadcastMode);

engine.SetSessionFrequency("Jack", "Practice", -10);
engine.SpeakStartup();
transcript.Add($"practice {engine.GetSessionFrequency("Jack", "Practice")}");
engine.SetSessionFrequency("Jack", "Practice", 110);
transcript.Add($"practice {engine.GetSessionFrequency("Jack", "Practice")}");

var frame = new TelemetryData
{
    GameState = GameState.IngamePlaying, SessionState = SessionState.Race, RaceState = RaceState.Racing,
    CarName = "Parity GT3", CarClass = "GT3", TrackName = "Parity circuit", TrackLength = 4000,
    LapsCompleted = 2, CurrentLap = 3, LapDistance = 400, FuelLevel = 0.7f, FuelCapacity = 100
};
recordCaptions = false;
engine.OnSessionStart(frame, "Automobilista 2");
engine.AnalyzeTelemetry(frame);
// Compare speech for the driver's own requests; the running coaches' unsolicited text varies by random seed.
recordCaptions = true;
transcript.Add("-- driver --");
engine.SetQuiet(["Jack", "Jack", "Nobody"], true);
State("quiet", engine.IsQuiet("Jack"));
engine.SayAgain("Jack", "Driver requested repeat.");
recordCaptions = false;
frame.LapDistance = 200;
frame.LapsCompleted++;
frame.CurrentLap++;
engine.AnalyzeTelemetry(frame);
State("before full lap", engine.IsQuiet("Jack"));
frame.LapDistance = 405;
engine.AnalyzeTelemetry(frame);
State("after full lap", engine.IsQuiet("Jack"));
recordCaptions = true;
engine.TtsEnabled = false;
State("reply with TTS off", engine.SayAgain("Carlo", "Radio check."));
File.WriteAllLines(args.Single(), transcript);
